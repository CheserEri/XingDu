using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

/// <summary>
/// v1 ControlEventMessage（JSON 扁平 DTO）与 v2 ControlEnvelope（protobuf oneof）互转。
/// 覆盖现网全部活跃控制消息及文件/终端预留消息；无法映射时返回 false，由调用方回退 v1 或忽略。
/// </summary>
internal static partial class LegacyControlTranslator
{
    public static bool TryToV2(ControlEventMessage? legacy, out ControlEnvelope? envelope)
    {
        envelope = null;
        if (legacy == null) return false;

        var result = new ControlEnvelope();
        if (legacy.ReqId.HasValue)
            result.Header = new ControlHeader { CorrelationId = legacy.ReqId.Value };
        bool ok = (legacy.Type ?? "") switch
        {
            "link_quality" => ToV2LinkQuality(legacy, result),
            "relay_budget" => ToV2RelayBudget(legacy, result),
            "congestion_hint" => ToV2CongestionHint(legacy, result),
            "stream_quality" => ToV2StreamQuality(legacy, result),
            "audio_control" => ToV2AudioControl(legacy, result),
            "window_topology" => ToV2WindowTopology(legacy, result),
            "list_apps_req" => ToV2ListAppsReq(legacy, result),
            "list_apps_resp" => ToV2ListAppsResp(legacy, result),
            "start_session" => ToV2StartSession(legacy, result),
            "stop_session" => ToV2StopSession(legacy, result),
            "resize_window" => ToV2ResizeWindow(legacy, result),
            "request_keyframe" => ToV2RequestKeyframe(legacy, result),
            "cursor" => ToV2Cursor(legacy, result),
            "app_action" => ToV2AppAction(legacy, result),
            "mobile_viewport" => ToV2MobileViewport(legacy, result),
            "mouse" => ToV2Mouse(legacy, result),
            "scroll" => ToV2Scroll(legacy, result),
            "key" => ToV2Key(legacy, result),
            "text_commit" => ToV2TextCommit(legacy, result),
            "clipboard_sync" => ToV2ClipboardSync(legacy, result),
            "notification" => ToV2Notification(legacy, result),
            "badge_update" => ToV2BadgeUpdate(legacy, result),
            "host_screen_power_state" => ToV2HostScreenPowerState(legacy, result),
            "host_screen_power_req" => ToV2HostScreenPowerReq(legacy, result),
            "file_drop" => ToV2FileDrop(legacy, result),
            "file_transfer_progress" => ToV2FileTransferProgress(legacy, result),
            "fs_response" => ToV2FsResponse(legacy, result),
            "fs_transfer_progress" => ToV2FsTransferProgress(legacy, result),
            "term_open_resp" => ToV2TermOpenResp(legacy, result),
            _ => false
        };
        if (!ok) return false;
        envelope = result;
        return true;
    }

    public static bool TryFromV2(ControlEnvelope? envelope, out ControlEventMessage? legacy)
    {
        legacy = null;
        if (envelope == null || envelope.BodyCase == ControlEnvelope.BodyOneofCase.None) return false;

        var msg = new ControlEventMessage();
        bool ok = envelope.BodyCase switch
        {
            ControlEnvelope.BodyOneofCase.LinkQuality => FromV2LinkQuality(envelope.LinkQuality, msg),
            ControlEnvelope.BodyOneofCase.RelayBudget => FromV2RelayBudget(envelope.RelayBudget, msg),
            ControlEnvelope.BodyOneofCase.CongestionHint => FromV2CongestionHint(envelope.CongestionHint, msg),
            ControlEnvelope.BodyOneofCase.StreamQuality => FromV2StreamQuality(envelope.StreamQuality, msg),
            ControlEnvelope.BodyOneofCase.AudioControl => FromV2AudioControl(envelope.AudioControl, msg),
            ControlEnvelope.BodyOneofCase.WindowTopology => FromV2WindowTopology(envelope.WindowTopology, msg),
            ControlEnvelope.BodyOneofCase.ListAppsReq => FromV2ListAppsReq(envelope.ListAppsReq, msg),
            ControlEnvelope.BodyOneofCase.ListAppsResp => FromV2ListAppsResp(envelope.ListAppsResp, msg),
            ControlEnvelope.BodyOneofCase.StartSession => FromV2StartSession(envelope.StartSession, msg),
            ControlEnvelope.BodyOneofCase.StopSession => FromV2StopSession(envelope.StopSession, msg),
            ControlEnvelope.BodyOneofCase.ResizeWindow => FromV2ResizeWindow(envelope.ResizeWindow, msg),
            ControlEnvelope.BodyOneofCase.RequestKeyframe => FromV2RequestKeyframe(envelope.RequestKeyframe, msg),
            ControlEnvelope.BodyOneofCase.Cursor => FromV2Cursor(envelope.Cursor, msg),
            ControlEnvelope.BodyOneofCase.AppAction => FromV2AppAction(envelope.AppAction, msg),
            ControlEnvelope.BodyOneofCase.MobileViewport => FromV2MobileViewport(envelope.MobileViewport, msg),
            ControlEnvelope.BodyOneofCase.Mouse => FromV2Mouse(envelope.Mouse, msg),
            ControlEnvelope.BodyOneofCase.Scroll => FromV2Scroll(envelope.Scroll, msg),
            ControlEnvelope.BodyOneofCase.Key => FromV2Key(envelope.Key, msg),
            ControlEnvelope.BodyOneofCase.TextCommit => FromV2TextCommit(envelope.TextCommit, msg),
            ControlEnvelope.BodyOneofCase.ClipboardSync => FromV2ClipboardSync(envelope.ClipboardSync, msg),
            ControlEnvelope.BodyOneofCase.Notification => FromV2Notification(envelope.Notification, msg),
            ControlEnvelope.BodyOneofCase.BadgeUpdate => FromV2BadgeUpdate(envelope.BadgeUpdate, msg),
            ControlEnvelope.BodyOneofCase.HostScreenPowerState => FromV2HostScreenPowerState(envelope.HostScreenPowerState, msg),
            ControlEnvelope.BodyOneofCase.HostScreenPowerReq => FromV2HostScreenPowerReq(envelope.HostScreenPowerReq, msg),
            ControlEnvelope.BodyOneofCase.FileDrop => FromV2FileDrop(envelope.FileDrop, msg),
            ControlEnvelope.BodyOneofCase.FileTransferProgress => FromV2FileTransferProgress(envelope.FileTransferProgress, msg),
            ControlEnvelope.BodyOneofCase.FsResponse => FromV2FsResponse(envelope.FsResponse, msg),
            ControlEnvelope.BodyOneofCase.FsTransferProgress => FromV2FsTransferProgress(envelope.FsTransferProgress, msg),
            ControlEnvelope.BodyOneofCase.TermOpenResp => FromV2TermOpenResp(envelope.TermOpenResp, msg),
            _ => false
        };
        if (!ok) return false;

        // correlation_id 覆盖 v1 req_id；消息内部专用 request_id/term_id 由各自分支优先赋值。
        if (msg.ReqId == null && envelope.Header != null && envelope.Header.CorrelationId != 0)
            msg.ReqId = envelope.Header.CorrelationId;
        legacy = msg;
        return true;
    }

    private static bool TryDecodeBase64(string? value, out byte[] bytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            bytes = Array.Empty<byte>();
            return true;
        }
        try
        {
            bytes = Convert.FromBase64String(value);
            return true;
        }
        catch (FormatException)
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }

    private static string? EncodeBase64OrNull(Google.Protobuf.ByteString? bytes)
    {
        if (bytes == null || bytes.IsEmpty) return null;
        return Convert.ToBase64String(bytes.ToByteArray());
    }
}
