using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

internal sealed class LocalServiceEntry(LocalServiceDefinition definition, ProcessOwnership ownership)
{
    public LocalServiceDefinition Definition { get; internal set; } = definition;
    public ProcessOwnership Ownership { get; } = ownership;
    public DependencyState DependencyState { get; internal set; } = DependencyState.NotInstalled;
    public LocalServiceState ServiceState { get; internal set; } = LocalServiceState.Stopped;
    public string Detail { get; internal set; } = "";
    public string Log { get; internal set; } = "";
    internal SemaphoreSlim Gate { get; } = new(1, 1);
}

internal sealed class LocalServiceManager : IAsyncDisposable
{
    private readonly LocalServiceStore _store;
    private readonly Dictionary<string, ILocalServiceProvider> _providers;
    public List<LocalServiceEntry> Items { get; } = [];
    public string? LoadError { get; }

    public LocalServiceManager(LocalServiceStore store, IEnumerable<ILocalServiceProvider> providers)
    {
        _store = store;
        _providers = providers.ToDictionary(p => p.Kind, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var definition in store.Load())
            {
                var ownership = _providers.TryGetValue(definition.Kind, out var provider)
                    ? provider.Ownership
                    : (definition.IsAppOwnedProcess ? ProcessOwnership.AppManaged : ProcessOwnership.SystemService);
                Items.Add(new LocalServiceEntry(definition, ownership));
            }
        }
        catch (Exception ex)
        {
            LoadError = "无法读取 config/local-services.json，已保留原文件：" + ex.Message;
        }
    }

    public static LocalServiceManager CreateDefault(string? configDirectory = null, bool interactiveElevation = false)
    {
        var dir = configDirectory ?? AppPaths.Current.ConfigDirectory;
        var store = new LocalServiceStore(Path.Combine(dir, "local-services.json"));
        var runner = new SystemCommandRunner(interactiveElevation);
        return new LocalServiceManager(store,
        [
            new HttpLocalServiceProvider("http"),
            new HttpLocalServiceProvider("https"),
            new FtpLocalServiceProvider(new RcloneDependency(dir)),
            new SystemLocalServiceProvider(new SystemSshService(runner)),
            new SystemLocalServiceProvider(new SystemRdpService(runner))
        ]);
    }

    public LocalServiceEntry Find(string idOrName)
    {
        if (Guid.TryParse(idOrName, out var id))
            return Items.FirstOrDefault(x => x.Definition.Id == id)
                ?? throw new KeyNotFoundException($"Local service not found: {idOrName}");
        var matches = Items.Where(x => string.Equals(x.Definition.Name, idOrName, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            0 => throw new KeyNotFoundException($"Local service not found: {idOrName}"),
            1 => matches[0],
            _ => throw new InvalidOperationException($"Multiple local services match '{idOrName}'. Use the service ID.")
        };
    }

    public LocalServiceEntry Save(LocalServiceDefinition definition)
    {
        if (LoadError is not null) throw new InvalidOperationException(LoadError);
        var provider = GetProvider(definition.Kind);
        var existing = Items.FirstOrDefault(x => x.Definition.Id == definition.Id);
        if (existing is not null && existing.Ownership == ProcessOwnership.AppManaged && existing.ServiceState == LocalServiceState.Running)
            throw new InvalidOperationException("请先停止本地服务再修改配置 / Stop the local service before editing.");
        definition = definition.NormalizeAndValidate(Items.Select(x => x.Definition));
        provider.ValidateConfiguration(definition);
        _store.Save(Items.Where(x => x != existing).Select(x => x.Definition).Append(definition));
        if (existing is null)
        {
            existing = new LocalServiceEntry(definition, provider.Ownership);
            Items.Add(existing);
        }
        else
        {
            existing.Definition = definition;
        }
        return existing;
    }

    public async Task<LocalServiceInspection> InspectAsync(LocalServiceEntry entry, CancellationToken cancellationToken = default)
    {
        var provider = GetProvider(entry.Definition.Kind);
        var result = await provider.InspectAsync(entry.Definition, cancellationToken);
        entry.DependencyState = result.DependencyState;
        entry.ServiceState = result.ServiceState;
        entry.Detail = result.Detail;
        return result;
    }

    public async Task<LocalServicePlan> PlanInstallAsync(LocalServiceEntry entry, CancellationToken cancellationToken = default)
    {
        var provider = GetProvider(entry.Definition.Kind);
        var current = await InspectAsync(entry, cancellationToken);
        return provider.PlanInstall(entry.Definition, current);
    }

    public async Task InstallAsync(LocalServiceEntry entry, CancellationToken cancellationToken = default)
    {
        var provider = GetProvider(entry.Definition.Kind);
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            entry.DependencyState = DependencyState.Installing;
            await provider.InstallAsync(entry.Definition, line => AppendLog(entry, line), cancellationToken);
            var after = await provider.InspectAsync(entry.Definition, cancellationToken);
            entry.DependencyState = after.DependencyState;
            entry.ServiceState = after.ServiceState;
            entry.Detail = after.Detail;
        }
        catch (Exception ex)
        {
            entry.DependencyState = DependencyState.Failed;
            entry.Detail = ex.Message;
            AppendLog(entry, ex.Message);
            throw;
        }
        finally { entry.Gate.Release(); }
    }

    public async Task StartAsync(LocalServiceEntry entry, CancellationToken cancellationToken = default)
    {
        var provider = GetProvider(entry.Definition.Kind);
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            entry.ServiceState = LocalServiceState.Starting;
            await provider.StartAsync(entry.Definition, line => AppendLog(entry, line), cancellationToken);
            var after = await provider.QueryStatusAsync(entry.Definition, cancellationToken);
            entry.DependencyState = after.DependencyState;
            entry.ServiceState = after.ServiceState;
            entry.Detail = after.Detail;
        }
        catch (Exception ex)
        {
            entry.ServiceState = LocalServiceState.Failed;
            entry.Detail = ex.Message;
            AppendLog(entry, ex.Message);
            throw;
        }
        finally { entry.Gate.Release(); }
    }

    public async Task StopAsync(LocalServiceEntry entry, CancellationToken cancellationToken = default)
    {
        var provider = GetProvider(entry.Definition.Kind);
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            entry.ServiceState = LocalServiceState.Stopping;
            await provider.StopAsync(entry.Definition, line => AppendLog(entry, line), cancellationToken);
            var after = await provider.QueryStatusAsync(entry.Definition, cancellationToken);
            entry.DependencyState = after.DependencyState;
            entry.ServiceState = after.ServiceState;
            entry.Detail = after.Detail;
        }
        catch (Exception ex)
        {
            entry.ServiceState = LocalServiceState.Failed;
            entry.Detail = ex.Message;
            AppendLog(entry, ex.Message);
            throw;
        }
        finally { entry.Gate.Release(); }
    }

    public async Task RemoveAsync(LocalServiceEntry entry, CancellationToken cancellationToken = default)
    {
        if (LoadError is not null) throw new InvalidOperationException(LoadError);
        // Only app-managed processes are stopped when removing an entry; OS services stay untouched.
        if (entry.Ownership == ProcessOwnership.AppManaged)
            await StopAsync(entry, cancellationToken);
        _store.Save(Items.Where(x => x != entry).Select(x => x.Definition));
        Items.Remove(entry);
    }

    public async Task UninstallAsync(LocalServiceEntry entry, CancellationToken cancellationToken = default)
    {
        var provider = GetProvider(entry.Definition.Kind);
        await entry.Gate.WaitAsync(cancellationToken);
        try
        {
            await provider.UninstallAsync(entry.Definition, line => AppendLog(entry, line), cancellationToken);
            var after = await provider.InspectAsync(entry.Definition, cancellationToken);
            entry.DependencyState = after.DependencyState;
            entry.ServiceState = after.ServiceState;
            entry.Detail = after.Detail;
        }
        finally { entry.Gate.Release(); }
    }

    public async Task ShutdownAsync()
    {
        foreach (var entry in Items.Where(x => x.Ownership == ProcessOwnership.AppManaged && x.ServiceState == LocalServiceState.Running).ToArray())
        {
            try { await StopAsync(entry); } catch { }
        }
        foreach (var disposable in _providers.Values.OfType<IAsyncDisposable>())
            await disposable.DisposeAsync();
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    private ILocalServiceProvider GetProvider(string kind) =>
        _providers.TryGetValue(kind, out var provider)
            ? provider
            : throw new NotSupportedException($"No local service provider registered for '{kind}'.");

    private static void AppendLog(LocalServiceEntry entry, string line)
    {
        entry.Log += line + Environment.NewLine;
        if (entry.Log.Length > 64000) entry.Log = entry.Log[^64000..];
    }
}
