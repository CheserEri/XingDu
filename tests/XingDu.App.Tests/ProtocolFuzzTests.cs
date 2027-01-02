using System.IO;
using XingDu.ProtocolV2;
using Xunit;
using Xunit.Sdk;

namespace XingDu.App.Tests;

public class ProtocolFuzzTests
{
    private const int CiMutationIterations = 10_000;

    [Fact]
    public void 种子语料回放全部无异常且覆盖合法与非法输入()
    {
        string seedDir = Path.Combine(AppContext.BaseDirectory, "FuzzSeeds");
        Assert.True(Directory.Exists(seedDir), "seed dir missing: " + seedDir);
        string[] files = Directory.GetFiles(seedDir).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.True(files.Length >= 20, "expected >=20 seeds, got " + files.Length);

        ProtocolFuzzParseMask union = ProtocolFuzzParseMask.None;
        foreach (string file in files)
        {
            byte[] seed = File.ReadAllBytes(file);
            try
            {
                union |= ProtocolFuzzTarget.Execute(seed);
            }
            catch (Exception ex)
            {
                throw new XunitException($"seed crashed parser: {Path.GetFileName(file)} ({ex.GetType().Name}: {ex.Message})");
            }
        }

        Assert.True((union & ProtocolFuzzParseMask.V2Control) != 0);
        Assert.True((union & ProtocolFuzzParseMask.Signaling) != 0);
        Assert.True((union & ProtocolFuzzParseMask.LegacyJson) != 0);
        Assert.True((union & ProtocolFuzzParseMask.LegacyAuth) != 0);
    }

    [Fact]
    public void CI快速模糊回归_固定种子一万次变异无崩溃()
    {
        string seedDir = Path.Combine(AppContext.BaseDirectory, "FuzzSeeds");
        List<byte[]> seeds = Directory.GetFiles(seedDir).Select(File.ReadAllBytes).Where(b => b.Length > 0).ToList();
        Assert.NotEmpty(seeds);

        ulong state = 0x585844553031UL;
        for (int i = 0; i < CiMutationIterations; i++)
        {
            byte[] baseBytes = seeds[NextInt(seeds.Count, ref state)];
            byte[] input = MutateOnce(baseBytes, seeds[NextInt(seeds.Count, ref state)], ref state);
            try
            {
                ProtocolFuzzTarget.Execute(input);
            }
            catch (Exception ex)
            {
                string preview = Convert.ToHexString(input.Take(128).ToArray());
                throw new XunitException($"CI fuzz regression at iteration={i} bytes={preview} ({input.Length} total): {ex}");
            }
        }
    }

    private static byte[] MutateOnce(byte[] source, byte[] other, ref ulong state)
    {
        var list = new List<byte>(source);
        int ops = NextInt(4, ref state) + 1;
        for (int op = 0; op < ops; op++)
        {
            switch (NextInt(5, ref state))
            {
                case 0 when list.Count > 0:
                    list[NextInt(list.Count, ref state)] ^= (byte)(1 + NextInt(128, ref state));
                    break;
                case 1 when list.Count > 0:
                    int start = NextInt(list.Count, ref state);
                    list.RemoveRange(start, Math.Min(list.Count - start, 1 + NextInt(32, ref state)));
                    break;
                case 2:
                    list.InsertRange(NextInt(list.Count + 1, ref state), new byte[] { (byte)NextInt(256, ref state), 0xFF });
                    break;
                case 3:
                    int takeA = NextInt(source.Length + 1, ref state);
                    int skipB = NextInt(other.Length + 1, ref state);
                    list = source.Take(takeA).Concat(other.Skip(skipB)).ToList();
                    break;
                default:
                    list.AddRange(new byte[] { 0x0A, 0xFF, 0xFF, 0x80, 0x01 });
                    break;
            }
        }
        if (list.Count > 65536) list.RemoveRange(65536, list.Count - 65536);
        return list.ToArray();
    }

    private static int NextInt(int upperExclusive, ref ulong state)
    {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        return (int)(state % (ulong)upperExclusive);
    }
}
