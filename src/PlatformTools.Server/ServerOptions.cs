using System.Net;

namespace PlatformTools.Server;

internal sealed record ServerOptions(
    IPAddress BindAddress,
    int Port,
    int StunPort,
    bool EnableStun,
    string? AccessToken,
    bool ShowHelp,
    bool ShowVersion,
    string? ConfigPath = null,
    bool EnableWebUi = true,
    bool HasBindOverride = false,
    bool HasPortOverride = false,
    bool HasStunOverride = false,
    bool HasTokenOverride = false,
    bool HasWebUiOverride = false,
    bool InstallService = false,
    bool UninstallService = false)
{
    public const int DefaultPort = 9090;
    public const int DefaultStunPort = 3478;

    public static ServerOptions Parse(string[] args, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var bindAddress = IPAddress.Any;
        var hasBind = false;
        var port = DefaultPort;
        var hasPort = false;
        var stunPort = DefaultStunPort;
        var enableStun = true;
        var hasStun = false;
        string? token = null;
        var hasToken = false;
        var enableWebUi = true;
        var hasWebUi = false;
        var showHelp = false;
        var showVersion = false;
        var installService = false;
        var uninstallService = false;
        var configPath = NormalizeToken(getEnv("PT_SERVER_CONFIG"));

        var envHost = getEnv("PT_SERVER_HOST");
        if (!string.IsNullOrWhiteSpace(envHost)) { bindAddress = ParseAddress(envHost); hasBind = true; }
        var envPort = getEnv("PT_SERVER_PORT");
        if (!string.IsNullOrWhiteSpace(envPort) && int.TryParse(envPort.Trim(), out var ep) && ep is >= 1 and <= 65535)
        { port = ep; hasPort = true; }
        var envStun = getEnv("PT_STUN_PORT");
        if (!string.IsNullOrWhiteSpace(envStun) && int.TryParse(envStun.Trim(), out var es) && es is >= 0 and <= 65535)
        { stunPort = es; enableStun = es > 0; hasStun = true; }
        var envToken = getEnv("PT_SERVER_TOKEN");
        if (envToken is not null) { token = NormalizeToken(envToken); hasToken = true; }

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    break;
                case "-v":
                case "--version":
                    showVersion = true;
                    break;
                case "--no-stun":
                    enableStun = false;
                    stunPort = 0;
                    hasStun = true;
                    break;
                case "--no-ui":
                    enableWebUi = false;
                    hasWebUi = true;
                    break;
                case "--install-service":
                    installService = true;
                    break;
                case "--uninstall-service":
                    uninstallService = true;
                    break;
                case "--config":
                {
                    configPath = NormalizeToken(RequireValue(args, ref i, arg));
                    break;
                }
                case "--listen":
                {
                    var value = RequireValue(args, ref i, arg);
                    (bindAddress, port) = ParseListenEndpoint(value);
                    hasBind = true;
                    hasPort = true;
                    break;
                }
                case "--host":
                case "--bind":
                {
                    var value = RequireValue(args, ref i, arg);
                    bindAddress = ParseAddress(value);
                    hasBind = true;
                    break;
                }
                case "--port":
                case "-p":
                {
                    var value = RequireValue(args, ref i, arg);
                    port = ParsePort(value, arg);
                    hasPort = true;
                    break;
                }
                case "--stun-port":
                {
                    var value = RequireValue(args, ref i, arg);
                    if (!int.TryParse(value, out var parsed) || parsed < 0 || parsed > 65535)
                        throw new ArgumentException($"Invalid {arg}: '{value}'. Expected 0 (disabled) or 1-65535.");
                    stunPort = parsed;
                    enableStun = parsed > 0;
                    hasStun = true;
                    break;
                }
                case "--token":
                {
                    var value = RequireValue(args, ref i, arg);
                    token = NormalizeToken(value);
                    hasToken = true;
                    break;
                }
                default:
                    throw new ArgumentException($"Unknown option: '{arg}'. Use --help to see supported options.");
            }
        }

        return new ServerOptions(
            bindAddress, port, stunPort, enableStun, token, showHelp, showVersion,
            configPath, enableWebUi, hasBind, hasPort, hasStun, hasToken, hasWebUi,
            installService, uninstallService);
    }

    public ServerConfig MergeInto(ServerConfig baseConfig)
    {
        var merged = baseConfig.Clone();
        if (HasBindOverride) merged.BindAddress = BindAddress.ToString();
        if (HasPortOverride) merged.Port = Port;
        if (HasStunOverride) { merged.EnableStun = EnableStun; merged.StunPort = StunPort; }
        if (HasTokenOverride) merged.AccessToken = AccessToken ?? "";
        if (HasWebUiOverride) merged.EnableWebUi = EnableWebUi;
        merged.Normalize();
        return merged;
    }

    private static string RequireValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"Missing value for {option}.");
        return args[++index];
    }

    private static (IPAddress Address, int Port) ParseListenEndpoint(string value)
    {
        var trimmed = value.Trim();
        if (IPEndPoint.TryParse(trimmed, out var ep))
            return (ep.Address, ep.Port);
        if (trimmed.StartsWith(':') && int.TryParse(trimmed[1..], out var portOnly) && portOnly is >= 1 and <= 65535)
            return (IPAddress.Any, portOnly);
        throw new ArgumentException($"Invalid --listen endpoint: '{value}'. Expected e.g. 0.0.0.0:9090 or [::]:9090.");
    }

    private static IPAddress ParseAddress(string value)
    {
        var trimmed = value.Trim();
        if (trimmed is "*" or "0.0.0.0") return IPAddress.Any;
        if (trimmed is "::" or "[::]") return IPAddress.IPv6Any;
        if (IPAddress.TryParse(trimmed, out var addr)) return addr;
        throw new ArgumentException($"Invalid IP address: '{value}'.");
    }

    private static int ParsePort(string value, string option)
    {
        if (!int.TryParse(value.Trim(), out var port) || port < 1 || port > 65535)
            throw new ArgumentException($"Invalid {option}: '{value}'. Expected 1-65535.");
        return port;
    }

    private static string? NormalizeToken(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
