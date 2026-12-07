using Microsoft.Data.Sqlite;

namespace RelayLink.Server.Runtime;

public sealed record RecoveredDirectLease(
    Guid ConnectionId,
    string CallerClientId,
    string TargetClientId,
    string ChannelId,
    string MappingId,
    string DirectMode,
    bool Encrypted,
    long MaxLeaseMs,
    long GrantedAtMs,
    long RecoveryDeadlineMs);

/// <summary>
/// Persists active peer direct connection lease occupancy in SQLite before first-lease grant
/// so server restarts conservatively preserve shared quota until lease expiry.
/// </summary>
public sealed class DirectLeaseStore(ServerRuntime runtime, ILogger<DirectLeaseStore> logger)
{
    public const long SafetyMarginMs = 2_000;
    private readonly SemaphoreSlim gate = runtime.AuditWriteLock;
    private string FilePath => runtime.Configuration.Server.Audit!.FilePath;

    public async Task<IReadOnlyList<RecoveredDirectLease>> InitializeAndRecoverAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);

            var rows = new List<RecoveredDirectLease>();
            var nowMs = Environment.TickCount64;
            await using (var select = connection.CreateCommand())
            {
                select.CommandText = """
                    SELECT connection_id, caller_client_id, target_client_id, channel_id, mapping_id,
                           direct_mode, encrypted, max_lease_ms, granted_at_utc
                    FROM direct_lease_occupancy
                    WHERE state IN ('active', 'awaiting_lease_expiry', 'expired_on_restart')
                      AND server_instance_id <> $instance;
                    """;
                select.Parameters.AddWithValue("$instance", runtime.InstanceId.ToString());
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var granted = reader.GetInt64(8);
                    var maxLeaseMs = reader.GetInt64(7);
                    var conservativeExpiry = nowMs + maxLeaseMs + SafetyMarginMs;
                    rows.Add(new RecoveredDirectLease(
                        Guid.Parse(reader.GetString(0)),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.GetInt32(6) != 0,
                        maxLeaseMs,
                        granted,
                        conservativeExpiry));
                }
            }

            if (rows.Count > 0)
            {
                await using var mark = connection.CreateCommand();
                mark.CommandText = """
                    UPDATE direct_lease_occupancy
                    SET state = 'awaiting_lease_expiry'
                    WHERE state IN ('active', 'awaiting_lease_expiry', 'expired_on_restart')
                      AND server_instance_id <> $instance;
                    """;
                mark.Parameters.AddWithValue("$instance", runtime.InstanceId.ToString());
                await mark.ExecuteNonQueryAsync(cancellationToken);
                logger.LogWarning("Recovered {Count} unresolved peer direct lease records on startup.", rows.Count);
            }

            return rows;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task CommitFirstLeaseAsync(
        Guid connectionId,
        string callerClientId,
        string targetClientId,
        string channelId,
        string mappingId,
        Guid callerSessionId,
        Guid targetSessionId,
        string directMode,
        bool encrypted,
        long maxLeaseMs,
        AuditEvent opening,
        CancellationToken cancellationToken)
    {
        if (!await runtime.AuditAdmission.WaitAsync(0, cancellationToken))
            throw new AuditUnavailableException("Audit writer capacity exceeded.");
        var writerHeld = false;
        try
        {
            await gate.WaitAsync(cancellationToken);
            writerHeld = true;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await using var connection = await OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT INTO direct_lease_occupancy (
                    connection_id, server_instance_id, caller_client_id, target_client_id, channel_id, mapping_id,
                    caller_session_id, target_session_id, direct_mode, encrypted, max_lease_ms,
                    granted_at_utc, expires_at_utc, state, last_bytes_to_target, last_bytes_to_caller, last_report_seq)
                VALUES ($conn, $instance, $caller, $target, $channel, $mapping,
                        $callerSess, $targetSess, $mode, $enc, $maxLease,
                        $granted, $expires, 'active', 0, 0, -1);
                """;
            cmd.Parameters.AddWithValue("$conn", connectionId.ToString());
            cmd.Parameters.AddWithValue("$instance", runtime.InstanceId.ToString());
            cmd.Parameters.AddWithValue("$caller", callerClientId);
            cmd.Parameters.AddWithValue("$target", targetClientId);
            cmd.Parameters.AddWithValue("$channel", channelId);
            cmd.Parameters.AddWithValue("$mapping", mappingId);
            cmd.Parameters.AddWithValue("$callerSess", callerSessionId.ToString());
            cmd.Parameters.AddWithValue("$targetSess", targetSessionId.ToString());
            cmd.Parameters.AddWithValue("$mode", directMode);
            cmd.Parameters.AddWithValue("$enc", encrypted ? 1 : 0);
            cmd.Parameters.AddWithValue("$maxLease", maxLeaseMs);
            cmd.Parameters.AddWithValue("$granted", nowMs);
            cmd.Parameters.AddWithValue("$expires", nowMs + maxLeaseMs);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            await AuditService.InsertAsync(connection, transaction, opening, runtime.InstanceId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new AuditUnavailableException("Could not commit the direct opening audit and lease.", exception);
        }
        finally
        {
            if (writerHeld) gate.Release();
            runtime.AuditAdmission.Release();
        }
    }

    public async Task<(bool Accepted, long DeltaToTarget, long DeltaToCaller)> RenewLeaseAsync(
        Guid connectionId,
        long maxLeaseMs,
        long bytesToTarget,
        long bytesToCaller,
        long reportSeq,
        CancellationToken cancellationToken)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            long prevTarget = 0, prevCaller = 0, prevSeq = -1;
            string? state = null;
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText = "SELECT state, last_bytes_to_target, last_bytes_to_caller, last_report_seq FROM direct_lease_occupancy WHERE connection_id = $conn;";
                select.Parameters.AddWithValue("$conn", connectionId.ToString());
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    return (false, 0, 0);
                state = reader.GetString(0);
                prevTarget = reader.GetInt64(1);
                prevCaller = reader.GetInt64(2);
                prevSeq = reader.GetInt64(3);
            }

            if (state != "active")
                return (false, 0, 0);

            var nextTarget = reportSeq > prevSeq ? Math.Max(prevTarget, bytesToTarget) : prevTarget;
            var nextCaller = reportSeq > prevSeq ? Math.Max(prevCaller, bytesToCaller) : prevCaller;
            var nextSeq = Math.Max(prevSeq, reportSeq);
            var deltaTarget = reportSeq > prevSeq ? nextTarget - prevTarget : 0;
            var deltaCaller = reportSeq > prevSeq ? nextCaller - prevCaller : 0;

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE direct_lease_occupancy
                    SET expires_at_utc = MAX(expires_at_utc, $expires),
                        last_bytes_to_target = $bTarget,
                        last_bytes_to_caller = $bCaller,
                        last_report_seq = $seq
                    WHERE connection_id = $conn AND state = 'active';
                    """;
                update.Parameters.AddWithValue("$expires", nowMs + maxLeaseMs);
                update.Parameters.AddWithValue("$bTarget", nextTarget);
                update.Parameters.AddWithValue("$bCaller", nextCaller);
                update.Parameters.AddWithValue("$seq", nextSeq);
                update.Parameters.AddWithValue("$conn", connectionId.ToString());
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return (true, deltaTarget, deltaCaller);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<(long DeltaToTarget, long DeltaToCaller, long TotalToTarget, long TotalToCaller)> MarkClosedAsync(
        Guid connectionId,
        long bytesToTarget,
        long bytesToCaller,
        long reportSeq,
        AuditEvent closing,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);
            await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            long prevTarget = 0, prevCaller = 0, prevSeq = -1;
            var found = false;
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText = "SELECT last_bytes_to_target, last_bytes_to_caller, last_report_seq FROM direct_lease_occupancy WHERE connection_id = $conn AND state <> 'closed';";
                select.Parameters.AddWithValue("$conn", connectionId.ToString());
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    found = true;
                    prevTarget = reader.GetInt64(0);
                    prevCaller = reader.GetInt64(1);
                    prevSeq = reader.GetInt64(2);
                }
            }

            if (!found)
                return (0, 0, Math.Max(0, bytesToTarget), Math.Max(0, bytesToCaller));

            var nextTarget = reportSeq > prevSeq ? Math.Max(prevTarget, bytesToTarget) : prevTarget;
            var nextCaller = reportSeq > prevSeq ? Math.Max(prevCaller, bytesToCaller) : prevCaller;
            var nextSeq = Math.Max(prevSeq, reportSeq);
            var deltaTarget = reportSeq >= prevSeq ? nextTarget - prevTarget : 0;
            var deltaCaller = reportSeq >= prevSeq ? nextCaller - prevCaller : 0;

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE direct_lease_occupancy
                    SET state = 'closed', expires_at_utc = $closedAt,
                        last_bytes_to_target = $bTarget,
                        last_bytes_to_caller = $bCaller,
                        last_report_seq = $seq
                    WHERE connection_id = $conn;
                    """;
                update.Parameters.AddWithValue("$closedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                update.Parameters.AddWithValue("$bTarget", nextTarget);
                update.Parameters.AddWithValue("$bCaller", nextCaller);
                update.Parameters.AddWithValue("$seq", nextSeq);
                update.Parameters.AddWithValue("$conn", connectionId.ToString());
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            await AuditService.InsertAsync(connection, tx,
                closing with { BytesToTarget = nextTarget, BytesToCaller = nextCaller }, runtime.InstanceId, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (deltaTarget, deltaCaller, nextTarget, nextCaller);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS direct_lease_occupancy (
                connection_id TEXT PRIMARY KEY,
                server_instance_id TEXT NOT NULL,
                caller_client_id TEXT NOT NULL,
                target_client_id TEXT NOT NULL,
                channel_id TEXT NOT NULL,
                mapping_id TEXT NOT NULL,
                caller_session_id TEXT NOT NULL,
                target_session_id TEXT NOT NULL,
                direct_mode TEXT NOT NULL,
                encrypted INTEGER NOT NULL,
                max_lease_ms INTEGER NOT NULL,
                granted_at_utc INTEGER NOT NULL,
                expires_at_utc INTEGER NOT NULL,
                state TEXT NOT NULL,
                last_bytes_to_target INTEGER NOT NULL,
                last_bytes_to_caller INTEGER NOT NULL,
                last_report_seq INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_direct_lease_state ON direct_lease_occupancy (state, expires_at_utc);
            """;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        SecretFilePermissions.PrepareDatabase(FilePath);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = FilePath, DefaultTimeout = 5 }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            SecretFilePermissions.RestrictDatabase(FilePath);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
