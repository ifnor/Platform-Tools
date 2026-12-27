using System.Net;
using System.Net.Sockets;
using PlatformTools.Core.RemoteControl;

namespace PlatformTools.Server;

/// <summary>
/// Minimal RFC 5389 STUN Binding Responder so self-hosted PlatformTools.Server nodes
/// can assist clients with low-latency NAT discovery and UDP P2P hole punching.
/// </summary>
internal sealed class StunUdpServer : IAsyncDisposable
{
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public int BoundPort { get; private set; }

    public void Start(IPAddress bindAddress, int port)
    {
        if (_udp is not null) throw new InvalidOperationException("STUN server is already running.");
        var endpoint = new IPEndPoint(bindAddress, port);
        var udp = new UdpClient(bindAddress.AddressFamily);
        if (bindAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            try { udp.Client.DualMode = true; } catch { }
        }
        udp.Client.Bind(endpoint);
        _udp = udp;
        BoundPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => ServeLoopAsync(udp, _cts.Token));
    }

    private static async Task ServeLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                var buf = result.Buffer;
                // RFC 5389 Binding Request: 20+ bytes, Type 0x0001, Magic Cookie 0x2112A442
                if (buf.Length < 20) continue;
                if (buf[0] != 0x00 || buf[1] != 0x01) continue;
                if (buf[4] != 0x21 || buf[5] != 0x12 || buf[6] != 0xA4 || buf[7] != 0x42) continue;

                var response = StunClient.BuildBindingResponse(buf.AsSpan(8, 12), result.RemoteEndPoint);
                await udp.SendAsync(response, result.RemoteEndPoint, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch { /* Ignore malformed datagrams or transient socket errors. */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
            _cts = null;
        }
        _udp?.Dispose();
        _udp = null;
        if (_loopTask is not null)
        {
            try { await _loopTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _loopTask = null;
        }
    }
}
