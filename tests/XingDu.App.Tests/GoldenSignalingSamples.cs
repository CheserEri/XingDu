using Google.Protobuf;
using XingDu.Protocol.V2;

namespace XingDu.App.Tests;

internal static class GoldenSignalingSamples
{
    public static SignalingMessage ClientHello()
    {
        return new SignalingMessage
        {
            ClientHello = new ClientHello
            {
                MinVersion = new ProtocolVersion { Major = 2, Minor = 0 },
                MaxVersion = new ProtocolVersion { Major = 2, Minor = 2 },
                Capabilities =
                {
                    new Capability { Id = "control.input.mouse", Version = 1 },
                    new Capability { Id = "control.input.keyboard", Version = 1 }
                },
                RequiredCapabilities = { new Capability { Id = "signaling.auth.pin", Version = 1 } },
                Info = new ClientInfo
                {
                    Platform = "windows",
                    AppVersion = "0.14.6",
                    DeviceId = "client-device-id",
                    DeviceName = "测试控制端",
                    Locale = "zh-CN"
                }
            }
        };
    }

    public static SignalingMessage ServerHello()
    {
        return new SignalingMessage
        {
            ServerHello = new ServerHello
            {
                SelectedVersion = new ProtocolVersion { Major = 2, Minor = 0 },
                NegotiatedCapabilities =
                {
                    new Capability { Id = "control.input.mouse", Version = 1 },
                    new Capability { Id = "signaling.auth.pin", Version = 1 }
                },
                Info = new PeerInfo
                {
                    DeviceId = "host-device-id",
                    DeviceName = "测试被控端",
                    DeviceCode = "123456789",
                    EndpointId = "00112233445566778899aabbccddeeff",
                    Os = "windows",
                    App = "xingdu",
                    AppVersion = "0.14.6"
                },
                ServerNonce = ByteString.CopyFrom(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 })
            }
        };
    }

    public static SignalingMessage AuthRequest()
    {
        return new SignalingMessage
        {
            AuthRequest = new AuthRequest
            {
                DeviceId = "client-device-id",
                DeviceName = "测试控制端",
                DeviceCode = "987654321",
                EndpointId = "ffeeddccbbaa99887766554433221100",
                Os = "windows",
                App = "xingdu",
                Pin = "123456",
                ClientCertificateDer = ByteString.CopyFrom(new byte[] { 0x30, 0x82, 0x01, 0x02 })
            }
        };
    }

    public static SignalingMessage AuthChallenge()
        => new() { AuthChallenge = new AuthChallenge { Nonce = ByteString.CopyFrom(new byte[] { 9, 8, 7, 6 }) } };

    public static SignalingMessage AuthProof()
        => new() { AuthProof = new AuthProof { Signature = ByteString.CopyFrom(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }) } };

    public static SignalingMessage AuthResultOk()
    {
        return new SignalingMessage
        {
            AuthResult = new AuthResult
            {
                Ok = new PeerInfo
                {
                    DeviceId = "host-device-id",
                    DeviceName = "测试被控端",
                    DeviceCode = "123456789",
                    EndpointId = "00112233445566778899aabbccddeeff",
                    Os = "windows",
                    App = "xingdu",
                    AppVersion = "0.14.6"
                }
            }
        };
    }

    public static SignalingMessage AuthResultError()
    {
        return new SignalingMessage
        {
            AuthResult = new AuthResult
            {
                Error = new Error
                {
                    Code = ErrorCode.AuthPinInvalid,
                    MessageKey = "auth.err.pin_invalid",
                    Detail = "设备代码不存在或访问密码错误"
                }
            }
        };
    }

    public static SignalingMessage SignalingError()
    {
        return new SignalingMessage
        {
            Error = new Error
            {
                Code = ErrorCode.ProtocolVersionUnsupported,
                MessageKey = "protocol.err.version_unsupported",
                Args =
                {
                    new ErrorArg { Key = "client_min", Value = "2.0" },
                    new ErrorArg { Key = "client_max", Value = "2.0" }
                },
                Detail = "no common protocol version"
            }
        };
    }

    public static SignalingMessage RendezvousRegister()
    {
        return new SignalingMessage
        {
            RendezvousRegister = new RendezvousRegister
            {
                Ticket = "0123456789abcdef0123456789abcdef0123456789abcdef",
                DeviceCode = "123456789",
                ListenPort = 39481
            }
        };
    }

    public static SignalingMessage RendezvousQuery()
    {
        return new SignalingMessage
        {
            RendezvousQuery = new RendezvousQuery
            {
                Ticket = "abcdef0123456789abcdef0123456789abcdef0123456789",
                TargetDeviceCode = "123456789"
            }
        };
    }

    public static SignalingMessage RendezvousRegisterAck()
        => new() { RendezvousRegisterAck = new RendezvousRegisterAck { HostTtlMs = 90000, RefreshIntervalMs = 25000 } };

    public static SignalingMessage RendezvousPeer()
    {
        return new SignalingMessage
        {
            RendezvousPeer = new RendezvousPeer
            {
                HostAddress = "203.0.113.5",
                HostPort = 39491,
                SessionId = 1234567890123
            }
        };
    }

    public static SignalingMessage RendezvousPunch()
    {
        return new SignalingMessage
        {
            RendezvousPunch = new RendezvousPunch
            {
                SessionId = 1234567890123,
                ClientAddress = "198.51.100.7",
                ClientPort = 39486
            }
        };
    }

    public static SignalingMessage RendezvousPing() => new() { RendezvousPing = new RendezvousPing() };
    public static SignalingMessage RendezvousPong() => new() { RendezvousPong = new RendezvousPong() };
    public static SignalingMessage RendezvousBye() => new() { RendezvousBye = new RendezvousBye() };
}
