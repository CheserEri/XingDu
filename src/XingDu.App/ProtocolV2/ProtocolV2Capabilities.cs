using System.Globalization;
using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

/// <summary>
/// v2 初始版本与能力声明：与 docs/protocol-v2-evolution.md 能力注册表保持一致，id 只增不改。
/// </summary>
internal static class ProtocolV2Capabilities
{
    public const uint Major = 2;
    public const uint Minor = 0;
    public const string Platform = "windows";
    public const string AppName = "xingdu";

    public const string HandshakeCapability = "signaling.handshake";
    public const string AuthPinCapability = "signaling.auth.pin";
    public const string AuthCertChallengeCapability = "signaling.auth.cert_challenge";

    private static readonly string[] CapabilityIds =
    {
        "core.error",
        "core.file_transfer_control",
        "core.terminal",
        "control.link_quality",
        "control.stream_quality",
        "control.window_topology",
        "control.app_list",
        "control.single_window_resize",
        "control.app_action",
        "control.mobile_viewport",
        "control.input.mouse",
        "control.input.scroll",
        "control.input.keyboard",
        "control.clipboard.text",
        "control.clipboard.image",
        "control.notifications",
        "control.screen_power",
        HandshakeCapability,
        AuthPinCapability,
        AuthCertChallengeCapability,
        "signaling.rendezvous"
    };

    public static ProtocolVersion SupportedVersion => new() { Major = Major, Minor = Minor };

    public static List<Capability> CreateCapabilities()
    {
        var list = new List<Capability>(CapabilityIds.Length);
        foreach (string id in CapabilityIds)
            list.Add(new Capability { Id = id, Version = 1 });
        return list;
    }

    // PIN 配对是基线必需认证方式；证书挑战只是免密备选，不能同时强制 required，避免只支持 PIN 的对端被拒。
    public static List<Capability> CreateRequiredCapabilities()
    {
        return new List<Capability>
        {
            new() { Id = AuthPinCapability, Version = 1 }
        };
    }

    public static ClientHello CreateClientHello(string deviceId, string deviceName)
    {
        var hello = new ClientHello
        {
            MinVersion = SupportedVersion,
            MaxVersion = SupportedVersion,
            Info = new ClientInfo
            {
                Platform = Platform,
                AppVersion = AppVersion.Current,
                DeviceId = deviceId ?? "",
                DeviceName = deviceName ?? "",
                Locale = CultureInfo.CurrentUICulture.Name
            }
        };
        hello.Capabilities.AddRange(CreateCapabilities());
        hello.RequiredCapabilities.AddRange(CreateRequiredCapabilities());
        return hello;
    }

    public static PeerInfo CreatePeerInfo(
        string deviceId,
        string deviceName,
        string deviceCode,
        string endpointId,
        string os)
    {
        return new PeerInfo
        {
            DeviceId = deviceId ?? "",
            DeviceName = deviceName ?? "",
            DeviceCode = deviceCode ?? "",
            EndpointId = endpointId ?? "",
            Os = string.IsNullOrWhiteSpace(os) ? Platform : os,
            App = AppName,
            AppVersion = AppVersion.Current
        };
    }
}
