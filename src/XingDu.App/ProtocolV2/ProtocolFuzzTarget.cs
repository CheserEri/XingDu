using System.Text.Json;
using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

[Flags]
internal enum ProtocolFuzzParseMask
{
    None = 0,
    V2Control = 1,
    V2ToLegacy = 2,
    Signaling = 4,
    LegacyJson = 8,
    LegacyAuth = 16,
    VideoHeader = 32,
    AudioHeader = 64
}

/// <summary>
/// 纯函数 fuzz 入口：同一不可信字节输入喂入所有解析与互转路径。
/// 预期的格式错误由各 Try* 方法内部消化；任何未预期异常故意向上抛出，供 fuzz 运行器捕获留证。
/// </summary>
internal static class ProtocolFuzzTarget
{
    // 单次模糊输入预算上限（最大单帧上限之上不做无谓拼接分配）。
    public const int MaxFuzzInputBytes = ProtocolV2Codec.MaxMessageBytes + 4;

    public static ProtocolFuzzParseMask Execute(ReadOnlySpan<byte> input)
    {
        if (input.Length == 0 || input.Length > MaxFuzzInputBytes) return ProtocolFuzzParseMask.None;
        ProtocolFuzzParseMask mask = ProtocolFuzzParseMask.None;

        if (ProtocolV2Codec.TryDecodeControl(input, out ControlEnvelope? envelope, out _))
        {
            mask |= ProtocolFuzzParseMask.V2Control;
            _ = ProtocolV2Codec.EncodeControl(envelope!);
            if (LegacyControlTranslator.TryFromV2(envelope, out ControlEventMessage? fromV2) && fromV2 != null)
            {
                mask |= ProtocolFuzzParseMask.V2ToLegacy;
                _ = LegacyControlTranslator.TryToV2(fromV2, out _);
            }
        }

        if (ProtocolV2Codec.TryDecodeSignaling(input, out SignalingMessage? signaling, out _))
        {
            mask |= ProtocolFuzzParseMask.Signaling;
            _ = ProtocolV2Codec.EncodeSignaling(signaling!);
        }

        if (TryParseLegacyControlJson(input, out ControlEventMessage? legacyJson) && legacyJson != null)
        {
            mask |= ProtocolFuzzParseMask.LegacyJson;
            _ = LegacyControlTranslator.TryToV2(legacyJson, out _);
        }

        if (LegacySignalingTranslator.TryParseLegacyAuthJson(input, out SignalingMessage? legacyAuth) && legacyAuth != null)
        {
            mask |= ProtocolFuzzParseMask.LegacyAuth;
            _ = ProtocolV2Codec.EncodeSignaling(legacyAuth);
        }

        if (BridgeWire.ParseVideoFrame(input.ToArray()) != null) mask |= ProtocolFuzzParseMask.VideoHeader;
        if (BridgeWire.ParseAudioFrame(input.ToArray()) != null) mask |= ProtocolFuzzParseMask.AudioHeader;

        return mask;
    }

    private static bool TryParseLegacyControlJson(ReadOnlySpan<byte> utf8, out ControlEventMessage? msg)
    {
        msg = null;
        try
        {
            msg = JsonSerializer.Deserialize<ControlEventMessage>(utf8, BridgeWire.JsonOpts);
            return msg != null;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
