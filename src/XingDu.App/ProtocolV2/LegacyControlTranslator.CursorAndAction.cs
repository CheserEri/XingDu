using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

internal static partial class LegacyControlTranslator
{
    private static bool ToV2Cursor(ControlEventMessage msg, ControlEnvelope envelope)
    {
        if (!TryMapCursorKind(msg.Kind, out CursorKind kind)) return false;
        envelope.Cursor = new CursorUpdate { Kind = kind };
        return true;
    }

    private static bool FromV2Cursor(CursorUpdate value, ControlEventMessage msg)
    {
        msg.Type = "cursor";
        msg.Kind = MapCursorKind(value.Kind);
        return true;
    }

    private static bool TryMapCursorKind(string? kind, out CursorKind cursor)
    {
        switch ((kind ?? "").ToLowerInvariant())
        {
            case "arrow": cursor = CursorKind.Arrow; return true;
            case "ibeam": cursor = CursorKind.Ibeam; return true;
            case "pointing_hand": cursor = CursorKind.PointingHand; return true;
            case "resize_lr": cursor = CursorKind.ResizeLr; return true;
            case "resize_ud": cursor = CursorKind.ResizeUd; return true;
            case "open_hand": cursor = CursorKind.OpenHand; return true;
            case "crosshair": cursor = CursorKind.Crosshair; return true;
            default: cursor = CursorKind.Unspecified; return false;
        }
    }

    private static string MapCursorKind(CursorKind kind) => kind switch
    {
        CursorKind.Arrow => "arrow",
        CursorKind.Ibeam => "ibeam",
        CursorKind.PointingHand => "pointing_hand",
        CursorKind.ResizeLr => "resize_lr",
        CursorKind.ResizeUd => "resize_ud",
        CursorKind.OpenHand => "open_hand",
        CursorKind.Crosshair => "crosshair",
        _ => ""
    };

    private static bool ToV2AppAction(ControlEventMessage msg, ControlEnvelope envelope)
    {
        AppActionType action = MapAppAction(msg.Action);
        if (action == AppActionType.AppActionUnspecified && msg.Action.HasValue) return false;
        envelope.AppAction = new AppAction
        {
            Action = action,
            BundleId = msg.BundleId ?? "",
            Pid = msg.Pid ?? 0,
            WindowId = msg.WindowId ?? 0
        };
        return true;
    }

    private static bool FromV2AppAction(AppAction value, ControlEventMessage msg)
    {
        msg.Type = "app_action";
        msg.Action = MapAppAction(value.Action);
        msg.BundleId = value.BundleId;
        msg.Pid = value.Pid;
        msg.WindowId = (uint)value.WindowId;
        return true;
    }

    private static AppActionType MapAppAction(int? action) => action switch
    {
        0 => AppActionType.AppActionLaunchOrActivate,
        1 => AppActionType.AppActionNewWindow,
        2 => AppActionType.AppActionCloseWindow,
        3 => AppActionType.AppActionQuitApp,
        4 => AppActionType.AppActionForceQuitApp,
        _ => AppActionType.AppActionUnspecified
    };

    private static int? MapAppAction(AppActionType action) => action switch
    {
        AppActionType.AppActionLaunchOrActivate => 0,
        AppActionType.AppActionNewWindow => 1,
        AppActionType.AppActionCloseWindow => 2,
        AppActionType.AppActionQuitApp => 3,
        AppActionType.AppActionForceQuitApp => 4,
        _ => null
    };
}
