using RelayLink.Protocol;
using RelayLink.Server.Runtime;

namespace RelayLink.Server;

internal static class UpdateEndpoints
{
    internal static void Map(WebApplication app, UpdateBackupTargets backup)
    {
        app.MapGet("/api/v1/updates/status", (UpdateCheckService updates) => Results.Ok(updates.Status()));
        var group = app.MapGroup("/api/v1/admin/updates");

        group.MapGet("/status", (HttpRequest request, AdminSessionService sessions, UpdateCheckService updates) =>
            sessions.TryAuthorize(request, requireCsrf: false, out var session)
                ? Results.Ok(updates.AdminStatus(session!.Id, backup))
                : Results.Unauthorized());

        group.MapPost("/check", async (HttpRequest request, AdminSessionService sessions, UpdateCheckService updates, CancellationToken cancellationToken) =>
        {
            if (!sessions.TryAuthorize(request, requireCsrf: true, out _)) return Results.Unauthorized();
            if (!updates.Enabled) return Results.Conflict(new { error = "update_disabled" });
            if (!updates.RequestCheck()) return Results.Json(new { error = "check_cooldown" }, statusCode: 429);
            await updates.TryAuditAsync(new AuditEvent("update_check_triggered", "accepted") { Actor = "administrator" }, cancellationToken);
            return Results.Accepted(value: new { accepted = true });
        });

        group.MapPost("/download", (DownloadRequest input, HttpRequest request, AdminSessionService sessions, UpdateCheckService updates) =>
        {
            if (!sessions.TryAuthorize(request, requireCsrf: true, out var session)) return Results.Unauthorized();
            if (input.Scope is not ("server" or "asset")) return Results.BadRequest(new { error = "invalid_scope" });
            try
            {
                var (jobId, cached) = updates.StartDownload(session!.Id, input.Version, input.AssetName, input.Scope == "server");
                return cached ? Results.Ok(new { jobId }) : Results.Accepted(value: new { jobId });
            }
            catch (UpdateFailure exception)
            {
                return exception.Code is "update_disabled" or "CapacityExceeded"
                    ? Results.Conflict(new { error = exception.Code })
                    : Results.BadRequest(new { error = exception.Code });
            }
        });

        group.MapDelete("/downloads/{jobId:guid}", (Guid jobId, HttpRequest request, AdminSessionService sessions, UpdateCheckService updates) =>
        {
            if (!sessions.TryAuthorize(request, requireCsrf: true, out var session)) return Results.Unauthorized();
            return updates.CancelDownload(session!.Id, jobId) ? Results.NoContent() : Results.NotFound();
        });

        group.MapGet("/files/{version}/{assetName}", async (string version, string assetName, HttpContext context, AdminSessionService sessions, UpdateCheckService updates) =>
        {
            if (!sessions.TryAuthorize(context.Request, requireCsrf: false, out _)) return Results.Unauthorized();
            if (!updates.Enabled) return Results.Conflict(new { error = "update_disabled" });
            try
            {
                var file = await updates.OpenFileAsync(version, assetName, context.RequestAborted);
                if (file is null) return Results.NotFound();
                context.Response.RegisterForDispose(file);
                return Results.File(file.Stream, "application/octet-stream", assetName);
            }
            catch (UpdateFileReadBusyException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        });
    }

    private sealed record DownloadRequest(string? Version, string? AssetName, string? Scope);
}
