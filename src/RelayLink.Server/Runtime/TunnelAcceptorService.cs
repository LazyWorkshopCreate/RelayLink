using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Diagnostics;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Transport;

namespace RelayLink.Server.Runtime;

public sealed class TunnelAcceptorService(
    ServerRuntime runtime,
    AuthenticationService authentication,
    ClientConfigurationEditor clientEditor,
    PendingConnectionRegistry pendingConnections,
    PeerRelayRegistry peerRelays,
    MetricsRegistry metrics,
    AuditService audit,
    ILogger<TunnelAcceptorService> logger,
    UpdateCheckService updates) : BackgroundService
{
    private readonly SemaphoreSlim unauthenticatedLimit = new(runtime.Configuration.Server.Limits.MaxUnauthenticatedConnections);
    private TcpListener? listener;
    private X509Certificate2? certificate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (runtime.Configuration.Server.Tunnel.TlsEnabled)
            certificate = LoadServerCertificate(runtime.Configuration.Server.Tunnel.CertificatePemPath, runtime.Configuration.Server.Tunnel.PrivateKeyPemPath);
        listener = new TcpListener(IPAddress.Parse(runtime.Configuration.Server.Tunnel.ListenAddress), runtime.Configuration.Server.Tunnel.Port);
        listener.Start();
        logger.LogInformation("Tunnel listener started on {Address}:{Port}.", runtime.Configuration.Server.Tunnel.ListenAddress, runtime.Configuration.Server.Tunnel.Port);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var tcpClient = await listener.AcceptTcpClientAsync(stoppingToken);
                tcpClient.NoDelay = true;
                _ = HandleAcceptedAsync(tcpClient, stoppingToken).ContinueWith(completed =>
                {
                    if (completed.IsFaulted) logger.LogError(completed.Exception, "Tunnel connection handler failed.");
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            listener.Stop();
            certificate?.Dispose();
            certificate = null;
        }
    }

    internal async Task HandleAcceptedAsync(TcpClient client, CancellationToken serverStoppingToken)
    {
        var acquired = false;
        try
        {
            try { acquired = await unauthenticatedLimit.WaitAsync(0, serverStoppingToken); }
            catch (OperationCanceledException) when (serverStoppingToken.IsCancellationRequested) { return; }
            if (!acquired)
            {
                logger.LogWarning("Rejected tunnel connection from {RemoteIp}: {ErrorCode}; {ReasonCode}.",
                    (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString(), ErrorCode.CapacityExceeded, "unauthenticated_connection_limit");
                return;
            }

        var slotReleased = false;
        try
        {
            TcpKeepAlive.Enable(client.Client);
            using (client)
            using (var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(serverStoppingToken))
            {
                handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(runtime.Configuration.Server.Tunnel.HandshakeTimeoutSeconds));
                await using Stream stream = await CreateTransportStreamAsync(client, handshakeTimeout.Token);
                var reader = new FrameReader(stream);
                var first = await reader.ReadAsync(ProtocolConstants.MaxInitialPayloadLength, handshakeTimeout.Token);
                var writer = new FrameWriter(stream, protocolVersion: reader.ProtocolVersion ?? ProtocolConstants.Version);
                if (first?.Type != FrameType.Register)
                {
                    await RecordRejectionAsync(null, "invalid_first_frame", ErrorCode.ProtocolError, ControlRejectionReason.InvalidFirstFrame);
                    await TryWriteErrorAsync(writer, ErrorCode.ProtocolError, handshakeTimeout.Token, ControlRejectionReason.InvalidFirstFrame);
                    return;
                }

                var register = JsonProtocolSerializer.Deserialize<RegisterMessage>(first.Payload.Span);
                if (register is null)
                {
                    await RecordRejectionAsync(null, "invalid_first_frame", ErrorCode.ProtocolError, ControlRejectionReason.InvalidFirstFrame);
                    await TryWriteErrorAsync(writer, ErrorCode.ProtocolError, handshakeTimeout.Token, ControlRejectionReason.InvalidFirstFrame);
                    return;
                }
                if (!authentication.TryAuthenticate(register.ClientId, register.Secret, out var clientConfiguration, out var authenticationReason))
                {
                    var auditReason = authenticationReason switch
                    {
                        ControlRejectionReason.ClientNotFound => "client_not_found",
                        ControlRejectionReason.ClientDisabled => "client_disabled",
                        _ => "authentication_failed"
                    };
                    await RecordRejectionAsync(register.ClientId, auditReason, ErrorCode.AuthFailed, authenticationReason);
                    await TryWriteErrorAsync(writer, ErrorCode.AuthFailed, handshakeTimeout.Token, authenticationReason.ToUnauthenticatedWireReason());
                    return;
                }

                if (register.E2eCertificateSha256 is null || register.E2eCertificateSha256.Length != 64 ||
                    !register.E2eCertificateSha256.All(Uri.IsHexDigit) ||
                    (clientConfiguration!.E2eCertificateSha256 is not null &&
                    !string.Equals(clientConfiguration.E2eCertificateSha256, register.E2eCertificateSha256, StringComparison.OrdinalIgnoreCase)))
                {
                    var reason = register.E2eCertificateSha256 is null || register.E2eCertificateSha256.Length != 64 || !register.E2eCertificateSha256.All(Uri.IsHexDigit)
                        ? ControlRejectionReason.IdentityInvalid : ControlRejectionReason.IdentityMismatch;
                    await RecordRejectionAsync(register.ClientId, reason == ControlRejectionReason.IdentityInvalid ? "identity_invalid" : "identity_mismatch", ErrorCode.AuthFailed, reason);
                    await TryWriteErrorAsync(writer, ErrorCode.AuthFailed, handshakeTimeout.Token, reason);
                    return;
                }

                if (!runtime.Sessions.TryRegister(clientConfiguration!, out var session))
                {
                    await RecordRejectionAsync(register.ClientId, "duplicate_session", ErrorCode.DuplicateSession, ControlRejectionReason.DuplicateSession);
                    await TryWriteErrorAsync(writer, ErrorCode.DuplicateSession, handshakeTimeout.Token, ControlRejectionReason.DuplicateSession);
                    return;
                }

                if (!runtime.Configuration.Clients.TryGetValue(register.ClientId, out var currentClient) || !currentClient.Enabled || session.LifetimeToken.IsCancellationRequested)
                {
                    var reason = currentClient is null ? ControlRejectionReason.ClientNotFound : !currentClient.Enabled ? ControlRejectionReason.ClientDisabled : ControlRejectionReason.ClientConfigurationChanged;
                    var auditReason = reason switch
                    {
                        ControlRejectionReason.ClientNotFound => "client_not_found",
                        ControlRejectionReason.ClientDisabled => "client_disabled",
                        _ => "client_configuration_changed"
                    };
                    await RecordRejectionAsync(register.ClientId, auditReason, ErrorCode.AuthFailed, reason);
                    runtime.Sessions.Remove(session.ClientId, session.SessionId);
                    await TryWriteErrorAsync(writer, ErrorCode.AuthFailed, handshakeTimeout.Token, reason);
                    return;
                }

                unauthenticatedLimit.Release();
                slotReleased = true;
                var sessionReadyAudited = false;
                try
                {
                    using var sessionScope = logger.BeginScope(new Dictionary<string, object?>
                    {
                        ["clientId"] = session.ClientId,
                        ["sessionId"] = session.SessionId
                    });
                    session.LegacyUnversioned = (writer.ProtocolVersion != 5 || !register.UpdateCapability) && register.AgentVersion == "1.0.0.0";
                    session.AgentVersion = session.LegacyUnversioned ? "1.0.0.0" : RelayLinkSemVer.Parse(register.AgentVersion)?.Version;
                    var platform = register.Platform;
                    if (writer.ProtocolVersion == 5 && platform is { RuntimeId.Length: <= 32, DeploymentMode.Length: <= 32, InstallKind.Length: <= 32 } &&
                        platform.RuntimeId.All(character => char.IsAsciiLetterOrDigit(character) || character == '-') &&
                        platform.DeploymentMode.All(character => char.IsAsciiLetterOrDigit(character) || character == '-') &&
                        platform.InstallKind.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
                        session.AgentPlatform = platform;
                    session.UpdateCapability = writer.ProtocolVersion == 5 && register.UpdateCapability && updates.Enabled;
                    session.ProtocolVersion = writer.ProtocolVersion;
                    session.MappingEncryptionStatus = session.ProtocolVersion >= 5 && register.MappingEncryptionStatus;
                    session.RelayControlReady = session.ProtocolVersion == 5 && stream is SslStream { IsAuthenticated: true, IsEncrypted: true } && register.RelayControlReady;
                    var serverDirect = runtime.Configuration.Server.PeerDirect;
                    var serverDirectEnabled = serverDirect is not { Enabled: false };
                    session.PeerDirectLeaseAckReady = register.PeerDirectLeaseAckReady;
                    session.DirectAuthV2 = register.DirectAuthV2;
                    session.ControlRemoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                    session.PeerRoutingPolicySupported = register.PeerRoutingPolicyStatus || register.PeerDirectQuicReady || register.PeerDirectPlainTcpReady;
                    session.PeerDirectQuicReady = session.RelayControlReady && serverDirectEnabled && register.PeerDirectQuicReady;
                    session.PeerDirectPlainTcpReady = session.RelayControlReady && serverDirectEnabled && register.PeerDirectPlainTcpReady;
                    session.AttachControlWriter(writer);
                    if (!runtime.Configuration.Clients.TryGetValue(session.ClientId, out var currentConfig) || !currentConfig.Enabled)
                    {
                        await RecordRejectionAsync(register.ClientId, "client_configuration_changed", ErrorCode.AuthFailed, ControlRejectionReason.ClientConfigurationChanged);
                        await TryWriteErrorAsync(writer, ErrorCode.AuthFailed, handshakeTimeout.Token, ControlRejectionReason.ClientConfigurationChanged);
                        return;
                    }
                    clientConfiguration = currentConfig;
                    var (snapshot, configVersion) = ConfigurationSnapshotFactory.Create(clientConfiguration, runtime.Configuration, session);
                    var directPolicy = (session.PeerDirectQuicReady || session.PeerDirectPlainTcpReady)
                        ? (serverDirect ?? new PeerDirectConfiguration()).ToPolicySnapshot(clientConfiguration.AgentServerHost ?? runtime.Configuration.Server.Tunnel.DefaultAgentServerHost)
                        : null;
                    await writer.WriteAsync(new Frame(FrameType.RegisterAccepted, JsonProtocolSerializer.Serialize(new RegisterAcceptedMessage(session.SessionId, configVersion, snapshot, runtime.Configuration.Server.Tunnel.HeartbeatIntervalSeconds, runtime.Configuration.Server.Tunnel.HeartbeatTimeoutSeconds)
                    {
                        HalfCloseDrainTimeoutSeconds = runtime.Configuration.Server.Limits.HalfCloseDrainTimeoutSeconds,
                        TcpIdleTimeoutSeconds = runtime.Configuration.Server.Limits.TcpIdleTimeoutSeconds,
                        RelayControlReady = session.RelayControlReady,
                        PeerDirectQuicReady = session.PeerDirectQuicReady,
                        PeerDirectPlainTcpReady = session.PeerDirectPlainTcpReady,
                        PeerDirectPolicy = directPolicy,
                        UpdateCapability = session.UpdateCapability,
                        ServerVersion = RelayLinkVersion.CurrentSemVer,
                        UpdateServiceState = updates.Enabled ? "enabled" : "disabled"
                    }, session.ProtocolVersion)), serverStoppingToken);
                    var acknowledgement = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, handshakeTimeout.Token);
                    if (acknowledgement?.Type != FrameType.ConfigAck)
                    {
                        await RecordRejectionAsync(register.ClientId, "configuration_mismatch", ErrorCode.ConfigurationMismatch, ControlRejectionReason.ConfigurationMismatch);
                        await TryWriteErrorAsync(writer, ErrorCode.ConfigurationMismatch, handshakeTimeout.Token, ControlRejectionReason.ConfigurationMismatch);
                        return;
                    }

                    var ack = JsonProtocolSerializer.Deserialize<ConfigAckMessage>(acknowledgement.Payload.Span);
                    if (ack is null || ack.SessionId != session.SessionId || ack.ConfigVersion is null || ack.ConfigVersion.Length != 64 || !ack.ConfigVersion.All(Uri.IsHexDigit) ||
                        !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(ack.ConfigVersion), Convert.FromHexString(configVersion)))
                    {
                        await RecordRejectionAsync(register.ClientId, "configuration_mismatch", ErrorCode.ConfigurationMismatch, ControlRejectionReason.ConfigurationMismatch);
                        await TryWriteErrorAsync(writer, ErrorCode.ConfigurationMismatch, handshakeTimeout.Token, ControlRejectionReason.ConfigurationMismatch);
                        return;
                    }

                    try { clientConfiguration = await clientEditor.BindIdentityAsync(clientConfiguration, register.E2eCertificateSha256, serverStoppingToken); }
                    catch (ClientUpdateException)
                    {
                        await RecordRejectionAsync(register.ClientId, "client_configuration_changed", ErrorCode.AuthFailed, ControlRejectionReason.ClientConfigurationChanged);
                        await TryWriteErrorAsync(writer, ErrorCode.AuthFailed, serverStoppingToken, ControlRejectionReason.ClientConfigurationChanged);
                        return;
                    }
                    session.SetConfigVersion(configVersion);

                    await audit.RecordAsync(new AuditEvent("agent_session_ready", "success")
                    { ClientId = session.ClientId, SessionId = session.SessionId, RemoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() }, serverStoppingToken);
                    sessionReadyAudited = true;
                    await writer.WriteAsync(new Frame(FrameType.Ready, JsonProtocolSerializer.Serialize(new ReadyMessage(session.SessionId))), serverStoppingToken);
                    session.MarkReady();
                    if (!runtime.Configuration.Clients.TryGetValue(session.ClientId, out var postReadyClient) || !postReadyClient.Enabled)
                    {
                        session.Close();
                        return;
                    }
                    var (postSnapshot, postVersion) = ConfigurationSnapshotFactory.Create(postReadyClient, runtime.Configuration, session);
                    if (!string.Equals(postVersion, configVersion, StringComparison.Ordinal))
                    {
                        await session.SendConfigurationUpdateAsync(postSnapshot, postVersion, serverStoppingToken);
                    }
                    logger.LogInformation("Client {ClientId} session {SessionId} is online.", session.ClientId, session.SessionId);
                    updates.Push(session);
                    await RunControlSessionAsync(reader, writer, session, serverStoppingToken);
                }
                finally
                {
                    peerRelays.CancelSession(session.SessionId);
                    runtime.Sessions.Remove(session.ClientId, session.SessionId);
                    metrics.ResetTargets(session.ClientId);
                    logger.LogInformation("Client {ClientId} session {SessionId} is offline.", session.ClientId, session.SessionId);
                    try
                    {
                        await audit.RecordAsync(new AuditEvent(sessionReadyAudited ? "agent_session_closed" : "agent_session_rejected", sessionReadyAudited ? "closed" : "denied")
                        { ClientId = session.ClientId, SessionId = session.SessionId, RemoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString(), ReasonCode = sessionReadyAudited ? "session_ended" : "registration_incomplete", DurationMs = (long)(DateTimeOffset.UtcNow - session.ConnectedAtUtc).TotalMilliseconds }, CancellationToken.None);
                    }
                    catch (Exception exception) { logger.LogError(exception, "Could not persist Agent session termination audit for {SessionId}.", session.SessionId); }
                }
            }
        }
        catch (OperationCanceledException) when (serverStoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or AuthenticationException or ProtocolException or OperationCanceledException or TimeoutException)
        {
            logger.LogWarning(exception, "Tunnel connection closed before or during session establishment.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unexpected tunnel session failure.");
        }
        finally
        {
            if (!slotReleased)
            {
                unauthenticatedLimit.Release();
            }
        }
        }
        finally
        {
            if (!acquired) client.Dispose();
        }

        async Task RecordRejectionAsync(string? untrustedClientId, string reason, ErrorCode code, ControlRejectionReason rejectionReason)
        {
            var safeClientId = new string((untrustedClientId ?? string.Empty).Where(character => !char.IsControl(character)).Take(128).ToArray());
            logger.LogWarning("Agent control session rejected for {ClientId} from {RemoteIp}: {ErrorCode}; {RejectionReason}. {Description}",
                safeClientId, (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString(), code, rejectionReason, rejectionReason.Describe());
            try { await audit.RecordAsync(new AuditEvent("agent_session_rejected", "denied")
                { ClientId = safeClientId, RemoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString(), ReasonCode = reason }, CancellationToken.None); }
            catch (Exception exception) { logger.LogError(exception, "Could not persist Agent authentication rejection audit."); }
        }
    }

    private async Task RunControlSessionAsync(FrameReader reader, FrameWriter writer, Session session, CancellationToken stoppingToken)
    {
        using var sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, session.LifetimeToken);
        var cancellationToken = sessionCancellation.Token;
        var heartbeatTask = RunHeartbeatLoopAsync(writer, session, cancellationToken);
        var readTask = RunControlReadLoopAsync(reader, session, cancellationToken);
        try
        {
            var completed = await Task.WhenAny(heartbeatTask, readTask);
            sessionCancellation.Cancel();
            await completed;
        }
        finally
        {
            sessionCancellation.Cancel();
            try { await heartbeatTask; } catch (Exception) { }
            try { await readTask; } catch (Exception) { }
        }
    }

    private async Task RunHeartbeatLoopAsync(FrameWriter writer, Session session, CancellationToken cancellationToken)
    {
        long sequence = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(runtime.Configuration.Server.Tunnel.HeartbeatIntervalSeconds));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (DateTimeOffset.UtcNow - session.LastHeartbeatUtc > TimeSpan.FromSeconds(runtime.Configuration.Server.Tunnel.HeartbeatTimeoutSeconds))
            {
                throw new TimeoutException("Control heartbeat timed out.");
            }

            var next = Interlocked.Increment(ref sequence);
            session.MarkPing(next, Stopwatch.GetTimestamp());
            await writer.WriteAsync(new Frame(FrameType.Ping, JsonProtocolSerializer.Serialize(new PingMessage(next))), cancellationToken);
        }
    }

    private async Task RunControlReadLoopAsync(FrameReader reader, Session session, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var frame = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, cancellationToken);
            if (frame is null) return;
            if (frame.Type == FrameType.Pong)
            {
                var pong = JsonProtocolSerializer.Deserialize<PongMessage>(frame.Payload.Span)
                    ?? throw new ProtocolException("Invalid Pong frame.");
                session.TryMarkPong(pong.Sequence, Stopwatch.GetTimestamp());
                continue;
            }

            if (frame.Type == FrameType.OpenFailed)
            {
                var failed = JsonProtocolSerializer.Deserialize<OpenFailedMessage>(frame.Payload.Span)
                    ?? throw new ProtocolException("Invalid OpenFailed frame.");
                if (failed.SessionId != session.SessionId) throw new ProtocolException("OpenFailed session mismatch.");
                if (pendingConnections.TryGet(failed.ConnectionId, out var pending) && pending is not null)
                {
                    metrics.For(session.ClientId, pending.Channel.ChannelId).MarkTargetFailure(failed.ErrorCode.ToString());
                }
                pendingConnections.Cancel(session.SessionId, failed.ConnectionId);
                continue;
            }

            if (frame.Type == FrameType.HttpStatus)
            {
                var http = JsonProtocolSerializer.Deserialize<HttpStatusMessage>(frame.Payload.Span);
                if (http is null || session.ProtocolVersion < 5 || http.SessionId != session.SessionId || http.ConfigVersion != session.ConfigVersion ||
                    http.Channels is null || http.Channels.Count > runtime.Configuration.Server.Limits.MaxChannelsPerClient ||
                    http.Channels.Any(item => item is null) ||
                    http.Channels.Select(item => item.ChannelId).Distinct().Count() != http.Channels.Count ||
                    http.Channels.Any(item => item.State is not ("ready" or "restart_required" or "resource_unavailable") ||
                        !runtime.Configuration.Clients.TryGetValue(session.ClientId, out var httpClient) ||
                        !httpClient.Channels.Any(channel => channel.ChannelId == item.ChannelId && channel.ApplicationProtocol == "http" &&
                            item.PolicyHash == HttpProxyPolicy.Hash(ConfigurationSnapshotFactory.ToHttpSnapshot(channel)))))
                    throw new ProtocolException("Invalid HTTP status.");
                session.SetHttpStates(http.Channels);
                continue;
            }
            if (frame.Type is FrameType.UpdateCheckRequest or FrameType.UpdateDownloadRequest or FrameType.UpdateDownloadCancel)
            {
                if (!session.UpdateCapability) throw new ProtocolException("Updates were not negotiated.");
                if (frame.Type == FrameType.UpdateCheckRequest)
                    updates.CheckForAgent(session, JsonProtocolSerializer.Deserialize<UpdateCheckRequestMessage>(frame.Payload.Span));
                else if (frame.Type == FrameType.UpdateDownloadCancel)
                    updates.CancelForAgent(session, JsonProtocolSerializer.Deserialize<UpdateDownloadCancelMessage>(frame.Payload.Span));
                else
                    updates.DownloadForAgent(session, JsonProtocolSerializer.Deserialize<UpdateDownloadRequestMessage>(frame.Payload.Span));
                continue;
            }
            if (frame.Type == FrameType.HttpIngressReady)
            {
                var ready = JsonProtocolSerializer.Deserialize<HttpIngressReadyMessage>(frame.Payload.Span);
                if (ready is null || session.ProtocolVersion < 5 || !pendingConnections.TryGet(ready.ConnectionId, out var pending) || pending is null ||
                    pending.SessionId != session.SessionId || pending.Channel.ApplicationProtocol != "http" || !session.IsHttpReady(pending.Channel) || !pending.TrySetTargetReady(0))
                    throw new ProtocolException("HTTP readiness did not match a bound connection.");
                metrics.For(session.ClientId, pending.Channel.ChannelId).MarkHttpIngressReady();
                continue;
            }
            if (frame.Type == FrameType.TargetReady)
            {
                var ready = JsonProtocolSerializer.Deserialize<TargetReadyMessage>(frame.Payload.Span);
                if (ready is null || !pendingConnections.TryGet(ready.ConnectionId, out var pending) || pending is null ||
                    pending.SessionId != session.SessionId || pending.Channel.ApplicationProtocol == "http" || !pending.TrySetTargetReady(ready.TargetConnectDurationMs))
                    throw new ProtocolException("TargetReady did not match a bound connection in this control session.");
                metrics.For(session.ClientId, pending.Channel.ChannelId).MarkTargetSuccess();
                continue;
            }

            if (frame.Type == FrameType.ConfigAck)
            {
                var acknowledgement = JsonProtocolSerializer.Deserialize<ConfigAckMessage>(frame.Payload.Span);
                if (acknowledgement is null || acknowledgement.SessionId != session.SessionId) throw new ProtocolException("Configuration acknowledgement session mismatch.");
                session.ConfirmConfiguration(acknowledgement.ConfigVersion);
                continue;
            }

            if (frame.Type == FrameType.PeerMappingStatus)
            {
                var status = JsonProtocolSerializer.Deserialize<PeerMappingStatusMessage>(frame.Payload.Span);
                if (status is null || status.SessionId != session.SessionId || !string.Equals(status.ConfigVersion, session.ConfigVersion, StringComparison.Ordinal) ||
                    status.Addresses is null || status.Addresses.Count > runtime.Configuration.Server.Limits.MaxChannelsPerClient ||
                    status.Addresses.Any(address => address is null) ||
                    !runtime.Configuration.Clients.TryGetValue(session.ClientId, out var client) ||
                    status.Addresses.Any(address => address.LocalAddress != "127.0.0.1" || address.LocalPort is < 1 or > 65535 ||
                        !client.OutboundMappings.Any(mapping => mapping.Enabled && mapping.MappingId == address.MappingId)) ||
                    status.Addresses.Select(address => address.MappingId).Distinct(StringComparer.Ordinal).Count() != status.Addresses.Count ||
                    status.Addresses.Select(address => address.LocalPort).Distinct().Count() != status.Addresses.Count)
                    throw new ProtocolException("Invalid peer mapping status.");
                session.SetPeerAddresses(status.Addresses);
                continue;
            }

            if (frame.Type == FrameType.PeerOpenRequest)
            {
                var peerRequest = JsonProtocolSerializer.Deserialize<PeerOpenRequestMessage>(frame.Payload.Span)
                    ?? throw new ProtocolException("Invalid PeerOpenRequest frame.");
                await peerRelays.RequestAsync(session, peerRequest, cancellationToken);
                continue;
            }

            if (frame.Type is FrameType.PeerRelayAuthenticated or FrameType.PeerRelayTargetReady or FrameType.PeerRelayAborted)
            {
                if (!session.RelayControlReady) throw new ProtocolException("Relay controls were not negotiated.");
                peerRelays.ReportSetup(session, frame.Type, JsonProtocolSerializer.Deserialize<PeerRelaySignal>(frame.Payload.Span));
                continue;
            }

            if (frame.Type is FrameType.PeerDirectCandidates or FrameType.PeerDirectReady or FrameType.PeerDirectTargetReady or
                FrameType.PeerDirectCancel or FrameType.PeerDirectCancelAck or FrameType.PeerDirectLeaseRenew or FrameType.PeerDirectClosed or FrameType.PeerDirectLeaseAck)
            {
                if (!session.PeerDirectQuicReady && !session.PeerDirectPlainTcpReady)
                    throw new ProtocolException("Peer direct controls were not negotiated.");
                await peerRelays.HandleDirectFrameAsync(session, frame, cancellationToken);
                continue;
            }

            throw new ProtocolException($"Control session received invalid frame {frame.Type}.");
        }
    }

    private static async Task TryWriteErrorAsync(FrameWriter writer, ErrorCode code, CancellationToken cancellationToken, ControlRejectionReason? reason = null)
    {
        try { await writer.WriteAsync(new Frame(FrameType.Error, JsonProtocolSerializer.Serialize(new ErrorMessage(code, reason))), cancellationToken); }
        catch (IOException) { }
    }

    private async Task<Stream> CreateTransportStreamAsync(TcpClient client, CancellationToken cancellationToken)
    {
        if (!runtime.Configuration.Server.Tunnel.TlsEnabled) return client.GetStream();
        var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate!, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, ClientCertificateRequired = false, CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, cancellationToken);
        return stream;
    }

    private static X509Certificate2 LoadServerCertificate(string certificatePath, string privateKeyPath)
    {
        // Deployment remains PEM on every platform. Schannel cannot use the ephemeral
        // private key produced by CreateFromPemFile, so import an in-memory PFX into
        // the current user's key provider; no certificate-store installation is needed.
        var certificate = X509Certificate2.CreateFromPemFile(certificatePath, privateKeyPath);
        if (!OperatingSystem.IsWindows()) return certificate;
        using (certificate)
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet);
    }
}
