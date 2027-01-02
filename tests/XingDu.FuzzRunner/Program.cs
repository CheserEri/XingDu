using System.Diagnostics;
using System.Globalization;
using System.IO;
using XingDu.ProtocolV2;
using XingDu.Shared;

namespace XingDu.FuzzRunner;

internal static class Program
{
    private const int MaxMutationBytes = 64 * 1024;

    public static async Task<int> Main(string[] args)
    {
        FuzzOptions options = FuzzOptions.Parse(args);
        if (!Directory.Exists(options.CorpusDir))
        {
            Console.Error.WriteLine("corpus directory not found: " + options.CorpusDir);
            return 2;
        }
        List<byte[]> seeds = Directory.GetFiles(options.CorpusDir, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(File.ReadAllBytes)
            .Where(bytes => bytes.Length > 0)
            .ToList();
        if (seeds.Count == 0)
        {
            Console.Error.WriteLine("corpus directory has no seed files: " + options.CorpusDir);
            return 2;
        }

        // 先全量回放种子，再进入确定性变异循环；任何未捕获异常均落盘并返回非零。
        long seedPass = await ReplaySeedsAsync(seeds, options.OutDir).ConfigureAwait(false);
        if (seedPass < 0) return 1;

        var rng = new XorShift64(options.Seed);
        var stopwatch = Stopwatch.StartNew();
        long iterations = 0;
        var maskHits = new long[8];
        while (iterations < options.Iterations && stopwatch.Elapsed.TotalSeconds < options.MaxSeconds)
        {
            byte[] input = Mutate(seeds, ref rng);
            try
            {
                ProtocolFuzzParseMask mask = ProtocolFuzzTarget.Execute(input);
                int index = 0;
                foreach (ProtocolFuzzParseMask flag in Enum.GetValues<ProtocolFuzzParseMask>())
                {
                    if (flag != ProtocolFuzzParseMask.None && (mask & flag) == flag) maskHits[index]++;
                    index++;
                }
                byte[]? framed = await BridgeWire.ReadFrameAsync(
                    new MemoryStream(input),
                    MaxMutationBytes,
                    CancellationToken.None,
                    "fuzz-frame",
                    _ => { }).ConfigureAwait(false);
                if (framed != null) ProtocolFuzzTarget.Execute(framed);
            }
            catch (Exception ex)
            {
                string file = SaveCrash(options.OutDir, input, iterations, options.Seed, ex);
                Console.Error.WriteLine($"FUZZ CRASH at iteration={iterations} seed={options.Seed} file={file}");
                Console.Error.WriteLine(ex.ToString());
                return 1;
            }
            iterations++;
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"FUZZ RESULT: PASS crash_count=0 seeds={seeds.Count} seed_replays={seedPass} iterations={iterations} elapsed_ms={stopwatch.ElapsedMilliseconds} seed_value={options.Seed} parse_hits=[{string.Join(",", maskHits)}]"));
        return 0;
    }

    private static async Task<long> ReplaySeedsAsync(List<byte[]> seeds, string outDir)
    {
        long seedPass = 0;
        foreach (byte[] seed in seeds)
        {
            try
            {
                ProtocolFuzzTarget.Execute(seed);
                await BridgeWire.ReadFrameAsync(new MemoryStream(seed), MaxMutationBytes, CancellationToken.None, "fuzz-seed", _ => { }).ConfigureAwait(false);
                seedPass++;
            }
            catch (Exception ex)
            {
                string file = SaveCrash(outDir, seed, 0, 0UL, ex);
                Console.Error.WriteLine($"FUZZ CRASH on seed file={file} exception={ex}");
                return -1;
            }
        }
        return seedPass;
    }

    private static string SaveCrash(string outDir, byte[] input, long iteration, ulong seed, Exception ex)
    {
        Directory.CreateDirectory(outDir);
        string path = Path.Combine(outDir, $"crash-iter-{iteration}-seed-{seed}.bin");
        File.WriteAllBytes(path, input);
        File.WriteAllText(path + ".txt", ex.ToString());
        return path;
    }

    private static byte[] Mutate(List<byte[]> seeds, ref XorShift64 rng)
    {
        byte[] source = seeds[rng.NextInt(0, seeds.Count)];
        byte[] other = seeds[rng.NextInt(0, seeds.Count)];
        var buffer = new List<byte>(source);
        int rounds = rng.NextInt(1, 5);
        for (int i = 0; i < rounds; i++)
        {
            switch (rng.NextInt(0, 8))
            {
                case 0 when buffer.Count > 0:
                    buffer[rng.NextInt(0, buffer.Count)] ^= (byte)(1 << rng.NextInt(0, 8));
                    break;
                case 1 when buffer.Count > 0:
                    buffer[rng.NextInt(0, buffer.Count)] = (byte)rng.NextInt(0, 256);
                    break;
                case 2:
                    buffer.InsertRange(rng.NextInt(0, buffer.Count + 1), RandomBytes(ref rng, rng.NextInt(1, 17)));
                    break;
                case 3 when buffer.Count > 0:
                    int start = rng.NextInt(0, buffer.Count);
                    int remove = Math.Min(buffer.Count - start, rng.NextInt(1, 65));
                    buffer.RemoveRange(start, remove);
                    break;
                case 4:
                    int cut = rng.NextInt(0, source.Length + 1);
                    int otherCut = rng.NextInt(0, other.Length + 1);
                    buffer = source.Take(cut).Concat(other.Skip(otherCut)).ToList();
                    break;
                case 5 when buffer.Count > 0:
                    int keep = rng.NextInt(0, buffer.Count + 1);
                    buffer.RemoveRange(keep, buffer.Count - keep);
                    break;
                case 6:
                    buffer.AddRange(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x7F, 0x00, 0x80 });
                    break;
                default:
                    if (buffer.Count >= 4) buffer[0] = (byte)rng.NextInt(0, 6);
                    break;
            }
            if (buffer.Count > MaxMutationBytes)
                buffer = buffer.Take(MaxMutationBytes).ToList();
        }
        return buffer.ToArray();
    }

    private static byte[] RandomBytes(ref XorShift64 rng, int count)
    {
        var result = new byte[count];
        for (int i = 0; i < count; i++) result[i] = (byte)rng.NextInt(0, 256);
        return result;
    }

    private sealed record FuzzOptions(ulong Seed, long Iterations, double MaxSeconds, string CorpusDir, string OutDir)
    {
        public static FuzzOptions Parse(string[] args)
        {
            ulong seed = 20270102;
            long iterations = 200000;
            double maxSeconds = 60;
            string corpus = FindCorpusDir();
            string outDir = Path.Combine("build", "fuzz-crashes");
            for (int i = 0; i + 1 < args.Length; i += 2)
            {
                switch (args[i])
                {
                    case "--seed": seed = ulong.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                    case "--iterations": iterations = long.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                    case "--max-seconds": maxSeconds = double.Parse(args[i + 1], CultureInfo.InvariantCulture); break;
                    case "--corpus": corpus = args[i + 1]; break;
                    case "--out-dir": outDir = args[i + 1]; break;
                }
            }
            return new FuzzOptions(seed, iterations, maxSeconds, corpus, outDir);
        }

        private static string FindCorpusDir()
        {
            const string relative = "tests/XingDu.App.Tests/FuzzSeeds";
            foreach (string origin in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                var dir = new DirectoryInfo(origin);
                while (dir != null)
                {
                    string candidate = Path.Combine(dir.FullName, relative);
                    if (Directory.Exists(candidate)) return candidate;
                    dir = dir.Parent!;
                }
            }
            return relative;
        }
    }

    internal struct XorShift64
    {
        private ulong _state;
        public XorShift64(ulong seed) => _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;

        public ulong Next()
        {
            ulong x = _state;
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            _state = x;
            return x;
        }

        public int NextInt(int minInclusive, int maxExclusive) =>
            minInclusive + (int)(Next() % (ulong)(maxExclusive - minInclusive));
    }
}
