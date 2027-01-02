using System.Net.Security;
using System.Text.Json;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;

namespace XingDu.Shared;

public sealed partial class XingDuBridge
{
    private static async Task<SignalingMessage?> ReadV2SignalingAsync(SslStream ssl, int maxLength, CancellationToken ct)
    {
        byte[]? frame = await BridgeWire.ReadFrameAsync(ssl, maxLength, ct).ConfigureAwait(false);
        if (frame == null || frame[0] != BridgeWire.KindSignalingV2) return null;
        return ProtocolV2Codec.TryDecodeSignaling(frame.AsSpan(1), out SignalingMessage? message) ? message : null;
    }

    private static Task WriteV2SignalingAsync(SslStream ssl, SignalingMessage message, CancellationToken ct)
    {
        return BridgeWire.WriteFrameAsync(ssl, ProtocolV2Codec.SignalingFrame(message), ct);
    }

    private void DispatchHostV2Control(ReadOnlySpan<byte> payload)
    {
        if (!ProtocolV2Codec.TryDecodeLegacyControl(payload, out ControlEventMessage? msg) || msg == null) return;
        if (string.Equals(msg.Type, "ping", StringComparison.OrdinalIgnoreCase)) return;
        OnControlEvent?.Invoke(msg);
    }

    private void DispatchClientV2Control(ReadOnlySpan<byte> payload)
    {
        if (!ProtocolV2Codec.TryDecodeLegacyControl(payload, out ControlEventMessage? msg) || msg == null) return;
        if (string.Equals(msg.Type, "auth_ok", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(msg.Type, "auth_err", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(msg.Type, "ping", StringComparison.OrdinalIgnoreCase))
            return;
        OnControlEvent?.Invoke(msg);
    }

    private static byte[] EncodeCachedV2ControlFrame(string json)
    {
        if (ProtocolV2Feature.IsEnabled)
        {
            try
            {
                ControlEventMessage? msg = JsonSerializer.Deserialize<ControlEventMessage>(json);
                if (msg != null) return BridgeWire.ControlFrame(msg);
            }
            catch (JsonException ex)
            {
                XingDuLogger.Shared.Warn("RV", "v2 cached control decode failed: " + ex.Message);
            }
        }
        return BridgeWire.ControlFrameJson(json);
    }
}
