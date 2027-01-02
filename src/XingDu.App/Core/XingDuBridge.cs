using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using XingDu.Host;
using XingDu.ProtocolV2;

namespace XingDu.Shared;

/// <summary>
/// Self-contained managed transport engine for XingDu on Windows.
/// Hosts incoming sessions over TLS, dials remote hosts, advertises/browses LAN discovery and
/// relays control, video, clipboard and notification messages. No native or third-party core is used.
/// </summary>
public sealed partial class XingDuBridge : IDisposable
{
    private readonly object _sync = new();
    private readonly BridgeIdentity _identity;
    private readonly WanConfigModel _wan = new();

    private bool _disposed;

    // 跨网握手账户上下文（由 AppState 注入）
    private string _accountServerUrl = "";
    private string _accountToken = "";
    private string _accountDeviceCode = "";
    private RendezvousHostLoop? _hostRvLoop;
    private UdpCrossNet.HostWorker? _udpHostWorker;

    // Host state
    private TcpListener? _listener;
    private CancellationTokenSource? _hostCts;
    private readonly List<PeerChannel> _hostClients = new();
    private readonly object _clientsGate = new();
    private string _hostPin = "";
    private string? _cachedTopologyJson;
    private string? _cachedAppsJson;
    private string? _cachedScreenPowerJson;

    // Client state
    private PeerChannel? _client;
    private string _activePeerId = "";
    private readonly TokenBucketRateLimiter _clientControlRateLimiter = new();
    private readonly ThrottledWarningLogger _protocolWarnings = new();
    private readonly ThrottledWarningLogger _protocolRateLimitLogs = new();
    // 上次成功连接的传输路线缓存（key=9位设备码）：命中后跳过多余探测，缩短二次连接时间
    private readonly Dictionary<string, CachedDialRoute> _dialRoutes = new(StringComparer.Ordinal);

    public Action<ControlEventMessage>? OnControlEvent { get; set; }
    public Action<EncodedVideoPacket>? OnVideoFrame { get; set; }
    public Action<EncodedAudioPacket>? OnAudioFrame { get; set; }
    public Action<string>? OnStatus { get; set; }
    public Action<List<DeviceProbeResultModel>>? OnProbeResults { get; set; }
    public Action<string>? OnDiagProgress { get; set; }
    public Action<LinkDiagReportModel>? OnDiagResult { get; set; }

    public XingDuBridge(string? deviceName = null, string? configDir = null)
    {
        _identity = BridgeIdentityStore.Get(configDir, deviceName);
        lock (_identity.Sync)
        {
            _wan.CoordUrl = "";
            _wan.RelayUrl = "";
            _wan.EnablePublicFallback = false;
        }
    }

    // ------------------------------------------------------------------
    // Identity / configuration
    // ------------------------------------------------------------------

    public static void SetGlobalAppDirs(string? configDir, string? cacheDir)
    {
        // Configuration directories are resolved lazily through BridgeIdentityStore.
    }

    public IdentitySnapshotModel? GetIdentitySnapshot()
    {
        if (_disposed) return null;
        lock (_identity.Sync)
        {
            return new IdentitySnapshotModel
            {
                ActivePeerId = string.IsNullOrEmpty(_activePeerId) ? null : _activePeerId,
                DeviceId = _identity.DeviceId,
                DeviceName = _identity.DeviceName,
                DeviceCode = _identity.DeviceCode,
                FormattedCode = FormatDeviceCode(_identity.DeviceCode),
                EndpointId = _identity.EndpointId,
                HostTicket = _identity.HostTicket,
                CoordStatus = "",
                WanConfig = CloneWan(_wan),
                RequirePinAlways = _identity.RequirePinAlways,
                TrustedPeers = _identity.TrustedPeers.Select(CloneTrusted).ToList()
            };
        }
    }

    private static string FormatDeviceCode(string code)
        => code.Length == 9 ? $"{code[..3]} {code[3..6]} {code[6..]}" : code;

    private static WanConfigModel CloneWan(WanConfigModel c) => new()
    {
        CoordUrl = c.CoordUrl,
        RelayUrl = c.RelayUrl,
        EnablePublicFallback = c.EnablePublicFallback,
        AllowInsecureTls = c.AllowInsecureTls,
        AllowDirectInterface = c.AllowDirectInterface,
        AllowCrossSubnetLan = c.AllowCrossSubnetLan,
        LanOnly = c.LanOnly
    };

    private static TrustedPeerModel CloneTrusted(TrustedPeerModel p) => new()
    {
        DeviceId = p.DeviceId,
        DeviceName = p.DeviceName,
        CertFingerprint = p.CertFingerprint,
        EndpointId = p.EndpointId,
        DeviceCode = p.DeviceCode,
        LastRelayUrl = p.LastRelayUrl,
        LastTicket = p.LastTicket,
        LastConnectedMs = p.LastConnectedMs,
        AllowInbound = p.AllowInbound
    };

    public bool SetWanConfig(WanConfigModel config)
    {
        if (_disposed || config == null) return false;
        lock (_sync)
        {
            _wan.CoordUrl = config.CoordUrl ?? "";
            _wan.RelayUrl = config.RelayUrl ?? "";
            _wan.EnablePublicFallback = config.EnablePublicFallback;
            _wan.AllowInsecureTls = config.AllowInsecureTls;
            _wan.AllowDirectInterface = config.AllowDirectInterface;
            _wan.AllowCrossSubnetLan = config.AllowCrossSubnetLan;
            _wan.LanOnly = config.LanOnly;
        }
        return true;
    }

    public bool RemoveTrustedPeer(string deviceId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(deviceId)) return false;
        return _identity.RemoveTrusted(deviceId);
    }

    public bool SetRequirePinAlways(bool requirePinAlways)
    {
        if (_disposed) return false;
        lock (_identity.Sync)
        {
            _identity.RequirePinAlways = requirePinAlways;
        }
        BridgeIdentityStore.Save(_identity);
        return true;
    }

    public bool SetDeviceName(string? deviceName)
    {
        if (_disposed) return false;
        string trimmed = (deviceName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            trimmed = Environment.MachineName;
        lock (_identity.Sync)
        {
            if (string.Equals(_identity.DeviceName, trimmed, StringComparison.Ordinal))
                return true;
            _identity.DeviceName = trimmed;
        }
        BridgeIdentityStore.Save(_identity);
        return true;
    }

    public int RevokeAllInboundTrust()
    {
        if (_disposed) return -1;
        return _identity.RevokeAllInboundTrust();
    }

    public string GenerateAccessCode(bool strongAlphanumeric)
    {
        if (!strongAlphanumeric)
            return Random.Shared.Next(0, 1_000_000).ToString("D6");
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var chars = new char[8];
        for (int i = 0; i < chars.Length; i++)
            chars[i] = alphabet[Random.Shared.Next(alphabet.Length)];
        return new string(chars);
    }

    // ------------------------------------------------------------------
    // LAN discovery
    // ------------------------------------------------------------------

    public void StartDiscovery()
    {
        if (_disposed) return;
        BridgeDiscovery.EnsureListener();
    }

    public List<DiscoveredPeer> ListPeers()
    {
        if (_disposed) return new();
        return BridgeDiscovery.List(_identity.DeviceId);
    }

    // ------------------------------------------------------------------
    // Host mode
    // ------------------------------------------------------------------

    public (ushort BoundPort, string Pin)? StartHost(ushort port = 39481, string? preferredPin = null)
    {
        if (_disposed) return null;
        StopHostInternal();

        TcpListener? listener = null;
        ushort requested = port == 0 ? (ushort)39481 : port;
        for (int offset = 0; offset < 20 && listener == null; offset++)
        {
            int candidate = requested + offset;
            if (candidate <= 0 || candidate > 65535) break;
            try
            {
                var l = new TcpListener(IPAddress.Any, candidate);
                l.Start(64);
                listener = l;
            }
            catch
            {
            }
        }
        if (listener == null) return null;

        string pin = string.IsNullOrWhiteSpace(preferredPin)
            ? GenerateAccessCode(false)
            : preferredPin.Trim();
        var bound = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        lock (_sync)
        {
            _listener = listener;
            _hostPin = pin;
            _hostCts = new CancellationTokenSource();
            _cachedTopologyJson = null;
            _cachedAppsJson = null;
            _cachedScreenPowerJson = null;
        }
        _identity.GetCertificate();
        var ct = _hostCts!.Token;
        _ = Task.Run(() => AcceptLoopAsync(listener, ct), CancellationToken.None);
        StartAdvertising(bound, ct);
        EnsureHostRendezvous();
        return (bound, pin);
    }

    /// <summary>
    /// 注入账户服务上下文，供跨网握手使用：被控端向信令服务器登记端点，
    /// 控制端按设备码向账户服务/信令服务器解析并直连。
    /// </summary>
    public void SetAccountLink(string? serverUrl, string? token, string? deviceCode)
    {
        if (_disposed) return;
        RendezvousHostLoop? staleLoop = null;
        UdpCrossNet.HostWorker? staleUdp = null;
        lock (_sync)
        {
            string url = serverUrl ?? "";
            string tok = token ?? "";
            string code = deviceCode ?? "";
            bool changed =
                !string.Equals(_accountServerUrl, url, StringComparison.Ordinal) ||
                !string.Equals(_accountToken, tok, StringComparison.Ordinal) ||
                !string.Equals(_accountDeviceCode, code, StringComparison.Ordinal);
            _accountServerUrl = url;
            _accountToken = tok;
            _accountDeviceCode = code;
            // 账户身份（设备码/令牌/服务地址）变化时，旧的登记已失效，必须重建信令循环，
            // 否则会继续以旧设备码挂在信令服务器上，远端按账号设备码查不到本机端点。
            if (changed && _hostRvLoop != null)
            {
                staleLoop = _hostRvLoop;
                _hostRvLoop = null;
            }
            if (changed && _udpHostWorker != null)
            {
                staleUdp = _udpHostWorker;
                _udpHostWorker = null;
            }
        }
        staleLoop?.Dispose();
        staleUdp?.Dispose();
        EnsureHostRendezvous();
    }

    /// <summary>本机是否已固定过该目标主机证书（即曾成功连接/配对过，可用于免密连接尝试）。</summary>
    public bool HasPinnedHostCert(string? remoteDeviceId, string? deviceCode)
    {
        if (_disposed) return false;
        lock (_identity.Sync)
        {
            return _identity.TrustedPeers.Any(p =>
                !string.IsNullOrEmpty(p.CertFingerprint) &&
                ((!string.IsNullOrEmpty(remoteDeviceId) && string.Equals(p.DeviceId, remoteDeviceId, StringComparison.Ordinal)) ||
                 (!string.IsNullOrEmpty(deviceCode) && string.Equals(p.DeviceCode, deviceCode, StringComparison.Ordinal))));
        }
    }

    private void EnsureHostRendezvous()
    {
        if (_disposed) return;
        string url, token, code;
        int port;
        CancellationToken ct;
        lock (_sync)
        {
            if (_listener == null || _hostCts == null || _hostRvLoop != null) return;
            url = _accountServerUrl;
            token = _accountToken;
            code = _accountDeviceCode;
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(code))
                return;
            port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            ct = _hostCts.Token;
        }
        string? brokerHost = RendezvousPunch.ResolveBrokerHost(url);
        if (string.IsNullOrEmpty(brokerHost)) return;
        var loop = new RendezvousHostLoop(
            brokerHost,
            RendezvousPunch.DefaultPort,
            () => { lock (_sync) return _accountToken; },
            () => { lock (_sync) return _accountDeviceCode; },
            () => port,
            tcp => { _ = Task.Run(() => HandleHostClientAsync(TransportConnection.ForTcp(tcp, "wan_direct", "tcp"), ct), CancellationToken.None); },
            msg => XingDuLogger.Shared.Info("RV", msg));
        UdpCrossNet.HostWorker? udpWorker = null;
        udpWorker = new UdpCrossNet.HostWorker(
            url,
            () => { lock (_sync) return _accountToken; },
            () => { lock (_sync) return _accountDeviceCode; },
            stream =>
            {
                string mode = stream.ViaRelay ? "wan_relay" : "wan_direct";
                string transport = stream.ViaRelay ? "relay" : "udp";
                string remote = stream.ViaRelay ? "relay" : $"udp sid={stream.SessionId:x}";
                _ = Task.Run(() => HandleHostClientAsync(new TransportConnection(stream, mode, transport, remote), ct), CancellationToken.None);
            },
            msg => XingDuLogger.Shared.Info("RV", msg));
        lock (_sync)
        {
            if (_listener == null || _hostCts == null || _hostRvLoop != null) return;
            _hostRvLoop = loop;
            _udpHostWorker = udpWorker;
        }
        loop.Start();
        udpWorker.Start();
        XingDuLogger.Shared.Info("RV", $"host rendezvous loop started broker={brokerHost}:{RendezvousPunch.DefaultPort} listenPort={port}");
    }

    public void StopHost()
    {
        StopHostInternal();
    }

    private void StopHostInternal()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        RendezvousHostLoop? rvLoop;
        UdpCrossNet.HostWorker? udpWorker;
        lock (_sync)
        {
            listener = _listener;
            _listener = null;
            cts = _hostCts;
            _hostCts = null;
            rvLoop = _hostRvLoop;
            _hostRvLoop = null;
            udpWorker = _udpHostWorker;
            _udpHostWorker = null;
            _cachedTopologyJson = null;
            _cachedAppsJson = null;
            _cachedScreenPowerJson = null;
        }
        rvLoop?.Dispose();
        udpWorker?.Dispose();
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        PeerChannel[] clients;
        lock (_clientsGate)
        {
            clients = _hostClients.ToArray();
            _hostClients.Clear();
        }
        foreach (var c in clients)
        {
            c.SilentClose = true;
            c.Dispose();
        }
        try { cts?.Dispose(); } catch { }
    }

    private void StartAdvertising(ushort port, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var udp = new UdpClient();
                udp.EnableBroadcast = true;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var announcement = new DiscoveryAnnouncement
                        {
                            App = "xingdu",
                            DeviceId = _identity.DeviceId,
                            DeviceName = _identity.DeviceName,
                            Os = "windows",
                            Port = port,
                            DeviceCode = _identity.DeviceCode,
                            EndpointId = _identity.EndpointId,
                            ProtocolVersion = 1,
                            Addresses = BridgeDiscovery.LocalIPv4Addresses()
                        };
                        var payload = JsonSerializer.SerializeToUtf8Bytes(announcement);
                        await udp.SendAsync(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, BridgeDiscovery.DiscoveryPort)).ConfigureAwait(false);
                        try
                        {
                            await udp.SendAsync(payload, payload.Length, new IPEndPoint(IPAddress.Loopback, BridgeDiscovery.DiscoveryPort)).ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                    catch
                    {
                    }
                    await Task.Delay(1200, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }, CancellationToken.None);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(120, ct).ConfigureAwait(false);
                continue;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }
            tcp.NoDelay = true;
            string mode = "lan";
            string transport = "lan";
            if (tcp.Client.RemoteEndPoint is IPEndPoint rep && !IsLanAddress(rep.Address))
            {
                mode = "wan_direct";
                transport = "tcp";
            }
            _ = Task.Run(() => HandleHostClientAsync(TransportConnection.ForTcp(tcp, mode, transport), ct), CancellationToken.None);
        }
    }

    private static bool IsLanAddress(IPAddress addr)
    {
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        if (IPAddress.IsLoopback(addr)) return true;
        if (addr.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = addr.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            return false;
        }
        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
            return addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal;
        return false;
    }

    private async Task HandleHostClientAsync(TransportConnection conn, CancellationToken hostCt)
    {
        if (ProtocolV2Feature.IsEnabled)
        {
            await HandleHostClientV2Async(conn, hostCt).ConfigureAwait(false);
            return;
        }
        SslStream? ssl = null;
        PeerChannel? channel = null;
        string deviceId = "";
        string deviceName = "Unknown";
        string deviceCode = "";
        string endpointId = "";
        try
        {
            ssl = new SslStream(conn.Stream, false);
            using (var authCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt))
            {
                authCts.CancelAfter(TimeSpan.FromSeconds(8));
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _identity.GetCertificate(),
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.None,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, authCts.Token).ConfigureAwait(false);

                var frame = await BridgeWire.ReadFrameAsync(ssl, 1 << 20, authCts.Token).ConfigureAwait(false);
                if (frame == null || frame[0] != BridgeWire.KindControl)
                {
                    return;
                }

                var (type, id, name, code, ep, pin, clientCertB64) = ParseAuthRequest(frame.AsSpan(1));
                if (!string.Equals(type, "auth", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                deviceId = id;
                deviceName = string.IsNullOrWhiteSpace(name) ? "Unknown" : name;
                deviceCode = code;
                endpointId = ep;

                bool pinMatches = !string.IsNullOrEmpty(pin) && string.Equals(pin, _hostPin, StringComparison.Ordinal);

                // 控制端设备证书（公钥）：首次 PIN 配对时登记指纹；此后可走「已信任设备免密」——本机发随机挑战、
                // 控制端用设备私钥签名、本机用已登记公钥验签。全程本地裁决，不依赖账号服务器。
                X509Certificate2? clientCert = null;
                string clientCertFp = "";
                if (!string.IsNullOrWhiteSpace(clientCertB64))
                {
                    try
                    {
                        byte[] rawCert = Convert.FromBase64String(clientCertB64);
                        if (rawCert.Length > 0 && rawCert.Length <= 8192)
                        {
                            clientCert = new X509Certificate2(rawCert);
                            clientCertFp = Convert.ToHexString(SHA256.HashData(rawCert)).ToLowerInvariant();
                        }
                    }
                    catch
                    {
                        clientCert = null;
                        clientCertFp = "";
                    }
                }

                async Task SendAuthErrAsync(string message)
                {
                    var err = BridgeWire.ControlFrameJson(JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["t"] = "auth_err",
                        ["error"] = message
                    }, BridgeWire.JsonOpts));
                    try { await BridgeWire.WriteFrameAsync(ssl, err, authCts.Token).ConfigureAwait(false); } catch { }
                }

                bool keyTrusted = false;
                if (!pinMatches && !_identity.RequirePinAlways && clientCert != null && !string.IsNullOrEmpty(clientCertFp))
                {
                    string? pinnedInboundFp = _identity.GetTrustedInboundFingerprint(deviceId);
                    if (!string.IsNullOrEmpty(pinnedInboundFp) &&
                        string.Equals(pinnedInboundFp, clientCertFp, StringComparison.OrdinalIgnoreCase))
                        keyTrusted = true;
                }
                if (!pinMatches && !keyTrusted)
                {
                    await SendAuthErrAsync("设备代码不存在或访问密码错误").ConfigureAwait(false);
                    return;
                }
                if (!pinMatches && keyTrusted)
                {
                    // 挑战-签名（本机本地验签）
                    byte[] nonce = RandomNumberGenerator.GetBytes(32);
                    var challenge = BridgeWire.ControlFrameJson(JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["t"] = "auth_challenge",
                        ["nonce"] = Convert.ToBase64String(nonce)
                    }, BridgeWire.JsonOpts));
                    await BridgeWire.WriteFrameAsync(ssl, challenge, authCts.Token).ConfigureAwait(false);
                    var signFrame = await BridgeWire.ReadFrameAsync(ssl, 1 << 16, authCts.Token).ConfigureAwait(false);
                    bool verified = false;
                    if (signFrame != null && signFrame[0] == BridgeWire.KindControl)
                    {
                        try
                        {
                            using var sdoc = JsonDocument.Parse(signFrame.AsSpan(1).ToArray());
                            var sroot = sdoc.RootElement;
                            string stype = sroot.TryGetProperty("t", out var tv) && tv.ValueKind == JsonValueKind.String ? tv.GetString() ?? "" : "";
                            string sigB64 = sroot.TryGetProperty("signature", out var sv) && sv.ValueKind == JsonValueKind.String ? sv.GetString() ?? "" : "";
                            if (string.Equals(stype, "auth_sign", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(sigB64))
                            {
                                byte[] sig = Convert.FromBase64String(sigB64);
                                using var rsaPub = clientCert!.GetRSAPublicKey();
                                if (rsaPub != null)
                                    verified = rsaPub.VerifyData(nonce, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                            }
                        }
                        catch
                        {
                            verified = false;
                        }
                    }
                    if (!verified)
                    {
                        XingDuLogger.Shared.Warn("SEC", $"key-auth failed device={deviceId}");
                        await SendAuthErrAsync("设备密钥校验失败").ConfigureAwait(false);
                        return;
                    }
                    XingDuLogger.Shared.Info("SEC", $"key-auth ok device={deviceId} fp={clientCertFp[..Math.Min(8, clientCertFp.Length)]}");
                }

                string certFp = clientCertFp;
                if (string.IsNullOrEmpty(certFp))
                {
                    try
                    {
                        if (ssl.RemoteCertificate != null)
                            certFp = Convert.ToHexString(SHA256.HashData(ssl.RemoteCertificate.GetRawCertData())).ToLowerInvariant();
                    }
                    catch
                    {
                    }
                }
                clientCert?.Dispose();
                _identity.RecordTrusted(deviceId, deviceName, certFp, deviceCode, endpointId, allowInbound: true);

                channel = new PeerChannel(conn, ssl)
                {
                    Name = deviceName,
                    DeviceId = deviceId,
                    LinkMode = conn.LinkMode,
                    LinkTransport = conn.LinkTransport
                };
                channel.StartSender();

                var authOk = BridgeWire.ControlFrameJson(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["t"] = "auth_ok",
                    ["device_id"] = _identity.DeviceId,
                    ["device_name"] = _identity.DeviceName,
                    ["device_code"] = _identity.DeviceCode,
                    ["endpoint_id"] = _identity.EndpointId,
                    ["os"] = "windows"
                }, BridgeWire.JsonOpts));
                channel.Send(authOk);

                string? topologyJson, appsJson, powerJson;
                lock (_sync)
                {
                    topologyJson = _cachedTopologyJson;
                    appsJson = _cachedAppsJson;
                    powerJson = _cachedScreenPowerJson;
                }
                if (!string.IsNullOrEmpty(topologyJson))
                    channel.Send(BridgeWire.ControlFrameJson(topologyJson));
                if (!string.IsNullOrEmpty(appsJson))
                    channel.Send(BridgeWire.ControlFrameJson(appsJson));
                if (!string.IsNullOrEmpty(powerJson))
                    channel.Send(BridgeWire.ControlFrameJson(powerJson));

                SendHostLinkState(channel, conn);
                XingDuLogger.Shared.Info("RV", $"session transport mode={conn.LinkMode} transport={conn.LinkTransport} remote={conn.RemoteEndpoint} rtt={conn.RttMs}ms");

                if (conn.IsUdp)
                {
                    int lastBucket = BudgetBucket(conn.RttMs);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            while (!hostCt.IsCancellationRequested && !channel.IsDisposed)
                            {
                                await Task.Delay(3000, hostCt).ConfigureAwait(false);
                                if (channel.IsDisposed) break;
                                int bucket = BudgetBucket(conn.RttMs);
                                if (bucket != lastBucket)
                                {
                                    lastBucket = bucket;
                                    SendHostLinkState(channel, conn);
                                }
                            }
                        }
                        catch
                        {
                        }
                    }, CancellationToken.None);
                }

                lock (_clientsGate) _hostClients.Add(channel);
                OnStatus?.Invoke($"client connected: {deviceName}");
            }

            // Read loop
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt))
            {
                var hostRateLimiter = new TokenBucketRateLimiter();
                while (!readCts.IsCancellationRequested)
                {
                    var frame = await BridgeWire.ReadFrameAsync(ssl, 32 << 20, readCts.Token, "v1-host").ConfigureAwait(false);
                    if (frame == null) break;
                    if (frame[0] == BridgeWire.KindControl)
                    {
                        DispatchHostControl(frame.AsSpan(1), hostRateLimiter);
                    }
                    else if (ProtocolV2Feature.IsEnabled && frame[0] == BridgeWire.KindControlV2)
                    {
                        DispatchHostV2Control(frame.AsSpan(1), hostRateLimiter);
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            bool notify = false;
            if (channel != null)
            {
                lock (_clientsGate) _hostClients.Remove(channel);
                notify = !channel.SilentClose && !hostCt.IsCancellationRequested && !_disposed;
                channel.Dispose();
            }
            else
            {
                try { ssl?.Dispose(); } catch { }
                try { conn.Dispose(); } catch { }
            }
            if (notify)
            {
                OnStatus?.Invoke($"client disconnected: {deviceName}");
            }
        }
    }

    private static (string Type, string DeviceId, string DeviceName, string DeviceCode, string EndpointId, string Pin, string ClientCertB64) ParseAuthRequest(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray());
            var root = doc.RootElement;
            string Get(string key)
                => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            return (Get("t"), Get("device_id"), Get("device_name"), Get("device_code"), Get("endpoint_id"), Get("pin"), Get("cert"));
        }
        catch
        {
            return ("", "", "", "", "", "", "");
        }
    }

    internal void SetProtocolWarnSinkForTests(Action<string>? sink)
    {
        _protocolWarnings.SetSinkForTests(sink);
        _protocolRateLimitLogs.SetSinkForTests(sink);
    }

    internal void DispatchHostControl(ReadOnlySpan<byte> utf8Json, TokenBucketRateLimiter? rateLimiter = null)
    {
        if (rateLimiter != null && !rateLimiter.TryConsume())
        {
            _protocolRateLimitLogs.Warn("rate_limited", $"v1 host control dropped bytes={utf8Json.Length}");
            return;
        }
        ControlEventMessage? msg;
        try
        {
            msg = JsonSerializer.Deserialize<ControlEventMessage>(utf8Json);
        }
        catch (Exception ex)
        {
            _protocolWarnings.Warn("malformed_json", $"v1 host control rejected bytes={utf8Json.Length} err={ex.GetType().Name}");
            return;
        }
        if (msg == null) return;
        if (string.Equals(msg.Type, "auth", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(msg.Type, "auth_ok", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(msg.Type, "auth_err", StringComparison.OrdinalIgnoreCase))
            return;
        if (string.Equals(msg.Type, "ping", StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            OnControlEvent?.Invoke(msg);
        }
        catch (Exception ex)
        {
            _protocolWarnings.Warn("handler_error", $"v1 host control handler failed err={ex.GetType().Name}");
        }
    }

    private static int BudgetBucket(int rttMs)
        => rttMs >= 220 ? 2 : rttMs >= 120 ? 1 : 0;

    private static RelayStreamBudget? BudgetForRtt(int rttMs)
        => rttMs >= 220 ? new RelayStreamBudget(1280, 20, 2000)
         : rttMs >= 120 ? new RelayStreamBudget(1280, 25, 3000)
         : new RelayStreamBudget(1280, 30, 4000);

    private void SendHostLinkState(PeerChannel channel, TransportConnection conn)
    {
        int rtt = conn.RttMs;
        var linkQuality = new ControlEventMessage
        {
            Type = "link_quality",
            LinkMode = channel.LinkMode,
            LinkTransport = channel.LinkTransport,
            RttMs = (uint)Math.Max(0, rtt),
            PeerOs = "windows"
        };
        channel.Send(BridgeWire.ControlFrame(linkQuality));
        try { OnControlEvent?.Invoke(linkQuality); } catch { }
        if (conn.IsRelay)
        {
            var budget = BudgetForRtt(rtt);
            if (budget != null)
            {
                var relayBudget = new ControlEventMessage
                {
                    Type = "relay_budget",
                    MaxLongEdge = (uint)budget.MaxLongEdge,
                    MaxFps = (uint)budget.MaxFps,
                    MaxBitrateKbps = (uint)budget.MaxBitrateKbps
                };
                channel.Send(BridgeWire.ControlFrame(relayBudget));
                try { OnControlEvent?.Invoke(relayBudget); } catch { }
                XingDuLogger.Shared.Info("RELAY", $"host mode=relay limit={budget.MaxBitrateKbps}kbps max_long_edge={budget.MaxLongEdge} max_fps={budget.MaxFps} rtt={rtt}ms");
            }
        }
    }

    // ------------------------------------------------------------------
    // Client mode
    // ------------------------------------------------------------------

    public bool ConnectClient(string hostIp, ushort port, string pin)
    {
        if (_disposed) return false;
        return ConnectSmart(hostIp, port, pin);
    }

    public bool ConnectSmart(string target, ushort defaultPort, string pin)
    {
        if (_disposed) return false;
        DisconnectInternal();
        _ = Task.Run(() => RunClientConnectAsync(target, defaultPort, pin ?? ""), CancellationToken.None);
        return true;
    }

    private async Task RunClientConnectAsync(string target, ushort defaultPort, string pin)
    {
        if (ProtocolV2Feature.IsEnabled)
        {
            await RunClientConnectV2Async(target, defaultPort, pin).ConfigureAwait(false);
            return;
        }
        TransportConnection? conn = null;
        SslStream? ssl = null;
        PeerChannel? channel = null;
        bool connected = false;
        try
        {
            conn = await ConnectTargetAsync(target, defaultPort, CancellationToken.None).ConfigureAwait(false);
            using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            {
                ssl = new SslStream(conn.Stream, false, (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "xingdu.local",
                    EnabledSslProtocols = SslProtocols.None,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, connectCts.Token).ConfigureAwait(false);

                string clientCertB64 = "";
                try
                {
                    // 本机设备证书（公钥部分）：被控端首次 PIN 配对时登记指纹，之后可挑战-签名免密
                    clientCertB64 = Convert.ToBase64String(_identity.GetCertificate().Export(X509ContentType.Cert));
                }
                catch
                {
                }
                var authJson = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["t"] = "auth",
                    ["device_id"] = _identity.DeviceId,
                    ["device_name"] = _identity.DeviceName,
                    ["device_code"] = _identity.DeviceCode,
                    ["endpoint_id"] = _identity.EndpointId,
                    ["os"] = "windows",
                    ["app"] = "xingdu",
                    ["pin"] = pin,
                    ["cert"] = clientCertB64
                }, BridgeWire.JsonOpts);
                await BridgeWire.WriteFrameAsync(ssl, BridgeWire.ControlFrameJson(authJson), connectCts.Token).ConfigureAwait(false);

                string rType = "", rError = "", hostName = "", hostDeviceId = "", hostCode = "", hostEndpoint = "";
                for (int round = 0; round < 4; round++)
                {
                    var resp = await BridgeWire.ReadFrameAsync(ssl, 1 << 20, connectCts.Token).ConfigureAwait(false);
                    if (resp == null || resp[0] != BridgeWire.KindControl)
                    {
                        OnStatus?.Invoke("connect failed: 握手失败");
                        return;
                    }
                    rType = "";
                    try
                    {
                        using var doc = JsonDocument.Parse(resp.AsSpan(1).ToArray());
                        var root = doc.RootElement;
                        string Get(string key)
                            => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                        rType = Get("t");
                        rError = Get("error");
                        hostName = Get("device_name");
                        hostDeviceId = Get("device_id");
                        hostCode = Get("device_code");
                        hostEndpoint = Get("endpoint_id");
                        if (string.Equals(rType, "auth_challenge", StringComparison.OrdinalIgnoreCase))
                        {
                            // 设备密钥免密：对挑战 nonce 用本机设备私钥签名
                            byte[] nonce = Convert.FromBase64String(Get("nonce"));
                            byte[] sig;
                            using (var rsaPriv = _identity.GetCertificate().GetRSAPrivateKey())
                            {
                                if (rsaPriv == null)
                                {
                                    OnStatus?.Invoke("connect failed: 设备密钥不可用");
                                    return;
                                }
                                sig = rsaPriv.SignData(nonce, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                            }
                            var signJson = JsonSerializer.Serialize(new Dictionary<string, object?>
                            {
                                ["t"] = "auth_sign",
                                ["signature"] = Convert.ToBase64String(sig)
                            }, BridgeWire.JsonOpts);
                            await BridgeWire.WriteFrameAsync(ssl, BridgeWire.ControlFrameJson(signJson), connectCts.Token).ConfigureAwait(false);
                            continue;
                        }
                    }
                    catch
                    {
                    }
                    break;
                }

                if (!string.Equals(rType, "auth_ok", StringComparison.OrdinalIgnoreCase))
                {
                    OnStatus?.Invoke($"connect failed: {(string.IsNullOrWhiteSpace(rError) ? "设备代码不存在或访问密码错误" : rError)}");
                    return;
                }

                if (string.IsNullOrWhiteSpace(hostName))
                    hostName = conn.RemoteEndpoint;
                string certFp = "";
                try
                {
                    if (ssl.RemoteCertificate != null)
                        certFp = Convert.ToHexString(SHA256.HashData(ssl.RemoteCertificate.GetRawCertData())).ToLowerInvariant();
                }
                catch
                {
                }

                // 证书指纹钉扎（TOFU）：首次记录，之后必须一致，否则视为中间人并拒绝连接
                string? pinnedFp = _identity.GetTrustedFingerprint(hostDeviceId);
                if (!string.IsNullOrEmpty(pinnedFp) && !string.Equals(pinnedFp, certFp, StringComparison.OrdinalIgnoreCase))
                {
                    XingDuLogger.Shared.Warn("SEC", $"cert fingerprint mismatch device={hostDeviceId} pinned={pinnedFp[..Math.Min(8, pinnedFp.Length)]} got={certFp[..Math.Min(8, certFp.Length)]}");
                    OnStatus?.Invoke("connect failed: 对端证书指纹不匹配（可能存在中间人攻击）");
                    return;
                }

                channel = new PeerChannel(conn, ssl)
                {
                    Name = hostName,
                    DeviceId = hostDeviceId,
                    LinkMode = conn.LinkMode,
                    LinkTransport = conn.LinkTransport
                };
                channel.StartSender();
                XingDuLogger.Shared.Info("RV", $"client transport mode={conn.LinkMode} transport={conn.LinkTransport} remote={conn.RemoteEndpoint} rtt={conn.RttMs}ms");
                lock (_sync)
                {
                    _client = channel;
                    _activePeerId = hostDeviceId;
                }
                connected = true;
                // TOFU 证书指纹钉扎与「是否保存密码 / 临时会话」解耦：认证成功即记录，供后续免密配对与中间人校验使用
                _identity.RecordTrusted(hostDeviceId, hostName, certFp, hostCode, hostEndpoint, allowInbound: false);
                OnStatus?.Invoke($"connected to host: {hostName}");
            }

            while (!channel.CancellationToken.IsCancellationRequested)
            {
                var frame = await BridgeWire.ReadFrameAsync(ssl, 32 << 20, channel.CancellationToken).ConfigureAwait(false);
                if (frame == null) break;
                DispatchClientFrame(frame);
            }
        }
        catch (Exception ex)
        {
            if (!connected)
            {
                OnStatus?.Invoke($"connect failed: {ClassifyConnectError(ex)}");
            }
        }
        finally
        {
            if (!connected)
            {
                try { ssl?.Dispose(); } catch { }
                try { conn?.Dispose(); } catch { }
            }
            else
            {
                bool silent;
                lock (_sync)
                {
                    silent = channel?.SilentClose ?? true;
                    if (channel != null && ReferenceEquals(_client, channel))
                    {
                        _client = null;
                        _activePeerId = "";
                    }
                }
                channel?.Dispose();
                if (!silent && !_disposed)
                    OnStatus?.Invoke("disconnected from host");
            }
        }
    }

    private static string ClassifyConnectError(Exception ex)
    {
        return ex switch
        {
            SocketException se when se.SocketErrorCode == SocketError.ConnectionRefused => "连接被拒绝",
            SocketException se when se.SocketErrorCode == SocketError.TimedOut => "连接超时",
            OperationCanceledException => "连接超时",
            AuthenticationException => "安全握手失败",
            InvalidOperationException ioe when !string.IsNullOrWhiteSpace(ioe.Message) => ioe.Message,
            _ => "无法连接到目标设备"
        };
    }

    /// <summary>
    /// 建立到目标的 TCP 连接：IP / DNS / 局域网设备码 / 跨网设备码（账号服务端点直连 + 信令服务器打洞）。
    /// </summary>
    private async Task<TransportConnection> ConnectTargetAsync(string target, ushort defaultPort, CancellationToken ct)
    {
        string raw = (target ?? "").Trim();
        ushort port = defaultPort == 0 ? (ushort)39481 : defaultPort;
        string digits = new string(raw.Where(char.IsDigit).ToArray());
        bool isCode = digits.Length == 9 && raw.All(c => char.IsDigit(c) || char.IsWhiteSpace(c) || c == '-');
        if (isCode)
        {
            // 路线缓存：上次成功连接的传输路径直接复用，跳过局域网发现等待与已知不可达的公网直连探测
            var cached = GetCachedDialRoute(digits);
            if (cached != null)
            {
                var fast = await TryConnectCachedRouteAsync(cached, digits, port, ct).ConfigureAwait(false);
                if (fast != null)
                {
                    XingDuLogger.Shared.Info("RV", $"route cache hit kind={cached.Kind} code={digits}");
                    return fast;
                }
                RemoveCachedDialRoute(digits);
                XingDuLogger.Shared.Info("RV", $"route cache invalid kind={cached.Kind} code={digits}, fallback to full flow");
            }
            BridgeDiscovery.EnsureListener();
            for (int attempt = 0; attempt < 12; attempt++)
            {
                var peer = BridgeDiscovery.LookupByCode(digits);
                if (peer != null && IPAddress.TryParse(peer.PreferredIp, out var peerIp))
                {
                    int peerPort = peer.Port == 0 ? port : peer.Port;
                    var lanTcp = await ConnectTcpAsync(peerIp, peerPort, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                    CacheDialRoute(digits, "lan", peerIp.ToString(), peerPort);
                    return TransportConnection.ForTcp(lanTcp, "lan", "lan");
                }
                if (attempt < 11) await Task.Delay(250, ct).ConfigureAwait(false);
            }
            var cross = await ConnectCrossNetworkAsync(digits, ct).ConfigureAwait(false);
            if (cross != null) return cross;
            throw new InvalidOperationException("设备代码不存在或访问密码错误");
        }
        var resolved = await ResolveTargetAsync(raw, defaultPort).ConfigureAwait(false);
        var tcp = await ConnectTcpAsync(resolved.Ip, resolved.Port, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        return IsLanAddress(resolved.Ip)
            ? TransportConnection.ForTcp(tcp, "lan", "lan")
            : TransportConnection.ForTcp(tcp, "wan_direct", "tcp");
    }

    private sealed class CachedDialRoute
    {
        public string Kind { get; init; } = "";
        public string Host { get; init; } = "";
        public int Port { get; init; }
    }

    private CachedDialRoute? GetCachedDialRoute(string digits)
    {
        lock (_sync)
            return _dialRoutes.TryGetValue(digits, out var route) ? route : null;
    }

    private void CacheDialRoute(string digits, string kind, string host = "", int port = 0)
    {
        lock (_sync)
            _dialRoutes[digits] = new CachedDialRoute { Kind = kind, Host = host, Port = port };
        XingDuLogger.Shared.Info("RV", $"route cache saved kind={kind} code={digits} endpoint={host}:{port}");
    }

    private void RemoveCachedDialRoute(string digits)
    {
        lock (_sync)
            _dialRoutes.Remove(digits);
    }

    /// <summary>
    /// 命中路线缓存时的快速重连：只做上一次成功路径，并且对易变地址（局域网 IP / 公网端口映射）
    /// 先校验最新地址再拨号；失败返回 null 由上层回退到完整发现流程并重新学习路线。
    /// </summary>
    private async Task<TransportConnection?> TryConnectCachedRouteAsync(CachedDialRoute route, string digits, ushort defaultPort, CancellationToken ct)
    {
        try
        {
            switch (route.Kind)
            {
                case "lan":
                {
                    // 局域网 IP 可能随 DHCP 变化：以发现表中的最新公告为准
                    BridgeDiscovery.EnsureListener();
                    var peer = BridgeDiscovery.LookupByCode(digits);
                    if (peer == null || !IPAddress.TryParse(peer.PreferredIp, out var peerIp)) return null;
                    int peerPort = peer.Port == 0 ? defaultPort : peer.Port;
                    var lanTcp = await ConnectTcpAsync(peerIp, peerPort, TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
                    return TransportConnection.ForTcp(lanTcp, "lan", "lan");
                }
                case "wan_direct_tcp":
                {
                    // 公网端点可能随端口映射/宽带重拨变化：先与账号服务核对端点一致再直连
                    string serverUrl, token;
                    lock (_sync)
                    {
                        serverUrl = _accountServerUrl;
                        token = _accountToken;
                    }
                    if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token)) return null;
                    var devices = await new AccountApiClient().GetDevicesAsync(serverUrl, token).ConfigureAwait(false);
                    if (!devices.Ok) return null;
                    var match = devices.Devices.FirstOrDefault(d =>
                        new string((d.DeviceCode ?? "").Where(char.IsDigit).ToArray()) == digits);
                    if (match == null || !match.Online) return null;
                    if (!string.Equals(match.WanIp, route.Host, StringComparison.OrdinalIgnoreCase) || match.LanPort != route.Port) return null;
                    if (!IPAddress.TryParse(match.WanIp, out var wanIp)) return null;
                    var direct = await ConnectTcpAsync(wanIp, match.LanPort, TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
                    return TransportConnection.ForTcp(direct, "wan_direct", "tcp");
                }
                case "udp":
                {
                    // 可靠 UDP 每次都会向信令服务器重新查询对端最新端点，天然适配 NAT 变化
                    return await TryConnectUdpAsync(digits, ct).ConfigureAwait(false);
                }
                case "punch":
                {
                    string serverUrl, token;
                    lock (_sync)
                    {
                        serverUrl = _accountServerUrl;
                        token = _accountToken;
                    }
                    if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token)) return null;
                    string? brokerHost = RendezvousPunch.ResolveBrokerHost(serverUrl);
                    if (string.IsNullOrEmpty(brokerHost)) return null;
                    var punched = await RendezvousPunch.ClientPunchAsync(
                            brokerHost!, RendezvousPunch.DefaultPort, token, digits, ct,
                            msg => XingDuLogger.Shared.Info("RV", msg))
                        .ConfigureAwait(false);
                    if (punched == null) return null;
                    return TransportConnection.ForTcp(punched, "wan_direct", "tcp");
                }
                default:
                    return null;
            }
        }
        catch (Exception ex)
        {
            XingDuLogger.Shared.Info("RV", $"route cache dial failed kind={route.Kind}: {ex.Message}");
            return null;
        }
    }

    private async Task<TransportConnection?> TryConnectUdpAsync(string digits, CancellationToken ct)
    {
        string serverUrl, token;
        lock (_sync)
        {
            serverUrl = _accountServerUrl;
            token = _accountToken;
        }
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var udp = await UdpCrossNet.ClientConnectAsync(
                    serverUrl, token, digits,
                    () => { lock (_sync) return _accountToken; },
                    msg => XingDuLogger.Shared.Info("RV", msg), ct)
                .ConfigureAwait(false);
            if (udp != null)
            {
                XingDuLogger.Shared.Info("RV", $"udp path ok mode={udp.LinkMode} transport={udp.LinkTransport} remote={udp.RemoteEndpoint}");
                if (udp.LinkTransport == "relay")
                    XingDuLogger.Shared.Info("RELAY", $"client mode=relay limit=4000kbps max_long_edge=1280 max_fps=30 remote={udp.RemoteEndpoint}");
                return udp;
            }
        }
        catch (Exception ex)
        {
            XingDuLogger.Shared.Info("RV", "udp path error: " + ex.Message);
        }
        return null;
    }

    private static async Task<TcpClient> ConnectTcpAsync(IPAddress ip, int port, TimeSpan timeout, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            await tcp.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            try { tcp.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// 跨网连接（局域网发现未命中时）：
    /// 1) 账号服务 devices 返回目标设备的公网端点（wan_ip:lan_port）→ 先尝试直连（有端口映射 / 公网可达时最快）；
    /// 2) 否则走信令服务器交换 NAT 端点并两端同时外拨打洞；成功后 TLS 会话在直连 socket 上建立，流量不经服务器。
    /// </summary>
    private async Task<TransportConnection?> ConnectCrossNetworkAsync(string digits, CancellationToken ct)
    {
        string serverUrl, token;
        lock (_sync)
        {
            serverUrl = _accountServerUrl;
            token = _accountToken;
        }
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(token)) return null;

        AccountDeviceInfo? match = null;
        try
        {
            var devices = await new AccountApiClient().GetDevicesAsync(serverUrl, token).ConfigureAwait(false);
            if (devices.Ok)
                match = devices.Devices.FirstOrDefault(d =>
                    new string((d.DeviceCode ?? "").Where(char.IsDigit).ToArray()) == digits);
        }
        catch (Exception ex)
        {
            XingDuLogger.Shared.Info("RV", "account device lookup failed: " + ex.Message);
        }
        if (match == null) return null; // 账号下没有该设备码
        if (!match.Online)
            throw new InvalidOperationException("目标设备不在线");

        if (match.LanPort > 0 && !string.IsNullOrWhiteSpace(match.WanIp) && IPAddress.TryParse(match.WanIp, out var wanIp))
        {
            try
            {
                var direct = await ConnectTcpAsync(wanIp, match.LanPort, TimeSpan.FromSeconds(2.5), ct).ConfigureAwait(false);
                XingDuLogger.Shared.Info("RV", $"direct dial ok {match.WanIp}:{match.LanPort}");
                CacheDialRoute(digits, "wan_direct_tcp", match.WanIp, match.LanPort);
                return TransportConnection.ForTcp(direct, "wan_direct", "tcp");
            }
            catch (Exception ex)
            {
                XingDuLogger.Shared.Info("RV", $"direct dial failed {match.WanIp}:{match.LanPort}: {ex.Message}");
            }
        }

        // 跨网主路径：可靠 UDP 打洞直连，打洞失败自动切换服务器中继兜底（同一 UDP 通道）。
        var udp = await TryConnectUdpAsync(digits, ct).ConfigureAwait(false);
        if (udp != null)
        {
            CacheDialRoute(digits, "udp");
            return udp;
        }

        // 兼容旧路径：TCP 信令打洞（对部分非对称 NAT 环境仍可能生效）。
        string? brokerHost = RendezvousPunch.ResolveBrokerHost(serverUrl);
        if (!string.IsNullOrEmpty(brokerHost))
        {
            var punched = await RendezvousPunch.ClientPunchAsync(
                    brokerHost, RendezvousPunch.DefaultPort, token, digits, ct,
                    msg => XingDuLogger.Shared.Info("RV", msg))
                .ConfigureAwait(false);
            if (punched != null)
            {
                XingDuLogger.Shared.Info("RV", $"punch ok broker={brokerHost}:{RendezvousPunch.DefaultPort}");
                CacheDialRoute(digits, "punch");
                return TransportConnection.ForTcp(punched, "wan_direct", "tcp");
            }
            XingDuLogger.Shared.Info("RV", "punch failed");
        }
        throw new InvalidOperationException("跨网直连失败：对端网络受限或未在信令服务器登记");
    }

    private async Task<(IPAddress Ip, ushort Port)> ResolveTargetAsync(string target, ushort defaultPort)
    {
        string raw = (target ?? "").Trim();
        ushort port = defaultPort == 0 ? (ushort)39481 : defaultPort;
        // 仅当输入形如 IP 字面量（IPv4 含点 / IPv6 含冒号）才按 IP 解析：
        // 9 位纯数字设备码会被 IPAddress.TryParse 当成整数 IPv4（如 "983866099" -> 58.164.154.243），
        // 否则会被误连到公网错误地址并超时。
        if ((raw.Contains('.') || raw.Contains(':')) && IPAddress.TryParse(raw, out var ip))
            return (ip, port);

        string digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length == 9 && raw.All(c => char.IsDigit(c) || char.IsWhiteSpace(c) || c == '-'))
        {
            BridgeDiscovery.EnsureListener();
            for (int attempt = 0; attempt < 12; attempt++)
            {
                var peer = BridgeDiscovery.LookupByCode(digits);
                if (peer != null && IPAddress.TryParse(peer.PreferredIp, out var peerIp))
                    return (peerIp, peer.Port == 0 ? port : peer.Port);
                if (attempt < 11) await Task.Delay(250).ConfigureAwait(false);
            }
            throw new InvalidOperationException("设备代码不存在或访问密码错误");
        }

        var byEndpoint = BridgeDiscovery.LookupByEndpoint(raw);
        if (byEndpoint != null && IPAddress.TryParse(byEndpoint.PreferredIp, out var epIp))
            return (epIp, byEndpoint.Port == 0 ? port : byEndpoint.Port);

        var addresses = await Dns.GetHostAddressesAsync(raw).ConfigureAwait(false);
        var v4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        if (v4 != null) return (v4, port);
        throw new InvalidOperationException("无法解析目标地址");
    }

    internal void DispatchClientFrame(byte[] frame)
    {
        if (frame == null || frame.Length == 0)
        {
            _protocolWarnings.Warn("empty_frame", "client frame rejected bytes=0");
            return;
        }
        switch (frame[0])
        {
            case BridgeWire.KindControl:
            {
                if (!_clientControlRateLimiter.TryConsume())
                {
                    _protocolRateLimitLogs.Warn("rate_limited", $"v1 client control dropped bytes={frame.Length}");
                    return;
                }
                ControlEventMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<ControlEventMessage>(frame.AsSpan(1));
                }
                catch (Exception ex)
                {
                    _protocolWarnings.Warn("malformed_json", $"v1 client control rejected bytes={frame.Length - 1} err={ex.GetType().Name}");
                    return;
                }
                if (msg == null) return;
                if (string.Equals(msg.Type, "auth_ok", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(msg.Type, "auth_err", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(msg.Type, "ping", StringComparison.OrdinalIgnoreCase))
                    return;
                try
                {
                    OnControlEvent?.Invoke(msg);
                }
                catch (Exception ex)
                {
                    _protocolWarnings.Warn("handler_error", $"v1 client control handler failed err={ex.GetType().Name}");
                }
                break;
            }
            case BridgeWire.KindVideo:
            {
                var pkt = BridgeWire.ParseVideoFrame(frame);
                if (pkt != null) OnVideoFrame?.Invoke(pkt);
                break;
            }
            case BridgeWire.KindAudio:
            {
                var pkt = BridgeWire.ParseAudioFrame(frame);
                if (pkt != null) OnAudioFrame?.Invoke(pkt);
                break;
            }
            case BridgeWire.KindControlV2:
            {
                if (!ProtocolV2Feature.IsEnabled) break;
                DispatchClientV2Control(frame.AsSpan(1));
                break;
            }
        }
    }

    public void Disconnect()
    {
        DisconnectInternal();
    }

    private void DisconnectInternal()
    {
        PeerChannel? client;
        lock (_sync)
        {
            client = _client;
            _client = null;
            _activePeerId = "";
        }
        if (client != null)
        {
            client.SilentClose = true;
            client.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Host outbound (broadcast) / client outbound helpers
    // ------------------------------------------------------------------

    private bool HasHostClients
    {
        get
        {
            lock (_clientsGate) return _hostClients.Count > 0;
        }
    }

    private void BroadcastFrame(byte[] frame)
    {
        PeerChannel[] clients;
        lock (_clientsGate) clients = _hostClients.ToArray();
        foreach (var c in clients)
            c.Send(frame);
    }

    private void BroadcastLatestFrame(byte[] frame)
    {
        PeerChannel[] clients;
        lock (_clientsGate) clients = _hostClients.ToArray();
        foreach (var c in clients)
            c.SendLatest(frame);
    }

    private void SendToClientOrHost(ControlEventMessage msg)
    {
        bool hostSide = HasHostClients;
        if (hostSide)
        {
            BroadcastFrame(BridgeWire.ControlFrame(msg));
            return;
        }
        PeerChannel? client;
        lock (_sync) client = _client;
        if (client != null)
            client.Send(BridgeWire.ControlFrame(msg));
    }

    private void SendClientEvent(ControlEventMessage msg)
    {
        PeerChannel? client;
        lock (_sync) client = _client;
        if (client != null)
            client.Send(BridgeWire.ControlFrame(msg));
    }

    // ------------------------------------------------------------------
    // Host → Client payloads
    // ------------------------------------------------------------------

    public void SendVideoFrame(byte codec, byte flags, uint windowId, ulong timestampUs, ushort width, ushort height, ReadOnlySpan<byte> data)
    {
        if (_disposed || data.IsEmpty || !HasHostClients) return;
        var frame = BridgeWire.VideoFrame(codec, flags, windowId, timestampUs, width, height, data);
        BroadcastLatestFrame(frame);
    }

    public void SendAudioFrame(byte codec, byte flags, byte channels, uint sampleRate, ulong timestampUs, ReadOnlySpan<byte> data)
    {
        if (_disposed || data.IsEmpty || !HasHostClients) return;
        var frame = BridgeWire.AudioFrame(codec, flags, channels, sampleRate, timestampUs, data);
        BroadcastLatestFrame(frame);
    }

    public void SendWindowTopology(IReadOnlyList<WindowTopologyItem> items)
    {
        if (_disposed) return;
        var msg = new ControlEventMessage
        {
            Type = "window_topology",
            Windows = items?.ToList() ?? new List<WindowTopologyItem>()
        };
        var json = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(msg, BridgeWire.JsonOpts));
        lock (_sync) _cachedTopologyJson = json;
        BroadcastFrame(BridgeWire.ControlFrame(msg));
    }

    public void SendAppList(IReadOnlyList<RemoteAppSummary> apps)
    {
        if (_disposed) return;
        var msg = new ControlEventMessage
        {
            Type = "list_apps_resp",
            Apps = apps?.ToList() ?? new List<RemoteAppSummary>()
        };
        var json = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(msg, BridgeWire.JsonOpts));
        lock (_sync) _cachedAppsJson = json;
        BroadcastFrame(BridgeWire.ControlFrame(msg));
    }

    public void SendCursorUpdate(string kind)
    {
        if (_disposed) return;
        if (HasHostClients)
        {
            BroadcastFrame(BridgeWire.ControlFrame(new ControlEventMessage { Type = "cursor", Kind = kind }));
        }
        else
        {
            SendClientEvent(new ControlEventMessage { Type = "cursor", Kind = kind });
        }
    }

    public void SendClipboardText(string hash, string text)
    {
        if (_disposed) return;
        SendToClientOrHost(new ControlEventMessage
        {
            Type = "clipboard_sync",
            ContentHash = hash,
            ClipKind = 0,
            Text = text
        });
    }

    public void SendClipboardImage(string hash, string mimeType, byte[] data)
    {
        if (_disposed || data == null || data.Length == 0) return;
        SendToClientOrHost(new ControlEventMessage
        {
            Type = "clipboard_sync",
            ContentHash = hash,
            ClipKind = 1,
            MimeType = mimeType,
            ImageB64 = Convert.ToBase64String(data)
        });
    }

    public void SendNotification(string bundleId, string title, string subtitle, string body, ulong? timestampMs = null)
    {
        if (_disposed) return;
        BroadcastFrame(BridgeWire.ControlFrame(new ControlEventMessage
        {
            Type = "notification",
            AppBundleId = bundleId,
            Title = title,
            Subtitle = subtitle,
            Body = body
        }));
    }

    public void SendBadgeUpdate(string bundleId, string badgeText)
    {
        if (_disposed) return;
        BroadcastFrame(BridgeWire.ControlFrame(new ControlEventMessage
        {
            Type = "badge_update",
            AppBundleId = bundleId,
            BadgeText = badgeText
        }));
    }

    public void SendHostScreenPowerState(bool supported, bool allowedByHost, bool physicalLan, bool screenOffActive, string statusHint = "")
    {
        if (_disposed) return;
        var msg = new ControlEventMessage
        {
            Type = "host_screen_power_state",
            Supported = supported,
            AllowedByHost = allowedByHost,
            PhysicalLan = physicalLan,
            ScreenOffActive = screenOffActive,
            StatusHint = statusHint
        };
        var json = Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(msg, BridgeWire.JsonOpts));
        lock (_sync) _cachedScreenPowerJson = json;
        BroadcastFrame(BridgeWire.ControlFrame(msg));
    }

    // ------------------------------------------------------------------
    // Client → Host events
    // ------------------------------------------------------------------

    public void SendAudioControl(bool enabled, bool muteHost)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage { Type = "audio_control", AudioEnabled = enabled, MuteHost = muteHost });
    }

    public void SendStreamQuality(uint qualityMode = 0, uint maxLongEdge = 0, uint maxFps = 0, uint maxBitrateKbps = 0, bool preferHevc = false, bool hevcUnsupported = false)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage
        {
            Type = "stream_quality",
            QualityMode = qualityMode,
            MaxLongEdge = maxLongEdge,
            MaxFps = maxFps,
            MaxBitrateKbps = maxBitrateKbps,
            PreferHevc = preferHevc && !hevcUnsupported,
            HevcUnsupported = hevcUnsupported
        });
    }

    public void SendMouse(uint windowId, float x, float y, byte type, uint button = 0, uint clickCount = 1, uint modifiers = 0)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage
        {
            Type = "mouse",
            WindowId = windowId,
            X = x,
            Y = y,
            EventType = type,
            Button = button,
            ClickCount = clickCount,
            Modifiers = modifiers
        });
    }

    public void SendScroll(uint windowId, float x, float y, float deltaX, float deltaY, bool isContinuous, uint modifiers)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage
        {
            Type = "scroll",
            WindowId = windowId,
            X = x,
            Y = y,
            DeltaX = deltaX,
            DeltaY = deltaY,
            IsContinuous = isContinuous,
            Modifiers = modifiers
        });
    }

    public void SendKey(uint windowId, uint keyCode, bool isDown, bool isRepeat, uint modifiers)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage
        {
            Type = "key",
            WindowId = windowId,
            KeyCode = keyCode,
            IsDown = isDown,
            IsRepeat = isRepeat,
            Modifiers = modifiers
        });
    }

    public void SendTextCommit(uint windowId, string text)
    {
        if (_disposed || string.IsNullOrEmpty(text)) return;
        SendClientEvent(new ControlEventMessage { Type = "text_commit", WindowId = windowId, Text = text });
    }

    public void RequestKeyframe(uint windowId)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage { Type = "request_keyframe", WindowId = windowId });
    }

    public void SendResizeWindow(uint windowId, float width, float height)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage { Type = "resize_window", WindowId = windowId, Width = width, Height = height });
    }

    public void RequestAppList(bool includeInstalled = false)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage { Type = "list_apps_req", IncludeInstalled = includeInstalled });
    }

    public void StartRemoteSession(string bundleId, uint windowId = 0)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage { Type = "start_session", BundleId = bundleId, WindowId = windowId });
    }

    public void StopRemoteSession(uint windowId)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage { Type = "stop_session", WindowId = windowId });
    }

    public void SendHostScreenPowerRequest(bool screenOff)
    {
        if (_disposed) return;
        SendClientEvent(new ControlEventMessage { Type = "host_screen_power_req", ScreenOff = screenOff });
    }

    public void SendFileBlob(uint windowId, float x, float y, string localFilePath)
    {
        // Drag-and-drop file transfer over the new transport is not implemented yet.
    }

    public static void CancelIncomingBlob(string blobId)
    {
    }

    public int FsRequestJson(string requestJson) => -1;

    public int FsUploadFile(string transferId, string localPath, string remotePath, ulong offset = 0) => -1;

    public int FsDownloadFile(ulong reqId, string transferId, string remotePath, string localDestPath, ulong offset = 0) => -1;

    public int FsCancelTransfer(string transferId) => -1;

    public int TermOpen(uint termId, uint cols, uint rows, string shell = "", string cwd = "") => -1;

    public int TermWrite(uint termId, byte[] data) => -1;

    public int TermResize(uint termId, uint cols, uint rows) => -1;

    public int TermClose(uint termId) => -1;

    public int TermSendCredit(uint termId, uint creditBytes) => -1;

    // ------------------------------------------------------------------
    // Diagnostics / probing
    // ------------------------------------------------------------------

    public void ProbeDevicesOnline(IReadOnlyCollection<DeviceProbeQueryModel> queries)
    {
        if (_disposed || queries == null || queries.Count == 0) return;
        _ = Task.Run(async () =>
        {
            var results = new List<DeviceProbeResultModel>();
            foreach (var q in queries)
            {
                string target = (q.Target ?? "").Trim();
                string digits = new string(target.Where(char.IsDigit).ToArray());
                DiscoveredPeer? peer = digits.Length == 9 ? BridgeDiscovery.LookupByCode(digits) : BridgeDiscovery.LookupByEndpoint(target);
                if (peer != null)
                {
                    results.Add(new DeviceProbeResultModel
                    {
                        Id = q.Id,
                        Online = true,
                        Via = "lan",
                        RemoteName = peer.DeviceName
                    });
                    continue;
                }
                if ((target.Contains('.') || target.Contains(':')) && IPAddress.TryParse(target, out var ip))
                {
                    bool online = false;
                    try
                    {
                        using var tcp = new TcpClient();
                        var task = tcp.ConnectAsync(ip, 39481);
                        if (await Task.WhenAny(task, Task.Delay(700)).ConfigureAwait(false) == task && tcp.Connected)
                            online = true;
                    }
                    catch
                    {
                    }
                    results.Add(new DeviceProbeResultModel { Id = q.Id, Online = online, Via = online ? "direct" : "offline", RemoteName = "" });
                }
                else
                {
                    results.Add(new DeviceProbeResultModel { Id = q.Id, Online = false, Via = "offline", RemoteName = "" });
                }
            }
            try { OnProbeResults?.Invoke(results); } catch { }
        });
    }

    public void UpdateHostDiagState(uint activeStreams, uint targetFps, bool dynamicResEnabled, bool hasScreenPermission = true, bool hasInputPermission = true)
    {
    }

    public void CancelDiagnosis()
    {
    }

    public bool DiagnoseActiveSession(Action<string> onProgress, Action<LinkDiagReportModel> onResult) => false;

    public bool DiagnoseTarget(string target, ushort defaultPort, string pin, Action<string> onProgress, Action<LinkDiagReportModel> onResult) => false;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopHostInternal();
        DisconnectInternal();
    }

    // ------------------------------------------------------------------
    // Framed connection with asynchronous outbound queue
    // ------------------------------------------------------------------

    private sealed class PeerChannel : IDisposable
    {
        private readonly ConcurrentQueue<byte[]> _control = new();
        private readonly object _queueGate = new();
        private byte[]? _latestMedia;
        private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
        private readonly CancellationTokenSource _cts = new();
        private readonly TransportConnection _conn;
        private readonly SslStream _ssl;
        private int _disposed;

        public string Name { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public string LinkMode { get; set; } = "lan";
        public string LinkTransport { get; set; } = "lan";
        public bool SilentClose { get; set; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public CancellationToken CancellationToken => _cts.Token;

        public PeerChannel(TransportConnection conn, SslStream ssl)
        {
            _conn = conn;
            _ssl = ssl;
        }

        public void StartSender()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        await _signal.WaitAsync(_cts.Token).ConfigureAwait(false);
                        await DrainAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }, CancellationToken.None);
        }

        private async Task DrainAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                while (_control.TryDequeue(out var controlFrame))
                {
                    await BridgeWire.WriteFrameAsync(_ssl, controlFrame, _cts.Token).ConfigureAwait(false);
                }
                byte[]? media;
                lock (_queueGate)
                {
                    media = _latestMedia;
                    _latestMedia = null;
                }
                if (media != null)
                {
                    await BridgeWire.WriteFrameAsync(_ssl, media, _cts.Token).ConfigureAwait(false);
                    continue;
                }
                break;
            }
        }

        public void Send(byte[] frame)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_control.Count > 4096) _control.TryDequeue(out _);
            _control.Enqueue(frame);
            _signal.Release();
        }

        public void SendLatest(byte[] frame)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            lock (_queueGate)
            {
                _latestMedia = frame;
            }
            _signal.Release();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cts.Cancel(); } catch { }
            try { _ssl.Dispose(); } catch { }
            try { _conn.Dispose(); } catch { }
            try { _signal.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
