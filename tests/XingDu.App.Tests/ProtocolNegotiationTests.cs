using XingDu.Protocol.V2;
using XingDu.ProtocolV2;
using Xunit;

namespace XingDu.App.Tests;

public class ProtocolNegotiationTests
{
    private static ProtocolVersion Version(uint major, uint minor) => new() { Major = major, Minor = minor };

    private static ClientHello Hello(ProtocolVersion min, ProtocolVersion max, params Capability[] required)
    {
        var hello = new ClientHello
        {
            MinVersion = min,
            MaxVersion = max,
            Capabilities =
            {
                new Capability { Id = "control.input.mouse", Version = 3 },
                new Capability { Id = "control.input.keyboard", Version = 1 }
            }
        };
        hello.RequiredCapabilities.AddRange(required);
        return hello;
    }

    private static List<Capability> ServerCaps() => new()
    {
        new Capability { Id = "control.input.mouse", Version = 2 },
        new Capability { Id = "control.input.keyboard", Version = 1 },
        new Capability { Id = "control.clipboard.text", Version = 1 }
    };

    [Fact]
    public void 版本选择_取最高共同版本并交集能力()
    {
        ClientHello hello = Hello(Version(2, 0), Version(2, 2));
        NegotiationResult result = ProtocolNegotiator.Select(hello, Version(2, 0), Version(2, 1), ServerCaps(), new PeerInfo { DeviceId = "host" });

        Assert.True(result.Success);
        Assert.NotNull(result.Hello);
        Assert.Equal(2u, result.Hello!.SelectedVersion.Major);
        Assert.Equal(1u, result.Hello.SelectedVersion.Minor);
        Assert.Equal("host", result.Hello.Info.DeviceId);
        Assert.Equal(2, result.Hello.NegotiatedCapabilities.Count);
        Assert.Equal("control.input.keyboard", result.Hello.NegotiatedCapabilities[0].Id);
        Assert.Equal(1u, result.Hello.NegotiatedCapabilities[0].Version);
        Assert.Equal("control.input.mouse", result.Hello.NegotiatedCapabilities[1].Id);
        Assert.Equal(2u, result.Hello.NegotiatedCapabilities[1].Version);
    }

    [Fact]
    public void 版本选择_主版本不一致或区间无交集失败()
    {
        NegotiationResult wrongMajor = ProtocolNegotiator.Select(
            Hello(Version(1, 0), Version(1, 9)), Version(2, 0), Version(2, 0), ServerCaps(), null);
        Assert.False(wrongMajor.Success);
        Assert.Equal(ErrorCode.ProtocolVersionUnsupported, wrongMajor.Error!.Code);

        NegotiationResult noOverlap = ProtocolNegotiator.Select(
            Hello(Version(2, 3), Version(2, 5)), Version(2, 0), Version(2, 2), ServerCaps(), null);
        Assert.False(noOverlap.Success);
        Assert.Equal(ErrorCode.ProtocolVersionUnsupported, noOverlap.Error!.Code);
        Assert.Contains(noOverlap.Error.Args, arg => arg.Key == "client_min" && arg.Value == "2.3");
        Assert.Contains(noOverlap.Error.Args, arg => arg.Key == "server_max" && arg.Value == "2.2");
    }

    [Fact]
    public void 必需能力缺失或版本不足失败()
    {
        NegotiationResult missing = ProtocolNegotiator.Select(
            Hello(Version(2, 0), Version(2, 0), new Capability { Id = "signaling.auth.pin", Version = 1 }),
            Version(2, 0), Version(2, 0), ServerCaps(), null);
        Assert.False(missing.Success);
        Assert.Equal(ErrorCode.CapabilityRequiredUnsupported, missing.Error!.Code);
        Assert.Contains(missing.Error.Args, arg => arg.Key == "missing_capability" && arg.Value == "signaling.auth.pin");

        NegotiationResult tooHigh = ProtocolNegotiator.Select(
            Hello(Version(2, 0), Version(2, 0), new Capability { Id = "control.input.mouse", Version = 3 }),
            Version(2, 0), Version(2, 0), ServerCaps(), null);
        Assert.False(tooHigh.Success);
        Assert.Equal(ErrorCode.CapabilityRequiredUnsupported, tooHigh.Error!.Code);
        Assert.Contains(tooHigh.Error.Args, arg => arg.Key == "required_version" && arg.Value == "3");
        Assert.Contains(tooHigh.Error.Args, arg => arg.Key == "available_version" && arg.Value == "2");
    }

    [Fact]
    public void 客户端校验ServerHello版本区间与必需能力()
    {
        ClientHello hello = Hello(Version(2, 0), Version(2, 2), new Capability { Id = "signaling.auth.pin", Version = 1 });
        var ok = new ServerHello
        {
            SelectedVersion = Version(2, 1),
            NegotiatedCapabilities = { new Capability { Id = "signaling.auth.pin", Version = 1 } }
        };
        Assert.Null(ProtocolNegotiator.ValidateServerHello(hello, ok));

        var outOfRange = new ServerHello
        {
            SelectedVersion = Version(2, 3),
            NegotiatedCapabilities = { new Capability { Id = "signaling.auth.pin", Version = 1 } }
        };
        Assert.Equal(ErrorCode.ProtocolVersionUnsupported, ProtocolNegotiator.ValidateServerHello(hello, outOfRange)!.Code);

        var missingRequired = new ServerHello { SelectedVersion = Version(2, 0) };
        Assert.Equal(ErrorCode.CapabilityRequiredUnsupported, ProtocolNegotiator.ValidateServerHello(hello, missingRequired)!.Code);

        Assert.Equal(ErrorCode.ProtocolMalformed, ProtocolNegotiator.ValidateServerHello(hello, null)!.Code);
    }

    [Fact]
    public void 默认能力表与ClientHello声明版本一致()
    {
        List<Capability> capabilities = ProtocolV2Capabilities.CreateCapabilities();
        Assert.All(capabilities, capability =>
        {
            Assert.False(string.IsNullOrWhiteSpace(capability.Id));
            Assert.Equal(1u, capability.Version);
        });
        Assert.Contains(capabilities, capability => capability.Id == ProtocolV2Capabilities.AuthPinCapability);
        Assert.Contains(capabilities, capability => capability.Id == ProtocolV2Capabilities.AuthCertChallengeCapability);

        ClientHello hello = ProtocolV2Capabilities.CreateClientHello("dev-1", "测试机");
        Assert.Equal(2u, hello.MinVersion.Major);
        Assert.Equal(0u, hello.MinVersion.Minor);
        Assert.Equal(hello.MinVersion, hello.MaxVersion);
        Assert.Equal("windows", hello.Info.Platform);
        Assert.Equal("dev-1", hello.Info.DeviceId);
        Assert.Equal("测试机", hello.Info.DeviceName);
        Assert.Contains(hello.RequiredCapabilities, capability => capability.Id == ProtocolV2Capabilities.AuthPinCapability);
        Assert.DoesNotContain(hello.RequiredCapabilities, capability => capability.Id == ProtocolV2Capabilities.AuthCertChallengeCapability);
    }
}
