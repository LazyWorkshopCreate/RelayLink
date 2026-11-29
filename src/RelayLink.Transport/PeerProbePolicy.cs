using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using RelayLink.Protocol;

namespace RelayLink.Transport;

public readonly record struct ProbePortRange(int Start, int End)
{
    public bool Contains(int port) => port >= Start && port <= End;

    public static bool TryParse(string? value, out ProbePortRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        var dash = trimmed.IndexOf('-');
        if (dash < 0)
        {
            if (!int.TryParse(trimmed, out var single) || single is < 1 or > 65535) return false;
            range = new ProbePortRange(single, single);
            return true;
        }
        if (!int.TryParse(trimmed[..dash], out var start) ||
            !int.TryParse(trimmed[(dash + 1)..], out var end) ||
            start is < 1 or > 65535 || end is < 1 or > 65535 || start > end)
            return false;
        range = new ProbePortRange(start, end);
        return true;
    }
}

public sealed record ProbeDecision(bool Allowed, string Reason, IPEndPoint? NormalizedEndPoint);

/// <summary>
/// Evaluates peer direct candidates against strict literal-IP, special-address,
/// private-CIDR allowlist, port range, and server-exclusion rules before any packet is sent.
/// </summary>
public sealed class PeerProbePolicy
{
    private static readonly IPNetwork[] PrivateAndSpecialCidrs =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
        IPNetwork.Parse("2001:db8::/32")
    ];

    private readonly IReadOnlyList<IPNetwork> allowedPrivateCidrs;
    private readonly IReadOnlyList<ProbePortRange> allowedPortRanges;
    private readonly IReadOnlySet<IPEndPoint> excludedEndPoints;

    public PeerProbePolicy(
        IEnumerable<string>? allowedCidrs,
        IEnumerable<string>? allowedPortRanges = null,
        IEnumerable<IPEndPoint>? excludedEndPoints = null)
    {
        var cidrs = new List<IPNetwork>();
        if (allowedCidrs is not null)
        {
            foreach (var raw in allowedCidrs)
            {
                if (IPNetwork.TryParse(raw, out var network))
                    cidrs.Add(NormalizeNetwork(network));
            }
        }
        allowedPrivateCidrs = cidrs;

        var ranges = new List<ProbePortRange>();
        if (allowedPortRanges is not null)
        {
            foreach (var raw in allowedPortRanges)
            {
                if (ProbePortRange.TryParse(raw, out var parsed))
                    ranges.Add(parsed);
            }
        }
        if (ranges.Count == 0)
            ranges.Add(new ProbePortRange(1024, 65535));
        this.allowedPortRanges = ranges;

        var excluded = new HashSet<IPEndPoint>();
        if (excludedEndPoints is not null)
        {
            foreach (var ep in excludedEndPoints)
                excluded.Add(new IPEndPoint(NormalizeIp(ep.Address), ep.Port));
        }
        this.excludedEndPoints = excluded;
    }

    public static IPAddress NormalizeIp(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    public ProbeDecision Evaluate(PeerDirectCandidate candidate) =>
        Evaluate(candidate.Address, candidate.Port);

    public ProbeDecision Evaluate(string? addressText, int port)
    {
        if (port is < 1 or > 65535)
            return new ProbeDecision(false, "invalid_port", null);
        if (string.IsNullOrWhiteSpace(addressText))
            return new ProbeDecision(false, "invalid_ip", null);

        var trimmed = addressText.Trim();
        if (!IPAddress.TryParse(trimmed, out var parsed))
            return new ProbeDecision(false, "hostname_rejected", null);

        // Reject IPv6 zone scopes and normalize IPv4-mapped IPv6 before every check.
        if (parsed.AddressFamily == AddressFamily.InterNetworkV6 && parsed.ScopeId != 0)
            return new ProbeDecision(false, "scoped_ipv6_rejected", null);

        var normalized = NormalizeIp(parsed);
        if (normalized.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            return new ProbeDecision(false, "unsupported_address_family", null);

        if (IsAlwaysDenied(normalized))
            return new ProbeDecision(false, "special_address_denied", null);

        if (!allowedPortRanges.Any(range => range.Contains(port)))
            return new ProbeDecision(false, "port_outside_policy", null);

        var endpoint = new IPEndPoint(normalized, port);
        if (excludedEndPoints.Contains(endpoint))
            return new ProbeDecision(false, "server_endpoint_excluded", null);

        if (IsPrivateOrInternal(normalized) && !allowedPrivateCidrs.Any(cidr => cidr.Contains(normalized)))
            return new ProbeDecision(false, "private_ip_denied", null);

        return new ProbeDecision(true, "allowed", endpoint);
    }

    public static bool IsAlwaysDenied(IPAddress normalized)
    {
        if (normalized.Equals(IPAddress.Any) || normalized.Equals(IPAddress.IPv6Any) ||
            normalized.Equals(IPAddress.Broadcast) || IPAddress.IsLoopback(normalized))
            return true;

        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = normalized.GetAddressBytes();
            // 0.0.0.0/8, 127.0.0.0/8, 169.254.0.0/16, 224.0.0.0/4 (multicast), 240.0.0.0/4 (reserved/broadcast)
            if (bytes[0] == 0 || bytes[0] == 127 || (bytes[0] == 169 && bytes[1] == 254) || bytes[0] >= 224)
                return true;
            return false;
        }

        return normalized.IsIPv6LinkLocal || normalized.IsIPv6Multicast || normalized.IsIPv6SiteLocal;
    }

    public static bool IsPrivateOrInternal(IPAddress normalized)
    {
        if (IsAlwaysDenied(normalized)) return true;
        foreach (var cidr in PrivateAndSpecialCidrs)
        {
            if (cidr.Contains(normalized)) return true;
        }
        return false;
    }

    public static PeerProbePolicy MergeWithAgentOverrides(
        PeerDirectPolicySnapshot? serverPolicy,
        IEnumerable<string>? agentAllowedCidrs,
        IEnumerable<string>? agentAllowedPortRanges,
        IEnumerable<IPEndPoint>? excludedEndPoints)
    {
        var serverCidrs = serverPolicy?.AllowedCidrs ?? [];
        IReadOnlyList<string> effectiveCidrs;
        if (agentAllowedCidrs is { } overrides && overrides.Any())
        {
            // Intersection when both server and agent specify CIDRs.
            var agentList = overrides.Select(c => IPNetwork.TryParse(c, out var n) ? NormalizeNetwork(n) : default)
                .Where(n => n.PrefixLength > 0).ToArray();
            var serverList = serverCidrs.Select(c => IPNetwork.TryParse(c, out var n) ? NormalizeNetwork(n) : default)
                .Where(n => n.PrefixLength > 0).ToArray();
            effectiveCidrs = serverList.Length == 0
                ? []
                : serverList.Where(sc => agentList.Any(ac => ac.Contains(sc.BaseAddress))).Select(n => n.ToString()).ToArray();
        }
        else
        {
            effectiveCidrs = serverCidrs;
        }

        var portRanges = serverPolicy?.AllowedPortRanges is { Count: > 0 } sr
            ? sr
            : (agentAllowedPortRanges?.ToArray() ?? []);
        return new PeerProbePolicy(effectiveCidrs, portRanges, excludedEndPoints);
    }

    private static IPNetwork NormalizeNetwork(IPNetwork network)
    {
        var normalized = NormalizeIp(network.BaseAddress);
        if (normalized.Equals(network.BaseAddress)) return network;
        var prefix = Math.Clamp(network.PrefixLength - 96, 0, 32);
        return new IPNetwork(normalized, prefix);
    }
}

/// <summary>
/// Cross-session rate and concurrency budget limiter per peer identity and normalized destination IP.
/// </summary>
public sealed class PeerProbeBudgetTracker(
    int maxProbesPerMinutePerPeer,
    int maxConcurrentProbesPerPeer,
    int maxProbesPerMinutePerDestIp,
    int maxConcurrentProbesPerDestIp,
    Func<long>? clockMs = null)
{
    private sealed class Bucket
    {
        public readonly object Gate = new();
        public readonly Queue<long> TimestampsMs = new();
        public int Concurrent;
    }

    private readonly ConcurrentDictionary<string, Bucket> peerBuckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Bucket> destIpBuckets = new(StringComparer.Ordinal);
    private readonly Func<long> nowMs = clockMs ?? (() => Environment.TickCount64);

    public bool TryReserve(string peerIdentity, IPAddress destinationIp, out IDisposable? lease, out string? rejectionReason)
    {
        lease = null;
        rejectionReason = null;
        var normalizedIp = PeerProbePolicy.NormalizeIp(destinationIp).ToString();
        var peerBucket = peerBuckets.GetOrAdd(peerIdentity, _ => new Bucket());
        var destBucket = destIpBuckets.GetOrAdd(normalizedIp, _ => new Bucket());
        var now = nowMs();

        if (!TryAcquire(peerBucket, now, maxProbesPerMinutePerPeer, maxConcurrentProbesPerPeer, out var peerReason))
        {
            rejectionReason = "peer_probe_budget_" + peerReason;
            return false;
        }

        if (!TryAcquire(destBucket, now, maxProbesPerMinutePerDestIp, maxConcurrentProbesPerDestIp, out var destReason))
        {
            ReleaseConcurrent(peerBucket);
            rejectionReason = "dest_ip_probe_budget_" + destReason;
            return false;
        }

        lease = new Lease(peerBucket, destBucket);
        return true;
    }

    private static bool TryAcquire(Bucket bucket, long nowMs, int perMinuteLimit, int concurrentLimit, out string reason)
    {
        lock (bucket.Gate)
        {
            while (bucket.TimestampsMs.Count > 0 && nowMs - bucket.TimestampsMs.Peek() >= 60_000)
                bucket.TimestampsMs.Dequeue();

            if (bucket.Concurrent >= concurrentLimit)
            {
                reason = "concurrency_exceeded";
                return false;
            }
            if (bucket.TimestampsMs.Count >= perMinuteLimit)
            {
                reason = "rate_exceeded";
                return false;
            }
            bucket.TimestampsMs.Enqueue(nowMs);
            bucket.Concurrent++;
            reason = string.Empty;
            return true;
        }
    }

    private static void ReleaseConcurrent(Bucket bucket)
    {
        lock (bucket.Gate)
        {
            if (bucket.Concurrent > 0) bucket.Concurrent--;
        }
    }

    private sealed class Lease(Bucket peerBucket, Bucket destBucket) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            ReleaseConcurrent(peerBucket);
            ReleaseConcurrent(destBucket);
        }
    }
}
