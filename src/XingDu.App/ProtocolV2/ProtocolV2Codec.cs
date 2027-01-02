using Google.Protobuf;
using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

/// <summary>
/// v2 逻辑消息编解码：负责 protobuf 二进制序列化、帧封装与容错解析。
/// 帧仍沿用 BridgeWire 的 [4 字节长度][kind][payload]，v2 使用独立的 kind 与 v1 隔离。
/// </summary>
internal static class ProtocolV2Codec
{
    // 与认证后会话帧上限一致，防止畸形长度导致过量分配。
    public const int MaxMessageBytes = 32 << 20;

    public static byte[] EncodeControl(ControlEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return envelope.ToByteArray();
    }

    public static byte[] EncodeSignaling(SignalingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.ToByteArray();
    }

    public static bool TryDecodeControl(ReadOnlySpan<byte> payload, out ControlEnvelope? envelope)
    {
        envelope = null;
        if (payload.IsEmpty || payload.Length > MaxMessageBytes) return false;
        try
        {
            envelope = ControlEnvelope.Parser.ParseFrom(payload.ToArray());
            return true;
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
    }

    public static bool TryDecodeSignaling(ReadOnlySpan<byte> payload, out SignalingMessage? message)
    {
        message = null;
        if (payload.IsEmpty || payload.Length > MaxMessageBytes) return false;
        try
        {
            message = SignalingMessage.Parser.ParseFrom(payload.ToArray());
            return true;
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
    }

    public static byte[] SignalingFrame(SignalingMessage message)
    {
        return BridgeWire.Frame(BridgeWire.KindSignalingV2, EncodeSignaling(message));
    }

    public static byte[] ControlEnvelopeFrame(ControlEnvelope envelope)
    {
        return BridgeWire.Frame(BridgeWire.KindControlV2, EncodeControl(envelope));
    }

    /// <summary>v1 ControlEventMessage 转 v2 帧；无法映射时返回 null，由调用方回退 v1 JSON。</summary>
    public static byte[]? TryLegacyControlFrame(ControlEventMessage msg)
    {
        return LegacyControlTranslator.TryToV2(msg, out ControlEnvelope? envelope) && envelope != null
            ? ControlEnvelopeFrame(envelope)
            : null;
    }

    /// <summary>解码 v2 控制帧载荷并转回 v1 消息对象，供现有 WPF 业务层无感消费。</summary>
    public static bool TryDecodeLegacyControl(ReadOnlySpan<byte> payload, out ControlEventMessage? msg)
    {
        msg = null;
        if (!TryDecodeControl(payload, out ControlEnvelope? envelope)) return false;
        return LegacyControlTranslator.TryFromV2(envelope, out msg);
    }
}
