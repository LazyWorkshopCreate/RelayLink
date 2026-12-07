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

    public static Task<PeerDirectConnectionHandle> ConnectCallerAsync(
        Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string ephemeralBindKey,
        string serverChallenge,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        int probeTimeoutMs,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? allowedInterfaces = null,
        bool directAuthV2 = false) =>
        ConnectCallerWithAddressesAsync(remoteCandidatesTask, binding, attemptSeq, accessSecret, ephemeralBindKey,
            serverChallenge, probePolicy, budgetTracker, probeTimeoutMs, cancellationToken,
            allowedInterfaces is { Count: > 0 } ? PeerCandidateGatherer.GetLocalHostAddresses(allowedInterfaces) : null, directAuthV2);

    internal static async Task<PeerDirectConnectionHandle> ConnectCallerWithAddressesAsync(
        Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string ephemeralBindKey,
        string serverChallenge,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        int probeTimeoutMs,
        CancellationToken cancellationToken,
        IReadOnlyList<IPAddress>? localAddresses,
        bool directAuthV2)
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
            var sources = localAddresses is null
                ? new IPAddress?[] { null }
                : localAddresses.Where(address => address.AddressFamily == endpoint.AddressFamily).Take(8).ToArray();
            foreach (var source in sources)
            {
                if (!budgetTracker.TryReserve(binding.TargetClientId, endpoint.Address, out var budgetLease, out _)) break;
                using (budgetLease!)
                {
                    TcpClient? client = null;
                    try
                    {
                        client = source is null ? new TcpClient(endpoint.AddressFamily) : new TcpClient(new IPEndPoint(source, 0));
                        using var perDial = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                        perDial.CancelAfter(Math.Clamp(probeTimeoutMs / sources.Length, 1, 1500));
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
                            accessSecret, ephemeralBindKey, binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, "target", directAuthV2);
                        if (!PeerDirectAuth.FixedEquals(targetProof, expectedTargetProof))
                            throw new PeerDirectAuthException("Target plaintext TCP peer authentication failed.");

                        var callerProof = PeerDirectAuth.ComputeDirectProof(
                            accessSecret, ephemeralBindKey, binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, "caller", directAuthV2);
                        await PeerDirectAuth.WriteAuthFrameAsync(stream, callerNonce, callerProof, deadline.Token);

                        var handshakeId = PeerDirectAuth.ComputeDirectHandshakeId(
                            binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, callerProof, targetProof, directAuthV2);

                        var ownedClient = client;
                        client = null;
                        return new PeerDirectConnectionHandle(stream, handshakeId, () =>
                        {
                            try { ownedClient.Dispose(); } catch { }
                            return ValueTask.CompletedTask;
                        });
                    }
                    catch (Exception exception) when ((exception is IOException or SocketException or OperationCanceledException) &&
                                                      !deadline.IsCancellationRequested)
                    {
                        // Try the next local address or remote candidate within the same deadline.
                    }
                    finally { client?.Dispose(); }
                }
            }
        }

        throw new PeerDirectConnectivityException("Caller plaintext TCP direct failed to connect to any allowed candidate.");
    }

    public static Task<PeerDirectConnectionHandle> AcceptTargetAsync(
        TcpListener passiveListener, PeerRelayBinding binding, int attemptSeq, string accessSecret, string ephemeralBindKey,
        string serverChallenge, PeerProbePolicy probePolicy, int maxUnauthenticatedAccepts, int probeTimeoutMs,
        CancellationToken cancellationToken, bool directAuthV2 = false) =>
        AcceptTargetAsync([passiveListener], binding, attemptSeq, accessSecret, ephemeralBindKey, serverChallenge,
            probePolicy, maxUnauthenticatedAccepts, probeTimeoutMs, cancellationToken, directAuthV2);

    public static async Task<PeerDirectConnectionHandle> AcceptTargetAsync(
        IReadOnlyList<TcpListener> passiveListeners,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string ephemeralBindKey,
        string serverChallenge,
        PeerProbePolicy probePolicy,
        int maxUnauthenticatedAccepts,
        int probeTimeoutMs,
        CancellationToken cancellationToken,
        bool directAuthV2 = false)
    {
        if (string.IsNullOrWhiteSpace(ephemeralBindKey))
            throw new PeerDirectAuthException("Missing ephemeral bind key for plaintext TCP direct.");

        if (passiveListeners.Count == 0)
            throw new PeerDirectConnectivityException("No passive plaintext TCP direct listeners are available.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(probeTimeoutMs);
        using var acceptSemaphore = new SemaphoreSlim(Math.Max(1, maxUnauthenticatedAccepts));
        var result = new TaskCompletionSource<PeerDirectConnectionHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new List<Task>();
        var nextListener = 0;
        try
        {
            while (!result.Task.IsCompleted)
            {
                await acceptSemaphore.WaitAsync(deadline.Token);
                TcpClient client;
                try
                {
                    var listener = await WaitForListenerAsync();
                    client = await listener.AcceptTcpClientAsync(deadline.Token);
                }
                catch
                {
                    acceptSemaphore.Release();
                    throw;
                }
                pending.RemoveAll(task => task.IsCompletedSuccessfully);
                pending.Add(AuthenticateAsync(client));
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!result.Task.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new PeerDirectConnectivityException("Target plaintext TCP direct timed out.");
            }
        }
        finally
        {
            await deadline.CancelAsync();
            await Task.WhenAll(pending);
        }
        return await result.Task;

        async Task<TcpListener> WaitForListenerAsync()
        {
            if (passiveListeners.Count == 1) return passiveListeners[0];
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                for (var offset = 0; offset < passiveListeners.Count; offset++)
                {
                    var index = (nextListener + offset) % passiveListeners.Count;
                    if (!passiveListeners[index].Pending()) continue;
                    nextListener = (index + 1) % passiveListeners.Count;
                    return passiveListeners[index];
                }
                // Keep connections in the kernel backlog until a shared handshake slot is available.
                await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
            }
        }

        async Task AuthenticateAsync(TcpClient client)
        {
            var transferred = false;
            using var handshakeDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            handshakeDeadline.CancelAfter(Math.Clamp(probeTimeoutMs / 3, 1, 1500));
            var token = handshakeDeadline.Token;
            try
            {
                if (client.Client.RemoteEndPoint is not IPEndPoint source ||
                    !probePolicy.Evaluate(source.Address.ToString(), source.Port).Allowed)
                    return;
                client.NoDelay = true;
                TcpKeepAlive.Enable(client.Client);
                var stream = client.GetStream();
                var intro = new byte[IntroLength];
                await stream.ReadExactlyAsync(intro, token);
                if (new Guid(intro.AsSpan(0, 16)) != binding.ConnectionId ||
                    new Guid(intro.AsSpan(16, 16)) != binding.AttemptId ||
                    BinaryPrimitives.ReadInt32BigEndian(intro.AsSpan(32, 4)) != attemptSeq)
                    return;

                var callerNonce = intro.AsSpan(36, 32).ToArray();
                var targetNonce = RandomNumberGenerator.GetBytes(32);
                var targetProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, ephemeralBindKey, binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, "target", directAuthV2);
                await PeerDirectAuth.WriteAuthFrameAsync(stream, targetNonce, targetProof, token);

                var (callerNonce2, callerProof) = await PeerDirectAuth.ReadAuthFrameAsync(stream, token);
                var expectedCallerProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, ephemeralBindKey, binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, "caller", directAuthV2);
                if (!PeerDirectAuth.FixedEquals(callerNonce, callerNonce2) || !PeerDirectAuth.FixedEquals(callerProof, expectedCallerProof))
                    throw new PeerDirectAuthException("Caller plaintext TCP peer authentication failed.");

                var handshakeId = PeerDirectAuth.ComputeDirectHandshakeId(
                    binding, attemptSeq, PeerDirectModes.TcpPlaintext, serverChallenge, callerNonce, targetNonce, callerProof, targetProof, directAuthV2);
                token.ThrowIfCancellationRequested();
                transferred = result.TrySetResult(new PeerDirectConnectionHandle(stream, handshakeId, () =>
                {
                    client.Dispose();
                    return ValueTask.CompletedTask;
                }));
                if (transferred) deadline.Cancel();
            }
            catch (PeerDirectAuthException exception)
            {
                if (result.TrySetException(exception)) deadline.Cancel();
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
            {
                // An incomplete socket cannot hold a slot after its attempt ends.
            }
            catch (Exception exception)
            {
                if (result.TrySetException(exception)) deadline.Cancel();
            }
            finally
            {
                if (!transferred) client.Dispose();
                acceptSemaphore.Release();
            }
        }
    }
}
