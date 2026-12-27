using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using PlatformTools.Core.RemoteControl;

namespace PlatformTools.Server;

/// <summary>
/// Manages the live lifecycle of RemoteSignalingServer, StunUdpServer, persistent ServerConfig,
/// and the embedded Web Management Dashboard + REST APIs with live hot-reload.
/// </summary>
internal sealed class ServerRuntimeManager : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _configPath;
    private readonly string _version;
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;

    private ServerConfig _config;
    private RemoteSignalingServer? _signaling;
    private StunUdpServer? _stun;
    private string _stunStatus = "disabled";
    private string? _discoveredPublicIpv4;

    public ServerRuntimeManager(ServerConfig initialConfig, string configPath, string version)
    {
        _config = initialConfig.Clone();
        _configPath = configPath;
        _version = version;
    }

    public int BoundPort => _signaling?.BoundPort ?? _config.Port;
    public int BoundStunPort => _stun?.BoundPort ?? 0;
    public string StunStatus => _stunStatus;
    public ServerConfig CurrentConfig => _config.Clone();

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await StartSignalingCoreAsync(ct);
            await RestartStunCoreAsync();
        }
        finally { _gate.Release(); }
        _ = DiscoverPublicIpv4BackgroundAsync();
    }

    private async Task DiscoverPublicIpv4BackgroundAsync()
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            var ep = await StunClient.DiscoverPublicEndpointAsync(udp, timeoutMs: 2500);
            if (ep is not null && ep.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ep.Address))
                Volatile.Write(ref _discoveredPublicIpv4, ep.Address.ToString());
        }
        catch { }
    }

    private async Task StartSignalingCoreAsync(CancellationToken ct)
    {
        if (_signaling is not null)
        {
            await _signaling.DisposeAsync();
            _signaling = null;
        }
        var bindAddr = _config.ResolveBindAddress();
        var server = new RemoteSignalingServer(_config.AccessToken);
        server.SetMaxRelayKbpsPerSession(_config.MaxRelayKbpsPerSession);
        await server.StartAsync(bindAddr, _config.Port, ct, _config.MaxConnections, app =>
        {
            if (_config.EnableWebUi)
                MapWebUiAndApi(app);
        });
        _signaling = server;
    }

    private async Task RestartStunCoreAsync()
    {
        if (_stun is not null)
        {
            await _stun.DisposeAsync();
            _stun = null;
        }
        if (!_config.EnableStun || _config.StunPort <= 0)
        {
            _stunStatus = "disabled";
            return;
        }
        try
        {
            var stun = new StunUdpServer();
            stun.Start(_config.ResolveBindAddress(), _config.StunPort);
            _stun = stun;
            _stunStatus = $"udp://{FormatHost(_config.BindAddress)}:{stun.BoundPort}";
        }
        catch (Exception ex)
        {
            _stunStatus = $"error: {ex.Message}";
        }
    }

    private void MapWebUiAndApi(WebApplication app)
    {
        app.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            return Results.Text(ServerDashboardHtml.Html, "text/html; charset=utf-8");
        });

        app.MapGet("/api/auth/check", (HttpContext ctx) =>
        {
            var tokenRequired = !string.IsNullOrWhiteSpace(_config.AccessToken);
            var authorized = !tokenRequired || IsAuthorized(ctx);
            return Results.Ok(new { tokenRequired, authorized });
        });

        app.MapGet("/api/status", (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx)) return Results.Unauthorized();
            var snap = _signaling?.GetSnapshot() ?? new SignalingServerSnapshot(0, 0, 0, 0, [], []);
            var endpoints = BuildClientEndpoints(ctx);
            var clientWsUrl = endpoints.FirstOrDefault()?.Url ?? $"ws://127.0.0.1:{BoundPort}/ws";

            return Results.Ok(new
            {
                version = _version,
                os = $"{RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.ProcessArchitecture})",
                uptimeSeconds = (long)(DateTimeOffset.UtcNow - _startedAtUtc).TotalSeconds,
                boundPort = BoundPort,
                bindAddress = _config.BindAddress,
                stunEnabled = _config.EnableStun,
                stunPort = BoundStunPort,
                stunStatus = _stunStatus,
                tokenEnabled = !string.IsNullOrWhiteSpace(_config.AccessToken),
                clientWsUrl,
                clientEndpoints = endpoints,
                configPath = _configPath,
                snapshot = snap
            });
        });

        app.MapGet("/api/config", (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx)) return Results.Unauthorized();
            return Results.Ok(_config.Clone());
        });

        app.MapPost("/api/config", async (HttpContext ctx) =>
        {
            if (!IsAuthorized(ctx)) return Results.Unauthorized();
            ServerConfig? updated;
            try
            {
                updated = await JsonSerializer.DeserializeAsync<ServerConfig>(
                    ctx.Request.Body,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = $"JSON 解析失败: {ex.Message}" });
            }
            if (updated is null) return Results.BadRequest(new { error = "配置不能为空。" });

            updated.EnableWebUi = _config.EnableWebUi; // Keep Web UI enabled when edited from Web UI
            updated.Normalize();
            try { updated.Validate(); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }

            var needsListenerRestart = await ApplyConfigAsync(updated);
            return Results.Ok(new
            {
                saved = true,
                restartingListener = needsListenerRestart,
                newPort = updated.Port,
                config = updated
            });
        });

        app.MapPost("/api/sessions/{sessionId}/revoke", async (HttpContext ctx, string sessionId) =>
        {
            if (!IsAuthorized(ctx)) return Results.Unauthorized();
            var revoked = _signaling is not null && await _signaling.RevokeSessionAsync(sessionId);
            return Results.Ok(new { revoked });
        });
    }

    public async Task<bool> ApplyConfigAsync(ServerConfig updated, CancellationToken ct = default)
    {
        updated.Validate();
        bool needsListenerRestart;
        bool needsStunRestart;

        await _gate.WaitAsync(ct);
        try
        {
            var prev = _config;
            needsListenerRestart =
                !string.Equals(prev.BindAddress, updated.BindAddress, StringComparison.OrdinalIgnoreCase) ||
                prev.Port != updated.Port ||
                prev.MaxConnections != updated.MaxConnections;
            needsStunRestart =
                needsListenerRestart ||
                prev.EnableStun != updated.EnableStun ||
                prev.StunPort != updated.StunPort;

            _config = updated.Clone();
            _config.Save(_configPath);

            // Immediately hot-apply access token and per-session relay cap without dropping connections
            _signaling?.SetAccessToken(_config.AccessToken);
            _signaling?.SetMaxRelayKbpsPerSession(_config.MaxRelayKbpsPerSession);

            if (needsStunRestart && !needsListenerRestart)
                await RestartStunCoreAsync();
        }
        finally { _gate.Release(); }

        if (needsListenerRestart)
        {
            // Defer TCP Kestrel restart briefly so the HTTP 200 response finishes flushing to the browser
            _ = Task.Run(async () =>
            {
                await Task.Delay(350);
                await _gate.WaitAsync();
                try
                {
                    await StartSignalingCoreAsync(CancellationToken.None);
                    await RestartStunCoreAsync();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Failed to restart listener: {ex.Message}");
                }
                finally { _gate.Release(); }
            });
        }

        return needsListenerRestart;
    }

    private bool IsAuthorized(HttpContext ctx)
    {
        var expected = _config.AccessToken;
        if (string.IsNullOrWhiteSpace(expected)) return true;
        var provided = ctx.Request.Headers["X-PlatformTools-Token"].FirstOrDefault()
            ?? ctx.Request.Query["token"].FirstOrDefault()
            ?? "";
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private sealed record ClientEndpointInfo(string Kind, string Label, string Url);

    private ClientEndpointInfo[] BuildClientEndpoints(HttpContext ctx)
    {
        var list = new List<ClientEndpointInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokenSuffix = string.IsNullOrWhiteSpace(_config.AccessToken)
            ? ""
            : $"?token={Uri.EscapeDataString(_config.AccessToken)}";
        var port = BoundPort;

        void Add(string kind, string label, string url)
        {
            if (seen.Add(url)) list.Add(new ClientEndpointInfo(kind, label, url));
        }

        // 1. User-configured PublicHost (custom domain or reverse proxy)
        if (!string.IsNullOrWhiteSpace(_config.PublicHost))
        {
            var customScheme = _config.UseTlsForShareUrl || ctx.Request.IsHttps ? "wss" : "ws";
            Add("public", "自定义公网域名", $"{customScheme}://{_config.PublicHost}/ws{tokenSuffix}");
        }

        // 2. Discovered public IPv4 (via STUN)
        var pubV4 = Volatile.Read(ref _discoveredPublicIpv4);
        if (!string.IsNullOrWhiteSpace(pubV4))
            Add("public", "公网 IPv4", $"ws://{pubV4}:{port}/ws{tokenSuffix}");

        // 3. Network interface LAN IPv4 & Global Unicast IPv6 (split physical vs virtual/proxy adapters)
        var lanV4 = new List<(string Name, string Ip)>();
        var virtualV4 = new List<(string Name, string Ip)>();
        var pubV6 = new List<(string Name, string Ip)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    var addr = ua.Address;
                    if (addr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr))
                    {
                        var ip = addr.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        if (IsVirtualOrProxyInterface(ni.Name, ni.Description, ip))
                            virtualV4.Add((ni.Name, ip));
                        else
                            lanV4.Add((ni.Name, ip));
                    }
                    else if (addr.AddressFamily == AddressFamily.InterNetworkV6 && LanDirectTransport.IsGlobalUnicastIpv6(addr))
                    {
                        var clean = new IPAddress(addr.GetAddressBytes()).ToString();
                        pubV6.Add((ni.Name, clean));
                    }
                }
            }
        }
        catch { }

        foreach (var (name, ip) in pubV6)
            Add("public", $"公网 IPv6 · {name}", $"ws://[{ip}]:{port}/ws{tokenSuffix}");
        foreach (var (name, ip) in lanV4)
            Add("lan", $"局域网 · {name}", $"ws://{ip}:{port}/ws{tokenSuffix}");
        foreach (var (name, ip) in virtualV4)
            Add("virtual", $"虚拟网卡 · {name}", $"ws://{ip}:{port}/ws{tokenSuffix}");

        // 4. Loopback fallback
        Add("local", "仅本机", $"ws://127.0.0.1:{port}/ws{tokenSuffix}");
        return list.ToArray();
    }

    internal static bool IsVirtualOrProxyInterface(string name, string description, string ip)
    {
        if (ip.StartsWith("198.18.", StringComparison.Ordinal) || ip.StartsWith("198.19.", StringComparison.Ordinal))
            return true;
        var combined = $"{name} {description}";
        string[] markers = ["vEthernet", "WSL", "Hyper-V", "Docker", "VMware", "VirtualBox", "Loopback", "TUN", "TAP", "Clash", "Mihomo", "Meta", "sing-box", "Wintun", "ZeroTier"];
        foreach (var m in markers)
            if (combined.Contains(m, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static string FormatHost(string addr) =>
        addr.Contains(':') && !addr.StartsWith('[') ? $"[{addr}]" : addr;

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_stun is not null) { await _stun.DisposeAsync(); _stun = null; }
            if (_signaling is not null) { await _signaling.DisposeAsync(); _signaling = null; }
        }
        finally { _gate.Release(); }
        _gate.Dispose();
    }
}
