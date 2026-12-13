using System;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

// App-owned FTP instance; UI windows can close without losing access to its lifecycle.
internal sealed class LocalFtpManager
{
    public static LocalFtpManager Current { get; } = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LocalFtpService? _service;
    private CancellationTokenSource? _starting;
    public LocalFtpOptions? Options { get; private set; }
    public bool Running { get; private set; }
    public bool HasActive => _service is not null;
    public string Error { get; private set; } = "";
    public event EventHandler? Changed;

    public async Task StartAsync(LocalFtpOptions options, string password, RcloneDependency dependency, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_service is not null) throw new InvalidOperationException("FTP already active.");
            _starting = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var service = _service = new LocalFtpService();
            Error = "";
            try { await service.StartAsync(options, password, dependency, _starting.Token); }
            catch { await service.DisposeAsync(); _service = null; throw; }
            Options = options; Running = true; Changed?.Invoke(this, EventArgs.Empty);
            _ = ObserveExitAsync(service);
        }
        finally { _starting?.Dispose(); _starting = null; _gate.Release(); }
    }

    private async Task ObserveExitAsync(LocalFtpService service)
    {
        await service.Completion;
        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_service, service)) return;
            Running = false; _service = null;
            await service.DisposeAsync();
            Error = "FTP 进程已退出，请检查配置后重新启动 / FTP process exited; review configuration and restart.";
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        _starting?.Cancel();
        await _gate.WaitAsync();
        try
        {
            if (_service is { } service)
            {
                _service = null; Running = false;
                await service.DisposeAsync(); Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        finally { _gate.Release(); }
    }
}
