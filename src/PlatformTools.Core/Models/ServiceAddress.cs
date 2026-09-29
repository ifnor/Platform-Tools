using System;

namespace PlatformTools.App.Models;

public static class ServiceAddress
{
    public static string? Normalize(string? value, string protocol)
    {
        value = value?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (ServiceProtocols.Find(protocol) is null) return null;
        if (int.TryParse(value, out var port) && port is > 0 and <= 65535) return $"{protocol}://localhost:{port}";
        if (!value.Contains("://", StringComparison.Ordinal)) value = $"{protocol}://{value}";
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
               && uri.Scheme.Equals(protocol, StringComparison.OrdinalIgnoreCase)
               && uri.Port is > 0 and <= 65535
               && !string.IsNullOrWhiteSpace(uri.Host)
               && uri.HostNameType != UriHostNameType.Unknown
               && string.IsNullOrEmpty(uri.UserInfo)
               && (ServiceProtocols.IsWeb(protocol) ||
                   ((uri.AbsolutePath is "" or "/") && uri.Query.Length == 0 && uri.Fragment.Length == 0))
            ? uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            : null;
    }
}
