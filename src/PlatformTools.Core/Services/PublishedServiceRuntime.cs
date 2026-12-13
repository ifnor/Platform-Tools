using System;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

internal interface IPublishedServiceRuntime : IAsyncDisposable
{
    event EventHandler<string>? LogReceived;
    event EventHandler<int>? Exited;
    Task<string> StartAsync(PublishedServiceDefinition definition, string? apiToken, CancellationToken cancellationToken);
    Task StartLocalAsync(PublishedServiceDefinition definition, CancellationToken cancellationToken);
    Task StopTunnelAsync();
}

internal sealed class PublishedServiceRuntime : IPublishedServiceRuntime
{
    private readonly LocalHttpService _local = new();
    private readonly object _sync = new();
    private CloudflaredService? _quick;
    private NamedTunnelService? _named;
    private TaskCompletionSource<string>? _ready;
    private bool _connected;
    private string? _address;
    private bool _tunnelStopping;
    private bool _disposing;
    public event EventHandler<string>? LogReceived;
    public event EventHandler<int>? Exited;

    public async Task<string> StartAsync(PublishedServiceDefinition definition, string? apiToken, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            _connected = false;
            _address = null;
            _tunnelStopping = false;
            _ready = ready;
        }
        try
        {
            if (definition.HasBuiltInService && !_local.IsRunning) await StartLocalAsync(definition, timeout.Token);
            if (definition.IsQuick)
            {
                var quick = new CloudflaredService();
                quick.LogReceived += OnLog;
                quick.PublicUrlReceived += (_, address) => { lock (_sync) { _address = address; CompleteIfReady(); } };
                quick.Exited += (sender, code) => OnExited(sender, code);
                _quick = quick;
                await quick.StartQuickTunnelAsync(definition.LocalAddress, timeout.Token);
            }
            else
            {
                var named = new NamedTunnelService();
                named.LogReceived += OnLog;
                named.Exited += (sender, code) => OnExited(sender, code);
                _named = named;
                var result = await named.PrepareAsync(definition.TunnelName, definition.Hostname, definition.LocalAddress, timeout.Token);
                if (definition.ProtectedAccess)
                {
                    LogReceived?.Invoke(this, "正在配置身份保护…");
                    await new CloudflareAccessService().ConfigureEmailProtectionAsync(
                        string.IsNullOrWhiteSpace(definition.AccountId) ? result.AccountId : definition.AccountId,
                        apiToken ?? "", definition.Name, definition.Hostname, definition.AllowedEmails, timeout.Token);
                }
                timeout.Token.ThrowIfCancellationRequested();
                lock (_sync) _address = definition.Protocol is "http" or "https" ? "https://" + definition.Hostname : definition.Hostname;
                named.StartPrepared(result);
            }
            return await ready.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("90 秒内未能建立隧道连接，请检查网络并查看日志。");
        }
    }

    public async Task StartLocalAsync(PublishedServiceDefinition definition, CancellationToken cancellationToken)
    {
        if (_local.IsRunning) return;
        await _local.StartAsync(definition, cancellationToken);
        LogReceived?.Invoke(this, "本地服务已就绪 / Local service ready: " + definition.LocalAddress);
    }

    public async Task StopTunnelAsync()
    {
        CloudflaredService? quick;
        NamedTunnelService? named;
        TaskCompletionSource<string>? ready;
        lock (_sync)
        {
            _tunnelStopping = true;
            quick = _quick;
            named = _named;
            ready = _ready;
            _quick = null;
            _named = null;
            _ready = null;
            _connected = false;
            _address = null;
        }
        ready?.TrySetCanceled();
        try { if (quick is not null) await quick.DisposeAsync(); }
        finally { if (named is not null) await named.DisposeAsync(); }
    }

    private void OnLog(object? sender, string line)
    {
        LogReceived?.Invoke(this, line);
        if (line.Contains("Registered tunnel connection", StringComparison.OrdinalIgnoreCase))
            lock (_sync) { _connected = true; CompleteIfReady(); }
    }
    private void CompleteIfReady() { if (_connected && _address is not null) _ready?.TrySetResult(_address); }
    private void OnExited(object? sender, int code)
    {
        TaskCompletionSource<string>? ready;
        lock (_sync)
        {
            if (_disposing || _tunnelStopping) return;
            if (sender != _quick && sender != _named) return;
            ready = _ready;
        }
        ready?.TrySetException(new InvalidOperationException($"隧道进程启动失败（退出码 {code}）。"));
        Exited?.Invoke(this, code);
    }
    public async ValueTask DisposeAsync()
    {
        _disposing = true;
        try { await StopTunnelAsync(); }
        finally { await _local.DisposeAsync(); }
    }
}
