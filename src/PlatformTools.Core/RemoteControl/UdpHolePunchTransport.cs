using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.Core.RemoteControl;

/// <summary>
/// Tier-2 Public P2P UDP Hole Punching transport.
/// Uses RFC 5389 STUN on a bound UDP socket to discover the public reflexive IP:Port,
/// performs authenticated simultaneous UDP hole punching against peer candidates,
/// and transmits MTU-safe fragmented binary frames with zero head-of-line blocking and NAT keepalive.
/// Falls back cleanly to WebSocket relay when symmetric NAT blocks direct punching.
/// </summary>
public sealed class UdpHolePunchTransport : IAsyncDisposable
{
    private const byte PacketPunchReq = 0x01;
    private const byte PacketPunchAck = 0x02;
    private const byte PacketDataChunk = 0x03;
    private const byte PacketKeepAlive = 0x04;
    private const int MaxChunkPayload = 1180; // Safely below 1280 IPv6/IPv4 minimum MTU

    private UdpClient? _udp;
    private IPEndPoint? _remoteEndPoint;
    private CancellationTokenSource? _cts;
    private byte[] _reqToken = [];
    private byte[] _ackToken = [];
    private uint _nextFrameId;
    private int _connectedFlag;
    private readonly ConcurrentDictionary<uint, FrameReassembly> _reassembly = new();

    public bool IsConnected => Volatile.Read(ref _connectedFlag) == 1 && _remoteEndPoint is not null;
    public int BoundPort { get; private set; }
    public IPEndPoint? PublicEndPoint { get; private set; }
    public IPEndPoint? RemoteEndPoint => _remoteEndPoint;
    public bool IsLanRemote => _remoteEndPoint is { } ep && IsPrivateOrLoopback(ep.Address);

    private static bool IsPrivateOrLoopback(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal;
    }

    public event EventHandler<byte[]>? FrameReceived;
    public event EventHandler? Connected;

    private sealed class FrameReassembly(int totalChunks)
    {
        public readonly byte[]?[] Chunks = new byte[totalChunks][];
        public int ReceivedCount;
        public readonly DateTimeOffset CreatedAt = DateTimeOffset.UtcNow;
    }

    public async Task<string[]> StartAndGatherCandidatesAsync(
        string sessionId,
        string sessionFingerprint,
        string[]? stunServers = null,
        int stunTimeoutMs = 1500,
        CancellationToken ct = default)
    {
        _cts = new CancellationTokenSource();
        _reqToken = SHA256.HashData(Encoding.UTF8.GetBytes($"udp-punch-req:{sessionId}:{sessionFingerprint}"));
        _ackToken = SHA256.HashData(Encoding.UTF8.GetBytes($"udp-punch-ack:{sessionId}:{sessionFingerprint}"));

        var udp = CreateDualModeOrV4Udp();
        BoundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        _udp = udp;

        var candidates = new List<string>();
        // Discover public reflexive endpoint BEFORE starting the receive loop so STUN response isn't stolen.
        PublicEndPoint = await StunClient.DiscoverPublicEndpointAsync(udp, stunServers, stunTimeoutMs, ct);
        if (PublicEndPoint is not null)
            candidates.Add(FormatEndPoint(PublicEndPoint));

        candidates.AddRange(LanDirectTransport.GetLocalCandidates(BoundPort));

        _ = ReceiveLoopAsync(udp, _cts.Token);
        _ = KeepAliveLoopAsync(udp, _cts.Token);

        return candidates.Distinct(StringComparer.Ordinal).ToArray();
    }

    public void StartPunching(string[] peerCandidates, int durationMs = 3000)
    {
        if (_udp is not { } udp || _cts is null || peerCandidates.Length == 0) return;
        var targets = new List<IPEndPoint>();
        foreach (var c in peerCandidates.Take(16))
        {
            if (IPEndPoint.TryParse(c, out var ep))
                targets.Add(NormalizeForSocket(udp, ep));
        }
        if (targets.Count == 0) return;

        var punchPacket = new byte[1 + 32];
        punchPacket[0] = PacketPunchReq;
        _reqToken.CopyTo(punchPacket, 1);

        var ct = _cts.Token;
        _ = Task.Run(async () =>
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(durationMs);
            while (!ct.IsCancellationRequested && !IsConnected && DateTimeOffset.UtcNow < deadline)
            {
                foreach (var target in targets)
                {
                    if (IsConnected || ct.IsCancellationRequested) break;
                    try { await udp.SendAsync(punchPacket, target, ct); }
                    catch { }
                }
                try { await Task.Delay(120, ct); }
                catch (OperationCanceledException) { break; }
            }
        }, ct);
    }

    public async Task SendFrameAsync(byte[] payload, CancellationToken ct = default)
    {
        if (_udp is not { } udp || _remoteEndPoint is not { } remote || !IsConnected) return;
        if (payload.Length == 0 || payload.Length > SignalingMessage.MaxMediaMessageBytes) return;

        var frameId = Interlocked.Increment(ref _nextFrameId);
        var totalChunks = (payload.Length + MaxChunkPayload - 1) / MaxChunkPayload;
        if (totalChunks > ushort.MaxValue) return;

        for (var i = 0; i < totalChunks; i++)
        {
            var offset = i * MaxChunkPayload;
            var len = Math.Min(MaxChunkPayload, payload.Length - offset);
            var datagram = new byte[9 + len];
            datagram[0] = PacketDataChunk;
            BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(1, 4), frameId);
            BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(5, 2), (ushort)i);
            BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(7, 2), (ushort)totalChunks);
            Buffer.BlockCopy(payload, offset, datagram, 9, len);
            await udp.SendAsync(datagram, remote, ct);
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        var ackPacket = new byte[1 + 32];
        ackPacket[0] = PacketPunchAck;
        _ackToken.CopyTo(ackPacket, 1);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var res = await udp.ReceiveAsync(ct);
                var buf = res.Buffer;
                if (buf.Length == 0) continue;

                switch (buf[0])
                {
                    case PacketPunchReq when buf.Length == 33 && CryptographicOperations.FixedTimeEquals(buf.AsSpan(1, 32), _reqToken):
                        _remoteEndPoint = res.RemoteEndPoint;
                        for (var i = 0; i < 3; i++)
                        {
                            try { await udp.SendAsync(ackPacket, res.RemoteEndPoint, ct); }
                            catch { }
                        }
                        MarkConnected();
                        break;

                    case PacketPunchAck when buf.Length == 33 && CryptographicOperations.FixedTimeEquals(buf.AsSpan(1, 32), _ackToken):
                        _remoteEndPoint = res.RemoteEndPoint;
                        MarkConnected();
                        break;

                    case PacketDataChunk when buf.Length > 9 && IsConnected:
                        HandleDataChunk(buf);
                        break;

                    case PacketKeepAlive:
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void HandleDataChunk(byte[] buf)
    {
        var frameId = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(1, 4));
        var chunkIdx = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(5, 2));
        var totalChunks = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(7, 2));
        if (totalChunks == 0 || chunkIdx >= totalChunks) return;

        var entry = _reassembly.GetOrAdd(frameId, _ => new FrameReassembly(totalChunks));
        if (entry.Chunks.Length != totalChunks) return;

        byte[]? completed = null;
        lock (entry)
        {
            if (entry.Chunks[chunkIdx] is null)
            {
                var chunk = new byte[buf.Length - 9];
                Buffer.BlockCopy(buf, 9, chunk, 0, chunk.Length);
                entry.Chunks[chunkIdx] = chunk;
                entry.ReceivedCount++;
                if (entry.ReceivedCount == totalChunks)
                {
                    var totalLen = 0;
                    for (var i = 0; i < totalChunks; i++) totalLen += entry.Chunks[i]!.Length;
                    completed = new byte[totalLen];
                    var pos = 0;
                    for (var i = 0; i < totalChunks; i++)
                    {
                        var part = entry.Chunks[i]!;
                        Buffer.BlockCopy(part, 0, completed, pos, part.Length);
                        pos += part.Length;
                    }
                }
            }
        }

        if (completed is not null)
        {
            _reassembly.TryRemove(frameId, out _);
            FrameReceived?.Invoke(this, completed);
        }

        if (_reassembly.Count > 12)
        {
            var cutoff = DateTimeOffset.UtcNow.AddMilliseconds(-1500);
            foreach (var kv in _reassembly)
                if (kv.Value.CreatedAt < cutoff) _reassembly.TryRemove(kv.Key, out _);
        }
    }

    private void MarkConnected()
    {
        if (Interlocked.Exchange(ref _connectedFlag, 1) == 0)
            Connected?.Invoke(this, EventArgs.Empty);
    }

    private async Task KeepAliveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        var keepAlive = new byte[] { PacketKeepAlive };
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (IsConnected && _remoteEndPoint is { } remote)
                {
                    try { await udp.SendAsync(keepAlive, remote, ct); }
                    catch { }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static UdpClient CreateDualModeOrV4Udp()
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetworkV6);
            udp.Client.DualMode = true;
            DisableWindowsConnReset(udp);
            udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            return udp;
        }
        catch
        {
            var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            DisableWindowsConnReset(udp);
            return udp;
        }
    }

    private static void DisableWindowsConnReset(UdpClient udp)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // Prevent Windows SIO_UDP_CONNRESET (ICMP Port Unreachable) from tearing down the UDP receive loop during punching.
            const int SioUdpConnReset = -1744830452;
            udp.Client.IOControl((IOControlCode)SioUdpConnReset, [0], null);
        }
        catch { }
    }

    private static IPEndPoint NormalizeForSocket(UdpClient udp, IPEndPoint ep)
    {
        if (udp.Client.AddressFamily == AddressFamily.InterNetworkV6 && ep.AddressFamily == AddressFamily.InterNetwork)
            return new IPEndPoint(ep.Address.MapToIPv6(), ep.Port);
        return ep;
    }

    private static string FormatEndPoint(IPEndPoint ep) =>
        ep.AddressFamily == AddressFamily.InterNetworkV6 && !ep.Address.IsIPv4MappedToIPv6
            ? $"[{ep.Address}]:{ep.Port}"
            : $"{(ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address)}:{ep.Port}";

    public ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _udp?.Dispose();
        _reassembly.Clear();
        return ValueTask.CompletedTask;
    }
}
