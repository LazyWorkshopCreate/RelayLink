using System.Net;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RelayLink.Agent;
using RelayLink.Protocol;
using RelayLink.Testing;
using RelayLink.Transport;
using Xunit;

namespace RelayLink.UnitTests;

public sealed class AgentUpdateTests
{
    private const string TargetVersion = "999.0.0";
    private const string Repository = "LazyWorkshopCreate/RelayLink";

    [Theory]
    [InlineData("valid")]
    [InlineData("corrupt")]
    [InlineData("stalled")]
    public async Task LocalWriteSessionDownloadsThroughRealControlAndDataConnections(string scenario)
    {
        var stalled = scenario == "stalled";
        using var tokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(stalled ? 80 : 25));
        var token = tokenSource.Token;
        using var scratch = new TestDirectory(secureAncestry: true);
        using var control = new TcpListener(IPAddress.Loopback, 0);
        using var data = new TcpListener(IPAddress.Loopback, 0);
        using var adminPortReservation = new TcpListener(IPAddress.Loopback, 0);
        control.Start();
        data.Start();
        adminPortReservation.Start();
        var dashboardPort = Port(adminPortReservation);
        adminPortReservation.Stop();
        var config = new AgentProcessConfiguration
        {
            DashboardPort = dashboardPort,
            Servers = [new AgentServerProfile
            {
                ProfileId = "fixture", ClientId = "fixture", ServerHost = "127.0.0.1", ServerPort = Port(control), DataPort = Port(data),
                UseTls = false, Secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), Reconnect = new(1, 1, 2)
            }]
        };
        var configPath = new AgentConfigurationPath(Path.Combine(scratch.Path, "agent.json"));
        await File.WriteAllTextAsync(configPath.Value, JsonSerializer.Serialize(config, new JsonSerializerOptions(JsonSerializerDefaults.Web)), token);
        var coordinator = new AgentUpdateCoordinator(config, configPath, NullLogger<AgentUpdateCoordinator>.Instance);
        var install = Path.Combine(scratch.Path, "install");
        UpdateFilePermissions.PrepareDirectory(install);
        await File.WriteAllBytesAsync(Path.Combine(install, "agent"), [1, 2], token);
        await File.WriteAllBytesAsync(Path.Combine(install, "support.dll"), [3, 4], token);
        coordinator.installationDirectory = install;
        var runtime = new AgentProcessRuntime(config, configPath, NullLoggerFactory.Instance, coordinator);
        using var dashboard = new AgentLocalDashboard(config, runtime, updates: coordinator);
        using var client = new HttpClient() { BaseAddress = new Uri($"http://127.0.0.1:{dashboardPort}") };
        var asset = UpdateAssets.ForPlatform(TargetVersion, true, coordinator.Platform.RuntimeId, coordinator.Platform.DeploymentMode, coordinator.Platform.InstallKind);
        Assert.NotNull(asset);
        var expected = new byte[] { 1, 2, 3, 4 };
        var received = scenario == "corrupt" ? new byte[] { 1, 2, 4, 4 } : expected;
        var sha = Convert.ToHexString(SHA256.HashData(expected)).ToLowerInvariant();
        var keepControl = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = ServeAsync(control, data, asset, sha, received, stalled, keepControl.Task, token);
        var currentPid = Environment.ProcessId;
        var installationSnapshot = await SnapshotFilesAsync(install, token);
        var processFiles = await SnapshotFilesAsync(AppContext.BaseDirectory, token);
        await coordinator.StartAsync(token);
        await runtime.StartAsync(token);
        await dashboard.StartAsync(token);
        try
        {
            await EventuallyAsync(() => coordinator.Snapshot().UpdateAvailable, token);
            var session = await GetSessionWithRetryAsync(client, token);
            var csrf = session.GetProperty("csrfToken").GetString();
            const string downloadUrl = "/api/v2/admin/updates/download";
            Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("/api/v2/admin/updates/check", csrf, "http://example.invalid", null));
            Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("/api/v2/admin/updates/check", null, client.BaseAddress!.GetLeftPart(UriPartial.Authority), null));
            Assert.Equal(HttpStatusCode.Accepted, await PostAsync("/api/v2/admin/updates/check", csrf, client.BaseAddress!.GetLeftPart(UriPartial.Authority), null));
            Assert.Equal(HttpStatusCode.BadRequest, await PostAsync(downloadUrl, csrf, client.BaseAddress!.GetLeftPart(UriPartial.Authority), new { }));
            var started = Stopwatch.GetTimestamp();
            Assert.Equal(HttpStatusCode.Accepted, await PostAsync(downloadUrl, csrf, client.BaseAddress!.GetLeftPart(UriPartial.Authority),
                new { confirmInsecureTransport = UpdateAssets.InsecureConfirmation }));
            await EventuallyAsync(() => coordinator.Snapshot().Download is { State: "ready" } or { LastError: not null }, token);
            using var file = await client.GetAsync($"/api/v2/updates/files/{TargetVersion}/{asset}", token);
            var snapshot = coordinator.Snapshot();
            if (scenario != "valid")
            {
                Assert.Equal(stalled ? "download_interrupted_or_timed_out" : "asset_hash_mismatch", snapshot.Download.LastError);
                if (stalled) Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(59));
                Assert.Equal("idle", snapshot.Download.State);
                Assert.Equal(HttpStatusCode.NotFound, file.StatusCode);
                Assert.Empty(snapshot.Commands);
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, file.StatusCode);
                Assert.Equal("attachment", file.Content.Headers.ContentDisposition?.DispositionType);
                Assert.Equal(expected, await file.Content.ReadAsByteArrayAsync(token));
                file.Dispose();
                Assert.Equal("ready", snapshot.Download.State);
                var command = Assert.Single(snapshot.Commands);
                Assert.NotEqual("人工升级指引", command.Title);
                Assert.Contains($"https://github.com/{Repository}/releases/tag/v{TargetVersion}", command.Command);
                Assert.Equal(sha, snapshot.Download.Sha256);
                using (var first = await OpenFileWhenReadyAsync(coordinator, TargetVersion, asset, token))
                using (var second = await OpenFileWhenReadyAsync(coordinator, TargetVersion, asset, token))
                {
                    Assert.NotNull(first);
                    Assert.NotNull(second);
                    await Assert.ThrowsAsync<UpdateFileReadBusyException>(() => coordinator.OpenFileAsync(TargetVersion, asset, token));
                }
                coordinator.currentVersionProvider = () => TargetVersion;
                Assert.False(coordinator.Snapshot().UpdateAvailable);
                Assert.Equal("idle", coordinator.Snapshot().Download.State);
                Assert.Empty(coordinator.Snapshot().Commands);
            }
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(scratch.Path, "updates"), "*.part", SearchOption.AllDirectories));
            Assert.Equal(currentPid, Environment.ProcessId);
            Assert.Equal(installationSnapshot, await SnapshotFilesAsync(install, token));
            Assert.Equal(processFiles, await SnapshotFilesAsync(AppContext.BaseDirectory, token));
            keepControl.SetResult();
            await server;
        }
        finally
        {
            await tokenSource.CancelAsync();
            await server.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            await dashboard.StopAsync(CancellationToken.None);
            await runtime.StopAsync(CancellationToken.None);
            await coordinator.StopAsync(CancellationToken.None);
        }

        async Task<HttpStatusCode> PostAsync(string path, string? csrf, string origin, object? body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.TryAddWithoutValidation("Origin", origin);
            if (csrf is not null) request.Headers.TryAddWithoutValidation("X-RelayLink-CSRF", csrf);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request, token);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task PrepareFailureBlocksDownloadUntilALocalCheckRecoversStorage()
    {
        using var fixture = new TestDirectory(secureAncestry: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var outgoing = new MemoryStream();
        var storage = Path.Combine(fixture.Path, "download");
        var config = new AgentProcessConfiguration { Update = new() { DownloadDirectory = storage } };
        var coordinator = new AgentUpdateCoordinator(config, new(Path.Combine(fixture.Path, "agent.json")), NullLogger<AgentUpdateCoordinator>.Instance);
        await File.WriteAllTextAsync(storage, "fixture", deadline.Token);
        await coordinator.StartAsync(deadline.Token);
        var connection = new AgentUpdateConnection(
            new("127.0.0.1", 7443, "fixture", "fixture", false, null, new(1, 1, 2)) { ProfileId = "fixture" },
            Guid.NewGuid(), new FrameWriter(outgoing), deadline.Token, TargetVersion, "enabled");
        coordinator.Connect(connection);
        var asset = UpdateAssets.ForPlatform(TargetVersion, true, coordinator.Platform.RuntimeId, coordinator.Platform.DeploymentMode, coordinator.Platform.InstallKind)!;
        var message = new UpdateStatusMessage(Repository, TargetVersion, "matchServer", "ready", TargetVersion,
            AssetName: asset, FileSize: 1, Sha256: new string('a', 64));
        coordinator.Receive(connection, new Frame(FrameType.UpdateStatusPush, JsonProtocolSerializer.Serialize(message)));
        Assert.Equal("update_directory_unavailable", coordinator.Snapshot().StorageError);
        Assert.False(coordinator.Snapshot().UpdateAvailable);
        Assert.Equal("update_directory_unavailable",
            Assert.Throws<AgentUpdateException>(() => coordinator.StartDownload(UpdateAssets.InsecureConfirmation)).Code);
        File.Delete(storage);
        Assert.True(await coordinator.CheckAsync(deadline.Token));
        Assert.True(Directory.Exists(storage));
        Assert.Null(coordinator.Snapshot().StorageError);
        Assert.True(coordinator.Snapshot().UpdateAvailable);
        await coordinator.StopAsync(deadline.Token);
    }

    private static async Task<string[]> SnapshotFilesAsync(string directory, CancellationToken cancellationToken)
    {
        var files = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            await using var stream = File.OpenRead(path);
            files.Add(Path.GetRelativePath(directory, path) + ":" + Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)));
        }
        return files.ToArray();
    }

    [Fact]
    public void PlaintextRepositoryMustMatchTheLocalConfig()
    {
        using var scratch = new TestDirectory(secureAncestry: true);
        using var wire = new MemoryStream();
        const string repository = "trusted/relay";
        var coordinator = new AgentUpdateCoordinator(new() { Update = new() { TrustedRepository = repository } },
            new(Path.Combine(scratch.Path, "agent.json")), NullLogger<AgentUpdateCoordinator>.Instance);
        var connection = Connection(wire, "plain", false, TargetVersion);
        coordinator.Connect(connection);
        Publish(coordinator, connection, "different/repository", TargetVersion, "matchServer");
        var view = coordinator.Snapshot();
        Assert.False(view.UpdateAvailable);
        Assert.Equal("untrusted_update_repository", view.SelectedSource?.AgentCheckState);
        Assert.Null(view.SelectedSource?.ReleaseUrl);
        Assert.Null(view.SelectedSource?.RecommendedVersion);
        Assert.Null(view.SelectedSource?.Sha256);
        Assert.Null(view.SelectedSource?.FileSize);
        Assert.Null(view.TargetAssetName);
        Assert.Equal("no_update_available", Assert.Throws<AgentUpdateException>(() => coordinator.StartDownload(UpdateAssets.InsecureConfirmation)).Code);
        Publish(coordinator, connection, "TRUSTED/RELAY", TargetVersion, "matchServer");
        view = coordinator.Snapshot();
        Assert.True(view.UpdateAvailable);
        Assert.Equal($"https://github.com/{repository}/releases/tag/v{TargetVersion}", view.SelectedSource?.ReleaseUrl);
    }

    [Fact]
    public void LatestSourcesCannotMaskSafeTlsCandidatesOrEscapeCompatibilityCeiling()
    {
        using var scratch = new TestDirectory(secureAncestry: true);
        using var wire = new MemoryStream();
        var coordinator = new AgentUpdateCoordinator(new(), new(Path.Combine(scratch.Path, "agent.json")), NullLogger<AgentUpdateCoordinator>.Instance);
        coordinator.currentVersionProvider = () => "1.0.0";
        var safe = Connection(wire, "safe", true, "2.0.0");
        var blocked = Connection(wire, "blocked", true, "3.0.0");
        coordinator.Connect(safe);
        coordinator.Connect(blocked);
        Publish(coordinator, safe, Repository, "2.0.0", "matchServer");
        Publish(coordinator, blocked, Repository, "4.0.0", "latest");
        Assert.Equal("safe", coordinator.Snapshot().SelectedSource?.ProfileId);
        Assert.True(coordinator.Snapshot().UpdateAvailable);

        var lagging = Connection(wire, "lagging", true, "1.5.0");
        coordinator.Connect(lagging);
        Publish(coordinator, lagging, Repository, "4.0.0", "latest");
        Assert.False(coordinator.Snapshot().UpdateAvailable);
        Assert.Contains("lagging", coordinator.Snapshot().LaggingProfileIds);

        coordinator.Disconnect(lagging);
        coordinator.Disconnect(safe);
        coordinator.Disconnect(blocked);
        var dev = Connection(wire, "dev", true, RelayLinkVersion.DevelopmentVersion);
        coordinator.Connect(dev);
        Publish(coordinator, dev, Repository, TargetVersion, "latest");
        Assert.True(coordinator.Snapshot().SelectedSource?.RequiresServerUpgradeFirst);
        Assert.False(coordinator.Snapshot().UpdateAvailable);
    }

    [Fact]
    public async Task CancellingPreparationWritesANegotiatedCancelToTheControlConnection()
    {
        using var scratch = new TestDirectory(secureAncestry: true);
        using var wire = new MemoryStream();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var coordinator = new AgentUpdateCoordinator(new(), new(Path.Combine(scratch.Path, "agent.json")), NullLogger<AgentUpdateCoordinator>.Instance);
        var connection = Connection(wire, "fixture", true, TargetVersion);
        coordinator.Connect(connection);
        Publish(coordinator, connection, Repository, TargetVersion, "matchServer");
        var job = coordinator.StartDownload(null);
        await EventuallyAsync(() => wire.Length > 0, deadline.Token);
        await coordinator.CancelAsync();
        wire.Position = 0;
        var reader = new FrameReader(wire);
        var request = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, deadline.Token);
        Assert.Equal(FrameType.UpdateDownloadRequest, request?.Type);
        var cancel = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, deadline.Token);
        Assert.Equal(FrameType.UpdateDownloadCancel, cancel?.Type);
        Assert.Equal(job, JsonProtocolSerializer.Deserialize<UpdateDownloadCancelMessage>(cancel!.Payload.Span).RequestId);
        Assert.Equal("idle", coordinator.Snapshot().Download.State);
    }

    private static AgentUpdateConnection Connection(Stream wire, string id, bool tls, string version)
    {
        var config = new AgentConfiguration("127.0.0.1", 7443, "fixture", "unused", tls, null, new(1, 1, 1)) { ProfileId = id };
        return new(config, Guid.NewGuid(), new FrameWriter(wire), CancellationToken.None, version, "enabled");
    }

    private static void Publish(AgentUpdateCoordinator coordinator, AgentUpdateConnection connection, string repository, string version, string policy)
    {
        var platform = coordinator.Platform;
        var asset = UpdateAssets.ForPlatform(version, true, platform.RuntimeId, platform.DeploymentMode, platform.InstallKind);
        coordinator.Receive(connection, Frame(FrameType.UpdateStatusPush, new UpdateStatusMessage(repository, connection.ServerVersion!, policy, "ready",
            RecommendedVersion: version, AssetName: asset, FileSize: 4, Sha256: new string('a', 64))));
    }

    [Fact]
    public void OversizedOfferCannotBecomeAnEligibleDownload()
    {
        using var scratch = new TestDirectory(secureAncestry: true);
        using var wire = new MemoryStream();
        var coordinator = new AgentUpdateCoordinator(new(), new AgentConfigurationPath(Path.Combine(scratch.Path, "agent.json")),
            NullLogger<AgentUpdateCoordinator>.Instance);
        var configuration = new AgentConfiguration("127.0.0.1", 7443, "fixture", "unused", true, null, new(1, 1, 1)) { ProfileId = "fixture" };
        var connection = new AgentUpdateConnection(configuration, Guid.NewGuid(), new FrameWriter(wire), CancellationToken.None, TargetVersion, "enabled");
        coordinator.Connect(connection);
        var platform = coordinator.Platform;
        var name = UpdateAssets.ForPlatform(TargetVersion, true, platform.RuntimeId, platform.DeploymentMode, platform.InstallKind);
        coordinator.Receive(connection, Frame(FrameType.UpdateStatusPush, new UpdateStatusMessage(Repository, TargetVersion, "matchServer", "ready",
            RecommendedVersion: TargetVersion, AssetName: name, FileSize: UpdateAssets.AgentSizeLimit + 1, Sha256: new string('a', 64))));
        Assert.False(coordinator.Snapshot().UpdateAvailable);
        Assert.Equal("no_update_available", Assert.Throws<AgentUpdateException>(() => coordinator.StartDownload(null)).Code);
    }

    [Fact]
    public void TlsSourcesCapRecommendationsAndLegacyTlsBlocksThem()
    {
        using var scratch = new TestDirectory(secureAncestry: true);
        using var wire = new MemoryStream();
        var path = new AgentConfigurationPath(Path.Combine(scratch.Path, "agent.json"));
        var coordinator = new AgentUpdateCoordinator(new(), path, NullLogger<AgentUpdateCoordinator>.Instance);
        var plain = Add("plain", false, "999.9.0");
        var east = Add("east", true, "999.2.0");
        var west = Add("west", true, "999.1.0");
        var snapshot = coordinator.Snapshot();
        Assert.Equal("west", snapshot.SelectedSource?.ProfileId);
        Assert.True(snapshot.UpdateAvailable);
        Assert.Equal(["west"], snapshot.LaggingProfileIds);
        Assert.False(snapshot.InsecureSourceOnly);

        var legacy = Add("legacy", true, null);
        Assert.True(coordinator.Snapshot().CrossServerCompatibilityWarning);
        Assert.Contains("legacy", coordinator.Snapshot().LaggingProfileIds);
        Assert.False(coordinator.Snapshot().UpdateAvailable);
        coordinator.Disconnect(legacy);
        coordinator.Disconnect(west);
        coordinator.Disconnect(east);
        Assert.Equal(plain.Configuration.ProfileId, coordinator.Snapshot().SelectedSource?.ProfileId);
        Assert.True(coordinator.Snapshot().InsecureSourceOnly);
        Assert.Equal("insecure_transport_confirmation_required", Assert.Throws<AgentUpdateException>(() => coordinator.StartDownload(null)).Code);

        AgentUpdateConnection Add(string id, bool tls, string? version)
        {
            var config = new AgentConfiguration("127.0.0.1", 7443, "fixture", "unused", tls, null, new(1, 1, 1)) { ProfileId = id };
            var connection = new AgentUpdateConnection(config, Guid.NewGuid(), new FrameWriter(wire), CancellationToken.None, version,
                version is null ? "server_unsupported" : "enabled");
            coordinator.Connect(connection);
            if (version is not null)
            {
                var platform = coordinator.Platform;
                var name = UpdateAssets.ForPlatform(version, true, platform.RuntimeId, platform.DeploymentMode, platform.InstallKind);
                coordinator.Receive(connection, Frame(FrameType.UpdateStatusPush, new UpdateStatusMessage(Repository, version, "matchServer", "ready",
                    RecommendedVersion: version, AssetName: name, FileSize: 4, Sha256: new string('a', 64))));
            }
            return connection;
        }
    }

    private static async Task ServeAsync(TcpListener control, TcpListener data, string asset, string sha, byte[] received, bool stalled, Task keepControl, CancellationToken token)
    {
        using var connection = await control.AcceptTcpClientAsync(token);
        var wire = connection.GetStream();
        var reader = new FrameReader(wire);
        var writer = new FrameWriter(wire);
        var register = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token);
        Assert.Equal(FrameType.Register, register?.Type);
        Assert.True(JsonProtocolSerializer.Deserialize<RegisterMessage>(register!.Payload.Span).UpdateCapability);
        var id = Guid.NewGuid();
        var config = new ClientConfigSnapshot("fixture", "Fixture", 1, 1, []);
        var configVersion = ConfigurationSnapshotHasher.Compute(config);
        await writer.WriteAsync(Frame(FrameType.RegisterAccepted, new RegisterAcceptedMessage(id, configVersion, config, 5, 90)
        { UpdateCapability = true, UpdateServiceState = "enabled", ServerVersion = TargetVersion }), token);
        Assert.Equal(FrameType.ConfigAck, (await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token))?.Type);
        await writer.WriteAsync(Frame(FrameType.Ready, new ReadyMessage(id)), token);
        var status = new UpdateStatusMessage(Repository, TargetVersion, "matchServer", "ready", RecommendedVersion: TargetVersion,
            AssetName: asset, FileSize: received.Length, Sha256: sha);
        await writer.WriteAsync(Frame(FrameType.UpdateStatusPush, status), token);
        Assert.Equal(FrameType.HttpStatus, (await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token))?.Type);
        var check = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token);
        Assert.Equal(FrameType.UpdateCheckRequest, check?.Type);
        var checkId = JsonProtocolSerializer.Deserialize<UpdateCheckRequestMessage>(check!.Payload.Span).RequestId;
        await writer.WriteAsync(Frame(FrameType.UpdateCheckResponse, new UpdateCheckResponseMessage(checkId, status)), token);
        var request = await reader.ReadAsync(ProtocolConstants.MaxControlPayloadLength, token);
        Assert.Equal(FrameType.UpdateDownloadRequest, request?.Type);
        var download = JsonProtocolSerializer.Deserialize<UpdateDownloadRequestMessage>(request!.Payload.Span);
        Assert.Equal(sha, download.ExpectedSha256);
        await writer.WriteAsync(Frame(FrameType.UpdateDownloadPreparing, new UpdateDownloadPreparingMessage(download.RequestId)), token);
        var downloadToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await writer.WriteAsync(Frame(FrameType.UpdateDownloadGranted, new UpdateDownloadGrantedMessage(download.RequestId, downloadToken, TargetVersion,
            asset, received.Length, sha, DateTimeOffset.UtcNow.AddSeconds(30))), token);
        using var dataConnection = await data.AcceptTcpClientAsync(token);
        var dataWire = dataConnection.GetStream();
        var bind = await new FrameReader(dataWire).ReadAsync(ProtocolConstants.MaxInitialPayloadLength, token);
        Assert.Equal(FrameType.BindUpdateDownload, bind?.Type);
        var binding = JsonProtocolSerializer.Deserialize<BindUpdateDownloadMessage>(bind!.Payload.Span);
        Assert.Equal(id, binding.SessionId);
        Assert.Equal(download.RequestId, binding.RequestId);
        Assert.Equal(downloadToken, binding.DownloadToken);
        await new FrameWriter(dataWire).WriteAsync(Frame(FrameType.UpdateDownloadAccepted, new UpdateDownloadAcceptedMessage(download.RequestId, received.Length)), token);
        if (!stalled)
        {
            await dataWire.WriteAsync(received, token);
            dataConnection.Client.Shutdown(SocketShutdown.Send);
        }
        // Keep control alive after EOF and during a data-only stall.
        await keepControl.WaitAsync(token);
    }

    private static async Task<JsonElement> GetSessionWithRetryAsync(HttpClient client, CancellationToken token)
    {
        while (true)
        {
            try { return await client.GetFromJsonAsync<JsonElement>("/api/v2/admin/session", token); }
            catch (HttpRequestException) when (!token.IsCancellationRequested) { await Task.Delay(50, token); }
        }
    }

    private static async Task<UpdateFileRead?> OpenFileWhenReadyAsync(
        AgentUpdateCoordinator coordinator,
        string version,
        string assetName,
        CancellationToken token)
    {
        while (true)
        {
            try { return await coordinator.OpenFileAsync(version, assetName, token); }
            catch (UpdateFileReadBusyException) when (!token.IsCancellationRequested) { await Task.Delay(25, token); }
        }
    }

    private static Frame Frame<T>(FrameType type, T message) => new(type, JsonProtocolSerializer.Serialize(message));
    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;
    private static async Task EventuallyAsync(Func<bool> done, CancellationToken token)
    {
        while (!done()) await Task.Delay(25, token);
    }
}
