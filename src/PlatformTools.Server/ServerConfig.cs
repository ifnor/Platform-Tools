using System.Net;
using System.Text.Json;

namespace PlatformTools.Server;

internal sealed class ServerConfig
{
    public string BindAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = ServerOptions.DefaultPort;
    public bool EnableStun { get; set; } = true;
    public int StunPort { get; set; } = ServerOptions.DefaultStunPort;
    public string AccessToken { get; set; } = "";
    public int MaxConnections { get; set; } = 512;
    public int MaxRelayKbpsPerSession { get; set; }
    public string PublicHost { get; set; } = "";
    public bool UseTlsForShareUrl { get; set; }
    public bool EnableWebUi { get; set; } = true;

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "server-config.json");

    public static ServerConfig Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path));
                if (loaded is not null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch { }
        return new ServerConfig();
    }

    public void Save(string path)
    {
        Normalize();
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = path + ".tmp";
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(temp, json);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        File.Move(temp, path, overwrite: true);
    }

    public IPAddress ResolveBindAddress()
    {
        var raw = (BindAddress ?? "").Trim();
        if (raw is "" or "*" or "0.0.0.0") return IPAddress.Any;
        if (raw is "::" or "[::]") return IPAddress.IPv6Any;
        if (IPAddress.TryParse(raw, out var addr)) return addr;
        throw new ArgumentException($"无效的监听地址 / Invalid BindAddress: '{BindAddress}'");
    }

    public void Validate()
    {
        _ = ResolveBindAddress();
        if (Port is < 1 or > 65535)
            throw new ArgumentException("服务端口必须在 1-65535 之间 / Port must be 1-65535.");
        if (EnableStun && StunPort is < 1 or > 65535)
            throw new ArgumentException("STUN 端口必须在 1-65535 之间 / STUN port must be 1-65535.");
        if (MaxConnections is < 16 or > 10000)
            throw new ArgumentException("最大并发连接数必须在 16-10000 之间 / MaxConnections must be 16-10000.");
        if (MaxRelayKbpsPerSession is < 0 or > 1_000_000)
            throw new ArgumentException("单会话中继带宽上限必须在 0-1000000 kbps 之间 / MaxRelayKbpsPerSession must be 0-1000000.");
    }

    public void Normalize()
    {
        BindAddress = string.IsNullOrWhiteSpace(BindAddress) ? "0.0.0.0" : BindAddress.Trim();
        if (Port is < 1 or > 65535) Port = ServerOptions.DefaultPort;
        if (StunPort is < 0 or > 65535) StunPort = ServerOptions.DefaultStunPort;
        if (StunPort == 0) EnableStun = false;
        AccessToken = (AccessToken ?? "").Trim();
        PublicHost = (PublicHost ?? "").Trim();
        MaxConnections = Math.Clamp(MaxConnections, 16, 10000);
        MaxRelayKbpsPerSession = Math.Clamp(MaxRelayKbpsPerSession, 0, 1_000_000);
    }

    public ServerConfig Clone() => new()
    {
        BindAddress = BindAddress,
        Port = Port,
        EnableStun = EnableStun,
        StunPort = StunPort,
        AccessToken = AccessToken,
        MaxConnections = MaxConnections,
        MaxRelayKbpsPerSession = MaxRelayKbpsPerSession,
        PublicHost = PublicHost,
        UseTlsForShareUrl = UseTlsForShareUrl,
        EnableWebUi = EnableWebUi
    };
}
