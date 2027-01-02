using Google.Protobuf;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;
using XingDu.Shared;
using Xunit;
using LegacyAppSummary = XingDu.Shared.RemoteAppSummary;
using LegacyAppWindowBrief = XingDu.Shared.RemoteAppWindowBrief;
using LegacyTopologyItem = XingDu.Shared.WindowTopologyItem;

namespace XingDu.App.Tests;

public partial class LegacyControlTranslationTests
{
    private static ControlEventMessage RoundTrip(ControlEventMessage input)
    {
        Assert.True(LegacyControlTranslator.TryToV2(input, out ControlEnvelope? envelope));
        Assert.NotNull(envelope);
        byte[] bytes = ProtocolV2Codec.EncodeControl(envelope!);
        Assert.True(ProtocolV2Codec.TryDecodeControl(bytes, out ControlEnvelope? decoded));
        Assert.NotNull(decoded);
        Assert.Equal(envelope, decoded);
        Assert.True(LegacyControlTranslator.TryFromV2(decoded, out ControlEventMessage? output));
        Assert.NotNull(output);
        return output!;
    }

    [Fact]
    public void 链路与流控消息_语义往返一致()
    {
        ControlEventMessage direct = RoundTrip(new ControlEventMessage
        {
            Type = "link_quality",
            LinkMode = "wan_direct",
            LinkTransport = "udp",
            RttMs = 32,
            PeerOs = "windows"
        });
        Assert.Equal("link_quality", direct.Type);
        Assert.Equal("wan_direct", direct.LinkMode);
        Assert.Equal("udp", direct.LinkTransport);
        Assert.Equal(32u, direct.RttMs);
        Assert.Equal("windows", direct.PeerOs);

        ControlEventMessage lan = RoundTrip(new ControlEventMessage { Type = "link_quality", LinkMode = "lan", LinkTransport = "lan" });
        Assert.Equal("lan", lan.LinkMode);
        Assert.Equal("lan", lan.LinkTransport);

        ControlEventMessage relay = RoundTrip(new ControlEventMessage { Type = "relay_budget", MaxLongEdge = 1280, MaxFps = 30, MaxBitrateKbps = 4000 });
        Assert.Equal(1280u, relay.MaxLongEdge);
        Assert.Equal(30u, relay.MaxFps);
        Assert.Equal(4000u, relay.MaxBitrateKbps);

        ControlEventMessage congestion = RoundTrip(new ControlEventMessage { Type = "congestion_hint", WindowId = 12345 });
        Assert.Equal(12345u, congestion.WindowId);

        ControlEventMessage quality = RoundTrip(new ControlEventMessage
        {
            Type = "stream_quality",
            QualityMode = 5,
            MaxLongEdge = 2560,
            MaxFps = 45,
            MaxBitrateKbps = 8000,
            PreferHevc = true,
            HevcUnsupported = false
        });
        Assert.Equal(5u, quality.QualityMode);
        Assert.Equal(2560u, quality.MaxLongEdge);
        Assert.Equal(45u, quality.MaxFps);
        Assert.Equal(8000u, quality.MaxBitrateKbps);
        Assert.Equal(true, quality.PreferHevc);
        Assert.Equal(false, quality.HevcUnsupported);
    }

    [Fact]
    public void 输入消息_语义往返一致()
    {
        ControlEventMessage mouse = RoundTrip(new ControlEventMessage
        {
            Type = "mouse",
            WindowId = 2147483392,
            X = 640,
            Y = 360,
            EventType = 1,
            Button = 0,
            ClickCount = 1,
            Modifiers = 0
        });
        Assert.Equal(2147483392u, mouse.WindowId);
        Assert.Equal(640f, mouse.X);
        Assert.Equal(360f, mouse.Y);
        Assert.Equal(1, mouse.EventType);
        Assert.Equal(0u, mouse.Button);
        Assert.Equal(1u, mouse.ClickCount);

        ControlEventMessage mouseExit = RoundTrip(new ControlEventMessage { Type = "mouse", WindowId = 100, EventType = 4 });
        Assert.Equal(4, mouseExit.EventType);
        Assert.Null(mouseExit.Button);

        ControlEventMessage scroll = RoundTrip(new ControlEventMessage
        {
            Type = "scroll",
            WindowId = 2147483392,
            X = 100.5f,
            Y = 200.25f,
            DeltaX = -1.5f,
            DeltaY = 2.5f,
            IsContinuous = true,
            Modifiers = 8,
            ScrollPhase = 1,
            MomentumPhase = 2
        });
        Assert.Equal(-1.5f, scroll.DeltaX);
        Assert.Equal(2.5f, scroll.DeltaY);
        Assert.Equal(true, scroll.IsContinuous);
        Assert.Equal(8u, scroll.Modifiers);
        Assert.Equal(1u, scroll.ScrollPhase);
        Assert.Equal(2u, scroll.MomentumPhase);

        ControlEventMessage key = RoundTrip(new ControlEventMessage { Type = "key", WindowId = 100, KeyCode = 13, IsDown = true, IsRepeat = false, Modifiers = 256 });
        Assert.Equal(13u, key.KeyCode);
        Assert.Equal(true, key.IsDown);
        Assert.Equal(false, key.IsRepeat);
        Assert.Equal(256u, key.Modifiers);

        ControlEventMessage text = RoundTrip(new ControlEventMessage { Type = "text_commit", WindowId = 100, Text = "你好，星渡 v2" });
        Assert.Equal("你好，星渡 v2", text.Text);

        ControlEventMessage audio = RoundTrip(new ControlEventMessage { Type = "audio_control", AudioEnabled = true, MuteHost = true });
        Assert.Equal(true, audio.AudioEnabled);
        Assert.Equal(true, audio.MuteHost);

        ControlEventMessage audioNoMute = RoundTrip(new ControlEventMessage { Type = "audio_control", AudioEnabled = false });
        Assert.Equal(false, audioNoMute.AudioEnabled);
        Assert.Null(audioNoMute.MuteHost);

        ControlEventMessage cursor = RoundTrip(new ControlEventMessage { Type = "cursor", Kind = "pointing_hand" });
        Assert.Equal("pointing_hand", cursor.Kind);
        Assert.False(LegacyControlTranslator.TryToV2(new ControlEventMessage { Type = "cursor", Kind = "unknown_shape" }, out _));
    }

    [Fact]
    public void 窗口拓扑与应用列表_图标与子项往返一致()
    {
        ControlEventMessage topology = RoundTrip(new ControlEventMessage
        {
            Type = "window_topology",
            Windows = new List<LegacyTopologyItem>
            {
                new()
                {
                    WindowId = 2147483392,
                    ParentWindowId = 0,
                    Kind = 0,
                    RelX = 0,
                    RelY = 0,
                    Width = 1920,
                    Height = 1080,
                    Title = "整桌面",
                    IconPngB64 = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47 })
                },
                new()
                {
                    WindowId = 1706796,
                    ParentWindowId = 2147483392,
                    Kind = 1,
                    RelX = 120.5f,
                    RelY = 80.25f,
                    Width = 800,
                    Height = 600,
                    Title = "记事本"
                }
            }
        });
        Assert.NotNull(topology.Windows);
        Assert.Equal(2, topology.Windows!.Count);
        Assert.Equal("整桌面", topology.Windows[0].Title);
        Assert.Equal(Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47 }), topology.Windows[0].IconPngB64);
        Assert.Equal(120.5f, topology.Windows[1].RelX);
        Assert.Equal(1, topology.Windows[1].Kind);
        Assert.Null(topology.Windows[1].IconPngB64);

        ControlEventMessage listReq = RoundTrip(new ControlEventMessage { Type = "list_apps_req", IncludeInstalled = true });
        Assert.Equal(true, listReq.IncludeInstalled);

        ControlEventMessage listResp = RoundTrip(new ControlEventMessage
        {
            Type = "list_apps_resp",
            Apps = new List<LegacyAppSummary>
            {
                new()
                {
                    BundleId = "win.app.notepad",
                    Name = "记事本",
                    EnglishName = "Notepad",
                    Pid = 4321,
                    WindowCount = 2,
                    IconPngB64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }),
                    IsInstalledOnly = true,
                    MruRank = 1,
                    CannotQuit = false,
                    ZoomSteps = 2,
                    IsZoomable = true,
                    Windows = new List<LegacyAppWindowBrief>
                    {
                        new() { WindowId = 100, Title = "无标题 - 记事本", LocationHint = "primary" },
                        new() { WindowId = 101, Title = "另存为", IsFullscreen = true, LocationHint = "secondary" }
                    }
                }
            }
        });
        LegacyAppSummary app = Assert.Single(listResp.Apps!);
        Assert.Equal("win.app.notepad", app.BundleId);
        Assert.Equal(4321u, app.Pid);
        Assert.Equal(Convert.ToBase64String(new byte[] { 1, 2, 3 }), app.IconPngB64);
        Assert.Equal(2, app.Windows.Count);
        Assert.Equal("primary", app.Windows[0].LocationHint);
        Assert.True(app.Windows[1].IsFullscreen);

        ControlEventMessage start = RoundTrip(new ControlEventMessage { Type = "start_session", BundleId = "win.app.notepad", WindowId = 100 });
        Assert.Equal("win.app.notepad", start.BundleId);
        Assert.Equal(100u, start.WindowId);
        Assert.Equal(100u, RoundTrip(new ControlEventMessage { Type = "stop_session", WindowId = 100 }).WindowId);
        ControlEventMessage resize = RoundTrip(new ControlEventMessage { Type = "resize_window", WindowId = 100, Width = 800.5f, Height = 600.25f });
        Assert.Equal(800.5f, resize.Width);
        Assert.Equal(600.25f, resize.Height);
        Assert.Equal(2147483392u, RoundTrip(new ControlEventMessage { Type = "request_keyframe", WindowId = 2147483392 }).WindowId);
    }

    [Fact]
    public void 应用动作与移动视口_枚举及三态保持()
    {
        ControlEventMessage action = RoundTrip(new ControlEventMessage { Type = "app_action", Action = 4, BundleId = "win.app.notepad", Pid = 4321, WindowId = 100 });
        Assert.Equal(4, action.Action);
        Assert.Equal(4321u, action.Pid);
        Assert.False(LegacyControlTranslator.TryToV2(new ControlEventMessage { Type = "app_action", Action = 9 }, out _));

        ControlEventMessage viewport = RoundTrip(new ControlEventMessage
        {
            Type = "mobile_viewport",
            Enabled = true,
            CanvasWidthPt = 540,
            CanvasHeightPt = 960,
            DevicePixelRatio = 2.75f,
            PreferredBaseWidth = 390,
            DeviceKind = "tablet",
            TargetWindowId = 100,
            FontZoomDelta = 1,
            HasDefaultZoomOverride = true,
            DefaultZoomSteps = -2,
            HeightOverflowPolicy = 1,
            DeferRestoreUntilDisconnect = true,
            HasDisconnectGraceOverride = true,
            DisconnectGraceSecs = 30,
            ForceRestoreAll = false
        });
        Assert.Equal(true, viewport.Enabled);
        Assert.Equal(2.75f, viewport.DevicePixelRatio);
        Assert.Equal("tablet", viewport.DeviceKind);
        Assert.Equal(-2, viewport.DefaultZoomSteps);
        Assert.Equal(true, viewport.HasDefaultZoomOverride);
        Assert.Equal(30u, viewport.DisconnectGraceSecs);
        Assert.Equal(true, viewport.HasDisconnectGraceOverride);

        Assert.True(LegacyControlTranslator.TryToV2(
            new ControlEventMessage { Type = "mobile_viewport", Enabled = true, HasDefaultZoomOverride = false, DefaultZoomSteps = 5 },
            out ControlEnvelope? noOverride));
        Assert.False(noOverride!.MobileViewport.HasDefaultZoomSteps);
        Assert.False(noOverride.MobileViewport.HasDisconnectGraceSecs);
    }
}
