using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

internal static partial class LegacyControlTranslator
{
    private static bool ToV2ClipboardSync(ControlEventMessage msg, ControlEnvelope envelope)
    {
        var sync = new ClipboardSync { ContentHash = msg.ContentHash ?? "" };
        int clipKind = msg.ClipKind ?? 0;
        if (clipKind == 0)
        {
            sync.Text = new ClipboardText { Text = msg.Text ?? "" };
        }
        else if (clipKind == 1)
        {
            if (!TryDecodeBase64(msg.ImageB64, out byte[] image)) return false;
            sync.Image = new ClipboardImage
            {
                MimeType = msg.MimeType ?? "",
                ImageData = Google.Protobuf.ByteString.CopyFrom(image)
            };
        }
        else
        {
            return false;
        }
        envelope.ClipboardSync = sync;
        return true;
    }

    private static bool FromV2ClipboardSync(ClipboardSync value, ControlEventMessage msg)
    {
        msg.Type = "clipboard_sync";
        msg.ContentHash = value.ContentHash;
        switch (value.ContentCase)
        {
            case ClipboardSync.ContentOneofCase.Text:
                msg.ClipKind = 0;
                msg.Text = value.Text.Text;
                break;
            case ClipboardSync.ContentOneofCase.Image:
                msg.ClipKind = 1;
                msg.MimeType = value.Image.MimeType;
                msg.ImageB64 = Convert.ToBase64String(value.Image.ImageData.ToByteArray());
                break;
            default:
                msg.ClipKind = 0;
                break;
        }
        return true;
    }

    private static bool ToV2Notification(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.Notification = new Notification
        {
            AppBundleId = msg.AppBundleId ?? "",
            Title = msg.Title ?? "",
            Subtitle = msg.Subtitle ?? "",
            Body = msg.Body ?? ""
        };
        return true;
    }

    private static bool FromV2Notification(Notification value, ControlEventMessage msg)
    {
        msg.Type = "notification";
        msg.AppBundleId = value.AppBundleId;
        msg.Title = value.Title;
        msg.Subtitle = value.Subtitle;
        msg.Body = value.Body;
        return true;
    }

    private static bool ToV2BadgeUpdate(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.BadgeUpdate = new BadgeUpdate
        {
            AppBundleId = msg.AppBundleId ?? "",
            BadgeText = msg.BadgeText ?? ""
        };
        return true;
    }

    private static bool FromV2BadgeUpdate(BadgeUpdate value, ControlEventMessage msg)
    {
        msg.Type = "badge_update";
        msg.AppBundleId = value.AppBundleId;
        msg.BadgeText = value.BadgeText;
        return true;
    }

    private static bool ToV2HostScreenPowerState(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.HostScreenPowerState = new HostScreenPowerState
        {
            Supported = msg.Supported ?? false,
            AllowedByHost = msg.AllowedByHost ?? false,
            PhysicalLan = msg.PhysicalLan ?? false,
            ScreenOffActive = msg.ScreenOffActive ?? false,
            StatusHint = msg.StatusHint ?? ""
        };
        return true;
    }

    private static bool FromV2HostScreenPowerState(HostScreenPowerState value, ControlEventMessage msg)
    {
        msg.Type = "host_screen_power_state";
        msg.Supported = value.Supported;
        msg.AllowedByHost = value.AllowedByHost;
        msg.PhysicalLan = value.PhysicalLan;
        msg.ScreenOffActive = value.ScreenOffActive;
        msg.StatusHint = value.StatusHint;
        return true;
    }

    private static bool ToV2HostScreenPowerReq(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.HostScreenPowerReq = new HostScreenPowerRequest { ScreenOff = msg.ScreenOff ?? false };
        return true;
    }

    private static bool FromV2HostScreenPowerReq(HostScreenPowerRequest value, ControlEventMessage msg)
    {
        msg.Type = "host_screen_power_req";
        msg.ScreenOff = value.ScreenOff;
        return true;
    }

    private static bool ToV2MobileViewport(ControlEventMessage msg, ControlEnvelope envelope)
    {
        var viewport = new MobileViewport
        {
            Enabled = msg.Enabled ?? false,
            CanvasWidthPt = msg.CanvasWidthPt ?? 0f,
            CanvasHeightPt = msg.CanvasHeightPt ?? 0f,
            DevicePixelRatio = msg.DevicePixelRatio ?? 0f,
            PreferredBaseWidth = msg.PreferredBaseWidth ?? 0,
            DeviceKind = MapDeviceKind(msg.DeviceKind),
            TargetWindowId = msg.TargetWindowId ?? 0,
            FontZoomDelta = msg.FontZoomDelta ?? 0,
            HeightOverflowPolicy = msg.HeightOverflowPolicy ?? 0,
            DeferRestoreUntilDisconnect = msg.DeferRestoreUntilDisconnect ?? false,
            ForceRestoreAll = msg.ForceRestoreAll ?? false
        };
        if (msg.HasDefaultZoomOverride == true && msg.DefaultZoomSteps.HasValue)
            viewport.DefaultZoomSteps = msg.DefaultZoomSteps.Value;
        if (msg.HasDisconnectGraceOverride == true && msg.DisconnectGraceSecs.HasValue)
            viewport.DisconnectGraceSecs = msg.DisconnectGraceSecs.Value;
        envelope.MobileViewport = viewport;
        return true;
    }

    private static bool FromV2MobileViewport(MobileViewport value, ControlEventMessage msg)
    {
        msg.Type = "mobile_viewport";
        msg.Enabled = value.Enabled;
        msg.CanvasWidthPt = value.CanvasWidthPt;
        msg.CanvasHeightPt = value.CanvasHeightPt;
        msg.DevicePixelRatio = value.DevicePixelRatio;
        msg.PreferredBaseWidth = value.PreferredBaseWidth;
        msg.DeviceKind = MapDeviceKind(value.DeviceKind);
        msg.TargetWindowId = (uint)value.TargetWindowId;
        msg.FontZoomDelta = value.FontZoomDelta;
        msg.HasDefaultZoomOverride = value.HasDefaultZoomSteps;
        msg.DefaultZoomSteps = value.HasDefaultZoomSteps ? value.DefaultZoomSteps : null;
        msg.HeightOverflowPolicy = value.HeightOverflowPolicy;
        msg.DeferRestoreUntilDisconnect = value.DeferRestoreUntilDisconnect;
        msg.HasDisconnectGraceOverride = value.HasDisconnectGraceSecs;
        msg.DisconnectGraceSecs = value.HasDisconnectGraceSecs ? value.DisconnectGraceSecs : null;
        msg.ForceRestoreAll = value.ForceRestoreAll;
        return true;
    }

    private static DeviceKind MapDeviceKind(string? kind)
    {
        if (string.Equals(kind, "tablet", StringComparison.OrdinalIgnoreCase)) return DeviceKind.Tablet;
        if (string.Equals(kind, "phone", StringComparison.OrdinalIgnoreCase)) return DeviceKind.Phone;
        return DeviceKind.Unspecified;
    }

    private static string MapDeviceKind(DeviceKind kind) => kind switch
    {
        DeviceKind.Phone => "phone",
        DeviceKind.Tablet => "tablet",
        _ => ""
    };
}
