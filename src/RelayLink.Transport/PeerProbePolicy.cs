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

    private static readonly IPNetwork[] DisallowedIpv6Cidrs =
    [
        IPNetwork.Parse("64:ff9b::/96"),
        IPNetwork.Parse("64:ff9b:1::/48"),
        IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("2001::/32"),
        IPNetwork.Parse("100::/64")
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
        if (allowedPortRanges is null)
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
        normalized = NormalizeIp(normalized);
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

        return normalized.ScopeId != 0 || normalized.IsIPv6LinkLocal || normalized.IsIPv6Multicast ||
            normalized.IsIPv6SiteLocal || DisallowedIpv6Cidrs.Any(cidr => cidr.Contains(normalized));
    }

    public static bool IsPrivateOrInternal(IPAddress normalized)
    {
        normalized = NormalizeIp(normalized);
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
        var serverPorts = serverPolicy?.AllowedPortRanges is { Count: > 0 } configuredPorts
            ? configuredPorts : ["1024-65535"];
        var effectiveCidrs = agentAllowedCidrs is null ? serverCidrs :
            (from server in ParseNetworks(serverCidrs)
             from local in ParseNetworks(agentAllowedCidrs)
             where server.BaseAddress.AddressFamily == local.BaseAddress.AddressFamily
             let narrower = server.PrefixLength >= local.PrefixLength ? server : local
             let wider = server.PrefixLength >= local.PrefixLength ? local : server
             where wider.Contains(narrower.BaseAddress)
             select narrower.ToString()).Distinct().ToArray();
        var effectivePorts = agentAllowedPortRanges is null ? serverPorts :
            (from server in ParsePorts(serverPorts)
             from local in ParsePorts(agentAllowedPortRanges)
             let start = Math.Max(server.Start, local.Start)
             let end = Math.Min(server.End, local.End)
             where start <= end
             select $"{start}-{end}").Distinct().ToArray();
        return new PeerProbePolicy(effectiveCidrs, effectivePorts, excludedEndPoints);
    }

    private static IPNetwork[] ParseNetworks(IEnumerable<string> values) =>
        values.Select(value => IPNetwork.TryParse(value, out var network) ? (IPNetwork?)NormalizeNetwork(network) : null)
            .OfType<IPNetwork>().ToArray();

    private static ProbePortRange[] ParsePorts(IEnumerable<string> values) =>
        values.Select(value => ProbePortRange.TryParse(value, out var range) ? (ProbePortRange?)range : null)
            .OfType<ProbePortRange>().ToArray();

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
public sealed class PeerProbeBudgetTracker
{
    private sealed class Bucket
    {
        public readonly Queue<long> Timestamps = new();
        public int Concurrent;
    }

    private const int MaxTrackedDestinations = 4096;
    private readonly object gate = new();
    private readonly Dictionary<string, Bucket> peerBuckets = new(StringComparer.Ordinal);
    private readonly Dictionary<IPAddress, Bucket> destIpBuckets = [];
    private readonly Func<long> nowMs;
    private int peerRate;
    private int peerConcurrent;
    private int destRate;
    private int destConcurrent;
    private long nextSweep;

    public PeerProbeBudgetTracker(int maxProbesPerMinutePerPeer, int maxConcurrentProbesPerPeer,
        int maxProbesPerMinutePerDestIp, int maxConcurrentProbesPerDestIp, Func<long>? clockMs = null)
    {
        nowMs = clockMs ?? (() => Environment.TickCount64);
        UpdateLimits(maxProbesPerMinutePerPeer, maxConcurrentProbesPerPeer,
            maxProbesPerMinutePerDestIp, maxConcurrentProbesPerDestIp);
    }

    public void UpdateLimits(int perPeer, int concurrentPerPeer, int perDestination, int concurrentPerDestination)
    {
        lock (gate)
        {
            (peerRate, peerConcurrent, destRate, destConcurrent) = (perPeer, concurrentPerPeer, perDestination, concurrentPerDestination);
        }
    }

    public bool TryReserve(string peerIdentity, IPAddress destinationIp, out IDisposable? lease, out string? rejectionReason)
    {
        lease = null;
        lock (gate)
        {
            var now = nowMs();
            if (now >= nextSweep)
            {
                Sweep(peerBuckets, now);
                Sweep(destIpBuckets, now);
                nextSweep = now + 5_000;
            }

            if (!peerBuckets.TryGetValue(peerIdentity, out var peer))
                peerBuckets.Add(peerIdentity, peer = new Bucket());
            if (Rejection(peer, now, peerRate, peerConcurrent) is { } peerReason)
            {
                rejectionReason = "peer_probe_budget_" + peerReason;
                return false;
            }

            var ip = PeerProbePolicy.NormalizeIp(destinationIp);
            if (!destIpBuckets.TryGetValue(ip, out var destination))
            {
                if (destIpBuckets.Count >= MaxTrackedDestinations)
                {
                    rejectionReason = "dest_ip_probe_budget_capacity_exceeded";
                    return false;
                }
                destIpBuckets.Add(ip, destination = new Bucket());
            }
            if (Rejection(destination, now, destRate, destConcurrent) is { } destReason)
            {
                rejectionReason = "dest_ip_probe_budget_" + destReason;
                return false;
            }

            peer.Timestamps.Enqueue(now);
            destination.Timestamps.Enqueue(now);
            peer.Concurrent++;
            destination.Concurrent++;
            lease = new Lease(gate, peer, destination);
            rejectionReason = null;
            return true;
        }
    }

    internal bool TryChargeSend(string peerIdentity, IPAddress destinationIp)
    {
        lock (gate)
        {
            if (!peerBuckets.TryGetValue(peerIdentity, out var peer) ||
                !destIpBuckets.TryGetValue(PeerProbePolicy.NormalizeIp(destinationIp), out var destination))
                return false;
            var now = nowMs();
            Trim(peer, now);
            Trim(destination, now);
            if (peer.Timestamps.Count >= peerRate || destination.Timestamps.Count >= destRate) return false;
            peer.Timestamps.Enqueue(now);
            destination.Timestamps.Enqueue(now);
            return true;
        }
    }

    private static string? Rejection(Bucket bucket, long now, int rate, int concurrency)
    {
        Trim(bucket, now);
        return bucket.Concurrent >= concurrency ? "concurrency_exceeded" :
            bucket.Timestamps.Count >= rate ? "rate_exceeded" : null;
    }

    private static void Sweep<TKey>(Dictionary<TKey, Bucket> buckets, long now) where TKey : notnull
    {
        foreach (var (key, bucket) in buckets)
        {
            Trim(bucket, now);
            if (bucket.Concurrent == 0 && bucket.Timestamps.Count == 0) buckets.Remove(key);
        }
    }

    private static void Trim(Bucket bucket, long now)
    {
        while (bucket.Timestamps.TryPeek(out var timestamp) && now - timestamp >= 60_000)
            bucket.Timestamps.Dequeue();
    }

    private sealed class Lease(object gate, Bucket peer, Bucket destination) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (gate)
            {
                peer.Concurrent--;
                destination.Concurrent--;
            }
        }
    }
}
