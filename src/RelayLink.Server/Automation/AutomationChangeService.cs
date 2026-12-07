using System.Text.Json;
using Microsoft.Data.Sqlite;
using RelayLink.Server.Configuration;
using RelayLink.Server.Runtime;

namespace RelayLink.Server.Automation;

/// <summary>
/// C 类结构性变更申请。只能生成申请，由管理员在管理页面批准后执行一次。
/// 执行分两段并带 applying 中间态：配置写入与状态落库是两个存储、无跨库事务，
/// 因此用 applying 暴露「执行中」，启动时以同一申请的持久化执行结果恢复。
/// </summary>
public sealed class AutomationChangeService(
    AutomationStore store,
    ChannelConfigurationEditor channelEditor,
    ClientConfigurationEditor clientEditor,
    ServerRuntime runtime,
    ConfigurationWriteLock writeLock,
    AuditService audit,
    ILogger<AutomationChangeService> logger,
    IHostApplicationLifetime? lifetime = null)
{
    public static readonly IReadOnlyList<string> SupportedTypes =
    ["client.create", "client.delete", "channel.create", "channel.delete", "mapping.create", "channel.security"];

    public const int ExpiryHours = 24;

    public sealed record Submission(bool Ok, string? ErrorCode, string? Message, ChangeRequest? Request);
    public sealed record Execution(bool Ok, string? ErrorCode, string? Message, ChangeState State);

    public async Task<Submission> SubmitAsync(string type, JsonElement target, JsonElement payload, string? reason,
        string requestedBy, string idempotencyKey, CancellationToken cancellationToken,
        string? deviceThumbprint = null, Guid? grantId = null)
    {
        if (!SupportedTypes.Contains(type, StringComparer.Ordinal))
            return new Submission(false, AutomationErrors.ValidationFailed, $"不支持的变更类型：{type}。", null);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || !Guid.TryParse(idempotencyKey, out _))
            return new Submission(false, AutomationErrors.ValidationFailed, "Idempotency-Key 必须是非空 UUID。", null);

        var targetKey = BuildTargetKey(type, target);
        if (targetKey is null)
            return new Submission(false, AutomationErrors.ValidationFailed, "target 字段不完整。", null);

        if (type == "credential.delete")
            return new Submission(false, AutomationErrors.RequiresChangeRequest,
                "凭据删除请在管理页面执行；自动化接口不接受凭据变更申请。", null);

        var validation = ValidatePayload(type, target, payload);
        if (validation is not null)
            return new Submission(false, AutomationErrors.ValidationFailed, validation, null);

        var selfProtected = SelfProtectionConflict(type, targetKey);
        if (selfProtected is not null)
            return new Submission(false, AutomationErrors.Conflict, selfProtected, null);

        var canonicalPayload = JsonSerializer.Serialize(payload, AutomationJson.Options);
        var now = DateTimeOffset.UtcNow;
        var request = new ChangeRequest(Guid.NewGuid(), type, targetKey, canonicalPayload, reason, requestedBy,
            ChangeState.Pending, now, now.AddHours(ExpiryHours), null, null, null, idempotencyKey)
        {
            DeviceThumbprint = deviceThumbprint
        };

        var (created, existingIdempotent, existingOpen) = await store.TrySubmitChangeAsync(request, cancellationToken);
        if (!created)
        {
            if (existingIdempotent is not null)
            {
                if (existingIdempotent.Type != type ||
                    existingIdempotent.TargetKey != targetKey ||
                    !string.Equals(NormalizeJson(existingIdempotent.PayloadJson), canonicalPayload, StringComparison.Ordinal) ||
                    !string.Equals(existingIdempotent.DeviceThumbprint, deviceThumbprint, StringComparison.Ordinal) ||
                    !string.Equals(existingIdempotent.RequestedBy, requestedBy, StringComparison.Ordinal))
                    return new Submission(false, AutomationErrors.Conflict, "该 Idempotency-Key 已用于不同的变更或主体。", existingIdempotent);
                return new Submission(true, null, null, existingIdempotent);
            }
            if (existingOpen is not null)
                return new Submission(false, AutomationErrors.Conflict,
                    $"该目标已有未完成的申请（{existingOpen.ChangeRequestId}），请先处理。", existingOpen);
        }

        await TryAuditAsync("automation_change_requested", "accepted", request.ChangeRequestId, requestedBy, cancellationToken, grantId, deviceThumbprint);
        return new Submission(true, null, null, request);
    }

    /// <summary>
    /// 自动化接入通道/映射的自保护：删除承载自身的通道或映射、或改其加密开关，
    /// 都会让 CLI 当场断开。B 类 PATCH 已有同款保护（AutomationEndpoints.IsAutomationChannel），
    /// C 类提交路径在此对齐。
    /// </summary>
    private string? SelfProtectionConflict(string type, string targetKey)
    {
        if (runtime.Configuration.Server.Automation is not { } automation) return null;
        var parts = targetKey.Split('/');
        var clientId = parts[0];
        var second = parts.Length > 1 ? parts[1] : null;
        if (!runtime.Configuration.Clients.TryGetValue(clientId, out var client)) return null;

        var isAutomationChannel = (ChannelConfiguration channel) =>
            channel.TargetPort == automation.Port &&
            ConfigurationLoader.IsLoopbackOrUnspecifiedHost(channel.TargetHost);

        switch (type)
        {
            case "client.delete":
                return client.Channels.Any(isAutomationChannel)
                    ? $"客户端 {clientId} 承载当前自动化接入通道，禁止经自动化删除；请改走管理页面。"
                    : null;
            case "channel.delete" when second is not null:
                var channel = client.Channels.SingleOrDefault(item => item.ChannelId == second);
                return channel is not null && isAutomationChannel(channel)
                    ? $"通道 {targetKey} 是当前自动化接入通道，禁止经自动化删除；请改走管理页面。"
                    : null;
            case "channel.security" when second is not null:
                var secured = client.Channels.SingleOrDefault(item => item.ChannelId == second);
                return secured is not null && isAutomationChannel(secured)
                    ? $"通道 {targetKey} 是当前自动化接入通道，禁止经自动化修改加密开关；请改走管理页面。"
                    : null;
            case "mapping.create" when second is not null:
                // 映射指向自动化通道属正常使用（CLI 自己就靠它），不拦。
                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// 提交时的校验：复用既有编辑器的校验语义，但不落盘。
    /// 真正的写入只在管理员批准后的执行阶段发生。
    /// </summary>
    private static string? ValidatePayload(string type, JsonElement target, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return "payload 必须是 JSON 对象。";
        foreach (var property in payload.EnumerateObject())
        {
            // 明确拒绝任何形似秘密的字段：凭据写入永不经过自动化接口。
            if (property.Name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                property.Name.Contains("privateKey", StringComparison.OrdinalIgnoreCase))
                return $"payload 不接受秘密字段：{property.Name}。";
        }

        var targetClientId = GetString(target, "clientId");
        var targetChannelId = GetString(target, "channelId");
        var targetMappingId = GetString(target, "mappingId");

        switch (type)
        {
            case "client.create" or "client.delete":
            {
                var payloadClientId = GetString(payload, "clientId");
                if (string.IsNullOrWhiteSpace(payloadClientId))
                    return $"{type} 需要 clientId。";
                if (!string.Equals(payloadClientId, targetClientId, StringComparison.Ordinal))
                    return "payload.clientId 必须与 target.clientId 一致。";
                return null;
            }
            case "channel.create" or "channel.delete":
            {
                var payloadChannelId = GetString(payload, "channelId");
                if (string.IsNullOrWhiteSpace(payloadChannelId))
                    return $"{type} 需要 channelId。";
                if (!string.Equals(payloadChannelId, targetChannelId, StringComparison.Ordinal))
                    return "payload.channelId 必须与 target.channelId 一致。";
                var payloadClientId = GetString(payload, "clientId");
                if (payloadClientId is not null && !string.Equals(payloadClientId, targetClientId, StringComparison.Ordinal))
                    return "payload.clientId 与 target.clientId 不一致。";
                return null;
            }
            case "channel.security":
            {
                var payloadChannelId = GetString(payload, "channelId");
                if (payloadChannelId is not null && !string.Equals(payloadChannelId, targetChannelId, StringComparison.Ordinal))
                    return "payload.channelId 与 target.channelId 不一致。";
                if (GetBool(payload, "endToEndEncryptionEnabled") is null)
                    return "channel.security 只支持布尔字段 endToEndEncryptionEnabled。";
                return null;
            }
            case "mapping.create":
            {
                var remoteClient = GetString(payload, "targetClientId");
                var remoteChannel = GetString(payload, "targetChannelId");
                if (string.IsNullOrWhiteSpace(remoteClient) || string.IsNullOrWhiteSpace(remoteChannel))
                    return "mapping.create 需要非空字符串 targetClientId 与 targetChannelId。";
                if (!string.Equals(targetMappingId, $"{remoteClient}-{remoteChannel}", StringComparison.Ordinal))
                    return "target.mappingId 必须等于 <targetClientId>-<targetChannelId>。";
                return null;
            }
            default:
                return null;
        }
    }

    private static string? BuildTargetKey(string type, JsonElement target)
    {
        if (target.ValueKind != JsonValueKind.Object) return null;
        var clientId = GetString(target, "clientId");
        var channelId = GetString(target, "channelId");
        var mappingId = GetString(target, "mappingId");
        return type switch
        {
            "client.create" or "client.delete" => string.IsNullOrWhiteSpace(clientId) ? null : clientId,
            "channel.create" or "channel.delete" or "channel.security" =>
                string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(channelId) ? null : $"{clientId}/{channelId}",
            "mapping.create" =>
                string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(mappingId) ? null : $"{clientId}/{mappingId}",
            "credential.delete" =>
                string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(channelId) ? null : $"{clientId}/{channelId}",
            _ => null
        };
    }

    public async Task<IReadOnlyList<ChangeRequest>> ListAsync(ChangeState? state, CancellationToken cancellationToken, string? deviceThumbprint = null) =>
        await store.ListChangesAsync(state, 200, cancellationToken, deviceThumbprint);

    public async Task<ChangeRequest?> GetAsync(Guid changeRequestId, CancellationToken cancellationToken) =>
        await store.GetChangeAsync(changeRequestId, cancellationToken);

    /// <summary>
    /// 管理员批准：pending → approved，并写审计。只改状态，不执行。
    /// </summary>
    public async Task<Execution> ApproveAsync(Guid changeRequestId, string admin, CancellationToken cancellationToken)
    {
        var existing = await store.GetChangeAsync(changeRequestId, cancellationToken);
        if (existing is null) return new Execution(false, AutomationErrors.NotFound, "申请不存在。", ChangeState.Pending);
        if (existing.State == ChangeState.Expired || existing.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return new Execution(false, AutomationErrors.Conflict, "该申请已超过 24 小时有效期，已自动过期。", ChangeState.Expired);
        var changed = await store.TransitionChangeAsync(changeRequestId, ChangeState.Approved, [ChangeState.Pending], admin, null,
            DateTimeOffset.UtcNow, cancellationToken);
        if (!changed) return new Execution(false, AutomationErrors.Conflict, "该申请不在待批准状态。", existing.State);
        await TryAuditAsync("automation_change_approved", "accepted", changeRequestId, admin, cancellationToken, deviceThumbprint: existing.DeviceThumbprint);
        return new Execution(true, null, null, ChangeState.Approved);
    }

    public async Task<Execution> RejectAsync(Guid changeRequestId, string admin, string? reason, CancellationToken cancellationToken)
    {
        var existing = await store.GetChangeAsync(changeRequestId, cancellationToken);
        if (existing is null) return new Execution(false, AutomationErrors.NotFound, "申请不存在。", ChangeState.Pending);
        var changed = await store.TransitionChangeAsync(changeRequestId, ChangeState.Rejected,
            [ChangeState.Pending, ChangeState.Approved], admin, reason, DateTimeOffset.UtcNow, cancellationToken, requireUnexpired: false);
        if (!changed) return new Execution(false, AutomationErrors.Conflict, "该申请已终结。", existing.State);
        await TryAuditAsync("automation_change_rejected", "denied", changeRequestId, admin, cancellationToken, deviceThumbprint: existing.DeviceThumbprint);
        return new Execution(true, null, null, ChangeState.Rejected);
    }

    public async Task<Execution> CancelAsync(Guid changeRequestId, string actor, CancellationToken cancellationToken,
        string? requiredDeviceThumbprint = null, Guid? grantId = null)
    {
        var existing = await store.GetChangeAsync(changeRequestId, cancellationToken);
        if (existing is null || (requiredDeviceThumbprint is not null && !string.Equals(existing.DeviceThumbprint, requiredDeviceThumbprint, StringComparison.Ordinal)))
            return new Execution(false, AutomationErrors.NotFound, "申请不存在。", ChangeState.Cancelled);
        if (existing.State == ChangeState.Expired || existing.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return new Execution(false, AutomationErrors.Conflict, "该申请已过期。", ChangeState.Expired);

        var changed = await store.TransitionChangeAsync(changeRequestId, ChangeState.Cancelled,
            [ChangeState.Pending], actor, "cancelled by requester", DateTimeOffset.UtcNow, cancellationToken,
            requireUnexpired: true, requiredDeviceThumbprint: requiredDeviceThumbprint);
        if (!changed) return new Execution(false, AutomationErrors.Conflict, "只有待批准的申请可以撤销。", existing.State);
        await TryAuditAsync("automation_change_cancelled", "accepted", changeRequestId, actor, cancellationToken, grantId, existing.DeviceThumbprint);
        return new Execution(true, null, null, ChangeState.Cancelled);
    }

    /// <summary>
    /// 执行一次。顺序是：置 applying 并落库 → 在配置写锁内写入配置 → 置 applied 并落库。
    /// 执行进入 applying 后使用独立期限，写入最终 applied 或 failed。
    /// </summary>
    public async Task<Execution> ExecuteAsync(Guid changeRequestId, string admin, CancellationToken cancellationToken)
    {
        var request = await store.GetChangeAsync(changeRequestId, cancellationToken);
        if (request is null) return new Execution(false, AutomationErrors.NotFound, "申请不存在。", ChangeState.Pending);
        if (request.State == ChangeState.Expired || request.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return new Execution(false, AutomationErrors.Conflict, "该申请已超过 24 小时有效期，已自动过期。", ChangeState.Expired);
        if (request.State is not ChangeState.Approved)
            return new Execution(false, AutomationErrors.ChangeRequestNotApproved, "只有已批准的申请可以执行。", request.State);

        if (!await store.TransitionChangeAsync(changeRequestId, ChangeState.Applying, [ChangeState.Approved], admin, null,
                DateTimeOffset.UtcNow, cancellationToken))
            return new Execution(false, AutomationErrors.Conflict, "该申请状态已变化或已过期。", request.State);

        var execution = Task.Run(() => FinishExecutionAsync(request, admin));
        try { return await execution.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = ObserveExecutionAsync(execution, changeRequestId);
            throw;
        }
    }

    private async Task<Execution> FinishExecutionAsync(ChangeRequest request, string admin)
    {
        var changeRequestId = request.ChangeRequestId;
        var state = ChangeState.Applied;
        string? failure = null;
        var committed = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await TryAuditAsync("automation_change_applying", "accepted", changeRequestId, admin, deadline.Token,
                deviceThumbprint: request.DeviceThumbprint);
            await ApplyAsync(request, () => committed = true, deadline.Token);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Automation change {ChangeRequestId} of type {Type} failed.", changeRequestId, request.Type);
            if (!committed)
            {
                state = ChangeState.Failed;
                failure = exception is OperationCanceledException ? "变更执行超时。" : exception.Message;
            }
        }

        using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            if (!await RecordFinalStateAsync(request, state, admin, failure, settlement.Token))
                return new Execution(false, AutomationErrors.Conflict, "无法确认变更的终态。", ChangeState.Applying);
        }
        catch (Exception exception) when (IsSettlementFailure(exception))
        {
            logger.LogWarning(exception, "Scheduling reconciliation for automation change {ChangeRequestId}.", changeRequestId);
            _ = RetrySettlementAsync(request, state, admin, failure, lifetime?.ApplicationStopping ?? CancellationToken.None);
            return new Execution(false, AutomationErrors.StorageUnavailable, "配置更新已结束，变更状态正在对账。", ChangeState.Applying);
        }

        try
        {
            await TryAuditAsync(state == ChangeState.Applied ? "automation_change_applied" : "automation_change_failed",
                state == ChangeState.Applied ? "accepted" : "failed", changeRequestId, admin, settlement.Token,
                deviceThumbprint: request.DeviceThumbprint);
        }
        catch (OperationCanceledException) when (settlement.IsCancellationRequested)
        {
            logger.LogWarning("Terminal audit timed out for automation change {ChangeRequestId}.", changeRequestId);
        }
        return failure is null
            ? new Execution(true, null, null, state)
            : new Execution(false, AutomationErrors.ValidationFailed, failure, state);
    }

    private async Task<bool> RecordFinalStateAsync(ChangeRequest request, ChangeState state, string actor, string? failure,
        CancellationToken cancellationToken)
    {
        await store.RecordExecutionOutcomeAsync(request.ChangeRequestId, state, failure, cancellationToken);
        return await store.TransitionChangeAsync(request.ChangeRequestId, state, [ChangeState.Applying], actor, failure,
            DateTimeOffset.UtcNow, cancellationToken, requireUnexpired: false);
    }

    private static bool IsSettlementFailure(Exception exception) =>
        exception is SqliteException or IOException or UnauthorizedAccessException or OperationCanceledException;

    private async Task RetrySettlementAsync(ChangeRequest request, ChangeState state, string admin, string? failure,
        CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    var changed = await RecordFinalStateAsync(request, state, admin, failure, deadline.Token);

                    if (changed)
                        await TryAuditAsync(state == ChangeState.Applied ? "automation_change_applied" : "automation_change_failed",
                            state == ChangeState.Applied ? "accepted" : "failed", request.ChangeRequestId, admin, deadline.Token,
                            deviceThumbprint: request.DeviceThumbprint);
                    return;
                }
                catch (Exception exception) when (IsSettlementFailure(exception) && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Automation change {ChangeRequestId} still awaits reconciliation.", request.ChangeRequestId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Automation change {ChangeRequestId} reconciliation stopped.", request.ChangeRequestId);
        }
    }

    private async Task ObserveExecutionAsync(Task execution, Guid changeRequestId)
    {
        try { await execution; }
        catch (Exception exception)
        {
            logger.LogError(exception, "Detached automation change {ChangeRequestId} could not record its terminal state.", changeRequestId);
        }
    }

    private async Task ApplyAsync(ChangeRequest request, Action onCommitted, CancellationToken cancellationToken)
    {
        using var payload = JsonDocument.Parse(request.PayloadJson);
        var root = payload.RootElement;
        var parts = request.TargetKey.Split('/');
        var clientId = parts[0];
        var channelId = parts.Length > 1 ? parts[1] : null;

        switch (request.Type)
        {
            case "client.create":
                await clientEditor.CreateAsync(new ClientCreateRequest(
                    clientId, GetString(root, "displayName") ?? clientId, true,
                    GetInt(root, "maxConnections") ?? 100, GetInt(root, "maxPendingConnections") ?? 20,
                    GetString(root, "agentServerHost") ?? runtime.Configuration.Server.Tunnel.DefaultAgentServerHost)
                {
                    Tags = GetStringArray(root, "tags") ?? []
                }, cancellationToken, onCommitted);
                break;
            case "client.delete":
                await clientEditor.DeleteAsync(clientId, cancellationToken, onCommitted);
                break;
            case "channel.create":
                await channelEditor.CreateAsync(clientId, new ChannelCreateRequest(
                    channelId!, GetString(root, "displayName") ?? channelId!, GetBool(root, "enabled") ?? true,
                    GetString(root, "listenAddress") ?? "0.0.0.0", GetInt(root, "listenPort") ?? 0,
                    GetString(root, "targetHost") ?? "127.0.0.1", GetInt(root, "targetPort") ?? 0,
                    GetInt(root, "maxConnections") ?? 10, GetInt(root, "targetConnectTimeoutSeconds") ?? 20)
                {
                    TransportProtocol = GetString(root, "transportProtocol"),
                    UdpIdleTimeoutSeconds = GetInt(root, "udpIdleTimeoutSeconds"),
                    AuthorizedClientsOnly = GetBool(root, "authorizedClientsOnly"),
                    EndToEndEncryptionEnabled = GetBool(root, "endToEndEncryptionEnabled"),
                    PeerRoutingPolicy = GetString(root, "peerRoutingPolicy"),
                    Tags = GetStringArray(root, "tags") ?? [],
                    SecurityGroupId = GetString(root, "securityGroupId")
                }, cancellationToken, onCommitted);
                break;
            case "channel.delete":
                await channelEditor.DeleteAsync(clientId, channelId!, cancellationToken, onCommitted);
                break;
            case "mapping.create":
                await channelEditor.CreateMappingAsync(clientId, new MappingCreateRequest(
                    GetString(root, "targetClientId")!, GetString(root, "targetChannelId")!), cancellationToken, onCommitted);
                break;
            case "channel.security":
                await channelEditor.SetChannelEncryptionAsync(clientId, channelId!,
                    GetBool(root, "endToEndEncryptionEnabled") ?? throw new InvalidOperationException("Encryption value is required."),
                    cancellationToken, onCommitted);
                break;
            case "credential.delete":
                throw new InvalidOperationException("credential.delete 需要在管理页面执行：自动化接口只负责提交申请，凭据写入与删除始终由管理员在页面完成。");
            default:
                throw new InvalidOperationException($"Unsupported change type {request.Type}.");
        }
    }

    /// <summary>
    /// 启动对账只认可同一申请持久化的执行结果。缺少证明时需要管理员重新核对。
    /// </summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await writeLock.Gate.WaitAsync(cancellationToken);
        try
        {
            var applying = await store.ListApplyingChangesAsync(cancellationToken);
            foreach (var request in applying)
            {
                var outcome = request.ExecutionOutcome ?? ChangeState.Approved;
                var failure = request.ExecutionOutcome.HasValue
                    ? request.ExecutionFailure
                    : "无法确认中断的执行是否写入配置。请核对当前配置后再决定是否重试。";
                await store.TransitionChangeAsync(request.ChangeRequestId, outcome, [ChangeState.Applying], "reconciler",
                    failure, DateTimeOffset.UtcNow, cancellationToken, requireUnexpired: false);
                logger.LogWarning("Automation change {ChangeRequestId} was reconciled to {Outcome} after a restart.", request.ChangeRequestId, outcome);
            }
        }
        finally { writeLock.Gate.Release(); }
    }

    private async Task TryAuditAsync(string eventType, string outcome, Guid changeRequestId, string? actor, CancellationToken cancellationToken,
        Guid? grantId = null, string? deviceThumbprint = null)
    {
        try
        {
            await audit.RecordAsync(new AuditEvent(eventType, outcome)
            {
                Actor = actor ?? "automation",
                ReasonCode = changeRequestId.ToString(),
                AutomationGrantId = grantId,
                DeviceKeyThumbprint = deviceThumbprint
            }, cancellationToken);
        }
        catch (AuditUnavailableException)
        {
            logger.LogError("Audit unavailable for automation change {EventType} {ChangeRequestId}.", eventType, changeRequestId);
        }
    }

    private static string NormalizeJson(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return JsonSerializer.Serialize(doc.RootElement, AutomationJson.Options);
        }
        catch (JsonException)
        {
            return rawJson;
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;

    private static bool? GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static string[]? GetStringArray(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(item => item.GetString() ?? string.Empty).ToArray()
            : null;
}
