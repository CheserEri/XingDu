using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace XingDu.Shared;

/// <summary>
/// 跨网握手（T-06）：通过账号服务上的 TLS 信令端口（默认 39490）交换两端的 NAT 映射端点，
/// 随后两端从同一本地端口同时外拨完成直连（TCP 同时打开 / 打洞）。
/// 信令只交换地址（TLS 保护，令牌不明文出网），远控媒体与控制流量始终直连，不经过服务器中转。
/// </summary>
internal static class RendezvousPunch
{
    public const int DefaultPort = 39490;
    private const int HostPortMin = 39482;
    private const int HostPortMax = 39485;
    private const int ClientPortMin = 39486;
    private const int ClientPortMax = 39492;

    /// <summary>从账号服务 URL 解析信令服务器主机名。</summary>
    public static string? ResolveBrokerHost(string? accountServerUrl)
    {
        try
        {
            var uri = new Uri(AccountApiClient.NormalizeServerUrl(accountServerUrl));
            return string.IsNullOrWhiteSpace(uri.Host) ? null : uri.Host;
        }
        catch
        {
            return null;
        }
    }

    public static IPAddress? ResolveBrokerAddress(string? brokerHost)
    {
        if (string.IsNullOrWhiteSpace(brokerHost)) return null;
        if (IPAddress.TryParse(brokerHost, out var ip)) return ip;
        try
        {
            var list = Dns.GetHostAddresses(brokerHost);
            return list.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? list.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    internal static Socket CreateBoundSocket(out int localPort, int portMin = HostPortMin, int portMax = HostPortMax)
    {
        for (int p = portMin; p <= portMax; p++)
        {
            try
            {
                var s = NewReusableSocket();
                s.Bind(new IPEndPoint(IPAddress.Any, p));
                localPort = p;
                return s;
            }
            catch
            {
            }
        }
        var any = NewReusableSocket();
        any.Bind(new IPEndPoint(IPAddress.Any, 0));
        localPort = ((IPEndPoint)any.LocalEndPoint!).Port;
        return any;
    }

    private static Socket CreateBoundSocketExact(int localPort)
    {
        var s = NewReusableSocket();
        s.Bind(new IPEndPoint(IPAddress.Any, localPort));
        return s;
    }

    private static Socket NewReusableSocket()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.NoDelay = true;
        return s;
    }

    internal static bool ConnectWithTimeout(Socket socket, IPAddress ip, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            socket.ConnectAsync(new IPEndPoint(ip, port), cts.Token).AsTask().GetAwaiter().GetResult();
            return socket.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 建立到信令服务器的 TLS 连接（证书按系统根校验，主机名 = 账号服务域名；令牌不再明文出网）。
    /// 返回 (原始 Socket, SslStream, 本次使用的本地端口)。
    /// </summary>
    internal static async Task<(Socket Sock, SslStream Ssl, int LocalPort)?> ConnectBrokerAsync(
        string brokerHost, int brokerPort, CancellationToken ct,
        int portMin = HostPortMin, int portMax = HostPortMax, Action<string>? log = null)
    {
        var brokerIp = ResolveBrokerAddress(brokerHost);
        if (brokerIp == null) return null;
        var sock = CreateBoundSocket(out int localPort, portMin, portMax);
        try
        {
            if (!ConnectWithTimeout(sock, brokerIp, brokerPort, 5000, ct))
            {
                log?.Invoke($"broker tcp connect failed {brokerIp}:{brokerPort}");
                try { sock.Close(); } catch { }
                return null;
            }
            var ssl = new SslStream(new NetworkStream(sock, ownsSocket: false), false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(7000);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = brokerHost,
                EnabledSslProtocols = SslProtocols.None,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cts.Token).ConfigureAwait(false);
            return (sock, ssl, localPort);
        }
        catch (Exception ex)
        {
            log?.Invoke($"broker tls handshake failed {brokerHost}:{brokerPort}: {ex.GetType().Name} {ex.Message}");
            try { sock.Close(); } catch { }
            return null;
        }
    }

    internal static async Task<bool> WriteLineAsync(Stream stream, string line, CancellationToken ct)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>阻塞读取一行（\n 结尾）；对端关闭/出错返回 null。</summary>
    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (n <= 0) return null;
                byte b = one[0];
                if (b == (byte)'\n') return sb.ToString().TrimEnd('\r');
                if (b != 0) sb.Append((char)b);
                if (sb.Length > 400) return null;
            }
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<string?> ReadLineTimeoutAsync(Stream stream, int timeoutMs, CancellationToken ct)
    {
        var readTask = ReadLineAsync(stream, ct);
        var done = await Task.WhenAny(readTask, Task.Delay(timeoutMs, ct)).ConfigureAwait(false);
        if (done == readTask) return await readTask.ConfigureAwait(false);
        return null;
    }

    internal static Socket? OpenPunchedConnection(int localPort, IPAddress peerIp, int peerPort, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 4 && !ct.IsCancellationRequested; attempt++)
        {
            Socket? dial = null;
            try
            {
                dial = CreateBoundSocketExact(localPort);
                if (ConnectWithTimeout(dial, peerIp, peerPort, 2600, ct) && dial.Connected)
                    return dial;
            }
            catch
            {
            }
            try { dial?.Close(); } catch { }
            try { Thread.Sleep(200); } catch { }
        }
        return null;
    }

    internal static TcpClient WrapTcp(Socket socket)
    {
        var tcp = new TcpClient();
        tcp.Client = socket;
        return tcp;
    }

    /// <summary>
    /// 客户端侧打洞：向信令服务器请求目标设备端点 → 关闭信令连接 → 用同一本地端口外拨对端。
    /// 返回已直连的 TcpClient；失败返回 null。
    /// </summary>
    public static async Task<TcpClient?> ClientPunchAsync(
        string? brokerHost, int brokerPort, string token, string deviceCode,
        CancellationToken ct, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(brokerHost)) { log?.Invoke("punch: broker host empty"); return null; }
        var link = await ConnectBrokerAsync(brokerHost!, brokerPort, ct, ClientPortMin, ClientPortMax, log).ConfigureAwait(false);
        if (link == null) { log?.Invoke($"punch: broker TLS connect failed {brokerHost}:{brokerPort}"); return null; }
        var (sock, ssl, localPort) = link.Value;
        string? peerLine = null;
        try
        {
            if (!await WriteLineAsync(ssl, $"RV1 client {token} {deviceCode} 0", ct).ConfigureAwait(false))
            {
                log?.Invoke("punch: broker send failed");
                return null;
            }
            peerLine = await ReadLineTimeoutAsync(ssl, 6000, ct).ConfigureAwait(false);
        }
        finally
        {
            try { ssl.Dispose(); } catch { }
            try { sock.Shutdown(SocketShutdown.Both); } catch { }
            try { sock.Close(); } catch { }
        }
        if (string.IsNullOrEmpty(peerLine)) { log?.Invoke("punch: no reply from broker"); return null; }
        if (!peerLine.StartsWith("PEER ", StringComparison.Ordinal)) { log?.Invoke("punch: broker reply " + peerLine); return null; }
        var seg = peerLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (seg.Length < 3 || !IPAddress.TryParse(seg[1], out var peerIp) ||
            !int.TryParse(seg[2], out int peerPort) || peerPort <= 0 || peerPort > 65535)
        {
            log?.Invoke("punch: bad peer line " + peerLine);
            return null;
        }
        log?.Invoke($"punch: peer={peerIp}:{peerPort} localPort={localPort}");
        var punched = await Task.Run(() => OpenPunchedConnection(localPort, peerIp, peerPort, ct), ct).ConfigureAwait(false);
        if (punched == null) { log?.Invoke("punch: simultaneous open failed"); return null; }
        return WrapTcp(punched);
    }
}

/// <summary>
/// 被控端跨网信令循环：保持到信令服务器的 TLS 长连接并定期 PING；收到 PEER 指令时关闭信令连接，
/// 从同一本地端口向控制端外拨完成打洞，把已连接 Socket 交给宿主会话处理。
/// </summary>
internal sealed class RendezvousHostLoop : IDisposable
{
    private readonly string _brokerHost;
    private readonly int _brokerPort;
    private readonly Func<string?> _tokenProvider;
    private readonly Func<string?> _codeProvider;
    private readonly Func<int> _listenPortProvider;
    private readonly Action<TcpClient> _onPeerConnected;
    private readonly Action<string>? _log;
    private CancellationTokenSource? _cts;

    public RendezvousHostLoop(
        string brokerHost,
        int brokerPort,
        Func<string?> tokenProvider,
        Func<string?> codeProvider,
        Func<int> listenPortProvider,
        Action<TcpClient> onPeerConnected,
        Action<string>? log = null)
    {
        _brokerHost = brokerHost;
        _brokerPort = brokerPort;
        _tokenProvider = tokenProvider;
        _codeProvider = codeProvider;
        _listenPortProvider = listenPortProvider;
        _onPeerConnected = onPeerConnected;
        _log = log;
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() => LoopAsync(ct), CancellationToken.None);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunSessionAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    _log?.Invoke("rv host loop error: " + ex.Message);
            }
            try { await Task.Delay(2500, ct).ConfigureAwait(false); }
            catch { break; }
        }
    }

    private async Task RunSessionAsync(CancellationToken ct)
    {
        string? token = _tokenProvider();
        string? code = _codeProvider();
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(code)) { _log?.Invoke("skip: account link not ready"); return; }
        int listenPort = _listenPortProvider();
        var link = await RendezvousPunch.ConnectBrokerAsync(_brokerHost, _brokerPort, ct, log: _log).ConfigureAwait(false);
        if (link == null) { _log?.Invoke($"broker TLS connect failed {_brokerHost}:{_brokerPort}"); return; }
        var (sock, ssl, localPort) = link.Value;
        try
        {
            if (!await RendezvousPunch.WriteLineAsync(ssl, $"RV1 host {token} {code} {listenPort}", ct).ConfigureAwait(false))
            {
                _log?.Invoke("broker send failed");
                return;
            }
            var readTask = RendezvousPunch.ReadLineAsync(ssl, ct);
            var first = await Task.WhenAny(readTask, Task.Delay(6000, ct)).ConfigureAwait(false);
            if (first != readTask) { _log?.Invoke("broker hello timeout"); return; }
            string? hello = await readTask.ConfigureAwait(false);
            if (hello == null || !hello.StartsWith("OK", StringComparison.Ordinal))
            {
                _log?.Invoke("broker rejected: " + (hello ?? "closed"));
                return;
            }
            _log?.Invoke($"registered broker={_brokerHost}:{_brokerPort} localPort={localPort} listenPort={listenPort}");
            readTask = RendezvousPunch.ReadLineAsync(ssl, ct);
            while (!ct.IsCancellationRequested)
            {
                var done = await Task.WhenAny(readTask, Task.Delay(12000, ct)).ConfigureAwait(false);
                if (done != readTask)
                {
                    if (!await RendezvousPunch.WriteLineAsync(ssl, "PING", ct).ConfigureAwait(false)) return;
                    continue;
                }
                string? line = await readTask.ConfigureAwait(false);
                if (line == null) return;
                readTask = RendezvousPunch.ReadLineAsync(ssl, ct);
                if (line == "PONG") continue;
                if (line.StartsWith("PEER ", StringComparison.Ordinal))
                {
                    var seg = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (seg.Length < 3 || !IPAddress.TryParse(seg[1], out var peerIp) ||
                        !int.TryParse(seg[2], out int peerPort))
                        return;
                    try { ssl.Dispose(); } catch { }
                    try { sock.Shutdown(SocketShutdown.Both); } catch { }
                    try { sock.Close(); } catch { }
                    var punched = await Task.Run(() => RendezvousPunch.OpenPunchedConnection(localPort, peerIp, peerPort, ct), ct).ConfigureAwait(false);
                    if (punched != null)
                    {
                        _log?.Invoke($"punch connected peer={peerIp}:{peerPort}");
                        _onPeerConnected(RendezvousPunch.WrapTcp(punched));
                    }
                    return;
                }
            }
        }
        finally
        {
            try { ssl.Dispose(); } catch { }
            try { sock.Close(); } catch { }
        }
    }
}
