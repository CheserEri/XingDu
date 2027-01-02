using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using XingDu.Protocol.V2;
using XingDu.ProtocolV2;

namespace XingDu.Shared;

public sealed partial class XingDuBridge
{
    private sealed record V2HostAuthOutcome(bool Ok, string CertFingerprint);

    private async Task HandleHostClientV2Async(TransportConnection conn, CancellationToken hostCt)
    {
        SslStream? ssl = null;
        PeerChannel? channel = null;
        string deviceId = "";
        string deviceName = "Unknown";
        try
        {
            ssl = new SslStream(conn.Stream, false);
            using var authCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
            authCts.CancelAfter(TimeSpan.FromSeconds(8));
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _identity.GetCertificate(),
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.None,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, authCts.Token).ConfigureAwait(false);

            if (!await NegotiateHostV2Async(ssl, authCts.Token).ConfigureAwait(false)) return;

            SignalingMessage? authMessage = await ReadV2SignalingAsync(ssl, 1 << 20, authCts.Token).ConfigureAwait(false);
            if (authMessage?.BodyCase != SignalingMessage.BodyOneofCase.AuthRequest || authMessage.AuthRequest == null) return;
            AuthRequest request = authMessage.AuthRequest;
            deviceId = request.DeviceId;
            deviceName = string.IsNullOrWhiteSpace(request.DeviceName) ? "Unknown" : request.DeviceName;

            V2HostAuthOutcome outcome = await VerifyV2HostAuthAsync(ssl, request, authCts.Token).ConfigureAwait(false);
            if (!outcome.Ok) return;

            _identity.RecordTrusted(deviceId, deviceName, outcome.CertFingerprint, request.DeviceCode, request.EndpointId, allowInbound: true);
            channel = new PeerChannel(conn, ssl)
            {
                Name = deviceName,
                DeviceId = deviceId,
                LinkMode = conn.LinkMode,
                LinkTransport = conn.LinkTransport
            };
            channel.StartSender();
            channel.Send(ProtocolV2Codec.SignalingFrame(
                LegacySignalingTranslator.CreateAuthResultOk(BuildHostV2PeerInfo())));
            SendHostV2CachedPayloads(channel);
            SendHostLinkState(channel, conn);
            XingDuLogger.Shared.Info("RV", $"session transport mode={conn.LinkMode} transport={conn.LinkTransport} remote={conn.RemoteEndpoint} rtt={conn.RttMs}ms protocol=v2");

            if (conn.IsUdp) StartHostV2BudgetLoop(channel, conn, hostCt);
            lock (_clientsGate) _hostClients.Add(channel);
            OnStatus?.Invoke($"client connected: {deviceName}");
            await RunHostV2ReadLoopAsync(ssl, hostCt).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            XingDuLogger.Shared.Warn("RV", $"v2 host session error: {ex.Message}");
        }
        finally
        {
            bool notify = false;
            if (channel != null)
            {
                lock (_clientsGate) _hostClients.Remove(channel);
                notify = !channel.SilentClose && !hostCt.IsCancellationRequested && !_disposed;
                channel.Dispose();
            }
            else
            {
                try { ssl?.Dispose(); } catch (Exception ex) { XingDuLogger.Shared.Warn("RV", "v2 ssl dispose error: " + ex.Message); }
                try { conn.Dispose(); } catch (Exception ex) { XingDuLogger.Shared.Warn("RV", "v2 conn dispose error: " + ex.Message); }
            }
            if (notify) OnStatus?.Invoke($"client disconnected: {deviceName}");
        }
    }

    private async Task<bool> NegotiateHostV2Async(SslStream ssl, CancellationToken ct)
    {
        SignalingMessage? helloMessage = await ReadV2SignalingAsync(ssl, 1 << 20, ct).ConfigureAwait(false);
        if (helloMessage?.BodyCase != SignalingMessage.BodyOneofCase.ClientHello || helloMessage.ClientHello == null) return false;

        NegotiationResult negotiation = ProtocolNegotiator.Select(
            helloMessage.ClientHello,
            ProtocolV2Capabilities.SupportedVersion,
            ProtocolV2Capabilities.SupportedVersion,
            ProtocolV2Capabilities.CreateCapabilities(),
            BuildHostV2PeerInfo());
        if (!negotiation.Success || negotiation.Hello == null)
        {
            if (negotiation.Error != null)
            {
                await WriteV2SignalingAsync(ssl, LegacySignalingTranslator.CreateErrorMessage(negotiation.Error), ct).ConfigureAwait(false);
            }
            return false;
        }
        await WriteV2SignalingAsync(ssl, new SignalingMessage { ServerHello = negotiation.Hello }, ct).ConfigureAwait(false);
        return true;
    }

    private PeerInfo BuildHostV2PeerInfo()
    {
        lock (_identity.Sync)
        {
            return ProtocolV2Capabilities.CreatePeerInfo(
                _identity.DeviceId,
                _identity.DeviceName,
                _identity.DeviceCode,
                _identity.EndpointId,
                "windows");
        }
    }

    private async Task<V2HostAuthOutcome> VerifyV2HostAuthAsync(SslStream ssl, AuthRequest request, CancellationToken ct)
    {
        TryParseClientCertificate(request, out X509Certificate2? clientCert, out string clientCertFp);
        try
        {
            bool pinMatches = !string.IsNullOrEmpty(request.Pin) && string.Equals(request.Pin, _hostPin, StringComparison.Ordinal);
            bool keyTrusted = false;
            if (!pinMatches && !_identity.RequirePinAlways && clientCert != null && !string.IsNullOrEmpty(clientCertFp))
            {
                string? pinnedInboundFp = _identity.GetTrustedInboundFingerprint(request.DeviceId);
                if (!string.IsNullOrEmpty(pinnedInboundFp) &&
                    string.Equals(pinnedInboundFp, clientCertFp, StringComparison.OrdinalIgnoreCase))
                    keyTrusted = true;
            }
            if (!pinMatches && !keyTrusted)
            {
                await SendV2HostAuthErrorAsync(ssl, LegacyErrorMapper.FromLegacyText(LegacyErrorMapper.PinErrorMessage), ct).ConfigureAwait(false);
                return new V2HostAuthOutcome(false, "");
            }
            if (!pinMatches && keyTrusted)
            {
                bool verified = clientCert != null &&
                    await VerifyV2KeyChallengeAsync(ssl, clientCert, ct).ConfigureAwait(false);
                if (!verified)
                {
                    XingDuLogger.Shared.Warn("SEC", $"key-auth failed device={request.DeviceId}");
                    await SendV2HostAuthErrorAsync(ssl, LegacyErrorMapper.FromLegacyText(LegacyErrorMapper.SignatureErrorMessage), ct).ConfigureAwait(false);
                    return new V2HostAuthOutcome(false, "");
                }
                XingDuLogger.Shared.Info("SEC", $"key-auth ok device={request.DeviceId} fp={clientCertFp[..Math.Min(8, clientCertFp.Length)]}");
            }
            string certFp = string.IsNullOrEmpty(clientCertFp) ? TryGetRemoteCertFingerprint(ssl) : clientCertFp;
            return new V2HostAuthOutcome(true, certFp);
        }
        finally
        {
            clientCert?.Dispose();
        }
    }

    private static void TryParseClientCertificate(AuthRequest request, out X509Certificate2? cert, out string fingerprint)
    {
        cert = null;
        fingerprint = "";
        byte[] raw = request.ClientCertificateDer.ToByteArray();
        if (raw.Length == 0 || raw.Length > 8192) return;
        try
        {
            cert = new X509Certificate2(raw);
            fingerprint = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
        }
        catch (CryptographicException)
        {
            cert = null;
            fingerprint = "";
        }
    }

    private static async Task<bool> VerifyV2KeyChallengeAsync(SslStream ssl, X509Certificate2 clientCert, CancellationToken ct)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        await WriteV2SignalingAsync(ssl, LegacySignalingTranslator.CreateAuthChallenge(nonce), ct).ConfigureAwait(false);
        SignalingMessage? proof = await ReadV2SignalingAsync(ssl, 1 << 16, ct).ConfigureAwait(false);
        if (proof?.BodyCase != SignalingMessage.BodyOneofCase.AuthProof || proof.AuthProof == null) return false;
        byte[] signature = proof.AuthProof.Signature.ToByteArray();
        if (signature.Length == 0) return false;
        using RSA? rsaPub = clientCert.GetRSAPublicKey();
        return rsaPub != null && rsaPub.VerifyData(nonce, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static Task SendV2HostAuthErrorAsync(SslStream ssl, Error error, CancellationToken ct)
    {
        return WriteV2SignalingAsync(ssl, LegacySignalingTranslator.CreateAuthResultError(error), ct);
    }

    private void SendHostV2CachedPayloads(PeerChannel channel)
    {
        string? topologyJson, appsJson, powerJson;
        lock (_sync)
        {
            topologyJson = _cachedTopologyJson;
            appsJson = _cachedAppsJson;
            powerJson = _cachedScreenPowerJson;
        }
        if (!string.IsNullOrEmpty(topologyJson)) channel.Send(EncodeCachedV2ControlFrame(topologyJson));
        if (!string.IsNullOrEmpty(appsJson)) channel.Send(EncodeCachedV2ControlFrame(appsJson));
        if (!string.IsNullOrEmpty(powerJson)) channel.Send(EncodeCachedV2ControlFrame(powerJson));
    }

    private async Task RunHostV2ReadLoopAsync(SslStream ssl, CancellationToken hostCt)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        var hostRateLimiter = new TokenBucketRateLimiter();
        while (!readCts.IsCancellationRequested)
        {
            byte[]? frame = await BridgeWire.ReadFrameAsync(ssl, 32 << 20, readCts.Token, "v2-host").ConfigureAwait(false);
            if (frame == null) break;
            if (frame[0] == BridgeWire.KindControl) DispatchHostControl(frame.AsSpan(1), hostRateLimiter);
            else if (frame[0] == BridgeWire.KindControlV2) DispatchHostV2Control(frame.AsSpan(1), hostRateLimiter);
        }
    }

    private void StartHostV2BudgetLoop(PeerChannel channel, TransportConnection conn, CancellationToken hostCt)
    {
        int lastBucket = BudgetBucket(conn.RttMs);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!hostCt.IsCancellationRequested && !channel.IsDisposed)
                {
                    await Task.Delay(3000, hostCt).ConfigureAwait(false);
                    if (channel.IsDisposed) break;
                    int bucket = BudgetBucket(conn.RttMs);
                    if (bucket == lastBucket) continue;
                    lastBucket = bucket;
                    SendHostLinkState(channel, conn);
                }
            }
            catch (OperationCanceledException)
            {
                XingDuLogger.Shared.Debug("RV", "v2 budget loop cancelled");
            }
            catch (Exception ex)
            {
                XingDuLogger.Shared.Warn("RV", "v2 budget loop error: " + ex.Message);
            }
        }, CancellationToken.None);
    }
}
