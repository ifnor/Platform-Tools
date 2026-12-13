using System.Text.Json;
using PlatformTools.App.Services;

namespace PlatformTools.Tests;

public sealed class SystemRdpServiceTests
{
    private static SystemCommandResult Windows(bool enabled = false, bool running = true, bool nla = true,
        bool supported = true, bool policy = false, int port = 3389) => new(0,
        JsonSerializer.Serialize(new { Supported = supported, Installed = true, Running = running,
            Enabled = enabled, Nla = nla, PolicyManaged = policy, Port = port, Edition = supported ? "Professional" : "Core" }), "");
    private static SystemCommandResult Unit(string load, string active) => new(0, $"LoadState={load}\nActiveState={active}\n", "");
    private sealed class Runner(params SystemCommandResult[] results) : ISystemCommandRunner
    {
        private readonly Queue<SystemCommandResult> _results = new(results);
        public List<SystemServiceCommand> Commands { get; } = [];
        public Task<SystemCommandResult> RunAsync(SystemServiceCommand command, CancellationToken cancellationToken)
        { cancellationToken.ThrowIfCancellationRequested(); Commands.Add(command); return Task.FromResult(_results.Dequeue()); }
    }

    [Fact]
    public async Task WindowsRunningServiceWithConnectionsDisabledIsNotReady()
    {
        var runner = new Runner(Windows(port: 3395));
        var service = new SystemRdpService(runner, ServiceHostPlatform.Windows);
        var status = await service.InspectAsync();
        Assert.False(status.Running);
        Assert.Equal(3395, status.Port);
        Assert.True(service.CanStart(status));
        Assert.False(service.CanInstall(status));
        Assert.False(service.CanStop(status));
        Assert.False(runner.Commands.Single().Elevated);
    }

    [Fact]
    public async Task HomeCannotProduceAnEnableOrInstallPlan()
    {
        var service = new SystemRdpService(new Runner(Windows(supported: false)), ServiceHostPlatform.Windows);
        var status = await service.InspectAsync();
        Assert.False(service.CanStart(status));
        Assert.False(service.CanInstall(status));
        Assert.Throws<PlatformNotSupportedException>(() => service.Plan(SystemServiceAction.Start, status));
        Assert.Throws<PlatformNotSupportedException>(() => service.Plan(SystemServiceAction.Install, status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrganizationConnectionPolicyCannotBeOverridden(bool enabled)
    {
        var runner = new Runner(Windows(enabled: enabled, policy: true));
        var service = new SystemRdpService(runner, ServiceHostPlatform.Windows);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(enabled ? SystemServiceAction.Stop : SystemServiceAction.Start));
        Assert.Single(runner.Commands);
        Assert.False(runner.Commands[0].Elevated);
    }

    [Fact]
    public async Task EnableRequiresNlaAndPreservesFirewall()
    {
        var service = new SystemRdpService(new Runner(Windows(enabled: true, nla: false)), ServiceHostPlatform.Windows);
        var status = await service.InspectAsync();
        Assert.True(service.CanStart(status));
        var command = service.Plan(SystemServiceAction.Start, status).Commands.Single();
        Assert.True(command.Elevated);
        Assert.Contains("UserAuthenticationRequired=[uint32]1", command.Display);
        Assert.Contains("ModifyFirewallException=[uint32]0", command.Display);
        Assert.DoesNotContain("Set-NetFirewall", command.Display);
    }

    [Fact]
    public async Task DisableDeniesNewConnectionsWithoutStoppingServiceOrLoggingOffSessions()
    {
        var runner = new Runner(Windows(enabled: true), new SystemCommandResult(0, "", ""), Windows(enabled: false, running: true));
        var service = new SystemRdpService(runner, ServiceHostPlatform.Windows);
        await service.ExecuteAsync(SystemServiceAction.Stop);
        var command = runner.Commands.Single(c => c.Elevated);
        Assert.Contains("AllowTSConnections=[uint32]0", command.Display);
        Assert.Contains("ModifyFirewallException=[uint32]0", command.Display);
        Assert.DoesNotContain("Stop-Service", command.Display);
        Assert.DoesNotContain("logoff", command.Display);
        Assert.DoesNotContain("SetUserAuthenticationRequired", command.Display);
    }

    [Fact]
    public async Task SuccessfulCommandWithoutNlaIsNotReportedAsSuccessfulEnable()
    {
        var runner = new Runner(Windows(), new SystemCommandResult(0, "", ""), Windows(enabled: true, nla: false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SystemRdpService(runner, ServiceHostPlatform.Windows).ExecuteAsync(SystemServiceAction.Start));
    }

    [Fact]
    public async Task FailedSessionManagerStillAllowsStoppingTheListenerAndRestartingBothUnits()
    {
        var service = new SystemRdpService(new Runner(Unit("loaded", "active"), Unit("loaded", "failed")), ServiceHostPlatform.Debian, () => false);
        var status = await service.InspectAsync();
        Assert.False(status.Running);
        Assert.False(status.DesktopAvailable);
        Assert.True(service.CanStop(status));
        Assert.True(service.CanStart(status));
        Assert.Equal(new[] { "stop", "xrdp.service" }, service.Plan(SystemServiceAction.Stop, status).Commands.Single().Arguments);
        Assert.Equal(new[] { "start", "xrdp-sesman.service", "xrdp.service" }, service.Plan(SystemServiceAction.Start, status).Commands.Single().Arguments);
    }

    [Fact]
    public async Task InspectUserAccess_ChecksWindowsGroupAndLinuxDesktop()
    {
        var winAllowed = new SystemRdpService(new Runner(new SystemCommandResult(0, "ALLOWED\n", "")), ServiceHostPlatform.Windows);
        var (ok, _) = await winAllowed.InspectUserAccessAsync("alice");
        Assert.True(ok);

        var winDenied = new SystemRdpService(new Runner(new SystemCommandResult(0, "DENIED\n", "")), ServiceHostPlatform.Windows);
        var (denied, detail) = await winDenied.InspectUserAccessAsync("bob");
        Assert.False(denied);
        Assert.Contains("Remote Desktop Users", detail);

        var linuxNoDesktop = new SystemRdpService(new Runner(), ServiceHostPlatform.Debian, () => false);
        var (linuxOk, linuxDetail) = await linuxNoDesktop.InspectUserAccessAsync("alice");
        Assert.False(linuxOk);
        Assert.Contains("X11", linuxDetail);
    }

    [Fact]
    public async Task LinuxStopCannotSucceedWhileListenerRemainsActive()
    {
        var runner = new Runner(Unit("loaded", "active"), Unit("loaded", "failed"), new SystemCommandResult(0, "", ""),
            Unit("loaded", "active"), Unit("loaded", "failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SystemRdpService(runner, ServiceHostPlatform.Debian, () => true).ExecuteAsync(SystemServiceAction.Stop));
    }

    [Fact]
    public async Task LinuxInstallIncludesXorgBackendWithoutReplacingDesktopOrConfig()
    {
        var runner = new Runner(Unit("not-found", "inactive"), Unit("not-found", "inactive"));
        var service = new SystemRdpService(runner, ServiceHostPlatform.Debian, () => false);
        var plan = service.Plan(SystemServiceAction.Install, await service.InspectAsync());
        Assert.Equal(2, plan.Commands.Length);
        Assert.Equal(new[] { "install", "--yes", "--no-install-recommends", "-o", "Dpkg::Options::=--force-confold", "xrdp", "xorgxrdp" }, plan.Commands[1].Arguments);
        Assert.All(runner.Commands, c => Assert.False(c.Elevated));
    }

    [Fact]
    public async Task MissingDesktopDoesNotHideDaemonStateOrClaimLoginVerification()
    {
        var service = new SystemRdpService(new Runner(Unit("loaded", "active"), Unit("loaded", "active")), ServiceHostPlatform.Debian, () => false);
        var status = await service.InspectAsync();
        Assert.True(status.Running);
        Assert.False(status.DesktopAvailable);
        Assert.Contains("do not guarantee desktop login", status.Detail);
    }
}
