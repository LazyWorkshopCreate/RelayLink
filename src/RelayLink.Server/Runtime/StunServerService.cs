using System.Collections.Concurrent;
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
        public readonly object Gate = new();
        public readonly Queue<long> PacketTicks = new();
    }

    private readonly ConcurrentDictionary<IPAddress, SourceWindow> windows = new();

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
        if (windows.Count > 4096) windows.Clear();
        var window = windows.GetOrAdd(sourceIp, _ => new SourceWindow());
        var now = Environment.TickCount64;
        lock (window.Gate)
        {
            while (window.PacketTicks.Count > 0 && now - window.PacketTicks.Peek() >= 10_000)
                window.PacketTicks.Dequeue();
            if (window.PacketTicks.Count >= 40) return false;
            window.PacketTicks.Enqueue(now);
            return true;
        }
    }
}
