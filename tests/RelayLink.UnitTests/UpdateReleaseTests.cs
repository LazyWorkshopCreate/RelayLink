using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Server.Runtime;
using RelayLink.Testing;
using Xunit;

namespace RelayLink.UnitTests;

public sealed class UpdateReleaseTests
{
    private const string Repo = "LazyWorkshopCreate/RelayLink";

    [Fact]
    public async Task AutoSelectsHighestPrereleaseAndReusesConditionalMetadata()
    {
        var metadataRequests = 0;
        var manifestRequests = 0;
        using var github = new GitHubReleaseClient(new(), new UpdateHttpStub((request, _) =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                Assert.Equal("application/vnd.github+json", Assert.Single(request.Headers.Accept).MediaType);
                Assert.Contains("/releases?per_page=30&page=1", request.RequestUri.PathAndQuery);
                if (Interlocked.Increment(ref metadataRequests) == 2)
                {
                    Assert.Equal("\"fixture\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                }
                var response = Json(new[] { Release("0.1.0-rc.9", [9]), Release("0.1.0-rc.10", [10]) });
                response.Headers.ETag = new EntityTagHeaderValue("\"fixture\"");
                return Task.FromResult(response);
            }
            Assert.Empty(request.Headers.Accept);
            Interlocked.Increment(ref manifestRequests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(request.RequestUri.AbsolutePath.Contains("rc.10/") ? Manifest("0.1.0-rc.10", [10]) : Manifest("0.1.0-rc.9", [9]))
            });
        }));

        for (var pass = 0; pass < 2; pass++)
        {
            var result = await github.CheckAsync("0.1.0-rc.9", TestContextToken);
            Assert.Equal("0.1.0-rc.10", result.Latest?.Version);
            Assert.Equal("0.1.0-rc.9", result.AgentTarget?.Version);
            Assert.Equal(9, result.Latest?.Assets.Count);
        }
        Assert.Equal(2, metadataRequests);
        Assert.Equal(4, manifestRequests);
    }

    [Fact]
    public async Task Match_server_isolates_a_missing_newer_manifest()
    {
        const string current = "1.0.0";
        using var github = new GitHubReleaseClient(new() { AgentTargetPolicy = "matchServer" }, new UpdateHttpStub((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases/latest")) return Task.FromResult(Json(Release("1.1.0", [2])));
            if (path.EndsWith("/tags/v" + current)) return Task.FromResult(Json(Release(current, [1])));
            if (path.Contains("/v1.1.0/")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Manifest(current, [1])) });
        }));
        var result = await github.CheckAsync(current, TestContextToken);
        Assert.Null(result.Latest);
        Assert.Equal(current, result.AgentTarget?.Version);
        Assert.Equal("ready", result.AgentCheckState);
    }

    [Fact]
    public async Task Match_server_keeps_agent_alignment_when_latest_metadata_fails()
    {
        const string current = "1.0.0";
        using var github = new GitHubReleaseClient(new() { AgentTargetPolicy = "matchServer" }, new UpdateHttpStub((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases/latest"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (path.EndsWith("/tags/v" + current)) return Task.FromResult(Json(Release(current, [1])));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Manifest(current, [1])) });
        }));
        var result = await github.CheckAsync(current, TestContextToken);
        Assert.Null(result.Latest);
        Assert.Equal("upstream_error", result.LatestError);
        Assert.Equal("ready", result.AgentCheckState);
        Assert.Equal(current, result.AgentTarget?.Version);
    }

    [Fact]
    public async Task Match_server_reports_latest_when_alignment_asset_and_digest_are_both_missing()
    {
        const string current = "1.0.0";
        var incomplete = Encoding.UTF8.GetBytes(string.Join("\n", Encoding.UTF8.GetString(Manifest(current, [1])).Split('\n').Skip(1)));
        using var github = new GitHubReleaseClient(new() { AgentTargetPolicy = "matchServer" }, new UpdateHttpStub((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases/latest")) return Task.FromResult(Json(Release("1.1.0", [2])));
            if (path.EndsWith("/tags/v" + current))
                return Task.FromResult(Json(new
                {
                    tag_name = "v" + current, draft = false, prerelease = false,
                    assets = UpdateAssets.ForVersion(current).Skip(1).Append("SHA256SUMS").Select(name => new
                    {
                        name, size = name == "SHA256SUMS" ? incomplete.Length : 1,
                        browser_download_url = $"https://github.com/{Repo}/releases/download/v{current}/{name}"
                    })
                }));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(path.Contains("/v1.0.0/") ? incomplete : Manifest("1.1.0", [2]))
            });
        }));
        var result = await github.CheckAsync(current, TestContextToken);
        Assert.Equal("1.1.0", result.Latest?.Version);
        Assert.Null(result.LatestError);
        Assert.Null(result.AgentTarget);
        Assert.Equal("invalid_manifest", result.AgentCheckState);
    }

    [Fact]
    public async Task StableNotFoundIsSeparatedFromMissingServerTag()
    {
        using var github = new GitHubReleaseClient(new(), new UpdateHttpStub((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases/latest")) return Task.FromResult(Json(Release("1.1.0", [1])));
            if (path.EndsWith("/tags/v1.0.0")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Assert.EndsWith("/SHA256SUMS", path);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Manifest("1.1.0", [1])) });
        }));
        var result = await github.CheckAsync("1.0.0", TestContextToken);
        Assert.Equal("1.1.0", result.Latest?.Version);
        Assert.Null(result.AgentTarget);
        Assert.Equal("server_release_missing", result.AgentCheckState);

        using var missing = new GitHubReleaseClient(new(), new UpdateHttpStub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        Assert.Equal("repository_not_found_or_private", (await Assert.ThrowsAsync<UpdateFailure>(() => missing.CheckAsync("1.0.0", TestContextToken))).Code);
    }

    [Fact]
    public async Task StableChannelStillMatchesThePrereleaseServerOnAReachableRepository()
    {
        const string current = "1.0.0-rc.1";
        var settings = new UpdateConfiguration { Channel = "stable" };
        var requests = new List<string>();
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            requests.Add(path);
            if (path.EndsWith("/releases/latest")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path.EndsWith("/releases?per_page=1")) return Task.FromResult(Json(new[] { Release(current, [1]) }));
            if (path.EndsWith("/tags/v" + current)) return Task.FromResult(Json(Release(current, [1])));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Manifest(current, [1])) });
        }));
        var result = await github.CheckAsync(current, TestContextToken);
        Assert.Null(result.Latest);
        Assert.Equal(current, result.AgentTarget?.Version);
        Assert.Equal("ready", result.AgentCheckState);
        Assert.Equal(4, requests.Count);
    }

    [Fact]
    public async Task FailedNewVersionDoesNotEvictTheOnlyCommittedVersionWhenSpaceIsAvailable()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration { MaxRetainedReleases = 1, MaxCacheSizeMiB = 128 }.Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) })));
        var cache = new UpdateCacheStore(settings, github);
        var old = Asset("1.0.0", [1]);
        var broken = Asset("2.0.0", [2]);
        var oldKey = cache.Key("1.0.0", old);
        var brokenKey = cache.Key("2.0.0", broken);
        Assert.True(await cache.EnsureAsync(oldKey, old, TestContextToken));
        Assert.Equal("asset_hash_mismatch", (await Assert.ThrowsAsync<UpdateFailure>(
            () => cache.EnsureAsync(brokenKey, broken, TestContextToken))).Code);
        Assert.Null(cache.ReadyPath(brokenKey));
        using var file = cache.TryOpen(oldKey);
        Assert.NotNull(file);
        Assert.Equal(1, file.Stream.ReadByte());
    }

    [Fact]
    public async Task ADelayedInvalidationCannotForgetARepairedGenerationOfTheSameAsset()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration().Resolve(directory.Path);
        var requests = 0;
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });
        }));
        var cache = new UpdateCacheStore(settings, github);
        var asset = Asset("1.0.0", [1]);
        var key = cache.Key("1.0.0", asset);
        await cache.EnsureAsync(key, asset, TestContextToken);
        var tampered = Path.Combine(directory.Path, "tampered.bin");
        await File.WriteAllBytesAsync(tampered, [2], TestContextToken);
        File.Move(tampered, cache.ReadyPath(key)!, overwrite: true);
        using var original = cache.TryOpen(key);
        using var delayed = cache.TryOpen(key);
        Assert.NotNull(original);
        Assert.NotNull(delayed);
        Assert.Equal(2, delayed.Stream.ReadByte());
        Assert.Equal(original.Generation, delayed.Generation);
        cache.Forget(key, original.Generation);
        await cache.EnsureAsync(key, asset, TestContextToken);
        using var repaired = cache.TryOpen(key);
        Assert.NotNull(repaired);
        Assert.True(repaired.Generation > delayed.Generation);
        cache.Forget(key, delayed.Generation);
        Assert.NotNull(cache.ReadyPath(key));
        Assert.Equal(1, repaired.Stream.ReadByte());
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task SharedLimiterServesBothQueuesInArrivalOrderAndReleasesCancelledHead()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        var clock = new TestBucketClock();
        var delays = System.Threading.Channels.Channel.CreateUnbounded<(TimeSpan Duration, TaskCompletionSource Signal)>();
        var limiter = new TokenBucketRateLimiter(200, 20, clock, (duration, cancellation) =>
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(delays.Writer.TryWrite((duration, signal)));
            return signal.Task.WaitAsync(cancellation);
        });
        await limiter.WaitAsync(20, token);

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var abandoned = limiter.WaitAsync(20, cancelled.Token).AsTask();
        _ = await delays.Reader.ReadAsync(token); // The queue head is blocked on the clock.
        var first = limiter.WaitAsync(20, token).AsTask();
        var second = limiter.WaitAsync(20, token).AsTask();
        var third = limiter.WaitAsync(20, token).AsTask();
        Assert.False(delays.Reader.TryRead(out _)); // No follower may replenish while the head owns the turn.
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        var order = new[] { first, second, third };
        for (var i = 0; i < order.Length; i++)
        {
            var next = await delays.Reader.ReadAsync(token);
            Assert.All(order.Skip(i), task => Assert.False(task.IsCompleted));
            clock.Advance(next.Duration);
            next.Signal.SetResult();
            await order[i].WaitAsync(token);
        }
    }

    [Fact]
    public async Task FailedThirdVersionCannotDisplaceEitherOfTwoCommittedVersions()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration { MaxRetainedReleases = 2 }.Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) })));
        var cache = new UpdateCacheStore(settings, github);
        var first = Asset("1.0.0", [1]);
        var second = Asset("2.0.0", [1]);
        var broken = Asset("3.0.0", [2]);
        var firstKey = cache.Key("1.0.0", first);
        var secondKey = cache.Key("2.0.0", second);
        await cache.EnsureAsync(firstKey, first, TestContextToken);
        await cache.EnsureAsync(secondKey, second, TestContextToken);
        Assert.Equal("asset_hash_mismatch", (await Assert.ThrowsAsync<UpdateFailure>(() =>
            cache.EnsureAsync(cache.Key("3.0.0", broken), broken, TestContextToken))).Code);

        cache.SweepRetained();
        Assert.False(Directory.Exists(Path.Combine(settings.CacheDirectory!, "3.0.0")));
        using var firstFile = cache.TryOpen(firstKey);
        using var secondFile = cache.TryOpen(secondKey);
        Assert.Equal(1, firstFile?.Stream.ReadByte());
        Assert.Equal(1, secondFile?.Stream.ReadByte());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnixStorageRefusesToReadOrCleanInsecureVersionAndVariantDirectories(bool variant)
    {
        if (OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration().Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) => throw new InvalidOperationException()));
        var cache = new UpdateCacheStore(settings, github);
        const string version = "1.0.0";
        var asset = Asset(version, [1]);
        var basePath = Path.Combine(settings.CacheDirectory!, version);
        var unsafePath = variant ? Path.Combine(basePath, "." + asset.Sha256) : basePath;
        cache.Initialize();
        UpdateFilePermissions.PrepareDirectory(unsafePath);
        var partial = Path.Combine(unsafePath, "asset.part");
        await File.WriteAllBytesAsync(partial, [1], TestContextToken);
        await File.WriteAllBytesAsync(Path.Combine(unsafePath, asset.Name), [1], TestContextToken);
        const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        File.SetUnixFileMode(unsafePath, readOnly);
        try
        {
            Assert.Throws<IOException>(() => UpdateFilePermissions.CleanParts(settings.CacheDirectory!));
            Assert.Throws<IOException>(() => cache.SweepRetained());
            await Assert.ThrowsAsync<IOException>(() => cache.VerifyExistingAsync(cache.Key(version, asset), asset.Size, TestContextToken));
            Assert.True(File.Exists(partial));
            Assert.False(File.Exists(Path.Combine(basePath, "SHA256SUMS")));
            Assert.Equal(readOnly, File.GetUnixFileMode(unsafePath));
        }
        finally { File.SetUnixFileMode(unsafePath, readOnly | UnixFileMode.UserWrite); }
    }

    private sealed class TestBucketClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        internal void Advance(TimeSpan value) => Interlocked.Add(ref ticks, value.Ticks);
    }

    [Fact]
    public async Task FailedManifestCommitDoesNotPublishTheAsset()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration().Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) })));
        var cache = new UpdateCacheStore(settings, github);
        const string version = "1.0.0";
        var asset = Asset(version, [1]);
        var key = cache.Key(version, asset);
        cache.Initialize();
        var versionDirectory = Path.Combine(settings.CacheDirectory!, version);
        UpdateFilePermissions.PrepareDirectory(versionDirectory);
        Directory.CreateDirectory(Path.Combine(versionDirectory, "SHA256SUMS"));
        cache.ObserveReleases([new(version, "", null, new Dictionary<string, ReleaseAsset> { [asset.Name] = asset }, "fixture")]);
        var error = await Record.ExceptionAsync(() => cache.EnsureAsync(key, asset, TestContextToken));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Null(cache.ReadyPath(key));
        Assert.Equal("idle", cache.Status(key, asset.Size).State);
        Assert.False(File.Exists(Path.Combine(versionDirectory, asset.Name)));
    }

    [Fact]
    public async Task RetentionCountsIncomingOlderVersionAndReclaimsReleasedReaders()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration { MaxRetainedReleases = 1 }.Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) })));
        var cache = new UpdateCacheStore(settings, github);
        var newer = Asset("2.0.0", [1]);
        var newerKey = cache.Key("2.0.0", newer);
        await cache.EnsureAsync(newerKey, newer, TestContextToken);
        using var active = cache.TryOpen(newerKey);
        Assert.NotNull(active);
        var older = Asset("1.0.0", [1]);
        await cache.EnsureAsync(cache.Key("1.0.0", older), older, TestContextToken);
        Assert.Equal(1, active.Stream.ReadByte());
        active.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Directory.Exists(Path.Combine(settings.CacheDirectory!, "2.0.0"))) await Task.Delay(10, timeout.Token);
        Assert.Single(Directory.EnumerateDirectories(settings.CacheDirectory!));
        Assert.Null(cache.ReadyPath(newerKey));
    }

    [Fact]
    public async Task LockedOrphanPartStillCountsAgainstQuotaOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration { MaxCacheSizeMiB = 128 }.Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) => throw new InvalidOperationException("Quota must be checked before HTTP.")));
        var cache = new UpdateCacheStore(settings, github);
        cache.Initialize();
        const string version = "1.0.0";
        var versionDirectory = Path.Combine(settings.CacheDirectory!, version);
        UpdateFilePermissions.PrepareDirectory(versionDirectory);
        using var orphan = new FileStream(Path.Combine(versionDirectory, "orphan.part"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        orphan.SetLength(128 * 1024 * 1024);
        var asset = Asset(version, [1]);
        var error = await Assert.ThrowsAsync<UpdateFailure>(() => cache.EnsureAsync(cache.Key(version, asset), asset, TestContextToken));
        Assert.Equal("cache_quota_exceeded", error.Code);
    }

    [Fact]
    public async Task WindowsExternalReaderTriggersFallbackWithoutAnInternalLease()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration().Resolve(directory.Path);
        byte[] content = [1];
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) })));
        var cache = new UpdateCacheStore(settings, github);
        const string version = "1.0.0";
        var original = Asset(version, content);
        var key = cache.Key(version, original);
        await cache.EnsureAsync(key, original, TestContextToken);
        var path = cache.ReadyPath(key)!;
        using var external = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        content = [2];
        var replacement = Asset(version, content);
        var newKey = cache.Key(version, replacement);
        await cache.EnsureAsync(newKey, replacement, TestContextToken);
        Assert.NotEqual(path, cache.ReadyPath(newKey));
        Assert.Contains("." + replacement.Sha256, cache.ReadyPath(newKey));
        Assert.Equal(1, external.ReadByte());
    }

    [Fact]
    public async Task RateLimitIsSharedWithBinaryDownloads()
    {
        using var github = new GitHubReleaseClient(new(), new UpdateHttpStub((_, _) =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)429);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2));
            return Task.FromResult(response);
        }));
        Assert.Equal("rate_limited", (await Assert.ThrowsAsync<UpdateFailure>(() => github.CheckAsync("1.0.0", TestContextToken))).Code);
        Assert.True(github.RateLimitReset > DateTimeOffset.UtcNow);
        Assert.Equal("rate_limited", (await Assert.ThrowsAsync<UpdateFailure>(() => github.DownloadAsync(Asset("1.0.0", [1]), TestContextToken))).Code);
    }

    [Fact]
    public async Task RedirectCannotSendBinaryRequestOutsideAllowlist()
    {
        var requests = 0;
        using var github = new GitHubReleaseClient(new(), new UpdateHttpStub((request, _) =>
        {
            Assert.Empty(request.Headers.Accept);
            Assert.Equal("github.com", request.RequestUri!.Host);
            Interlocked.Increment(ref requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
            { Headers = { Location = new Uri("http://127.0.0.1/private") } });
        }));
        var failure = await Assert.ThrowsAsync<UpdateFailure>(() => github.DownloadAsync(Asset("1.0.0", [1]), TestContextToken));
        Assert.Equal("untrusted_release_url", failure.Code);
        Assert.Equal(1, requests);
        Assert.False(GitHubReleaseClient.IsAllowed(new Uri("https://release-assets.githubusercontent.com.example.org/")));
    }

    [Fact]
    public void ManifestAllowsFutureFilesAndRejectsDuplicateOrUnsafeNames()
    {
        var names = UpdateAssets.ForVersion("1.0.0");
        var text = Encoding.UTF8.GetString(Manifest("1.0.0", [1]));
        Assert.Equal(9, GitHubReleaseClient.ParseManifest(text.Replace("  ", " *"), names).Count);
        var future = new string('A', 64) + "  relaylink_assets.sig\n";
        Assert.Equal(10, GitHubReleaseClient.ParseManifest(text + "\n  \n" + future, names).Count);
        Assert.Throws<UpdateFailure>(() => GitHubReleaseClient.ParseManifest(text + "\n" + future + future.ToUpperInvariant(), names));
        Assert.Throws<UpdateFailure>(() => GitHubReleaseClient.ParseManifest(text + text, names));
        Assert.Throws<UpdateFailure>(() => GitHubReleaseClient.ParseManifest(text.Replace(names[0], "../" + names[0]), names));
    }

    [Fact]
    public async Task SingleFlightCancellationAndReplacementPreserveExistingReadLease()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] body = [1, 2, 3];
        var requests = 0;
        var settings = new UpdateConfiguration().Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub(async (_, cancellationToken) =>
        {
            Interlocked.Increment(ref requests);
            started.TrySetResult();
            await resume.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }));
        var cache = new UpdateCacheStore(settings, github);
        var original = Asset("1.0.0", body);
        var key = cache.Key("1.0.0", original);
        using var cancel = new CancellationTokenSource();
        var first = cache.EnsureAsync(key, original, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var subscribers = Enumerable.Range(0, 4).Select(_ => cache.EnsureAsync(key, original, TestContextToken)).ToArray();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        resume.SetResult();
        await Task.WhenAll(subscribers);
        Assert.Equal(1, requests);

        using var old = cache.TryOpen(key);
        Assert.NotNull(old);
        body = [4, 5, 6];
        var replacement = Asset("1.0.0", body);
        var newKey = cache.Key("1.0.0", replacement);
        Assert.True(await cache.EnsureAsync(newKey, replacement, TestContextToken));
        Assert.Null(cache.TryOpen(key));
        using var fresh = cache.TryOpen(newKey);
        Assert.NotNull(fresh);
        Assert.Equal(1, old.Stream.ReadByte());
        Assert.Equal(4, fresh.Stream.ReadByte());
    }

    [Fact]
    public async Task WrongDigestAndSizeAreNeverCached()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration().Resolve(directory.Path);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([5, 6]) })));
        var cache = new UpdateCacheStore(settings, github);
        var asset = Asset("1.0.0", [7, 8]);
        var key = cache.Key("1.0.0", asset);
        Assert.Equal("asset_hash_mismatch", (await Assert.ThrowsAsync<UpdateFailure>(() => cache.EnsureAsync(key, asset, TestContextToken))).Code);
        Assert.Equal("asset_size_mismatch", (await Assert.ThrowsAsync<UpdateFailure>(() => cache.EnsureAsync(key, asset with { Size = 1 }, TestContextToken))).Code);
        Assert.Null(cache.TryOpen(key));
        Assert.Empty(Directory.EnumerateFiles(settings.CacheDirectory!, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FiveSubscribersRunTheSingleCommitAuditHookOnce()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration().Resolve(directory.Path);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var github = new GitHubReleaseClient(settings, new UpdateHttpStub(async (_, cancellationToken) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
        }));
        var cache = new UpdateCacheStore(settings, github);
        var asset = Asset("1.0.0", [1]);
        var key = cache.Key("1.0.0", asset);
        var commits = 0;
        Task Audit()
        {
            Interlocked.Increment(ref commits);
            return Task.CompletedTask;
        }
        var tasks = Enumerable.Range(0, 5).Select(_ => cache.EnsureAsync(key, asset, TestContextToken, Audit)).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.SetResult();
        await Task.WhenAll(tasks);
        Assert.Equal(1, commits);
    }

    internal static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    internal static byte[] Manifest(string version, byte[] body) => Encoding.UTF8.GetBytes(string.Join("\n", UpdateAssets.ForVersion(version)
        .Select(name => $"{Convert.ToHexString(SHA256.HashData(body))}  {name}")) + "\n");

    internal static object Release(string version, byte[] body) => new
    {
        tag_name = "v" + version, draft = false, prerelease = version.Contains('-'),
        assets = UpdateAssets.ForVersion(version).Append("SHA256SUMS").Select(name => new
        {
            name, size = name == "SHA256SUMS" ? Manifest(version, body).Length : body.Length,
            browser_download_url = $"https://github.com/{Repo}/releases/download/v{version}/{name}"
        }).ToArray()
    };

    private static ReleaseAsset Asset(string version, byte[] body)
    {
        var name = UpdateAssets.ForVersion(version)[0];
        return new(name, body.Length, new Uri($"https://github.com/{Repo}/releases/download/v{version}/{name}"),
            Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant());
    }

    private static CancellationToken TestContextToken => CancellationToken.None;
}

internal sealed class UpdateHttpStub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
}
