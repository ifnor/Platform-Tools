using System;
using System.IO;
using System.Runtime.Versioning;

namespace PlatformTools.App.Services;

/// <summary>
/// Cross-platform login/startup autostart registration (Windows HKCU Run, macOS LaunchAgent, Linux XDG autostart).
/// Always writes only to the current user's profile; never requires administrator privileges.
/// </summary>
public static class StartupRegistrationService
{
    private const string AppName = "PlatformTools";

    public static void SetEnabled(bool enabled, bool startMinimized = true, string? executablePath = null)
    {
        var exe = executablePath ?? Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;
        var args = startMinimized ? "--minimized" : "";

        if (OperatingSystem.IsWindows())
            SetWindowsStartup(enabled, exe, args);
        else if (OperatingSystem.IsLinux())
            SetLinuxStartup(enabled, exe, args);
        else if (OperatingSystem.IsMacOS())
            SetMacOsStartup(enabled, exe, args);
    }

    public static bool IsEnabled()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return IsWindowsStartupEnabled();
            if (OperatingSystem.IsLinux())
                return File.Exists(GetLinuxDesktopFilePath());
            if (OperatingSystem.IsMacOS())
                return File.Exists(GetMacOsPlistPath());
        }
        catch { }
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static void SetWindowsStartup(bool enabled, string exe, string args)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true)
            ?? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled)
            key.SetValue(AppName, string.IsNullOrEmpty(args) ? $"\"{exe}\"" : $"\"{exe}\" {args}");
        else
            key.DeleteValue(AppName, throwOnMissingValue: false);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsWindowsStartupEnabled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
        return key?.GetValue(AppName) is string s && !string.IsNullOrWhiteSpace(s);
    }

    internal static string GetLinuxDesktopFilePath()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(config) || !Path.IsPathRooted(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(config, "autostart", "platform-tools.desktop");
    }

    private static void SetLinuxStartup(bool enabled, string exe, string args)
    {
        var path = GetLinuxDesktopFilePath();
        if (!enabled)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var exec = string.IsNullOrEmpty(args) ? $"\"{exe}\"" : $"\"{exe}\" {args}";
        File.WriteAllText(path, $"[Desktop Entry]\nType=Application\nName=Platform Tools\nExec={exec}\nX-GNOME-Autostart-enabled=true\n");
    }

    internal static string GetMacOsPlistPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", "com.ifnor.platformtools.plist");

    private static void SetMacOsStartup(bool enabled, string exe, string args)
    {
        var path = GetMacOsPlistPath();
        if (!enabled)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var argXml = string.IsNullOrEmpty(args) ? "" : $"\n    <string>{args}</string>";
        var plist = $"""
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key>
  <string>com.ifnor.platformtools</string>
  <key>ProgramArguments</key>
  <array>
    <string>{exe}</string>{argXml}
  </array>
  <key>RunAtLoad</key>
  <true/>
</dict>
</plist>
""";
        File.WriteAllText(path, plist);
    }
}
