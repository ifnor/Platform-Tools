using PlatformTools.App.Models;
using PlatformTools.App.Services;
using PlatformTools.Cli;

namespace PlatformTools.Tests;

public sealed class LocalServiceManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
    private string StorePath => Path.Combine(_root, "local-services.json");

    [Fact]
    public void LocalServiceDefinition_ValidatesIndependently_AndMigratesFromPublishedService()
    {
        var published = new PublishedServiceDefinition
        {
            Name = "Docs",
            Protocol = "http",
            LocalAddress = "http://127.0.0.1:8790",
            LocalServiceKind = "http",
            SharedDirectory = _root
        };
        var local = published.ToLocalServiceDefinition();
        Assert.NotNull(local);
        var normalized = local!.NormalizeAndValidate([]);
        Assert.Equal("http", normalized.Kind);
        Assert.True(normalized.IsAppOwnedProcess);
        Assert.Equal(published.Id, normalized.Id);

        Assert.Throws<ArgumentException>(() => (normalized with { ListenAddress = "http://0.0.0.0:8790" }).NormalizeAndValidate([]));
        Assert.Throws<ArgumentException>(() => normalized.NormalizeAndValidate([normalized with { Id = Guid.NewGuid() }]));
    }

    [Fact]
    public async Task LocalServiceManager_SeparatesDependencyAndServiceStates_AndRespectsOwnership()
    {
        var appProvider = new FakeProvider("http", ProcessOwnership.AppManaged);
        var sysProvider = new FakeProvider("ssh", ProcessOwnership.SystemService) { Installed = true, Running = true };
        var manager = new LocalServiceManager(new LocalServiceStore(StorePath), [appProvider, sysProvider]);

        var http = manager.Save(new LocalServiceDefinition { Name = "Web", Kind = "http", ListenAddress = "http://127.0.0.1:8791" });
        var ssh = manager.Save(new LocalServiceDefinition { Name = "OS SSH", Kind = "ssh", ListenAddress = "ssh://127.0.0.1:22" });

        var before = await manager.InspectAsync(http);
        Assert.Equal(DependencyState.NotInstalled, before.DependencyState);
        Assert.Equal(LocalServiceState.Stopped, before.ServiceState);

        var plan = await manager.PlanInstallAsync(http);
        Assert.Equal("fake-http", plan.Software);
        await manager.InstallAsync(http);
        Assert.Equal(DependencyState.Installed, http.DependencyState);
        Assert.Equal(LocalServiceState.Stopped, http.ServiceState);

        await manager.StartAsync(http);
        Assert.Equal(LocalServiceState.Running, http.ServiceState);
        Assert.Contains("started", http.Log);

        // Removing an OS-owned entry must not stop or uninstall the OS service.
        await manager.InspectAsync(ssh);
        Assert.Equal(LocalServiceState.Running, ssh.ServiceState);
        await manager.RemoveAsync(ssh);
        Assert.Equal(0, sysProvider.StopCalls);

        await manager.ShutdownAsync();
        Assert.Equal(1, appProvider.StopCalls);
        Assert.Equal(0, sysProvider.StopCalls);
    }

    [Fact]
    public void SecretStore_ProtectsAndLoadsSecrets_WithoutPlaintextOnWindows()
    {
        var store = new SecretStore(Path.Combine(_root, "secrets"));
        store.Save("ftp-main", "very-secret-password-1234");
        var loaded = store.Load("ftp-main");
        Assert.Equal("very-secret-password-1234", loaded);

        var raw = File.ReadAllBytes(Path.Combine(_root, "secrets", "ftp-main.bin"));
        if (OperatingSystem.IsWindows())
            Assert.DoesNotContain("very-secret-password-1234", System.Text.Encoding.UTF8.GetString(raw));

        store.Delete("ftp-main");
        Assert.Null(store.Load("ftp-main"));
        Assert.Throws<ArgumentException>(() => store.Save("../escape", "secret"));
    }

    [Fact]
    public async Task RcloneUpgrade_FailurePreservesExistingInstallation()
    {
        var asset = RcloneDependency.CurrentAsset();
        var dep = new RcloneDependency(_root, new HttpClient(new FailingHandler()), asset);
        Directory.CreateDirectory(dep.DirectoryPath);
        await File.WriteAllTextAsync(dep.ExecutablePath, "existing-binary");
        await Assert.ThrowsAnyAsync<Exception>(() => dep.UpgradeAsync(asset));
        Assert.True(File.Exists(dep.ExecutablePath));
        Assert.Equal("existing-binary", await File.ReadAllTextAsync(dep.ExecutablePath));
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));
    }

    [Fact]
    public async Task Cli_LocalService_CreateListStatusInstallDryRunAndRemove()
    {
        var previousData = Environment.GetEnvironmentVariable("PLATFORMTOOLS_DATA_DIR");
        Environment.SetEnvironmentVariable("PLATFORMTOOLS_DATA_DIR", _root);
        try
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var cli = new CliApplication(output, error);

            var code = await cli.RunAsync(CliOptions.Parse(["local-service", "--action", "create", "--name", "Static", "--type", "http", "--port", "8792"]), default);
            Assert.Equal(0, code);
            Assert.Contains("8792", output.ToString());

            output.GetStringBuilder().Clear();
            code = await cli.RunAsync(CliOptions.Parse(["local-service", "--action", "list"]), default);
            Assert.Equal(0, code);
            Assert.Contains("Static", output.ToString());

            output.GetStringBuilder().Clear();
            code = await cli.RunAsync(CliOptions.Parse(["local-service", "--action", "install", "--name", "Static"]), default);
            Assert.Equal(2, code);
            Assert.Contains("Dry run", error.ToString());

            code = await cli.RunAsync(CliOptions.Parse(["local-service", "--action", "remove", "--name", "Static"]), default);
            Assert.Equal(0, code);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PLATFORMTOOLS_DATA_DIR", previousData);
        }
    }

    private sealed class FakeProvider(string kind, ProcessOwnership ownership) : ILocalServiceProvider
    {
        public bool Installed { get; set; }
        public bool Running { get; set; }
        public int StopCalls { get; private set; }
        public string Kind => kind;
        public ProcessOwnership Ownership => ownership;
        public DependencyManifest? Manifest => new($"fake-{kind}", $"fake-{kind}", "1.0.0", "MIT", "Any", "x64", null, 0, "none", [], "pinned");

        public Task<LocalServiceInspection> InspectAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalServiceInspection(
                Installed ? DependencyState.Installed : DependencyState.NotInstalled,
                Running ? LocalServiceState.Running : LocalServiceState.Stopped,
                ownership,
                Running ? "running" : "stopped",
                Manifest));

        public LocalServicePlan PlanInstall(LocalServiceDefinition definition, LocalServiceInspection current) =>
            new("install", $"fake-{kind}", "1.0.0", "user", "test", []);

        public Task InstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
        {
            Installed = true;
            log?.Invoke("installed");
            return Task.CompletedTask;
        }

        public void ValidateConfiguration(LocalServiceDefinition definition) => definition.NormalizeAndValidate([]);

        public Task StartAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
        {
            Running = true;
            log?.Invoke("started");
            return Task.CompletedTask;
        }

        public Task<LocalServiceInspection> QueryStatusAsync(LocalServiceDefinition definition, CancellationToken cancellationToken = default) =>
            InspectAsync(definition, cancellationToken);

        public Task StopAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
        {
            StopCalls++;
            Running = false;
            log?.Invoke("stopped");
            return Task.CompletedTask;
        }

        public Task UninstallAsync(LocalServiceDefinition definition, Action<string>? log = null, CancellationToken cancellationToken = default)
        {
            Installed = false;
            return Task.CompletedTask;
        }
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
