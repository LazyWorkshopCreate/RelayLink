using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RelayLink.Agent;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Server.Runtime;
using RelayLink.Testing;
using RelayLink.Transport;
using Xunit;

namespace RelayLink.UnitTests;

public sealed class UpdateTransportTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "error")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited")]
    public async Task Match_server_pushes_ready_agent_alignment_even_when_latest_release_check_fails(HttpStatusCode latestFailure, string serverState)
    {
        using var directory = new TestDirectory(secureAncestry: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = deadline.Token;
        const string current = "1.0.0";
        byte[] body = [1, 3, 5];
        var settings = new UpdateConfiguration { AgentTargetPolicy = "matchServer" }.Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases/latest")) return Task.FromResult(UpdateReleaseTests.Json(UpdateReleaseTests.Release("1.1.0", body)));
            if (path.EndsWith("/tags/v" + current)) return Task.FromResult(UpdateReleaseTests.Json(UpdateReleaseTests.Release(current, body)));
            if (path.Contains("/v1.1.0/")) return Task.FromResult(new HttpResponseMessage(latestFailure));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(UpdateReleaseTests.Manifest(current, body))
            });
        }));
        var sessions = new SessionRegistry();
        var config = new ServerConfiguration(1, new("127.0.0.1", 7443, false, "", "", 10, 15, 45),
            new("127.0.0.1", 18080, 5, new("admin", "fixture", 60)), directory.Path, new(100, 30, 12, 25, 5, 30, 60), null);
        var runtime = new ServerRuntime(new LoadedConfiguration(config, new Dictionary<string, ClientConfiguration>()), sessions);
        var audit = new AuditService(runtime, NullLogger<AuditService>.Instance);
        using var updates = new UpdateCheckService(settings, sessions, github, new UpdateCacheStore(settings, github), new UpdateDownloadRegistry(settings),
            audit, NullLogger<UpdateCheckService>.Instance) { currentVersionProvider = () => current };
        Assert.True(sessions.TryRegister(new(1, "agent", "Agent", true, "fixture", 2, 2, []), out var session));
        var wire = new System.IO.Pipelines.Pipe();
        session.AttachControlWriter(new FrameWriter(wire.Writer.AsStream()));
        session.AgentPlatform = new("linux-x64", "self-contained", "standalone", true);
        session.UpdateCapability = true;
        session.MarkReady();
        try
        {
            await updates.StartAsync(token);
            var reader = new FrameReader(wire.Reader.AsStream());
            var frame = await reader.ReadAsync(8192, token);
            Assert.Equal(FrameType.UpdateStatusPush, frame?.Type);
            var pushed = JsonProtocolSerializer.Deserialize<UpdateStatusMessage>(frame!.Payload.Span);
            Assert.Equal(serverState, updates.Status().CheckState);
            Assert.Equal("ready", pushed.AgentCheckState);
            Assert.Equal(current, pushed.RecommendedVersion);
            Assert.NotNull(pushed.AssetName);
            Assert.Equal(pushed, updates.AgentStatus(session));
        }
        finally
        {
            await updates.StopAsync(CancellationToken.None);
            await wire.Reader.CompleteAsync();
        }
    }

    [Fact]
    public async Task ExpirationAndDisconnectReleaseTheOnlyDownloadSlot()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(38));
        var settings = new UpdateConfiguration { Enabled = false, MaxConcurrentAgentDownloads = 1 };
        var registry = new UpdateDownloadRegistry(settings);
        var path = Path.Combine(directory.Path, "cached.bin");
        await File.WriteAllBytesAsync(path, [1], deadline.Token);
        var asset = new ReleaseAsset("fixture", 1, new Uri("https://github.com/"), new string('A', 64));
        using var file = new UpdateCacheStore.ReadLease(File.OpenRead(path), () => { });
        var first = new Session(Guid.NewGuid(), "first", DateTimeOffset.UtcNow);
        var second = new Session(Guid.NewGuid(), "second", DateTimeOffset.UtcNow);
        first.MarkReady();
        second.MarkReady();
        var request = new UpdateDownloadRequestMessage(Guid.NewGuid(), "1.0.0", asset.Name, asset.Sha256);
        var firstPreparation = first.TryBeginUpdatePreparation(request.RequestId, out _)!;
        using var pending = registry.TryGrant(first, request, asset, file, firstPreparation);
        Assert.NotNull(pending);
        using var nextFile = new UpdateCacheStore.ReadLease(File.OpenRead(path), () => { });
        var secondPreparation = second.TryBeginUpdatePreparation(request.RequestId, out _)!;
        Assert.Null(registry.TryGrant(second, request, asset, nextFile, secondPreparation));
        await WaitUntilAsync(() => !file.Stream.CanRead, deadline.Token);
        Assert.Null(registry.TryClaim(new(first.SessionId, request.RequestId, pending.Grant.DownloadToken)));

        using var next = registry.TryGrant(second, request, asset, nextFile, secondPreparation);
        Assert.NotNull(next);
        second.Close();
        await WaitUntilAsync(() => !nextFile.Stream.CanRead, deadline.Token);
        using var finalFile = new UpdateCacheStore.ReadLease(File.OpenRead(path), () => { });
        using var final = registry.TryGrant(first, request, asset, finalFile, firstPreparation);
        Assert.NotNull(final);
        Assert.Same(final, registry.TryClaim(new(first.SessionId, request.RequestId, final.Grant.DownloadToken)));
        Assert.Null(registry.TryClaim(new(first.SessionId, request.RequestId, final.Grant.DownloadToken)));
    }

    [Fact]
    public Task CancellingTheOnlyPreparationStopsUpstreamAndPermitsANewGrant() =>
        ExercisePreparationAsync(sessionCount: 1, cancelFirst: true);

    [Fact]
    public Task CancellingOnePreparationLeavesTheOtherSessionSubscribed() =>
        ExercisePreparationAsync(sessionCount: 2, cancelFirst: true);

    [Fact]
    public Task FiveIndependentSessionsGetFiveGrantsFromOneAuditedCacheCommit() =>
        ExercisePreparationAsync(sessionCount: 5, cancelFirst: false);

    private static async Task ExercisePreparationAsync(int sessionCount, bool cancelFirst)
    {
        using var directory = new TestDirectory(secureAncestry: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        const string version = "999.0.0";
        byte[] payload = [1, 2, 3];
        var name = UpdateAssets.ForPlatform(version, true, "linux-x64", "self-contained", "standalone")!;
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var settings = new UpdateConfiguration { AgentTargetPolicy = "latest", MaxConcurrentAgentDownloads = 5 }.Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub(async (request, cancellation) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.github.com")
                return UpdateReleaseTests.Json(uri.Query.Length > 0 ? new[] { UpdateReleaseTests.Release(version, payload) } : UpdateReleaseTests.Release(version, payload));
            if (uri.AbsolutePath.EndsWith("/SHA256SUMS"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(UpdateReleaseTests.Manifest(version, payload)) };
            var call = Interlocked.Increment(ref requests);
            started.TrySetResult();
            try { await finish.Task.WaitAsync(cancellation); }
            catch (OperationCanceledException) when (call == 1)
            {
                aborted.TrySetResult();
                throw;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }));
        var sessions = new SessionRegistry();
        var configuration = new ServerConfiguration(1, new("127.0.0.1", 7443, false, "", "", 10, 15, 45),
            new("127.0.0.1", 18080, 5, new("admin", "fixture", 60)), directory.Path,
            new(100, 30, 12, 25, 5, 30, 60), null)
        {
            Audit = new(Path.Combine(directory.Path, "audit.db"))
        };
        var runtime = new ServerRuntime(new(configuration, new Dictionary<string, ClientConfiguration>()), sessions);
        var cache = new UpdateCacheStore(settings, github);
        var registry = new UpdateDownloadRegistry(settings);
        var audit = new AuditService(runtime, NullLogger<AuditService>.Instance);
        using var updates = new UpdateCheckService(settings, sessions, github, cache, registry, audit, NullLogger<UpdateCheckService>.Instance)
        {
            currentVersionProvider = () => version
        };
        var controls = new List<(Session Session, System.IO.Pipelines.Pipe Wire, FrameReader Reader, UpdateDownloadRequestMessage Request)>();
        await audit.StartAsync(token);
        await updates.StartAsync(token);
        try
        {
            await WaitUntilAsync(() => updates.Status().CheckState == "ready", token);
            for (var i = 0; i < sessionCount; i++)
            {
                Assert.True(sessions.TryRegister(new(1, $"agent-{i}", $"Agent {i}", true, "fixture", 2, 2, []), out var session));
                var pipe = new System.IO.Pipelines.Pipe();
                session.AttachControlWriter(new FrameWriter(pipe.Writer.AsStream()));
                session.AgentVersion = "1.0.0";
                session.AgentPlatform = new("linux-x64", "self-contained", "standalone", true);
                session.UpdateCapability = true;
                session.MarkReady();
                var request = new UpdateDownloadRequestMessage(Guid.NewGuid(), version, name, sha);
                controls.Add((session, pipe, new FrameReader(pipe.Reader.AsStream()), request));
                updates.DownloadForAgent(session, request);
            }
            await started.Task.WaitAsync(token);
            var key = new UpdateCacheKey(settings.Repository, version, name, sha);
            await WaitUntilAsync(() => cache.ActiveSubscriberCount(key) == sessionCount, token);
            if (cancelFirst)
            {
                var first = controls[0];
                updates.CancelForAgent(first.Session, new(first.Request.RequestId));
                await WaitUntilAsync(() => cache.ActiveSubscriberCount(key) == sessionCount - 1, token);
                if (sessionCount == 1)
                {
                    await aborted.Task.WaitAsync(token);
                    var next = first.Request with { RequestId = Guid.NewGuid() };
                    controls[0] = first with { Request = next };
                    updates.DownloadForAgent(first.Session, next);
                    await WaitUntilAsync(() => Volatile.Read(ref requests) == 2, token);
                }
            }
            finish.TrySetResult();
            var winners = cancelFirst && sessionCount > 1 ? controls.Skip(1) : controls.AsEnumerable();
            var expected = cancelFirst && sessionCount > 1 ? sessionCount - 1 : sessionCount;
            foreach (var control in winners)
            {
                Frame? frame;
                do
                {
                    frame = await control.Reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token);
                    Assert.NotNull(frame);
                    Assert.Contains(frame.Type, new[] { FrameType.UpdateDownloadPreparing, FrameType.UpdateDownloadGranted });
                } while (frame.Type != FrameType.UpdateDownloadGranted);
                var grant = JsonProtocolSerializer.Deserialize<UpdateDownloadGrantedMessage>(frame.Payload.Span);
                Assert.Equal(control.Request.RequestId, grant.RequestId);
                using var claim = registry.TryClaim(new(control.Session.SessionId, grant.RequestId, grant.DownloadToken));
                Assert.NotNull(claim);
            }
            var now = DateTimeOffset.UtcNow;
            AuditPage grants;
            do
            {
                grants = await audit.ReadAsync(now.AddMinutes(-1), now.AddMinutes(1), "update_agent_download_granted", null, 1, 20, token);
                if (grants.Total < expected) await Task.Delay(20, token);
            } while (grants.Total < expected);
            Assert.Equal(expected, grants.Total);
            Assert.Equal(expected, grants.Events.Select(entry => entry.ClientId).Distinct().Count());
            var commits = await audit.ReadAsync(now.AddMinutes(-1), now.AddMinutes(1), "update_asset_cached", null, 1, 20, token);
            Assert.Single(commits.Events);
            Assert.Equal(cancelFirst && sessionCount == 1 ? 2 : 1, requests);
            Assert.Equal(cancelFirst && sessionCount == 1, aborted.Task.IsCompleted);
        }
        finally
        {
            finish.TrySetResult();
            foreach (var control in controls)
            {
                control.Session.Close();
                await control.Wire.Writer.CompleteAsync();
                await control.Wire.Reader.CompleteAsync();
            }
            await updates.StopAsync(CancellationToken.None);
            await audit.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CancellationWinsAgainstLateGrantBeforeTokenPropagation()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var path = Path.Combine(directory.Path, "fixture");
        await File.WriteAllBytesAsync(path, [1]);
        using var file = new UpdateCacheStore.ReadLease(File.OpenRead(path), () => { });
        var registry = new UpdateDownloadRegistry(new());
        var session = new Session(Guid.NewGuid(), "fixture", DateTimeOffset.UtcNow);
        session.MarkReady();
        var asset = new ReleaseAsset("fixture", 1, new Uri("https://github.com/"), new string('A', 64));
        var request = new UpdateDownloadRequestMessage(Guid.NewGuid(), "1.0.0", asset.Name, asset.Sha256);
        var pending = session.TryBeginUpdatePreparation(request.RequestId, out _)!;
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var unrelatedToken = new CancellationTokenSource();
        var late = Task.Run(async () =>
        {
            await proceed.Task;
            return registry.TryGrant(session, request, asset, file, pending, unrelatedToken.Token);
        });
        session.CancelUpdatePreparation(request.RequestId);
        registry.Cancel(session, request.RequestId);
        proceed.SetResult();
        Assert.True(pending.IsCancelled);
        Assert.False(unrelatedToken.IsCancellationRequested);
        Assert.Null(await late);
        await session.EndUpdatePreparationAsync(pending);

        var next = request with { RequestId = Guid.NewGuid() };
        var retry = session.TryBeginUpdatePreparation(next.RequestId, out _)!;
        using var lease = registry.TryGrant(session, next, asset, file, retry);
        Assert.NotNull(lease);
        // Once marked cancelled, even a bind arriving before the registry cancellation cannot claim the lease.
        session.CancelUpdatePreparation(next.RequestId);
        Assert.Null(registry.TryClaim(new(session.SessionId, next.RequestId, lease.Grant.DownloadToken)));
        registry.Cancel(session, next.RequestId);
        await session.EndUpdatePreparationAsync(retry);
    }

    [Fact]
    public async Task CancelledPreparationsHoldTheirSlotUntilACommittedWriteDrains()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var settings = new UpdateConfiguration { Enabled = false };
        var sessions = new SessionRegistry();
        var configuration = new ServerConfiguration(1, new("127.0.0.1", 7443, false, "", "", 10, 15, 45),
            new("127.0.0.1", 18080, 5, new("admin", "fixture", 60)), ".", new(100, 30, 12, 25, 5, 30, 60), null);
        var audit = new AuditService(new ServerRuntime(new(configuration, new Dictionary<string, ClientConfiguration>()), sessions), NullLogger<AuditService>.Instance);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) => throw new InvalidOperationException()));
        using var updates = new UpdateCheckService(settings, sessions, github, new(settings, github), new(settings), audit, NullLogger<UpdateCheckService>.Instance);
        var session = new Session(Guid.NewGuid(), "busy", DateTimeOffset.UtcNow);
        var pipe = new System.IO.Pipelines.Pipe(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        session.AttachControlWriter(new FrameWriter(pipe.Writer.AsStream()));
        var request = new UpdateDownloadRequestMessage(Guid.NewGuid(), "1.0.0", "fixture", null);
        try
        {
            updates.DownloadForAgent(session, request);
            var blockedWrite = await pipe.Reader.ReadAsync(token);
            Assert.False(blockedWrite.Buffer.IsEmpty);
            updates.CancelForAgent(session, new(request.RequestId));
            Assert.Equal(1, session.ActivePreparationCount);

            for (var i = 0; i < 60; i++)
            {
                var next = request with { RequestId = Guid.NewGuid() };
                updates.DownloadForAgent(session, next);
                updates.CancelForAgent(session, new(next.RequestId));
                Assert.InRange(session.ActivePreparationCount, 1, 2);
            }
            await WaitUntilAsync(() => session.ActivePreparationCount == 1, token);
            pipe.Reader.AdvanceTo(blockedWrite.Buffer.Start);
            var reader = new FrameReader(pipe.Reader.AsStream());
            var completed = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token);
            Assert.Equal(request.RequestId, JsonProtocolSerializer.Deserialize<UpdateDownloadRejectedMessage>(completed!.Payload.Span).RequestId);
            await WaitUntilAsync(() => session.ActivePreparationCount == 0, token);

            var retry = request with { RequestId = Guid.NewGuid() };
            updates.DownloadForAgent(session, retry);
            UpdateDownloadRejectedMessage reply;
            do
            {
                var frame = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token);
                reply = JsonProtocolSerializer.Deserialize<UpdateDownloadRejectedMessage>(frame!.Payload.Span);
            } while (reply.ErrorCode == "download_in_progress");
            Assert.Equal(retry.RequestId, reply.RequestId);
            await WaitUntilAsync(() => session.ActivePreparationCount == 0, token);
        }
        finally
        {
            session.Close();
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClaimAndCancelCompeteAfterPreparationEnds(bool cancelFirst)
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var path = Path.Combine(directory.Path, "fixture");
        await File.WriteAllBytesAsync(path, [1]);
        var releases = 0;
        using var file = new UpdateCacheStore.ReadLease(File.OpenRead(path), () => Interlocked.Increment(ref releases));
        var registry = new UpdateDownloadRegistry(new());
        var session = new Session(Guid.NewGuid(), "fixture", DateTimeOffset.UtcNow);
        session.MarkReady();
        var asset = new ReleaseAsset("fixture", 1, new("https://github.com/"), new string('a', 64));
        var request = new UpdateDownloadRequestMessage(Guid.NewGuid(), "1.0.0", asset.Name, asset.Sha256);
        var pending = session.TryBeginUpdatePreparation(request.RequestId, out _)!;
        using var lease = registry.TryGrant(session, request, asset, file, pending);
        Assert.NotNull(lease);
        await session.EndUpdatePreparationAsync(pending);
        var bind = new BindUpdateDownloadMessage(session.SessionId, request.RequestId, lease.Grant.DownloadToken);
        if (cancelFirst)
        {
            registry.Cancel(session, request.RequestId);
            Assert.True(lease.Cancelled);
            Assert.Null(registry.TryClaim(bind));
            Assert.Equal(1, releases);
        }
        else
        {
            Assert.Same(lease, registry.TryClaim(bind));
            registry.Cancel(session, request.RequestId);
            Assert.True(lease.Cancelled);
            Assert.True(lease.TransferCancellation.IsCancellationRequested);
            Assert.Equal(0, releases);
            Assert.Equal(1, lease.File.Stream.ReadByte());
        }
        lease.Dispose();
        lease.Dispose();
        Assert.Equal(1, releases);
    }

    [Fact]
    public async Task BusyRepliesAreBoundedWhileTheFrameWriterIsBlocked()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var settings = new UpdateConfiguration { Enabled = false };
        var sessions = new SessionRegistry();
        var configuration = new ServerConfiguration(1, new("127.0.0.1", 7443, false, "", "", 10, 15, 45),
            new("127.0.0.1", 18080, 5, new("admin", "fixture", 60)), ".", new(100, 30, 12, 25, 5, 30, 60), null);
        var audit = new AuditService(new ServerRuntime(new(configuration, new Dictionary<string, ClientConfiguration>()), sessions), NullLogger<AuditService>.Instance);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) => throw new InvalidOperationException()));
        using var updates = new UpdateCheckService(settings, sessions, github, new(settings, github), new(settings), audit, NullLogger<UpdateCheckService>.Instance);
        var session = new Session(Guid.NewGuid(), "busy", DateTimeOffset.UtcNow);
        var active = session.TryBeginUpdatePreparation(Guid.NewGuid(), out _)!;
        var pipe = new System.IO.Pipelines.Pipe(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        session.AttachControlWriter(new FrameWriter(pipe.Writer.AsStream()));
        try
        {
            var requests = Enumerable.Range(0, 10).Select(_ => new UpdateDownloadRequestMessage(Guid.NewGuid(), "1.0.0", "fixture", null)).ToArray();
            foreach (var request in requests) updates.DownloadForAgent(session, request);
            Assert.False(session.TryBeginUpdateBusyReply());
            var reader = new FrameReader(pipe.Reader.AsStream());
            var rejected = new HashSet<Guid>();
            for (var i = 0; i < 2; i++)
            {
                var frame = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token);
                Assert.Equal(FrameType.UpdateDownloadRejected, frame?.Type);
                var reply = JsonProtocolSerializer.Deserialize<UpdateDownloadRejectedMessage>(frame!.Payload.Span);
                rejected.Add(reply.RequestId);
                Assert.Equal("download_in_progress", reply.ErrorCode);
            }
            Assert.True(rejected.SetEquals(requests.Take(2).Select(request => request.RequestId)));
            await WaitUntilAsync(() =>
            {
                if (!session.TryBeginUpdateBusyReply()) return false;
                session.EndUpdateBusyReply();
                return true;
            }, token);
        }
        finally
        {
            await session.EndUpdatePreparationAsync(active);
            session.Close();
            await pipe.Writer.CompleteAsync();
            await pipe.Reader.CompleteAsync();
        }
    }

    [Fact]
    public async Task PreparingForOver45SecondsLeavesRealControlHeartbeatAndDataBindUsable()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(105));
        var token = deadline.Token;
        const string version = "999.0.0";
        var payload = new byte[384 * 1024];
        var waitBinary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new UpdateConfiguration
        {
            AgentTargetPolicy = "latest", MaxConcurrentAgentDownloads = 2, MaxDownloadBytesPerSecond = 128 * 1024
        }.Resolve(directory.Path);
        var binaryRequests = 0;
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub(async (request, cancel) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.github.com")
                return UpdateReleaseTests.Json(uri.Query.Length > 0 ? new[] { UpdateReleaseTests.Release(version, payload) } : UpdateReleaseTests.Release(version, payload));
            if (uri.AbsolutePath.EndsWith("/SHA256SUMS"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(UpdateReleaseTests.Manifest(version, payload)) };
            Interlocked.Increment(ref binaryRequests);
            await waitBinary.Task.WaitAsync(cancel);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        }));

        var clientDir = Directory.CreateDirectory(Path.Combine(directory.Path, "clients")).FullName;
        var secret = Convert.ToBase64String(new byte[32]);
        var businessSecret = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        var fingerprint = new string('A', 64);
        var clientConfig = new ClientConfiguration(1, "fixture", "Fixture", true, secret, 4, 2, []) { E2eCertificateSha256 = fingerprint };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await File.WriteAllTextAsync(Path.Combine(clientDir, "fixture.json"), JsonSerializer.Serialize(clientConfig, options), token);
        using var echoTcp = new TcpListener(IPAddress.Loopback, 0);
        echoTcp.Start();
        using var echoUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var echoTcpPort = ((IPEndPoint)echoTcp.LocalEndpoint).Port;
        var echoUdpPort = ((IPEndPoint)echoUdp.Client.LocalEndPoint!).Port;
        using var proxyTcpReservation = new TcpListener(IPAddress.Loopback, 0);
        proxyTcpReservation.Start();
        using var proxyUdpReservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var tcpPort = ((IPEndPoint)proxyTcpReservation.LocalEndpoint).Port;
        var udpPort = ((IPEndPoint)proxyUdpReservation.Client.LocalEndPoint!).Port;
        var business = new ClientConfiguration(1, "business", "Business", true, businessSecret, 4, 2, [
            new("tcp", "TCP", true, "127.0.0.1", tcpPort, "127.0.0.1", echoTcpPort, 4, 5),
            new ChannelConfiguration("udp", "UDP", true, "127.0.0.1", udpPort, "127.0.0.1", echoUdpPort, 4, 5)
            { TransportProtocol = "udp" }
        ]);
        await File.WriteAllTextAsync(Path.Combine(clientDir, "business.json"), JsonSerializer.Serialize(business, options), token);
        var ports = AllocatePorts();
        var server = new ServerConfiguration(1, new TunnelConfiguration("127.0.0.1", ports.Control, false, "", "", 5, 1, 3) { DataPort = ports.Data },
            new DashboardConfiguration("127.0.0.1", ports.Dashboard, 5, new DashboardAdminConfiguration("admin", "unused", 60)), clientDir,
            new LimitsConfiguration(10, 5, 5, 5, 20, 60, 60), null)
        { Update = settings, Audit = new AuditConfiguration(Path.Combine(directory.Path, "audit.db")) };
        var configPath = Path.Combine(directory.Path, "server.json");
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(server, options), token);
        var loader = new ConfigurationLoader();
        var sessions = new SessionRegistry();
        var runtime = new ServerRuntime(loader.Load(configPath), sessions);
        var cache = new UpdateCacheStore(settings, github);
        var leases = new UpdateDownloadRegistry(settings);
        var audit = new AuditService(runtime, NullLogger<AuditService>.Instance);
        var metrics = new MetricsRegistry(runtime.Configuration);
        var pending = new PendingConnectionRegistry();
        var peers = new PeerRelayRegistry(runtime, metrics, audit, NullLogger<PeerRelayRegistry>.Instance);
        using var proxy = new ProxyListenerService(runtime, pending, metrics, audit, NullLogger<ProxyListenerService>.Instance);
        var editor = new ClientConfigurationEditor(configPath, loader, runtime, proxy, peers, sessions, new ConfigurationWriteLock());
        using var updates = new UpdateCheckService(settings, sessions, github, cache, leases, audit, NullLogger<UpdateCheckService>.Instance);
        updates.currentVersionProvider = () => version;
        using var control = new TunnelAcceptorService(runtime, new AuthenticationService(runtime), editor, pending, peers, metrics, audit,
            NullLogger<TunnelAcceptorService>.Instance, updates);
        using var data = new DataAcceptorService(runtime, pending, peers, NullLogger<DataAcceptorService>.Instance, leases, updates, settings);
        await audit.StartAsync(token);
        await updates.StartAsync(token);
        await control.StartAsync(token);
        await data.StartAsync(token);
        var agentPath = Path.Combine(directory.Path, "agent.json");
        var agentSettings = new AgentProcessConfiguration
        {
            DashboardPort = 0,
            Servers = [new()
            {
                ProfileId = "business", ClientId = "business", ServerHost = "127.0.0.1", ServerPort = ports.Control,
                DataPort = ports.Data, Secret = businessSecret, Reconnect = new(1, 1, 2)
            }]
        };
        await File.WriteAllTextAsync(agentPath, JsonSerializer.Serialize(agentSettings, options), token);
        var agent = new AgentProcessRuntime(agentSettings, new(agentPath), NullLoggerFactory.Instance);
        proxyTcpReservation.Stop();
        proxyUdpReservation.Dispose();
        await proxy.StartAsync(token);
        await agent.StartAsync(token);
        try
        {
            await WaitUntilAsync(() => agent.Snapshot.Any(item => item.Status.Online), token);
            using var tcpCaller = await ConnectAsync(tcpPort, token);
            using var udpCaller = new UdpClient();
            udpCaller.Connect(IPAddress.Loopback, udpPort);
            var tcpWire = tcpCaller.GetStream();
            await tcpWire.WriteAsync(new byte[] { 10 }, token);
            using var tcpTarget = await echoTcp.AcceptTcpClientAsync(token);
            var targetWire = tcpTarget.GetStream();
            var probe = new byte[1];
            await targetWire.ReadExactlyAsync(probe, token);
            await targetWire.WriteAsync(probe, token);
            await tcpWire.ReadExactlyAsync(probe, token);
            Assert.Equal(10, probe[0]);

            async Task RelayProbeAsync(byte value)
            {
                await tcpWire.WriteAsync(new byte[] { value }, token);
                await targetWire.ReadExactlyAsync(probe, token);
                await targetWire.WriteAsync(probe, token);
                await tcpWire.ReadExactlyAsync(probe, token);
                Assert.Equal(value, probe[0]);
                await udpCaller.SendAsync(new byte[] { value }, token);
                var datagram = await echoUdp.ReceiveAsync(token);
                await echoUdp.SendAsync(datagram.Buffer, datagram.RemoteEndPoint, token);
                Assert.Equal(new byte[] { value }, (await udpCaller.ReceiveAsync(token)).Buffer);
            }

            await WaitUntilAsync(() => updates.Status().CheckState is "ready" or "error", token);
            Assert.Equal("ready", updates.Status().CheckState);
            using var client = await ConnectAsync(ports.Control, token);
            var wire = client.GetStream();
            var reader = new FrameReader(wire);
            var writer = new FrameWriter(wire);
            var pings = 0;

            async Task<Frame> NextAsync(FrameType wanted, CancellationToken? cancellationToken = null)
            {
                var readToken = cancellationToken ?? token;
                while (true)
                {
                    var frame = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, readToken);
                    Assert.NotNull(frame);
                    if (frame.Type == wanted) return frame;
                    Assert.Equal(FrameType.Ping, frame.Type);
                    var ping = JsonProtocolSerializer.Deserialize<PingMessage>(frame.Payload.Span);
                    await WriteAsync(writer, FrameType.Pong, new PongMessage(ping.Sequence), readToken);
                    pings++;
                }
            }

            await WriteAsync(writer, FrameType.Register, new RegisterMessage("fixture", secret, "0.0.0-dev", fingerprint)
            { UpdateCapability = true, Platform = new("linux-x64", "self-contained", "standalone", true) }, token);
            var accepted = JsonProtocolSerializer.Deserialize<RegisterAcceptedMessage>((await NextAsync(FrameType.RegisterAccepted)).Payload.Span);
            Assert.True(accepted.UpdateCapability);
            await WriteAsync(writer, FrameType.ConfigAck, new ConfigAckMessage(accepted.SessionId, accepted.ConfigVersion), token);
            await NextAsync(FrameType.Ready);
            var status = JsonProtocolSerializer.Deserialize<UpdateStatusMessage>((await NextAsync(FrameType.UpdateStatusPush)).Payload.Span);
            Assert.Equal(version, status.RecommendedVersion);
            Assert.NotNull(status.AssetName);
            Assert.Null(await updates.OpenFileAsync(version, status.AssetName, token));
            Assert.Equal(0, binaryRequests);
            var request = new UpdateDownloadRequestMessage(Guid.NewGuid(), version, status.AssetName, status.Sha256);
            await WriteAsync(writer, FrameType.UpdateDownloadRequest, request, token);
            var preparing = JsonProtocolSerializer.Deserialize<UpdateDownloadPreparingMessage>((await NextAsync(FrameType.UpdateDownloadPreparing)).Payload.Span);
            Assert.Equal(request.RequestId, preparing.RequestId);
            await WaitUntilAsync(() => Volatile.Read(ref binaryRequests) == 1, token);
            var busy = request with { RequestId = Guid.NewGuid() };
            await WriteAsync(writer, FrameType.UpdateDownloadRequest, busy, token);
            var rejection = JsonProtocolSerializer.Deserialize<UpdateDownloadRejectedMessage>((await NextAsync(FrameType.UpdateDownloadRejected)).Payload.Span);
            Assert.Equal((busy.RequestId, "download_in_progress"), (rejection.RequestId, rejection.ErrorCode));

            var delay = Task.Delay(TimeSpan.FromSeconds(46), token);
            var granted = NextAsync(FrameType.UpdateDownloadGranted);
            await RelayProbeAsync(11);
            await Task.Delay(TimeSpan.FromSeconds(20), token);
            await RelayProbeAsync(12);
            Assert.Same(delay, await Task.WhenAny(granted, delay));
            await RelayProbeAsync(13);
            waitBinary.SetResult();
            var grant = JsonProtocolSerializer.Deserialize<UpdateDownloadGrantedMessage>((await granted).Payload.Span);
            using var transferHeartbeat = CancellationTokenSource.CreateLinkedTokenSource(token);
            var pump = NextAsync(FrameType.UpdateCheckResponse, transferHeartbeat.Token);
            var cacheAudits = await audit.ReadAsync(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1),
                "update_asset_cached", null, 1, 10, token);
            Assert.Single(cacheAudits.Events);
            Assert.True(pings > 10);
            Assert.Equal(1, binaryRequests);
            Assert.Equal("idle", updates.Status().OwnDownload.State);
            Assert.True(sessions.TryGet("fixture", out var session));
            Assert.NotNull(session);
            using var cached = await updates.OpenFileAsync(version, status.AssetName, token);
            Assert.NotNull(cached);
            var browserReaders = new List<UpdateCacheStore.ReadLease>();
            try
            {
                for (var i = 0; i < 3; i++)
                {
                    var open = await updates.OpenFileAsync(version, status.AssetName, token);
                    Assert.NotNull(open);
                    browserReaders.Add(open);
                }
                await Assert.ThrowsAsync<UpdateFileReadBusyException>(() => updates.OpenFileAsync(version, status.AssetName, token));
            }
            finally { foreach (var open in browserReaders) open.Dispose(); }

            var asset = new ReleaseAsset(status.AssetName, payload.Length, new Uri("https://github.com/"), grant.Sha256);
            Assert.Null(leases.TryClaim(new(session.SessionId, Guid.NewGuid(), grant.DownloadToken)));
            Assert.True(sessions.TryGet("business", out var other));
            Assert.NotNull(other);
            using var otherFile = cache.TryOpen(cache.Key(version, asset));
            Assert.NotNull(otherFile);
            var otherRequest = request with { RequestId = Guid.NewGuid() };
            var otherPreparation = other.TryBeginUpdatePreparation(otherRequest.RequestId, out _)!;
            using var otherLease = leases.TryGrant(other, otherRequest, asset, otherFile, otherPreparation);
            await other.EndUpdatePreparationAsync(otherPreparation);
            Assert.NotNull(otherLease);
            var transferStart = Stopwatch.GetTimestamp();
            var transfers = Task.WhenAll(ReadTransferAsync(accepted.SessionId, grant), ReadTransferAsync(other.SessionId, otherLease.Grant));
            await RelayProbeAsync(14);
            await transfers;
            Assert.True(Stopwatch.GetElapsedTime(transferStart) >= TimeSpan.FromSeconds(5));

            async Task ReadTransferAsync(Guid sessionId, UpdateDownloadGrantedMessage grantedFile)
            {
                using var transfer = await ConnectAsync(ports.Data, token);
                var transferWire = transfer.GetStream();
                var transferReader = new FrameReader(transferWire);
                await WriteAsync(new FrameWriter(transferWire), FrameType.BindUpdateDownload,
                    new BindUpdateDownloadMessage(sessionId, grantedFile.RequestId, grantedFile.DownloadToken), token);
                var acceptedData = await transferReader.ReadAsync(ProtocolConstants.MaxInitialPayloadLength, token);
                Assert.Equal(FrameType.UpdateDownloadAccepted, acceptedData?.Type);
                var received = new byte[payload.Length];
                await transferWire.ReadExactlyAsync(received, token);
                Assert.Equal(payload, received);
                Assert.Equal(0, await transferWire.ReadAsync(new byte[1], token));
            }
            AuditPage events;
            do
            {
                events = await audit.ReadAsync(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1),
                    "update_agent_download_sent", "fixture", 1, 10, token);
                if (events.Total == 0) await Task.Delay(20, token);
            } while (events.Total == 0);
            var row = Assert.Single(events.Events);
            Assert.Equal(version, row.TargetVersion);
            Assert.Equal(status.AssetName, row.AssetName);
            Assert.Equal(payload.Length, row.BytesToCaller);
            var cachedPath = cached.Stream.Name;
            cached.Dispose();
            // Both data connections reached EOF and released their read handles.
            await WaitUntilAsync(() => !otherFile.Stream.CanRead, token);
            var damaged = (byte[])payload.Clone();
            damaged[0] ^= 1;
            await File.WriteAllBytesAsync(cachedPath, damaged, token);
            using var repaired = await updates.PrepareVerifiedFileAsync(cache.Key(version, asset),
                asset with { Uri = new Uri($"https://github.com/{settings.Repository}/releases/download/v{version}/{asset.Name}") }, token);
            Assert.Equal(2, binaryRequests);
            Assert.Equal(0, repaired.Stream.ReadByte());
            updates.currentVersionProvider = () => RelayLinkVersion.DevelopmentVersion;
            Assert.True(updates.AgentStatus(session).RequiresServerUpgradeFirst);
            updates.currentVersionProvider = () => "998.0.0";
            if (updates.Status() is { InstallKind: not "docker", TargetAssetName: { } own })
            {
                updates.StartDownload("fixture-admin", version, own, own: true);
                await WaitUntilAsync(() => updates.Status().OwnDownload.State is "ready" ||
                    updates.Status().OwnDownload.LastError is not null, token);
                Assert.Equal("ready", updates.Status().OwnDownload.State);
                updates.currentVersionProvider = () => version;
                Assert.Equal("idle", updates.Status().OwnDownload.State);
                Assert.False(updates.Status().UpdateAvailable);
            }
            updates.currentVersionProvider = () => version;
            var loaded = runtime.Configuration;
            runtime.ReplaceConfiguration(loaded with { Server = loaded.Server with { Audit = new AuditConfiguration(directory.Path) } });
            try
            {
                var auditEvent = new AuditEvent("update_asset_cached", "success") { TargetVersion = version, AssetName = status.AssetName };
                await Assert.ThrowsAsync<AuditUnavailableException>(() => audit.RecordAsync(auditEvent, token));
                await updates.TryAuditAsync(auditEvent, token);
            }
            finally { runtime.ReplaceConfiguration(loaded); }
            await transferHeartbeat.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pump);
        }
        finally
        {
            await agent.StopAsync(CancellationToken.None);
            await proxy.StopAsync(CancellationToken.None);
            await control.StopAsync(CancellationToken.None);
            await data.StopAsync(CancellationToken.None);
            await updates.StopAsync(CancellationToken.None);
            await audit.StopAsync(CancellationToken.None);
        }
    }

    private static ValueTask WriteAsync<T>(FrameWriter writer, FrameType frame, T message, CancellationToken token) =>
        writer.WriteAsync(new Frame(frame, JsonProtocolSerializer.Serialize(message)), token);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(20, token);
    }

    private static async Task<TcpClient> ConnectAsync(int port, CancellationToken token)
    {
        while (true)
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port, token);
                return client;
            }
            catch (SocketException)
            {
                client.Dispose();
                await Task.Delay(25, token);
            }
        }
    }

    private static (int Control, int Data, int Dashboard) AllocatePorts()
    {
        using var control = new TcpListener(IPAddress.Loopback, 0);
        using var data = new TcpListener(IPAddress.Loopback, 0);
        using var dashboard = new TcpListener(IPAddress.Loopback, 0);
        control.Start();
        data.Start();
        dashboard.Start();
        return (((IPEndPoint)control.LocalEndpoint).Port, ((IPEndPoint)data.LocalEndpoint).Port, ((IPEndPoint)dashboard.LocalEndpoint).Port);
    }
}
