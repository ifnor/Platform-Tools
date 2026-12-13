using PlatformTools.App.Services;

namespace PlatformTools.Tests;

public sealed class SystemSshServiceTests
{
    private static SystemCommandResult Windows(bool installed, bool running) => new(0,
        System.Text.Json.JsonSerializer.Serialize(new { Installed = installed, Running = running, State = running ? "Running" : installed ? "Stopped" : "Missing" }), "");
    private static SystemCommandResult Unit(string load, string active, int code = 0) => new(code, $"LoadState={load}\nActiveState={active}\n", "");
    private sealed class Runner(params SystemCommandResult[] results) : ISystemCommandRunner
    {
        private readonly Queue<SystemCommandResult> _results = new(results);
        public List<SystemServiceCommand> Commands { get; } = [];
        public List<bool> Cancellable { get; } = [];
        public Task<SystemCommandResult> RunAsync(SystemServiceCommand command, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); Commands.Add(command); Cancellable.Add(cancellationToken.CanBeCanceled);
            return Task.FromResult(_results.Dequeue());
        }
    }

    [Fact]
    public async Task WindowsMissingServiceProducesAnInstallationPlanWithoutExecutingIt()
    {
        var runner = new Runner(Windows(false, false));
        var service = new SystemSshService(runner, ServiceHostPlatform.Windows);
        var status = await service.InspectAsync();
        Assert.False(status.Installed);
        var plan = service.Plan(SystemServiceAction.Install, status);
        Assert.Contains("Microsoft", plan.Source);
        Assert.Single(plan.Commands);
        Assert.Contains("Add-WindowsCapability", plan.Commands[0].Display);
        Assert.True(plan.Commands[0].Elevated);
        Assert.Single(runner.Commands);
        Assert.False(runner.Commands[0].Elevated);
    }

    [Fact]
    public async Task InspectionErrorsCannotBecomeInstallableMissingServices()
    {
        var runner = new Runner(new SystemCommandResult(1, "", "Access denied"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new SystemSshService(runner, ServiceHostPlatform.Windows).InspectAsync());
        Assert.Contains("Access denied", error.Message);
        var linux = new Runner(new SystemCommandResult(1, "", "System has not been booted with systemd"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SystemSshService(linux, ServiceHostPlatform.Debian).InspectAsync());
        Assert.Single(linux.Commands);
        var invalid = new Runner(new SystemCommandResult(0, "LoadState=loaded\n", ""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SystemSshService(invalid, ServiceHostPlatform.Debian).InspectAsync());
    }

    [Fact]
    public async Task SocketActivationCountsAsRunning_AndStopIncludesSocketAndService()
    {
        var runner = new Runner(Unit("loaded", "inactive"), Unit("loaded", "active"));
        var service = new SystemSshService(runner, ServiceHostPlatform.Debian);
        var status = await service.InspectAsync();
        Assert.True(status.Running);
        Assert.True(status.HasSocketUnit);
        Assert.Empty(service.Plan(SystemServiceAction.Start, status).Commands);
        Assert.Equal(new[] { "stop", "ssh.socket", "ssh.service" }, service.Plan(SystemServiceAction.Stop, status).Commands.Single().Arguments);
    }

    [Fact]
    public async Task StopWithoutSocketOnlyStopsTheService_AndNeverDisablesIt()
    {
        var runner = new Runner(Unit("loaded", "active"), Unit("not-found", "inactive", 1), new SystemCommandResult(0, "", ""),
            Unit("loaded", "inactive"), Unit("not-found", "inactive", 1));
        var service = new SystemSshService(runner, ServiceHostPlatform.Debian);
        await service.ExecuteAsync(SystemServiceAction.Stop);
        var command = runner.Commands.Single(c => c.Elevated);
        Assert.Equal(new[] { "stop", "ssh.service" }, command.Arguments);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments.Contains("disable"));
        Assert.False(runner.Cancellable[2]);
    }

    [Fact]
    public async Task InstalledDependencyIsNotReinstalled_AndStoppedServiceIsNotStoppedAgain()
    {
        var runner = new Runner(Windows(true, false), Windows(true, false), Windows(true, false), Windows(true, false));
        var service = new SystemSshService(runner, ServiceHostPlatform.Windows);
        await service.ExecuteAsync(SystemServiceAction.Install);
        await service.ExecuteAsync(SystemServiceAction.Stop);
        Assert.All(runner.Commands, command => Assert.False(command.Elevated));
    }

    [Fact]
    public async Task LinuxInstallKeepsExistingConfigAndUsesVerifiedSystemRepositories()
    {
        var runner = new Runner(Unit("not-found", "inactive", 1), Unit("not-found", "inactive", 1));
        var service = new SystemSshService(runner, ServiceHostPlatform.Debian);
        var plan = service.Plan(SystemServiceAction.Install, await service.InspectAsync());
        Assert.Equal(2, plan.Commands.Length);
        Assert.All(plan.Commands, command => Assert.Equal("/usr/bin/apt-get", command.Executable));
        Assert.Contains("Dpkg::Options::=--force-confold", plan.Commands[1].Arguments);
        Assert.DoesNotContain(plan.Commands, command => command.Arguments.Any(a => a.Contains("allow-unauthenticated")));
    }

    [Fact]
    public void HardenedConfigAndFingerprint_DisableRootAndEmptyPasswords()
    {
        var root = Path.GetTempPath();
        var keyPath = Path.Combine(root, "ssh_host_ed25519_key");
        var authPath = Path.Combine(root, "authorized_keys");
        var cfg = SystemSshService.BuildHardenedConfig(keyPath, "alice", authPath);
        Assert.Contains("PermitRootLogin no", cfg);
        Assert.Contains("PermitEmptyPasswords no", cfg);
        Assert.Contains("AllowUsers alice", cfg);
        Assert.Contains($"AuthorizedKeysFile {authPath}", cfg);
        Assert.Contains("Subsystem sftp internal-sftp", cfg);

        var fp = SystemSshService.ComputeOpenSshFingerprint("ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl test@host");
        Assert.StartsWith("SHA256:", fp);
    }

    [Fact]
    public async Task MaskedUnitIsInstalled_NotAutomaticallyUnmaskedOrReinstalled()
    {
        var service = new SystemSshService(new Runner(Unit("masked", "inactive"), Unit("not-found", "inactive", 1)), ServiceHostPlatform.Debian);
        var status = await service.InspectAsync();
        Assert.True(status.Installed);
        Assert.Empty(service.Plan(SystemServiceAction.Install, status).Commands);
        Assert.DoesNotContain("unmask", service.Plan(SystemServiceAction.Start, status).Commands[0].Arguments);
    }

    [Fact]
    public async Task FailedMutationAndIncorrectPostStateAreNotReportedAsSuccess()
    {
        var failed = new Runner(Windows(true, false), new SystemCommandResult(1, "", "service disabled"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SystemSshService(failed, ServiceHostPlatform.Windows).ExecuteAsync(SystemServiceAction.Start));
        Assert.Equal(2, failed.Commands.Count);
        var noChange = new Runner(Windows(true, false), new SystemCommandResult(0, "", ""), Windows(true, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new SystemSshService(noChange, ServiceHostPlatform.Windows).ExecuteAsync(SystemServiceAction.Start));
    }

    [Fact]
    public async Task RebootRequiredDoesNotStartTheServiceOrClaimItIsRunning()
    {
        var runner = new Runner(Windows(false, false), new SystemCommandResult(3010, "", ""));
        var result = await new SystemSshService(runner, ServiceHostPlatform.Windows).ExecuteAsync(SystemServiceAction.Install);
        Assert.Contains("restart Windows", result);
        Assert.Equal(2, runner.Commands.Count);
    }

    [Fact]
    public async Task CancelBeforeExecutionAndUnsupportedPlatformNeverRunCommands()
    {
        var runner = new Runner();
        var service = new SystemSshService(runner, ServiceHostPlatform.Windows);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExecuteAsync(SystemServiceAction.Install, cancellationToken: new CancellationToken(true)));
        var unsupported = new SystemSshService(runner, ServiceHostPlatform.Unsupported);
        var status = await unsupported.InspectAsync();
        Assert.False(status.Supported);
        Assert.Throws<PlatformNotSupportedException>(() => unsupported.Plan(SystemServiceAction.Install, status));
        Assert.Empty(runner.Commands);
    }
}
