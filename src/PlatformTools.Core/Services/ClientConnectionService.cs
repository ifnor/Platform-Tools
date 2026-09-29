using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

public enum ClientConnectionState { Stopped, Starting, Ready, Stopping, Failed }

public sealed class ClientConnectionService : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Func<IClientProxyProcess> _factory;
    private readonly TimeSpan _startupTimeout;
    private readonly Queue<string> _log = new();
    private IClientProxyProcess? _proxy;
    private CancellationTokenSource? _starting;
    private bool _disposed;
    private int _connecting;
    public ClientConnectionState State { get; private set; }
    public string Error { get; private set; } = "";
    public ShareProfile? Profile { get; private set; }
    public int LocalPort { get; private set; }
    public bool IsActive => State is ClientConnectionState.Starting or ClientConnectionState.Ready or ClientConnectionState.Stopping || _proxy is not null;
    public string Log { get { lock (_sync) return string.Join(Environment.NewLine, _log); } }
    public event EventHandler? Changed;
    public event EventHandler<string>? LogReceived;
    public event EventHandler<string>? AuthorizationUrlReceived;
    public ClientConnectionService() : this(() => new ClientProxyProcess(), TimeSpan.FromSeconds(20)) { }
    internal ClientConnectionService(Func<IClientProxyProcess> factory, TimeSpan startupTimeout) { _factory = factory; _startupTimeout = startupTimeout; }

    public async Task ConnectAsync(ShareProfile profile, int localPort, CancellationToken cancellationToken = default)
    {
        profile = ShareProfile.Parse(profile.ToShareCode());
        if (Interlocked.CompareExchange(ref _connecting, 1, 0) != 0)
            throw new InvalidOperationException(RuntimeText.T("连接操作正在进行。", "A connection operation is in progress."));
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sync) _starting = starting;
        var entered = false;
        try
        {
            // A previous process's exit observer may briefly hold the gate after Stop returns.
            await _gate.WaitAsync(starting.Token);
            entered = true;
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsActive) throw new InvalidOperationException(RuntimeText.T("请先断开当前连接。", "Disconnect the current session first."));
            starting.Token.ThrowIfCancellationRequested();
            if (ServiceProtocols.IsWeb(profile.Protocol))
            {
                Process.Start(new ProcessStartInfo(profile.Hostname) { UseShellExecute = true });
                Profile = profile; LocalPort = localPort; Error = ""; SetState(ClientConnectionState.Stopped);
                return;
            }
            lock (_sync) _log.Clear();
            Profile = profile; LocalPort = localPort; Error = ""; SetState(ClientConnectionState.Starting);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(starting.Token);
            timeout.CancelAfter(_startupTimeout);
            try
            {
                starting.Token.ThrowIfCancellationRequested();
                EnsurePortAvailable(localPort);
                var proxy = _factory(); _proxy = proxy;
                proxy.Output += OnOutput;
                proxy.Start(profile, localPort);
                var readiness = proxy.WaitUntilReadyAsync(timeout.Token);
                try
                {
                    var completed = await Task.WhenAny(readiness, proxy.Completion).WaitAsync(timeout.Token);
                    if (completed == proxy.Completion) throw ClientProxyProcess.ExitError(await proxy.Completion);
                    await readiness;
                    if (proxy.Completion.IsCompleted) throw ClientProxyProcess.ExitError(await proxy.Completion);
                    timeout.Token.ThrowIfCancellationRequested();
                }
                finally
                {
                    timeout.Cancel();
                    try { await readiness; } catch (Exception) { }
                }
                starting.Token.ThrowIfCancellationRequested();
                SetState(ClientConnectionState.Ready);
                _ = ObserveExitAsync(proxy);
            }
            catch (Exception ex)
            {
                var error = ex is OperationCanceledException && !starting.IsCancellationRequested
                    ? new TimeoutException(RuntimeText.T("代理启动超时，请查看日志并重试。", "Proxy startup timed out. Check the log and retry.")) : ex;
                try { await ReleaseProxyAsync(); }
                catch (Exception cleanup) { error = new AggregateException(error, cleanup); }
                Error = error is OperationCanceledException ? "" : error.Message;
                SetState(error is OperationCanceledException ? ClientConnectionState.Stopped : ClientConnectionState.Failed);
                throw error;
            }
        }
        finally
        {
            lock (_sync) _starting = null;
            if (entered) _gate.Release();
            Volatile.Write(ref _connecting, 0);
        }
    }

    public async Task StopAsync()
    {
        lock (_sync) _starting?.Cancel();
        await _gate.WaitAsync();
        try
        {
            SetState(ClientConnectionState.Stopping);
            await ReleaseProxyAsync();
            Error = ""; SetState(ClientConnectionState.Stopped);
        }
        catch (Exception ex) { Error = ex.Message; SetState(ClientConnectionState.Failed); throw; }
        finally { _gate.Release(); }
    }

    private async Task ObserveExitAsync(IClientProxyProcess proxy)
    {
        var code = await proxy.Completion;
        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_proxy, proxy)) return;
            Error = ClientProxyProcess.ExitError(code).Message;
            try { await ReleaseProxyAsync(); } catch (Exception ex) { Error += " " + ex.Message; }
            SetState(ClientConnectionState.Failed);
        }
        finally { _gate.Release(); }
    }

    private async Task ReleaseProxyAsync()
    {
        var proxy = _proxy;
        if (proxy is null) return;
        // Retain a failed-to-stop process so cleanup can be retried.
        await proxy.StopAsync();
        proxy.Output -= OnOutput;
        proxy.Dispose(); _proxy = null;
    }
    private void SetState(ClientConnectionState state) { State = state; Changed?.Invoke(this, EventArgs.Empty); }
    private void OnOutput(object? sender, string line)
    {
        foreach (Match match in Regex.Matches(line, @"https://[^\s]+"))
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && uri.IsDefaultPort
                && uri.AbsolutePath.StartsWith("/cdn-cgi/access/", StringComparison.Ordinal)
                && (string.Equals(uri.Host, Profile?.Hostname, StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".cloudflareaccess.com", StringComparison.OrdinalIgnoreCase)))
                AuthorizationUrlReceived?.Invoke(this, uri.AbsoluteUri);
        line = RedactLog(line);
        lock (_sync) { _log.Enqueue(line.Length > 1000 ? line[..1000] : line); while (_log.Count > 160) _log.Dequeue(); }
        LogReceived?.Invoke(this, line); Changed?.Invoke(this, EventArgs.Empty);
    }
    internal static string RedactLog(string line)
    {
        line = Regex.Replace(line, @"(https?://[^\s?]+)\?\S+", "$1?[redacted]", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+", "[redacted]");
        return Regex.Replace(line, @"((?:token|secret|authorization)\s*[=:]\s*)\S+", "$1[redacted]", RegexOptions.IgnoreCase);
    }
    public static void EnsurePortAvailable(int port)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), RuntimeText.T("端口需要在 1–65535 之间。", "Port must be between 1 and 65535."));
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { listener.Start(); }
        catch (SocketException ex)
        {
            throw new InvalidOperationException(ex.SocketErrorCode == SocketError.AccessDenied
                ? RuntimeText.T($"无权绑定本地端口 {port}，请使用其他端口。", $"Permission denied for local port {port}. Choose another port.")
                : RuntimeText.T($"无法绑定本地端口 {port}（可能已被占用），请使用其他端口。", $"Cannot bind local port {port} (it may be in use). Choose another port."), ex);
        }
        finally { listener.Stop(); }
    }
    public static int SuggestAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try { listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }
    public async ValueTask DisposeAsync() { _disposed = true; await StopAsync(); }
}
