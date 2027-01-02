using System.Text;
using System.Text.Json;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;
using Xunit;

namespace XingDu.App.Tests;

public class LegacySignalingTranslationTests
{
    [Fact]
    public void AuthRequest_旧JSON与v2互转保持字段与证书字节()
    {
        string json = "{\"t\":\"auth\",\"device_id\":\"client-device-id\",\"device_name\":\"测试控制端\",\"device_code\":\"987654321\",\"endpoint_id\":\"ffeeddccbbaa99887766554433221100\",\"os\":\"windows\",\"app\":\"xingdu\",\"pin\":\"123456\",\"cert\":\"MIACAQ==\"}";
        Assert.True(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes(json), out SignalingMessage? message));
        Assert.Equal(SignalingMessage.BodyOneofCase.AuthRequest, message!.BodyCase);
        AuthRequest request = message.AuthRequest;
        Assert.Equal("client-device-id", request.DeviceId);
        Assert.Equal("测试控制端", request.DeviceName);
        Assert.Equal("987654321", request.DeviceCode);
        Assert.Equal("ffeeddccbbaa99887766554433221100", request.EndpointId);
        Assert.Equal("windows", request.Os);
        Assert.Equal("xingdu", request.App);
        Assert.Equal("123456", request.Pin);
        Assert.Equal(Convert.FromBase64String("MIACAQ=="), request.ClientCertificateDer.ToByteArray());

        Assert.True(LegacySignalingTranslator.TryBuildLegacyAuthJson(message, out string? rebuilt));
        Assert.True(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes(rebuilt!), out SignalingMessage? reparsed));
        Assert.Equal(message, reparsed);
    }

    [Fact]
    public void 旧握手消息五类_均可互转()
    {
        string challengeJson = "{\"t\":\"auth_challenge\",\"nonce\":\"CQgHBg==\"}";
        Assert.True(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes(challengeJson), out SignalingMessage? challenge));
        Assert.Equal(SignalingMessage.BodyOneofCase.AuthChallenge, challenge!.BodyCase);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, challenge.AuthChallenge.Nonce.ToByteArray());
        Assert.True(LegacySignalingTranslator.TryBuildLegacyAuthJson(challenge, out string? rebuiltChallenge));
        Assert.Contains("\"nonce\":\"CQgHBg==\"", rebuiltChallenge);

        string signJson = "{\"t\":\"auth_sign\",\"signature\":\"qrvM3Q==\"}";
        Assert.True(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes(signJson), out SignalingMessage? proof));
        Assert.Equal(SignalingMessage.BodyOneofCase.AuthProof, proof!.BodyCase);
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, proof.AuthProof.Signature.ToByteArray());
        Assert.True(LegacySignalingTranslator.TryBuildLegacyAuthJson(proof, out string? rebuiltProof));
        Assert.Contains("\"t\":\"auth_sign\"", rebuiltProof);

        string okJson = "{\"t\":\"auth_ok\",\"device_id\":\"host-1\",\"device_name\":\"被控机\",\"device_code\":\"123456789\",\"endpoint_id\":\"abcd\",\"os\":\"windows\"}";
        Assert.True(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes(okJson), out SignalingMessage? ok));
        Assert.Equal(SignalingMessage.BodyOneofCase.AuthResult, ok!.BodyCase);
        Assert.Equal(AuthResult.OutcomeOneofCase.Ok, ok.AuthResult.OutcomeCase);
        Assert.Equal("host-1", ok.AuthResult.Ok.DeviceId);
        Assert.Equal("被控机", ok.AuthResult.Ok.DeviceName);
        Assert.True(LegacySignalingTranslator.TryBuildLegacyAuthJson(ok, out string? rebuiltOk));
        Assert.Contains("\"t\":\"auth_ok\"", rebuiltOk);
        Assert.Contains("\"device_code\":\"123456789\"", rebuiltOk);
    }

    [Fact]
    public void 认证错误文本_映射到结构化错误码并保留原文()
    {
        string pinJson = "{\"t\":\"auth_err\",\"error\":\"设备代码不存在或访问密码错误\"}";
        Assert.True(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes(pinJson), out SignalingMessage? pinError));
        Error pin = pinError!.AuthResult.Error;
        Assert.Equal(ErrorCode.AuthPinInvalid, pin.Code);
        Assert.Equal(LegacyErrorMapper.PinErrorMessage, pin.Detail);
        Assert.True(LegacySignalingTranslator.TryBuildLegacyAuthJson(pinError, out string? rebuiltPin));
        using (JsonDocument rebuiltDoc = JsonDocument.Parse(rebuiltPin!))
            Assert.Equal(LegacyErrorMapper.PinErrorMessage, rebuiltDoc.RootElement.GetProperty("error").GetString());

        string sigJson = "{\"t\":\"auth_err\",\"error\":\"设备密钥校验失败\"}";
        Assert.True(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes(sigJson), out SignalingMessage? sigError));
        Assert.Equal(ErrorCode.AuthSignatureInvalid, sigError!.AuthResult.Error.Code);

        SignalingMessage? builtError = LegacySignalingTranslator.CreateErrorMessage(
            LegacyErrorMapper.FromLegacyText(LegacyErrorMapper.PinErrorMessage));
        Assert.True(LegacySignalingTranslator.TryBuildLegacyAuthJson(builtError, out string? errorJson));
        using (JsonDocument errorDoc = JsonDocument.Parse(errorJson!))
        {
            Assert.Equal("auth_err", errorDoc.RootElement.GetProperty("t").GetString());
            Assert.Equal(LegacyErrorMapper.PinErrorMessage, errorDoc.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public void 构造方法_生成正确消息体并拒绝非握手消息()
    {
        SignalingMessage request = LegacySignalingTranslator.CreateAuthRequest("d", "n", "c", "e", "windows", "xingdu", "0000", new byte[] { 1, 2 });
        Assert.Equal(SignalingMessage.BodyOneofCase.AuthRequest, request.BodyCase);
        Assert.Equal(new byte[] { 1, 2 }, request.AuthRequest.ClientCertificateDer.ToByteArray());

        SignalingMessage challenge = LegacySignalingTranslator.CreateAuthChallenge(new byte[] { 3, 4 });
        Assert.Equal(new byte[] { 3, 4 }, challenge.AuthChallenge.Nonce.ToByteArray());
        SignalingMessage proof = LegacySignalingTranslator.CreateAuthProof(new byte[] { 5, 6 });
        Assert.Equal(new byte[] { 5, 6 }, proof.AuthProof.Signature.ToByteArray());

        var peer = new PeerInfo { DeviceId = "host", DeviceName = "host-name" };
        SignalingMessage resultOk = LegacySignalingTranslator.CreateAuthResultOk(peer);
        Assert.Equal(AuthResult.OutcomeOneofCase.Ok, resultOk.AuthResult.OutcomeCase);

        Assert.False(LegacySignalingTranslator.TryBuildLegacyAuthJson(GoldenSignalingSamples.ClientHello(), out _));
        Assert.False(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes("{\"t\":\"unknown\"}"), out _));
        Assert.False(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes("not-json"), out _));
        Assert.False(LegacySignalingTranslator.TryParseLegacyAuthJson(Encoding.UTF8.GetBytes("{\"t\":\"auth\",\"cert\":\"bad!!\"}"), out _));
    }
}
