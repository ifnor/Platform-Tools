using System;
using System.IO;
using System.Linq;
#if !ANDROID
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
#endif

namespace PlatformTools.App.Services;

internal static class SharedFileAccess
{
#if !ANDROID
    public static string[] RequestSegments(HttpRequest request)
    {
        // Path is already partially decoded by Kestrel. Decode RawTarget exactly once so
        // literal names such as "report%20.txt" keep their identity.
        var raw = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "/";
        if (!raw.StartsWith('/')) throw new ArgumentException("Invalid path.");
        var query = raw.IndexOf('?');
        if (query >= 0) raw = raw[..query];
        var segments = raw.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (segments.Any(segment => !ValidName(segment))) throw new ArgumentException("Invalid path.");
        return segments;
    }
#endif

    public static bool ValidName(string name) => name.Length is > 0 and <= 255 &&
        !name.StartsWith('.') && !name.EndsWith('.') && !name.EndsWith(' ') &&
        name.IndexOfAny(['/', '\\', ':', '\0']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Any(char.IsControl) && !IsDeviceName(name);

    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]));
    }

    public static string Resolve(string root, string[] segments)
    {
        ValidateRoot(root);
        var path = root;
        foreach (var segment in segments)
        {
            if (!ValidName(segment)) throw new ArgumentException("Invalid path.");
            path = Path.Combine(path, segment);
            if (!IsShareable(path)) throw new FileNotFoundException("Not found.");
        }
        return path;
    }

    public static string Url(string[] segments) => segments.Length == 0 ? "/" : "/" + string.Join('/', segments.Select(Uri.EscapeDataString)) + "/";

    public static bool IsShareable(string path)
    {
        try
        {
            if (!ValidName(Path.GetFileName(path))) return false;
            return (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) == 0;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static void ValidateRoot(string root)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("网站目录不存在 / Document root does not exist.");
#if !ANDROID
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("网站目录不能经过符号链接或联接点 / Document roots must not use symbolic links or junctions.");
#endif
    }
}
