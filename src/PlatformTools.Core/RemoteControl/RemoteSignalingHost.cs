using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Services;

namespace PlatformTools.Core.RemoteControl;

public enum SignalingExposureMode
{
    LocalOnly,
    CloudflareQuick,
    CloudflareNamed
}

public sealed record SignalingHostOptions(
    SignalingExposureMode Mode = SignalingExposureMode.LocalOnly,
    int LocalPort = 0,
    string TunnelName = "",
    string Hostname = "");

/// <summary>
/// Manages an in-app RemoteSignalingServer with optional Cloudflare Tunnel (temporary or own domain)
/// so users can toggle public WSS signaling on or off at any time.
/// </summary>
public sealed class RemoteSignalingHost : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RemoteSignalingServer? _server;
    private CloudflaredService? _quick;
    private NamedTunnelService? _named;
    private CancellationTokenSource? _starting;

    public bool IsRunning => _server is not null;
    public Uri? LocalWebSocketUri => _server?.WebSocketUri;
    public string PublicWebSocketUrl { get; private set; } = "";
    public string StatusText { get; private set; } = "未启动";

    public event EventHandler? Changed;
    public event EventHandler<string>? LogReceived;

    public async Task<string> StartAsync(SignalingHostOptions options, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_server is not null) throw new InvalidOperationException("信令服务已在运行 / Signaling host is already running.");
            _starting = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = _starting.Token;

            var server = new RemoteSignalingServer();
            await server.StartAsync(IPAddress.Loopback, options.LocalPort, token);
            _server = server;

            var localHttp = $"http://127.0.0.1:{server.BoundPort}";
            var localWs = server.WebSocketUri.ToString();

            try
            {
                if (options.Mode == SignalingExposureMode.LocalOnly)
                {
                    PublicWebSocketUrl = localWs;
                    StatusText = "仅本地运行";
                    Changed?.Invoke(this, EventArgs.Empty);
                    return PublicWebSocketUrl;
                }

                if (options.Mode == SignalingExposureMode.CloudflareQuick)
                {
                    var quick = new CloudflaredService();
                    _quick = quick;
                    var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var connected = false;
                    var lastError = "";
                    quick.PublicUrlReceived += (_, url) => urlTcs.TrySetResult(url);
                    quick.LogReceived += (_, line) =>
                    {
                        LogReceived?.Invoke(this, line);
                        if (line.Contains("ERR", StringComparison.OrdinalIgnoreCase) || line.Contains("failed", StringComparison.OrdinalIgnoreCase) || line.Contains("error", StringComparison.OrdinalIgnoreCase))
                            lastError = line.Trim();
                        if (line.Contains("Registered tunnel connection", StringComparison.OrdinalIgnoreCase))
                            connected = true;
                    };
                    quick.Exited += (_, code) =>
                    {
                        var detail = string.IsNullOrWhiteSpace(lastError) ? $"cloudflared exited ({code})." : $"cloudflared exited ({code}): {lastError}";
                        urlTcs.TrySetException(new InvalidOperationException(detail));
                    };

                    await quick.StartQuickTunnelAsync(localHttp, token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));
                    var publicHttps = await urlTcs.Task.WaitAsync(timeout.Token);
                    while (!connected && !timeout.IsCancellationRequested)
                        await Task.Delay(150, timeout.Token);

                    PublicWebSocketUrl = ToWssUrl(publicHttps);
                    StatusText = "CF 临时域名就绪";
                    Changed?.Invoke(this, EventArgs.Empty);
                    return PublicWebSocketUrl;
                }

                // CloudflareNamed
                if (string.IsNullOrWhiteSpace(options.TunnelName) || string.IsNullOrWhiteSpace(options.Hostname))
                    throw new ArgumentException("自有域名模式需要填写隧道名称和完整域名 / Tunnel name and hostname are required.");
                var named = new NamedTunnelService();
                _named = named;
                var connectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var namedLastError = "";
                named.LogReceived += (_, line) =>
                {
                    LogReceived?.Invoke(this, line);
                    if (line.Contains("ERR", StringComparison.OrdinalIgnoreCase) || line.Contains("failed", StringComparison.OrdinalIgnoreCase) || line.Contains("error", StringComparison.OrdinalIgnoreCase))
                        namedLastError = line.Trim();
                    if (line.Contains("Registered tunnel connection", StringComparison.OrdinalIgnoreCase))
                        connectedTcs.TrySetResult();
                };
                named.Exited += (_, code) =>
                {
                    var detail = string.IsNullOrWhiteSpace(namedLastError) ? $"cloudflared exited ({code})." : $"cloudflared exited ({code}): {namedLastError}";
                    connectedTcs.TrySetException(new InvalidOperationException(detail));
                };

                var prepared = await named.PrepareAsync(options.TunnelName.Trim(), options.Hostname.Trim(), localHttp, token);
                named.StartPrepared(prepared);
                using var namedTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                namedTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                await connectedTcs.Task.WaitAsync(namedTimeout.Token);

                PublicWebSocketUrl = $"wss://{options.Hostname.Trim()}/ws";
                StatusText = "CF 自有域名就绪";
                Changed?.Invoke(this, EventArgs.Empty);
                return PublicWebSocketUrl;
            }
            catch
            {
                await StopCoreAsync();
                throw;
            }
        }
        finally
        {
            _starting?.Dispose();
            _starting = null;
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        _starting?.Cancel();
        await _gate.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _gate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (_quick is not null)
        {
            try { await _quick.DisposeAsync(); } catch { }
            _quick = null;
        }
        if (_named is not null)
        {
            try { await _named.DisposeAsync(); } catch { }
            _named = null;
        }
        if (_server is not null)
        {
            try { await _server.DisposeAsync(); } catch { }
            _server = null;
        }
        PublicWebSocketUrl = "";
        StatusText = "未启动";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal static string ToWssUrl(string httpsUrl)
    {
        var uri = new Uri(httpsUrl);
        var builder = new UriBuilder(uri) { Scheme = "wss", Port = -1, Path = "/ws" };
        return builder.Uri.ToString();
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
