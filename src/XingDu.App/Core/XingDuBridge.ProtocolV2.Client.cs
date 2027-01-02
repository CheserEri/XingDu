using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;

namespace XingDu.Shared;

public sealed partial class XingDuBridge
{
    private sealed record V2ClientAuthResult(bool Ok, string Error, PeerInfo? Host)
    {
        public static V2ClientAuthResult Failed(string error) => new(false, error, null);
    }

    private async Task RunClientConnectV2Async(string target, ushort defaultPort, string pin)
    {
        TransportConnection? conn = null;
        SslStream? ssl = null;
        PeerChannel? channel = null;
        bool connected = false;
        try
        {
            conn = await ConnectTargetAsync(target, defaultPort, CancellationToken.None).ConfigureAwait(false);
            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
#pragma warning disable CA5359 // 与 v1 相同：连接后按设备证书指纹 TOFU 钉扎，不使用系统 CA 链校验
            ssl = new SslStream(conn.Stream, false, (_, _, _, _) => true);
#pragma warning restore CA5359
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "xingdu.local",
                EnabledSslProtocols = SslProtocols.None,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, connectCts.Token).ConfigureAwait(false);

            byte[]? clientCertDer = TryExportClientCertificateDer();
            V2ClientAuthResult auth = await RunClientV2AuthAsync(ssl, pin ?? "", clientCertDer, connectCts.Token).ConfigureAwait(false);
            if (!auth.Ok || auth.Host == null)
            {
                string reason = string.IsNullOrWhiteSpace(auth.Error) ? LegacyErrorMapper.DefaultAuthErrorMessage : auth.Error;
                OnStatus?.Invoke($"connect failed: {reason}");
                return;
            }

            PeerInfo host = auth.Host;
            string hostName = string.IsNullOrWhiteSpace(host.DeviceName) ? conn.RemoteEndpoint : host.DeviceName;
            string certFp = TryGetRemoteCertFingerprint(ssl);
            string? pinnedFp = _identity.GetTrustedFingerprint(host.DeviceId);
            if (!string.IsNullOrEmpty(pinnedFp) && !string.Equals(pinnedFp, certFp, StringComparison.OrdinalIgnoreCase))
            {
                XingDuLogger.Shared.Warn("SEC", $"cert fingerprint mismatch device={host.DeviceId} pinned={pinnedFp[..Math.Min(8, pinnedFp.Length)]} got={certFp[..Math.Min(8, certFp.Length)]}");
                OnStatus?.Invoke("connect failed: 对端证书指纹不匹配（可能存在中间人攻击）");
                return;
            }

            channel = new PeerChannel(conn, ssl)
            {
                Name = hostName,
                DeviceId = host.DeviceId,
                LinkMode = conn.LinkMode,
                LinkTransport = conn.LinkTransport
            };
            channel.StartSender();
            XingDuLogger.Shared.Info("RV", $"client transport mode={conn.LinkMode} transport={conn.LinkTransport} remote={conn.RemoteEndpoint} rtt={conn.RttMs}ms protocol=v2");
            lock (_sync)
            {
                _client = channel;
                _activePeerId = host.DeviceId;
            }
            connected = true;
            _identity.RecordTrusted(host.DeviceId, hostName, certFp, host.DeviceCode, host.EndpointId, allowInbound: false);
            OnStatus?.Invoke($"connected to host: {hostName}");

            while (!channel.CancellationToken.IsCancellationRequested)
            {
                byte[]? frame = await BridgeWire.ReadFrameAsync(ssl, 32 << 20, channel.CancellationToken, "v2-client").ConfigureAwait(false);
                if (frame == null) break;
                DispatchClientFrame(frame);
            }
        }
        catch (Exception ex)
        {
            if (!connected) OnStatus?.Invoke($"connect failed: {ClassifyConnectError(ex)}");
        }
        finally
        {
            if (!connected)
            {
                try { ssl?.Dispose(); } catch (Exception ex) { XingDuLogger.Shared.Warn("RV", "v2 client ssl dispose error: " + ex.Message); }
                try { conn?.Dispose(); } catch (Exception ex) { XingDuLogger.Shared.Warn("RV", "v2 client conn dispose error: " + ex.Message); }
            }
            else
            {
                bool silent;
                lock (_sync)
                {
                    silent = channel?.SilentClose ?? true;
                    if (channel != null && ReferenceEquals(_client, channel))
                    {
                        _client = null;
                        _activePeerId = "";
                    }
                }
                channel?.Dispose();
                if (!silent && !_disposed) OnStatus?.Invoke("disconnected from host");
            }
        }
    }

    private async Task<V2ClientAuthResult> RunClientV2AuthAsync(SslStream ssl, string pin, byte[]? clientCertDer, CancellationToken ct)
    {
        ClientHello clientHello = ProtocolV2Capabilities.CreateClientHello(_identity.DeviceId, _identity.DeviceName);
        await WriteV2SignalingAsync(ssl, new SignalingMessage { ClientHello = clientHello }, ct).ConfigureAwait(false);
        SignalingMessage? helloReply = await ReadV2SignalingAsync(ssl, 1 << 20, ct).ConfigureAwait(false);
        if (helloReply == null) return V2ClientAuthResult.Failed("握手失败");
        if (helloReply.BodyCase == SignalingMessage.BodyOneofCase.Error)
            return V2ClientAuthResult.Failed(LegacyErrorMapper.ToLegacyText(helloReply.Error, "握手失败"));
        if (helloReply.BodyCase != SignalingMessage.BodyOneofCase.ServerHello || helloReply.ServerHello == null)
            return V2ClientAuthResult.Failed("握手失败");

        Error? validation = ProtocolNegotiator.ValidateServerHello(clientHello, helloReply.ServerHello);
        if (validation != null) return V2ClientAuthResult.Failed(LegacyErrorMapper.ToLegacyText(validation, "握手失败"));

        SignalingMessage authRequest = LegacySignalingTranslator.CreateAuthRequest(
            _identity.DeviceId,
            _identity.DeviceName,
            _identity.DeviceCode,
            _identity.EndpointId,
            "windows",
            "xingdu",
            pin,
            clientCertDer);
        await WriteV2SignalingAsync(ssl, authRequest, ct).ConfigureAwait(false);
        return await ReadClientV2AuthResultAsync(ssl, ct).ConfigureAwait(false);
    }

    private async Task<V2ClientAuthResult> ReadClientV2AuthResultAsync(SslStream ssl, CancellationToken ct)
    {
        for (int round = 0; round < 4; round++)
        {
            SignalingMessage? response = await ReadV2SignalingAsync(ssl, 1 << 20, ct).ConfigureAwait(false);
            if (response == null) return V2ClientAuthResult.Failed("握手失败");
            switch (response.BodyCase)
            {
                case SignalingMessage.BodyOneofCase.AuthChallenge when response.AuthChallenge != null:
                {
                    byte[] nonce = response.AuthChallenge.Nonce.ToByteArray();
                    if (!TrySignNonce(nonce, out byte[] signature))
                        return V2ClientAuthResult.Failed("设备密钥不可用");
                    await WriteV2SignalingAsync(ssl, LegacySignalingTranslator.CreateAuthProof(signature), ct).ConfigureAwait(false);
                    continue;
                }
                case SignalingMessage.BodyOneofCase.AuthResult when response.AuthResult != null:
                {
                    AuthResult result = response.AuthResult;
                    if (result.OutcomeCase == AuthResult.OutcomeOneofCase.Ok && result.Ok != null)
                        return new V2ClientAuthResult(true, "", result.Ok);
                    string error = result.OutcomeCase == AuthResult.OutcomeOneofCase.Error
                        ? LegacyErrorMapper.ToLegacyText(result.Error)
                        : LegacyErrorMapper.DefaultAuthErrorMessage;
                    return V2ClientAuthResult.Failed(error);
                }
                case SignalingMessage.BodyOneofCase.Error:
                    return V2ClientAuthResult.Failed(LegacyErrorMapper.ToLegacyText(response.Error));
                default:
                    return V2ClientAuthResult.Failed("握手失败");
            }
        }
        return V2ClientAuthResult.Failed("握手失败");
    }

    private bool TrySignNonce(byte[] nonce, out byte[] signature)
    {
        signature = Array.Empty<byte>();
        using RSA? rsaPriv = _identity.GetCertificate().GetRSAPrivateKey();
        if (rsaPriv == null) return false;
        signature = rsaPriv.SignData(nonce, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return true;
    }

    private byte[]? TryExportClientCertificateDer()
    {
        try
        {
            return _identity.GetCertificate().Export(X509ContentType.Cert);
        }
        catch (CryptographicException ex)
        {
            XingDuLogger.Shared.Warn("SEC", "export client cert failed: " + ex.Message);
            return null;
        }
    }

    private static string TryGetRemoteCertFingerprint(SslStream ssl)
    {
        try
        {
            if (ssl.RemoteCertificate == null) return "";
            return Convert.ToHexString(SHA256.HashData(ssl.RemoteCertificate.GetRawCertData())).ToLowerInvariant();
        }
        catch (CryptographicException ex)
        {
            XingDuLogger.Shared.Warn("SEC", "remote cert fingerprint failed: " + ex.Message);
            return "";
        }
    }
}
