using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

internal enum DependencyState { NotInstalled, Installing, Installed, Failed }
internal enum LocalServiceState { Stopped, Starting, Running, Stopping, Failed }
internal enum ProcessOwnership { AppManaged, SystemService }

internal sealed record DependencyManifest(
    string Id,
    string Software,
    string Version,
    string License,
    string Os,
    string Architecture,
    Uri? OfficialSource,
    long SizeBytes,
    string Sha256OrSignature,
    string[] LaunchArguments,
    string UpgradePolicy);

internal sealed record LocalServicePlan(
    string Action,
    string Software,
    string Version,
    string Permissions,
    string SystemChanges,
    SystemServiceCommand[] Commands);

internal sealed record LocalServiceInspection(
    DependencyState DependencyState,
    LocalServiceState ServiceState,
    ProcessOwnership Ownership,
    string Detail,
    DependencyManifest? Manifest = null);

internal interface ILocalServiceProvider
{
    string Kind { get; }
    ProcessOwnership Ownership { get; }
    DependencyManifest? Manifest { get; }
    Task<LocalServiceInspection> InspectAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default);
    LocalServicePlan PlanInstall(LocalServiceDefinition definition, LocalServiceInspection current);
    Task InstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default);
    void ValidateConfiguration(LocalServiceDefinition definition);
    Task StartAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default);
    Task<LocalServiceInspection> QueryStatusAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default);
    Task StopAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default);
    Task UninstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default);
}

internal sealed class HttpLocalServiceProvider(string kind) : ILocalServiceProvider, IAsyncDisposable
{
    private readonly Dictionary<Guid, LocalHttpService> _running = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Kind { get; } = kind;
    public ProcessOwnership Ownership => ProcessOwnership.AppManaged;
    public DependencyManifest Manifest { get; } = new(
        "kestrel-builtin",
        "ASP.NET Core Kestrel",
        Environment.Version.ToString(),
        "MIT",
        RuntimeInformation.OSDescription,
        RuntimeInformation.ProcessArchitecture.ToString(),
        null,
        0,
        "bundled",
        ["--loopback-only"],
        "Bundled with application runtime");

    public async Task<LocalServiceInspection> InspectAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var running = _running.TryGetValue(definition.Id, out var svc) && svc.IsRunning;
            return new LocalServiceInspection(
                DependencyState.Installed,
                running ? LocalServiceState.Running : LocalServiceState.Stopped,
                Ownership,
                running ? $"Running on {definition.ListenAddress}" : "Stopped",
                Manifest);
        }
        finally { _gate.Release(); }
    }

    public LocalServicePlan PlanInstall(LocalServiceDefinition definition, LocalServiceInspection current) =>
        new("install", Manifest.Software, Manifest.Version, "Standard user", "No OS changes required (built-in runtime).", []);

    public Task InstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        log?.Invoke("Built-in HTTP/HTTPS host is already available.");
        return Task.CompletedTask;
    }

    public void ValidateConfiguration(LocalServiceDefinition definition) => definition.NormalizeAndValidate([]);

    public async Task StartAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        ValidateConfiguration(definition);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_running.TryGetValue(definition.Id, out var existing) && existing.IsRunning) return;
            var service = new LocalHttpService();
            await service.StartAsync(definition.ToHttpServiceDefinition(), cancellationToken);
            _running[definition.Id] = service;
            log?.Invoke("Local HTTP/S service ready: " + definition.ListenAddress);
        }
        finally { _gate.Release(); }
    }

    public Task<LocalServiceInspection> QueryStatusAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default) =>
        InspectAsync(definition, cancellationToken);

    public async Task StopAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_running.Remove(definition.Id, out var service))
            {
                await service.DisposeAsync();
                log?.Invoke("Local HTTP/S service stopped.");
            }
        }
        finally { _gate.Release(); }
    }

    public Task UninstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default) =>
        StopAsync(definition, log, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var service in _running.Values) await service.DisposeAsync();
            _running.Clear();
        }
        finally { _gate.Release(); }
    }
}

internal sealed class FtpLocalServiceProvider(RcloneDependency? dependency = null, Func<LocalServiceDefinition, string>? passwordSource = null)
    : ILocalServiceProvider, IAsyncDisposable
{
    private readonly RcloneDependency _dependency = dependency ?? new RcloneDependency();
    private readonly Func<LocalServiceDefinition, string> _passwordSource = passwordSource
        ?? (_ => Environment.GetEnvironmentVariable("PLATFORMTOOLS_FTP_PASSWORD") ?? "");
    private readonly Dictionary<Guid, LocalFtpService> _running = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Kind => "ftp";
    public ProcessOwnership Ownership => ProcessOwnership.AppManaged;
    public DependencyManifest Manifest { get; } = BuildManifest((dependency ?? new RcloneDependency()).Asset);

    private static DependencyManifest BuildManifest(RcloneAsset asset) => new(
        "rclone",
        "rclone",
        RcloneDependency.Version,
        "MIT",
        OperatingSystem.IsWindows() ? "Windows" : "Linux",
        RuntimeInformation.ProcessArchitecture.ToString(),
        asset.Url,
        asset.Size,
        asset.Sha256,
        ["serve", "ftp", "--addr", "127.0.0.1:<port>"],
        "Pinned version with SHA256 verification and GitHub mirror fallback");

    public async Task<LocalServiceInspection> InspectAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default)
    {
        var installed = await _dependency.IsInstalledAsync(cancellationToken);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var running = _running.TryGetValue(definition.Id, out var svc) && !svc.Completion.IsCompleted;
            return new LocalServiceInspection(
                installed ? DependencyState.Installed : DependencyState.NotInstalled,
                running ? LocalServiceState.Running : LocalServiceState.Stopped,
                Ownership,
                installed ? (running ? $"FTP running on {definition.ListenAddress}" : "rclone installed; FTP stopped") : "rclone not installed",
                Manifest);
        }
        finally { _gate.Release(); }
    }

    public LocalServicePlan PlanInstall(LocalServiceDefinition definition, LocalServiceInspection current) => new(
        "install",
        Manifest.Software,
        Manifest.Version,
        "Standard user (app config directory)",
        $"Download and verify rclone {Manifest.Version} ({Manifest.AssetDescription()}) into {_dependency.DirectoryPath}.",
        []);

    public async Task InstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        var progress = log is null ? null : new Progress<string>(log);
        await _dependency.InstallAsync(cancellationToken, progress);
        log?.Invoke($"rclone {RcloneDependency.Version} installed.");
    }

    public void ValidateConfiguration(LocalServiceDefinition definition) => definition.NormalizeAndValidate([]);

    public async Task StartAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        ValidateConfiguration(definition);
        var password = _passwordSource(definition);
        LocalFtpOptions.ValidatePassword(password);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_running.TryGetValue(definition.Id, out var existing) && !existing.Completion.IsCompleted) return;
            var service = new LocalFtpService();
            await service.StartAsync(definition.FtpOptions!, password, _dependency, cancellationToken);
            _running[definition.Id] = service;
            log?.Invoke("Local FTP service ready: " + definition.ListenAddress);
        }
        finally { _gate.Release(); }
    }

    public Task<LocalServiceInspection> QueryStatusAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default) =>
        InspectAsync(definition, cancellationToken);

    public async Task StopAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_running.Remove(definition.Id, out var service))
            {
                await service.DisposeAsync();
                log?.Invoke("Local FTP service stopped.");
            }
        }
        finally { _gate.Release(); }
    }

    public async Task UninstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
    {
        await StopAsync(definition, log, cancellationToken);
        await _dependency.UninstallAsync(cancellationToken);
        log?.Invoke("rclone dependency removed.");
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var service in _running.Values) await service.DisposeAsync();
            _running.Clear();
        }
        finally { _gate.Release(); }
    }
}

internal static class DependencyManifestExtensions
{
    internal static string AssetDescription(this DependencyManifest manifest) => $"{manifest.Os}/{manifest.Architecture}";
}

internal sealed class SystemLocalServiceProvider(SystemServiceProvider inner) : ILocalServiceProvider
{
    public string Kind => inner.Protocol;
    public ProcessOwnership Ownership => ProcessOwnership.SystemService;
    public DependencyManifest? Manifest => null;

    public async Task<LocalServiceInspection> InspectAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default)
    {
        var status = await inner.InspectAsync(cancellationToken);
        return new LocalServiceInspection(
            status.Installed ? DependencyState.Installed : DependencyState.NotInstalled,
            status.Running ? LocalServiceState.Running : LocalServiceState.Stopped,
            Ownership,
            status.Detail);
    }

    public LocalServicePlan PlanInstall(LocalServiceDefinition definition, LocalServiceInspection current)
    {
        var plan = inner.Plan(SystemServiceAction.Install, new SystemServiceStatus(true, current.DependencyState == DependencyState.Installed, current.ServiceState == LocalServiceState.Running, false, current.Detail));
        return new LocalServicePlan("install", Kind.ToUpperInvariant(), "OS package", "Administrator / root", plan.Impact, plan.Commands);
    }

    public Task InstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default) =>
        inner.ExecuteAsync(SystemServiceAction.Install, log, cancellationToken);

    public void ValidateConfiguration(LocalServiceDefinition definition) => definition.NormalizeAndValidate([]);

    public Task StartAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default) =>
        inner.ExecuteAsync(SystemServiceAction.Start, log, cancellationToken);

    public Task<LocalServiceInspection> QueryStatusAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default) =>
        InspectAsync(definition, cancellationToken);

    public Task StopAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default) =>
        inner.ExecuteAsync(SystemServiceAction.Stop, log, cancellationToken);

    public Task UninstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("OS system services are not uninstalled by Platform Tools.");
}
