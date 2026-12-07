using System.Text.Json.Serialization;

namespace RelayLink.Protocol;

public static class PeerRoutingPolicies
{
    public const string RelayOnly = "relayOnly";
    public const string PreferDirect = "preferDirect";

    public static bool IsValid(string? policy) => policy is RelayOnly or PreferDirect;
}

public static class PeerDirectModes
{
    public const string QuicEncrypted = "quic_encrypted";
    public const string TcpPlaintext = "tcp_plaintext";
}

public static class PeerTransportPaths
{
    public const string Relay = "relay";
    public const string DirectQuic = "direct_quic";
    public const string DirectTcp = "direct_tcp";
}

public sealed record PeerDirectPolicySnapshot(
    IReadOnlyList<string> AllowedCidrs,
    IReadOnlyList<string> AllowedPortRanges,
    int ProbeTimeoutMs,
    int LeaseDurationSeconds,
    int LeaseRenewIntervalSeconds,
    IReadOnlyList<string> StunServers,
    int MaxProbesPerMinutePerPeer,
    int MaxConcurrentProbesPerPeer,
    int MaxProbesPerMinutePerDestIp,
    int MaxConcurrentProbesPerDestIp,
    int MaxUnauthenticatedPlaintextTcpAccepts);

public sealed record RegisterMessage(string ClientId, string Secret, string AgentVersion, string? E2eCertificateSha256 = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RelayControlReady { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MappingEncryptionStatus { get; init; }
    public bool PeerRoutingPolicyStatus { get; init; }
    public bool PeerDirectLeaseAckReady { get; init; }
    public bool DirectAuthV2 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UpdateCapability { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentPlatformDescriptor? Platform { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PeerDirectQuicReady { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PeerDirectPlainTcpReady { get; init; }
}
public sealed record RegisterAcceptedMessage(Guid SessionId, string ConfigVersion, ClientConfigSnapshot Config, int HeartbeatIntervalSeconds, int HeartbeatTimeoutSeconds)
{
    // Delivered at registration. Older peers ignore these fields. 0 disables TCP idle timeout.
    public int HalfCloseDrainTimeoutSeconds { get; init; } = 300;
    public int TcpIdleTimeoutSeconds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RelayControlReady { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UpdateCapability { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServerVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdateServiceState { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PeerDirectQuicReady { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PeerDirectPlainTcpReady { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PeerDirectPolicySnapshot? PeerDirectPolicy { get; init; }
}
public sealed record ConfigAckMessage(Guid SessionId, string ConfigVersion);
public sealed record ConfigUpdateMessage(Guid SessionId, string ConfigVersion, ClientConfigSnapshot Config);
public sealed record ReadyMessage(Guid SessionId);
public sealed record PingMessage(long Sequence);
public sealed record PongMessage(long Sequence);
public sealed record OpenMessage(Guid SessionId, Guid ConnectionId, string ChannelId, string ConfigVersion, string Token, int RemainingOpenTimeoutMs, HttpIngressContext? HttpIngress = null);
public sealed record OpenFailedMessage(Guid SessionId, Guid ConnectionId, ErrorCode ErrorCode);
public sealed record CancelOpenMessage(Guid SessionId, Guid ConnectionId, ErrorCode Reason);
public sealed record BindDataMessage(Guid SessionId, Guid ConnectionId, string ChannelId, string Token);
public sealed record BindAcceptedMessage(Guid ConnectionId);
public sealed record TargetReadyMessage(Guid ConnectionId, int TargetConnectDurationMs);
public sealed record StartMessage(Guid ConnectionId);
public sealed record ErrorMessage(ErrorCode Code,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ControlRejectionReason? Reason = null);
public sealed record ResetMessage(ErrorCode Code);
public sealed record PeerOpenRequestMessage(Guid RequestId, string MappingId);
public sealed record PeerOpenGrantedMessage(Guid RequestId, Guid ConnectionId, Guid SessionId, string Token, bool EndToEndEncryptionEnabled = true, string TransportProtocol = "tcp", HttpIngressContext? HttpIngress = null)
{
    // Sum of the server open timeout and the target channel connect timeout.
    // 0 means an older peer omitted the field.
    public int SetupTimeoutMilliseconds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PeerRelayBinding? RelayBinding { get; init; }
}
public sealed record PeerOpenMessage(Guid ConnectionId, Guid SessionId, string CallerClientId, string ChannelId, string Token, bool EndToEndEncryptionEnabled = true, string TransportProtocol = "tcp", HttpIngressContext? HttpIngress = null)
{
    public int SetupTimeoutMilliseconds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PeerRelayBinding? RelayBinding { get; init; }
}
public sealed record PeerRelayBinding(Guid ConnectionId, Guid AttemptId, Guid CallerSessionId, Guid TargetSessionId,
    string CallerClientId, string TargetClientId, string MappingId, string ChannelId, string TransportProtocol, bool EndToEndEncryptionEnabled);
public sealed record PeerRelaySignal(PeerRelayBinding Binding, string HandshakeId)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PreparationId { get; init; }
}
public sealed record PeerBindDataMessage(Guid ConnectionId, Guid SessionId, string Token, string Role);
public sealed record PeerBindAcceptedMessage(Guid ConnectionId);
public sealed record PeerOpenRejectedMessage(Guid RequestId, ErrorCode ErrorCode);

public sealed record ClientConfigSnapshot(
    string ClientId,
    string DisplayName,
    int MaxConnections,
    int MaxPendingConnections,
    IReadOnlyList<ChannelSnapshot> Channels)
{
    public IReadOnlyList<OutboundMappingSnapshot> OutboundMappings { get; init; } = [];
}

public sealed record OutboundMappingSnapshot(string MappingId, bool Enabled, string LocalAddress, string TargetClientId, string TargetChannelId, string AccessSecret, string TargetCertificateSha256)
{
    public string ApplicationProtocol { get; init; } = "raw";
    public HttpPeerOptions? Http { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? EndToEndEncryptionEnabled { get; init; }
    public string TransportProtocol { get; init; } = "tcp";
    public int UdpIdleTimeoutSeconds { get; init; } = 60;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PeerRoutingPolicy { get; init; }
}
public sealed record PeerMappingAddress(string MappingId, string LocalAddress, int LocalPort);
public sealed record PeerMappingStatusMessage(Guid SessionId, string ConfigVersion, IReadOnlyList<PeerMappingAddress> Addresses);

public sealed record ChannelSnapshot(
    string ChannelId,
    string DisplayName,
    bool Enabled,
    string TargetHost,
    int TargetPort,
    int MaxConnections,
    int TargetConnectTimeoutSeconds)
{
    public string ApplicationProtocol { get; init; } = "raw";
    public HttpProxyOptions? Http { get; init; }
    public string TransportProtocol { get; init; } = "tcp";
    public int UdpIdleTimeoutSeconds { get; init; } = 60;
    public bool AuthorizedClientsOnly { get; init; }
    public bool EndToEndEncryptionEnabled { get; init; } = true;
    public string? AccessSecret { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PeerRoutingPolicy { get; init; }
}

public sealed record PeerDirectCandidate(string Address, int Port, string Kind, string Transport);
public sealed record PeerDirectStartMessage(
    PeerRelayBinding Binding,
    int AttemptSeq,
    string DirectMode,
    string ServerChallenge,
    int ProbeTimeoutMs,
    int LeaseDurationSeconds,
    int LeaseRenewIntervalSeconds,
    string? EphemeralBindKey = null,
    string? TargetCertificateSha256 = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RequestId { get; init; }
    public bool ConfirmFirstLease { get; init; }
    public bool DirectAuthV2 { get; init; }
}
public sealed record PeerDirectCandidatesMessage(Guid ConnectionId, Guid AttemptId, int AttemptSeq, IReadOnlyList<PeerDirectCandidate> Candidates);
public sealed record PeerDirectReadyMessage(PeerRelayBinding Binding, int AttemptSeq, string HandshakeId, string DirectPath);
public sealed record PeerDirectLeaseGrantMessage(Guid ConnectionId, Guid AttemptId, int AttemptSeq, Guid LeaseId, int LeaseDurationMs, string ServerNonce, bool IsRenewal = false, long RenewalSeq = 0);
public sealed record PeerDirectLeaseAckMessage(Guid ConnectionId, Guid AttemptId, int AttemptSeq, Guid LeaseId);
public sealed record PeerDirectPrepareMessage(PeerRelayBinding Binding, int AttemptSeq, string HandshakeId, Guid PreparationId);
public sealed record PeerDirectTargetReadyMessage(PeerRelayBinding Binding, int AttemptSeq, string HandshakeId, Guid? PreparationId = null);
public sealed record PeerDirectCancelMessage(Guid ConnectionId, Guid AttemptId, int AttemptSeq, string ReasonCode, bool AuthFailed = false);
public sealed record PeerDirectCancelAckMessage(Guid ConnectionId, Guid AttemptId, int AttemptSeq, bool TargetDialed = false);
public sealed record PeerDirectLeaseRenewMessage(Guid ConnectionId, Guid AttemptId, int AttemptSeq, Guid LeaseId, long BytesToTarget, long BytesToCaller, long ReportSeq, long RenewalSeq = 0);
public sealed record PeerDirectRevokeMessage(Guid ConnectionId, Guid AttemptId, string ReasonCode);
public sealed record PeerDirectClosedMessage(Guid ConnectionId, Guid AttemptId, int AttemptSeq, string ReasonCode, long BytesToTarget, long BytesToCaller, long ReportSeq);
