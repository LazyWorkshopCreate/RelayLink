using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;

namespace RelayLink.Server.Runtime;

internal sealed record ReleaseAsset(string Name, long Size, Uri Uri, string Sha256);
internal sealed record UpdateRelease(string Version, string Url, DateTimeOffset? PublishedAtUtc,
    IReadOnlyDictionary<string, ReleaseAsset> Assets, string ChecksumManifest);
internal sealed record ReleaseSelection(UpdateRelease? Latest, UpdateRelease? AgentTarget, string AgentCheckState);

internal sealed class UpdateFailure(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed partial class GitHubReleaseClient : IDisposable
{
    private readonly HttpClient http;
    private readonly UpdateConfiguration settings;
    private readonly Dictionary<string, (EntityTagHeaderValue? Etag, object Result)> metadata = new(StringComparer.Ordinal);
    private readonly object rateGate = new();
    private DateTimeOffset resetAt;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int ManifestLimit = 1024 * 1024;

    public GitHubReleaseClient(UpdateConfiguration settings) : this(settings,
        new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(20), UseCookies = false }) { }

    internal GitHubReleaseClient(UpdateConfiguration settings, HttpMessageHandler handler)
    {
        this.settings = settings;
        http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RelayLink-Server/" + (RelayLinkSemVer.Parse(RelayLinkVersion.CurrentSemVer)?.Version ?? "unknown"));
    }

    internal DateTimeOffset? RateLimitReset
    {
        get { lock (rateGate) return resetAt > DateTimeOffset.UtcNow ? resetAt : null; }
    }

    internal async Task<ReleaseSelection> CheckAsync(string current, CancellationToken cancellationToken)
    {
        var version = RelayLinkSemVer.Parse(current);
        var stable = settings.Channel == "stable" || settings.Channel == "auto" && version is { IsPrerelease: false };
        var releases = new List<Release>();
        if (stable)
        {
            try
            {
                var latest = await GetMetadataAsync<Release>("releases/latest", "no_stable_release", cancellationToken);
                if (!latest.Prerelease && RelayLinkSemVer.Parse(latest.Tag_Name) is { IsPrerelease: false }) releases.Add(latest);
            }
            catch (UpdateFailure exception) when (exception.Code == "no_stable_release")
            {
                await GetMetadataAsync<Release[]>("releases?per_page=1", "repository_not_found_or_private", cancellationToken);
            }
        }
        else
        {
            for (var page = 1; page <= 5; page++)
            {
                var batch = await GetMetadataAsync<Release[]>($"releases?per_page=30&page={page}", "repository_not_found_or_private", cancellationToken);
                releases.AddRange(batch.Take(30).Where(release => release is not null));
                if (batch.Length < 30) break;
            }
        }

        var latestRelease = releases.Where(release => !release.Draft)
            .Select(release => (Release: release, Version: RelayLinkSemVer.Parse(release.Tag_Name)))
            .Where(item => item.Version is not null && item.Version.Version != RelayLinkVersion.DevelopmentVersion)
            .OrderByDescending(item => item.Version)
            .Select(item => item.Release).FirstOrDefault();

        var latestResult = latestRelease is null ? null : await MaterializeAsync(latestRelease, cancellationToken);
        if (settings.AgentTargetPolicy == "latest") return new(latestResult, latestResult, "ready");
        if (current == RelayLinkVersion.DevelopmentVersion) return new(latestResult, null, "server_dev_build_unmatched");
        if (version is null) return new(latestResult, null, "server_release_missing");
        if (latestResult?.Version == current) return new(latestResult, latestResult, "ready");

        var target = releases.FirstOrDefault(release => !release.Draft && RelayLinkSemVer.Parse(release.Tag_Name)?.Version == current);
        if (target is null)
        {
            try { target = await GetMetadataAsync<Release>("releases/tags/v" + Uri.EscapeDataString(current), "server_release_missing", cancellationToken); }
            catch (UpdateFailure exception) when (exception.Code == "server_release_missing") { return new(latestResult, null, exception.Code); }
        }
        if (target.Draft || RelayLinkSemVer.Parse(target.Tag_Name)?.Version != current)
            return new(latestResult, null, "server_release_missing");
        return new(latestResult, await MaterializeAsync(target, cancellationToken), "ready");
    }

    private async Task<T> GetMetadataAsync<T>(string path, string notFoundCode, CancellationToken cancellationToken) where T : class
    {
        var endpoint = new Uri($"https://api.github.com/repos/{settings.Repository}/{path}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        metadata.TryGetValue(path, out var cached);
        using var response = await RequestAsync(endpoint, true, cached.Etag, notFoundCode, deadline.Token);
        if (response.StatusCode == HttpStatusCode.NotModified && cached.Result is T previous) return previous;
        var bytes = await ReadBoundedAsync(response, 4 * ManifestLimit, deadline.Token);
        var result = JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new UpdateFailure("invalid_release");
        metadata[path] = (response.Headers.ETag, result);
        return result;
    }

    private async Task<UpdateRelease> MaterializeAsync(Release release, CancellationToken cancellationToken)
    {
        var version = RelayLinkSemVer.Parse(release.Tag_Name)?.Version ?? throw new UpdateFailure("invalid_release");
        if (release.Tag_Name != "v" + version)
            throw new UpdateFailure("invalid_release");

        var names = UpdateAssets.ForVersion(version);
        var browserBase = $"https://github.com/{settings.Repository}/releases/download/{release.Tag_Name}/";
        var allowed = new Dictionary<string, Asset>(StringComparer.Ordinal);
        foreach (var asset in release.Assets ?? [])
        {
            if (asset is null || asset.Name != "SHA256SUMS" && !names.Contains(asset.Name)) continue;
            if (asset.Browser_Download_Url != browserBase + asset.Name || !allowed.TryAdd(asset.Name, asset))
                throw new UpdateFailure("invalid_release");
        }

        var assets = new Dictionary<string, ReleaseAsset>(StringComparer.Ordinal);
        if (!allowed.TryGetValue("SHA256SUMS", out var manifest) || manifest.Size is < 1 or > ManifestLimit)
            throw new UpdateFailure("invalid_manifest");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await RequestAsync(new Uri(manifest.Browser_Download_Url), false, null, "invalid_manifest", deadline.Token);
        var bytes = await ReadBoundedAsync(response, ManifestLimit, deadline.Token);
        if (bytes.LongLength != manifest.Size) throw new UpdateFailure("invalid_manifest");
        var checksums = ParseManifest(Encoding.UTF8.GetString(bytes), names);
        foreach (var name in names)
        {
            if (allowed.TryGetValue(name, out var asset) && asset.Size > 0 && asset.Size <= (long)settings.MaxAssetSizeMiB * ManifestLimit)
                assets.Add(name, new ReleaseAsset(name, asset.Size, new Uri(asset.Browser_Download_Url), checksums[name]));
        }
        var canonical = string.Concat(names.Select(name => $"{checksums[name]}  {name}\n"));
        return new UpdateRelease(version, $"https://github.com/{settings.Repository}/releases/tag/{release.Tag_Name}", release.Published_At, assets, canonical);
    }

    internal static IReadOnlyDictionary<string, string> ParseManifest(string text, IReadOnlyList<string> names)
    {
        using var lines = new StringReader(text);
        var checksums = new Dictionary<string, string>(StringComparer.Ordinal);
        while (lines.ReadLine() is { } line)
        {
            var match = ChecksumPattern().Match(line);
            if (!match.Success || !names.Contains(match.Groups[2].Value) ||
                !checksums.TryAdd(match.Groups[2].Value, match.Groups[1].Value.ToLowerInvariant()))
                throw new UpdateFailure("invalid_manifest");
        }
        if (checksums.Count != names.Count) throw new UpdateFailure("invalid_manifest");
        return checksums;
    }

    internal async Task<HttpResponseMessage> DownloadAsync(ReleaseAsset asset, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        return await RequestAsync(asset.Uri, false, null, "asset_not_found", deadline.Token);
    }

    private async Task<HttpResponseMessage> RequestAsync(Uri uri, bool json, EntityTagHeaderValue? etag, string notFoundCode, CancellationToken cancellationToken)
    {
        for (var hop = 0; hop <= 5; hop++)
        {
            if (RateLimitReset is not null) throw new UpdateFailure("rate_limited");
            if (!IsAllowed(uri)) throw new UpdateFailure("untrusted_release_url");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (json && hop == 0)
            {
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                if (etag is not null) request.Headers.IfNoneMatch.Add(etag);
            }

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            UpdateRateLimit(response);
            if (response.IsSuccessStatusCode || json && response.StatusCode == HttpStatusCode.NotModified && etag is not null)
                return response;
            using (response)
            {
                if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod or
                    HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect && response.Headers.Location is { } location)
                {
                    uri = new Uri(uri, location);
                    continue;
                }
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    throw new UpdateFailure("rate_limited");
                if (response.StatusCode == HttpStatusCode.NotFound) throw new UpdateFailure(notFoundCode);
                throw new UpdateFailure("upstream_error");
            }
        }
        throw new UpdateFailure("untrusted_release_url");
    }

    internal static bool IsAllowed(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Host is "api.github.com" or "github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com";

    private void UpdateRateLimit(HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) &&
            (!response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) || !remaining.Contains("0"))) return;

        var now = DateTimeOffset.UtcNow;
        var retryAfter = response.Headers.RetryAfter;
        var until = retryAfter?.Date ?? (retryAfter?.Delta is { } delay ? now + delay : now.AddMinutes(1));
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var reset) &&
            long.TryParse(reset.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
            seconds is >= 0 and <= 253402300799)
        {
            var reported = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (reported > until) until = reported;
        }
        if (until <= now) until = now.AddMinutes(1);
        lock (rateGate)
            if (until > resetAt) resetAt = until;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int limit, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > limit) throw new UpdateFailure("upstream_response_too_large");
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var result = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (result.Length + read > limit) throw new UpdateFailure("upstream_response_too_large");
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    public void Dispose() => http.Dispose();

    private sealed record Release(string Tag_Name, bool Draft, bool Prerelease, DateTimeOffset? Published_At, Asset[] Assets);
    private sealed record Asset(string Name, long Size, string Browser_Download_Url);

    [GeneratedRegex(@"\A([A-Fa-f0-9]{64}) [ *]([A-Za-z0-9.-]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChecksumPattern();
}
