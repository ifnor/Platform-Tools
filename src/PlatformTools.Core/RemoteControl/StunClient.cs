using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.Core.RemoteControl;

/// <summary>
/// Minimal, zero-dependency RFC 5389 STUN Binding client for discovering the public reflexive
/// UDP IP:Port of an already-bound UdpClient socket (preserving NAT port mapping for hole punching).
/// </summary>
public static class StunClient
{
    public const ushort BindingRequest = 0x0001;
    public const ushort BindingSuccessResponse = 0x0101;
    public const uint MagicCookie = 0x2112A442;
    private const ushort AttrMappedAddress = 0x0001;
    private const ushort AttrXorMappedAddress = 0x0020;

    public static readonly string[] DefaultStunServers =
    [
        "stun.cloudflare.com:3478",
        "stun.l.google.com:19302"
    ];

    public static async Task<IPEndPoint?> DiscoverPublicEndpointAsync(
        UdpClient socket,
        string[]? stunServers = null,
        int timeoutMs = 1500,
        CancellationToken ct = default)
    {
        var servers = stunServers is { Length: > 0 } ? stunServers : DefaultStunServers;
        foreach (var server in servers)
        {
            var ep = await QuerySingleServerAsync(socket, server, timeoutMs, ct);
            if (ep is not null) return ep;
        }
        return null;
    }

    private static async Task<IPEndPoint?> QuerySingleServerAsync(UdpClient socket, string serverHostPort, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var target = await ResolveHostPortAsync(serverHostPort, socket.Client.AddressFamily, ct);
            if (target is null) return null;

            var txId = RandomNumberGenerator.GetBytes(12);
            var request = BuildBindingRequest(txId);

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(timeoutMs);

            await socket.SendAsync(request, target, attemptCts.Token);
            while (!attemptCts.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(attemptCts.Token);
                if (TryParseBindingResponse(result.Buffer, txId, out var mapped))
                    return mapped;
            }
        }
        catch { }
        return null;
    }

    public static byte[] BuildBindingRequest(ReadOnlySpan<byte> transactionId)
    {
        if (transactionId.Length != 12) throw new ArgumentException("STUN transaction ID must be 12 bytes.");
        var packet = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(packet.AsSpan(8, 12));
        return packet;
    }

    public static byte[] BuildBindingResponse(ReadOnlySpan<byte> transactionId, IPEndPoint mapped)
    {
        if (transactionId.Length != 12) throw new ArgumentException("STUN transaction ID must be 12 bytes.");
        var addr = mapped.Address.IsIPv4MappedToIPv6 ? mapped.Address.MapToIPv4() : mapped.Address;
        var isV6 = addr.AddressFamily == AddressFamily.InterNetworkV6;
        var addrBytes = addr.GetAddressBytes();
        var attrValLen = 4 + addrBytes.Length;
        var packet = new byte[20 + 4 + attrValLen];

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingSuccessResponse);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)(4 + attrValLen));
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(packet.AsSpan(8, 12));

        // XOR-MAPPED-ADDRESS attribute
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20, 2), AttrXorMappedAddress);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22, 2), (ushort)attrValLen);
        packet[24] = 0;
        packet[25] = isV6 ? (byte)0x02 : (byte)0x01;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(26, 2), (ushort)(mapped.Port ^ (MagicCookie >> 16)));

        Span<byte> xorKey = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(xorKey[..4], MagicCookie);
        transactionId.CopyTo(xorKey[4..]);
        for (var i = 0; i < addrBytes.Length; i++)
            packet[28 + i] = (byte)(addrBytes[i] ^ xorKey[i]);

        return packet;
    }

    public static bool TryParseBindingResponse(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> expectedTxId, out IPEndPoint? mapped)
    {
        mapped = null;
        if (packet.Length < 20) return false;
        var msgType = BinaryPrimitives.ReadUInt16BigEndian(packet[..2]);
        var msgLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        var cookie = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4));
        if (msgType != BindingSuccessResponse || cookie != MagicCookie || packet.Length < 20 + msgLen)
            return false;
        if (!packet.Slice(8, 12).SequenceEqual(expectedTxId))
            return false;

        var offset = 20;
        var end = 20 + msgLen;
        IPEndPoint? fallbackMapped = null;
        while (offset + 4 <= end)
        {
            var attrType = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            var attrLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2));
            offset += 4;
            if (offset + attrLen > end) break;
            var val = packet.Slice(offset, attrLen);

            if (attrType == AttrXorMappedAddress && TryDecodeAddress(val, expectedTxId, xor: true, out var xorEp))
            {
                mapped = xorEp;
                return true;
            }
            if (attrType == AttrMappedAddress && TryDecodeAddress(val, expectedTxId, xor: false, out var plainEp))
                fallbackMapped = plainEp;

            offset += (attrLen + 3) & ~3; // 4-byte padding
        }

        mapped = fallbackMapped;
        return mapped is not null;
    }

    private static bool TryDecodeAddress(ReadOnlySpan<byte> val, ReadOnlySpan<byte> txId, bool xor, out IPEndPoint? ep)
    {
        ep = null;
        if (val.Length < 8) return false;
        var family = val[1];
        var rawPort = BinaryPrimitives.ReadUInt16BigEndian(val.Slice(2, 2));
        var port = xor ? (ushort)(rawPort ^ (MagicCookie >> 16)) : rawPort;

        if (family == 0x01 && val.Length >= 8)
        {
            Span<byte> addr = stackalloc byte[4];
            val.Slice(4, 4).CopyTo(addr);
            if (xor)
            {
                Span<byte> cookieBytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(cookieBytes, MagicCookie);
                for (var i = 0; i < 4; i++) addr[i] ^= cookieBytes[i];
            }
            ep = new IPEndPoint(new IPAddress(addr), port);
            return true;
        }
        if (family == 0x02 && val.Length >= 20)
        {
            Span<byte> addr = stackalloc byte[16];
            val.Slice(4, 16).CopyTo(addr);
            if (xor)
            {
                Span<byte> xorKey = stackalloc byte[16];
                BinaryPrimitives.WriteUInt32BigEndian(xorKey[..4], MagicCookie);
                txId.CopyTo(xorKey[4..]);
                for (var i = 0; i < 16; i++) addr[i] ^= xorKey[i];
            }
            ep = new IPEndPoint(new IPAddress(addr), port);
            return true;
        }
        return false;
    }

    private static async Task<IPEndPoint?> ResolveHostPortAsync(string hostPort, AddressFamily preferredFamily, CancellationToken ct)
    {
        if (IPEndPoint.TryParse(hostPort, out var directEp))
            return directEp;
        var sep = hostPort.LastIndexOf(':');
        if (sep <= 0 || !int.TryParse(hostPort[(sep + 1)..], out var port))
            return null;
        var host = hostPort[..sep].Trim('[', ']');
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        foreach (var a in addresses)
            if (a.AddressFamily == preferredFamily) return new IPEndPoint(a, port);
        foreach (var a in addresses)
            if (a.AddressFamily == AddressFamily.InterNetwork) return new IPEndPoint(a, port);
        return addresses.Length > 0 ? new IPEndPoint(addresses[0], port) : null;
    }
}
