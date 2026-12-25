using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.Core.RemoteControl;

/// <summary>
/// Tier-1 Direct TCP data channel supporting both LAN IPv4 and global unicast IPv6 (dual-stack).
/// Host listens on an ephemeral dual-stack port and advertises LAN IPv4 + public IPv6 candidates;
/// Controller attempts fast direct TCP connect with session fingerprint handshake before falling back.
/// </summary>
public sealed class LanDirectTransport : IAsyncDisposable
{
    private TcpListener? _listener;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private CancellationTokenSource? _cts;

    public bool IsConnected => _client is { Connected: true } && _stream is not null;
    public int BoundPort { get; private set; }
    public bool IsIpv6Connection { get; private set; }
    public event EventHandler<byte[]>? FrameReceived;
    public event EventHandler? Connected;

    public string[] StartHostListener(string sessionId, string sessionFingerprint)
    {
        _cts = new CancellationTokenSource();
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.IPv6Any, 0);
            listener.Server.DualMode = true;
            listener.Start();
        }
        catch
        {
            listener = new TcpListener(IPAddress.Any, 0);
            listener.Start();
        }
        BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;

        var expectedAuth = ComputeAuthToken(sessionId, sessionFingerprint);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var incoming = await listener.AcceptTcpClientAsync(_cts.Token);
                    incoming.NoDelay = true;
                    var stream = incoming.GetStream();
                    var tokenBuf = new byte[32];
                    if (await ReadExactAsync(stream, tokenBuf, _cts.Token) && CryptographicOperations.FixedTimeEquals(tokenBuf, expectedAuth))
                    {
                        _client = incoming;
                        _stream = stream;
                        if (incoming.Client.RemoteEndPoint is IPEndPoint remoteEp)
                            IsIpv6Connection = remoteEp.AddressFamily == AddressFamily.InterNetworkV6 && !remoteEp.Address.IsIPv4MappedToIPv6;
                        Connected?.Invoke(this, EventArgs.Empty);
                        _ = ReceiveLoopAsync(stream, _cts.Token);
                        break;
                    }
                    incoming.Dispose();
                }
            }
            catch { }
        }, _cts.Token);

        return GetLocalCandidates(BoundPort);
    }

    public async Task<bool> TryConnectControllerAsync(string[] candidates, string sessionId, string sessionFingerprint, int timeoutMs = 500)
    {
        if (candidates.Length == 0) return false;
        _cts = new CancellationTokenSource();
        var authToken = ComputeAuthToken(sessionId, sessionFingerprint);
        foreach (var candidate in candidates.Take(12))
        {
            if (!IPEndPoint.TryParse(candidate, out var ep))
                continue;
            var tcp = new TcpClient(ep.AddressFamily) { NoDelay = true };
            try
            {
                using var attemptCts = new CancellationTokenSource(timeoutMs);
                await tcp.ConnectAsync(ep.Address, ep.Port, attemptCts.Token);
                var stream = tcp.GetStream();
                await stream.WriteAsync(authToken, attemptCts.Token);
                await stream.FlushAsync(attemptCts.Token);
                _client = tcp;
                _stream = stream;
                IsIpv6Connection = ep.AddressFamily == AddressFamily.InterNetworkV6 && !ep.Address.IsIPv4MappedToIPv6;
                Connected?.Invoke(this, EventArgs.Empty);
                _ = ReceiveLoopAsync(stream, _cts.Token);
                return true;
            }
            catch { tcp.Dispose(); }
        }
        return false;
    }

    public async Task SendFrameAsync(byte[] payload, CancellationToken ct = default)
    {
        if (_stream is not { } stream) return;
        await _sendGate.WaitAsync(ct);
        try
        {
            var lenBuf = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, payload.Length);
            await stream.WriteAsync(lenBuf, ct);
            await stream.WriteAsync(payload, ct);
        }
        finally { _sendGate.Release(); }
    }

    private async Task ReceiveLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, lenBuf, ct)) break;
                var len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (len <= 0 || len > SignalingMessage.MaxMediaMessageBytes) break;
                var body = new byte[len];
                if (!await ReadExactAsync(stream, body, ct)) break;
                FrameReceived?.Invoke(this, body);
            }
        }
        catch { }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    private static byte[] ComputeAuthToken(string sessionId, string fingerprint) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"lan-direct:{sessionId}:{fingerprint}"));

    public static string[] GetLocalCandidates(int port)
    {
        var ipv4 = new List<string>();
        var ipv6 = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    var addr = ua.Address;
                    if (addr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr))
                    {
                        ipv4.Add($"{addr}:{port}");
                    }
                    else if (addr.AddressFamily == AddressFamily.InterNetworkV6 && IsGlobalUnicastIpv6(addr))
                    {
                        var clean = new IPAddress(addr.GetAddressBytes()); // Strip scope ID for public routing
                        ipv6.Add($"[{clean}]:{port}");
                    }
                }
            }
        }
        catch { }
        // Prioritize LAN IPv4 first, then public global IPv6, then loopback for local tests.
        ipv4.AddRange(ipv6);
        ipv4.Add($"127.0.0.1:{port}");
        ipv4.Add($"[::1]:{port}");
        return ipv4.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static bool IsGlobalUnicastIpv6(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal ||
            address.IsIPv6Multicast || address.IsIPv6Teredo || address.IsIPv4MappedToIPv6)
            return false;
        var bytes = address.GetAddressBytes();
        // Exclude ULA fc00::/7 (private IPv6) and unspecified ::
        if ((bytes[0] & 0xFE) == 0xFC) return false;
        // Global unicast is 2000::/3
        return (bytes[0] & 0xE0) == 0x20;
    }

    public static string[] GetLocalIpv4Candidates(int port) =>
        GetLocalCandidates(port).Where(c => !c.StartsWith('[')).ToArray();

    public ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _listener?.Stop();
        _stream?.Dispose();
        _client?.Dispose();
        _sendGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
