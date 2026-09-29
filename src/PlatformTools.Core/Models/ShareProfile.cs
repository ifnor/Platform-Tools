using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.IO;
using System.Threading.Tasks;

namespace PlatformTools.App.Models;

public sealed record ShareProfile(int Version, string Name, string Protocol, string Hostname, int SuggestedLocalPort, bool RequiresAccess)
{
    public const int MaxInputLength = 16 * 1024;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientPreset { get; init; }
    public string ToShareCode() => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static ShareProfile Parse(string value)
    {
        if (value.Length > MaxInputLength) throw new FormatException("分享资料过大 / Share profile is too large.");
        value = value.Trim();
        if (value.StartsWith('{')) return Deserialize(value);
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Deserialize(Encoding.UTF8.GetString(Convert.FromBase64String(padded)));
    }

    public static async Task<string> ReadFileContentAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var buffer = new char[MaxInputLength + 1];
        var count = await reader.ReadBlockAsync(buffer);
        if (count > MaxInputLength) throw new FormatException("分享资料过大 / Share profile is too large.");
        return new string(buffer, 0, count);
    }

    private static ShareProfile Deserialize(string json)
    {
        var profile = JsonSerializer.Deserialize<ShareProfile>(json) ?? throw new FormatException("分享资料为空。");
        if (profile.Version != 1) throw new FormatException("不支持的分享资料版本。");
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 100) throw new FormatException("服务名称无效。");
        if (ServiceProtocols.Find(profile.Protocol) is null) throw new FormatException("服务协议无效。");
        if (profile.ClientPreset is { Length: > 0 } && (profile.Protocol != "tcp" || ServiceProtocols.FindPreset(profile.ClientPreset) is null))
            throw new FormatException("TCP 预设无效 / Invalid TCP preset.");
        if (profile.SuggestedLocalPort is < 1 or > 65535) throw new FormatException("本地端口无效。");
        if (profile.Protocol is "http" or "https")
        {
            if (!Uri.TryCreate(profile.Hostname, UriKind.Absolute, out var uri) || uri.Scheme != profile.Protocol
                || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0) throw new FormatException("服务网址无效。");
        }
        else if (string.IsNullOrWhiteSpace(profile.Hostname) || profile.Hostname.Length > 253
                 || Uri.CheckHostName(profile.Hostname) != UriHostNameType.Dns || !profile.Hostname.Contains('.')
                 || profile.Hostname.Contains(':')) throw new FormatException("服务域名无效。");
        return profile;
    }
}
