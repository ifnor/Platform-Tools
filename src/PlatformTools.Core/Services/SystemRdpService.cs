using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

internal sealed class SystemRdpService : SystemServiceProvider
{
    private readonly Func<bool> _desktopAvailable;
    public static SystemRdpService Current { get; } = new(new SystemCommandRunner(interactiveElevation: true));
    public override string Protocol => "rdp";
    public SystemRdpService(ISystemCommandRunner runner, ServiceHostPlatform? platform = null, Func<bool>? desktopAvailable = null) : base(runner, platform)
    {
        _desktopAvailable = desktopAvailable ?? (() => Directory.Exists("/usr/share/xsessions") && Directory.EnumerateFiles("/usr/share/xsessions", "*.desktop").Any());
    }

    public override async Task<SystemServiceStatus> InspectAsync(CancellationToken cancellationToken = default)
    {
        if (Platform == ServiceHostPlatform.Unsupported)
            return new(false, false, false, false, "RDP 服务端管理支持 Windows 与使用 systemd 的 Ubuntu/Debian / RDP management supports Windows and Ubuntu/Debian with systemd.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        if (Platform == ServiceHostPlatform.Windows)
        {
            var result = await Runner.RunAsync(PowerShell(WindowsInspection, false), timeout.Token);
            EnsureSuccess(result);
            using var json = JsonDocument.Parse(result.Output.Trim().TrimStart('\uFEFF'));
            var value = json.RootElement;
            var supported = value.GetProperty("Supported").GetBoolean();
            var allowed = value.GetProperty("Enabled").GetBoolean();
            var nla = value.GetProperty("Nla").GetBoolean();
            var port = value.GetProperty("Port").GetInt32();
            if (port is < 1 or > 65535) throw new InvalidOperationException("RDP 监听端口无效 / Invalid RDP listening port.");
            var detail = "Windows RDP · " + value.GetProperty("Edition").GetString() + " · port " + port + " · NLA " + (nla ? "on" : "off");
            detail += allowed ? "\n允许新连接 / New connections allowed" : "\n禁止新连接 / New connections denied";
            if (value.GetProperty("PolicyManaged").GetBoolean()) detail += " · 组织策略管理 / Managed by organization policy";
            if (supported && !value.GetProperty("Installed").GetBoolean()) detail += "\n系统组件缺失，请使用 Windows 系统修复 / Missing component; repair Windows.";
            if (!supported) detail += "\n此 Windows 版本不在受支持的 RDP 服务端版本中（Home 不支持）；不会安装绕过补丁。 / Unsupported Windows edition (including Home); no edition-bypass patches are installed.";
            return new(supported, value.GetProperty("Installed").GetBoolean(), allowed && value.GetProperty("Running").GetBoolean(), false, detail)
            { ConnectionsAllowed = allowed, NetworkLevelAuthentication = nla, ManagedByPolicy = value.GetProperty("PolicyManaged").GetBoolean(), Port = port };
        }
        var daemon = await ReadUnitAsync("xrdp.service", timeout.Token);
        var session = await ReadUnitAsync("xrdp-sesman.service", timeout.Token);
        var desktop = _desktopAvailable();
        return new(true, daemon.GetValueOrDefault("LoadState") is "loaded" or "masked",
            daemon.GetValueOrDefault("ActiveState") == "active" && session.GetValueOrDefault("ActiveState") == "active", false,
            "xrdp: " + daemon.GetValueOrDefault("ActiveState") + " · sesman: " + session.GetValueOrDefault("ActiveState") +
            (desktop ? "\n检测到 X11 桌面会话，仍需验证实际登录 / X11 desktop session detected; interactive login still needs verification." :
                "\n未检测到 X11 桌面会话，请配置桌面环境；服务运行不等于可登录桌面 / No X11 desktop session detected. Configure a desktop environment; running daemons do not guarantee desktop login."))
            { DesktopAvailable = desktop, ListenerRunning = daemon.GetValueOrDefault("ActiveState") == "active" };
    }

    public override bool CanStart(SystemServiceStatus status) => status.Supported && status.Installed &&
        (!status.Running || Platform == ServiceHostPlatform.Windows && status.NetworkLevelAuthentication != true);
    public override bool CanInstall(SystemServiceStatus status) => Platform == ServiceHostPlatform.Debian && base.CanInstall(status);
    public override bool CanStop(SystemServiceStatus status) => status.Supported &&
        (Platform == ServiceHostPlatform.Windows ? status.ConnectionsAllowed == true : status.ListenerRunning == true);

    public override SystemServicePlan Plan(SystemServiceAction action, SystemServiceStatus status)
    {
        if (Platform == ServiceHostPlatform.Unsupported || !status.Supported) throw new PlatformNotSupportedException(status.Detail);
        if (!Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action));
        var source = Platform == ServiceHostPlatform.Windows ? "Windows Remote Desktop / Terminal Services" : "Ubuntu/Debian APT · xrdp + xorgxrdp";
        if (action == SystemServiceAction.Install && status.Installed)
            return new(action, source, "服务端已具备，保留现有配置 / Server already present; keep existing configuration.", []);
        if (action == SystemServiceAction.Install)
        {
            if (Platform == ServiceHostPlatform.Windows)
                throw new InvalidOperationException("系统 RDP 组件缺失，请使用 Windows 系统修复 / Windows RDP component missing; repair it using Windows servicing tools.");
            return new(action, source, "安装 xrdp 与 xorgxrdp，保留已有配置。系统安装器可能启动服务或设置开机启动。桌面环境需另行配置，不自动安装或替换桌面。 / Install xrdp and xorgxrdp, preserving existing configuration. The OS installer may start/enable services. A desktop environment must be configured separately; it is not installed or replaced automatically.", AptInstall("xrdp", "xorgxrdp"));
        }
        if (!status.Installed) throw new InvalidOperationException("请先安装 RDP 服务端 / Install the RDP server first.");
        if (action == SystemServiceAction.Start && !CanStart(status) || action == SystemServiceAction.Stop && !CanStop(status))
            return new(action, source, "状态已符合要求，无需修改 / Already in the requested state.", []);
        if (Platform == ServiceHostPlatform.Windows)
        {
            var enable = action == SystemServiceAction.Start;
            if (status.ManagedByPolicy && status.ConnectionsAllowed != enable)
                throw new InvalidOperationException("RDP 连接策略由组织管理，请联系管理员 / RDP connection policy is managed by your organization.");
            return new(action, source, enable
                ? "启用 Windows RDP 并要求 NLA，使用现有系统账号。保留现有防火墙规则，能否从局域网连接取决于这些规则；CF 可连接本机端口。退出应用不会关闭 RDP。 / Enable Windows RDP with NLA and existing accounts. Firewall rules are preserved; they determine LAN reachability. CF can use the local port. RDP stays enabled after app exit."
                : "禁止新的 RDP 连接；不注销现有会话、不强停 TermService，不改防火墙和 NLA。 / Deny new RDP connections without logging off existing sessions, force-stopping TermService, or changing firewall/NLA settings.",
                [PowerShell(enable ? WindowsEnable : WindowsDisable, true)]);
        }
        // xrdp may remain active while sesman has failed. Explicit stop must still stop xrdp.
        var verb = action == SystemServiceAction.Start ? "start" : "stop";
        return new(action, source,
            action == SystemServiceAction.Start ? "启动 xrdp 与会话管理服务。使用现有账号和桌面配置；默认端口 3389，实际端口以 xrdp.ini 为准。 / Start xrdp and its session manager using existing accounts/desktop configuration. Default port 3389; xrdp.ini may override it."
            : "停止 xrdp 监听，可能中断连接；不主动停止 sesman 或注销桌面会话，不修改开机启动策略。 / Stop the xrdp listener; connections may be interrupted. Does not explicitly stop sesman, log off desktop sessions or change boot policy.",
            [new("/usr/bin/systemctl", action == SystemServiceAction.Start ? [verb, "xrdp-sesman.service", "xrdp.service"] : [verb, "xrdp.service"],
                "systemctl " + verb + (action == SystemServiceAction.Start ? " xrdp-sesman.service xrdp.service" : " xrdp.service"), true)]);
    }

    public async Task<(bool Allowed, string Detail)> InspectUserAccessAsync(string username, CancellationToken cancellationToken = default)
    {
        var user = (username ?? "").Trim();
        if (string.IsNullOrWhiteSpace(user) || user.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '\\')))
            throw new ArgumentException("Invalid username.");
        if (Platform == ServiceHostPlatform.Unsupported)
            return (false, "当前平台不支持 RDP 账号权限检测 / RDP account inspection is not supported on this platform.");
        if (Platform == ServiceHostPlatform.Windows)
        {
            var escaped = user.Replace("'", "''");
            var script = $"$u = '{escaped}'; $admins = (Get-LocalGroupMember -SID 'S-1-5-32-544' -ErrorAction SilentlyContinue).Name; $rdu = (Get-LocalGroupMember -SID 'S-1-5-32-555' -ErrorAction SilentlyContinue).Name; $all = @($admins) + @($rdu); $ok = $all | Where-Object {{ $_ -eq $u -or $_ -like ('*\\' + $u) }}; if ($ok) {{ 'ALLOWED' }} else {{ 'DENIED' }}";
            var result = await Runner.RunAsync(PowerShell(script, false), cancellationToken);
            EnsureSuccess(result);
            var allowed = result.Output.Trim().Equals("ALLOWED", StringComparison.OrdinalIgnoreCase);
            return (allowed, allowed
                ? $"账号 {user} 具备 Windows 远程桌面登录权限（Administrators / Remote Desktop Users）。"
                : $"账号 {user} 未加入 Remote Desktop Users 或 Administrators，远程桌面登录可能被拒绝。");
        }
        var desktop = _desktopAvailable();
        return (desktop, desktop
            ? $"Linux 检测到 X11 桌面会话；请确认账号 {user} 可通过 PAM/xrdp 登录。"
            : $"未检测到 X11 桌面会话；请先安装并配置桌面环境（如 xfce4）后再测试账号 {user} 登录。");
    }

    protected override bool ReachedExpectedState(SystemServiceAction action, SystemServiceStatus status)
    {
        if (Platform != ServiceHostPlatform.Windows) return action == SystemServiceAction.Stop ? status.ListenerRunning == false : base.ReachedExpectedState(action, status);
        return action switch
        {
            SystemServiceAction.Install => status.Installed,
            SystemServiceAction.Start => status.Running && status.ConnectionsAllowed == true && status.NetworkLevelAuthentication == true,
            _ => status.ConnectionsAllowed == false
        };
    }

    private const string WindowsInspection = """
        $edition = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').EditionID;
        $supported = $edition -match '^(Professional|Enterprise|Education|Server|IoTEnterprise)';
        $s = Get-Service -Name TermService -ErrorAction SilentlyContinue -ErrorVariable serviceErrors;
        if ($serviceErrors -and $serviceErrors[0].CategoryInfo.Category -ne 'ObjectNotFound') { throw $serviceErrors[0] };
        $ts = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server';
        $rdp = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp';
        $policyPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services';
        $policy = if (Test-Path -LiteralPath $policyPath) { Get-ItemProperty -LiteralPath $policyPath } else { $null };
        $managed = $null -ne $policy -and $null -ne $policy.fDenyTSConnections;
        $deny = if ($managed) { $policy.fDenyTSConnections } else { $ts.fDenyTSConnections };
        $nla = if ($null -ne $policy -and $null -ne $policy.UserAuthentication) { $policy.UserAuthentication } else { $rdp.UserAuthentication };
        @{ Supported=[bool]$supported; Installed=($null -ne $s); Running=($null -ne $s -and $s.Status -eq 'Running'); Enabled=($deny -eq 0); Nla=($nla -eq 1); PolicyManaged=[bool]$managed; Port=[int]$rdp.PortNumber; Edition=[string]$edition } | ConvertTo-Json -Compress
        """;
    private const string WindowsEnable = """
        if ((Get-Service -Name TermService).StartType -eq 'Disabled') { throw 'TermService is disabled. Review the system service policy first.' };
        $general = Get-CimInstance -Namespace 'root/cimv2/TerminalServices' -ClassName Win32_TSGeneralSetting -Filter "TerminalName='RDP-tcp'";
        if ($null -eq $general) { throw 'RDP-Tcp configuration is unavailable.' };
        if ($general.UserAuthenticationRequired -ne 1) {
            $r = Invoke-CimMethod -InputObject $general -MethodName SetUserAuthenticationRequired -Arguments @{UserAuthenticationRequired=[uint32]1};
            if ($r.ReturnValue -ne 0) { throw "Cannot require NLA: $($r.ReturnValue)" }
        };
        $setting = Get-CimInstance -Namespace 'root/cimv2/TerminalServices' -ClassName Win32_TerminalServiceSetting;
        if ($null -eq $setting) { throw 'Terminal Services configuration is unavailable.' };
        if ($setting.AllowTSConnections -ne 1) {
            $r = Invoke-CimMethod -InputObject $setting -MethodName SetAllowTSConnections -Arguments @{AllowTSConnections=[uint32]1; ModifyFirewallException=[uint32]0};
            if ($r.ReturnValue -ne 0) { throw "Cannot enable RDP: $($r.ReturnValue)" }
        };
        Start-Service -Name TermService;
        (Get-Service -Name TermService).WaitForStatus('Running', [TimeSpan]::FromSeconds(20))
        """;
    private const string WindowsDisable = """
        $setting = Get-CimInstance -Namespace 'root/cimv2/TerminalServices' -ClassName Win32_TerminalServiceSetting;
        if ($null -eq $setting) { throw 'Terminal Services configuration is unavailable.' };
        if ($setting.AllowTSConnections -ne 0) {
            $r = Invoke-CimMethod -InputObject $setting -MethodName SetAllowTSConnections -Arguments @{AllowTSConnections=[uint32]0; ModifyFirewallException=[uint32]0};
            if ($r.ReturnValue -ne 0) { throw "Cannot disable RDP: $($r.ReturnValue)" }
        }
        """;
}
