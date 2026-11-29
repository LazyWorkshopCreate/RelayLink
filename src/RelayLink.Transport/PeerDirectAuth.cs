using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RelayLink.Protocol;

namespace RelayLink.Transport;

public static class PeerDirectAuth
{
    public static byte[] ComputeDirectProof(
        string accessSecretBase64,
        string? ephemeralBindKeyBase64,
        PeerRelayBinding binding,
        int attemptSeq,
        string directMode,
        string serverChallenge,
        ReadOnlySpan<byte> callerNonce,
        ReadOnlySpan<byte> targetNonce,
        string role)
    {
        var accessKey = Convert.FromBase64String(accessSecretBase64);
        byte[]? bindKey = string.IsNullOrWhiteSpace(ephemeralBindKeyBase64) ? null : Convert.FromBase64String(ephemeralBindKeyBase64);
        byte[] key;
        if (bindKey is null)
        {
            key = accessKey;
        }
        else
        {
            // Combine accessSecret and one-time TLS bindKey so plaintext direct proof binds both.
            var combined = new byte[accessKey.Length + bindKey.Length];
            accessKey.CopyTo(combined, 0);
            bindKey.CopyTo(combined.AsSpan(accessKey.Length));
            key = SHA256.HashData(combined);
        }

        using var hmac = new HMACSHA256(key);
        var context = Encoding.UTF8.GetBytes(
            $"relaylink-peer-direct-v1|{binding.ConnectionId:N}|{binding.AttemptId:N}|{attemptSeq}|{binding.CallerSessionId:N}|{binding.TargetSessionId:N}|{binding.CallerClientId}|{binding.TargetClientId}|{binding.ChannelId}|{binding.TransportProtocol}|{(binding.EndToEndEncryptionEnabled ? 1 : 0)}|{directMode}|{serverChallenge}|{role}|");
        var input = new byte[context.Length + callerNonce.Length + 1 + targetNonce.Length];
        context.CopyTo(input, 0);
        callerNonce.CopyTo(input.AsSpan(context.Length));
        input[context.Length + callerNonce.Length] = (byte)'|';
        targetNonce.CopyTo(input.AsSpan(context.Length + callerNonce.Length + 1));
        return hmac.ComputeHash(input);
    }

    public static string ComputeDirectHandshakeId(
        PeerRelayBinding binding,
        int attemptSeq,
        string directMode,
        string serverChallenge,
        ReadOnlySpan<byte> callerNonce,
        ReadOnlySpan<byte> targetNonce,
        ReadOnlySpan<byte> callerProof,
        ReadOnlySpan<byte> targetProof)
    {
        var header = Encoding.UTF8.GetBytes(
            $"handshake-v1|{binding.ConnectionId:N}|{binding.AttemptId:N}|{attemptSeq}|{directMode}|{serverChallenge}|{binding.TransportProtocol}|{(binding.EndToEndEncryptionEnabled ? 1 : 0)}|");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(header);
        sha.AppendData(callerNonce);
        sha.AppendData(targetNonce);
        sha.AppendData(callerProof);
        sha.AppendData(targetProof);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public static byte[] ComputeProbeMac(
        string accessSecretBase64,
        PeerRelayBinding binding,
        int attemptSeq,
        string serverChallenge,
        string role,
        byte kind,
        ReadOnlySpan<byte> nonce)
    {
        var key = Convert.FromBase64String(accessSecretBase64);
        using var hmac = new HMACSHA256(key);
        var prefix = Encoding.UTF8.GetBytes(
            $"rlkp-probe|{binding.ConnectionId:N}|{binding.AttemptId:N}|{attemptSeq}|{serverChallenge}|{role}|");
        var data = new byte[prefix.Length + 1 + nonce.Length];
        prefix.CopyTo(data, 0);
        data[prefix.Length] = kind;
        nonce.CopyTo(data.AsSpan(prefix.Length + 1));
        return hmac.ComputeHash(data)[..16];
    }

    public static bool FixedEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);

    public static async Task WriteAuthFrameAsync(Stream stream, ReadOnlyMemory<byte> nonce, ReadOnlyMemory<byte> proof, CancellationToken cancellationToken)
    {
        var packet = new byte[8 + nonce.Length + proof.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), nonce.Length);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4, 4), proof.Length);
        nonce.CopyTo(packet.AsMemory(8, nonce.Length));
        proof.CopyTo(packet.AsMemory(8 + nonce.Length, proof.Length));
        await stream.WriteAsync(packet, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<(byte[] Nonce, byte[] Proof)> ReadAuthFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var nonceLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var proofLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4, 4));
        if (nonceLen is < 16 or > 128 || proofLen is < 16 or > 128)
            throw new ProtocolException("Invalid peer direct auth frame.");
        var payload = new byte[nonceLen + proofLen];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return (payload[..nonceLen], payload[nonceLen..]);
    }
}

public sealed class PeerDirectAuthException(string message) : Exception(message);
public sealed class PeerDirectConnectivityException(string message, Exception? inner = null) : Exception(message, inner);
