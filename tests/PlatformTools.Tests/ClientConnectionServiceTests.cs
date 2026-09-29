using System.Net;
using System.Net.Sockets;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.Tests;

public sealed class ClientConnectionServiceTests
{
    private static readonly ShareProfile Profile = new(1, "test", "ssh", "ssh.example.com", 2222, true);
    private static ClientConnectionService Create(FakeProxy proxy, int timeout = 3000) => new(() => proxy, TimeSpan.FromMilliseconds(timeout));

    [Fact]
    public async Task WaitsForReadiness_ThenStopsAndDisposes()
    {
        var proxy = new FakeProxy(); await using var service = Create(proxy);
        var connecting = service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort());
        Assert.Equal(ClientConnectionState.Starting, service.State);
        Assert.False(connecting.IsCompleted);
        proxy.Ready.SetResult(); await connecting;
        Assert.Equal(ClientConnectionState.Ready, service.State);
        Assert.True(service.IsActive);
        await service.StopAsync();
        Assert.Equal(ClientConnectionState.Stopped, service.State);
        Assert.True(proxy.Disposed);
        Assert.False(service.IsActive);
    }

    [Fact]
    public async Task StopDuringStartup_CancelsAndReleasesProxy()
    {
        var proxy = new FakeProxy(); await using var service = Create(proxy);
        var connecting = service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort());
        await service.StopAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.False(service.IsActive); Assert.True(proxy.Disposed);
    }

    [Fact]
    public async Task Timeout_IsFailure_NotReadiness()
    {
        var proxy = new FakeProxy(); await using var service = Create(proxy, 50);
        await Assert.ThrowsAsync<TimeoutException>(() => service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort()));
        Assert.Equal(ClientConnectionState.Failed, service.State);
        Assert.True(proxy.Disposed);
    }

    [Fact]
    public async Task EarlyExit_FailsPromptlyAndObservesReadinessCancellation()
    {
        var proxy = new FakeProxy(); await using var service = Create(proxy);
        var connecting = service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort());
        proxy.Exit.SetResult(23);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => connecting);
        Assert.Contains("23", error.Message); Assert.True(proxy.Disposed);
        Assert.Equal(ClientConnectionState.Failed, service.State);
    }

    [Fact]
    public async Task UnexpectedExit_UpdatesStateAndRestoresInactiveState()
    {
        var proxy = new FakeProxy(); await using var service = Create(proxy);
        proxy.Ready.SetResult();
        await service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort());
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += (_, _) => { if (service.State == ClientConnectionState.Failed) failed.TrySetResult(); };
        proxy.Exit.SetResult(7);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(service.IsActive); Assert.Contains("7", service.Error);
    }

    [Fact]
    public async Task Reconnect_UsesNewProxyAndPort()
    {
        var first = new FakeProxy(); first.Ready.SetResult();
        var second = new FakeProxy(); second.Ready.SetResult();
        var proxies = new Queue<FakeProxy>([first, second]);
        await using var service = new ClientConnectionService(() => proxies.Dequeue(), TimeSpan.FromSeconds(3));
        await service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort());
        await service.StopAsync();
        var newPort = ClientConnectionService.SuggestAvailablePort();
        var newProfile = Profile with { Name = "second", Hostname = "second.example.com" };
        await service.ConnectAsync(newProfile, newPort);
        Assert.Equal(newProfile, service.Profile); Assert.Equal(newPort, service.LocalPort);
        Assert.Equal(ClientConnectionState.Ready, service.State); Assert.True(first.Disposed); Assert.False(second.Disposed);
    }

    [Fact]
    public async Task DuplicateConnect_DoesNotReplaceRunningProfile()
    {
        var proxy = new FakeProxy(); await using var service = Create(proxy);
        var connecting = service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync(Profile with { Name = "other" }, 3000));
        Assert.Equal(Profile, service.Profile);
        proxy.Ready.SetResult(); await connecting;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync(Profile with { Name = "other" }, 3000));
        Assert.Equal(ClientConnectionState.Ready, service.State);
    }

    [Fact]
    public async Task FailedStop_KeepsProxyForCleanupRetry()
    {
        var proxy = new FakeProxy(); await using var service = Create(proxy);
        proxy.Ready.SetResult(); await service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort());
        proxy.FailStop = true;
        await Assert.ThrowsAsync<IOException>(() => service.StopAsync());
        Assert.True(service.IsActive); Assert.False(proxy.Disposed);
        proxy.FailStop = false; await service.StopAsync();
        Assert.False(service.IsActive); Assert.True(proxy.Disposed);
    }

    [Fact]
    public async Task OccupiedPort_FailsBeforeLaunchingProcess()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        try
        {
            var proxy = new FakeProxy(); await using var service = Create(proxy);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync(Profile, ((IPEndPoint)listener.LocalEndpoint).Port));
            Assert.False(proxy.Started); Assert.Equal(ClientConnectionState.Failed, service.State);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task PassiveReadiness_IdentifiesOwnerWithoutOpeningConnection()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.True(await ListenerOwnership.IsOwnedAsync(Environment.ProcessId, port, CancellationToken.None));
            // Windows/macOS filter by PID; Linux reads /proc/<pid> and needs a live PID.
            if (!OperatingSystem.IsLinux()) Assert.False(await ListenerOwnership.IsOwnedAsync(0, port, CancellationToken.None));
            Assert.False(listener.Pending());
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData(0)] [InlineData(-1)] [InlineData(65536)]
    public void InvalidPorts_AreRejected(int port) => Assert.Throws<ArgumentOutOfRangeException>(() => ClientConnectionService.EnsurePortAvailable(port));

    [Fact]
    public async Task Logs_AreBoundedAndRedacted()
    {
        var proxy = new FakeProxy(); await using var service = Create(proxy);
        proxy.Ready.SetResult(); await service.ConnectAsync(Profile, ClientConnectionService.SuggestAvailablePort());
        for (var i = 0; i < 200; i++) proxy.Emit($"line {i}");
        proxy.Emit("https://example.com/login?token=secret-value token=another-secret");
        Assert.DoesNotContain("secret-value", service.Log); Assert.DoesNotContain("another-secret", service.Log);
        Assert.Equal(160, service.Log.Split(Environment.NewLine).Length);
    }

    private sealed class FakeProxy : IClientProxyProcess
    {
        public event EventHandler<string>? Output;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<int> Completion => Exit.Task;
        public bool Disposed { get; private set; }
        public bool Started { get; private set; }
        public bool FailStop { get; set; }
        public void Start(ShareProfile profile, int port) => Started = true;
        public Task WaitUntilReadyAsync(CancellationToken cancellationToken) => Ready.Task.WaitAsync(cancellationToken);
        public Task StopAsync()
        {
            if (FailStop) throw new IOException("Could not stop");
            Exit.TrySetResult(0); return Task.CompletedTask;
        }
        public void Emit(string line) => Output?.Invoke(this, line);
        public void Dispose() => Disposed = true;
    }
}
