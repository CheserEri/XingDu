using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using XingDu.ProtocolV2;

namespace XingDu.Shared;

internal static class BridgeWire
{
    public const byte KindControl = 1;
    public const byte KindVideo = 2;
    public const byte KindAudio = 3;
    // v2 独立帧类型：不与 v1 的 KindControl JSON 混用；默认开关关闭时不会产生。
    public const byte KindControlV2 = 4;
    public const byte KindSignalingV2 = 5;

    public const int MaxJsonDepth = 32;

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = MaxJsonDepth
    };

    public static byte[] Frame(byte kind, byte[] payload)
    {
        var frame = new byte[payload.Length + 1];
        frame[0] = kind;
        Buffer.BlockCopy(payload, 0, frame, 1, payload.Length);
        return frame;
    }

    public static byte[] ControlFrame(ControlEventMessage msg)
    {
        if (ProtocolV2Feature.IsEnabled)
        {
            byte[]? v2 = ProtocolV2Codec.TryLegacyControlFrame(msg);
            if (v2 != null) return v2;
        }
        return Frame(KindControl, JsonSerializer.SerializeToUtf8Bytes(msg, JsonOpts));
    }

    public static byte[] ControlFrameJson(string json)
    {
        return Frame(KindControl, Encoding.UTF8.GetBytes(json));
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] frame, CancellationToken ct)
    {
        var buffer = new byte[4 + frame.Length];
        BinaryPrimitives.WriteInt32BigEndian(buffer, frame.Length);
        Buffer.BlockCopy(frame, 0, buffer, 4, frame.Length);
        await stream.WriteAsync(buffer, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<byte[]?> ReadFrameAsync(
        Stream stream,
        int maxLength,
        CancellationToken ct,
        string contextTag = "session",
        Action<string>? warnLog = null)
    {
        var header = new byte[4];
        int got = 0;
        while (got < 4)
        {
            int n = await stream.ReadAsync(header.AsMemory(got, 4 - got), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            got += n;
        }
        int len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len <= 0 || len > maxLength)
        {
            string msg = $"frame length rejected context={contextTag} len={len} max={maxLength}";
            if (warnLog != null) warnLog(msg);
            else XingDuLogger.Shared.Warn("PROTO", msg);
            return null;
        }
        var payload = new byte[len];
        got = 0;
        while (got < len)
        {
            int n = await stream.ReadAsync(payload.AsMemory(got, len - got), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            got += n;
        }
        return payload;
    }

    // Video payload (after the leading kind byte):
    // [0] codec, [1] flags, [2..5] windowId u32, [6..13] timestampUs u64,
    // [14..15] width u16, [16..17] height u16, [18..] encoded bytes
    public static byte[] VideoFrame(byte codec, byte flags, uint windowId, ulong timestampUs, ushort width, ushort height, ReadOnlySpan<byte> data)
    {
        var payload = new byte[18 + data.Length];
        payload[0] = codec;
        payload[1] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(2), windowId);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(6), timestampUs);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(14), width);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(16), height);
        data.CopyTo(payload.AsSpan(18));
        return Frame(KindVideo, payload);
    }

    public static EncodedVideoPacket? ParseVideoFrame(byte[] frame)
    {
        if (frame == null || frame.Length < 2) return null;
        var p = frame.AsSpan(1);
        if (p.Length < 18) return null;
        return new EncodedVideoPacket
        {
            Codec = p[0],
            Flags = p[1],
            WindowId = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(2)),
            TimestampUs = BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(6)),
            Width = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(14)),
            Height = BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(16)),
            Data = p.Slice(18).ToArray(),
            ArrivalUnixUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000
        };
    }

    // Audio payload (after the leading kind byte):
    // [0] codec, [1] flags, [2] channels, [3..6] sampleRate u32, [7..14] timestampUs u64, [15..] data
    public static byte[] AudioFrame(byte codec, byte flags, byte channels, uint sampleRate, ulong timestampUs, ReadOnlySpan<byte> data)
    {
        var payload = new byte[15 + data.Length];
        payload[0] = codec;
        payload[1] = flags;
        payload[2] = channels;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(3), sampleRate);
        BinaryPrimitives.WriteUInt64LittleEndian(payload.AsSpan(7), timestampUs);
        data.CopyTo(payload.AsSpan(15));
        return Frame(KindAudio, payload);
    }

    public static EncodedAudioPacket? ParseAudioFrame(byte[] frame)
    {
        if (frame == null || frame.Length < 2) return null;
        var p = frame.AsSpan(1);
        if (p.Length < 15) return null;
        return new EncodedAudioPacket
        {
            Codec = p[0],
            Flags = p[1],
            Channels = p[2],
            SampleRate = BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(3)),
            TimestampUs = BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(7)),
            Data = p.Slice(15).ToArray()
        };
    }
}

internal sealed class BridgeIdentity
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("device_name")] public string DeviceName { get; set; } = "";
    [JsonPropertyName("device_code")] public string DeviceCode { get; set; } = "";
    [JsonPropertyName("endpoint_id")] public string EndpointId { get; set; } = "";
    [JsonPropertyName("host_ticket")] public string HostTicket { get; set; } = "";
    [JsonPropertyName("cert_pfx_b64")] public string CertPfxBase64 { get; set; } = "";
    [JsonPropertyName("require_pin_always")] public bool RequirePinAlways { get; set; }
    [JsonPropertyName("trusted_peers")] public List<TrustedPeerModel> TrustedPeers { get; set; } = new();

    [JsonIgnore] public object Sync { get; } = new();
    [JsonIgnore] public string PersistPath { get; set; } = "";
    [JsonIgnore] private X509Certificate2? _cert;

    public X509Certificate2 GetCertificate()
    {
        lock (Sync)
        {
            if (_cert != null) return _cert;
            try
            {
                if (!string.IsNullOrWhiteSpace(CertPfxBase64))
                {
                    _cert = new X509Certificate2(Convert.FromBase64String(CertPfxBase64), "xingdu", X509KeyStorageFlags.Exportable);
                }
            }
            catch
            {
                _cert = null;
            }
            if (_cert == null || !_cert.HasPrivateKey)
            {
                using var rsa = RSA.Create(2048);
                var req = new CertificateRequest($"CN=XingDu-{DeviceId}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                using var created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
                CertPfxBase64 = Convert.ToBase64String(created.Export(X509ContentType.Pfx, "xingdu"));
                _cert = new X509Certificate2(Convert.FromBase64String(CertPfxBase64), "xingdu", X509KeyStorageFlags.Exportable);
            }
            return _cert;
        }
    }

    public void RecordTrusted(string deviceId, string deviceName, string certFingerprint, string deviceCode, string endpointId, bool allowInbound)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        lock (Sync)
        {
            var existing = TrustedPeers.FirstOrDefault(p => p.DeviceId == deviceId);
            if (existing == null)
            {
                existing = new TrustedPeerModel { DeviceId = deviceId };
                TrustedPeers.Add(existing);
            }
            existing.DeviceName = deviceName ?? "";
            existing.CertFingerprint = certFingerprint ?? "";
            existing.DeviceCode = deviceCode ?? "";
            existing.EndpointId = endpointId ?? "";
            existing.AllowInbound = allowInbound;
            existing.LastConnectedMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        BridgeIdentityStore.Save(this);
    }

    /// <summary>返回已记录的该设备证书指纹（用于 TOFU 钉扎校验）；未记录返回 null。</summary>
    public string? GetTrustedFingerprint(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (Sync)
        {
            string? fp = TrustedPeers.FirstOrDefault(p => p.DeviceId == deviceId)?.CertFingerprint;
            return string.IsNullOrWhiteSpace(fp) ? null : fp;
        }
    }

    /// <summary>
    /// 返回来宾（控制端）已在本机登记且允许入站的设备证书指纹；用于「已信任设备免密」校验。
    /// 免密流程：首次 PIN 配对时登记控制端设备证书指纹，此后控制端用设备私钥对随机挑战签名，本机用已登记公钥验签，不经服务器。
    /// </summary>
    public string? GetTrustedInboundFingerprint(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        lock (Sync)
        {
            string? fp = TrustedPeers.FirstOrDefault(p => p.DeviceId == deviceId && p.AllowInbound)?.CertFingerprint;
            return string.IsNullOrWhiteSpace(fp) ? null : fp;
        }
    }

    public bool IsTrustedInbound(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        lock (Sync)
        {
            return TrustedPeers.Any(p => p.DeviceId == deviceId && p.AllowInbound);
        }
    }

    public bool RemoveTrusted(string deviceId)
    {
        bool removed;
        lock (Sync)
        {
            removed = TrustedPeers.RemoveAll(p => p.DeviceId == deviceId) > 0;
        }
        if (removed) BridgeIdentityStore.Save(this);
        return removed;
    }

    public int RevokeAllInboundTrust()
    {
        int count = 0;
        lock (Sync)
        {
            foreach (var p in TrustedPeers)
            {
                if (p.AllowInbound)
                {
                    p.AllowInbound = false;
                    count++;
                }
            }
        }
        if (count > 0) BridgeIdentityStore.Save(this);
        return count;
    }
}

internal static class BridgeIdentityStore
{
    private static readonly ConcurrentDictionary<string, BridgeIdentity> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheGate = new();

    public static string ConfigDirectory(string? configDir)
    {
        string dir = !string.IsNullOrWhiteSpace(configDir)
            ? configDir!.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XingDu");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static BridgeIdentity Get(string? configDir, string? deviceName)
    {
        string dir = ConfigDirectory(configDir);
        string key = dir.TrimEnd('\\', '/');
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var cached))
            {
                if (!string.IsNullOrWhiteSpace(deviceName))
                {
                    lock (cached.Sync)
                    {
                        if (string.IsNullOrWhiteSpace(cached.DeviceName) ||
                            (cached.DeviceName == Environment.MachineName && deviceName != Environment.MachineName))
                        {
                            cached.DeviceName = deviceName!;
                            Save(cached);
                        }
                    }
                }
                return cached;
            }

            string file = Path.Combine(dir, "engine-identity.json");
            BridgeIdentity identity = new();
            if (File.Exists(file))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<BridgeIdentity>(File.ReadAllText(file));
                    if (loaded != null) identity = loaded;
                }
                catch
                {
                }
            }

            bool dirty = false;
            if (string.IsNullOrWhiteSpace(identity.DeviceId))
            {
                identity.DeviceId = Guid.NewGuid().ToString("N");
                dirty = true;
            }
            if (string.IsNullOrWhiteSpace(identity.DeviceName))
            {
                identity.DeviceName = !string.IsNullOrWhiteSpace(deviceName) ? deviceName!.Trim() : Environment.MachineName;
                dirty = true;
            }
            if (identity.DeviceCode.Length != 9 || !identity.DeviceCode.All(char.IsDigit))
            {
                identity.DeviceCode = GenerateDeviceCode();
                dirty = true;
            }
            if (string.IsNullOrWhiteSpace(identity.EndpointId))
            {
                identity.EndpointId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                dirty = true;
            }
            if (string.IsNullOrWhiteSpace(identity.HostTicket))
            {
                identity.HostTicket = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                dirty = true;
            }
            identity.TrustedPeers ??= new List<TrustedPeerModel>();
            identity.PersistPath = file;

            Cache[key] = identity;
            if (dirty) Save(identity);
            return identity;
        }
    }

    private static string GenerateDeviceCode()
    {
        var chars = new char[9];
        chars[0] = (char)('1' + Random.Shared.Next(9));
        for (int i = 1; i < 9; i++) chars[i] = (char)('0' + Random.Shared.Next(10));
        return new string(chars);
    }

    public static void Save(BridgeIdentity identity)
    {
        try
        {
            string file = identity.PersistPath;
            if (string.IsNullOrWhiteSpace(file)) return;
            lock (identity.Sync)
            {
                string? dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                string tmp = file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(identity, new JsonSerializerOptions { WriteIndented = false }));
                File.Move(tmp, file, overwrite: true);
            }
        }
        catch
        {
        }
    }
}

internal sealed class DiscoveryAnnouncement
{
    [JsonPropertyName("app")] public string App { get; set; } = "xingdu";
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("device_name")] public string DeviceName { get; set; } = "";
    [JsonPropertyName("os")] public string Os { get; set; } = "windows";
    [JsonPropertyName("port")] public ushort Port { get; set; } = 39481;
    [JsonPropertyName("device_code")] public string? DeviceCode { get; set; }
    [JsonPropertyName("endpoint_id")] public string? EndpointId { get; set; }
    [JsonPropertyName("protocol_version")] public uint ProtocolVersion { get; set; } = 1;
    [JsonPropertyName("addresses")] public List<string> Addresses { get; set; } = new();
}

internal static class BridgeDiscovery
{
    public const int DiscoveryPort = 39481;
    private const long PeerTtlMs = 6500;

    private sealed class Entry
    {
        public required DiscoveredPeer Peer;
        public long LastSeenTick;
    }

    private static readonly ConcurrentDictionary<string, Entry> Peers = new(StringComparer.OrdinalIgnoreCase);
    private static int _listenerStarted;

    public static void EnsureListener()
    {
        if (Interlocked.Exchange(ref _listenerStarted, 1) == 1) return;
        _ = Task.Run(ListenerLoopAsync);
    }

    private static async Task ListenerLoopAsync()
    {
        while (true)
        {
            try
            {
                using var udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.ExclusiveAddressUse = false;
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                while (true)
                {
                    var result = await udp.ReceiveAsync().ConfigureAwait(false);
                    HandlePacket(result.Buffer, result.RemoteEndPoint.Address);
                }
            }
            catch
            {
                await Task.Delay(1500).ConfigureAwait(false);
            }
        }
    }

    private static void HandlePacket(byte[] buffer, IPAddress from)
    {
        try
        {
            if (buffer.Length == 0 || buffer.Length > 8192) return;
            var ann = JsonSerializer.Deserialize<DiscoveryAnnouncement>(buffer);
            if (ann == null || !string.Equals(ann.App, "xingdu", StringComparison.OrdinalIgnoreCase)) return;
            if (string.IsNullOrWhiteSpace(ann.DeviceId)) return;
            var addresses = new List<string>();
            if (ann.Addresses != null) addresses.AddRange(ann.Addresses.Where(a => !string.IsNullOrWhiteSpace(a)));
            if (addresses.Count == 0 && from != null) addresses.Add(from.ToString());
            Peers[ann.DeviceId] = new Entry
            {
                Peer = new DiscoveredPeer
                {
                    DeviceId = ann.DeviceId,
                    DeviceName = ann.DeviceName ?? "",
                    Os = ann.Os ?? "windows",
                    Addresses = addresses,
                    Port = ann.Port == 0 ? (ushort)39481 : ann.Port,
                    ProtocolVersion = ann.ProtocolVersion,
                    DeviceCode = ann.DeviceCode,
                    EndpointId = ann.EndpointId
                },
                LastSeenTick = Environment.TickCount64
            };
        }
        catch
        {
        }
    }

    private static void Prune()
    {
        long now = Environment.TickCount64;
        foreach (var kv in Peers)
        {
            if (now - kv.Value.LastSeenTick > PeerTtlMs)
                Peers.TryRemove(kv.Key, out _);
        }
    }

    public static List<DiscoveredPeer> List(string? excludeDeviceId)
    {
        Prune();
        return Peers.Values
            .Select(e => e.Peer)
            .Where(p => string.IsNullOrEmpty(excludeDeviceId) || !string.Equals(p.DeviceId, excludeDeviceId, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static DiscoveredPeer? LookupByCode(string nineDigitCode)
    {
        Prune();
        return Peers.Values.FirstOrDefault(e => string.Equals(e.Peer.DeviceCode, nineDigitCode, StringComparison.Ordinal))?.Peer;
    }

    public static DiscoveredPeer? LookupByEndpoint(string endpointId)
    {
        Prune();
        return Peers.Values.FirstOrDefault(e => string.Equals(e.Peer.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase))?.Peer;
    }

    public static List<string> LocalIPv4Addresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        list.Add(ua.Address.ToString());
                }
            }
        }
        catch
        {
        }
        if (list.Count == 0) list.Add(IPAddress.Loopback.ToString());
        if (!list.Contains(IPAddress.Loopback.ToString())) list.Add(IPAddress.Loopback.ToString());
        return list;
    }
}
