using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using RelayLink.Protocol;
using RelayLink.Transport;

namespace RelayLink.Agent;

public sealed partial class AgentUpdateCoordinator
{
    private readonly HashSet<StoredAsset> checkingFiles = [];
    private readonly HashSet<StoredAsset> checkedFiles = [];

    internal Guid StartDownload(string? confirmation)
    {
        lock (gate)
        {
            if (!Enabled) throw new AgentUpdateException("update_disabled");
            if (EffectiveStorageError is { } error) throw new AgentUpdateException(error);
            if (directoryPath is null) throw new AgentUpdateException("update_directory_unavailable");
            if (job is not null || lifetime.IsCancellationRequested) throw new AgentUpdateException("download_in_progress");
            var selection = SelectSource();
            var target = EligibleTarget(selection) ?? throw new AgentUpdateException("no_update_available");
            var source = selection.Selected!;
            if (!target.UseTls && confirmation != UpdateAssets.InsecureConfirmation)
                throw new AgentUpdateException("insecure_transport_confirmation_required");
            if (ready == target && download.State == "ready") return download.JobId ?? Guid.Empty;
            var active = new DownloadJob(Guid.NewGuid(), source, target,
                CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, source.Lifetime));
            job = active;
            ready = null;
            download = new("preparing", active.Id, target.ProfileId, target.Version, target.AssetName, target.Sha256, TotalBytes: target.Size);
            active.Task = Task.Run(() => RunDownloadAsync(active));
            return active.Id;
        }
    }

    internal async Task CancelAsync()
    {
        DownloadJob? active;
        lock (gate)
        {
            active = job;
            if (active is null || active.UserCancelled) return;
            active.UserCancelled = true;
            active.Cancellation.Cancel();
        }
        // Finish any queued request write before placing its cancel on the same wire.
        await active.Task;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(active.Connection.Lifetime);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try { await SendAsync(active.Connection, FrameType.UpdateDownloadCancel, new UpdateDownloadCancelMessage(active.Id), limit.Token); }
        catch (Exception exception) when (exception is IOException or OperationCanceledException) { }
        finally
        {
            lock (gate)
                if (ReferenceEquals(job, active)) job = null;
        }
    }

    private async Task RunDownloadAsync(DownloadJob active)
    {
        var target = active.Target;
        var token = active.Cancellation.Token;
        string? partial = null;
        string? manifestPart = null;
        string? failure = null;
        try
        {
            var destination = AssetPath(target);
            var manifestPath = destination + ".json";
            UpdateFilePermissions.PrepareDirectory(DirectoryPath);
            UpdateFilePermissions.PrepareDirectory(Path.GetDirectoryName(destination)!);
            UpdateFilePermissions.EnsureNoLinks(destination);
            UpdateFilePermissions.EnsureNoLinks(manifestPath);
            partial = destination + "." + active.Id.ToString("N") + ".part";
            manifestPart = manifestPath + "." + active.Id.ToString("N") + ".part";

            UpdateDownloadGrantedMessage grant;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(300));
                await SendAsync(active.Connection, FrameType.UpdateDownloadRequest,
                    new UpdateDownloadRequestMessage(active.Id, target.Version, target.AssetName, target.Sha256), deadline.Token);
                grant = await active.Grant.Task.WaitAsync(deadline.Token);
            }
            if (grant.Version != target.Version || grant.AssetName != target.AssetName || grant.FileSize != target.Size ||
                !string.Equals(grant.Sha256, target.Sha256, StringComparison.OrdinalIgnoreCase) ||
                !UpdateAssets.IsSha256(grant.DownloadToken) || grant.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                throw new AgentUpdateException("invalid_download_grant");

            await ReceiveAssetAsync(active, grant, partial, token);
            await using (var manifest = new FileStream(manifestPart, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(manifest, target, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            File.Move(partial, destination, overwrite: true);
            File.Move(manifestPart, manifestPath, overwrite: true);
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (EligibleTarget(SelectSource()) != target) throw new AgentUpdateException("update_source_changed");
                ready = target;
                download = download with { State = "ready", LocalFilePath = destination, BytesDownloaded = target.Size };
            }
            try { Trim(target.Version); }
            catch (Exception exception) when (IsStorageError(exception)) { logger.LogWarning("Agent update retention cleanup failed."); }
        }
        catch (Exception exception) when (IsStorageError(exception) || exception is SocketException or ProtocolException or OperationCanceledException or AgentUpdateException)
        {
            failure = exception is AgentUpdateException error ? error.Code : exception switch
            {
                OperationCanceledException => "download_interrupted_or_timed_out",
                SocketException or ProtocolException => "data_connection_failed",
                _ => "download_io_error"
            };
        }
        finally
        {
            DeletePart(partial);
            DeletePart(manifestPart);
            lock (gate)
            {
                if (active.UserCancelled || failure is not null)
                    download = active.UserCancelled ? new() : download with { State = "idle", JobId = null, LastError = failure };
                if (!active.UserCancelled) job = null;
                active.Cancellation.Dispose();
            }
        }
    }

    private async Task ReceiveAssetAsync(DownloadJob active, UpdateDownloadGrantedMessage grant, string partial, CancellationToken token)
    {
        using var client = new TcpClient { NoDelay = true };
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(20));
        var configuration = active.Connection.Configuration;
        await client.ConnectAsync(configuration.ServerHost, configuration.EffectiveDataPort, handshake.Token);
        TcpKeepAlive.Enable(client.Client);
        var stream = client.GetStream();
        var writer = new FrameWriter(stream);
        var reader = new FrameReader(stream);
        await writer.WriteAsync(new Frame(FrameType.BindUpdateDownload, JsonProtocolSerializer.Serialize(
            new BindUpdateDownloadMessage(active.Connection.SessionId, active.Id, grant.DownloadToken))), handshake.Token);
        var accepted = await reader.ReadAsync(ProtocolConstants.MaxInitialPayloadLength, handshake.Token);
        if (accepted?.Type != FrameType.UpdateDownloadAccepted || reader.ProtocolVersion != 5 ||
            JsonProtocolSerializer.Deserialize<UpdateDownloadAcceptedMessage>(accepted.Payload.Span) is not { } bound ||
            bound.RequestId != active.Id || bound.FileSize != active.Target.Size)
            throw new AgentUpdateException("download_bind_rejected");

        lock (gate) download = download with { State = "downloading" };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        var buffer = new byte[65536];
        long total = 0;
        while (true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(downloadReadIdleTimeout ?? TimeSpan.FromSeconds(60));
            var count = await stream.ReadAsync(buffer, timeout.Token);
            if (count == 0) break;
            total += count;
            if (total > grant.FileSize || total > UpdateAssets.AgentSizeLimit)
                throw new AgentUpdateException("asset_size_mismatch");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            lock (gate) download = download with { BytesDownloaded = total };
        }
        lock (gate) download = download with { State = "verifying" };
        if (total != grant.FileSize) throw new AgentUpdateException("asset_size_mismatch");
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(active.Target.Sha256)))
            throw new AgentUpdateException("asset_hash_mismatch");
        await output.FlushAsync(token);
    }

    internal async Task<UpdateFileRead?> OpenFileAsync(string version, string assetName, CancellationToken cancellationToken)
    {
        StoredAsset target;
        FileStream? input = null;
        lock (gate)
        {
            if (!Enabled || download.State != "ready" || ready is not { } selected || selected != EligibleTarget(SelectSource()) ||
                selected.Version != version || selected.AssetName != assetName) return null;
            target = selected;
        }
        if (!fileDownloads.Wait(0)) throw new UpdateFileReadBusyException();
        var verified = false;
        try
        {
            try { input = OpenRead(AssetPath(target)); }
            catch (Exception exception) when (IsStorageError(exception)) { return null; }
            if (input.Length != target.Size) return null;
            var digest = await SHA256.HashDataAsync(input, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(target.Sha256))) return null;
            lock (gate)
            {
                if (ready != target || EligibleTarget(SelectSource()) != target) return null;
                input.Position = 0;
                verified = true;
                return new UpdateFileRead(input, () => fileDownloads.Release());
            }
        }
        finally
        {
            if (!verified)
            {
                try { input?.Dispose(); }
                finally { fileDownloads.Release(); }
                lock (gate)
                {
                    if (ready == target && !cancellationToken.IsCancellationRequested)
                    {
                        ready = null;
                        download = new();
                    }
                }
            }
        }
    }

    private void FindExisting()
    {
        var target = EligibleTarget(SelectSource());
        if (job is not null || target is null || ready == target || checkingFiles.Count >= 4 || checkedFiles.Contains(target) ||
            !checkingFiles.Add(target)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var filePath = AssetPath(target);
                var manifest = filePath + ".json";
                if (!File.Exists(manifest) || new FileInfo(manifest).Length > 16384) return;
                UpdateFilePermissions.EnsureNoLinks(manifest);
                if (JsonSerializer.Deserialize<StoredAsset>(await File.ReadAllBytesAsync(manifest, lifetime.Token)) != target) return;
                await using var file = OpenRead(filePath);
                if (file.Length != target.Size) return;
                var hash = await SHA256.HashDataAsync(file, lifetime.Token);
                if (!CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(target.Sha256))) return;
                lock (gate)
                {
                    if (job is not null || target != EligibleTarget(SelectSource())) return;
                    ready = target;
                    download = new("ready", ProfileId: target.ProfileId, Version: target.Version, AssetName: target.AssetName,
                        Sha256: target.Sha256, BytesDownloaded: target.Size, TotalBytes: target.Size, LocalFilePath: filePath);
                }
            }
            catch (Exception exception) when (IsStorageError(exception) || exception is JsonException or OperationCanceledException) { }
            finally
            {
                lock (gate)
                {
                    checkingFiles.Remove(target);
                    if (checkedFiles.Count >= 64) checkedFiles.Clear();
                    checkedFiles.Add(target);
                }
            }
        });
    }

    private string AssetPath(StoredAsset asset) => Path.Combine(DirectoryPath, asset.Version, asset.AssetName);

    private static FileStream OpenRead(string path)
    {
        UpdateFilePermissions.EnsureNoLinks(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private void Trim(string version)
    {
        var releases = Directory.EnumerateDirectories(DirectoryPath).Where(directory =>
            UpdateAssets.IsCanonicalVersion(Path.GetFileName(directory)) &&
            !File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(directory => RelayLinkSemVer.Parse(Path.GetFileName(directory))).ToArray();
        foreach (var directory in releases.Where(directory => Path.GetFileName(directory) != version).Skip(settings.MaxRetainedReleases - 1))
        {
            var name = Path.GetFileName(directory);
            foreach (var asset in UpdateAssets.ForVersion(name))
            {
                File.Delete(Path.Combine(directory, asset));
                File.Delete(Path.Combine(directory, asset + ".json"));
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }
    }

    private void DeletePart(string? partial)
    {
        if (partial is null) return;
        try { File.Delete(partial); }
        catch (Exception exception) when (IsStorageError(exception)) { logger.LogWarning("Agent update part cleanup failed."); }
    }

    private static bool IsStorageError(Exception exception) => exception is IOException or UnauthorizedAccessException or
        AgentConfigurationException or System.Security.SecurityException;

    private sealed record DownloadJob(Guid Id, AgentUpdateConnection Connection, StoredAsset Target, CancellationTokenSource Cancellation)
    {
        public TaskCompletionSource<UpdateDownloadGrantedMessage> Grant { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Task { get; set; } = null!;
        public bool UserCancelled { get; set; }
    }
}
