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
            var reqHost = string.IsNullOrWhiteSpace(_config.PublicHost)
                ? (ctx.Request.Host.HasValue ? ctx.Request.Host.Value : $"127.0.0.1:{BoundPort}")
                : _config.PublicHost;
            var scheme = _config.UseTlsForShareUrl || ctx.Request.IsHttps ? "wss" : "ws";
            var tokenSuffix = string.IsNullOrWhiteSpace(_config.AccessToken)
                ? ""
                : $"?token={Uri.EscapeDataString(_config.AccessToken)}";
            var clientWsUrl = $"{scheme}://{reqHost}/ws{tokenSuffix}";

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

            // Immediately hot-apply access token without dropping connections
            _signaling?.SetAccessToken(_config.AccessToken);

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
