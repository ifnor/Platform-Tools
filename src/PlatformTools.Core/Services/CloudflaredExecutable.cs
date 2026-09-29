using System;
using System.IO;

namespace PlatformTools.App.Services;

internal static class CloudflaredExecutable
{
    public static string Path => Environment.GetEnvironmentVariable("PLATFORMTOOLS_CLOUDFLARED") is { Length: > 0 } configured
        ? System.IO.Path.GetFullPath(configured)
        : System.IO.Path.Combine(AppContext.BaseDirectory, "tools", OperatingSystem.IsWindows() ? "cloudflared.exe" : "cloudflared");
}
