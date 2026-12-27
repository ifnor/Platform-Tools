using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using PlatformTools.Core.RemoteControl;

namespace PlatformTools.Server;

internal static class Program
{
    private static string VersionString =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
        ?? "0.3.21";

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

        using var shutdown = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; shutdown.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var sigTerm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; shutdown.Cancel(); });
        using var sigHup = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGHUP, ctx => { ctx.Cancel = true; shutdown.Cancel(); });

        await using var signaling = new RemoteSignalingServer(options.AccessToken);
        await using var stun = new StunUdpServer();

        try
        {
            await signaling.StartAsync(options.BindAddress, options.Port, shutdown.Token);

            var stunStatus = "disabled";
            if (options.EnableStun)
            {
                try
                {
                    stun.Start(options.BindAddress, options.StunPort);
                    stunStatus = $"udp://{FormatHost(options.BindAddress)}:{stun.BoundPort}";
                }
                catch (Exception ex)
                {
                    stunStatus = $"failed to bind UDP {options.StunPort} ({ex.Message})";
                }
            }

            var hostDisplay = FormatHost(options.BindAddress);
            var wsUrl = options.AccessToken is null
                ? $"ws://{hostDisplay}:{signaling.BoundPort}/ws"
                : $"ws://{hostDisplay}:{signaling.BoundPort}/ws?token=<your-token>";

            Console.WriteLine($"PlatformTools.Server v{VersionString} ({RuntimeInformation.OSDescription.Trim()} / {RuntimeInformation.ProcessArchitecture})");
            Console.WriteLine($"  Signaling & Relay : {wsUrl}");
            Console.WriteLine($"  Health Check      : http://{hostDisplay}:{signaling.BoundPort}/healthz");
            Console.WriteLine($"  Built-in STUN     : {stunStatus}");
            Console.WriteLine($"  Access Token      : {(options.AccessToken is null ? "disabled (open)" : "enabled (required via ?token=... or X-PlatformTools-Token)")}");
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

    private static string FormatHost(IPAddress addr) =>
        addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{addr}]" : addr.ToString();

    private static void PrintUsage()
    {
        Console.WriteLine($"""
PlatformTools.Server v{VersionString}
Standalone cross-platform P2P signaling, STUN, and E2EE relay server for Platform Tools.

Usage:
  PlatformTools.Server [options]

Options:
  --listen <ip:port>    Bind address and TCP port for WebSocket signaling/relay (default: 0.0.0.0:9090)
  --host <ip>           Bind IP address (default: 0.0.0.0; env: PT_SERVER_HOST)
  --port, -p <port>     Bind TCP port (default: 9090; env: PT_SERVER_PORT)
  --stun-port <port>    UDP port for built-in RFC 5389 STUN responder (default: 3478; 0 to disable; env: PT_STUN_PORT)
  --no-stun             Disable the built-in STUN UDP responder
  --token <secret>      Require access token on /ws (?token=<secret> or X-PlatformTools-Token; env: PT_SERVER_TOKEN)
  -v, --version         Print version and exit
  -h, --help            Show this help message

Client Configuration:
  Paste ws://<your-server-ip>:9090/ws (or wss://<your-domain>/ws behind Nginx/Caddy)
  into the "信令服务地址" field on both Desktop and Android clients.
  If --token is set, append ?token=<secret> to the WebSocket URL.
""");
    }
}
