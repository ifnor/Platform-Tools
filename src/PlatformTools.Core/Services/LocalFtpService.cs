using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

internal sealed class LocalFtpService : IAsyncDisposable
{
    private Process? _process;
    private Task? _drain;
    private string _error = "";
    public Task Completion { get; private set; } = Task.CompletedTask;

    public async Task StartAsync(LocalFtpOptions options, string password, RcloneDependency dependency, CancellationToken ct = default)
    {
        if (_process is not null) throw new InvalidOperationException("FTP already started.");
        options = options.Validate();
        LocalFtpOptions.ValidateOptionalPassword(password);
        SharedFileAccess.ValidateRoot(options.Root);
        if (LocalFtpOptions.ContainsPath(options.Root, dependency.DirectoryPath)) throw new ArgumentException("FTP 目录不能包含依赖/配置目录 / FTP root must not contain the dependency directory.");
        if (!await dependency.IsInstalledAsync(ct)) throw new InvalidOperationException("请先安装 FTP 依赖 / Install the FTP dependency first.");
        // Fast preflight only; ownership is verified after launch to handle port races.
        foreach (var port in Enumerable.Range(options.PassiveStart, options.PassiveEnd - options.PassiveStart + 1).Prepend(options.Port))
        {
            var probe = new TcpListener(IPAddress.Loopback, port); probe.Server.ExclusiveAddressUse = true;
            try { probe.Start(); } finally { probe.Stop(); }
        }
        var info = BuildStartInfo(options, password, dependency.ExecutablePath);
        var process = new Process { StartInfo = info };
        try
        {
            ct.ThrowIfCancellationRequested();
            process.Start(); _process = process;
            // Do not retain the credential in ProcessStartInfo after CreateProcess/exec.
            info.Environment.Remove("RCLONE_PASS");
            _drain = Task.WhenAll(DrainAsync(process.StandardError, password), DrainAsync(process.StandardOutput, password));
            Completion = process.WaitForExitAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (!process.HasExited)
            {
                if (await ListenerOwnership.IsOwnedAsync(process.Id, options.Port, timeout.Token)) return;
                await Task.Delay(100, timeout.Token);
            }
            await _drain;
            throw new IOException("FTP 启动失败 / FTP startup failed. " + _error);
        }
        catch { if (_process is not null) await DisposeAsync(); else process.Dispose(); throw; }
    }

    internal static ProcessStartInfo BuildStartInfo(LocalFtpOptions options, string password, string executable)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        // Ignore inherited rclone remotes, auth proxies, RC servers and credential-bearing settings.
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("CLOUDFLARE_", StringComparison.OrdinalIgnoreCase) || k == "PLATFORMTOOLS_FTP_PASSWORD").ToArray()) info.Environment.Remove(key);
        if (!options.IsAnonymous)
        {
            info.Environment["RCLONE_USER"] = options.User;
            if (!string.IsNullOrEmpty(password)) info.Environment["RCLONE_PASS"] = password;
        }
        foreach (var argument in new[] { "serve", "ftp", ":local:" + options.Root, "--config", OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
            // Pinned goftp dependency treats the upper bound as exclusive. Our API is inclusive.
            "--addr", "127.0.0.1:" + options.Port, "--public-ip", "127.0.0.1", "--passive-port", $"{options.PassiveStart}-{options.PassiveEnd + 1}",
            "--read-only=" + (!options.Writable).ToString().ToLowerInvariant(), "--copy-links=false", "--links=false", "--skip-links", "--vfs-cache-mode=off", "--buffer-size=1M", "--log-level=ERROR" }) info.ArgumentList.Add(argument);
        return info;
    }

    private async Task DrainAsync(StreamReader reader, string password)
    {
        var buffer = new char[2048]; int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            // Keep startup diagnostics bounded and never expose a supplied credential.
            var next = _error + new string(buffer, 0, read);
            if (!string.IsNullOrEmpty(password)) next = next.Replace(password, "[redacted]", StringComparison.Ordinal);
            _error = next.Length > 4000 ? next[^4000..] : next;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_process is not { } process) return;
        try
        {
            if (!process.HasExited) { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
            await process.WaitForExitAsync();
            if (_drain is not null) await _drain;
        }
        finally { process.Dispose(); _process = null; _drain = null; }
    }
}
