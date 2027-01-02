using Google.Protobuf;
using XingDu.Protocol.V2;

namespace XingDu.App.Tests;

internal static partial class GoldenControlSamples
{
    private static ControlHeader Header() => new()
    {
        CorrelationId = 7,
        SentAtUnixUs = 1735800000000000,
        SenderDeviceId = "client-device-id"
    };

    public static ControlEnvelope LinkQuality() => new()
    {
        Header = Header(),
        LinkQuality = new LinkQuality { Mode = RouteMode.WanDirect, Transport = TransportKind.Udp, RttMs = 32, PeerOs = "windows" }
    };

    public static ControlEnvelope RelayBudget() => new()
    {
        RelayBudget = new RelayBudget { MaxLongEdge = 1280, MaxFps = 30, MaxBitrateKbps = 4000 }
    };

    public static ControlEnvelope CongestionHint() => new()
    {
        CongestionHint = new CongestionHint { WindowId = 12345 }
    };

    public static ControlEnvelope StreamQuality() => new()
    {
        StreamQuality = new StreamQuality
        {
            QualityMode = 5,
            MaxLongEdge = 2560,
            MaxFps = 45,
            MaxBitrateKbps = 8000,
            PreferHevc = true,
            HevcUnsupported = false
        }
    };

    public static ControlEnvelope AudioControl() => new()
    {
        AudioControl = new AudioControl { AudioEnabled = true, MuteHost = true }
    };

    public static ControlEnvelope WindowTopology()
    {
        return new ControlEnvelope
        {
            WindowTopology = new WindowTopology
            {
                Windows =
                {
                    new WindowTopologyItem
                    {
                        WindowId = 2147483392,
                        ParentWindowId = 0,
                        Kind = WindowKind.Main,
                        RelX = 0,
                        RelY = 0,
                        Width = 1920,
                        Height = 1080,
                        Title = "整桌面",
                        IconPng = ByteString.CopyFrom(new byte[] { 0x89, 0x50, 0x4E, 0x47 })
                    },
                    new WindowTopologyItem
                    {
                        WindowId = 1706796,
                        ParentWindowId = 2147483392,
                        Kind = WindowKind.Popup,
                        RelX = 120.5f,
                        RelY = 80.25f,
                        Width = 800,
                        Height = 600,
                        Title = "记事本"
                    }
                }
            }
        };
    }

    public static ControlEnvelope ListAppsRequest() => new()
    {
        ListAppsReq = new ListAppsRequest { IncludeInstalled = true }
    };

    public static ControlEnvelope ListAppsResponse()
    {
        return new ControlEnvelope
        {
            ListAppsResp = new ListAppsResponse
            {
                Apps =
                {
                    new RemoteAppSummary
                    {
                        BundleId = "win.app.notepad",
                        Name = "记事本",
                        EnglishName = "Notepad",
                        Pid = 4321,
                        WindowCount = 2,
                        IconPng = ByteString.CopyFrom(new byte[] { 1, 2, 3 }),
                        IsInstalledOnly = true,
                        MruRank = 1,
                        CannotQuit = false,
                        ZoomSteps = 2,
                        IsZoomable = true,
                        Windows =
                        {
                            new RemoteAppWindowBrief
                            {
                                WindowId = 100,
                                Title = "无标题 - 记事本",
                                IsMinimized = false,
                                IsFullscreen = false,
                                LocationHint = "primary"
                            },
                            new RemoteAppWindowBrief
                            {
                                WindowId = 101,
                                Title = "另存为",
                                IsMinimized = false,
                                IsFullscreen = true,
                                LocationHint = "secondary"
                            }
                        }
                    }
                }
            }
        };
    }

    public static ControlEnvelope StartSession() => new()
    {
        StartSession = new StartSession { BundleId = "win.app.notepad", WindowId = 100 }
    };

    public static ControlEnvelope StopSession() => new()
    {
        StopSession = new StopSession { WindowId = 100 }
    };

    public static ControlEnvelope ResizeWindow() => new()
    {
        ResizeWindow = new ResizeWindow { WindowId = 100, Width = 800.5f, Height = 600.25f }
    };

    public static ControlEnvelope RequestKeyframe() => new()
    {
        RequestKeyframe = new RequestKeyframe { WindowId = 2147483392 }
    };

    public static ControlEnvelope Cursor() => new()
    {
        Cursor = new CursorUpdate { Kind = CursorKind.PointingHand }
    };

    public static ControlEnvelope AppAction() => new()
    {
        AppAction = new AppAction { Action = AppActionType.AppActionForceQuitApp, BundleId = "win.app.notepad", Pid = 4321, WindowId = 100 }
    };

    public static ControlEnvelope MobileViewport()
    {
        return new ControlEnvelope
        {
            MobileViewport = new MobileViewport
            {
                Enabled = true,
                CanvasWidthPt = 540,
                CanvasHeightPt = 960,
                DevicePixelRatio = 2.75f,
                PreferredBaseWidth = 390,
                DeviceKind = DeviceKind.Tablet,
                TargetWindowId = 100,
                FontZoomDelta = 1,
                DefaultZoomSteps = -2,
                HeightOverflowPolicy = 1,
                DeferRestoreUntilDisconnect = true,
                DisconnectGraceSecs = 30,
                ForceRestoreAll = false
            }
        };
    }

    public static ControlEnvelope Mouse() => new()
    {
        Header = Header(),
        Mouse = new MouseEvent
        {
            WindowId = 2147483392,
            X = 640,
            Y = 360,
            EventType = MouseEventType.MouseEventDown,
            Button = MouseButton.Left,
            ClickCount = 1,
            Modifiers = 0
        }
    };

    public static ControlEnvelope Scroll() => new()
    {
        Scroll = new ScrollEvent
        {
            WindowId = 2147483392,
            X = 100.5f,
            Y = 200.25f,
            DeltaX = -1.5f,
            DeltaY = 2.5f,
            IsContinuous = true,
            Modifiers = 8,
            ScrollPhase = 1,
            MomentumPhase = 2
        }
    };

    public static ControlEnvelope Key() => new()
    {
        Key = new KeyEvent { WindowId = 100, KeyCode = 13, IsDown = true, IsRepeat = false, Modifiers = 256 }
    };

    public static ControlEnvelope TextCommit() => new()
    {
        TextCommit = new TextCommit { WindowId = 100, Text = "你好，星渡 v2" }
    };

    public static ControlEnvelope ClipboardText() => new()
    {
        ClipboardSync = new ClipboardSync
        {
            ContentHash = "sha256-of-text",
            Text = new ClipboardText { Text = "hello from XingDu v2" }
        }
    };

    public static ControlEnvelope ClipboardImage() => new()
    {
        ClipboardSync = new ClipboardSync
        {
            ContentHash = "sha256-of-image",
            Image = new ClipboardImage
            {
                MimeType = "image/png",
                ImageData = ByteString.CopyFrom(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })
            }
        }
    };

    public static ControlEnvelope Notification() => new()
    {
        Notification = new Notification
        {
            AppBundleId = "win.app.notepad",
            Title = "星渡",
            Subtitle = "新通知",
            Body = "文件已保存"
        }
    };

    public static ControlEnvelope BadgeUpdate() => new()
    {
        BadgeUpdate = new BadgeUpdate { AppBundleId = "win.app.notepad", BadgeText = "3" }
    };

    public static ControlEnvelope HostScreenPowerState() => new()
    {
        HostScreenPowerState = new HostScreenPowerState
        {
            Supported = true,
            AllowedByHost = true,
            PhysicalLan = false,
            ScreenOffActive = true,
            StatusHint = "已息屏"
        }
    };

    public static ControlEnvelope HostScreenPowerRequest() => new()
    {
        HostScreenPowerReq = new HostScreenPowerRequest { ScreenOff = true }
    };
}
