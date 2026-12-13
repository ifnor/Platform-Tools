using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

internal enum ServiceHostPlatform { Windows, Debian, Unsupported }
internal enum SystemServiceAction { Install, Start, Stop }
internal sealed record SystemServiceStatus(bool Supported, bool Installed, bool Running, bool HasSocketUnit, string Detail)
{
    public bool? ConnectionsAllowed { get; init; }
    public bool? NetworkLevelAuthentication { get; init; }
    public bool ManagedByPolicy { get; init; }
    public bool? DesktopAvailable { get; init; }
    public int? Port { get; init; }
    public bool? ListenerRunning { get; init; }
}
internal sealed record SystemServiceCommand(string Executable, string[] Arguments, string Display, bool Elevated = false);
internal sealed record SystemServicePlan(SystemServiceAction Action, string Source, string Impact, SystemServiceCommand[] Commands);
internal sealed record SystemCommandResult(int ExitCode, string Output, string Error);
internal interface ISystemCommandRunner
{
    Task<SystemCommandResult> RunAsync(SystemServiceCommand command, CancellationToken cancellationToken);
}

// Service-specific providers supply detection and plans; execution/elevation ownership is shared.
internal abstract class SystemServiceProvider
{
    private static readonly SemaphoreSlim OperationGate = new(1, 1);
    protected readonly ISystemCommandRunner Runner;
    protected readonly ServiceHostPlatform Platform;
    protected SystemServiceProvider(ISystemCommandRunner runner, ServiceHostPlatform? platform = null)
    { Runner = runner; Platform = platform ?? DetectPlatform(); }
    public abstract string Protocol { get; }
    public abstract Task<SystemServiceStatus> InspectAsync(CancellationToken cancellationToken = default);
    public abstract SystemServicePlan Plan(SystemServiceAction action, SystemServiceStatus status);
    public virtual bool CanInstall(SystemServiceStatus status) => status.Supported && !status.Installed;
    public virtual bool CanStart(SystemServiceStatus status) => status.Supported && status.Installed && !status.Running;
    public virtual bool CanStop(SystemServiceStatus status) => status.Supported && status.Running;

    internal static ServiceHostPlatform DetectPlatform()
    {
        if (OperatingSystem.IsWindows()) return ServiceHostPlatform.Windows;
        if (!OperatingSystem.IsLinux() || !File.Exists("/etc/os-release")) return ServiceHostPlatform.Unsupported;
        var id = File.ReadLines("/etc/os-release").FirstOrDefault(line => line.StartsWith("ID=", StringComparison.Ordinal))?[3..].Trim('"', '\'');
        return id is "ubuntu" or "debian" ? ServiceHostPlatform.Debian : ServiceHostPlatform.Unsupported;
    }

    protected async Task<Dictionary<string, string>> ReadUnitAsync(string unit, CancellationToken cancellationToken)
    {
        var result = await Runner.RunAsync(new("/usr/bin/systemctl", ["show", unit, "--property=LoadState", "--property=ActiveState", "--no-pager"], "systemctl show " + unit), cancellationToken);
        var properties = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim().Split('=', 2))
            .Where(parts => parts.Length == 2).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);
        if (result.ExitCode != 0 && properties.GetValueOrDefault("LoadState") != "not-found")
            throw new InvalidOperationException("无法查询 systemd。WSL 需启用 systemd / Cannot query systemd; enable systemd in WSL. " + result.Error);
        if (properties.GetValueOrDefault("LoadState") is not ("loaded" or "masked" or "not-found") || !properties.ContainsKey("ActiveState"))
            throw new InvalidOperationException("systemctl 未返回有效服务状态 / Invalid systemctl response.");
        return properties;
    }

    protected static SystemServiceCommand[] AptInstall(params string[] packages) =>
    [new("/usr/bin/apt-get", ["update"], "apt-get update", true),
     new("/usr/bin/apt-get", ["install", "--yes", "--no-install-recommends", "-o", "Dpkg::Options::=--force-confold", .. packages],
         "apt-get install --yes --no-install-recommends -o Dpkg::Options::=--force-confold " + string.Join(' ', packages), true)];

    public async Task<string> ExecuteAsync(SystemServiceAction action, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        await OperationGate.WaitAsync(cancellationToken);
        try
        {
            var plan = Plan(action, await InspectAsync(cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var command in plan.Commands)
            {
                log?.Invoke(command.Display);
                // Do not interrupt an OS package transaction once started.
                var result = await Runner.RunAsync(command, CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(result.Output)) log?.Invoke(result.Output);
                if (result.ExitCode == 3010) return "安装完成，需要重启 Windows 后重新检测 / Installed; restart Windows and refresh status.";
                EnsureSuccess(result);
            }
            var after = await InspectAsync();
            if (!ReachedExpectedState(action, after))
                throw new InvalidOperationException("命令已结束，但服务状态未达到预期；请检查系统日志 / The resulting service state does not match the requested operation. Check OS logs.");
            return after.Detail;
        }
        finally { OperationGate.Release(); }
    }

    protected virtual bool ReachedExpectedState(SystemServiceAction action, SystemServiceStatus status) => action switch
    { SystemServiceAction.Install => status.Installed, SystemServiceAction.Start => status.Running, _ => !status.Running };

    protected static SystemServiceCommand PowerShell(string script, bool elevated)
    {
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var wrapped = "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); try { " + script + " } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        return new(executable, ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped))], script, elevated);
    }
    protected static void EnsureSuccess(SystemCommandResult result)
    { if (result.ExitCode != 0) throw new InvalidOperationException($"系统操作失败 / System operation failed ({result.ExitCode}). " + result.Error); }
}
