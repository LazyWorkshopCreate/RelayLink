using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Diagnostics;
using RelayLink.Protocol;
using RelayLink.Transport;

namespace RelayLink.Agent;

public sealed class ControlSessionWorker(AgentConfiguration configuration, AgentStatus status, AgentDiagnosticLog diagnostics, AgentConnectionQuota quota, ILogger<ControlSessionWorker> logger, AgentUpdateCoordinator? updates = null, ISuspendAwareClock? directClock = null) : BackgroundService
{
    private readonly HttpProxyRuntime httpProxy = new(configuration, logger);
    private readonly ISuspendAwareClock directClock = directClock ?? SystemSuspendAwareClock.Shared;
    private readonly PeerProbeBudgetTracker probeBudget = new(60, 8, 30, 4);
    private TimeSpan halfCloseDrainTimeout = TimeSpan.FromSeconds(300);
    private TimeSpan tcpIdleTimeout = TimeSpan.Zero;
    private readonly Random random = new();
    private readonly X509Certificate2Collection? trustedRoots = configuration.UseTls ? AgentConfigurationLoader.LoadTrustedRoots(configuration) : null;
    private readonly AgentIdentity identity = AgentIdentity.LoadOrCreate(configuration.E2eIdentityPath, configuration.ClientId);

    public override void Dispose()
    {
        base.Dispose();
        httpProxy.DisposeAsync().AsTask().GetAwaiter().GetResult();
        identity.Dispose();
        if (trustedRoots is not null)
            foreach (var certificate in trustedRoots.Cast<X509Certificate2>()) certificate.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var profileScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["profileId"] = configuration.ProfileId,
            ["clientId"] = configuration.ClientId
        });
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var permanentFailure = false;
            try
            {
                await RunSessionAsync(stoppingToken);
                failures = 0;
            }
            catch (AgentPermanentException exception)
            {
                permanentFailure = true;
                logger.LogWarning(exception, "Agent control session rejected; retrying slowly. ErrorCode: {ErrorCode}; reason: {RejectionReason}.", exception.ErrorCode, exception.RejectionReason);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Agent control session ended; reconnecting.");
            }

            var ceiling = permanentFailure
                ? TimeSpan.FromSeconds(configuration.Reconnect.PermanentErrorDelaySeconds + random.Next(0, 16))
                : TimeSpan.FromSeconds(random.NextDouble() * Math.Min(configuration.Reconnect.MaxDelaySeconds, configuration.Reconnect.InitialDelaySeconds * Math.Pow(2, Math.Min(failures++, 20))));
            await Task.Delay(ceiling, stoppingToken);
        }
    }

    private async Task RunSessionAsync(CancellationToken stoppingToken)
    {
        using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var tcpClient = new TcpClient();
        await tcpClient.ConnectAsync(configuration.ServerHost, configuration.ServerPort, handshakeTimeout.Token);
        tcpClient.NoDelay = true;
        TcpKeepAlive.Enable(tcpClient.Client);
        await using Stream tls = await CreateTransportStreamAsync(tcpClient, handshakeTimeout.Token);

        var reader = new FrameReader(tls);
        var writer = new FrameWriter(tls);
        var offerRelayControl = tls is SslStream { IsAuthenticated: true, IsEncrypted: true };
        var offerDirectEnabled = offerRelayControl && directClock.IsSupported && configuration.PeerDirect?.Enabled != false;
        var offerDirectQuic = offerDirectEnabled && PeerQuicDirectTransport.IsSupported;
        var offerDirectPlainTcp = offerDirectEnabled;
        await writer.WriteAsync(new Frame(FrameType.Register, JsonProtocolSerializer.Serialize(new RegisterMessage(configuration.ClientId, configuration.Secret, RelayLinkVersion.CurrentSemVer, identity.Fingerprint)
        { RelayControlReady = offerRelayControl, MappingEncryptionStatus = true, PeerRoutingPolicyStatus = true, PeerDirectLeaseAckReady = true, DirectAuthV2 = true, PeerDirectQuicReady = offerDirectQuic, PeerDirectPlainTcpReady = offerDirectPlainTcp, UpdateCapability = updates?.Enabled == true, Platform = updates?.Platform })), handshakeTimeout.Token);
        var accepted = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, handshakeTimeout.Token);
        if (accepted?.Type == FrameType.Error) throw AgentPermanentException.FromServerError(accepted, "registration");
        if (accepted?.Type != FrameType.RegisterAccepted) throw new ProtocolException("Expected RegisterAccepted.");
        var registration = JsonProtocolSerializer.Deserialize<RegisterAcceptedMessage>(accepted.Payload.Span);
        ValidateSnapshot(configuration.ClientId, registration);
        halfCloseDrainTimeout = TimeSpan.FromSeconds(registration.HalfCloseDrainTimeoutSeconds < 1 ? 300 : registration.HalfCloseDrainTimeoutSeconds);
        tcpIdleTimeout = TimeSpan.FromSeconds(Math.Max(0, registration.TcpIdleTimeoutSeconds));
        await writer.WriteAsync(new Frame(FrameType.ConfigAck, JsonProtocolSerializer.Serialize(new ConfigAckMessage(registration.SessionId, registration.ConfigVersion))), handshakeTimeout.Token);
        var ready = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, handshakeTimeout.Token);
        if (ready?.Type == FrameType.Error) throw AgentPermanentException.FromServerError(ready, "configuration acknowledgement");
        if (ready?.Type != FrameType.Ready || JsonProtocolSerializer.Deserialize<ReadyMessage>(ready.Payload.Span).SessionId != registration.SessionId) throw new ProtocolException("Expected Ready for the current session.");

        using var sessionScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["clientId"] = configuration.ClientId,
            ["sessionId"] = registration.SessionId
        });
        logger.LogInformation("Agent control session is online with session {SessionId}.", registration.SessionId);
        using var sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var activeConfiguration = new SessionConfiguration(registration.ConfigVersion, registration.Config);
        if (registration.PeerDirectPolicy is { } probePolicy)
            probeBudget.UpdateLimits(probePolicy.MaxProbesPerMinutePerPeer, probePolicy.MaxConcurrentProbesPerPeer,
                probePolicy.MaxProbesPerMinutePerDestIp, probePolicy.MaxConcurrentProbesPerDestIp);
        await using var peerSession = new PeerSessionCoordinator(configuration, identity, registration.SessionId, writer, logger, quota, sessionCancellation.Token, httpProxy, halfCloseDrainTimeout, tcpIdleTimeout,
            offerRelayControl && registration.RelayControlReady,
            offerDirectQuic && registration.PeerDirectQuicReady,
            offerDirectPlainTcp && registration.PeerDirectPlainTcpReady,
            registration.PeerDirectPolicy,
            directClock,
            (tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address,
            probeBudget,
            status);
        await httpProxy.PrepareAsync(registration.Config, sessionCancellation.Token);
        await writer.WriteAsync(new Frame(FrameType.HttpStatus, JsonProtocolSerializer.Serialize(new HttpStatusMessage(registration.SessionId, registration.ConfigVersion, httpProxy.States))), sessionCancellation.Token);
        peerSession.ApplyConfiguration(httpProxy.EffectivePeerConfiguration(registration.Config));
        if (registration.Config.OutboundMappings.Count > 0)
            await writer.WriteAsync(new Frame(FrameType.PeerMappingStatus, JsonProtocolSerializer.Serialize(new PeerMappingStatusMessage(registration.SessionId, registration.ConfigVersion, peerSession.Addresses))), sessionCancellation.Token);
        status.SetOnline(registration.Config, peerSession.Addresses, httpProxy.States, httpProxy.MappingStates(registration.Config));
        var openLimit = new AdjustableConnectionLimit(Math.Min(registration.Config.MaxConnections, configuration.MaxConnections));
        var startSignals = new ConcurrentDictionary<Guid, TaskCompletionSource>();
        var openTasks = new ConcurrentDictionary<long, Task>();
        long nextOpenTaskId = 0;
        var updateConnection = updates?.Enabled == true ? new AgentUpdateConnection(configuration, registration.SessionId, writer,
            sessionCancellation.Token, RelayLinkSemVer.Parse(registration.ServerVersion)?.Version,
            registration.UpdateServiceState == "disabled" ? "server_update_disabled" :
                registration.UpdateCapability && reader.ProtocolVersion == 5 ? "enabled" : "server_unsupported") : null;
        if (updateConnection is not null) updates!.Connect(updateConnection);
        try
        {
            while (!sessionCancellation.IsCancellationRequested)
            {
                using var heartbeatTimeout = CancellationTokenSource.CreateLinkedTokenSource(sessionCancellation.Token);
                heartbeatTimeout.CancelAfter(TimeSpan.FromSeconds(registration.HeartbeatTimeoutSeconds));
                var frame = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, heartbeatTimeout.Token);
                if (frame is null) return;
                if (frame.Type == FrameType.Ping)
                {
                    var ping = JsonProtocolSerializer.Deserialize<PingMessage>(frame.Payload.Span);
                    await writer.WriteAsync(new Frame(FrameType.Pong, JsonProtocolSerializer.Serialize(new PongMessage(ping.Sequence))), stoppingToken);
                    continue;
                }

                if (frame.Type is FrameType.UpdateStatusPush or FrameType.UpdateCheckResponse or FrameType.UpdateDownloadPreparing or
                    FrameType.UpdateDownloadGranted or FrameType.UpdateDownloadRejected)
                {
                    if (updateConnection is not { Supported: true }) throw new ProtocolException("Updates were not negotiated.");
                    updates!.Receive(updateConnection, frame);
                    continue;
                }

                if (frame.Type == FrameType.Open)
                {
                    var open = JsonProtocolSerializer.Deserialize<OpenMessage>(frame.Payload.Span);
                    var task = HandleOpenWithLimitAsync(open, registration.SessionId, activeConfiguration, writer, openLimit, startSignals, sessionCancellation.Token);
                    var taskId = Interlocked.Increment(ref nextOpenTaskId);
                    openTasks[taskId] = task;
                    _ = task.ContinueWith(completed =>
                    {
                        openTasks.TryRemove(taskId, out _);
                        if (completed.IsFaulted) logger.LogWarning(completed.Exception, "Agent open task failed for profile {ProfileId}.", configuration.ProfileId);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    continue;
                }

                if (frame.Type == FrameType.Start)
                {
                    var start = JsonProtocolSerializer.Deserialize<StartMessage>(frame.Payload.Span);
                    if (startSignals.TryGetValue(start.ConnectionId, out var signal)) signal.TrySetResult();
                    continue;
                }

                if (frame.Type == FrameType.ConfigUpdate)
                {
                    var update = JsonProtocolSerializer.Deserialize<ConfigUpdateMessage>(frame.Payload.Span);
                    if (update.SessionId != registration.SessionId) throw new ProtocolException("Configuration update did not belong to the current session.");
                    ValidateSnapshot(configuration.ClientId, update.ConfigVersion, update.Config);
                    activeConfiguration.Replace(update.ConfigVersion, update.Config);
                    openLimit.SetMaximum(Math.Min(update.Config.MaxConnections, configuration.MaxConnections));
                    await httpProxy.PrepareAsync(update.Config, sessionCancellation.Token);
                    peerSession.ApplyConfiguration(httpProxy.EffectivePeerConfiguration(update.Config));
                    await writer.WriteAsync(new Frame(FrameType.ConfigAck, JsonProtocolSerializer.Serialize(new ConfigAckMessage(update.SessionId, update.ConfigVersion))), sessionCancellation.Token);
                    await writer.WriteAsync(new Frame(FrameType.HttpStatus, JsonProtocolSerializer.Serialize(new HttpStatusMessage(update.SessionId, update.ConfigVersion, httpProxy.States))), sessionCancellation.Token);
                    if (update.Config.OutboundMappings.Count > 0)
                        await writer.WriteAsync(new Frame(FrameType.PeerMappingStatus, JsonProtocolSerializer.Serialize(new PeerMappingStatusMessage(update.SessionId, update.ConfigVersion, peerSession.Addresses))), sessionCancellation.Token);
                    status.SetOnline(update.Config, peerSession.Addresses, httpProxy.States, httpProxy.MappingStates(update.Config));
                    continue;
                }

                if (frame.Type == FrameType.PeerOpenGranted)
                {
                    peerSession.Grant(JsonProtocolSerializer.Deserialize<PeerOpenGrantedMessage>(frame.Payload.Span));
                    continue;
                }
                if (frame.Type is FrameType.PeerRelayPrepare or FrameType.PeerRelayTargetReady or FrameType.PeerRelayAborted)
                {
                    peerSession.ReceiveRelaySignal(frame.Type, JsonProtocolSerializer.Deserialize<PeerRelaySignal>(frame.Payload.Span));
                    continue;
                }
                if (frame.Type == FrameType.PeerOpenRejected)
                {
                    peerSession.Reject(JsonProtocolSerializer.Deserialize<PeerOpenRejectedMessage>(frame.Payload.Span));
                    continue;
                }
                if (frame.Type == FrameType.PeerOpen)
                {
                    peerSession.Open(JsonProtocolSerializer.Deserialize<PeerOpenMessage>(frame.Payload.Span));
                    continue;
                }

                if (frame.Type is FrameType.PeerDirectStart or FrameType.PeerDirectCandidates or FrameType.PeerDirectLeaseGrant or
                    FrameType.PeerDirectPrepare or FrameType.PeerDirectTargetReady or FrameType.PeerDirectCancel or FrameType.PeerDirectRevoke)
                {
                    peerSession.ReceiveDirectFrame(frame);
                    continue;
                }

                if (frame.Type == FrameType.Error) throw AgentPermanentException.FromServerError(frame, "control session");
                throw new ProtocolException($"Unexpected control frame: {frame.Type}.");
            }
        }
        finally
        {
            sessionCancellation.Cancel();
            foreach (var signal in startSignals.Values) signal.TrySetCanceled();
            if (updateConnection is not null) updates!.Disconnect(updateConnection);
            status.SetOffline();
            try { await Task.WhenAll(openTasks.Values.ToArray()); }
            catch (OperationCanceledException) when (sessionCancellation.IsCancellationRequested) { }
        }
    }

    private async Task HandleOpenWithLimitAsync(OpenMessage open, Guid sessionId, SessionConfiguration activeConfiguration, FrameWriter controlWriter, AdjustableConnectionLimit openLimit, ConcurrentDictionary<Guid, TaskCompletionSource> startSignals, CancellationToken cancellationToken)
    {
        using var lease = quota.TryAcquirePending();
        if (lease is null)
        {
            await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, "profile_capacity_rejected");
            await SendOpenFailedAsync(open, ErrorCode.CapacityExceeded, controlWriter, cancellationToken);
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!openLimit.TryAcquire())
        {
            await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, "capacity_rejected");
            await SendOpenFailedAsync(open, ErrorCode.CapacityExceeded, controlWriter, cancellationToken);
            return;
        }

        try
        {
            await HandleOpenAsync(open, sessionId, activeConfiguration.Current, controlWriter, startSignals, lease, cancellationToken);
        }
        finally
        {
            openLimit.Release();
        }
    }

    private async Task HandleOpenAsync(OpenMessage open, Guid sessionId, (string Version, ClientConfigSnapshot Config) activeConfiguration, FrameWriter controlWriter, ConcurrentDictionary<Guid, TaskCompletionSource> startSignals, AgentConnectionQuota.Lease lease, CancellationToken sessionCancellation)
    {
        var started = Stopwatch.GetTimestamp();
        var phase = "open_received";
        var outcome = "failed";
        long toServerBytes = 0, toTargetBytes = 0;
        var lastToServer = started;
        var lastToTarget = started;
        await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, phase);
        logger.LogInformation("Agent proxy {ConnectionId} received Open for {ChannelId}.", open.ConnectionId, open.ChannelId);
        if (open.SessionId != sessionId || !string.Equals(open.ConfigVersion, activeConfiguration.Version, StringComparison.Ordinal))
        {
            throw new ProtocolException("Open did not belong to the current configuration session.");
        }

        var channel = activeConfiguration.Config.Channels.SingleOrDefault(candidate => candidate.ChannelId == open.ChannelId && candidate.Enabled);
        if (channel is null)
        {
            await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, "channel_unavailable");
            await SendOpenFailedAsync(open, ErrorCode.ChannelUnavailable, controlWriter, sessionCancellation);
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(sessionCancellation);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, open.RemainingOpenTimeoutMs)));
        var startSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!startSignals.TryAdd(open.ConnectionId, startSignal)) throw new ProtocolException("Duplicate Open connection ID.");
        try
        {
            using var dataClient = new TcpClient();
            await dataClient.ConnectAsync(configuration.ServerHost, configuration.EffectiveDataPort, deadline.Token);
            dataClient.NoDelay = true;
            var dataStream = dataClient.GetStream();
            var reader = new FrameReader(dataStream);
            var writer = new FrameWriter(dataStream);
            await writer.WriteAsync(new Frame(FrameType.BindData, JsonProtocolSerializer.Serialize(new BindDataMessage(open.SessionId, open.ConnectionId, open.ChannelId, open.Token))), deadline.Token);
            var bound = await reader.ReadAsync(ProtocolConstants.MaxInitialPayloadLength, deadline.Token);
            if (bound?.Type != FrameType.BindAccepted || JsonProtocolSerializer.Deserialize<BindAcceptedMessage>(bound.Payload.Span).ConnectionId != open.ConnectionId)
            {
                throw new ProtocolException("Server rejected data tunnel binding.");
            }
            phase = "data_bound";
            await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, phase, elapsedMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

            if (channel.ApplicationProtocol == "http")
            {
                if (!configuration.UseTls || !httpProxy.IsReady(channel) || open.HttpIngress is null)
                    throw new ProtocolException("HTTP ingress is unavailable.");
                await controlWriter.WriteAsync(new Frame(FrameType.HttpIngressReady, JsonProtocolSerializer.Serialize(new HttpIngressReadyMessage(open.ConnectionId))), deadline.Token);
                await startSignal.Task.WaitAsync(deadline.Token);
                lease.MarkActive();
                phase = "http_ingress_started";
                await httpProxy.ServeAsync(channel, dataStream, open.HttpIngress, sessionCancellation, open.ConnectionId);
                outcome = "completed";
                return;
            }
            if (open.HttpIngress is not null) throw new ProtocolException("Raw channel cannot accept HTTP context.");
            if (channel.TransportProtocol == "udp")
            {
                using var targetDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                targetDeadline.CancelAfter(TimeSpan.FromSeconds(channel.TargetConnectTimeoutSeconds));
                using var udpTarget = await DatagramRelay.ConnectTargetAsync(channel.TargetHost, channel.TargetPort, targetDeadline.Token);
                await controlWriter.WriteAsync(new Frame(FrameType.TargetReady, JsonProtocolSerializer.Serialize(new TargetReadyMessage(open.ConnectionId, 0))), deadline.Token);
                await startSignal.Task.WaitAsync(deadline.Token);
                lease.MarkActive();
                phase = "udp_relay_started";
                await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, phase);
                await DatagramRelay.RunTargetAsync(dataStream, udpTarget, channel.UdpIdleTimeoutSeconds, sessionCancellation,
                    count => { Interlocked.Add(ref toServerBytes, count); Interlocked.Exchange(ref lastToServer, Stopwatch.GetTimestamp()); },
                    count => { Interlocked.Add(ref toTargetBytes, count); Interlocked.Exchange(ref lastToTarget, Stopwatch.GetTimestamp()); });
                outcome = "udp_idle_timeout";
                return;
            }
            using var target = new TcpClient();
            using var targetTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            targetTimeout.CancelAfter(TimeSpan.FromSeconds(channel.TargetConnectTimeoutSeconds));
            var connectStarted = Stopwatch.GetTimestamp();
            await target.ConnectAsync(channel.TargetHost, channel.TargetPort, targetTimeout.Token);
            target.NoDelay = true;
            var duration = (int)Stopwatch.GetElapsedTime(connectStarted).TotalMilliseconds;
            await controlWriter.WriteAsync(new Frame(FrameType.TargetReady, JsonProtocolSerializer.Serialize(new TargetReadyMessage(open.ConnectionId, duration))), deadline.Token);
            phase = "target_ready";
            await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, phase, elapsedMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            await startSignal.Task.WaitAsync(deadline.Token);
            lease.MarkActive();
            phase = "relay_started";
            logger.LogInformation("Agent proxy {ConnectionId} started relay for {ChannelId}; target connect {TargetConnectMs} ms.", open.ConnectionId, open.ChannelId, duration);
            await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, phase, elapsedMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

            using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(sessionCancellation);
            using var idle = new RelayIdleWatch(tcpIdleTimeout, relayCancellation.Token);
            using var progressCancellation = new CancellationTokenSource();
            var progress = ReportProgressAsync(open.ConnectionId, open.ChannelId, started,
                () => (Interlocked.Read(ref toServerBytes), Interlocked.Read(ref toTargetBytes), Interlocked.Read(ref lastToServer), Interlocked.Read(ref lastToTarget)),
                progressCancellation.Token);
            try
            {
                TcpKeepAlive.Enable(target.Client);
                TcpKeepAlive.Enable(dataClient.Client);
                var toServer = CopyDirectionAsync(open.ConnectionId, open.ChannelId, "target_to_server", target.Client, dataClient.Client, idle.Token,
                    count => { Interlocked.Add(ref toServerBytes, count); Interlocked.Exchange(ref lastToServer, Stopwatch.GetTimestamp()); idle.Touch(); });
                var toTarget = CopyDirectionAsync(open.ConnectionId, open.ChannelId, "server_to_target", dataClient.Client, target.Client, idle.Token,
                    count => { Interlocked.Add(ref toTargetBytes, count); Interlocked.Exchange(ref lastToTarget, Stopwatch.GetTimestamp()); idle.Touch(); });
                await RelayPump.CompleteBidirectionalAsync(toServer, toTarget, () =>
                {
                    relayCancellation.Cancel();
                    target.Dispose();
                    dataClient.Dispose();
                }, halfCloseDrainTimeout);
                outcome = "completed";
            }
            finally { progressCancellation.Cancel(); await progress; }
        }
        catch (OperationCanceledException) when (sessionCancellation.IsCancellationRequested)
        {
            outcome = "session_cancelled";
        }
        catch (SocketException exception)
        {
            outcome = exception.SocketErrorCode.ToString();
            logger.LogWarning(exception, "Agent proxy {ConnectionId} failed in {Phase} for {ChannelId}.", open.ConnectionId, phase, open.ChannelId);
            var error = exception.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData
                ? ErrorCode.TargetDnsFailed
                : ErrorCode.TargetConnectFailed;
            await SendOpenFailedAsync(open, error, controlWriter, sessionCancellation);
        }
        catch (OperationCanceledException)
        {
            outcome = "timeout";
            await SendOpenFailedAsync(open, ErrorCode.TargetConnectTimeout, controlWriter, sessionCancellation);
        }
        catch (Exception exception)
        {
            outcome = exception.GetType().Name;
            logger.LogWarning(exception, "Agent proxy {ConnectionId} failed in {Phase} for {ChannelId}.", open.ConnectionId, phase, open.ChannelId);
            await SendOpenFailedAsync(open, ErrorCode.ConnectionAborted, controlWriter, sessionCancellation);
        }
        finally
        {
            await diagnostics.WriteAsync(open.ConnectionId, open.ChannelId, outcome,
                Interlocked.Read(ref toServerBytes), Interlocked.Read(ref toTargetBytes),
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                (long)Stopwatch.GetElapsedTime(Interlocked.Read(ref lastToServer)).TotalMilliseconds,
                (long)Stopwatch.GetElapsedTime(Interlocked.Read(ref lastToTarget)).TotalMilliseconds,
                outcome == "completed" ? null : phase);
            logger.LogInformation("Agent proxy {ConnectionId} ended: {Outcome}, phase {Phase}, to server {ToServerBytes} bytes, to target {ToTargetBytes} bytes, elapsed {ElapsedMs} ms.",
                open.ConnectionId, outcome, phase, Interlocked.Read(ref toServerBytes), Interlocked.Read(ref toTargetBytes), (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            startSignals.TryRemove(open.ConnectionId, out _);
        }
    }

    private async Task ReportProgressAsync(Guid connectionId, string channelId, long started,
        Func<(long ToServerBytes, long ToTargetBytes, long LastToServer, long LastToTarget)> snapshot, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var (toServer, toTarget, lastToServer, lastToTarget) = snapshot();
                var elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var idleServer = (long)Stopwatch.GetElapsedTime(lastToServer).TotalMilliseconds;
                var idleTarget = (long)Stopwatch.GetElapsedTime(lastToTarget).TotalMilliseconds;
                await diagnostics.WriteAsync(connectionId, channelId, "relay_progress", toServer, toTarget, elapsed, idleServer, idleTarget);
                logger.LogInformation("Agent proxy {ConnectionId} progress: to server {ToServerBytes} bytes, to target {ToTargetBytes} bytes, idle {IdleServerMs}/{IdleTargetMs} ms.",
                    connectionId, toServer, toTarget, idleServer, idleTarget);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task CopyDirectionAsync(Guid connectionId, string channelId, string direction, Socket source, Socket destination,
        CancellationToken cancellationToken, Action<int> bytesWritten)
    {
        try
        {
            await RelayPump.CopySocketToSocketAsync(source, destination, cancellationToken, bytesWritten);
            logger.LogInformation("Agent proxy {ConnectionId} direction {Direction} reached EOF and propagated half-close.", connectionId, direction);
            await diagnostics.WriteAsync(connectionId, channelId, direction + "_eof");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await diagnostics.WriteAsync(connectionId, channelId, direction + "_cancelled");
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Agent proxy {ConnectionId} direction {Direction} failed.", connectionId, direction);
            await diagnostics.WriteAsync(connectionId, channelId, direction + "_failed", errorType: exception.GetType().Name);
            throw;
        }
    }

    private static async Task SendOpenFailedAsync(OpenMessage open, ErrorCode errorCode, FrameWriter writer, CancellationToken cancellationToken)
    {
        try { await writer.WriteAsync(new Frame(FrameType.OpenFailed, JsonProtocolSerializer.Serialize(new OpenFailedMessage(open.SessionId, open.ConnectionId, errorCode))), cancellationToken); }
        catch (IOException) { }
    }

    internal static void ValidateSnapshot(string expectedClientId, RegisterAcceptedMessage registration) => ValidateSnapshot(expectedClientId, registration.ConfigVersion, registration.Config, registration.HeartbeatIntervalSeconds, registration.HeartbeatTimeoutSeconds);

    internal static void ValidateSnapshot(string expectedClientId, string version, ClientConfigSnapshot config, int heartbeatIntervalSeconds = 1, int heartbeatTimeoutSeconds = 1)
    {
        if (config.ClientId is null || !string.Equals(config.ClientId, expectedClientId, StringComparison.Ordinal) || config.Channels.Count > 100 || heartbeatIntervalSeconds < 1 || heartbeatTimeoutSeconds < heartbeatIntervalSeconds)
        {
            throw new AgentPermanentException("Server returned an invalid configuration snapshot.");
        }

        foreach (var channel in config.Channels)
        {
            try { HttpProxyPolicy.Validate(channel.ApplicationProtocol, channel.TransportProtocol, channel.AuthorizedClientsOnly, channel.EndToEndEncryptionEnabled, channel.Http); }
            catch (ArgumentException) { throw new AgentPermanentException("Server returned invalid HTTP configuration."); }
        }

        if (config.Channels.Any(c => c.TransportProtocol is not ("tcp" or "udp") || c.UdpIdleTimeoutSeconds is < 1 or > 3600) ||
            config.OutboundMappings.Any(m => m.TransportProtocol is not ("tcp" or "udp") || m.UdpIdleTimeoutSeconds is < 1 or > 3600))
            throw new AgentPermanentException("Server returned invalid UDP settings.");
        var computedVersion = ConfigurationSnapshotHasher.Compute(config);
        if (!string.Equals(computedVersion, version, StringComparison.Ordinal)) throw new AgentPermanentException("Configuration snapshot hash did not match.");
    }

    private async Task<Stream> CreateTransportStreamAsync(TcpClient client, CancellationToken cancellationToken)
    {
        if (!configuration.UseTls) return client.GetStream();
        var stream = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
        var chainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        chainPolicy.CustomTrustStore.AddRange(trustedRoots!);
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = configuration.ServerHost,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            CertificateChainPolicy = chainPolicy
        }, cancellationToken);
        return stream;
    }
}

internal sealed class SessionConfiguration(string version, ClientConfigSnapshot config)
{
    private SessionConfigurationState current = new(version, config);
    public (string Version, ClientConfigSnapshot Config) Current
    {
        get
        {
            var snapshot = Volatile.Read(ref current);
            return (snapshot.Version, snapshot.Config);
        }
    }
    public void Replace(string version, ClientConfigSnapshot config) => Volatile.Write(ref current, new SessionConfigurationState(version, config));
}

internal sealed record SessionConfigurationState(string Version, ClientConfigSnapshot Config);

public sealed class AgentPermanentException(string message, ErrorCode? errorCode = null, ControlRejectionReason? rejectionReason = null) : Exception(message)
{
    public ErrorCode? ErrorCode { get; } = errorCode;
    public ControlRejectionReason? RejectionReason { get; } = rejectionReason;

    internal static AgentPermanentException FromServerError(Frame frame, string stage)
    {
        ErrorMessage error;
        try { error = JsonProtocolSerializer.Deserialize<ErrorMessage>(frame.Payload.Span); }
        catch (ProtocolException) { return new AgentPermanentException($"Server rejected {stage} with invalid error details.", Protocol.ErrorCode.ProtocolError); }
        var code = Enum.IsDefined(error.Code) ? error.Code : Protocol.ErrorCode.ProtocolError;
        var reason = error.Reason is { } value && Enum.IsDefined(value) ? error.Reason : null;
        var description = reason?.Describe() ?? "Server did not provide a recognized rejection reason; check the server rejection audit.";
        return new AgentPermanentException($"Server rejected {stage}: {code}; {reason?.ToString() ?? "unspecified"}. {description}", code, reason);
    }
}
