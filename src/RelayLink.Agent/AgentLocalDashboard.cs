using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelayLink.Protocol;

namespace RelayLink.Agent;

public sealed class AgentStatus(AgentConfiguration configuration)
{
    private AgentStatusSnapshot current = new(configuration.ClientId, false, null, [], []);
    private readonly ConcurrentDictionary<Guid, (string MappingId, string Path)> activeMappingPaths = new();

    public AgentStatusSnapshot Snapshot
    {
        get
        {
            var snapshot = Volatile.Read(ref current);
            var byMapping = activeMappingPaths.Values.ToLookup(value => value.MappingId, value => value.Path, StringComparer.Ordinal);
            return snapshot with
            {
                OutboundMappings = snapshot.OutboundMappings.Select(mapping =>
                {
                    var paths = byMapping[mapping.MappingId];
                    return mapping with
                    {
                        ActivePaths = new AgentMappingPaths(paths.Count(path => path == PeerTransportPaths.DirectQuic),
                            paths.Count(path => path == PeerTransportPaths.DirectTcp), paths.Count(path => path == PeerTransportPaths.Relay))
                    };
                }).ToArray()
            };
        }
    }

    internal IDisposable ObserveMappingPath(Guid connectionId, string mappingId, string path)
    {
        activeMappingPaths.TryAdd(connectionId, (mappingId, path));
        return new MappingPathLease(activeMappingPaths, connectionId);
    }

    private sealed class MappingPathLease(ConcurrentDictionary<Guid, (string MappingId, string Path)> active, Guid id) : IDisposable
    {
        public void Dispose() => active.TryRemove(id, out _);
    }

    public void SetOnline(ClientConfigSnapshot configurationSnapshot, IReadOnlyList<PeerMappingAddress> addresses, IReadOnlyList<HttpChannelStatus>? httpStates = null,
        IReadOnlyDictionary<string, string>? httpMappingStates = null)
    {
        var byId = addresses.ToDictionary(address => address.MappingId, StringComparer.Ordinal);
        var channels = configurationSnapshot.Channels.Select(channel => new AgentChannelView(
            channel.ChannelId, channel.DisplayName, channel.Enabled, channel.AuthorizedClientsOnly,
            channel.EndToEndEncryptionEnabled, channel.TargetHost, channel.TargetPort)
            {
                TransportProtocol = channel.TransportProtocol, ApplicationProtocol = channel.ApplicationProtocol,
                PeerRoutingPolicy = channel.AuthorizedClientsOnly ? (channel.PeerRoutingPolicy ?? PeerRoutingPolicies.RelayOnly) : PeerRoutingPolicies.RelayOnly,
                HttpState = httpStates?.SingleOrDefault(state => state.ChannelId == channel.ChannelId)?.State,
                EntryScheme = channel.Http is null ? null : channel.AuthorizedClientsOnly ? channel.Http.PeerEntryScheme : channel.Http.PublicEntryScheme
            }).ToArray();
        var mappings = configurationSnapshot.OutboundMappings.Select(mapping => new AgentMappingView(
            mapping.MappingId, mapping.Enabled, mapping.TargetClientId, mapping.TargetChannelId,
            byId.TryGetValue(mapping.MappingId, out var address) ? $"127.0.0.1:{address.LocalPort}" : null)
            {
                TransportProtocol = mapping.TransportProtocol, ApplicationProtocol = mapping.ApplicationProtocol,
                PeerRoutingPolicy = mapping.PeerRoutingPolicy ?? PeerRoutingPolicies.RelayOnly,
                EndToEndEncryptionEnabled = mapping.EndToEndEncryptionEnabled ?? (mapping.ApplicationProtocol == "http" ? true : null),
                HttpState = mapping.ApplicationProtocol == "http" ?
                    httpMappingStates?.GetValueOrDefault(mapping.MappingId) is { } state && state != "ready" ? state : address is null ? "unavailable" : "ready" : null,
                AccessUrl = FormatAccessUrl(mapping, address)
            }).ToArray();
        Volatile.Write(ref current, new AgentStatusSnapshot(configuration.ClientId, true, DateTimeOffset.UtcNow, channels, mappings));
    }

    private static string? FormatAccessUrl(OutboundMappingSnapshot mapping, PeerMappingAddress? address)
    {
        if (mapping.Http is not { } http || address is null) return null;
        if (http.Scheme is not ("http" or "https")) return null;
        if (string.IsNullOrWhiteSpace(http.AuthorityHost) ||
            http.AuthorityHost.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            http.AuthorityHost.IndexOfAny(['/', '?', '#', '@', ':']) >= 0)
            return null;
        return $"{http.Scheme}://{http.AuthorityHost}:{address.LocalPort}";
    }

    public void SetOffline() => Volatile.Write(ref current, new AgentStatusSnapshot(configuration.ClientId, false, null, [], []));
}

public sealed record AgentStatusSnapshot(string ClientId, bool Online, DateTimeOffset? UpdatedAtUtc, IReadOnlyList<AgentChannelView> Channels, IReadOnlyList<AgentMappingView> OutboundMappings);
public sealed record AgentChannelView(string ChannelId, string DisplayName, bool Enabled, bool AuthorizedClientsOnly, bool EndToEndEncryptionEnabled, string TargetHost, int TargetPort)
{
    public string TransportProtocol { get; init; } = "tcp";
    public string ApplicationProtocol { get; init; } = "raw";
    public string PeerRoutingPolicy { get; init; } = PeerRoutingPolicies.RelayOnly;
    public string? HttpState { get; init; }
    public string? EntryScheme { get; init; }
}
public sealed record AgentMappingPaths(
    [property: JsonPropertyName("direct_quic")] int DirectQuic,
    [property: JsonPropertyName("direct_tcp")] int DirectTcp,
    int Relay);

public sealed record AgentMappingView(string MappingId, bool Enabled, string TargetClientId, string TargetChannelId, string? LocalAddress)
{
    public string TransportProtocol { get; init; } = "tcp";
    public string ApplicationProtocol { get; init; } = "raw";
    public string PeerRoutingPolicy { get; init; } = PeerRoutingPolicies.RelayOnly;
    public string? HttpState { get; init; }
    public string? AccessUrl { get; init; }
    public bool? EndToEndEncryptionEnabled { get; init; }
    public AgentMappingPaths? ActivePaths { get; init; }
}

public sealed class AgentLocalDashboard : BackgroundService
{
    private readonly int dashboardPort;
    private readonly Func<IReadOnlyList<AgentServerRuntimeSnapshot>> snapshots;
    private readonly AgentProcessRuntime? runtime;
    private readonly AgentUpdateCoordinator? updates;
    private readonly AgentLocalWriteSession writeSession;
    private readonly ILogger configurationAudit;
    private readonly ILoggerFactory? loggerFactory;
    private static readonly JsonSerializerOptions AdminJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private sealed record AgentUpdateDownloadRequest(string? ConfirmInsecureTransport);
    private string AdminCookie => $"relaylink-agent-local-write-{dashboardPort}";

    public AgentLocalDashboard(AgentConfiguration configuration, AgentStatus status)
    {
        writeSession = new AgentLocalWriteSession();
        configurationAudit = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        dashboardPort = configuration.DashboardPort;
        snapshots = () => [new AgentServerRuntimeSnapshot(configuration.ProfileId, configuration.ServerHost, configuration.UseTls, true, status.Snapshot)];
    }

    public AgentLocalDashboard(AgentProcessConfiguration configuration, AgentProcessRuntime runtime, AgentLocalWriteSession? writeSession = null, ILoggerFactory? loggerFactory = null,
        AgentUpdateCoordinator? updates = null)
    {
        this.updates = updates;
        dashboardPort = configuration.DashboardPort;
        snapshots = () => runtime.Snapshot;
        this.runtime = runtime;
        this.writeSession = writeSession ?? new AgentLocalWriteSession();
        this.loggerFactory = loggerFactory;
        configurationAudit = loggerFactory?.CreateLogger("RelayLink.Agent.LocalConfiguration") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (dashboardPort == 0) return;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        if (loggerFactory is not null) builder.Services.AddSingleton(loggerFactory);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, dashboardPort);
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
        });
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            var expectedOrigin = dashboardPort == 80 ? "http://127.0.0.1" : $"http://127.0.0.1:{dashboardPort}";
            var hostPort = context.Request.Host.Port ?? 80;
            if (context.Request.Host.Host != "127.0.0.1" || hostPort != dashboardPort)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var origin = context.Request.Headers.Origin.ToString();
            var requiresSameOrigin = !HttpMethods.IsGet(context.Request.Method) &&
                !HttpMethods.IsHead(context.Request.Method) &&
                !HttpMethods.IsOptions(context.Request.Method);
            if ((!string.IsNullOrEmpty(origin) && !string.Equals(origin, expectedOrigin, StringComparison.Ordinal)) ||
                (requiresSameOrigin && !string.Equals(origin, expectedOrigin, StringComparison.Ordinal)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next();
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();
        IResult Single(Func<AgentStatusSnapshot, object> response)
        {
            var groups = snapshots();
            return groups.Count == 1 ? Results.Ok(response(groups[0].Status)) : Results.Conflict(new { message = "Use the grouped Agent v2 API.", statusPath = "/api/v2/status" });
        }
        app.MapGet("/api/v1/status", () => Single(snapshot => snapshot));
        app.MapGet("/api/v1/channels", () =>
            Single(snapshot => new AgentChannelsResponse(snapshot.ClientId, snapshot.Online, snapshot.UpdatedAtUtc, snapshot.Channels)));
        app.MapGet("/api/v1/mappings", () =>
            Single(snapshot => new AgentMappingsResponse(snapshot.ClientId, snapshot.Online, snapshot.UpdatedAtUtc, snapshot.OutboundMappings)));
        app.MapGet("/api/v2/status", () => Results.Ok(new { update = updates?.Snapshot(includeLocalDetails: false), servers = snapshots().Select(group => new
        {
            group.ProfileId, group.ServerHost, group.UseTls, group.Enabled, group.Status.ClientId, group.Status.Online, group.Status.UpdatedAtUtc,
            group.PendingConnections, group.ActiveConnections, group.CapacityRejected,
            group.Status.Channels, mappings = group.Status.OutboundMappings
        }).ToArray() }));
        app.MapGet("/api/v2/channels", () => Results.Ok(new { servers = snapshots().Select(group => new
        {
            group.ProfileId, group.Enabled, group.Status.ClientId, group.Status.Online, group.Status.UpdatedAtUtc, group.Status.Channels
        }).ToArray() }));
        app.MapGet("/api/v2/mappings", () => Results.Ok(new { servers = snapshots().Select(group => new
        {
            group.ProfileId, group.Enabled, group.Status.ClientId, group.Status.Online, group.Status.UpdatedAtUtc, mappings = group.Status.OutboundMappings
        }).ToArray() }));
        // Kept for compatibility with builds that exposed the original unversioned aggregate endpoint.
        app.MapGet("/api/status", () => Single(snapshot => snapshot));
        if (updates is not null)
        {
            app.MapGet("/api/v2/updates/status", () => Results.Ok(updates.Snapshot()));
            app.MapGet("/api/v2/updates/files/{version}/{assetName}", async (string version, string assetName, HttpContext context) =>
            {
                try
                {
                    var file = await updates.OpenFileAsync(version, assetName, context.RequestAborted);
                    if (file is null) return Results.NotFound();
                    context.Response.RegisterForDispose(file);
                    return Results.File(file.Stream, "application/octet-stream", assetName);
                }
                catch (UpdateFileReadBusyException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            });
            app.MapPost("/api/v2/admin/updates/check", async (HttpContext context) =>
            {
                if (RequireWriteSession(context) is { } rejection) return rejection;
                if (!updates.Enabled) return Results.Conflict(new { error = "update_disabled" });
                return await updates.CheckAsync(context.RequestAborted) ? Results.Accepted(value: new { accepted = true }) : Results.Conflict(new { error = "no_update_source_or_cooldown" });
            });
            app.MapPost("/api/v2/admin/updates/download", async (HttpContext context) =>
            {
                if (RequireWriteSession(context) is { } rejection) return rejection;
                AgentUpdateDownloadRequest? input;
                try { input = await JsonSerializer.DeserializeAsync<AgentUpdateDownloadRequest>(context.Request.Body, AdminJsonOptions, context.RequestAborted); }
                catch (JsonException) { return Results.BadRequest(new { error = "invalid_download_request" }); }
                try { return Results.Accepted(value: new { jobId = updates.StartDownload(input?.ConfirmInsecureTransport) }); }
                catch (AgentUpdateException exception)
                {
                    return exception.Code == "insecure_transport_confirmation_required"
                        ? Results.BadRequest(new { error = exception.Code }) : Results.Conflict(new { error = exception.Code });
                }
            });
            app.MapDelete("/api/v2/admin/updates/download", async (HttpContext context) =>
            {
                if (RequireWriteSession(context) is { } rejection) return rejection;
                await updates.CancelAsync();
                return Results.NoContent();
            });
        }
        if (runtime is not null)
        {
            app.MapGet("/api/v2/admin/session", (HttpContext context) =>
            {
                var fetchSite = context.Request.Headers["Sec-Fetch-Site"].ToString();
                if (!string.IsNullOrEmpty(fetchSite) && !string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var fetchDest = context.Request.Headers["Sec-Fetch-Dest"].ToString();
                if (!string.IsNullOrEmpty(fetchDest) && !string.Equals(fetchDest, "empty", StringComparison.OrdinalIgnoreCase))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var cookie = context.Request.Cookies[AdminCookie];
                var session = writeSession.GetOrCreate(cookie);
                context.Response.Cookies.Append(AdminCookie, session.Token, new CookieOptions
                {
                    HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = false,
                    IsEssential = true, Path = "/api/v2/admin", Expires = session.ExpiresAtUtc
                });
                return Results.Ok(new
                {
                    csrfToken = session.CsrfToken,
                    version = runtime.ConfigurationVersion,
                    expiresAtUtc = session.ExpiresAtUtc
                });
            });
            app.MapDelete("/api/v2/admin/session", (HttpContext context) =>
            {
                var rejection = RequireWriteSession(context);
                if (rejection is not null) return rejection;
                writeSession.Remove(context.Request.Cookies[AdminCookie]);
                context.Response.Cookies.Delete(AdminCookie, new CookieOptions { Path = "/api/v2/admin" });
                return Results.NoContent();
            });
            app.MapPost("/api/v2/admin/servers", async (HttpContext context) =>
            {
                var rejection = RequireWriteSession(context);
                if (rejection is not null) return rejection;
                AgentAddProfileRequest? request;
                try { request = await JsonSerializer.DeserializeAsync<AgentAddProfileRequest>(context.Request.Body, AdminJsonOptions, context.RequestAborted); }
                catch (JsonException) { return Results.BadRequest(new { message = "Invalid server profile request." }); }
                if (request?.Server is null || string.IsNullOrWhiteSpace(request.Version)) return Results.BadRequest(new { message = "Invalid server profile request." });
                var insecure = RejectInsecureTransport(request.Server, request.ConfirmInsecureTransport);
                if (insecure is not null) return insecure;
                try
                {
                    var version = await runtime.AddAsync(request.Server, request.Version, request.ConfirmExistingState, context.RequestAborted);
                    AuditProfile("add", request.Server);
                    return Results.Ok(new { version, profileId = request.Server.ProfileId });
                }
                catch (AgentProfileMutationException exception) { return MutationError(exception); }
                catch (AgentConfigurationException) { return Results.BadRequest(new { message = "Invalid server profile or process limits." }); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ConfigurationSaveError(app.Logger, exception, request.Server.ProfileId); }
            });
            app.MapDelete("/api/v2/admin/servers/{profileId}", async (string profileId, HttpContext context) =>
            {
                var rejection = RequireWriteSession(context);
                if (rejection is not null) return rejection;
                AgentRemoveProfileRequest? request;
                try { request = await JsonSerializer.DeserializeAsync<AgentRemoveProfileRequest>(context.Request.Body, AdminJsonOptions, context.RequestAborted); }
                catch (JsonException) { return Results.BadRequest(new { message = "Invalid delete request." }); }
                if (string.IsNullOrWhiteSpace(request?.Version)) return Results.BadRequest(new { message = "Invalid delete request." });
                try
                {
                    var removed = runtime.Snapshot.SingleOrDefault(item => item.ProfileId == profileId);
                    var version = await runtime.RemoveAsync(profileId, request.Version, context.RequestAborted);
                    configurationAudit.LogInformation("Local Agent configuration {Action} for profile {ProfileId} on {ServerHost}:{ServerPort} useTls={UseTls} clientId={ClientId}.", "delete", profileId, removed?.ServerHost, removed?.ServerPort, removed?.UseTls, removed?.Status.ClientId);
                    return Results.Ok(new { version });
                }
                catch (AgentProfileMutationException exception) { return MutationError(exception); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ConfigurationSaveError(app.Logger, exception, profileId); }
            });
            app.MapPut("/api/v2/admin/servers/{profileId}", async (string profileId, HttpContext context) =>
            {
                var rejection = RequireWriteSession(context);
                if (rejection is not null) return rejection;
                AgentUpdateProfileRequest? request;
                try { request = await JsonSerializer.DeserializeAsync<AgentUpdateProfileRequest>(context.Request.Body, AdminJsonOptions, context.RequestAborted); }
                catch (JsonException) { return Results.BadRequest(new { message = "Invalid server profile request." }); }
                if (request?.Server is null || string.IsNullOrWhiteSpace(request.Version)) return Results.BadRequest(new { message = "Invalid server profile request." });
                var insecure = RejectInsecureTransport(request.Server, request.ConfirmInsecureTransport);
                if (insecure is not null) return insecure;
                try
                {
                    var version = await runtime.UpdateAsync(profileId, request.Server, request.Version, context.RequestAborted);
                    AuditProfile("update", request.Server);
                    return Results.Ok(new { version, profileId });
                }
                catch (AgentProfileMutationException exception) { return MutationError(exception); }
                catch (AgentConfigurationException) { return Results.BadRequest(new { message = "Invalid server profile or process limits." }); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ConfigurationSaveError(app.Logger, exception, profileId); }
            });
            app.MapPut("/api/v2/admin/servers/{profileId}/enabled", async (string profileId, HttpContext context) =>
            {
                var rejection = RequireWriteSession(context);
                if (rejection is not null) return rejection;
                AgentSetProfileEnabledRequest? request;
                try { request = await JsonSerializer.DeserializeAsync<AgentSetProfileEnabledRequest>(context.Request.Body, AdminJsonOptions, context.RequestAborted); }
                catch (JsonException) { return Results.BadRequest(new { message = "Invalid profile state request." }); }
                if (request?.Enabled is null || string.IsNullOrWhiteSpace(request.Version)) return Results.BadRequest(new { message = "Invalid profile state request." });
                try
                {
                    var changed = await runtime.SetEnabledAsync(profileId, request.Enabled.Value, request.Version, context.RequestAborted);
                    configurationAudit.LogInformation("Local Agent configuration {Action} for profile {ProfileId} on {ServerHost}:{ServerPort} useTls={UseTls} clientId={ClientId} enabled={Enabled}.", "set-enabled", changed.Profile.ProfileId, changed.Profile.ServerHost, changed.Profile.ServerPort, changed.Profile.UseTls, changed.Profile.ClientId, changed.Profile.Enabled);
                    return Results.Ok(new { version = changed.Version, profileId = changed.Profile.ProfileId, enabled = changed.Profile.Enabled });
                }
                catch (AgentProfileMutationException exception) { return MutationError(exception); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return ConfigurationSaveError(app.Logger, exception, profileId); }
            });
        }
        await app.RunAsync(stoppingToken);
    }

    private AgentWriteSession? Session(HttpContext context) => writeSession.Get(context.Request.Cookies[AdminCookie]);

    private static IResult ConfigurationSaveError(ILogger logger, Exception exception, string profileId)
    {
        logger.LogError(exception, "Unable to save Agent configuration for profile {profileId}.", profileId);
        return Results.Problem("Unable to save Agent configuration.", statusCode: 500);
    }

    private IResult? RequireWriteSession(HttpContext context)
    {
        var session = Session(context);
        if (session is null) return Results.Json(new { message = "Local management session is required." }, statusCode: StatusCodes.Status401Unauthorized);
        if (!writeSession.CheckCsrf(session, context.Request.Headers["X-RelayLink-CSRF"].ToString()))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Cookies.Append(AdminCookie, session.Token, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = false,
            IsEssential = true, Path = "/api/v2/admin", Expires = session.ExpiresAtUtc
        });
        return null;
    }

    private static IResult? RejectInsecureTransport(AgentServerProfile server, string? confirmation)
    {
        if (server.UseTls || string.Equals(confirmation, AgentLocalWritePolicy.InsecureTransportConfirmation, StringComparison.Ordinal))
            return null;
        return Results.BadRequest(new { message = "Connecting without TLS requires confirmInsecureTransport set to CONNECT_WITHOUT_TLS." });
    }

    private void AuditProfile(string action, AgentServerProfile server)
    {
        if (server.UseTls)
            configurationAudit.LogInformation("Local Agent configuration {Action} for profile {ProfileId} on {ServerHost}:{ServerPort} useTls={UseTls} clientId={ClientId}.", action, server.ProfileId, server.ServerHost, server.ServerPort, server.UseTls, server.ClientId);
        else
            configurationAudit.LogWarning("Local Agent configuration {Action} for profile {ProfileId} on {ServerHost}:{ServerPort} useTls={UseTls} clientId={ClientId}. Plaintext control exposes the client secret to that server.", action, server.ProfileId, server.ServerHost, server.ServerPort, server.UseTls, server.ClientId);
    }

    private static IResult MutationError(AgentProfileMutationException exception) => exception.Reason switch
    {
        AgentProfileMutationError.Missing => Results.NotFound(new { message = exception.Message }),
        _ => Results.Conflict(new { message = exception.Message })
    };

}

public sealed record AgentChannelsResponse(string ClientId, bool Online, DateTimeOffset? UpdatedAtUtc, IReadOnlyList<AgentChannelView> Channels);
public sealed record AgentMappingsResponse(string ClientId, bool Online, DateTimeOffset? UpdatedAtUtc, IReadOnlyList<AgentMappingView> Mappings);
public sealed record AgentAddProfileRequest(string Version, AgentServerProfile Server, bool ConfirmExistingState)
{
    public string? ConfirmInsecureTransport { get; init; }
}
public sealed record AgentRemoveProfileRequest(string Version);
public sealed record AgentUpdateProfileRequest(string Version, AgentServerProfile Server)
{
    public string? ConfirmInsecureTransport { get; init; }
}
public sealed record AgentSetProfileEnabledRequest(string Version, bool? Enabled);
