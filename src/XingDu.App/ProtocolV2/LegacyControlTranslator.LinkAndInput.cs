using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

internal static partial class LegacyControlTranslator
{
    private static bool ToV2LinkQuality(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.LinkQuality = new LinkQuality
        {
            Mode = ToRouteMode(msg.LinkMode, msg.LinkTransport),
            Transport = ToTransportKind(msg.LinkTransport),
            RttMs = msg.RttMs ?? 0,
            PeerOs = msg.PeerOs ?? ""
        };
        return true;
    }

    private static bool FromV2LinkQuality(LinkQuality value, ControlEventMessage msg)
    {
        msg.Type = "link_quality";
        msg.LinkMode = FromRouteMode(value.Mode);
        msg.LinkTransport = FromTransportKind(value.Mode, value.Transport);
        msg.RttMs = value.RttMs;
        msg.PeerOs = value.PeerOs;
        return true;
    }

    private static RouteMode ToRouteMode(string? mode, string? transport)
    {
        if (string.Equals(mode, "lan", StringComparison.OrdinalIgnoreCase)) return RouteMode.Lan;
        if (string.Equals(mode, "wan_direct", StringComparison.OrdinalIgnoreCase)) return RouteMode.WanDirect;
        if (string.Equals(mode, "wan_relay", StringComparison.OrdinalIgnoreCase)) return RouteMode.WanRelay;
        if (string.Equals(transport, "tailscale_pending", StringComparison.OrdinalIgnoreCase)) return RouteMode.TailscalePending;
        if (string.Equals(transport, "tailscale", StringComparison.OrdinalIgnoreCase)) return RouteMode.Tailscale;
        if (string.Equals(transport, "iroh", StringComparison.OrdinalIgnoreCase)) return RouteMode.Iroh;
        return RouteMode.Unspecified;
    }

    private static TransportKind ToTransportKind(string? transport)
    {
        if (string.Equals(transport, "tcp", StringComparison.OrdinalIgnoreCase)) return TransportKind.Tcp;
        if (string.Equals(transport, "udp", StringComparison.OrdinalIgnoreCase)) return TransportKind.Udp;
        if (string.Equals(transport, "relay", StringComparison.OrdinalIgnoreCase)) return TransportKind.Relay;
        return TransportKind.Unspecified;
    }

    private static string FromRouteMode(RouteMode mode) => mode switch
    {
        RouteMode.Lan => "lan",
        RouteMode.WanDirect or RouteMode.Tailscale or RouteMode.TailscalePending or RouteMode.Iroh => "wan_direct",
        RouteMode.WanRelay => "wan_relay",
        _ => ""
    };

    private static string FromTransportKind(RouteMode mode, TransportKind transport) => transport switch
    {
        TransportKind.Tcp => "tcp",
        TransportKind.Udp => "udp",
        TransportKind.Relay => "relay",
        _ => mode switch
        {
            RouteMode.Tailscale => "tailscale",
            RouteMode.TailscalePending => "tailscale_pending",
            RouteMode.Iroh => "iroh",
            RouteMode.Lan => "lan",
            _ => ""
        }
    };

    private static bool ToV2RelayBudget(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.RelayBudget = new RelayBudget
        {
            MaxLongEdge = msg.MaxLongEdge ?? 0,
            MaxFps = msg.MaxFps ?? 0,
            MaxBitrateKbps = msg.MaxBitrateKbps ?? 0
        };
        return true;
    }

    private static bool FromV2RelayBudget(RelayBudget value, ControlEventMessage msg)
    {
        msg.Type = "relay_budget";
        msg.MaxLongEdge = value.MaxLongEdge;
        msg.MaxFps = value.MaxFps;
        msg.MaxBitrateKbps = value.MaxBitrateKbps;
        return true;
    }

    private static bool ToV2CongestionHint(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.CongestionHint = new CongestionHint { WindowId = msg.WindowId ?? 0 };
        return true;
    }

    private static bool FromV2CongestionHint(CongestionHint value, ControlEventMessage msg)
    {
        msg.Type = "congestion_hint";
        msg.WindowId = (uint)value.WindowId;
        return true;
    }

    private static bool ToV2StreamQuality(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.StreamQuality = new StreamQuality
        {
            QualityMode = msg.QualityMode ?? 0,
            MaxLongEdge = msg.MaxLongEdge ?? 0,
            MaxFps = msg.MaxFps ?? 0,
            MaxBitrateKbps = msg.MaxBitrateKbps ?? 0,
            PreferHevc = msg.PreferHevc ?? false,
            HevcUnsupported = msg.HevcUnsupported ?? false
        };
        return true;
    }

    private static bool FromV2StreamQuality(StreamQuality value, ControlEventMessage msg)
    {
        msg.Type = "stream_quality";
        msg.QualityMode = value.QualityMode;
        msg.MaxLongEdge = value.MaxLongEdge;
        msg.MaxFps = value.MaxFps;
        msg.MaxBitrateKbps = value.MaxBitrateKbps;
        msg.PreferHevc = value.PreferHevc;
        msg.HevcUnsupported = value.HevcUnsupported;
        return true;
    }

    private static bool ToV2AudioControl(ControlEventMessage msg, ControlEnvelope envelope)
    {
        var control = new AudioControl { AudioEnabled = msg.AudioEnabled ?? true };
        if (msg.MuteHost.HasValue) control.MuteHost = msg.MuteHost.Value;
        envelope.AudioControl = control;
        return true;
    }

    private static bool FromV2AudioControl(AudioControl value, ControlEventMessage msg)
    {
        msg.Type = "audio_control";
        msg.AudioEnabled = value.AudioEnabled;
        msg.MuteHost = value.HasMuteHost ? value.MuteHost : null;
        return true;
    }

    private static bool ToV2Mouse(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.Mouse = new MouseEvent
        {
            WindowId = msg.WindowId ?? 0,
            X = msg.X ?? 0f,
            Y = msg.Y ?? 0f,
            EventType = ToMouseEventType(msg.EventType),
            Button = ToMouseButton(msg.Button),
            ClickCount = msg.ClickCount ?? 0,
            Modifiers = msg.Modifiers ?? 0
        };
        return true;
    }

    private static bool FromV2Mouse(MouseEvent value, ControlEventMessage msg)
    {
        msg.Type = "mouse";
        msg.WindowId = (uint)value.WindowId;
        msg.X = value.X;
        msg.Y = value.Y;
        msg.EventType = FromMouseEventType(value.EventType);
        msg.Button = FromMouseButton(value.Button);
        msg.ClickCount = value.ClickCount;
        msg.Modifiers = value.Modifiers;
        return true;
    }

    private static MouseEventType ToMouseEventType(int? value) => value switch
    {
        0 => MouseEventType.MouseEventMove,
        1 => MouseEventType.MouseEventDown,
        2 => MouseEventType.MouseEventUp,
        3 => MouseEventType.MouseEventDrag,
        4 => MouseEventType.MouseEventExit,
        _ => MouseEventType.MouseEventUnspecified
    };

    private static int? FromMouseEventType(MouseEventType value) => value switch
    {
        MouseEventType.MouseEventMove => 0,
        MouseEventType.MouseEventDown => 1,
        MouseEventType.MouseEventUp => 2,
        MouseEventType.MouseEventDrag => 3,
        MouseEventType.MouseEventExit => 4,
        _ => null
    };

    private static MouseButton ToMouseButton(uint? value) => value switch
    {
        0 => MouseButton.Left,
        1 => MouseButton.Right,
        2 => MouseButton.Middle,
        _ => MouseButton.Unspecified
    };

    private static uint? FromMouseButton(MouseButton value) => value switch
    {
        MouseButton.Left => 0,
        MouseButton.Right => 1,
        MouseButton.Middle => 2,
        _ => null
    };

    private static bool ToV2Scroll(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.Scroll = new ScrollEvent
        {
            WindowId = msg.WindowId ?? 0,
            X = msg.X ?? 0f,
            Y = msg.Y ?? 0f,
            DeltaX = msg.DeltaX ?? 0f,
            DeltaY = msg.DeltaY ?? 0f,
            IsContinuous = msg.IsContinuous ?? true,
            Modifiers = msg.Modifiers ?? 0,
            ScrollPhase = msg.ScrollPhase ?? 0,
            MomentumPhase = msg.MomentumPhase ?? 0
        };
        return true;
    }

    private static bool FromV2Scroll(ScrollEvent value, ControlEventMessage msg)
    {
        msg.Type = "scroll";
        msg.WindowId = (uint)value.WindowId;
        msg.X = value.X;
        msg.Y = value.Y;
        msg.DeltaX = value.DeltaX;
        msg.DeltaY = value.DeltaY;
        msg.IsContinuous = value.IsContinuous;
        msg.Modifiers = value.Modifiers;
        msg.ScrollPhase = value.ScrollPhase;
        msg.MomentumPhase = value.MomentumPhase;
        return true;
    }

    private static bool ToV2Key(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.Key = new KeyEvent
        {
            WindowId = msg.WindowId ?? 0,
            KeyCode = msg.KeyCode ?? 0,
            IsDown = msg.IsDown ?? true,
            IsRepeat = msg.IsRepeat ?? false,
            Modifiers = msg.Modifiers ?? 0
        };
        return true;
    }

    private static bool FromV2Key(KeyEvent value, ControlEventMessage msg)
    {
        msg.Type = "key";
        msg.WindowId = (uint)value.WindowId;
        msg.KeyCode = value.KeyCode;
        msg.IsDown = value.IsDown;
        msg.IsRepeat = value.IsRepeat;
        msg.Modifiers = value.Modifiers;
        return true;
    }

    private static bool ToV2TextCommit(ControlEventMessage msg, ControlEnvelope envelope)
    {
        envelope.TextCommit = new TextCommit
        {
            WindowId = msg.WindowId ?? 0,
            Text = msg.Text ?? ""
        };
        return true;
    }

    private static bool FromV2TextCommit(TextCommit value, ControlEventMessage msg)
    {
        msg.Type = "text_commit";
        msg.WindowId = (uint)value.WindowId;
        msg.Text = value.Text;
        return true;
    }
}
