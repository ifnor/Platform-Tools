using System.Net;

namespace PlatformTools.Server;

internal sealed record ServerOptions(
    IPAddress BindAddress,
    int Port,
    int StunPort,
    bool EnableStun,
    string? AccessToken,
    bool ShowHelp,
    bool ShowVersion)
{
    public const int DefaultPort = 9090;
    public const int DefaultStunPort = 3478;

    public static ServerOptions Parse(string[] args, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var bindAddress = IPAddress.Any;
        var port = ParsePortOrDefault(getEnv("PT_SERVER_PORT"), DefaultPort);
        var stunPort = ParsePortOrDefault(getEnv("PT_STUN_PORT"), DefaultStunPort);
        var enableStun = stunPort > 0;
        var token = NormalizeToken(getEnv("PT_SERVER_TOKEN"));
        var showHelp = false;
        var showVersion = false;

        var envHost = getEnv("PT_SERVER_HOST");
        if (!string.IsNullOrWhiteSpace(envHost))
            bindAddress = ParseAddress(envHost);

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
                    break;
                case "--listen":
                {
                    var value = RequireValue(args, ref i, arg);
                    (bindAddress, port) = ParseListenEndpoint(value);
                    break;
                }
                case "--host":
                case "--bind":
                {
                    var value = RequireValue(args, ref i, arg);
                    bindAddress = ParseAddress(value);
                    break;
                }
                case "--port":
                case "-p":
                {
                    var value = RequireValue(args, ref i, arg);
                    port = ParsePort(value, arg);
                    break;
                }
                case "--stun-port":
                {
                    var value = RequireValue(args, ref i, arg);
                    if (!int.TryParse(value, out var parsed) || parsed < 0 || parsed > 65535)
                        throw new ArgumentException($"Invalid {arg}: '{value}'. Expected 0 (disabled) or 1-65535.");
                    stunPort = parsed;
                    enableStun = parsed > 0;
                    break;
                }
                case "--token":
                {
                    var value = RequireValue(args, ref i, arg);
                    token = NormalizeToken(value);
                    break;
                }
                default:
                    throw new ArgumentException($"Unknown option: '{arg}'. Use --help to see supported options.");
            }
        }

        return new ServerOptions(bindAddress, port, stunPort, enableStun, token, showHelp, showVersion);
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

    private static int ParsePortOrDefault(string? value, int fallback) =>
        !string.IsNullOrWhiteSpace(value) && int.TryParse(value.Trim(), out var parsed) && parsed >= 0 && parsed <= 65535
            ? parsed
            : fallback;

    private static string? NormalizeToken(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
