using System.Net.Security;
using System.Text.Json;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;

namespace XingDu.Shared;

public sealed partial class XingDuBridge
{
    private static async Task<SignalingMessage?> ReadV2SignalingAsync(SslStream ssl, int maxLength, CancellationToken ct)
    {
        byte[]? frame = await BridgeWire.ReadFrameAsync(ssl, maxLength, ct, "v2-signaling").ConfigureAwait(false);
        if (frame == null || frame[0] != BridgeWire.KindSignalingV2) return null;
        if (ProtocolV2Codec.TryDecodeSignaling(frame.AsSpan(1), out SignalingMessage? message, out ProtocolRejectReason reason))
            return message;
        XingDuLogger.Shared.Warn("PROTO", $"v2 signaling decode rejected reason={reason} bytes={frame.Length - 1}");
        return null;
    }

    private static Task WriteV2SignalingAsync(SslStream ssl, SignalingMessage message, CancellationToken ct)
    {
        return BridgeWire.WriteFrameAsync(ssl, ProtocolV2Codec.SignalingFrame(message), ct);
    }

    internal void DispatchHostV2Control(ReadOnlySpan<byte> payload, TokenBucketRateLimiter? rateLimiter = null)
    {
        if (rateLimiter != null && !rateLimiter.TryConsume())
        {
            _protocolRateLimitLogs.Warn("rate_limited", $"v2 host control dropped bytes={payload.Length}");
            return;
        }
        if (!ProtocolV2Codec.TryDecodeLegacyControl(payload, out ControlEventMessage? msg, out ProtocolRejectReason reason) || msg == null)
        {
            _protocolWarnings.Warn("v2_host_rejected", $"reason={reason} bytes={payload.Length}");
            return;
        }
        if (string.Equals(msg.Type, "ping", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            OnControlEvent?.Invoke(msg);
        }
        catch (Exception ex)
        {
            _protocolWarnings.Warn("handler_error", $"v2 host control handler failed err={ex.GetType().Name}");
        }
    }

    internal void DispatchClientV2Control(ReadOnlySpan<byte> payload)
    {
        if (!_clientControlRateLimiter.TryConsume())
        {
            _protocolRateLimitLogs.Warn("rate_limited", $"v2 client control dropped bytes={payload.Length}");
            return;
        }
        if (!ProtocolV2Codec.TryDecodeLegacyControl(payload, out ControlEventMessage? msg, out ProtocolRejectReason reason) || msg == null)
        {
            _protocolWarnings.Warn("v2_client_rejected", $"reason={reason} bytes={payload.Length}");
            return;
        }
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
            _protocolWarnings.Warn("handler_error", $"v2 client control handler failed err={ex.GetType().Name}");
        }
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
