using System.Text.Json;
using Google.Protobuf;
using XingDu.Protocol.V2;
using XingDu.Shared;

namespace XingDu.ProtocolV2;

/// <summary>v1 认证握手 JSON（t=auth/auth_challenge/auth_sign/auth_ok/auth_err）与 v2 SignalingMessage 互转。</summary>
internal static class LegacySignalingTranslator
{
    public static SignalingMessage CreateAuthRequest(
        string deviceId,
        string deviceName,
        string deviceCode,
        string endpointId,
        string os,
        string app,
        string pin,
        byte[]? clientCertificateDer)
    {
        return new SignalingMessage
        {
            AuthRequest = new AuthRequest
            {
                DeviceId = deviceId ?? "",
                DeviceName = deviceName ?? "",
                DeviceCode = deviceCode ?? "",
                EndpointId = endpointId ?? "",
                Os = string.IsNullOrWhiteSpace(os) ? ProtocolV2Capabilities.Platform : os,
                App = string.IsNullOrWhiteSpace(app) ? ProtocolV2Capabilities.AppName : app,
                Pin = pin ?? "",
                ClientCertificateDer = clientCertificateDer == null || clientCertificateDer.Length == 0
                    ? ByteString.Empty
                    : ByteString.CopyFrom(clientCertificateDer)
            }
        };
    }

    public static SignalingMessage CreateAuthChallenge(byte[] nonce)
    {
        return new SignalingMessage
        {
            AuthChallenge = new AuthChallenge
            {
                Nonce = nonce == null || nonce.Length == 0 ? ByteString.Empty : ByteString.CopyFrom(nonce)
            }
        };
    }

    public static SignalingMessage CreateAuthProof(byte[] signature)
    {
        return new SignalingMessage
        {
            AuthProof = new AuthProof
            {
                Signature = signature == null || signature.Length == 0 ? ByteString.Empty : ByteString.CopyFrom(signature)
            }
        };
    }

    public static SignalingMessage CreateAuthResultOk(PeerInfo peer)
    {
        return new SignalingMessage
        {
            AuthResult = new AuthResult { Ok = peer ?? new PeerInfo() }
        };
    }

    public static SignalingMessage CreateAuthResultError(Error error)
    {
        return new SignalingMessage
        {
            AuthResult = new AuthResult { Error = error ?? new Error { Code = ErrorCode.AuthFailed } }
        };
    }

    public static SignalingMessage CreateErrorMessage(Error error)
    {
        return new SignalingMessage { Error = error ?? new Error { Code = ErrorCode.Unspecified } };
    }

    public static bool TryParseLegacyAuthJson(ReadOnlySpan<byte> utf8Json, out SignalingMessage? message)
    {
        message = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions { MaxDepth = BridgeWire.MaxJsonDepth });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            string type = GetString(root, "t");
            switch (type.ToLowerInvariant())
            {
                case "auth":
                    if (!TryDecodeBase64(GetString(root, "cert"), out byte[] cert)) return false;
                    message = CreateAuthRequest(
                        GetString(root, "device_id"),
                        GetString(root, "device_name"),
                        GetString(root, "device_code"),
                        GetString(root, "endpoint_id"),
                        GetString(root, "os"),
                        GetString(root, "app"),
                        GetString(root, "pin"),
                        cert);
                    return true;
                case "auth_challenge":
                    if (!TryDecodeBase64(GetString(root, "nonce"), out byte[] nonce)) return false;
                    message = CreateAuthChallenge(nonce);
                    return true;
                case "auth_sign":
                    if (!TryDecodeBase64(GetString(root, "signature"), out byte[] signature)) return false;
                    message = CreateAuthProof(signature);
                    return true;
                case "auth_ok":
                    message = CreateAuthResultOk(new PeerInfo
                    {
                        DeviceId = GetString(root, "device_id"),
                        DeviceName = GetString(root, "device_name"),
                        DeviceCode = GetString(root, "device_code"),
                        EndpointId = GetString(root, "endpoint_id"),
                        Os = GetString(root, "os"),
                        App = GetString(root, "app")
                    });
                    return true;
                case "auth_err":
                    message = CreateAuthResultError(LegacyErrorMapper.FromLegacyText(GetString(root, "error")));
                    return true;
                default:
                    return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // JsonDocument 惰性转码字符串：非法 UTF-8 字节在 GetString() 阶段抛 InvalidOperationException。
            return false;
        }
    }

    public static bool TryBuildLegacyAuthJson(SignalingMessage? message, out string? json)
    {
        json = null;
        if (message == null) return false;
        Dictionary<string, object?>? payload = message.BodyCase switch
        {
            SignalingMessage.BodyOneofCase.AuthRequest => BuildAuthRequestJson(message.AuthRequest),
            SignalingMessage.BodyOneofCase.AuthChallenge => new Dictionary<string, object?>
            {
                ["t"] = "auth_challenge",
                ["nonce"] = Convert.ToBase64String(message.AuthChallenge.Nonce.ToByteArray())
            },
            SignalingMessage.BodyOneofCase.AuthProof => new Dictionary<string, object?>
            {
                ["t"] = "auth_sign",
                ["signature"] = Convert.ToBase64String(message.AuthProof.Signature.ToByteArray())
            },
            SignalingMessage.BodyOneofCase.AuthResult => BuildAuthResultJson(message.AuthResult),
            SignalingMessage.BodyOneofCase.Error => new Dictionary<string, object?>
            {
                ["t"] = "auth_err",
                ["error"] = LegacyErrorMapper.ToLegacyText(message.Error)
            },
            _ => null
        };
        if (payload == null) return false;
        json = JsonSerializer.Serialize(payload, BridgeWire.JsonOpts);
        return true;
    }

    private static Dictionary<string, object?>? BuildAuthRequestJson(AuthRequest? request)
    {
        if (request == null) return null;
        byte[] cert = request.ClientCertificateDer.IsEmpty ? Array.Empty<byte>() : request.ClientCertificateDer.ToByteArray();
        return new Dictionary<string, object?>
        {
            ["t"] = "auth",
            ["device_id"] = request.DeviceId,
            ["device_name"] = request.DeviceName,
            ["device_code"] = request.DeviceCode,
            ["endpoint_id"] = request.EndpointId,
            ["os"] = request.Os,
            ["app"] = request.App,
            ["pin"] = request.Pin,
            ["cert"] = cert.Length == 0 ? "" : Convert.ToBase64String(cert)
        };
    }

    private static Dictionary<string, object?>? BuildAuthResultJson(AuthResult? result)
    {
        if (result == null) return null;
        switch (result.OutcomeCase)
        {
            case AuthResult.OutcomeOneofCase.Ok:
                PeerInfo peer = result.Ok;
                return new Dictionary<string, object?>
                {
                    ["t"] = "auth_ok",
                    ["device_id"] = peer.DeviceId,
                    ["device_name"] = peer.DeviceName,
                    ["device_code"] = peer.DeviceCode,
                    ["endpoint_id"] = peer.EndpointId,
                    ["os"] = peer.Os
                };
            case AuthResult.OutcomeOneofCase.Error:
                return new Dictionary<string, object?>
                {
                    ["t"] = "auth_err",
                    ["error"] = LegacyErrorMapper.ToLegacyText(result.Error)
                };
            default:
                return null;
        }
    }

    private static string GetString(JsonElement root, string key)
        => root.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static bool TryDecodeBase64(string? value, out byte[] bytes)
    {
        if (string.IsNullOrEmpty(value))
        {
            bytes = Array.Empty<byte>();
            return true;
        }
        try
        {
            bytes = Convert.FromBase64String(value);
            return true;
        }
        catch (FormatException)
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }
}
