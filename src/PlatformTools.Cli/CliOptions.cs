using PlatformTools.App.Models;

namespace PlatformTools.Cli;

internal sealed class CliUsageException(string message) : Exception(message);

internal sealed class CliOptions
{
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
        { "help", "version", "quick", "protected", "check", "show-auth-url", "apply", "writable" };
    private static readonly string[] Globals = ["help", "data-dir", "cloudflared", "lang"];
    private static readonly Dictionary<string, string[]> Commands = new(StringComparer.Ordinal)
    {
        ["help"] = ["version"], ["version"] = [], ["login"] = [], ["doctor"] = [],
        ["publish"] = ["name", "protocol", "url", "quick", "hostname", "tunnel", "port", "preset", "protected", "emails", "account-id", "export", "check"],
        ["serve"] = ["protocol", "port", "root", "cert", "key", "check"],
        ["service"] = ["type", "action", "apply"],
        ["local-service"] = ["action", "id", "name", "type", "port", "root", "cert", "key", "user", "passive-ports", "writable", "apply"],
        ["signal-server"] = ["port", "bind"],
        ["ftp"] = ["action", "apply", "root", "user", "port", "passive-ports", "writable", "check"],
        ["connect"] = ["file", "code", "port", "user", "share", "show-auth-url"],
        ["inspect"] = ["file", "code"]
    };
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    public string Command { get; private set; } = "help";
    public string? Get(string name) => _values.GetValueOrDefault(name);
    public bool Has(string name) => _values.ContainsKey(name);
    public string Required(string name) => Get(name) ?? throw new CliUsageException($"Missing --{name}. Run platform-tools {Command} --help.");

    public static CliOptions Parse(string[] args)
    {
        var result = new CliOptions();
        var commandSeen = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i] switch { "-h" => "--help", "-v" => "--version", var argument => argument };
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (commandSeen || !Commands.ContainsKey(arg)) throw new CliUsageException($"Unknown command or argument: {arg}");
                result.Command = arg; commandSeen = true; continue;
            }
            var parts = arg[2..].Split('=', 2);
            var key = parts[0];
            if (!Globals.Contains(key) && !Commands.Values.Any(options => options.Contains(key)))
                throw new CliUsageException($"Unknown option: --{key}");
            string value;
            if (Flags.Contains(key))
            {
                if (parts.Length != 1) throw new CliUsageException($"--{key} does not accept a value.");
                value = "true";
            }
            else
            {
                if (parts.Length == 2) value = parts[1];
                else if (++i < args.Length && !args[i].StartsWith('-')) value = args[i];
                else throw new CliUsageException($"Missing value for --{key}.");
                if (string.IsNullOrWhiteSpace(value)) throw new CliUsageException($"Empty value for --{key}.");
            }
            if (!result._values.TryAdd(key, value)) throw new CliUsageException($"Duplicate option: --{key}");
        }
        foreach (var key in result._values.Keys)
            if (!Globals.Contains(key) && !Commands[result.Command].Contains(key))
                throw new CliUsageException($"--{key} is not valid for {result.Command}.");
        if (result.Get("lang") is { } language && language is not ("zh" or "en")) throw new CliUsageException("--lang must be zh or en.");
        return result;
    }

    public int Port(int fallback)
    {
        if (Get("port") is not { } value) return fallback;
        if (!int.TryParse(value, out var port) || port is < 1 or > 65535) throw new CliUsageException("--port must be between 1 and 65535.");
        return port;
    }

    public PublishedServiceDefinition Publication()
    {
        var url = Required("url");
        var protocol = Get("protocol") ?? (url.Contains("://") ? url[..url.IndexOf("://", StringComparison.Ordinal)].ToLowerInvariant() : "http");
        if (protocol is "ftp" or "ftps") throw new CliUsageException("FTP needs separate control and data connections; a single Cloudflare TCP mapping is not supported. Use the local ftp command.");
        var definition = ServiceProtocols.Find(protocol) ?? throw new CliUsageException("Unknown protocol; use http, https, ssh, rdp, smb or tcp.");
        var quick = Has("quick") || !Has("hostname");
        if (Has("quick") && Has("hostname")) throw new CliUsageException("Use either --quick or --hostname.");
        if (quick && (Has("tunnel") || Has("protected") || Has("emails") || Has("account-id")))
            throw new CliUsageException("--tunnel, --protected, --emails and --account-id require --hostname.");
        if (!Has("protected") && (Has("emails") || Has("account-id"))) throw new CliUsageException("--emails and --account-id require --protected.");
        if (Has("preset") && (protocol != "tcp" || ServiceProtocols.FindPreset(Get("preset")) is null))
            throw new CliUsageException("--preset requires tcp and a supported database preset.");
        try
        {
            return new PublishedServiceDefinition
            {
                Name = Get("name") ?? Get("tunnel") ?? "Shared service", Protocol = protocol, LocalAddress = url,
                IsQuick = quick, Hostname = Get("hostname") ?? "", TunnelName = quick ? "" : Required("tunnel"),
                SuggestedPort = Port(ServiceProtocols.FindPreset(Get("preset")) is { } preset && Has("preset") ? preset.ClientPort : definition.ClientPort),
                ClientPreset = Get("preset"), ProtectedAccess = Has("protected"), AccountId = Get("account-id") ?? "",
                AllowedEmails = (Get("emails") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            }.NormalizeAndValidate([]);
        }
        catch (ArgumentException ex) { throw new CliUsageException(ex.Message); }
    }

    public PublishedServiceDefinition LocalService()
    {
        var protocol = Get("protocol") ?? "http";
        if (protocol is not ("http" or "https")) throw new CliUsageException("serve currently supports http and https only.");
        if (protocol == "http" && (Has("cert") || Has("key"))) throw new CliUsageException("--cert and --key require --protocol https.");
        try
        {
            return new PublishedServiceDefinition
            {
                Name = "Local " + protocol.ToUpperInvariant(), Protocol = protocol, LocalServiceKind = protocol,
                LocalAddress = $"{protocol}://127.0.0.1:{Port(protocol == "http" ? 8080 : 8443)}",
                SharedDirectory = Get("root") is { } root ? Path.GetFullPath(root) : "",
                CertificatePath = Get("cert") is { } cert ? Path.GetFullPath(cert) : "",
                PrivateKeyPath = Get("key") is { } key ? Path.GetFullPath(key) : ""
            }.NormalizeAndValidate([]);
        }
        catch (ArgumentException ex) { throw new CliUsageException(ex.Message); }
    }

    public LocalFtpOptions FtpService()
    {
        var range = (Get("passive-ports") ?? "30000-30009").Split('-');
        if (range.Length != 2 || !int.TryParse(range[0], out var first) || !int.TryParse(range[1], out var last)) throw new CliUsageException("--passive-ports requires START-END.");
        try
        {
            return new LocalFtpOptions(Path.GetFullPath(Required("root")), Required("user"), Port(2121), first, last, Has("writable")).Validate();
        }
        catch (ArgumentException ex) { throw new CliUsageException(ex.Message); }
    }
}
