using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace RelayLink.Transport;

/// <summary>
/// Minimal RFC 8489 STUN Binding Request/Response codec and socket-bound discovery helper.
/// Only handles Binding (0x0001 / 0x0101) and XOR-MAPPED-ADDRESS (0x0020) / MAPPED-ADDRESS (0x0001).
/// </summary>
public static class StunProtocol
{
    public const ushort BindingRequest = 0x0001;
    public const ushort BindingSuccessResponse = 0x0101;
    public const uint MagicCookie = 0x2112A442;
    public const ushort AttrMappedAddress = 0x0001;
    public const ushort AttrXorMappedAddress = 0x0020;
    public const int HeaderLength = 20;
    public const int MaxPacketLength = 512;

    public static byte[] CreateBindingRequest(out byte[] transactionId)
    {
        transactionId = RandomNumberGenerator.GetBytes(12);
        var packet = new byte[HeaderLength];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(packet.AsSpan(8, 12));
        return packet;
    }

    public static bool TryParseBindingRequest(ReadOnlySpan<byte> packet, out byte[] transactionId)
    {
        transactionId = [];
        if (packet.Length < HeaderLength || packet.Length > MaxPacketLength) return false;
        if ((packet[0] & 0xC0) != 0) return false;
        var type = BinaryPrimitives.ReadUInt16BigEndian(packet[..2]);
        var length = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        var cookie = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4));
        if (type != BindingRequest || cookie != MagicCookie || HeaderLength + length != packet.Length)
            return false;
        if (!TryReadAttributes(packet, response: false, out _)) return false;
        transactionId = packet.Slice(8, 12).ToArray();
        return true;
    }

    public static byte[] CreateBindingSuccessResponse(ReadOnlySpan<byte> transactionId, IPEndPoint clientEndPoint)
    {
        var ip = PeerProbePolicy.NormalizeIp(clientEndPoint.Address);
        var addrBytes = ip.GetAddressBytes();
        var isV4 = ip.AddressFamily == AddressFamily.InterNetwork;
        var attrValueLen = isV4 ? 8 : 20;
        var packet = new byte[HeaderLength + 4 + attrValueLen];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingSuccessResponse);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)(4 + attrValueLen));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(packet.AsSpan(8, 12));

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20, 2), AttrXorMappedAddress);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22, 2), (ushort)attrValueLen);
        packet[24] = 0;
        packet[25] = isV4 ? (byte)0x01 : (byte)0x02;
        var xPort = (ushort)(clientEndPoint.Port ^ (MagicCookie >> 16));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26, 2), xPort);

        var cookieBytes = packet.AsSpan(4, 4);
        if (isV4)
        {
            for (var i = 0; i < 4; i++)
                packet[28 + i] = (byte)(addrBytes[i] ^ cookieBytes[i]);
        }
        else
        {
            var mask = packet.AsSpan(4, 16); // cookie + txId
            for (var i = 0; i < 16; i++)
                packet[28 + i] = (byte)(addrBytes[i] ^ mask[i]);
        }

        return packet;
    }

    public static bool TryParseBindingSuccessResponse(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> expectedTxId, out IPEndPoint? mappedEndPoint)
    {
        mappedEndPoint = null;
        if (packet.Length < HeaderLength || packet.Length > MaxPacketLength || expectedTxId.Length != 12) return false;
        var type = BinaryPrimitives.ReadUInt16BigEndian(packet[..2]);
        var length = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        var cookie = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4));
        if (type != BindingSuccessResponse || cookie != MagicCookie || HeaderLength + length != packet.Length)
            return false;
        if (!packet.Slice(8, 12).SequenceEqual(expectedTxId))
            return false;

        return TryReadAttributes(packet, response: true, out mappedEndPoint) && mappedEndPoint is not null;
    }

    private static bool TryReadAttributes(ReadOnlySpan<byte> packet, bool response, out IPEndPoint? mappedEndPoint)
    {
        mappedEndPoint = null;
        var offset = HeaderLength;
        IPEndPoint? xorMapped = null;
        IPEndPoint? fallbackMapped = null;
        while (offset < packet.Length)
        {
            if (packet.Length - offset < 4) return false;
            var attrType = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            var attrLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2));
            offset += 4;
            var padded = (attrLen + 3) & ~3;
            if (padded > packet.Length - offset) return false;
            if (attrType < 0x8000)
            {
                if (!response || attrType is not (AttrXorMappedAddress or AttrMappedAddress)) return false;
                var xor = attrType == AttrXorMappedAddress;
                if (!TryDecodeAddress(packet.Slice(offset, attrLen), xor, packet.Slice(4, 16), out var endpoint))
                    return false;
                if (xor) xorMapped ??= endpoint;
                else fallbackMapped ??= endpoint;
            }
            offset += padded;
        }
        mappedEndPoint = xorMapped ?? fallbackMapped;
        return true;
    }

    private static bool TryDecodeAddress(ReadOnlySpan<byte> value, bool xor, ReadOnlySpan<byte> xorMask, out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (value.Length < 4) return false;
        var family = value[1];
        var port = BinaryPrimitives.ReadUInt16BigEndian(value.Slice(2, 2));
        if (xor) port = (ushort)(port ^ (MagicCookie >> 16));
        if (family == 0x01 && value.Length == 8)
        {
            Span<byte> ip = stackalloc byte[4];
            for (var i = 0; i < 4; i++)
                ip[i] = xor ? (byte)(value[4 + i] ^ xorMask[i]) : value[4 + i];
            endpoint = new IPEndPoint(new IPAddress(ip), port);
            return true;
        }
        if (family == 0x02 && value.Length == 20)
        {
            Span<byte> ip = stackalloc byte[16];
            for (var i = 0; i < 16; i++)
                ip[i] = xor ? (byte)(value[4 + i] ^ xorMask[i]) : value[4 + i];
            endpoint = new IPEndPoint(new IPAddress(ip), port);
            return true;
        }
        return false;
    }
}

public static class StunUdpClient
{
    public static async Task<IPEndPoint?> DiscoverReflexiveAsync(
        UdpClient boundSocket,
        IPEndPoint stunServer,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var request = StunProtocol.CreateBindingRequest(out var txId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await boundSocket.SendAsync(request, stunServer, deadline.Token);
            while (!deadline.IsCancellationRequested)
            {
                var received = await boundSocket.ReceiveAsync(deadline.Token);
                if (received.RemoteEndPoint.Port == stunServer.Port &&
                    PeerProbePolicy.NormalizeIp(received.RemoteEndPoint.Address).Equals(PeerProbePolicy.NormalizeIp(stunServer.Address)) &&
                    StunProtocol.TryParseBindingSuccessResponse(received.Buffer, txId, out var mapped))
                    return mapped;
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        return null;
    }
}
