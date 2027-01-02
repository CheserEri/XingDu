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
    // 与认证后会话帧上限一致；握手/认证信令载荷上限 1 MiB（与演进文档 §4.1 一致）。
    public const int MaxMessageBytes = 32 << 20;
    public const int MaxSignalingBytes = 1 << 20;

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
        => TryDecodeControl(payload, out envelope, out _);

    public static bool TryDecodeControl(ReadOnlySpan<byte> payload, out ControlEnvelope? envelope, out ProtocolRejectReason reason)
    {
        envelope = null;
        if (payload.IsEmpty)
        {
            reason = ProtocolRejectReason.EmptyPayload;
            return false;
        }
        if (payload.Length > MaxMessageBytes)
        {
            reason = ProtocolRejectReason.TooLarge;
            return false;
        }
        if (!TryParseProto(payload, ControlEnvelope.Parser, out envelope))
        {
            reason = ProtocolRejectReason.MalformedWire;
            return false;
        }
        return ProtocolV2Validator.ValidateControlEnvelope(envelope!, out reason);
    }

    public static bool TryDecodeSignaling(ReadOnlySpan<byte> payload, out SignalingMessage? message)
        => TryDecodeSignaling(payload, out message, out _);

    public static bool TryDecodeSignaling(ReadOnlySpan<byte> payload, out SignalingMessage? message, out ProtocolRejectReason reason)
    {
        message = null;
        if (payload.IsEmpty)
        {
            reason = ProtocolRejectReason.EmptyPayload;
            return false;
        }
        if (payload.Length > MaxSignalingBytes)
        {
            reason = ProtocolRejectReason.TooLarge;
            return false;
        }
        if (!TryParseProto(payload, SignalingMessage.Parser, out message))
            reason = ProtocolRejectReason.MalformedWire;
        else
            reason = ProtocolRejectReason.None;
        return message != null;
    }

    public static byte[] SignalingFrame(SignalingMessage message)
    {
        return BridgeWire.Frame(BridgeWire.KindSignalingV2, EncodeSignaling(message));
    }

    public static byte[] ControlEnvelopeFrame(ControlEnvelope envelope)
    {
        return BridgeWire.Frame(BridgeWire.KindControlV2, EncodeControl(envelope));
    }

    /// <summary>v1 ControlEventMessage 转 v2 帧；无法映射或异常时返回 null，由调用方回退 v1 JSON。</summary>
    public static byte[]? TryLegacyControlFrame(ControlEventMessage msg)
    {
        try
        {
            return LegacyControlTranslator.TryToV2(msg, out ControlEnvelope? envelope) && envelope != null
                ? ControlEnvelopeFrame(envelope)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>解码 v2 控制帧载荷并转回 v1 消息对象，供现有 WPF 业务层无感消费。</summary>
    public static bool TryDecodeLegacyControl(ReadOnlySpan<byte> payload, out ControlEventMessage? msg)
        => TryDecodeLegacyControl(payload, out msg, out _);

    public static bool TryDecodeLegacyControl(ReadOnlySpan<byte> payload, out ControlEventMessage? msg, out ProtocolRejectReason reason)
    {
        msg = null;
        if (!TryDecodeControl(payload, out ControlEnvelope? envelope, out reason) || envelope == null)
            return false;
        try
        {
            if (LegacyControlTranslator.TryFromV2(envelope, out msg) && msg != null)
                return true;
            reason = ProtocolRejectReason.UnsupportedMessage;
            return false;
        }
        catch (Exception)
        {
            reason = ProtocolRejectReason.TranslationFailed;
            msg = null;
            return false;
        }
    }

    private static bool TryParseProto<TMessage>(ReadOnlySpan<byte> payload, MessageParser<TMessage> parser, out TMessage? result)
        where TMessage : class, IMessage<TMessage>
    {
        result = null;
        byte[] bytes = payload.ToArray();
        try
        {
            result = parser.ParseFrom(bytes);
            return result != null;
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
        catch (IndexOutOfRangeException)
        {
            // Google.Protobuf 慢路径 varint 解析在畸形截断字节下会抛 IndexOutOfRangeException。
            return false;
        }
    }
}
