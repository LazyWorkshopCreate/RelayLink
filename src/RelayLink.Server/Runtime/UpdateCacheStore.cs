using System.Security.Cryptography;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;

namespace RelayLink.Server.Runtime;

internal readonly record struct UpdateCacheKey(string Repository, string Version, string AssetName, string Sha256);
public sealed record UpdateDownloadStatus(string State = "idle", Guid? JobId = null, string? Version = null, string? AssetName = null,
    long? FileSize = null, string? Sha256 = null, long BytesDownloaded = 0, string? LastError = null);

public sealed class UpdateCacheStore(UpdateConfiguration settings, GitHubReleaseClient github)
{
    private readonly object gate = new();
    private readonly object diskGate = new();
    private readonly HashSet<string> activePartPaths = new(StringComparer.Ordinal);
    private string? retainedTarget;
    private int cleanupQueued;
    private readonly Dictionary<UpdateCacheKey, Flight> flights = [];
    private readonly Dictionary<string, CachedFile> verified = new(StringComparer.Ordinal);
    private readonly Dictionary<CachedFile, ReaderUsage> readers = [];
    private Dictionary<string, UpdateCacheKey>? expected;
    private Dictionary<string, string> manifests = new(StringComparer.Ordinal);
    private long reservedBytes;
    private static long lastGeneration;
    private bool initialized;

    internal string? DirectoryPath => settings.CacheDirectory;
    private string StoragePath => DirectoryPath ?? throw new UpdateFailure(settings.StorageError ?? "cache_unavailable");
    private long Quota => (long)settings.MaxCacheSizeMiB * 1024 * 1024;
    private string PathFor(UpdateCacheKey key) => Path.Combine(StoragePath, key.Version, key.AssetName);
    private string AlternatePath(UpdateCacheKey key) => Path.Combine(StoragePath, key.Version, "." + key.Sha256, key.AssetName);

    internal void Initialize()
    {
        lock (diskGate)
        {
            if (initialized) return;
            UpdateFilePermissions.PrepareDirectory(StoragePath);
            UpdateFilePermissions.CleanParts(StoragePath);
            initialized = true;
        }
    }

    internal void ObserveReleases(IEnumerable<UpdateRelease> releases)
    {
        var candidates = releases.ToArray();
        lock (diskGate)
        {
            expected = candidates.SelectMany(release => release.Assets.Values.Select(asset => Key(release.Version, asset)))
                .ToDictionary(PathFor, StringComparer.Ordinal);
            manifests = candidates.ToDictionary(release => release.Version, release => release.ChecksumManifest, StringComparer.Ordinal);
        }
    }

    internal int ActiveSubscriberCount(UpdateCacheKey key)
    {
        lock (gate) return flights.GetValueOrDefault(key)?.Subscribers ?? 0;
    }

    internal UpdateCacheKey Key(string version, ReleaseAsset asset) => new(settings.Repository, version, asset.Name, asset.Sha256);

    internal UpdateDownloadStatus Status(UpdateCacheKey key, long size)
    {
        if (ReadyPath(key) is not null)
            return new("ready", Version: key.Version, AssetName: key.AssetName, FileSize: size, Sha256: key.Sha256, BytesDownloaded: size);
        lock (gate)
        {
            if (flights.TryGetValue(key, out var flight))
                return new(flight.State, Version: key.Version, AssetName: key.AssetName, FileSize: size,
                    Sha256: key.Sha256, BytesDownloaded: Interlocked.Read(ref flight.Bytes));
        }
        return new(Version: key.Version, AssetName: key.AssetName, FileSize: size, Sha256: key.Sha256);
    }

    internal string? ReadyPath(UpdateCacheKey key)
    {
        if (DirectoryPath is null) return null;
        var logical = PathFor(key);
        CachedFile? cached;
        lock (gate) cached = verified.GetValueOrDefault(logical);
        if (cached?.Key != key) return null;
        if (File.Exists(cached.Path)) return cached.Path;
        lock (gate)
        {
            if (ReferenceEquals(verified.GetValueOrDefault(logical), cached) && !readers.ContainsKey(cached))
                verified.Remove(logical);
        }
        return null;
    }

    internal void Forget(UpdateCacheKey key, long generation)
    {
        lock (diskGate)
        {
            var path = PathFor(key);
            CachedFile file;
            lock (gate)
            {
                if (!verified.TryGetValue(path, out file!) || file.Key != key || file.Generation != generation) return;
                verified.Remove(path);
                if (IsReadPath(file.Path)) return;
            }
            try
            {
                ValidateAssetDirectory(file.Path);
                RemoveRetiredFile(file.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    internal ReadLease? TryOpen(UpdateCacheKey key)
    {
        lock (diskGate)
        {
            var path = PathFor(key);
            CachedFile? cached;
            lock (gate) cached = verified.GetValueOrDefault(path);
            if (cached?.Key != key) return null;
            FileStream? stream = null;
            try
            {
                ValidateAssetDirectory(cached.Path);
                UpdateFilePermissions.EnsureNoLinks(cached.Path);
                stream = OpenRead(cached.Path);
                var length = stream.Length;
                lock (gate)
                {
                    var usage = readers.GetValueOrDefault(cached);
                    readers[cached] = new(usage.Count + 1, length);
                }
                return new ReadLease(stream, () => Release(cached), cached.Generation);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                stream?.Dispose();
                lock (gate)
                    if (ReferenceEquals(verified.GetValueOrDefault(path), cached) && !readers.ContainsKey(cached)) verified.Remove(path);
                return null;
            }
        }
    }

    private bool IsReadPath(string path) => readers.Keys.Any(file => file.Path == path);

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private void Release(CachedFile file)
    {
        lock (gate)
        {
            var usage = readers[file];
            if (usage.Count > 1)
            {
                readers[file] = usage with { Count = usage.Count - 1 };
                return;
            }
            readers.Remove(file);
        }
        QueueCleanup();
    }

    private void QueueCleanup()
    {
        if (Interlocked.Exchange(ref cleanupQueued, 1) != 0) return;
        _ = Task.Run(() =>
        {
            lock (diskGate)
            {
                Volatile.Write(ref cleanupQueued, 0);
                if (!initialized) return;
                try { SweepRetained(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        });
    }

    internal async Task<bool> EnsureAsync(UpdateCacheKey key, ReleaseAsset asset, CancellationToken cancellationToken, Func<Task>? onCommit = null)
    {
        if (!UpdateAssets.IsCanonicalVersion(key.Version) || !UpdateAssets.ForVersion(key.Version).Contains(key.AssetName) ||
            !UpdateAssets.IsSha256(key.Sha256) || key != Key(key.Version, asset)) throw new UpdateFailure("invalid_asset");

        Initialize();
        Flight flight;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadyPath(key) is not null) return false;
            lock (gate)
            {
                if (!flights.TryGetValue(key, out flight!))
                {
                    if (flights.Count >= 24) throw new UpdateFailure("CapacityExceeded");
                    var started = new Flight();
                    flights.Add(key, started);
                    started.Completion = Task.Run(() => RunFlightAsync(key, asset, started, onCommit));
                    flight = started;
                }
                if (!flight.Cancellation.IsCancellationRequested)
                {
                    flight.Subscribers++;
                    break;
                }
            }
            await ((Task)flight.Completion).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        try { return await flight.Completion.WaitAsync(cancellationToken); }
        finally
        {
            lock (gate)
            {
                if (--flight.Subscribers == 0 && !flight.Complete) flight.Cancelling = flight.Cancellation.CancelAsync();
            }
        }
    }

    private async Task<bool> RunFlightAsync(UpdateCacheKey key, ReleaseAsset asset, Flight flight, Func<Task>? onCommit)
    {
        var cancellationToken = flight.Cancellation.Token;
        var path = PathFor(key);
        var partial = path + "." + Guid.NewGuid().ToString("N") + ".part";
        long reservation = 0;
        try
        {
            if (await VerifyExistingAsync(key, asset.Size, cancellationToken)) return false;
            lock (diskGate)
            {
                var capacity = asset.Size + (manifests.GetValueOrDefault(key.Version)?.Length ?? 0);
                Reserve(key.Version, capacity);
                reservation = capacity;
                activePartPaths.Add(partial);
                UpdateFilePermissions.PrepareDirectory(Path.GetDirectoryName(path)!);
                UpdateFilePermissions.EnsureNoLinks(path);
            }
            using var response = await github.DownloadAsync(asset, cancellationToken);
            if (response.Content.Headers.ContentLength is { } length && length != asset.Size)
                throw new UpdateFailure("asset_size_mismatch");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            flight.State = "downloading";
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                var buffer = new byte[65536];
                long received = 0;
                while (true)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    var count = await input.ReadAsync(buffer, timeout.Token);
                    if (count == 0) break;
                    received += count;
                    if (received > asset.Size) throw new UpdateFailure("asset_size_mismatch");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    Interlocked.Exchange(ref flight.Bytes, received);
                }
                if (received == 0 || received != asset.Size) throw new UpdateFailure("asset_size_mismatch");
                flight.State = "verifying";
                if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(key.Sha256)))
                    throw new UpdateFailure("asset_hash_mismatch");
                await output.FlushAsync(cancellationToken);
            }
            lock (diskGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (expected is not null && (!expected.TryGetValue(path, out var current) || current != key))
                    throw new UpdateFailure("asset_changed");
                SaveManifest(key.Version);
                CachedFile? previous;
                lock (gate) previous = verified.GetValueOrDefault(path);
                var destination = path;
                try { File.Move(partial, destination, overwrite: true); }
                catch (Exception exception) when (OperatingSystem.IsWindows() &&
                    (exception is IOException or UnauthorizedAccessException) && File.Exists(path))
                {
                    // Windows may refuse replacement of an open file even with delete sharing.
                    destination = AlternatePath(key);
                    UpdateFilePermissions.PrepareDirectory(Path.GetDirectoryName(destination)!);
                    UpdateFilePermissions.EnsureNoLinks(destination);
                    File.Move(partial, destination, overwrite: true);
                }
                string? retired = null;
                lock (gate)
                {
                    verified[path] = new(key, destination);
                    if (previous is not null && previous.Path != destination && !IsReadPath(previous.Path)) retired = previous.Path;
                }
                retainedTarget = key.Version;
                if (retired is not null) RemoveRetiredFile(retired);
            }
            if (onCommit is not null) await onCommit();
            return true;
        }
        finally
        {
            lock (diskGate)
            {
                var directory = Path.GetDirectoryName(path)!;
                if (Directory.Exists(directory))
                {
                    try
                    {
                        UpdateFilePermissions.ValidatePrivateStorageDirectory(directory);
                        RemoveRetiredFile(partial);
                        bool versionInUse;
                        lock (gate) versionInUse = flights.Keys.Any(other => other != key && other.Version == key.Version);
                        if (!versionInUse) RemoveEmptyDirectory(directory);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
                activePartPaths.Remove(partial);
                reservedBytes -= reservation;
                lock (gate)
                {
                    flights.Remove(key);
                    flight.Complete = true;
                }
            }
            try { await flight.Cancelling; }
            finally { flight.Cancellation.Dispose(); }
            QueueCleanup();
        }
    }

    internal async Task<bool> VerifyExistingAsync(UpdateCacheKey key, long size, CancellationToken cancellationToken)
    {
        if (ReadyPath(key) is not null) return true;
        var logical = PathFor(key);
        var variant = AlternatePath(key);
        FileStream input;
        string path;
        DateTime lastWrite;
        lock (diskGate)
        {
            try
            {
                var versionDirectory = Path.GetDirectoryName(logical)!;
                if (!Directory.Exists(versionDirectory)) return false;
                UpdateFilePermissions.ValidatePrivateStorageDirectory(versionDirectory);
                var variantDirectory = Path.GetDirectoryName(variant)!;
                if (Directory.Exists(variantDirectory)) UpdateFilePermissions.ValidatePrivateStorageDirectory(variantDirectory);
                path = File.Exists(variant) ? variant : logical;
                UpdateFilePermissions.EnsureNoLinks(path);
                lastWrite = File.GetLastWriteTimeUtc(path);
                input = OpenRead(path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }
        await using (input)
        {
            if (input.Length != size) return false;
            var hash = await SHA256.HashDataAsync(input, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(key.Sha256))) return false;
            lock (diskGate)
            {
                if (!File.Exists(path) || lastWrite != File.GetLastWriteTimeUtc(path) ||
                    expected is not null && (!expected.TryGetValue(logical, out var active) || active != key)) return false;
                lock (gate)
                {
                    if (flights.Keys.Any(other => other != key && PathFor(other) == logical)) return false;
                }
                ValidateAssetDirectory(path);
                SaveManifest(key.Version);
                lock (gate)
                {
                    if (verified.GetValueOrDefault(logical) is { } cached && cached.Key == key) return true;
                    verified[logical] = new(key, path);
                }
                retainedTarget = key.Version;
                QueueCleanup();
                return true;
            }
        }
    }

    private void Reserve(string incomingVersion, long size)
    {
        var bytes = Sweep();
        if (size > Quota - bytes - reservedBytes)
        {
            foreach (var version in ReleaseVersions().Where(version => version != incomingVersion)
                .OrderBy(version => version == retainedTarget).ThenBy(RelayLinkSemVer.Parse))
            {
                bytes = Sweep([version]);
                if (size <= Quota - bytes - reservedBytes) break;
            }
        }
        if (size > Quota - bytes - reservedBytes) throw new UpdateFailure("cache_quota_exceeded");
        reservedBytes += size;
    }

    private IEnumerable<string> ReleaseDirectories() => Directory.EnumerateDirectories(StoragePath).Where(path =>
        UpdateAssets.IsCanonicalVersion(Path.GetFileName(path)) &&
        !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));

    private string[] ReleaseVersions() => ReleaseDirectories().Select(Path.GetFileName).OfType<string>().ToArray();

    internal void SweepRetained()
    {
        lock (diskGate)
        {
            var retained = ReleaseDirectories().Where(HasCommittedAsset).Select(Path.GetFileName).OfType<string>().ToArray();
            var target = retainedTarget;
            var candidates = retained.Where(version => version != target).OrderByDescending(RelayLinkSemVer.Parse);
            var count = retained.Contains(target, StringComparer.Ordinal) ? settings.MaxRetainedReleases - 1 : settings.MaxRetainedReleases;
            Sweep(candidates.Skip(count).ToArray());
        }
    }

    private static bool HasCommittedAsset(string directory)
    {
        UpdateFilePermissions.ValidatePrivateStorageDirectory(directory);
        var assets = UpdateAssets.ForVersion(Path.GetFileName(directory));
        var found = false;
        foreach (var storage in VariantDirectories(directory).Prepend(directory))
        {
            UpdateFilePermissions.ValidatePrivateStorageDirectory(storage);
            // Only atomically published destinations have canonical names. Active or orphaned .part files never count.
            found |= Directory.EnumerateFiles(storage).Select(path => new FileInfo(path)).Any(file =>
                assets.Contains(file.Name) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Length > 0);
        }
        return found;
    }

    private void ValidateAssetDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (UpdateFilePermissions.IsHashVariant(directory))
            UpdateFilePermissions.ValidatePrivateStorageDirectory(Path.GetDirectoryName(directory)!);
        UpdateFilePermissions.ValidatePrivateStorageDirectory(directory);
    }

    private long Sweep(string[]? pruneVersions = null)
    {
        UpdateFilePermissions.EnsureNoLinks(StoragePath);
        var directories = ReleaseDirectories().ToArray();

        UpdateCacheKey[] pending;
        Dictionary<CachedFile, ReaderUsage> open;
        Dictionary<string, CachedFile> committed;
        lock (gate)
        {
            pending = flights.Keys.ToArray();
            open = new(readers);
            committed = new(verified, StringComparer.Ordinal);
        }
        long bytes = 0;
        foreach (var directory in directories)
        {
            var version = Path.GetFileName(directory);
            var names = UpdateAssets.ForVersion(version);
            var inUse = pending.Any(key => key.Version == version) || open.Keys.Any(file => file.Key.Version == version);
            var pruneVersion = !inUse && (pruneVersions?.Contains(version, StringComparer.Ordinal) == true || !HasCommittedAsset(directory));
            UpdateFilePermissions.ValidatePrivateStorageDirectory(directory);
            var variants = VariantDirectories(directory).ToArray();
            foreach (var variant in variants) UpdateFilePermissions.ValidatePrivateStorageDirectory(variant);
            foreach (var path in Directory.EnumerateFiles(directory).Concat(variants.SelectMany(variant => Directory.EnumerateFiles(variant))))
            {
                if (activePartPaths.Contains(path)) continue;
                var info = new FileInfo(path);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var name = info.Name;
                var logical = Path.Combine(directory, name);
                var cached = committed.GetValueOrDefault(logical);
                var hasReader = open.Keys.Any(file => file.Path == path);
                var belongsToFlight = pending.Any(key => key.Version == version && key.AssetName == name);
                var expectedVariant = expected is not null && expected.TryGetValue(logical, out var currentKey) && path == AlternatePath(currentKey);
                var retire = names.Contains(name) && !hasReader && !belongsToFlight &&
                    (cached is not null && cached.Path != path || path != logical && cached is null && !expectedVariant);
                if (name.EndsWith(".part", StringComparison.Ordinal) || retire ||
                    pruneVersion && (name == "SHA256SUMS" || names.Contains(name)))
                {
                    RemoveRetiredFile(path);
                    if (!File.Exists(path))
                    {
                        lock (gate)
                            if (verified.TryGetValue(logical, out var current) && current.Path == path) verified.Remove(logical);
                        continue;
                    }
                }
                if (info.Exists) bytes += info.Length;
            }
            if (!inUse)
                foreach (var variant in variants) RemoveEmptyDirectory(variant);
            if (pruneVersion) RemoveEmptyDirectory(directory);
        }
        if (!OperatingSystem.IsWindows())
            bytes += open.Where(pair => !committed.TryGetValue(PathFor(pair.Key.Key), out var file) || file != pair.Key)
                .Sum(pair => pair.Value.Size);
        return bytes;
    }

    private void SaveManifest(string version)
    {
        if (!manifests.TryGetValue(version, out var contents)) return;
        var path = Path.Combine(StoragePath, version, "SHA256SUMS");
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        UpdateFilePermissions.ValidatePrivateStorageDirectory(Path.GetDirectoryName(path)!);
        UpdateFilePermissions.EnsureNoLinks(path);
        try
        {
            File.WriteAllText(part, contents);
            File.Move(part, path, overwrite: true);
        }
        finally
        {
            File.Delete(part);
        }
    }

    private static IEnumerable<string> VariantDirectories(string directory) => Directory.EnumerateDirectories(directory)
        .Where(path => UpdateFilePermissions.IsHashVariant(path) &&
            !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));

    private static void RemoveRetiredFile(string path)
    {
        try
        {
            UpdateFilePermissions.EnsureNoLinks(path);
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private static void RemoveEmptyDirectory(string path)
    {
        try { if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed record CachedFile(UpdateCacheKey Key, string Path)
    {
        public long Generation { get; } = Interlocked.Increment(ref lastGeneration);
    }
    private readonly record struct ReaderUsage(int Count, long Size);

    internal sealed class ReadLease(FileStream stream, Action release, long generation = 0) : IDisposable
    {
        private Action? dispose = release;
        public FileStream Stream { get; } = stream;
        public long Generation { get; } = generation;

        public void Dispose()
        {
            var action = Interlocked.Exchange(ref dispose, null);
            if (action is null) return;
            try { Stream.Dispose(); }
            finally { action(); }
        }
    }

    private sealed class Flight
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task<bool> Completion { get; set; } = null!;
        public Task Cancelling { get; set; } = Task.CompletedTask;
        public int Subscribers;
        public bool Complete;
        public volatile string State = "preparing";
        public long Bytes;
    }
}
