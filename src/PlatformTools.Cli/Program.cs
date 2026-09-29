using System.Runtime.InteropServices;

namespace PlatformTools.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var shutdown = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; shutdown.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var term = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { context.Cancel = true; shutdown.Cancel(); });
        using var hangup = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => { context.Cancel = true; shutdown.Cancel(); });
        try
        {
            var options = CliOptions.Parse(args);
            CliEnvironment.Configure(options);
            return await new CliApplication(Console.Out, Console.Error).RunAsync(options, shutdown.Token);
        }
        catch (CliUsageException ex) { Console.Error.WriteLine("Error: " + CliApplication.SafeText(ex.Message)); return 2; }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return 0; }
        catch (Exception ex) { Console.Error.WriteLine("Error: " + CliApplication.SafeText(App.Services.ClientConnectionService.RedactLog(ex.Message))); return 1; }
        finally { Console.CancelKeyPress -= cancel; }
    }
}
