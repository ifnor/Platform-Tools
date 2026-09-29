using PlatformTools.App.Services;

namespace PlatformTools.Cli;

internal static class CliEnvironment
{
    public static void Configure(CliOptions options)
    {
        var locale = new[] { "LC_ALL", "LC_MESSAGES", "LANG" }.Select(Environment.GetEnvironmentVariable)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? System.Globalization.CultureInfo.CurrentUICulture.Name;
        RuntimeText.IsEnglish = options.Get("lang") is "en" || (options.Get("lang") is null && !locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
        var data = options.Get("data-dir") ?? Environment.GetEnvironmentVariable("PLATFORMTOOLS_DATA_HOME");
        if (string.IsNullOrWhiteSpace(data))
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            // Fresh server accounts may not have ~/.local/share yet. Resolve
            // its intended location; AppPaths creates it when a command needs it.
            var parent = !OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(xdg) && Path.IsPathFullyQualified(xdg)
                ? xdg : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            if (string.IsNullOrWhiteSpace(parent)) throw new CliUsageException("Cannot determine the user data directory. Set --data-dir to a writable directory.");
            data = Path.Combine(parent, "platform-tools-cli");
        }
        Environment.SetEnvironmentVariable("PLATFORMTOOLS_DATA_HOME", Path.GetFullPath(data));
        var executable = options.Get("cloudflared") ?? Environment.GetEnvironmentVariable("PLATFORMTOOLS_CLOUDFLARED");
        if (string.IsNullOrWhiteSpace(executable) && !File.Exists(CloudflaredExecutable.Path))
        {
            var name = OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared";
            executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                .Select(path => Path.Combine(path, name)).FirstOrDefault(File.Exists);
        }
        if (!string.IsNullOrWhiteSpace(executable)) Environment.SetEnvironmentVariable("PLATFORMTOOLS_CLOUDFLARED", Path.GetFullPath(executable));
    }
}
