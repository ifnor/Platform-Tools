using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

/// <summary>
/// Single-instance IPC scoped to the active ConfigDirectory.
/// Forwards double-clicked .ptlink file paths to an already-running instance while still allowing
/// isolated PLATFORMTOOLS_DATA_DIR instances to run independently.
/// </summary>
internal sealed class SingleInstanceIpc : IDisposable
{
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();

    public SingleInstanceIpc(string? scopeDirectory = null)
    {
        var dir = Path.GetFullPath(scopeDirectory ?? AppPaths.Current.ConfigDirectory).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dir)))[..16].ToLowerInvariant();
        _pipeName = "PlatformTools.IPC." + hash;
    }

    public bool TryForwardToExisting(string? ptlinkPath)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(250);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            writer.WriteLine(string.IsNullOrWhiteSpace(ptlinkPath) ? "ACTIVATE" : ptlinkPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void StartListening(Action<string?> onMessage)
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync(_cts.Token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (line is not null)
                        onMessage(line == "ACTIVATE" ? null : line);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(200, _cts.Token); }
            }
        }, _cts.Token);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
