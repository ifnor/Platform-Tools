using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

internal sealed class SystemSshService : SystemServiceProvider
{
    public static SystemSshService Current { get; } = new(new SystemCommandRunner(interactiveElevation: true));
    public override string Protocol => "ssh";
    public SystemSshService(ISystemCommandRunner runner, ServiceHostPlatform? platform = null) : base(runner, platform) { }
    public override async Task<SystemServiceStatus> InspectAsync(CancellationToken cancellationToken = default)
    {
        if (Platform == ServiceHostPlatform.Unsupported)
            return new(false, false, false, false, "当前支持 Windows 与使用 systemd 的 Ubuntu/Debian / Supported: Windows and Ubuntu/Debian with systemd.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        if (Platform == ServiceHostPlatform.Windows)
        {
            var result = await Runner.RunAsync(PowerShell("$s = Get-Service -Name sshd -ErrorAction SilentlyContinue -ErrorVariable queryErrors; if ($queryErrors -and $queryErrors[0].CategoryInfo.Category -ne 'ObjectNotFound') { throw $queryErrors[0] }; $result = if ($null -eq $s) { @{Installed=$false; Running=$false; State='Missing'} } else { @{Installed=$true; Running=($s.Status -eq 'Running'); State=[string]$s.Status} }; $result | ConvertTo-Json -Compress", false), timeout.Token);
            EnsureSuccess(result);
            using var json = JsonDocument.Parse(result.Output.Trim().TrimStart('\uFEFF'));
            var root = json.RootElement;
            return new(true, root.GetProperty("Installed").GetBoolean(), root.GetProperty("Running").GetBoolean(), false,
                "Windows OpenSSH · sshd · " + root.GetProperty("State").GetString());
        }
        var service = await ReadUnitAsync("ssh.service", timeout.Token);
        var socket = await ReadUnitAsync("ssh.socket", timeout.Token);
        var socketRunning = socket.GetValueOrDefault("ActiveState") == "active";
        return new(true, service.GetValueOrDefault("LoadState") is "loaded" or "masked", service.GetValueOrDefault("ActiveState") == "active" || socketRunning,
            socket.GetValueOrDefault("LoadState") is "loaded" or "masked", "OpenSSH · ssh.service: " + service.GetValueOrDefault("ActiveState", "unknown") +
                (socketRunning ? " · ssh.socket: active (socket activation)" : ""));
    }

    public override SystemServicePlan Plan(SystemServiceAction action, SystemServiceStatus status)
    {
        if (Platform == ServiceHostPlatform.Unsupported || !status.Supported) throw new PlatformNotSupportedException(status.Detail);
        if (!Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action));
        if (action != SystemServiceAction.Install && !status.Installed) throw new InvalidOperationException("请先安装 OpenSSH Server / Install OpenSSH Server first.");
        var source = Platform == ServiceHostPlatform.Windows ? "Microsoft Windows Optional Features / Windows Update" : "Configured Ubuntu/Debian APT repositories (signature verification enabled)";
        if (action == SystemServiceAction.Install && status.Installed)
            return new(action, source, "已安装，保留现有版本和配置 / Already installed; existing version and configuration are retained.", []);
        if (action == SystemServiceAction.Start && status.Running)
            return new(action, source, "已运行，保留现有服务 / Already running; no service changes.", []);
        if (action == SystemServiceAction.Stop && !status.Running)
            return new(action, source, "服务已停止 / Already stopped.", []);
        var impact = action switch
        {
            SystemServiceAction.Install => "安装系统 OpenSSH Server，需要管理员权限和网络；使用系统源下载并验证软件包。安装器可能创建主机密钥、防火墙规则、启动服务或启用开机启动；Windows 可能需要重启。保留已有配置，不修改账号或密码。 / Install the OS OpenSSH Server with administrator privileges. The OS installer may generate host keys, create firewall rules, start/enable the service or require a Windows restart. Existing configuration and accounts are retained.",
            SystemServiceAction.Start => "启动系统 SSH 服务，使用已有配置和系统账号。监听范围由 sshd 配置决定，可能包含局域网。退出应用不会停止它。 / Start the OS SSH service with its existing configuration and accounts. Its listen addresses may include LAN interfaces. It keeps running after this app exits.",
            _ => "停止系统 SSH 服务及已安装的 socket 监听，可能中断其他 SSH/SFTP 用户；不卸载软件，不修改开机启动策略。 / Stop SSH and its socket listener. Other SSH/SFTP users may be disconnected. Does not uninstall or change boot policy."
        };
        SystemServiceCommand[] commands;
        if (Platform == ServiceHostPlatform.Windows)
        {
            commands = [PowerShell(action switch
            {
                SystemServiceAction.Install => "$r = Add-WindowsCapability -Online -Name 'OpenSSH.Server~~~~0.0.1.0'; if ($r.RestartNeeded) { exit 3010 }",
                SystemServiceAction.Start => "Start-Service -Name sshd; (Get-Service -Name sshd).WaitForStatus('Running', [TimeSpan]::FromSeconds(20))",
                _ => "Stop-Service -Name sshd; (Get-Service -Name sshd).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))"
            }, true)];
        }
        else if (action == SystemServiceAction.Install)
            commands = AptInstall("openssh-server");
        else
        {
            var args = action == SystemServiceAction.Start ? new[] { "start", "ssh.service" } :
                status.HasSocketUnit ? new[] { "stop", "ssh.socket", "ssh.service" } : new[] { "stop", "ssh.service" };
            commands = [new("/usr/bin/systemctl", args, "systemctl " + string.Join(' ', args), true)];
        }
        return new(action, source, impact, commands);
    }

    internal static string ComputeOpenSshFingerprint(string publicKeyLine)
    {
        var parts = publicKeyLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) throw new ArgumentException("Invalid OpenSSH public key format.");
        var blob = Convert.FromBase64String(parts[1]);
        var hash = SHA256.HashData(blob);
        return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
    }

    internal static string BuildHardenedConfig(string hostKeyPath, string? allowedUser = null, string? authorizedKeysPath = null)
    {
        if (string.IsNullOrWhiteSpace(hostKeyPath) || !Path.IsPathFullyQualified(hostKeyPath))
            throw new ArgumentException("Host key path must be absolute.");
        var sb = new StringBuilder();
        sb.AppendLine($"HostKey {hostKeyPath}");
        sb.AppendLine("PermitRootLogin no");
        sb.AppendLine("PermitEmptyPasswords no");
        sb.AppendLine("PubkeyAuthentication yes");
        sb.AppendLine("Subsystem sftp internal-sftp");
        if (!string.IsNullOrWhiteSpace(allowedUser))
        {
            var user = allowedUser.Trim();
            if (user.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
                throw new ArgumentException("Invalid SSH username.");
            sb.AppendLine($"AllowUsers {user}");
        }
        if (!string.IsNullOrWhiteSpace(authorizedKeysPath))
        {
            if (!Path.IsPathFullyQualified(authorizedKeysPath))
                throw new ArgumentException("AuthorizedKeysFile path must be absolute.");
            sb.AppendLine($"AuthorizedKeysFile {authorizedKeysPath}");
        }
        return sb.ToString();
    }

    internal async Task<string> EnsureHostKeyFingerprintAsync(string keyDirectory, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(keyDirectory);
        var privateKey = Path.Combine(keyDirectory, "ssh_host_ed25519_key");
        var publicKey = privateKey + ".pub";
        if (!File.Exists(privateKey) || !File.Exists(publicKey))
        {
            var sshKeygen = Platform == ServiceHostPlatform.Windows
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh-keygen.exe")
                : "/usr/bin/ssh-keygen";
            var result = await Runner.RunAsync(new(sshKeygen, ["-t", "ed25519", "-N", "", "-f", privateKey, "-q"], "ssh-keygen -t ed25519"), cancellationToken);
            EnsureSuccess(result);
        }
        return ComputeOpenSshFingerprint(await File.ReadAllTextAsync(publicKey, cancellationToken));
    }

}
