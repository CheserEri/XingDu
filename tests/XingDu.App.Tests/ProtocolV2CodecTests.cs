using System.Text;
using System.Text.Json;
using Google.Protobuf;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;
using XingDu.Shared;
using Xunit;

namespace XingDu.App.Tests;

public class ProtocolV2CodecTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("off", false)]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("yes", true)]
    public void 开关解析_仅显式真值启用(string? raw, bool expected)
    {
        Assert.Equal(expected, ProtocolV2Feature.IsTruthy(raw));
    }

    [Fact]
    public void 开关默认关闭_环境变量可启用且测试覆写优先()
    {
        string? original = Environment.GetEnvironmentVariable(ProtocolV2Feature.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(ProtocolV2Feature.EnvironmentVariable, null);
            ProtocolV2Feature.ResetOverrideForTests();
            Assert.False(ProtocolV2Feature.IsEnabled);

            Environment.SetEnvironmentVariable(ProtocolV2Feature.EnvironmentVariable, "1");
            Assert.True(ProtocolV2Feature.IsEnabled);

            ProtocolV2Feature.SetOverrideForTests(false);
            Assert.False(ProtocolV2Feature.IsEnabled);

            ProtocolV2Feature.SetOverrideForTests(true);
            Environment.SetEnvironmentVariable(ProtocolV2Feature.EnvironmentVariable, null);
            Assert.True(ProtocolV2Feature.IsEnabled);
        }
        finally
        {
            ProtocolV2Feature.ResetOverrideForTests();
            Environment.SetEnvironmentVariable(ProtocolV2Feature.EnvironmentVariable, original);
        }
    }

    [Fact]
    public void 编解码_畸形与空载荷返回失败而非抛异常()
    {
        Assert.False(ProtocolV2Codec.TryDecodeControl(Array.Empty<byte>(), out ControlEnvelope? control));
        Assert.Null(control);
        Assert.False(ProtocolV2Codec.TryDecodeControl(new byte[] { 0xFF, 0xFF }, out _));
        Assert.False(ProtocolV2Codec.TryDecodeSignaling(Array.Empty<byte>(), out SignalingMessage? signaling));
        Assert.Null(signaling);
        Assert.False(ProtocolV2Codec.TryDecodeSignaling(new byte[] { 0xFF, 0xFF }, out _));
    }

    [Fact]
    public void 未知字段被忽略并保留已知消息字段()
    {
        byte[] known = GoldenControlSamples.Mouse().ToByteArray();
        // field 127, varint, value 1（proto3 未知字段必须可忽略）
        byte[] withUnknown = new byte[known.Length + 3];
        Buffer.BlockCopy(known, 0, withUnknown, 0, known.Length);
        withUnknown[known.Length] = 0xF8;
        withUnknown[known.Length + 1] = 0x07;
        withUnknown[known.Length + 2] = 0x01;

        Assert.True(ProtocolV2Codec.TryDecodeControl(withUnknown, out ControlEnvelope? envelope));
        Assert.NotNull(envelope);
        Assert.Equal(MouseEventType.MouseEventDown, envelope!.Mouse.EventType);
        Assert.Equal(2147483392UL, envelope.Mouse.WindowId);
    }

    [Fact]
    public void 未知枚举值可解析并降级为未指定()
    {
        var unknown = new ControlEnvelope
        {
            LinkQuality = new LinkQuality { Mode = (RouteMode)999, Transport = (TransportKind)888, RttMs = 12 }
        };
        byte[] bytes = ProtocolV2Codec.EncodeControl(unknown);
        Assert.True(ProtocolV2Codec.TryDecodeControl(bytes, out ControlEnvelope? decoded));
        Assert.Equal(999, (int)decoded!.LinkQuality.Mode);
        Assert.Equal(888, (int)decoded.LinkQuality.Transport);

        Assert.True(LegacyControlTranslator.TryFromV2(decoded, out ControlEventMessage? msg));
        Assert.Equal("link_quality", msg!.Type);
        Assert.Equal("", msg.LinkMode);
        Assert.Equal("", msg.LinkTransport);
        Assert.Equal(12u, msg.RttMs);
    }

    [Fact]
    public void 帧类型与载荷编码一致()
    {
        ControlEnvelope envelope = GoldenControlSamples.Mouse();
        byte[] controlFrame = ProtocolV2Codec.ControlEnvelopeFrame(envelope);
        Assert.Equal(BridgeWire.KindControlV2, controlFrame[0]);
        Assert.Equal(envelope.ToByteArray(), controlFrame.AsSpan(1).ToArray());

        SignalingMessage hello = GoldenSignalingSamples.ClientHello();
        byte[] signalingFrame = ProtocolV2Codec.SignalingFrame(hello);
        Assert.Equal(BridgeWire.KindSignalingV2, signalingFrame[0]);
        Assert.Equal(hello.ToByteArray(), signalingFrame.AsSpan(1).ToArray());
    }

    [Fact]
    public void 开关关闭时控制帧保持v1JSON字节()
    {
        var msg = new ControlEventMessage
        {
            Type = "clipboard_sync",
            Text = "hello",
            ContentHash = "hash-1",
            ClipKind = 0
        };
        ProtocolV2Feature.SetOverrideForTests(false);
        try
        {
            byte[] frame = BridgeWire.ControlFrame(msg);
            Assert.Equal(BridgeWire.KindControl, frame[0]);
            string json = Encoding.UTF8.GetString(frame, 1, frame.Length - 1);
            Assert.Equal("{\"type\":\"clipboard_sync\",\"text\":\"hello\",\"content_hash\":\"hash-1\",\"clip_kind\":0}", json);
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.Equal("clipboard_sync", doc.RootElement.GetProperty("type").GetString());
        }
        finally
        {
            ProtocolV2Feature.ResetOverrideForTests();
        }
    }

    [Fact]
    public void 开关打开时控制帧使用v2且可还原v1消息()
    {
        var msg = new ControlEventMessage
        {
            Type = "mouse",
            WindowId = 2147483392,
            X = 640,
            Y = 360,
            EventType = 1,
            Button = 0,
            ClickCount = 1,
            Modifiers = 0
        };
        ProtocolV2Feature.SetOverrideForTests(true);
        try
        {
            byte[] frame = BridgeWire.ControlFrame(msg);
            Assert.Equal(BridgeWire.KindControlV2, frame[0]);
            Assert.True(ProtocolV2Codec.TryDecodeControl(frame.AsSpan(1), out ControlEnvelope? envelope));
            Assert.Equal(ControlEnvelope.BodyOneofCase.Mouse, envelope!.BodyCase);

            Assert.True(ProtocolV2Codec.TryDecodeLegacyControl(frame.AsSpan(1), out ControlEventMessage? decoded));
            Assert.Equal("mouse", decoded!.Type);
            Assert.Equal(2147483392u, decoded.WindowId);
            Assert.Equal(640f, decoded.X);
            Assert.Equal(360f, decoded.Y);
            Assert.Equal(1, decoded.EventType);
            Assert.Equal(0u, decoded.Button);
            Assert.Equal(1u, decoded.ClickCount);
            Assert.Equal(0u, decoded.Modifiers);
        }
        finally
        {
            ProtocolV2Feature.ResetOverrideForTests();
        }
    }

    [Fact]
    public void 无法映射的消息在开关打开时回退v1帧()
    {
        var ping = new ControlEventMessage { Type = "ping" };
        ProtocolV2Feature.SetOverrideForTests(true);
        try
        {
            byte[] frame = BridgeWire.ControlFrame(ping);
            Assert.Equal(BridgeWire.KindControl, frame[0]);
            string json = Encoding.UTF8.GetString(frame, 1, frame.Length - 1);
            Assert.Equal("{\"type\":\"ping\"}", json);
        }
        finally
        {
            ProtocolV2Feature.ResetOverrideForTests();
        }
    }
}
