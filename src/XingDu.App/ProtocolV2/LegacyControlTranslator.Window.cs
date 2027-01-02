using XingDu.Protocol.V2;
using XingDu.Shared;
using LegacyAppSummary = XingDu.Shared.RemoteAppSummary;
using LegacyAppWindowBrief = XingDu.Shared.RemoteAppWindowBrief;
using LegacyTopologyItem = XingDu.Shared.WindowTopologyItem;
using V2AppSummary = XingDu.Protocol.V2.RemoteAppSummary;
using V2AppWindowBrief = XingDu.Protocol.V2.RemoteAppWindowBrief;
using V2TopologyItem = XingDu.Protocol.V2.WindowTopologyItem;

namespace XingDu.ProtocolV2;

internal static partial class LegacyControlTranslator
{
    private static bool ToV2WindowTopology(ControlEventMessage msg, ControlEnvelope envelope)
    {
        var topology = new WindowTopology();
        if (msg.Windows != null)
        {
            foreach (LegacyTopologyItem item in msg.Windows)
            {
                if (!TryDecodeBase64(item.IconPngB64, out byte[] icon)) return false;
                topology.Windows.Add(new V2TopologyItem
                {
                    WindowId = item.WindowId,
                    ParentWindowId = item.ParentWindowId,
                    Kind = ToWindowKind(item.Kind),
                    RelX = item.RelX,
                    RelY = item.RelY,
                    Width = item.Width,
                    Height = item.Height,
                    Title = item.Title ?? "",
                    IconPng = Google.Protobuf.ByteString.CopyFrom(icon)
                });
            }
        }
        envelope.WindowTopology = topology;
        return true;
    }

    private static bool FromV2WindowTopology(WindowTopology value, ControlEventMessage msg)
    {
        msg.Type = "window_topology";
        var windows = new List<LegacyTopologyItem>(value.Windows.Count);
        foreach (V2TopologyItem item in value.Windows)
        {
            windows.Add(new LegacyTopologyItem
            {
                WindowId = (uint)item.WindowId,
                ParentWindowId = (uint)item.ParentWindowId,
                Kind = FromWindowKind(item.Kind),
                RelX = item.RelX,
                RelY = item.RelY,
                Width = item.Width,
                Height = item.Height,
                Title = item.Title,
                IconPngB64 = EncodeBase64OrNull(item.IconPng)
            });
        }
        msg.Windows = windows;
        return true;
    }

    private static WindowKind ToWindowKind(int value) => value switch
    {
        0 => WindowKind.Main,
        1 => WindowKind.Popup,
        2 => WindowKind.MenuFloating,
        _ => WindowKind.Unspecified
    };

    private static int FromWindowKind(WindowKind value) => value switch
    {
        WindowKind.Main => 0,
        WindowKind.Popup => 1,
        WindowKind.MenuFloating => 2,
        _ => 0
    };

    private static bool ToV2ListAppsReq(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.ListAppsReq = new ListAppsRequest { IncludeInstalled = msg.IncludeInstalled ?? false };
        return true;
    }

    private static bool FromV2ListAppsReq(ListAppsRequest value, ControlEventMessage msg)
    {
        msg.Type = "list_apps_req";
        msg.IncludeInstalled = value.IncludeInstalled;
        return true;
    }

    private static bool ToV2ListAppsResp(ControlEventMessage msg, ControlEnvelope envelope)
    {
        var response = new ListAppsResponse();
        if (msg.Apps != null)
        {
            foreach (LegacyAppSummary app in msg.Apps)
            {
                if (!TryDecodeBase64(app.IconPngB64, out byte[] icon)) return false;
                var mapped = new V2AppSummary
                {
                    BundleId = app.BundleId ?? "",
                    Name = app.Name ?? "",
                    Pid = app.Pid,
                    WindowCount = app.WindowCount,
                    IconPng = Google.Protobuf.ByteString.CopyFrom(icon),
                    IsInstalledOnly = app.IsInstalledOnly,
                    MruRank = app.MruRank,
                    EnglishName = app.EnglishName ?? "",
                    CannotQuit = app.CannotQuit,
                    ZoomSteps = app.ZoomSteps,
                    IsZoomable = app.IsZoomable
                };
                foreach (LegacyAppWindowBrief window in app.Windows)
                    mapped.Windows.Add(MapAppWindowToV2(window));
                response.Apps.Add(mapped);
            }
        }
        envelope.ListAppsResp = response;
        return true;
    }

    private static bool FromV2ListAppsResp(ListAppsResponse value, ControlEventMessage msg)
    {
        msg.Type = "list_apps_resp";
        var apps = new List<LegacyAppSummary>(value.Apps.Count);
        foreach (V2AppSummary app in value.Apps)
        {
            var mapped = new LegacyAppSummary
            {
                BundleId = app.BundleId,
                Name = app.Name,
                Pid = app.Pid,
                WindowCount = app.WindowCount,
                IconPngB64 = EncodeBase64OrNull(app.IconPng),
                IsInstalledOnly = app.IsInstalledOnly,
                MruRank = app.MruRank,
                EnglishName = app.EnglishName,
                CannotQuit = app.CannotQuit,
                ZoomSteps = app.ZoomSteps,
                IsZoomable = app.IsZoomable
            };
            foreach (V2AppWindowBrief window in app.Windows)
            {
                mapped.Windows.Add(new LegacyAppWindowBrief
                {
                    WindowId = (uint)window.WindowId,
                    Title = window.Title,
                    IsMinimized = window.IsMinimized,
                    IsFullscreen = window.IsFullscreen,
                    LocationHint = window.LocationHint
                });
            }
            apps.Add(mapped);
        }
        msg.Apps = apps;
        return true;
    }

    private static V2AppWindowBrief MapAppWindowToV2(LegacyAppWindowBrief window)
    {
        return new V2AppWindowBrief
        {
            WindowId = window.WindowId,
            Title = window.Title ?? "",
            IsMinimized = window.IsMinimized,
            IsFullscreen = window.IsFullscreen,
            LocationHint = window.LocationHint ?? ""
        };
    }

    private static bool ToV2StartSession(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.StartSession = new StartSession
        {
            BundleId = msg.BundleId ?? "",
            WindowId = msg.WindowId ?? 0
        };
        return true;
    }

    private static bool FromV2StartSession(StartSession value, ControlEventMessage msg)
    {
        msg.Type = "start_session";
        msg.BundleId = value.BundleId;
        msg.WindowId = (uint)value.WindowId;
        return true;
    }

    private static bool ToV2StopSession(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.StopSession = new StopSession { WindowId = msg.WindowId ?? 0 };
        return true;
    }

    private static bool FromV2StopSession(StopSession value, ControlEventMessage msg)
    {
        msg.Type = "stop_session";
        msg.WindowId = (uint)value.WindowId;
        return true;
    }

    private static bool ToV2ResizeWindow(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.ResizeWindow = new ResizeWindow
        {
            WindowId = msg.WindowId ?? 0,
            Width = msg.Width ?? 0f,
            Height = msg.Height ?? 0f
        };
        return true;
    }

    private static bool FromV2ResizeWindow(ResizeWindow value, ControlEventMessage msg)
    {
        msg.Type = "resize_window";
        msg.WindowId = (uint)value.WindowId;
        msg.Width = value.Width;
        msg.Height = value.Height;
        return true;
    }

    private static bool ToV2RequestKeyframe(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.RequestKeyframe = new RequestKeyframe { WindowId = msg.WindowId ?? 0 };
        return true;
    }

    private static bool FromV2RequestKeyframe(RequestKeyframe value, ControlEventMessage msg)
    {
        msg.Type = "request_keyframe";
        msg.WindowId = (uint)value.WindowId;
        return true;
    }
}
