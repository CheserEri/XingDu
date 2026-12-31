using System.Net;
using System.Net.Sockets;
using System.Text;

namespace XingDu.Shared;

/// <summary>
/// 跨网握手（T-06）：通过账号服务上的 TCP 信令端口（默认 39490）交换两端的 NAT 映射端点，
/// 随后两端从同一本地端口同时外拨完成直连（TCP 同时打开 / 打洞）。
/// 信令只交换地址，远控媒体与控制流量始终直连，不经过服务器中转。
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

    internal static bool SendLine(Socket socket, string line)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            int sent = 0;
            while (sent < bytes.Length)
                sent += socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal sealed class LineReader
    {
        private readonly Socket _socket;
        private readonly byte[] _buffer = new byte[512];
        private int _pos;
        private int _len;

        public LineReader(Socket socket)
        {
            _socket = socket;
        }

        /// <summary>读取一行（以 LF 结尾）。超时返回 null 且 closed=false；对端关闭/出错返回 null 且 closed=true。</summary>
        public string? ReadLine(int timeoutMs, out bool closed)
        {
            closed = false;
            var sb = new StringBuilder();
            long deadline = Environment.TickCount64 + timeoutMs;
            while (true)
            {
                if (_pos < _len)
                {
                    byte b = _buffer[_pos++];
                    if (b == (byte)'\n') return sb.ToString().TrimEnd('\r');
                    if (b != 0) sb.Append((char)b);
                    if (sb.Length > 400)
                    {
                        closed = true;
                        return null;
                    }
                    continue;
                }
                int remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0) return null;
                try
                {
                    if (!_socket.Poll(Math.Min(remaining, 200) * 1000, SelectMode.SelectRead))
                    {
                        if (Environment.TickCount64 >= deadline) return null;
                        continue;
                    }
                    int n = _socket.Receive(_buffer, 0, _buffer.Length, SocketFlags.None);
                    if (n <= 0)
                    {
                        closed = true;
                        return null;
                    }
                    _pos = 0;
                    _len = n;
                }
                catch
                {
                    closed = true;
                    return null;
                }
            }
        }
    }

    /// <summary>
    /// 用指定本地端口向对端外拨（短超时重试）。成功返回已连接的 Socket；调用方负责关闭。
    /// </summary>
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
    public static TcpClient? ClientPunch(string? brokerHost, int brokerPort, string token, string deviceCode, CancellationToken ct, Action<string>? log = null)
    {
        var brokerIp = ResolveBrokerAddress(brokerHost);
        if (brokerIp == null) { log?.Invoke("punch: broker host not resolvable"); return null; }
        var signal = CreateBoundSocket(out int localPort, ClientPortMin, ClientPortMax);
        string? peerLine;
        try
        {
            if (!ConnectWithTimeout(signal, brokerIp, brokerPort, 5000, ct)) { log?.Invoke($"punch: broker connect failed {brokerHost}:{brokerPort}"); return null; }
            if (!SendLine(signal, $"RV1 client {token} {deviceCode} 0")) { log?.Invoke("punch: broker send failed"); return null; }
            var reader = new LineReader(signal);
            peerLine = reader.ReadLine(6000, out _);
        }
        finally
        {
            try { signal.Shutdown(SocketShutdown.Both); } catch { }
            try { signal.Close(); } catch { }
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
        var punched = OpenPunchedConnection(localPort, peerIp, peerPort, ct);
        if (punched == null) { log?.Invoke("punch: simultaneous open failed"); return null; }
        return WrapTcp(punched);
    }
}

/// <summary>
/// 被控端跨网信令循环：保持到信令服务器的长连接并定期 PING；收到 PEER 指令时关闭信令连接，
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
                RunSession(ct);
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

    private void RunSession(CancellationToken ct)
    {
        string? token = _tokenProvider();
        string? code = _codeProvider();
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(code)) { _log?.Invoke("skip: account link not ready"); return; }
        int listenPort = _listenPortProvider();
        var brokerIp = RendezvousPunch.ResolveBrokerAddress(_brokerHost);
        if (brokerIp == null) { _log?.Invoke("skip: broker host not resolvable"); return; }
        Socket sock = RendezvousPunch.CreateBoundSocket(out int localPort);
        try
        {
            if (!RendezvousPunch.ConnectWithTimeout(sock, brokerIp, _brokerPort, 5000, ct)) { _log?.Invoke($"broker connect failed {_brokerHost}:{_brokerPort}"); return; }
            if (!RendezvousPunch.SendLine(sock, $"RV1 host {token} {code} {listenPort}")) { _log?.Invoke("broker send failed"); return; }
            var reader = new RendezvousPunch.LineReader(sock);
            string? hello = reader.ReadLine(6000, out _);
            if (hello == null || !hello.StartsWith("OK", StringComparison.Ordinal)) { _log?.Invoke("broker rejected: " + (hello ?? "timeout")); return; }
            _log?.Invoke($"registered broker={_brokerHost}:{_brokerPort} localPort={localPort} listenPort={listenPort}");
            long lastPing = Environment.TickCount64;
            while (!ct.IsCancellationRequested)
            {
                string? line = reader.ReadLine(15000, out bool closed);
                if (closed) return;
                if (line == null)
                {
                    if (Environment.TickCount64 - lastPing >= 10000)
                    {
                        lastPing = Environment.TickCount64;
                        if (!RendezvousPunch.SendLine(sock, "PING")) return;
                    }
                    continue;
                }
                if (line == "PONG") continue;
                if (line.StartsWith("PEER ", StringComparison.Ordinal))
                {
                    var seg = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (seg.Length < 3 || !IPAddress.TryParse(seg[1], out var peerIp) ||
                        !int.TryParse(seg[2], out int peerPort))
                        return;
                    try { sock.Shutdown(SocketShutdown.Both); } catch { }
                    try { sock.Close(); } catch { }
                    var punched = RendezvousPunch.OpenPunchedConnection(localPort, peerIp, peerPort, ct);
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
            try { sock.Close(); } catch { }
        }
    }
}
