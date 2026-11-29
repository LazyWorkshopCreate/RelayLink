using Microsoft.Data.Sqlite;
using RelayLink.Server.Configuration;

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
    long ExpiresAtMs,
    bool ExpiredWhileDown);

/// <summary>
/// Persists active peer direct connection lease occupancy in SQLite before first-lease grant
/// so server restarts conservatively preserve shared quota until lease expiry.
/// </summary>
public sealed class DirectLeaseStore(ServerRuntime runtime, ILogger<DirectLeaseStore> logger)
{
    public const long SafetyMarginMs = 2_000;
    private readonly SemaphoreSlim gate = new(1, 1);
    private string FilePath => runtime.Configuration.Server.Audit!.FilePath;

    public async Task<IReadOnlyList<RecoveredDirectLease>> InitializeAndRecoverAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);

            var rows = new List<RecoveredDirectLease>();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await using (var select = connection.CreateCommand())
            {
                select.CommandText = """
                    SELECT connection_id, caller_client_id, target_client_id, channel_id, mapping_id,
                           direct_mode, encrypted, max_lease_ms, granted_at_utc, expires_at_utc
                    FROM direct_lease_occupancy
                    WHERE state IN ('active', 'awaiting_lease_expiry')
                      AND server_instance_id <> $instance;
                    """;
                select.Parameters.AddWithValue("$instance", runtime.InstanceId.ToString());
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var granted = reader.GetInt64(8);
                    var expires = reader.GetInt64(9);
                    var maxLeaseMs = reader.GetInt64(7);
                    // Cap remaining expiry conservatively by max_lease_ms + margin from now/grant.
                    var conservativeExpiry = Math.Min(expires + SafetyMarginMs, nowMs + maxLeaseMs + SafetyMarginMs);
                    var expired = nowMs >= expires + SafetyMarginMs;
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
                        conservativeExpiry,
                        expired));
                }
            }

            if (rows.Count > 0)
            {
                await using var mark = connection.CreateCommand();
                mark.CommandText = """
                    UPDATE direct_lease_occupancy
                    SET state = CASE
                        WHEN expires_at_utc + $margin <= $now THEN 'expired_on_restart'
                        ELSE 'awaiting_lease_expiry'
                    END
                    WHERE state IN ('active', 'awaiting_lease_expiry')
                      AND server_instance_id <> $instance;
                    """;
                mark.Parameters.AddWithValue("$margin", SafetyMarginMs);
                mark.Parameters.AddWithValue("$now", nowMs);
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
        CancellationToken cancellationToken)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO direct_lease_occupancy (
                    connection_id, server_instance_id, caller_client_id, target_client_id, channel_id, mapping_id,
                    caller_session_id, target_session_id, direct_mode, encrypted, max_lease_ms,
                    granted_at_utc, expires_at_utc, state, last_bytes_to_target, last_bytes_to_caller, last_report_seq)
                VALUES ($conn, $instance, $caller, $target, $channel, $mapping,
                        $callerSess, $targetSess, $mode, $enc, $maxLease,
                        $granted, $expires, 'active', 0, 0, 0)
                ON CONFLICT(connection_id) DO UPDATE SET
                    expires_at_utc = excluded.expires_at_utc,
                    state = 'active';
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
        }
        finally
        {
            gate.Release();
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

            var nextTarget = Math.Max(prevTarget, Math.Max(0, bytesToTarget));
            var nextCaller = Math.Max(prevCaller, Math.Max(0, bytesToCaller));
            var nextSeq = Math.Max(prevSeq, reportSeq);
            var deltaTarget = reportSeq > prevSeq ? nextTarget - prevTarget : 0;
            var deltaCaller = reportSeq > prevSeq ? nextCaller - prevCaller : 0;

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE direct_lease_occupancy
                    SET expires_at_utc = $expires,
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
                select.CommandText = "SELECT last_bytes_to_target, last_bytes_to_caller, last_report_seq FROM direct_lease_occupancy WHERE connection_id = $conn;";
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

            var nextTarget = Math.Max(prevTarget, Math.Max(0, bytesToTarget));
            var nextCaller = Math.Max(prevCaller, Math.Max(0, bytesToCaller));
            var nextSeq = Math.Max(prevSeq, reportSeq);
            var deltaTarget = reportSeq >= prevSeq ? nextTarget - prevTarget : 0;
            var deltaCaller = reportSeq >= prevSeq ? nextCaller - prevCaller : 0;

            await using (var update = connection.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = """
                    UPDATE direct_lease_occupancy
                    SET state = 'closed',
                        last_bytes_to_target = $bTarget,
                        last_bytes_to_caller = $bCaller,
                        last_report_seq = $seq
                    WHERE connection_id = $conn;
                    """;
                update.Parameters.AddWithValue("$bTarget", nextTarget);
                update.Parameters.AddWithValue("$bCaller", nextCaller);
                update.Parameters.AddWithValue("$seq", nextSeq);
                update.Parameters.AddWithValue("$conn", connectionId.ToString());
                await update.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return (deltaTarget, deltaCaller, nextTarget, nextCaller);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task MarkRecoveredSettledAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await EnsureSchemaAsync(connection, cancellationToken);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE direct_lease_occupancy SET state = 'closed' WHERE connection_id = $conn;";
            cmd.Parameters.AddWithValue("$conn", connectionId.ToString());
            await cmd.ExecuteNonQueryAsync(cancellationToken);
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
