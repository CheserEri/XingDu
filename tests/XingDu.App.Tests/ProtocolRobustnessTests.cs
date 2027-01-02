using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;
using XingDu.Shared;
using Xunit;
using V2WindowTopologyItem = XingDu.Protocol.V2.WindowTopologyItem;

namespace XingDu.App.Tests;

public class ProtocolRobustnessTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(2048)]
    public async Task 帧读取_非法长度拒绝并写日志(int declaredLength)
    {
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, declaredLength);
        using var stream = new MemoryStream(prefix.Concat(new byte[64]).ToArray());
        var logs = new List<string>();

        byte[]? frame = await BridgeWire.ReadFrameAsync(stream, 1024, CancellationToken.None, "unit-test", logs.Add);

        Assert.Null(frame);
        Assert.Single(logs);
        Assert.Contains("context=unit-test", logs[0]);
        Assert.Contains("len=" + declaredLength, logs[0]);
    }

    [Fact]
    public async Task 帧读取_正常分片仍按原格式解析()
    {
        byte[] frame = { BridgeWire.KindControl, 0x7B, 0x7D };
        using var stream = new MemoryStream();
        await BridgeWire.WriteFrameAsync(stream, frame, CancellationToken.None);
        stream.Position = 0;

        byte[]? read = await BridgeWire.ReadFrameAsync(stream, 1024, CancellationToken.None);
        Assert.Equal(frame, read);
    }

    [Fact]
    public void 编解码_长度超限返回TooLarge且不抛异常()
    {
        byte[] controlOversize = new byte[ProtocolV2Codec.MaxMessageBytes + 1];
        Assert.False(ProtocolV2Codec.TryDecodeControl(controlOversize, out ControlEnvelope? env, out ProtocolRejectReason reason));
        Assert.Null(env);
        Assert.Equal(ProtocolRejectReason.TooLarge, reason);

        byte[] signalOversize = new byte[ProtocolV2Codec.MaxSignalingBytes + 1];
        Assert.False(ProtocolV2Codec.TryDecodeSignaling(signalOversize, out SignalingMessage? msg, out reason));
        Assert.Null(msg);
        Assert.Equal(ProtocolRejectReason.TooLarge, reason);

        Assert.False(ProtocolV2Codec.TryDecodeControl(new byte[] { 0xFF, 0xFF }, out _, out reason));
        Assert.Equal(ProtocolRejectReason.MalformedWire, reason);
        Assert.False(ProtocolV2Codec.TryDecodeControl(Array.Empty<byte>(), out _, out reason));
        Assert.Equal(ProtocolRejectReason.EmptyPayload, reason);
    }

    [Fact]
    public void 深度上限_v1Json超过32层被拒且v2超深未知group被拒()
    {
        string deepJson = "{\"type\":\"fs_response\",\"result_json\":" + new string('[', 40) + "1" + new string(']', 40) + "}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ControlEventMessage>(deepJson, BridgeWire.JsonOpts));

        string deepAuth = "{\"t\":\"auth\",\"x\":" + new string('[', 40) + "1" + new string(']', 40) + "}";
        Assert.False(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes(deepAuth), out SignalingMessage? auth));
        Assert.Null(auth);

        var bytes = new List<byte>();
        for (int i = 0; i < 120; i++) AddVarInt(bytes, (31u << 3) | 3u);
        for (int i = 0; i < 120; i++) AddVarInt(bytes, (31u << 3) | 4u);
        Assert.False(ProtocolV2Codec.TryDecodeControl(bytes.ToArray(), out _, out ProtocolRejectReason reason));
        Assert.Equal(ProtocolRejectReason.MalformedWire, reason);
    }

    [Fact]
    public void 畸形Protobuf_慢路径截断varint越界异常被捕获拒绝()
    {
        byte[] repro = Convert.FromHexString("0affffffff071801350000f0443d0000874442074465736b746f700a2908e88c281080feffff071802250000f0422d0000a04235000020443d0000c84342074e6f7465706164");
        Assert.False(ProtocolV2Codec.TryDecodeControl(repro, out ControlEnvelope? env, out ProtocolRejectReason reason));
        Assert.Null(env);
        Assert.Equal(ProtocolRejectReason.MalformedWire, reason);
    }

    [Fact]
    public void 畸形认证JSON_字符串内非法UTF8在惰性转码阶段被安全拒绝()
    {
        byte[] repro = Convert.FromHexString("7B2274223A226175A0FF7468222C226465766963655F63657274223A222121216E6F742D626173653634212121227D");
        Assert.False(LegacySignalingTranslator.TryParseLegacyAuthJson(repro, out SignalingMessage? msg));
        Assert.Null(msg);
    }

    [Fact]
    public void 结构预算_集合数量与字段大小超限拒绝()
    {
        var bigTopology = new ControlEnvelope
        {
            WindowTopology = new WindowTopology()
        };
        for (int i = 0; i <= ProtocolV2Validator.MaxTopologyWindows; i++)
            bigTopology.WindowTopology.Windows.Add(new V2WindowTopologyItem { WindowId = (ulong)(i + 1) });
        Assert.Equal(ProtocolRejectReason.TooManyItems, RejectReasonOf(bigTopology));

        var longText = new ControlEnvelope { TextCommit = new TextCommit { Text = new string('x', ProtocolV2Validator.MaxTextBytes + 1) } };
        Assert.Equal(ProtocolRejectReason.FieldTooLong, RejectReasonOf(longText));

        var bigImage = new ControlEnvelope
        {
            ClipboardSync = new ClipboardSync
            {
                Image = new ClipboardImage { ImageData = ByteString.CopyFrom(new byte[ProtocolV2Validator.MaxClipboardImageBytes + 1]) }
            }
        };
        Assert.Equal(ProtocolRejectReason.ItemTooLarge, RejectReasonOf(bigImage));
    }

    [Fact]
    public void 结构预算_非有限浮点与超范围windowId拒绝()
    {
        Assert.Equal(ProtocolRejectReason.NonFiniteFloat, RejectReasonOf(new ControlEnvelope
        {
            Mouse = new MouseEvent { WindowId = 100, X = float.NaN, Y = 1 }
        }));
        Assert.Equal(ProtocolRejectReason.NonFiniteFloat, RejectReasonOf(new ControlEnvelope
        {
            ResizeWindow = new ResizeWindow { WindowId = 100, Width = float.PositiveInfinity, Height = 100 }
        }));
        Assert.Equal(ProtocolRejectReason.WindowIdOutOfRange, RejectReasonOf(new ControlEnvelope
        {
            Key = new KeyEvent { WindowId = (ulong)uint.MaxValue + 1 }
        }));
    }

    [Fact]
    public void 令牌桶_频率超限拒绝且时间推进后恢复()
    {
        long now = 10_000;
        var limiter = new TokenBucketRateLimiter(50, 100, () => now);
        int accepted = 0;
        for (int i = 0; i < 120; i++)
        {
            if (limiter.TryConsume()) accepted++;
        }
        Assert.Equal(100, accepted);

        now += 1000;
        int afterRefill = 0;
        for (int i = 0; i < 60; i++)
        {
            if (limiter.TryConsume()) afterRefill++;
        }
        Assert.Equal(50, afterRefill);

        now += 10_000;
        Assert.True(limiter.TryConsume(100));
        Assert.False(limiter.TryConsume());
    }

    [Fact]
    public void 节流日志器_窗口内只发前N条并汇总丢弃数()
    {
        long now = 0;
        var logs = new List<string>();
        var throttled = new ThrottledWarningLogger(logs.Add, maxPerWindow: 3, windowMs: 1000, clockMs: () => now);

        for (int i = 0; i < 10; i++) throttled.Warn("drop", "reason=TooLarge");
        Assert.Equal(3, logs.Count);

        now += 1000;
        throttled.Warn("drop", "reason=TooLarge");
        Assert.Equal(5, logs.Count);
        Assert.Contains(logs, line => line.Contains("count=7"));
    }

    [Fact]
    public void 会话分发_v2畸形与非有限坐标被拒且写日志()
    {
        string dir = NewTempDir();
        try
        {
            using var bridge = new XingDuBridge("guard-test", dir);
            var logs = new List<string>();
            int delivered = 0;
            bridge.OnControlEvent = _ => delivered++;
            bridge.SetProtocolWarnSinkForTests(logs.Add);

            bridge.DispatchClientV2Control(new byte[] { 0xFF, 0xFF });
            Assert.True(logs.Count == 1 && logs[0].Contains("MalformedWire"));

            byte[] nanPayload = ProtocolV2Codec.EncodeControl(new ControlEnvelope
            {
                Mouse = new MouseEvent { WindowId = 100, X = float.NaN, Y = 2 }
            });
            bridge.DispatchClientV2Control(nanPayload);
            Assert.Contains(logs, line => line.Contains("NonFiniteFloat"));
            Assert.Equal(0, delivered);

            bridge.DispatchClientFrame(Array.Empty<byte>());
            Assert.Contains(logs, line => line.Contains("empty_frame"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void 会话分发_频率洪泛触发限频且日志被节流()
    {
        string dir = NewTempDir();
        try
        {
            using var bridge = new XingDuBridge("rate-test", dir);
            var logs = new List<string>();
            int delivered = 0;
            bridge.OnControlEvent = _ => delivered++;
            bridge.SetProtocolWarnSinkForTests(logs.Add);

            long fixedNow = 10_000;
            var limiter = new TokenBucketRateLimiter(4000, 100, () => fixedNow);
            byte[] invalid = { 0xFF };
            for (int i = 0; i < 120; i++)
                bridge.DispatchHostV2Control(invalid, limiter);

            Assert.True(logs.Count <= 10, "warnings must be throttled per category");
            Assert.Contains(logs, line => line.Contains("rate_limited"));
            Assert.Equal(0, delivered);

            fixedNow += 1000;
            var healthy = ProtocolV2Codec.EncodeControl(new ControlEnvelope { TextCommit = new TextCommit { Text = "ok" } });
            for (int i = 0; i < 100; i++) bridge.DispatchHostV2Control(healthy, limiter);
            Assert.Equal(100, delivered);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void 会话分发_v1畸形JSON写拒绝日志且合法消息不受影响()
    {
        string dir = NewTempDir();
        try
        {
            using var bridge = new XingDuBridge("v1-guard-test", dir);
            var logs = new List<string>();
            int delivered = 0;
            bridge.OnControlEvent = _ => delivered++;
            bridge.SetProtocolWarnSinkForTests(logs.Add);

            bridge.DispatchHostControl("{bad-json"u8.ToArray());
            Assert.True(logs.Count == 1 && logs[0].Contains("malformed_json"), logs.FirstOrDefault());

            byte[] validV1 = "{\"type\":\"mouse\",\"window_id\":100,\"x\":10,\"y\":20}"u8.ToArray();
            bridge.DispatchHostControl(validV1);
            Assert.Equal(1, delivered);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static ProtocolRejectReason RejectReasonOf(ControlEnvelope envelope)
    {
        byte[] wire = ProtocolV2Codec.EncodeControl(envelope);
        Assert.False(ProtocolV2Codec.TryDecodeLegacyControl(wire, out _, out ProtocolRejectReason reason));
        return reason;
    }

    private static void AddVarInt(List<byte> target, uint value)
    {
        while (value >= 0x80)
        {
            target.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        target.Add((byte)value);
    }

    private static string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "xd-robust-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
