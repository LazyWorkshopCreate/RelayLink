using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RelayLink.Protocol;

namespace RelayLink.Transport;

/// <summary>
/// Plaintext direct ICE-TCP handshake for authorized peer channels with endToEndEncryptionEnabled=false.
/// Ephemeral passive TCP listener is only active inside the probe window and enforces bounded unauth accepts.
/// Mutual HMAC proof binds both channel accessSecret and TLS-delivered ephemeralBindKey.
/// </summary>
public static class PeerPlainTcpDirectTransport
{
    private const int IntroLength = 68; // 16 ConnId + 16 AttemptId + 4 AttemptSeq + 32 CallerNonce

    public static IReadOnlyList<PeerDirectCandidate> GatherTcpCandidates(int listenPort, IReadOnlyList<string>? allowedInterfaces = null) =>
        PeerCandidateGatherer.GetLocalHostAddresses(allowedInterfaces)
            .Select(ip => new PeerDirectCandidate(ip.ToString(), listenPort, "host", "tcp"))
            .Take(8)
            .ToArray();

    public static async Task<PeerDirectConnectionHandle> ConnectCallerAsync(
        Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string ephemeralBindKey,
        string serverChallenge,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        int probeTimeoutMs,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ephemeralBindKey))
            throw new PeerDirectAuthException("Missing ephemeral bind key for plaintext TCP direct.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(probeTimeoutMs);
        var remoteCandidates = await remoteCandidatesTask.WaitAsync(deadline.Token);

        foreach (var candidate in remoteCandidates.Take(8))
        {
            if (!string.Equals(candidate.Transport, "tcp", StringComparison.Ordinal)) continue;
            var decision = probePolicy.Evaluate(candidate);
            if (!decision.Allowed || decision.NormalizedEndPoint is not { } endpoint) continue;
            if (!budgetTracker.TryReserve(binding.TargetClientId, endpoint.Address, out var budgetLease, out _))
                continue;

            using (budgetLease!)
            {
                TcpClient? client = null;
                try
                {
                    client = new TcpClient(endpoint.Address.AddressFamily);
                    using var perDial = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    perDial.CancelAfter(Math.Min(probeTimeoutMs, 1500));
                    await client.ConnectAsync(endpoint.Address, endpoint.Port, perDial.Token);
                    client.NoDelay = true;
                    TcpKeepAlive.Enable(client.Client);

                    var stream = client.GetStream();
                    var callerNonce = RandomNumberGenerator.GetBytes(32);
                    var intro = new byte[IntroLength];
                    binding.ConnectionId.TryWriteBytes(intro.AsSpan(0, 16));
                    binding.AttemptId.TryWriteBytes(intro.AsSpan(16, 16));
                    BinaryPrimitives.WriteInt32BigEndian(intro.AsSpan(32, 4), attemptSeq);
                    callerNonce.CopyTo(intro.AsSpan(36, 32));
                    await stream.WriteAsync(intro, deadline.Token);
                    await stream.FlushAsync(deadline.Token);

                    var (targetNonce, targetProof) = await PeerDirectAuth.ReadAuthFrameAsync(stream, deadline.Token);
                    var expectedTargetProof = PeerDirectAuth.ComputeDirectProof(
                        accessSecret, ephemeralBindKey, binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, "target");
                    if (!PeerDirectAuth.FixedEquals(targetProof, expectedTargetProof))
                        throw new PeerDirectAuthException("Target plaintext TCP peer authentication failed.");

                    var callerProof = PeerDirectAuth.ComputeDirectProof(
                        accessSecret, ephemeralBindKey, binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, "caller");
                    await PeerDirectAuth.WriteAuthFrameAsync(stream, callerNonce, callerProof, deadline.Token);

                    var handshakeId = PeerDirectAuth.ComputeDirectHandshakeId(
                        binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, callerProof, targetProof);

                    var ownedClient = client;
                    client = null;
                    return new PeerDirectConnectionHandle(stream, handshakeId, () =>
                    {
                        try { ownedClient.Dispose(); } catch { }
                        return ValueTask.CompletedTask;
                    });
                }
                catch (PeerDirectAuthException)
                {
                    client?.Dispose();
                    throw;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested && !deadline.IsCancellationRequested)
                {
                    client?.Dispose();
                }
                catch
                {
                    client?.Dispose();
                    throw;
                }
            }
        }

        throw new PeerDirectConnectivityException("Caller plaintext TCP direct failed to connect to any allowed candidate.");
    }

    public static async Task<PeerDirectConnectionHandle> AcceptTargetAsync(
        TcpListener passiveListener,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string ephemeralBindKey,
        string serverChallenge,
        int maxUnauthenticatedAccepts,
        int probeTimeoutMs,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ephemeralBindKey))
            throw new PeerDirectAuthException("Missing ephemeral bind key for plaintext TCP direct.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(probeTimeoutMs);
        using var acceptSemaphore = new SemaphoreSlim(Math.Max(1, maxUnauthenticatedAccepts));

        while (!deadline.IsCancellationRequested)
        {
            await acceptSemaphore.WaitAsync(deadline.Token);
            TcpClient? accepted = null;
            try
            {
                accepted = await passiveListener.AcceptTcpClientAsync(deadline.Token);
                accepted.NoDelay = true;
                TcpKeepAlive.Enable(accepted.Client);
                var stream = accepted.GetStream();

                var intro = new byte[IntroLength];
                await stream.ReadExactlyAsync(intro, deadline.Token);
                var connectionId = new Guid(intro.AsSpan(0, 16));
                var attemptId = new Guid(intro.AsSpan(16, 16));
                var seq = BinaryPrimitives.ReadInt32BigEndian(intro.AsSpan(32, 4));
                if (connectionId != binding.ConnectionId || attemptId != binding.AttemptId || seq != attemptSeq)
                {
                    accepted.Dispose();
                    accepted = null;
                    acceptSemaphore.Release();
                    continue;
                }

                var callerNonce = intro.AsSpan(36, 32).ToArray();
                var targetNonce = RandomNumberGenerator.GetBytes(32);
                var targetProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, ephemeralBindKey, binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, "target");
                await PeerDirectAuth.WriteAuthFrameAsync(stream, targetNonce, targetProof, deadline.Token);

                var (callerNonce2, callerProof) = await PeerDirectAuth.ReadAuthFrameAsync(stream, deadline.Token);
                var expectedCallerProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, ephemeralBindKey, binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, "caller");
                if (!PeerDirectAuth.FixedEquals(callerNonce, callerNonce2) ||
                    !PeerDirectAuth.FixedEquals(callerProof, expectedCallerProof))
                {
                    throw new PeerDirectAuthException("Caller plaintext TCP peer authentication failed.");
                }

                var handshakeId = PeerDirectAuth.ComputeDirectHandshakeId(
                    binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, callerProof, targetProof);

                var ownedClient = accepted;
                accepted = null;
                acceptSemaphore.Release();
                return new PeerDirectConnectionHandle(stream, handshakeId, () =>
                {
                    try { ownedClient.Dispose(); } catch { }
                    return ValueTask.CompletedTask;
                });
            }
            catch (PeerDirectAuthException)
            {
                accepted?.Dispose();
                acceptSemaphore.Release();
                throw;
            }
            catch (Exception ex) when (ex is IOException or ProtocolException or EndOfStreamException)
            {
                accepted?.Dispose();
                acceptSemaphore.Release();
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                accepted?.Dispose();
                acceptSemaphore.Release();
                throw new PeerDirectConnectivityException("Target plaintext TCP direct timed out.");
            }
            catch
            {
                accepted?.Dispose();
                acceptSemaphore.Release();
                throw;
            }
        }

        throw new PeerDirectConnectivityException("Target plaintext TCP direct timed out.");
    }
}
