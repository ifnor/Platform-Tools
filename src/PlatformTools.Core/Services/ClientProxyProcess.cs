using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

internal interface IClientProxyProcess : IDisposable
{
    event EventHandler<string>? Output;
    Task<int> Completion { get; }
    void Start(ShareProfile profile, int port);
    Task WaitUntilReadyAsync(CancellationToken cancellationToken);
    Task StopAsync();
}

internal sealed class ClientProxyProcess : IClientProxyProcess
{
    private Process? _process;
    private int _port;
    private readonly TaskCompletionSource<int> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public event EventHandler<string>? Output;
    public Task<int> Completion => _completion.Task;

    internal static ProcessStartInfo CreateStartInfo(ShareProfile profile, int port)
    {
        var executable = CloudflaredExecutable.Path;
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        AppPaths.Current.ConfigureCloudflared(info);
        foreach (var arg in new[] { "access", ServiceProtocols.Find(profile.Protocol)!.AccessCommand, "--hostname", profile.Hostname,
                     "--url", ConnectionInstructions.Endpoint(port) }) info.ArgumentList.Add(arg);
        return info;
    }

    public void Start(ShareProfile profile, int port)
    {
        var info = CreateStartInfo(profile, port);
        if (!File.Exists(info.FileName)) throw new FileNotFoundException(RuntimeText.T("未找到 cloudflared，请在设置中下载。", "cloudflared is missing. Download it in Settings."), info.FileName);
        _port = port;
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += OnOutput;
        process.ErrorDataReceived += OnOutput;
        process.Exited += (_, _) => _completion.TrySetResult(process.ExitCode);
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Could not start cloudflared.");
            _process = process;
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
        }
        catch { if (_process is null) process.Dispose(); throw; }
    }

    public async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        var process = _process ?? throw new InvalidOperationException("Proxy not started.");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited) throw ExitError(process.ExitCode);
            if (await ListenerOwnership.IsOwnedAsync(process.Id, _port, cancellationToken))
            {
                if (process.HasExited) throw ExitError(process.ExitCode);
                return;
            }
            await Task.Delay(100, cancellationToken);
        }
    }

    internal static Exception ExitError(int code) => new InvalidOperationException(RuntimeText.T(
        $"代理进程已退出（{code}），请查看运行日志。", $"Proxy exited ({code}). Check the runtime log."));
    private void OnOutput(object sender, DataReceivedEventArgs e)
    { if (!string.IsNullOrWhiteSpace(e.Data)) Output?.Invoke(this, e.Data); }

    public async Task StopAsync()
    {
        var process = _process;
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
    public void Dispose() { _process?.Dispose(); _process = null; }
}
