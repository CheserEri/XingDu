using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace XingDu.Shared;

/// <summary>
/// 逻辑连接（TCP 或可靠 UDP）统一封装：供宿主/控制端 TLS 会话复用同一套帧协议。
/// </summary>
internal sealed class TransportConnection : IDisposable
{
    public Stream Stream { get; }
    public string LinkMode { get; }
    public string LinkTransport { get; }
    public string RemoteEndpoint { get; }
    private readonly IDisposable? _owner;
    private int _disposed;

    public bool IsRelay => string.Equals(LinkMode, "wan_relay", StringComparison.Ordinal);
    public bool IsUdp => Stream is ReliableUdpStream;
    public int RttMs => (Stream as ReliableUdpStream)?.RttMs ?? 0;

    public TransportConnection(Stream stream, string linkMode, string linkTransport, string remoteEndpoint, IDisposable? owner = null)
    {
        Stream = stream;
        LinkMode = linkMode;
        LinkTransport = linkTransport;
        RemoteEndpoint = remoteEndpoint;
        _owner = owner;
    }

    public static TransportConnection ForTcp(TcpClient tcp, string linkMode, string linkTransport)
        => new(tcp.GetStream(), linkMode, linkTransport, tcp.Client.RemoteEndPoint?.ToString() ?? "tcp", tcp);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Stream.Dispose(); } catch { }
        try { _owner?.Dispose(); } catch { }
    }
}

/// <summary>
/// UDP 报文复用器：同一本地 UDP socket 承载控制信令（XDC1）、直连打洞与中继数据（XDUP）。
/// 宿主端复用注册 socket 承载多个会话，按 64 位 session id 分发；控制端一次连接独占一个 mux。
/// </summary>
internal sealed class UdpDatagramMux : IDisposable
{
    private const uint Magic = 0x50554458u; // little-endian bytes "XDUP"
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<ulong, ReliableUdpStream> _streams = new();
    private readonly Task _recvTask;
    private int _disposed;

    public Action<string, IPEndPoint>? OnControl { get; set; }
    public int LocalPort { get; }

    public UdpDatagramMux(int preferredPort, Action<string, IPEndPoint>? onControl = null)
    {
        OnControl = onControl;
        UdpClient? udp = null;
        if (preferredPort > 0)
        {
            try { udp = new UdpClient(new IPEndPoint(IPAddress.Any, preferredPort)); } catch { udp = null; }
        }
        udp ??= new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        _udp = udp;
        try { _udp.Client.ReceiveBufferSize = 4 * 1024 * 1024; } catch { }
        try { _udp.Client.SendBufferSize = 1024 * 1024; } catch { }
        // 关闭 Windows ICMP Port Unreachable 导致的异常（对端端口尚未打开时很常见）。
        try { _udp.Client.IOControl(unchecked((IOControlCode)0x9800000C), new byte[] { 0 }, null); } catch { }
        LocalPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _recvTask = Task.Run(() => ReceiveLoopAsync(_cts.Token), CancellationToken.None);
    }

    public void Register(ulong sid, ReliableUdpStream stream) => _streams[sid] = stream;

    public void Unregister(ulong sid, ReliableUdpStream stream)
    {
        if (_streams.TryGetValue(sid, out var cur) && ReferenceEquals(cur, stream))
            _streams.TryRemove(sid, out _);
    }

    public async Task SendAsync(byte[] data, IPEndPoint to)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            await _udp.SendAsync(data, data.Length, to).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[65535];
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult res;
            try
            {
                res = await _udp.ReceiveAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }
            var data = res.Buffer;
            var from = res.RemoteEndPoint;
            if (data == null || data.Length < 5) continue;
            if (data.Length >= 5 && data[0] == (byte)'X' && data[1] == (byte)'D' && data[2] == (byte)'C' && data[3] == (byte)'1' && data[4] == (byte)' ')
            {
                try { OnControl?.Invoke(Encoding.UTF8.GetString(data), from); } catch { }
                continue;
            }
            if (data.Length >= 24 && BinaryPrimitives.ReadUInt32LittleEndian(data) == Magic)
            {
                ulong sid = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4));
                if (_streams.TryGetValue(sid, out var stream))
                {
                    try { stream.OnDatagram(data, from); } catch { }
                }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _udp.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}

/// <summary>
/// 基于不可靠 UDP 的可靠有序字节流（类 KCP 简化实现）：累计 ACK、滑动窗口、超时重传、
/// 乱序重组与自适应 RTT；在其上直接跑现有 SslStream，E2E TLS 与证书指纹逻辑保持不变。
/// </summary>
internal sealed class ReliableUdpStream : Stream
{
    private const uint Magic = 0x50554458u;
    private const int HeaderSize = 24;
    private const int MaxPayload = 1200;
    private const int SendWindow = 512;
    private const int MaxQueuedSegments = 2048;
    private const ushort FlagHello = 1;
    private const ushort FlagFin = 2;
    private const ushort FlagAck = 4;

    private sealed class SendSeg
    {
        public uint Seq;
        public byte[] Payload = Array.Empty<byte>();
        public long LastSentMs;
        public int Retries;
    }

    private readonly UdpDatagramMux _mux;
    private readonly ulong _sid;
    private readonly IPEndPoint? _directPeer;
    private readonly IPEndPoint? _relayServer;
    private readonly bool _allowRelay;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _sendSignal = new(0, int.MaxValue);
    private readonly SemaphoreSlim _spaceSignal = new(0, int.MaxValue);
    private readonly SemaphoreSlim _readSignal = new(0, int.MaxValue);
    private readonly object _sendLock = new();
    private readonly object _readLock = new();
    private readonly Dictionary<uint, SendSeg> _segments = new();
    private uint _nextAssignSeq = 1;
    private uint _nextSendSeq = 1;
    private uint _lastPeerAck;
    private int _peerWindow = SendWindow;
    private uint _recvExpected = 1;
    private readonly Dictionary<uint, byte[]> _recvOoo = new();
    private readonly Queue<byte[]> _recvChunks = new();
    private byte[]? _readChunk;
    private int _readChunkOffset;
    private bool _peerFin;
    private int _pendingAck;
    private bool _handshakeDone;
    private bool _viaRelay;
    private IPEndPoint? _sendTo;
    private long _startedMs;
    private long _lastProgressMs;
    private long _lastHelloMs;
    private int _rttMs;
    private int _disposed;
    private Task? _sendLoopTask;

    public bool ViaRelay => _viaRelay;
    public int RttMs => Volatile.Read(ref _rttMs);
    public ulong SessionId => _sid;

    public ReliableUdpStream(UdpDatagramMux mux, ulong sid, IPEndPoint? directPeer, IPEndPoint? relayServer, bool allowRelay)
    {
        _mux = mux;
        _sid = sid;
        _directPeer = directPeer;
        _relayServer = relayServer;
        _allowRelay = allowRelay;
    }

    public void Start()
    {
        if (_sendLoopTask != null) return;
        _startedMs = Environment.TickCount64;
        _lastProgressMs = _startedMs;
        _sendLoopTask = Task.Run(() => SendLoopAsync(_cts.Token), CancellationToken.None);
    }

    public async Task WaitConnectedAsync(int timeoutMs, CancellationToken ct)
    {
        try
        {
            bool ok = await _connected.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            if (!ok) throw new IOException("udp transport closed");
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("udp punch timeout");
        }
    }

    public void OnDatagram(byte[] data, IPEndPoint from)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (data.Length < HeaderSize) return;
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic) return;
        if (BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(4)) != _sid) return;

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(20));
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12));
        uint ack = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16));
        ushort window = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(22));
        int payloadLen = data.Length - HeaderSize;
        long now = Environment.TickCount64;

        if (!_handshakeDone)
        {
            bool fromRelay = _relayServer != null && SameEndpoint(from, _relayServer);
            if (fromRelay && !_allowRelay) return;
            lock (_sendLock)
            {
                if (!_handshakeDone)
                {
                    _viaRelay = fromRelay;
                    _sendTo = fromRelay ? _relayServer : from;
                    _handshakeDone = true;
                }
            }
            _lastProgressMs = now;
            _connected.TrySetResult(true);
            _ = _mux.SendAsync(BuildPacket(_sid, FlagHello, 0, 0, 0, ReadOnlySpan<byte>.Empty), from);
        }

        if (window > 0)
            Volatile.Write(ref _peerWindow, Math.Clamp((int)window, 32, SendWindow));

        if ((flags & FlagFin) != 0)
        {
            lock (_readLock) { _peerFin = true; }
            SignalRead();
            return;
        }
        if ((flags & FlagHello) != 0) return;

        ProcessAck(ack, now);

        if ((flags & FlagAck) != 0 && payloadLen <= 0)
            return;
        if (payloadLen <= 0 || payloadLen > MaxPayload) return;

        byte[] payload = data.AsSpan(HeaderSize, payloadLen).ToArray();
        lock (_readLock)
        {
            if (seq == _recvExpected)
            {
                _recvChunks.Enqueue(payload);
                _recvExpected++;
                while (_recvOoo.TryGetValue(_recvExpected, out var next))
                {
                    _recvOoo.Remove(_recvExpected);
                    _recvChunks.Enqueue(next);
                    _recvExpected++;
                }
            }
            else if (seq > _recvExpected && seq < _recvExpected + 4096)
            {
                _recvOoo[seq] = payload;
            }
        }
        Interlocked.Exchange(ref _pendingAck, 1);
        SignalSend();
        SignalRead();
    }

    private static bool SameEndpoint(IPEndPoint a, IPEndPoint b)
        => a.Address.Equals(b.Address) && a.Port == b.Port;

    private void ProcessAck(uint ack, long now)
    {
        if (ack == 0) return;
        bool advanced = false;
        lock (_sendLock)
        {
            uint maxSent = _nextAssignSeq - 1;
            if (ack > maxSent) ack = maxSent;
            if (ack <= _lastPeerAck) return;
            uint prev = _lastPeerAck;
            _lastPeerAck = ack;
            advanced = true;
            SendSeg? highest = null;
            List<uint>? remove = null;
            foreach (var kv in _segments)
            {
                if (kv.Key <= prev || kv.Key > ack) continue;
                if (highest == null || kv.Key > highest.Seq) highest = kv.Value;
                (remove ??= new()).Add(kv.Key);
            }
            if (highest != null && highest.Retries == 0)
            {
                long sample = Math.Max(1, now - highest.LastSentMs);
                int old = _rttMs;
                _rttMs = old <= 0
                    ? (int)Math.Min(sample, 5000)
                    : (int)Math.Clamp((old * 4L + sample) / 5L, 1, 5000);
            }
            if (remove != null)
            {
                foreach (var key in remove) _segments.Remove(key);
            }
            _lastProgressMs = now;
        }
        if (advanced)
        {
            if (_spaceSignal.CurrentCount == 0)
            {
                try { _spaceSignal.Release(); } catch { }
            }
            SignalSend();
        }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _sendSignal.WaitAsync(20, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            try
            {
                long now = Environment.TickCount64;
                bool hs;
                IPEndPoint? direct, relay, current;
                bool allowRelay;
                lock (_sendLock)
                {
                    hs = _handshakeDone;
                    direct = _directPeer;
                    relay = _relayServer;
                    current = _sendTo;
                    allowRelay = _allowRelay;
                }
                if (!hs)
                {
                    if (now - _lastHelloMs >= 200)
                    {
                        _lastHelloMs = now;
                        byte[] hello = BuildPacket(_sid, FlagHello, 0, 0, 0, ReadOnlySpan<byte>.Empty);
                        if (direct != null) await _mux.SendAsync(hello, direct).ConfigureAwait(false);
                        if (allowRelay && relay != null && now - _startedMs >= 2400)
                            await _mux.SendAsync(hello, relay).ConfigureAwait(false);
                    }
                    continue;
                }

                List<byte[]> packets = new();
                if (Interlocked.Exchange(ref _pendingAck, 0) != 0)
                {
                    uint ackNum;
                    ushort win;
                    lock (_readLock)
                    {
                        ackNum = _recvExpected - 1;
                        win = (ushort)Math.Clamp(4096 - _recvOoo.Count, 16, 4096);
                    }
                    packets.Add(BuildPacket(_sid, FlagAck, 0, ackNum, win, ReadOnlySpan<byte>.Empty));
                }

                bool abort = false;
                lock (_sendLock)
                {
                    int effectiveWin = Math.Clamp(Volatile.Read(ref _peerWindow), 32, SendWindow);
                    while (_nextSendSeq < _nextAssignSeq && (long)(_nextSendSeq - _lastPeerAck) <= effectiveWin)
                    {
                        if (!_segments.TryGetValue(_nextSendSeq, out var seg)) break;
                        packets.Add(BuildPacket(_sid, 0, seg.Seq, 0, 0, seg.Payload));
                        seg.LastSentMs = now;
                        _nextSendSeq++;
                    }
                    int rto = Math.Clamp(_rttMs > 0 ? _rttMs * 2 + 120 : 250, 180, 1600);
                    foreach (var kv in _segments)
                    {
                        var seg = kv.Value;
                        if (seg.Seq >= _nextSendSeq || seg.LastSentMs <= 0) continue;
                        if (now - seg.LastSentMs < rto) continue;
                        if (seg.Retries >= 40) { abort = true; break; }
                        seg.Retries++;
                        seg.LastSentMs = now;
                        packets.Add(BuildPacket(_sid, 0, seg.Seq, 0, 0, seg.Payload));
                    }
                    if (_segments.Count > 0 && now - _lastProgressMs > 20000)
                        abort = true;
                }

                if (packets.Count > 0 && current != null)
                {
                    foreach (var p in packets)
                        await _mux.SendAsync(p, current).ConfigureAwait(false);
                }
                if (abort)
                {
                    Abort();
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private static byte[] BuildPacket(ulong sid, ushort flags, uint seq, uint ack, ushort window, ReadOnlySpan<byte> payload)
    {
        var buf = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), Magic);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(4), sid);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16), ack);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(22), window);
        payload.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    private void SignalSend()
    {
        if (_sendSignal.CurrentCount == 0)
        {
            try { _sendSignal.Release(); } catch { }
        }
    }

    private void SignalRead()
    {
        if (_readSignal.CurrentCount == 0)
        {
            try { _readSignal.Release(); } catch { }
        }
    }

    private void Abort()
    {
        lock (_readLock) { _peerFin = true; }
        try { _connected.TrySetResult(false); } catch { }
        try { _cts.Cancel(); } catch { }
        SignalRead();
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            lock (_readLock)
            {
                if (_readChunk != null)
                {
                    int avail = _readChunk.Length - _readChunkOffset;
                    int copy = Math.Min(avail, buffer.Length);
                    _readChunk.AsSpan(_readChunkOffset, copy).CopyTo(buffer.Span);
                    _readChunkOffset += copy;
                    if (_readChunkOffset >= _readChunk.Length)
                    {
                        _readChunk = null;
                        _readChunkOffset = 0;
                    }
                    return copy;
                }
                if (_recvChunks.Count > 0)
                {
                    _readChunk = _recvChunks.Dequeue();
                    _readChunkOffset = 0;
                    continue;
                }
                if (_peerFin || Volatile.Read(ref _disposed) != 0)
                    return 0;
            }
            try
            {
                await _readSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => new(WriteCoreAsync(buffer, cancellationToken));

    private async Task WriteCoreAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(ReliableUdpStream));
        int pos = 0;
        while (pos < buffer.Length)
        {
            while (true)
            {
                if (_cts.IsCancellationRequested)
                    throw new IOException("udp stream closed");
                int queued;
                lock (_sendLock) { queued = (int)(_nextAssignSeq - _lastPeerAck); }
                if (queued < MaxQueuedSegments) break;
                try
                {
                    await _spaceSignal.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
            int len = Math.Min(MaxPayload, buffer.Length - pos);
            byte[] payload = buffer.Span.Slice(pos, len).ToArray();
            lock (_sendLock)
            {
                if (_segments.Count == 0)
                    _lastProgressMs = Environment.TickCount64;
                uint seq = _nextAssignSeq++;
                _segments[seq] = new SendSeg { Seq = seq, Payload = payload };
            }
            pos += len;
            SignalSend();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            base.Dispose(disposing);
            return;
        }
        if (disposing)
        {
            try
            {
                if (_handshakeDone && _sendTo != null)
                {
                    byte[] fin = BuildPacket(_sid, FlagFin, 0, 0, 0, ReadOnlySpan<byte>.Empty);
                    _ = _mux.SendAsync(fin, _sendTo);
                }
            }
            catch { }
            try { _connected.TrySetResult(false); } catch { }
            lock (_readLock) { _peerFin = true; }
            try { _cts.Cancel(); } catch { }
            SignalRead();
            SignalSend();
            _mux.Unregister(_sid, this);
        }
        base.Dispose(disposing);
    }
}

/// <summary>控制端 UDP 打洞/中继连接入口。</summary>
internal static class UdpCrossNet
{
    public const int DefaultUdpPort = 39491;

    public static async Task<TransportConnection?> ClientConnectAsync(
        string serverUrl, string token, string targetCode,
        Func<string?>? tokenRefresher, Action<string>? log, CancellationToken ct)
    {
        string? brokerHost = RendezvousPunch.ResolveBrokerHost(serverUrl);
        if (string.IsNullOrWhiteSpace(brokerHost))
        {
            log?.Invoke("udp: broker host empty");
            return null;
        }
        var brokerIp = RendezvousPunch.ResolveBrokerAddress(brokerHost);
        if (brokerIp == null)
        {
            log?.Invoke("udp: broker resolve failed");
            return null;
        }
        var ticket = await new AccountApiClient().RequestUdpTicketAsync(serverUrl, token, "client").ConfigureAwait(false);
        if (!ticket.Ok)
        {
            log?.Invoke($"udp: ticket failed: {ticket.Error}");
            return null;
        }
        var broker = new IPEndPoint(brokerIp, ticket.UdpPort > 0 ? ticket.UdpPort : DefaultUdpPort);
        TaskCompletionSource<string>? replyTcs = null;
        var mux = new UdpDatagramMux(0, (line, _) =>
        {
            if (line.StartsWith("XDC1 ", StringComparison.Ordinal))
                replyTcs?.TrySetResult(line.Trim());
        });
        bool transferred = false;
        try
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            replyTcs = tcs;
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(4500);
            string query = $"XDC1 QUERY {ticket.Ticket} {targetCode}";
            byte[] queryBytes = Encoding.UTF8.GetBytes(query);
            _ = Task.Run(async () =>
            {
                while (!queryCts.IsCancellationRequested)
                {
                    await mux.SendAsync(queryBytes, broker).ConfigureAwait(false);
                    try { await Task.Delay(650, queryCts.Token).ConfigureAwait(false); } catch { break; }
                }
            }, CancellationToken.None);
            string reply;
            try
            {
                reply = await tcs.Task.WaitAsync(queryCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                log?.Invoke("udp: query timeout");
                return null;
            }
            queryCts.Cancel();
            if (!reply.StartsWith("XDC1 PEER ", StringComparison.Ordinal))
            {
                log?.Invoke($"udp: broker reply {reply}");
                return null;
            }
            var seg = reply.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (seg.Length < 5 || !IPAddress.TryParse(seg[2], out var peerIp) ||
                !int.TryParse(seg[3], out int peerPort) || !ulong.TryParse(seg[4], out ulong sid))
            {
                log?.Invoke("udp: bad peer reply " + reply);
                return null;
            }
            log?.Invoke($"udp: peer={peerIp}:{peerPort} sid={sid:x} localPort={mux.LocalPort}");
            var stream = new ReliableUdpStream(mux, sid, new IPEndPoint(peerIp, peerPort), broker, allowRelay: true);
            mux.Register(sid, stream);
            stream.Start();
            try
            {
                await stream.WaitConnectedAsync(7500, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log?.Invoke($"udp: handshake failed: {ex.Message}");
                stream.Dispose();
                return null;
            }
            string mode = stream.ViaRelay ? "wan_relay" : "wan_direct";
            string transport = stream.ViaRelay ? "relay" : "udp";
            string remote = stream.ViaRelay ? $"relay {broker}" : $"{peerIp}:{peerPort}";
            log?.Invoke($"udp: connected mode={(stream.ViaRelay ? "relay" : "direct")} rtt={stream.RttMs}ms localPort={mux.LocalPort}");
            replyTcs = null;
            transferred = true;
            return new TransportConnection(stream, mode, transport, remote, mux);
        }
        catch (Exception ex)
        {
            log?.Invoke("udp: error " + ex.Message);
            return null;
        }
        finally
        {
            if (!transferred)
            {
                try { mux.Dispose(); } catch { }
            }
        }
    }

    /// <summary>被控端 UDP 打洞/中继工作线程：注册端点、接收 PUNCH 指令、把打通的流交给会话处理。</summary>
    internal sealed class HostWorker : IDisposable
    {
        private readonly string _serverUrl;
        private readonly Func<string?> _tokenProvider;
        private readonly Func<string?> _codeProvider;
        private readonly Action<ReliableUdpStream> _onPeerConnected;
        private readonly Action<string>? _log;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<ulong, byte> _seenSids = new();
        private UdpDatagramMux? _mux;
        private IPEndPoint? _broker;
        private Task? _loopTask;
        private TaskCompletionSource<string>? _regTcs;

        public int LocalPort => _mux?.LocalPort ?? 0;

        public HostWorker(string serverUrl, Func<string?> tokenProvider, Func<string?> codeProvider,
            Action<ReliableUdpStream> onPeerConnected, Action<string>? log = null)
        {
            _serverUrl = serverUrl;
            _tokenProvider = tokenProvider;
            _codeProvider = codeProvider;
            _onPeerConnected = onPeerConnected;
            _log = log;
        }

        public void Start()
        {
            if (_loopTask != null) return;
            _loopTask = Task.Run(() => LoopAsync(_cts.Token), CancellationToken.None);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _mux?.Dispose(); } catch { }
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (_broker == null)
                    {
                        string? host = RendezvousPunch.ResolveBrokerHost(_serverUrl);
                        var ip = RendezvousPunch.ResolveBrokerAddress(host);
                        if (ip == null)
                        {
                            await Task.Delay(5000, ct).ConfigureAwait(false);
                            continue;
                        }
                        _broker = new IPEndPoint(ip, DefaultUdpPort);
                    }
                    if (_mux == null)
                        _mux = new UdpDatagramMux(0, OnControl);
                    string token = _tokenProvider() ?? "";
                    string code = _codeProvider() ?? "";
                    if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(code))
                    {
                        await Task.Delay(3000, ct).ConfigureAwait(false);
                        continue;
                    }
                    var ticket = await new AccountApiClient().RequestUdpTicketAsync(_serverUrl, token, "host").ConfigureAwait(false);
                    if (!ticket.Ok)
                    {
                        _log?.Invoke($"udp host ticket failed: {ticket.Error}");
                        await Task.Delay(3000, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (ticket.UdpPort > 0)
                    {
                        var ip = _broker.Address;
                        _broker = new IPEndPoint(ip, ticket.UdpPort);
                    }
                    var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _regTcs = tcs;
                    await _mux!.SendAsync(Encoding.UTF8.GetBytes($"XDC1 REG {ticket.Ticket} {code}"), _broker).ConfigureAwait(false);
                    string reply;
                    try
                    {
                        reply = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        reply = "";
                    }
                    if (!reply.StartsWith("XDC1 OK", StringComparison.Ordinal))
                    {
                        _log?.Invoke($"udp host register failed: {(reply.Length == 0 ? "timeout" : reply)}");
                        await Task.Delay(3000, ct).ConfigureAwait(false);
                        continue;
                    }
                    _log?.Invoke($"udp host registered broker={_broker} localPort={_mux.LocalPort}");
                    await Task.Delay(25000, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log?.Invoke("udp host loop error: " + ex.Message);
                    try { await Task.Delay(2000, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private void OnControl(string line, IPEndPoint from)
        {
            string t = line.Trim();
            if (!t.StartsWith("XDC1 ", StringComparison.Ordinal)) return;
            var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return;
            if (parts[1] == "OK" || parts[1] == "ERR")
            {
                _regTcs?.TrySetResult(t);
                return;
            }
            if (parts[1] == "PUNCH" && parts.Length >= 5 &&
                ulong.TryParse(parts[2], out ulong sid) &&
                IPAddress.TryParse(parts[3], out var peerIp) &&
                int.TryParse(parts[4], out int peerPort) && peerPort > 0 && peerPort <= 65535)
            {
                if (!_seenSids.TryAdd(sid, 0)) return;
                _ = Task.Run(() => AcceptPeerAsync(sid, new IPEndPoint(peerIp, peerPort)));
            }
        }

        private async Task AcceptPeerAsync(ulong sid, IPEndPoint peer)
        {
            var mux = _mux;
            var broker = _broker;
            if (mux == null || broker == null) return;
            var stream = new ReliableUdpStream(mux, sid, peer, broker, allowRelay: true);
            mux.Register(sid, stream);
            stream.Start();
            try
            {
                await stream.WaitConnectedAsync(8000, _cts.Token).ConfigureAwait(false);
                _log?.Invoke($"udp host peer connected sid={sid:x} mode={(stream.ViaRelay ? "relay" : "direct")} rtt={stream.RttMs}ms");
                _onPeerConnected(stream);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"udp host peer failed sid={sid:x}: {ex.Message}");
                try { stream.Dispose(); } catch { }
                _seenSids.TryRemove(sid, out _);
            }
        }
    }
}
