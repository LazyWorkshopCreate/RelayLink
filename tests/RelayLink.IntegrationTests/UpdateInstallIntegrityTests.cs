using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RelayLink.Agent;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Testing;
using Xunit;

namespace RelayLink.IntegrationTests;

public sealed class UpdateInstallIntegrityTests
{
    internal const string Version = "999.0.0";
    private const string Repository = UpdateAssets.DefaultRepository;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task A131_RealServerAndAgentDownloadWithoutChangingEitherInstallation()
    {
        var rid = RelayLinkPlatformInfo.Detect(agent: true).RuntimeId;
        var mode = OperatingSystem.IsWindows() ? "framework-dependent" : "self-contained";
        var asset = UpdateAssets.ForPlatform(Version, true, rid, mode, "standalone");
        if (asset is null) return;

        using var scratch = new TestDirectory(secureAncestry: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var payload = Encoding.UTF8.GetBytes("RelayLink offline integrity test package.");
        var hash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var requestedAssets = new List<string>();
        using var stub = new TcpListener(IPAddress.Loopback, 0);
        stub.Start();
        var upstream = ServeReleaseAsync(stub, payload, hash, requestedAssets, token);
        try
        {
            var serverInstall = CopyInstallation(scratch.Path, "server-bin");
            var agentInstall = CopyInstallation(scratch.Path, "agent-bin");
            var serverBefore = HashTree(serverInstall);
            var agentBefore = HashTree(agentInstall);
            var (controlPort, dataPort, serverDashboard, agentDashboard) = AllocatePorts();
            var serverData = Directory.CreateDirectory(Path.Combine(scratch.Path, "server-data")).FullName;
            var agentData = Directory.CreateDirectory(Path.Combine(scratch.Path, "agent-data")).FullName;
            var clientsPath = Directory.CreateDirectory(Path.Combine(serverData, "clients")).FullName;
            var serverConfig = Path.Combine(serverData, "server.json");
            var agentConfig = Path.Combine(agentData, "agent.json");
            var client = new ClientConfiguration(1, "integrity", "Offline integrity fixture", true,
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), 4, 2, []);
            await WriteJsonAsync(Path.Combine(clientsPath, "integrity.json"), client, token);
            await WriteJsonAsync(serverConfig, new ServerConfiguration(1,
                new("127.0.0.1", controlPort, false, "", "", 10, 2, 10) { DataPort = dataPort },
                new("127.0.0.1", serverDashboard, 5, new("admin", "offline-test", 60)), clientsPath,
                new(100, 30, 20, 25, 5, 30, 60), History: null)
            {
                Update = new() { Enabled = true, Channel = "stable", AgentTargetPolicy = "matchServer" }
            }, token);
            await WriteJsonAsync(agentConfig, new AgentProcessConfiguration
            {
                DashboardPort = agentDashboard,
                Update = new() { Enabled = true },
                Servers = [new() { ClientId = client.ClientId, Secret = client.Secret, ProfileId = "offline", ServerHost = "127.0.0.1",
                    ServerPort = controlPort, DataPort = dataPort, UseTls = false, Reconnect = new(1, 1, 2) }]
            }, token);

            var stubPort = ((IPEndPoint)stub.LocalEndpoint).Port;
            using var serverProcess = UpdateRunningHost.Start(serverInstall, "RelayLink.IntegrationTests.dll", serverConfig, stubPort);
            using var agentProcess = UpdateRunningHost.Start(agentInstall, "RelayLink.Agent.dll", agentConfig, stubPort);
            using var serverObserver = UpdateProcessChildren.For(serverProcess.Process);
            using var agentObserver = UpdateProcessChildren.For(agentProcess.Process);
            serverProcess.ReleaseStartup();
            agentProcess.ReleaseStartup();
            var serverPid = serverProcess.Process.Id;
            var agentPid = agentProcess.Process.Id;
            using var serverApi = OpenApi(serverDashboard);
            using var agentApi = OpenApi(agentDashboard);
            try
            {
                var serverStatus = await ReadWhenAsync(serverApi, "/api/v1/updates/status",
                    value => value.GetProperty("checkState").GetString() == "ready", token);
                Assert.Equal(Version, serverStatus.GetProperty("currentVersion").GetString());

                const string statusPath = "/api/v2/updates/status";
                var agentStatus = await ReadWhenAsync(agentApi, statusPath, value => value.GetProperty("updateAvailable").GetBoolean(), token);
                Assert.Equal(asset, agentStatus.GetProperty("targetAssetName").GetString());
                var serverChildren = serverObserver?.TotalProcesses();
                var agentChildren = agentObserver?.TotalProcesses();
                var session = await agentApi.GetFromJsonAsync<JsonElement>("/api/v2/admin/session", token);
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/admin/updates/download");
                request.Headers.TryAddWithoutValidation("Origin", agentApi.BaseAddress!.GetLeftPart(UriPartial.Authority));
                request.Headers.TryAddWithoutValidation("X-RelayLink-CSRF", session.GetProperty("csrfToken").GetString());
                request.Content = JsonContent.Create(new { confirmInsecureTransport = UpdateAssets.InsecureConfirmation });
                using var response = await agentApi.SendAsync(request, token);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                await ReadWhenAsync(agentApi, statusPath, value => value.GetProperty("download").GetProperty("state").GetString() == "ready", token);
                Assert.Equal(payload, await agentApi.GetByteArrayAsync($"/api/v2/updates/files/{Version}/{asset}", token));
                var onDisk = Directory.EnumerateFiles(Path.Combine(agentData, "updates"), asset, SearchOption.AllDirectories).Single();
                Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(onDisk, token))).ToLowerInvariant());
                lock (requestedAssets) Assert.Equal(asset, Assert.Single(requestedAssets));

                Assert.False(serverProcess.Process.HasExited);
                Assert.False(agentProcess.Process.HasExited);
                Assert.Equal(serverPid, serverProcess.Process.Id);
                Assert.Equal(agentPid, agentProcess.Process.Id);
                Assert.Equal(serverBefore, HashTree(serverInstall));
                Assert.Equal(agentBefore, HashTree(agentInstall));
                Assert.Equal(serverChildren, serverObserver?.TotalProcesses());
                Assert.Equal(agentChildren, agentObserver?.TotalProcesses());
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException("Real update process fixture expired. Server: " + serverProcess.ExitDetails() +
                    ", Agent: " + agentProcess.ExitDetails());
            }
        }
        finally
        {
            await deadline.CancelAsync();
            await upstream;
        }
    }

    private static async Task ServeReleaseAsync(TcpListener stub, byte[] payload, string hash, List<string> requested, CancellationToken token)
    {
        var assets = UpdateAssets.ForVersion(Version);
        var manifest = Encoding.UTF8.GetBytes(string.Concat(assets.Select(name => $"{hash}  {name}\n")));
        var files = assets.Select(name => (Name: name, Size: payload.Length)).Append((Name: "SHA256SUMS", Size: manifest.Length));
        var release = JsonSerializer.SerializeToUtf8Bytes(new
        {
            tag_name = "v" + Version, draft = false, prerelease = false,
            assets = files.Select(file => new
            {
                name = file.Name, size = file.Size,
                browser_download_url = $"https://github.com/{Repository}/releases/download/v{Version}/{file.Name}"
            })
        });
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var connection = await stub.AcceptTcpClientAsync(token);
                var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var line = await reader.ReadLineAsync(token);
                if (line is null) continue;
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                var address = line.Split(' ')[1];
                var filename = address[(address.LastIndexOf('/') + 1)..];
                byte[]? body;
                if (address == $"/repos/{Repository}/releases/latest" || address == $"/repos/{Repository}/releases/tags/v{Version}") body = release;
                else if (filename == "SHA256SUMS") body = manifest;
                else if (assets.Contains(filename))
                {
                    lock (requested) requested.Add(filename);
                    body = payload;
                }
                else body = null;
                var status = body is null ? "404 Not Found" : "200 OK";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {body?.Length ?? 0}\r\n\r\n"), token);
                if (body is not null) await stream.WriteAsync(body, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static HttpClient OpenApi(int port) => new(new HttpClientHandler { UseProxy = false })
    { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

    private static async Task<JsonElement> ReadWhenAsync(HttpClient api, string path, Func<JsonElement, bool> ready, CancellationToken token)
    {
        while (true)
        {
            try
            {
                var json = await api.GetFromJsonAsync<JsonElement>(path, token);
                if (ready(json)) return json;
            }
            catch (HttpRequestException) when (!token.IsCancellationRequested) { }
            await Task.Delay(50, token);
        }
    }

    private static Task WriteJsonAsync<T>(string path, T value, CancellationToken token) =>
        File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, JsonOptions), token);

    private static (int, int, int, int) AllocatePorts()
    {
        var reserved = Enumerable.Range(0, 4).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        try
        {
            foreach (var listener in reserved) listener.Start();
            var ports = reserved.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
            return (ports[0], ports[1], ports[2], ports[3]);
        }
        finally
        {
            foreach (var listener in reserved) listener.Stop();
        }
    }

    private static string CopyInstallation(string root, string name)
    {
        var installation = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(installation, Path.GetRelativePath(AppContext.BaseDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
        return installation;
    }

    private static string[] HashTree(string directory) => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(file =>
        {
            using var stream = File.OpenRead(file);
            return Path.GetRelativePath(directory, file) + ":" + Convert.ToHexString(SHA256.HashData(stream));
        }).ToArray();
}
