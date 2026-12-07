using System.Net;
using System.Net.Sockets;
using RelayLink.Transport;

namespace RelayLink.Server.Runtime;

/// <summary>
/// Optional lightweight RFC 8489 STUN Binding responder bound only when PeerDirect.StunListenPort > 0.
/// Enforces packet size and non-blocking per-source-IP rate limits.
/// </summary>
public sealed class StunServerService(ServerRuntime runtime, ILogger<StunServerService> logger) : BackgroundService
{
    private sealed class SourceWindow
    {
        public readonly Queue<long> PacketTicks = new();
    }

    private readonly Dictionary<IPAddress, SourceWindow> windows = new();
    private long nextSweep;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var peerDirect = runtime.Configuration.Server.PeerDirect;
        if (peerDirect is not { Enabled: true, StunListenPort: > 0 }) return;

        var listenIp = IPAddress.Parse(string.IsNullOrWhiteSpace(peerDirect.StunListenAddress)
            ? runtime.Configuration.Server.Tunnel.ListenAddress
            : peerDirect.StunListenAddress);

        using var udp = DatagramRelay.PrepareSocket(new UdpClient(new IPEndPoint(listenIp, peerDirect.StunListenPort)));
        logger.LogInformation("PeerDirect STUN listener started on {Address}:{Port}.", listenIp, peerDirect.StunListenPort);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(stoppingToken);
                if (received.Buffer.Length > StunProtocol.MaxPacketLength) continue;
                var sourceIp = PeerProbePolicy.NormalizeIp(received.RemoteEndPoint.Address);
                if (!AllowSource(sourceIp)) continue;
                if (!StunProtocol.TryParseBindingRequest(received.Buffer, out var txId)) continue;
                var response = StunProtocol.CreateBindingSuccessResponse(txId, received.RemoteEndPoint);
                await udp.SendAsync(response, received.RemoteEndPoint, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.NetworkReset or SocketError.MessageSize)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "STUN responder loop encountered an error.");
            }
        }
    }

    private bool AllowSource(IPAddress sourceIp)
    {
        var now = Environment.TickCount64;
        if (now >= nextSweep)
        {
            foreach (var (ip, source) in windows)
            {
                Trim(source, now);
                if (source.PacketTicks.Count == 0) windows.Remove(ip);
            }
            nextSweep = now + 1_000;
        }
        if (!windows.TryGetValue(sourceIp, out var window))
        {
            if (windows.Count >= 4096) return false;
            windows.Add(sourceIp, window = new SourceWindow());
        }
        Trim(window, now);
        if (window.PacketTicks.Count >= 40) return false;
        window.PacketTicks.Enqueue(now);
        return true;
    }

    private static void Trim(SourceWindow window, long now)
    {
        while (window.PacketTicks.TryPeek(out var timestamp) && now - timestamp >= 10_000)
            window.PacketTicks.Dequeue();
    }
}
