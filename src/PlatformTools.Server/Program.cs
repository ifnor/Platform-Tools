using System.Reflection;
using System.Runtime.InteropServices;

namespace PlatformTools.Server;

internal static class Program
{
    private static string VersionString =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
        ?? "0.3.23";

    public static async Task<int> Main(string[] args)
    {
        ServerOptions options;
        try
        {
            options = ServerOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }

        if (options.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        if (options.ShowVersion)
        {
            Console.WriteLine($"PlatformTools.Server {VersionString}");
            return 0;
        }

        var configPath = options.ConfigPath ?? ServerConfig.DefaultPath;
        if (options.UninstallService)
            return ServiceInstaller.Uninstall();

        var loaded = ServerConfig.Load(configPath);
        var effective = options.MergeInto(loaded);
        try
        {
            effective.Validate();
            if (!File.Exists(configPath))
                effective.Save(configPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Invalid configuration: {ex.Message}");
            return 2;
        }

        if (options.InstallService)
        {
            effective.Save(configPath);
            return ServiceInstaller.Install(configPath);
        }

        using var shutdown = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; shutdown.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var sigTerm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; shutdown.Cancel(); });
        using var sigHup = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; shutdown.Cancel(); });

        await using var runtime = new ServerRuntimeManager(effective, configPath, VersionString);

        try
        {
            await runtime.StartAsync(shutdown.Token);
            var cfg = runtime.CurrentConfig;
            var hostDisplay = cfg.BindAddress.Contains(':') && !cfg.BindAddress.StartsWith('[') ? $"[{cfg.BindAddress}]" : cfg.BindAddress;
            var wsUrl = string.IsNullOrWhiteSpace(cfg.AccessToken)
                ? $"ws://{hostDisplay}:{runtime.BoundPort}/ws"
                : $"ws://{hostDisplay}:{runtime.BoundPort}/ws?token=<your-token>";

            Console.WriteLine($"PlatformTools.Server v{VersionString} ({RuntimeInformation.OSDescription.Trim()} / {RuntimeInformation.ProcessArchitecture})");
            if (cfg.EnableWebUi)
                Console.WriteLine($"  Web Management UI : http://{hostDisplay}:{runtime.BoundPort}/");
            Console.WriteLine($"  Signaling & Relay : {wsUrl}");
            Console.WriteLine($"  Health Check      : http://{hostDisplay}:{runtime.BoundPort}/healthz");
            Console.WriteLine($"  Built-in STUN     : {runtime.StunStatus}");
            Console.WriteLine($"  Config File       : {configPath}");
            Console.WriteLine($"  Access Token      : {(string.IsNullOrWhiteSpace(cfg.AccessToken) ? "disabled (open)" : "enabled (required via ?token=... or X-PlatformTools-Token)")}");
            Console.WriteLine($"  End-to-End Crypto : All remote frames, inputs, clipboard & files remain E2EE (server sees zero plaintext).");
            Console.WriteLine("Press Ctrl+C to stop.");

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, shutdown.Token);
            }
            catch (OperationCanceledException) { }

            Console.WriteLine("Shutting down PlatformTools.Server...");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Fatal: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine($"""
PlatformTools.Server v{VersionString}
Standalone cross-platform P2P signaling, STUN, E2EE relay server & Web UI for Platform Tools.

Usage:
  PlatformTools.Server [options]

Options:
  --config <path>       Path to persistent JSON config (default: ./server-config.json; env: PT_SERVER_CONFIG)
  --listen <ip:port>    Bind address and TCP port for WebSocket + Web UI (default: 0.0.0.0:9090)
  --host <ip>           Bind IP address (default: 0.0.0.0; env: PT_SERVER_HOST)
  --port, -p <port>     Bind TCP port (default: 9090; env: PT_SERVER_PORT)
  --stun-port <port>    UDP port for built-in RFC 5389 STUN responder (default: 3478; 0 to disable; env: PT_STUN_PORT)
  --no-stun             Disable the built-in STUN UDP responder
  --no-ui               Disable the built-in Web Management Dashboard UI
  --token <secret>      Require access token on /ws & Web UI (env: PT_SERVER_TOKEN)
  --install-service     Install PlatformTools.Server as a startup background service (Win/Linux/macOS)
  --uninstall-service   Remove the installed startup background service
  -v, --version         Print version and exit
  -h, --help            Show this help message

Web Management UI:
  Open http://<your-server-ip>:9090/ in any browser to view live status and configure all server settings.
""");
    }
}
