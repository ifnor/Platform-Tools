using System.Diagnostics;

namespace PlatformTools.Server;

/// <summary>
/// Cross-platform background/startup service installer for PlatformTools.Server:
/// - Windows: Scheduled Task at system startup (works cleanly for console single-file exes)
/// - Linux: systemd unit (/etc/systemd/system/platform-tools-server.service)
/// - macOS: launchd LaunchAgent (~/Library/LaunchAgents/tools.platform.server.plist)
/// </summary>
internal static class ServiceInstaller
{
    private const string WindowsTaskName = "PlatformTools.Server";
    private const string LinuxServicePath = "/etc/systemd/system/platform-tools-server.service";
    private const string MacPlistName = "tools.platform.server.plist";

    public static string BuildLinuxUnit(string exePath, string configPath) =>
        $"""
        [Unit]
        Description=PlatformTools.Server (P2P Signaling, STUN & E2EE Relay)
        After=network-online.target
        Wants=network-online.target

        [Service]
        Type=simple
        ExecStart="{exePath}" --config "{configPath}"
        Restart=always
        RestartSec=3
        LimitNOFILE=65536

        [Install]
        WantedBy=multi-user.target
        """;

    public static string BuildMacPlist(string exePath, string configPath) =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>tools.platform.server</string>
          <key>ProgramArguments</key>
          <array>
            <string>{exePath}</string>
            <string>--config</string>
            <string>{configPath}</string>
          </array>
          <key>RunAtLoad</key><true/>
          <key>KeepAlive</key><true/>
        </dict>
        </plist>
        """;

    public static int Install(string configPath)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            Console.Error.WriteLine("Unable to determine current executable path.");
            return 1;
        }
        var fullCfg = Path.GetFullPath(configPath);

        if (OperatingSystem.IsWindows())
        {
            var tr = $"\\\"{exePath}\\\" --config \\\"{fullCfg}\\\"";
            var code = RunProcess("schtasks.exe", $"/Create /TN \"{WindowsTaskName}\" /SC ONSTART /RU SYSTEM /RL HIGHEST /F /TR \"{tr}\"");
            if (code == 0)
            {
                Console.WriteLine($"Installed Windows startup task '{WindowsTaskName}'.");
                Console.WriteLine($"Start now with: schtasks /Run /TN \"{WindowsTaskName}\"");
            }
            else
            {
                Console.Error.WriteLine("Failed to register Windows startup task. Please run as Administrator.");
            }
            return code;
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.WriteAllText(LinuxServicePath, BuildLinuxUnit(exePath, fullCfg));
                RunProcess("systemctl", "daemon-reload");
                var code = RunProcess("systemctl", "enable --now platform-tools-server");
                if (code == 0) Console.WriteLine($"Installed and started systemd service: {LinuxServicePath}");
                return code;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to install systemd service (run with sudo): {ex.Message}");
                return 1;
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
                Directory.CreateDirectory(dir);
                var plist = Path.Combine(dir, MacPlistName);
                File.WriteAllText(plist, BuildMacPlist(exePath, fullCfg));
                var code = RunProcess("launchctl", $"load -w \"{plist}\"");
                if (code == 0) Console.WriteLine($"Installed and loaded macOS LaunchAgent: {plist}");
                return code;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to install macOS LaunchAgent: {ex.Message}");
                return 1;
            }
        }

        Console.Error.WriteLine("Unsupported OS for automatic service installation.");
        return 1;
    }

    public static int Uninstall()
    {
        if (OperatingSystem.IsWindows())
        {
            var code = RunProcess("schtasks.exe", $"/Delete /TN \"{WindowsTaskName}\" /F");
            if (code == 0) Console.WriteLine($"Removed Windows startup task '{WindowsTaskName}'.");
            return code;
        }

        if (OperatingSystem.IsLinux())
        {
            RunProcess("systemctl", "disable --now platform-tools-server");
            try
            {
                if (File.Exists(LinuxServicePath)) File.Delete(LinuxServicePath);
                RunProcess("systemctl", "daemon-reload");
                Console.WriteLine("Removed systemd service platform-tools-server.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to remove systemd service (run with sudo): {ex.Message}");
                return 1;
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            var plist = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", MacPlistName);
            if (File.Exists(plist))
            {
                RunProcess("launchctl", $"unload -w \"{plist}\"");
                File.Delete(plist);
            }
            Console.WriteLine("Removed macOS LaunchAgent.");
            return 0;
        }

        return 1;
    }

    private static int RunProcess(string fileName, string arguments)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false
            });
            proc?.WaitForExit();
            return proc?.ExitCode ?? 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to execute {fileName}: {ex.Message}");
            return 1;
        }
    }
}
