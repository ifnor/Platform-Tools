using System.Text.Json;
using PlatformTools.App.Models;
using PlatformTools.App.Services;
using PlatformTools.Cli;

namespace PlatformTools.Tests;

public sealed class CliTests
{
    private sealed class ReadOnlyRdpRunner : ISystemCommandRunner
    {
        public Task<SystemCommandResult> RunAsync(SystemServiceCommand command, CancellationToken cancellationToken)
        {
            Assert.False(command.Elevated);
            return Task.FromResult(new SystemCommandResult(0, "LoadState=not-found\nActiveState=inactive\n", ""));
        }
    }

    [Fact]
    public async Task RdpInstallRoutesToRdpProviderAndDoesNotExecuteWithoutApply()
    {
        var output = new StringWriter();
        var app = new CliApplication(output, new StringWriter(), systemServiceFactory: type =>
        {
            Assert.Equal("rdp", type);
            return new SystemRdpService(new ReadOnlyRdpRunner(), ServiceHostPlatform.Debian, () => false);
        });
        Assert.Equal(0, await app.RunAsync(CliOptions.Parse(["service", "--type", "rdp", "--action", "install"]), default));
        Assert.Contains("xorgxrdp", output.ToString());
        Assert.DoesNotContain("openssh-server", output.ToString());
    }

    private sealed class ReadOnlySshRunner : ISystemCommandRunner
    {
        public int Reads { get; private set; }
        public Task<SystemCommandResult> RunAsync(SystemServiceCommand command, CancellationToken cancellationToken)
        {
            Assert.False(command.Elevated);
            Reads++;
            return Task.FromResult(new SystemCommandResult(0, "{\"Installed\":false,\"Running\":false,\"State\":\"Missing\"}", ""));
        }
    }

    [Fact]
    public async Task ServiceInstallWithoutApplyOnlyPrintsAReadablePlan()
    {
        var runner = new ReadOnlySshRunner();
        var output = new StringWriter();
        var app = new CliApplication(output, new StringWriter(), systemServiceFactory: _ => new SystemSshService(runner, ServiceHostPlatform.Windows));
        Assert.Equal(0, await app.RunAsync(CliOptions.Parse(["service", "--action", "install"]), default));
        Assert.Equal(1, runner.Reads);
        using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal("install", json.RootElement.GetProperty("Action").GetString());
        Assert.Contains("Add-WindowsCapability", output.ToString());
        Assert.DoesNotContain("EncodedCommand", output.ToString());
    }

    [Theory]
    [InlineData("service --action status --apply")]
    [InlineData("service --type ftp")]
    [InlineData("service --action restart")]
    public async Task InvalidSystemServiceOptionsFailBeforeAnyProcessStarts(string arguments)
    {
        var app = new CliApplication(new StringWriter(), new StringWriter(), systemServiceFactory: _ => throw new Exception("Must not inspect or mutate"));
        await Assert.ThrowsAsync<CliUsageException>(() => app.RunAsync(CliOptions.Parse(arguments.Split(' ')), default));
    }

    [Fact]
    public async Task ServeStartsARealLocalListener_AndCancellationReleasesIt()
    {
        var port = ClientConnectionService.SuggestAvailablePort();
        var output = new ReadyWriter("Local service ready:");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = new CliApplication(output, new StringWriter()).RunAsync(CliOptions.Parse(["serve", "--port", port.ToString()]), stop.Token);
        try
        {
            await output.Ready.Task.WaitAsync(stop.Token);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var response = await client.GetAsync($"http://127.0.0.1:{port}/", stop.Token);
            Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        listener.Start();
    }

    [Theory]
    [InlineData("serve --protocol ssh")]
    [InlineData("serve --protocol https")]
    [InlineData("serve --cert cert.pem")]
    [InlineData("serve --port 0")]
    public void ServeRejectsUnsupportedOrIncompleteConfigurations(string command) =>
        Assert.Throws<CliUsageException>(() => CliOptions.Parse(command.Split(' ')).LocalService());

    [Fact]
    public async Task ServeCheckValidatesWithoutStartingAListener()
    {
        var output = new StringWriter();
        Assert.Equal(0, await new CliApplication(output, new StringWriter()).RunAsync(CliOptions.Parse(["serve", "--port", "12345", "--check"]), default));
        Assert.Equal("http", JsonDocument.Parse(output.ToString()).RootElement.GetProperty("LocalServiceKind").GetString());
    }

    [Theory]
    [InlineData("--wat")]
    [InlineData("connect --quick")]
    [InlineData("publish --url")]
    [InlineData("publish --quick=false")]
    [InlineData("publish --url=8080 --url=9090")]
    [InlineData("publish extra")]
    [InlineData("--lang=invalid")]
    public void RejectsMalformedArguments(string text) => Assert.Throws<CliUsageException>(() => CliOptions.Parse(text.Split(' ')));

    [Theory]
    [InlineData("publish --url=ssh://localhost:22")]
    [InlineData("publish --url=8080 --quick --hostname=web.example.com --tunnel=web")]
    [InlineData("publish --url=8080 --protected --emails=a@example.com")]
    [InlineData("publish --url=8080 --preset=postgresql")]
    [InlineData("publish --url=8080 --port=0")]
    [InlineData("publish --url=8080 --hostname=web.example.com")]
    [InlineData("publish --url=8080 --hostname=web.example.com --tunnel=web --emails=a@example.com")]
    public void RejectsInconsistentPublishingOptions(string text) => Assert.Throws<CliUsageException>(() => CliOptions.Parse(text.Split(' ')).Publication());

    [Fact]
    public void DatabasePublishingPreservesPresetAndIndependentClientPort()
    {
        var service = CliOptions.Parse(["--lang", "zh", "publish", "--url", "tcp://localhost:5432", "--hostname", "db.example.com", "--tunnel", "database", "--preset", "postgresql"]).Publication();
        Assert.Equal("tcp://localhost:5432", service.LocalAddress);
        Assert.Equal(15432, service.SuggestedPort);
        Assert.Equal("postgresql", service.ClientPreset);
        Assert.False(service.IsQuick);
    }

    [Fact]
    public void WebShareUsesPublicHttpsSchemeInsteadOfOriginHttp()
    {
        var profile = CliApplication.CreateProfile(new PublishedServiceDefinition { Name = "Web", Protocol = "http" }, "https://web.example.com");
        Assert.Equal("https", ShareProfile.Parse(profile.ToShareCode()).Protocol);
    }

    [Fact]
    public async Task CheckDoesNotStartPublishingOrExportAFile()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ptlink");
        var output = new StringWriter();
        var app = new CliApplication(output, new StringWriter(), () => throw new Exception("Must not start"));
        Assert.Equal(0, await app.RunAsync(CliOptions.Parse(["publish", "--url", "8080", "--export", path, "--check"]), default));
        Assert.False(File.Exists(path));
        Assert.True(JsonDocument.Parse(output.ToString()).RootElement.GetProperty("IsQuick").GetBoolean());
    }

    [Fact]
    public async Task ExportCanBeReadWhilePublishingAndCancellationDisposesRuntime()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ptlink");
        var runtime = new FakePublish();
        var output = new ReadyWriter("Share code:");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var running = new CliApplication(output, new StringWriter(), () => runtime).RunAsync(CliOptions.Parse(["publish", "--url", "8080", "--export", path]), stop.Token);
            await output.Ready.Task.WaitAsync(stop.Token);
            Assert.Equal("https", ShareProfile.ParseBytes(await File.ReadAllBytesAsync(path)).Protocol);
            Assert.False(running.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            Assert.True(runtime.Disposed);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ExistingExportIsNotOverwrittenAndCloudIsNotTouched()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "keep this file");
            var app = new CliApplication(new StringWriter(), new StringWriter(), () => throw new Exception("Must not start"));
            await Assert.ThrowsAsync<IOException>(() => app.RunAsync(CliOptions.Parse(["publish", "--url", "8080", "--export", path]), default));
            Assert.Equal("keep this file", await File.ReadAllTextAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FailedPublishingRemovesReservedExportAndDisposesRuntime()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ptlink");
        var runtime = new FakePublish { FailStart = true };
        var app = new CliApplication(new StringWriter(), new StringWriter(), () => runtime);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunAsync(CliOptions.Parse(["publish", "--url", "8080", "--export", path]), default));
        Assert.False(File.Exists(path));
        Assert.True(runtime.Disposed);
    }

    [Fact]
    public async Task UnexpectedPublisherExitFailsCommand()
    {
        var runtime = new FakePublish();
        var output = new ReadyWriter("Share code:");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var running = new CliApplication(output, new StringWriter(), () => runtime).RunAsync(CliOptions.Parse(["publish", "--url", "8080"]), stop.Token);
        await output.Ready.Task.WaitAsync(stop.Token);
        runtime.Exit(23);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        Assert.Contains("23", error.Message);
        Assert.True(runtime.Disposed);
    }

    [Fact]
    public async Task WebConnectionPrintsUrlWithoutStartingBrowserOrProxy()
    {
        var output = new StringWriter();
        var profile = new ShareProfile(1, "Web", "https", "https://web.example.com", 8443, false);
        var app = new CliApplication(output, new StringWriter(), connectFactory: () => throw new Exception("Must not start"));
        Assert.Equal(0, await app.RunAsync(CliOptions.Parse(["connect", "--code", profile.ToShareCode()]), default));
        Assert.Equal(profile.Hostname + Environment.NewLine, output.ToString());
    }

    [Fact]
    public async Task ClientCancellationStopsOwnedProxy()
    {
        var proxy = new FakeProxy();
        var output = new ReadyWriter("Local proxy ready:");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var app = new CliApplication(output, new StringWriter(), connectFactory: () => new ClientConnectionService(() => proxy, TimeSpan.FromSeconds(2)));
        var profile = new ShareProfile(1, "SSH", "ssh", "ssh.example.com", ClientConnectionService.SuggestAvailablePort(), false);
        var running = app.RunAsync(CliOptions.Parse(["connect", "--code", profile.ToShareCode(), "--user", "alice"]), stop.Token);
        await output.Ready.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.True(proxy.Stopped);
        Assert.Contains("HostKeyAlias=pt-", output.ToString());
    }

    [Fact]
    public async Task AuthenticationUrlIsOptInAndNormalLogsStayRedacted()
    {
        var proxy = new FakeProxy();
        await using var connection = new ClientConnectionService(() => proxy, TimeSpan.FromSeconds(2));
        var urls = new List<string>();
        connection.AuthorizationUrlReceived += (_, url) => urls.Add(url);
        await connection.ConnectAsync(new ShareProfile(1, "SSH", "ssh", "ssh.example.com", 2222, true), ClientConnectionService.SuggestAvailablePort());
        proxy.Emit("https://team.cloudflareaccess.com/cdn-cgi/access/cli?token=private-value");
        proxy.Emit("https://attacker.example/cdn-cgi/access/cli?token=private-value");
        proxy.Emit("https://user:password@ssh.example.com/cdn-cgi/access/cli?token=private-value");
        Assert.Single(urls);
        Assert.Contains("private-value", urls[0]);
        Assert.DoesNotContain("private-value", connection.Log);
    }

    [Fact]
    public async Task ImportRequiresExactlyOneSourceAndLimitsFileSize()
    {
        await Assert.ThrowsAsync<CliUsageException>(() => CliApplication.ReadProfileAsync(CliOptions.Parse(["inspect"])));
        await Assert.ThrowsAsync<CliUsageException>(() => CliApplication.ReadProfileAsync(CliOptions.Parse(["inspect", "--file", "a", "--code", "b"])));
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, new string('a', ShareProfile.MaxInputLength + 1));
            await Assert.ThrowsAsync<FormatException>(() => CliApplication.ReadProfileAsync(CliOptions.Parse(["inspect", "--file", path])));
        }
        finally { File.Delete(path); }
    }

    private sealed class ReadyWriter(string prefix) : StringWriter
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value) { base.WriteLine(value); if (value?.StartsWith(prefix, StringComparison.Ordinal) == true) Ready.TrySetResult(); }
    }

    private sealed class FakePublish : IPublishedServiceRuntime
    {
        public Task StartLocalAsync(PublishedServiceDefinition definition, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopTunnelAsync() => Task.CompletedTask;
        public bool Disposed { get; private set; }
        public bool FailStart { get; init; }
        public event EventHandler<string>? LogReceived;
        public event EventHandler<int>? Exited;
        public Task<string> StartAsync(PublishedServiceDefinition definition, string? apiToken, CancellationToken cancellationToken)
        {
            if (FailStart) throw new InvalidOperationException("startup failed");
            LogReceived?.Invoke(this, "Registered tunnel connection");
            return Task.FromResult("https://test.trycloudflare.com");
        }
        public void Exit(int code) => Exited?.Invoke(this, code);
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private sealed class FakeProxy : IClientProxyProcess
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<string>? Output;
        public Task<int> Completion => _exit.Task;
        public bool Stopped { get; private set; }
        public void Start(ShareProfile profile, int port) { }
        public Task WaitUntilReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync() { Stopped = true; _exit.TrySetResult(0); return Task.CompletedTask; }
        public void Emit(string line) => Output?.Invoke(this, line);
        public void Dispose() { }
    }
}
