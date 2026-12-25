using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

/// <summary>
/// Loopback-only FTP / Explicit FTPS server supporting multiple accounts, per-account and server connection limits,
/// upload quotas, atomic uploads (temp file + rename), download/upload resume (REST/APPE), and symlink/traversal protection.
/// </summary>
internal sealed class ManagedFtpServer : IAsyncDisposable
{
    private TcpListener? _listener;
    private X509Certificate2? _certificate;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _activeConnections;
    private readonly ConcurrentDictionary<string, int> _accountConnections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FtpCredential> _credentials = new(StringComparer.OrdinalIgnoreCase);
    private FtpCredential? _anonymousCredential;

    public bool IsRunning => _listener is not null;
    public int BoundPort { get; private set; }

    private sealed record FtpCredential(FtpAccountOptions Account, byte[] PasswordUtf8);

    public Task StartAsync(LocalFtpOptions options, IReadOnlyDictionary<string, string> passwords, CancellationToken ct = default)
    {
        if (_listener is not null) throw new InvalidOperationException("Managed FTP server is already running.");
        options = options.Validate();

        _anonymousCredential = null;
        if (options.Accounts is not { Length: > 0 } && options.IsAnonymous)
        {
            SharedFileAccess.ValidateRoot(options.Root);
            _anonymousCredential = new FtpCredential(
                new FtpAccountOptions("anonymous", options.Root, options.Writable, options.UploadQuotaMiB, options.MaxConnections),
                []);
        }
        else
        {
            var accounts = options.Accounts is { Length: > 0 }
                ? options.Accounts
                : [new FtpAccountOptions(options.User, options.Root, options.Writable, options.UploadQuotaMiB, options.MaxConnections)];

            foreach (var account in accounts)
            {
                SharedFileAccess.ValidateRoot(account.Root);
                passwords.TryGetValue(account.User, out var pwd);
                pwd ??= "";
                LocalFtpOptions.ValidateOptionalPassword(pwd);
                _credentials[account.User] = new FtpCredential(account, Encoding.UTF8.GetBytes(pwd));
            }
        }

        X509Certificate2? cert = null;
        if (options.EnableFtps)
        {
            if (OperatingSystem.IsWindows())
            {
                using var pem = X509Certificate2.CreateFromPemFile(options.CertificatePath, options.PrivateKeyPath);
                var pfx = pem.Export(X509ContentType.Pkcs12);
                try { cert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
                finally { CryptographicOperations.ZeroMemory(pfx); }
            }
            else
            {
                cert = X509Certificate2.CreateFromPemFile(options.CertificatePath, options.PrivateKeyPath);
            }
        }

#if ANDROID
        var bindAddress = IPAddress.Any;
#else
        var bindAddress = IPAddress.Loopback;
#endif
        var listener = new TcpListener(bindAddress, options.Port);
        if (OperatingSystem.IsWindows()) listener.Server.ExclusiveAddressUse = true;
        try
        {
            listener.Start();
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener;
            _certificate = cert;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _acceptLoop = AcceptLoopAsync(listener, options, _cts.Token);
            return Task.CompletedTask;
        }
        catch
        {
            listener.Stop();
            cert?.Dispose();
            _credentials.Clear();
            throw;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, LocalFtpOptions options, CancellationToken ct)
    {
        var passivePortCursor = options.PassiveStart;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                if (Interlocked.Increment(ref _activeConnections) > options.MaxConnections)
                {
                    Interlocked.Decrement(ref _activeConnections);
                    try
                    {
                        await using var stream = client.GetStream();
                        var busy = Encoding.ASCII.GetBytes("421 Too many connections.\r\n");
                        await stream.WriteAsync(busy, ct);
                    }
                    catch { }
                    finally { client.Dispose(); }
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    try { await HandleClientAsync(client, options, () => NextPassivePort(options, ref passivePortCursor), ct); }
                    finally { Interlocked.Decrement(ref _activeConnections); client.Dispose(); }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
    }

    private static int NextPassivePort(LocalFtpOptions options, ref int cursor)
    {
        var range = options.PassiveEnd - options.PassiveStart + 1;
        var current = Interlocked.Increment(ref cursor);
        return options.PassiveStart + Math.Abs((current - options.PassiveStart) % range);
    }

    private async Task HandleClientAsync(TcpClient client, LocalFtpOptions options, Func<int> nextPassivePort, CancellationToken ct)
    {
        Stream controlStream = client.GetStream();
        var reader = new StreamReader(controlStream, Encoding.UTF8, leaveOpen: true);
        var writer = new StreamWriter(controlStream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

        string? pendingUser = null;
        FtpCredential? authed = null;
        var currentDir = "/";
        long restartOffset = 0;
        string? renameFrom = null;
        bool protectData = false;
        TcpListener? passiveListener = null;

        try
        {
            await writer.WriteLineAsync("220 Platform Tools FTP ready.");
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                var space = line.IndexOf(' ');
                var cmd = (space < 0 ? line : line[..space]).Trim().ToUpperInvariant();
                var arg = space < 0 ? "" : line[(space + 1)..].Trim();

                switch (cmd)
                {
                    case "AUTH":
                        if (!options.EnableFtps || _certificate is null || !arg.Equals("TLS", StringComparison.OrdinalIgnoreCase))
                        {
                            await writer.WriteLineAsync("502 Explicit TLS not enabled.");
                            break;
                        }
                        await writer.WriteLineAsync("234 Proceed with negotiation.");
                        var ssl = new SslStream(controlStream, leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = _certificate,
                            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                            ClientCertificateRequired = false
                        }, ct);
                        controlStream = ssl;
                        reader = new StreamReader(controlStream, Encoding.UTF8, leaveOpen: true);
                        writer = new StreamWriter(controlStream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
                        break;

                    case "PBSZ":
                        if (controlStream is not SslStream) { await writer.WriteLineAsync("503 AUTH TLS required first."); break; }
                        await writer.WriteLineAsync(arg == "0" ? "200 PBSZ=0" : "501 PBSZ must be 0.");
                        break;

                    case "PROT":
                        if (controlStream is not SslStream) { await writer.WriteLineAsync("503 AUTH TLS required first."); break; }
                        if (arg.Equals("P", StringComparison.OrdinalIgnoreCase)) { protectData = true; await writer.WriteLineAsync("200 Protection level set to Private."); }
                        else if (arg.Equals("C", StringComparison.OrdinalIgnoreCase)) { protectData = false; await writer.WriteLineAsync("200 Protection level set to Clear."); }
                        else await writer.WriteLineAsync("536 Unsupported protection level.");
                        break;

                    case "FEAT":
                        await writer.WriteLineAsync("211-Features:");
                        await writer.WriteLineAsync(" UTF8");
                        await writer.WriteLineAsync(" SIZE");
                        await writer.WriteLineAsync(" REST STREAM");
                        if (options.EnableFtps)
                        {
                            await writer.WriteLineAsync(" AUTH TLS");
                            await writer.WriteLineAsync(" PBSZ");
                            await writer.WriteLineAsync(" PROT");
                        }
                        await writer.WriteLineAsync("211 End");
                        break;

                    case "USER":
                        pendingUser = arg;
                        await writer.WriteLineAsync(_anonymousCredential is not null
                            ? "331 Anonymous login ok, send password."
                            : "331 Password required.");
                        break;

                    case "PASS":
                        FtpCredential? cred = null;
                        if (_anonymousCredential is not null)
                        {
                            cred = _anonymousCredential;
                        }
                        else if (!string.IsNullOrEmpty(pendingUser) && _credentials.TryGetValue(pendingUser, out var found) &&
                            (found.PasswordUtf8.Length == 0 || CryptographicOperations.FixedTimeEquals(found.PasswordUtf8, Encoding.UTF8.GetBytes(arg))))
                        {
                            cred = found;
                        }
                        if (cred is null)
                        {
                            await writer.WriteLineAsync("530 Login incorrect.");
                            pendingUser = null;
                            break;
                        }
                        var count = _accountConnections.AddOrUpdate(cred.Account.User, 1, (_, c) => c + 1);
                        if (count > cred.Account.MaxConnections)
                        {
                            _accountConnections.AddOrUpdate(cred.Account.User, 0, (_, c) => Math.Max(0, c - 1));
                            await writer.WriteLineAsync("421 Account connection limit reached.");
                            break;
                        }
                        authed = cred;
                        await writer.WriteLineAsync("230 Login successful.");
                        break;

                    case "QUIT":
                        await writer.WriteLineAsync("221 Goodbye.");
                        return;

                    case "NOOP":
                    case "OPTS":
                        await writer.WriteLineAsync("200 OK.");
                        break;

                    case "SYST":
                        await writer.WriteLineAsync("215 UNIX Type: L8");
                        break;

                    case "TYPE":
                        await writer.WriteLineAsync("200 Type set.");
                        break;

                    default:
                        if (authed is null) { await writer.WriteLineAsync("530 Please login with USER and PASS."); break; }
                        var localControlIp = (client.Client.LocalEndPoint as IPEndPoint)?.Address;
                        await HandleAuthedCommandAsync(cmd, arg, authed.Account, writer, ct,
                            () => currentDir, dir => currentDir = dir,
                            () => restartOffset, off => restartOffset = off,
                            () => renameFrom, rf => renameFrom = rf,
                            () => passiveListener, pl => { passiveListener?.Stop(); passiveListener = pl; },
                            nextPassivePort, protectData, localControlIp);
                        break;
                }
            }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally
        {
            passiveListener?.Stop();
            if (authed is not null)
                _accountConnections.AddOrUpdate(authed.Account.User, 0, (_, c) => Math.Max(0, c - 1));
            if (controlStream is SslStream s) await s.DisposeAsync();
        }
    }

    private async Task HandleAuthedCommandAsync(
        string cmd, string arg, FtpAccountOptions account, StreamWriter writer, CancellationToken ct,
        Func<string> getDir, Action<string> setDir,
        Func<long> getRestart, Action<long> setRestart,
        Func<string?> getRenameFrom, Action<string?> setRenameFrom,
        Func<TcpListener?> getPassive, Action<TcpListener?> setPassive,
        Func<int> nextPassivePort, bool protectData, IPAddress? localControlIp)
    {
        switch (cmd)
        {
            case "PWD":
            case "XPWD":
                await writer.WriteLineAsync($"257 \"{getDir()}\" is current directory.");
                break;

            case "CWD":
            {
                var targetVirtual = CombineVirtual(getDir(), arg);
                var resolved = ResolveSafe(account.Root, targetVirtual);
                if (resolved is null || !Directory.Exists(resolved))
                    await writer.WriteLineAsync("550 Directory not found.");
                else
                {
                    setDir(targetVirtual);
                    await writer.WriteLineAsync("250 Directory changed.");
                }
                break;
            }

            case "CDUP":
            {
                var parent = CombineVirtual(getDir(), "..");
                setDir(parent);
                await writer.WriteLineAsync("250 Directory changed.");
                break;
            }

            case "PASV":
            case "EPSV":
            {
#if ANDROID
                var pasvBind = IPAddress.Any;
#else
                var pasvBind = IPAddress.Loopback;
#endif
                TcpListener? listener = null;
                for (var attempt = 0; attempt < 10; attempt++)
                {
                    var p = nextPassivePort();
                    var candidate = new TcpListener(pasvBind, p);
                    if (OperatingSystem.IsWindows()) candidate.Server.ExclusiveAddressUse = true;
                    try { candidate.Start(); listener = candidate; break; }
                    catch { candidate.Stop(); }
                }
                if (listener is null) { await writer.WriteLineAsync("425 Cannot open passive connection."); break; }
                setPassive(listener);
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                if (cmd == "EPSV")
                {
                    await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{port}|)");
                }
                else
                {
                    var pasvIp = localControlIp is not null
                        ? (localControlIp.IsIPv4MappedToIPv6 ? localControlIp.MapToIPv4() : localControlIp)
                        : IPAddress.Loopback;
                    if (pasvIp.AddressFamily != AddressFamily.InterNetwork)
                        pasvIp = IPAddress.Loopback;
                    var ipBytes = pasvIp.GetAddressBytes();
                    await writer.WriteLineAsync($"227 Entering Passive Mode ({ipBytes[0]},{ipBytes[1]},{ipBytes[2]},{ipBytes[3]},{port >> 8},{port & 0xFF}).");
                }
                break;
            }

            case "REST":
                if (long.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out var off))
                {
                    setRestart(off);
                    await writer.WriteLineAsync($"350 Restarting at {off}.");
                }
                else await writer.WriteLineAsync("501 Invalid REST offset.");
                break;

            case "SIZE":
            {
                var path = ResolveSafe(account.Root, CombineVirtual(getDir(), arg));
                if (path is null || !File.Exists(path)) { await writer.WriteLineAsync("550 File not found."); break; }
                await writer.WriteLineAsync($"213 {new FileInfo(path).Length}");
                break;
            }

            case "LIST":
            case "NLST":
            {
                var target = string.IsNullOrWhiteSpace(arg) || arg.StartsWith('-') ? getDir() : CombineVirtual(getDir(), arg);
                var dirPath = ResolveSafe(account.Root, target);
                if (dirPath is null || !Directory.Exists(dirPath)) { await writer.WriteLineAsync("550 Directory not found."); break; }
                var passive = getPassive();
                if (passive is null) { await writer.WriteLineAsync("425 Use PASV or EPSV first."); break; }
                await writer.WriteLineAsync("150 Here comes the directory listing.");
                await using var dataConn = await AcceptDataAsync(passive, protectData, ct);
                setPassive(null);
                var sb = new StringBuilder();
                foreach (var entry in new DirectoryInfo(dirPath).EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) != 0 || entry.Name.StartsWith('.')) continue;
                    if (cmd == "NLST") sb.Append(entry.Name).Append("\r\n");
                    else
                    {
                        var isDir = entry is DirectoryInfo;
                        var size = isDir ? 0 : ((FileInfo)entry).Length;
                        sb.Append(isDir ? "drwxr-xr-x" : "-rw-r--r--")
                          .Append(" 1 owner group ")
                          .Append(size.ToString(CultureInfo.InvariantCulture).PadLeft(12))
                          .Append(' ')
                          .Append(entry.LastWriteTimeUtc.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture))
                          .Append(' ')
                          .Append(entry.Name)
                          .Append("\r\n");
                    }
                }
                var bytes = Encoding.UTF8.GetBytes(sb.ToString());
                await dataConn.Stream.WriteAsync(bytes, ct);
                await dataConn.Stream.FlushAsync(ct);
                await writer.WriteLineAsync("226 Directory send OK.");
                break;
            }

            case "RETR":
            {
                var filePath = ResolveForWrite(account.Root, CombineVirtual(getDir(), arg));
                if (filePath is null || !File.Exists(filePath)) { await writer.WriteLineAsync("550 File not found."); break; }
                var passive = getPassive();
                if (passive is null) { await writer.WriteLineAsync("425 Use PASV or EPSV first."); break; }
                var offset = getRestart();
                setRestart(0);
                await writer.WriteLineAsync("150 Opening data connection.");
                await using var dataConn = await AcceptDataAsync(passive, protectData, ct);
                setPassive(null);
                await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                if (offset > 0) fs.Seek(offset, SeekOrigin.Begin);
                await fs.CopyToAsync(dataConn.Stream, ct);
                await dataConn.Stream.FlushAsync(ct);
                await writer.WriteLineAsync("226 Transfer complete.");
                break;
            }

            case "STOR":
            case "APPE":
            {
                if (!account.Writable) { await writer.WriteLineAsync("550 Read-only account."); break; }
                var filePath = ResolveForWrite(account.Root, CombineVirtual(getDir(), arg));
                if (filePath is null) { await writer.WriteLineAsync("550 Invalid path."); break; }
                var parent = Path.GetDirectoryName(filePath);
                if (parent is null || !Directory.Exists(parent)) { await writer.WriteLineAsync("550 Parent directory not found."); break; }
                var passive = getPassive();
                if (passive is null) { await writer.WriteLineAsync("425 Use PASV or EPSV first."); break; }

                var offset = cmd == "APPE" && File.Exists(filePath) ? new FileInfo(filePath).Length : getRestart();
                setRestart(0);

                var quotaBytes = account.UploadQuotaMiB > 0 ? (long)account.UploadQuotaMiB * 1024 * 1024 : long.MaxValue;
                var usedBytes = DirectorySize(account.Root);
                if (usedBytes >= quotaBytes) { await writer.WriteLineAsync("552 Upload quota exceeded."); break; }

                await writer.WriteLineAsync("150 Ok to send data.");
                await using var dataConn = await AcceptDataAsync(passive, protectData, ct);
                setPassive(null);

                // Atomic upload: stage into a hidden temporary file in the same directory, then atomically rename on completion.
                var tempPath = Path.Combine(parent, $".pt-upload-{Guid.NewGuid():N}.tmp");
                var completed = false;
                try
                {
                    await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                    {
                        if (offset > 0 && File.Exists(filePath))
                        {
                            await using var existing = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                            var copyLimit = Math.Min(offset, existing.Length);
                            await CopyExactAsync(existing, fs, copyLimit, ct);
                        }
                        var buffer = new byte[65536];
                        long written = 0;
                        int read;
                        while ((read = await dataConn.Stream.ReadAsync(buffer, ct)) > 0)
                        {
                            if (usedBytes + written + read > quotaBytes)
                            {
                                await writer.WriteLineAsync("552 Upload quota exceeded.");
                                return;
                            }
                            await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                            written += read;
                        }
                    }
                    File.Move(tempPath, filePath, overwrite: true);
                    completed = true;
                    await writer.WriteLineAsync("226 Transfer complete.");
                }
                finally
                {
                    if (!completed && File.Exists(tempPath)) File.Delete(tempPath);
                }
                break;
            }

            case "DELE":
                if (!account.Writable) { await writer.WriteLineAsync("550 Read-only account."); break; }
                {
                    var path = ResolveForWrite(account.Root, CombineVirtual(getDir(), arg));
                    if (path is null || !File.Exists(path)) { await writer.WriteLineAsync("550 File not found."); break; }
                    File.Delete(path);
                    await writer.WriteLineAsync("250 File deleted.");
                }
                break;

            case "MKD":
                if (!account.Writable) { await writer.WriteLineAsync("550 Read-only account."); break; }
                {
                    var path = ResolveForWrite(account.Root, CombineVirtual(getDir(), arg));
                    if (path is null || Directory.Exists(path)) { await writer.WriteLineAsync("550 Cannot create directory."); break; }
                    Directory.CreateDirectory(path);
                    await writer.WriteLineAsync($"257 \"{arg}\" created.");
                }
                break;

            case "RMD":
                if (!account.Writable) { await writer.WriteLineAsync("550 Read-only account."); break; }
                {
                    var path = ResolveForWrite(account.Root, CombineVirtual(getDir(), arg));
                    if (path is null || !Directory.Exists(path) || path.Equals(account.Root, StringComparison.OrdinalIgnoreCase))
                    { await writer.WriteLineAsync("550 Cannot remove directory."); break; }
                    Directory.Delete(path, recursive: false);
                    await writer.WriteLineAsync("250 Directory removed.");
                }
                break;

            case "RNFR":
                if (!account.Writable) { await writer.WriteLineAsync("550 Read-only account."); break; }
                {
                    var path = ResolveForWrite(account.Root, CombineVirtual(getDir(), arg));
                    if (path is null || (!File.Exists(path) && !Directory.Exists(path))) { await writer.WriteLineAsync("550 Target not found."); break; }
                    setRenameFrom(path);
                    await writer.WriteLineAsync("350 Ready for RNTO.");
                }
                break;

            case "RNTO":
                if (!account.Writable) { await writer.WriteLineAsync("550 Read-only account."); break; }
                {
                    var from = getRenameFrom();
                    setRenameFrom(null);
                    var to = ResolveForWrite(account.Root, CombineVirtual(getDir(), arg));
                    if (from is null || to is null) { await writer.WriteLineAsync("503 Bad sequence of commands."); break; }
                    if (File.Exists(from)) File.Move(from, to, overwrite: false);
                    else if (Directory.Exists(from)) Directory.Move(from, to);
                    else { await writer.WriteLineAsync("550 Source not found."); break; }
                    await writer.WriteLineAsync("250 Rename successful.");
                }
                break;

            default:
                await writer.WriteLineAsync("502 Command not implemented.");
                break;
        }
    }

    private sealed class DataConnection(TcpClient client, Stream stream) : IAsyncDisposable
    {
        public Stream Stream { get; } = stream;
        public async ValueTask DisposeAsync()
        {
            if (Stream is SslStream s) await s.DisposeAsync();
            else await Stream.DisposeAsync();
            client.Dispose();
        }
    }

    private async Task<DataConnection> AcceptDataAsync(TcpListener listener, bool protectData, CancellationToken ct)
    {
        var client = await listener.AcceptTcpClientAsync(ct);
        listener.Stop();
        Stream stream = client.GetStream();
        if (protectData && _certificate is not null)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = false
            }, ct);
            stream = ssl;
        }
        return new DataConnection(client, stream);
    }

    private static string CombineVirtual(string currentDir, string target)
    {
        var raw = target.StartsWith('/') ? target : currentDir.TrimEnd('/') + "/" + target;
        var stack = new Stack<string>();
        foreach (var part in raw.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { if (stack.Count > 0) stack.Pop(); continue; }
            stack.Push(part);
        }
        return "/" + string.Join('/', stack.Reverse());
    }

    private static string? ResolveSafe(string root, string virtualPath)
    {
        try
        {
            var segments = virtualPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return root;
            return SharedFileAccess.Resolve(root, segments);
        }
        catch { return null; }
    }

    private static string? ResolveForWrite(string root, string virtualPath)
    {
        try
        {
            var segments = virtualPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return null;
            var parent = segments.Length == 1 ? root : SharedFileAccess.Resolve(root, segments[..^1]);
            var leaf = segments[^1];
            if (!SharedFileAccess.ValidName(leaf)) return null;
            var target = Path.Combine(parent, leaf);
            if ((File.Exists(target) || Directory.Exists(target)) && !SharedFileAccess.IsShareable(target)) return null;
            return target;
        }
        catch { return null; }
    }

    private static long DirectorySize(string root)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; } catch { }
        }
        return total;
    }

    private static async Task CopyExactAsync(Stream input, Stream output, long bytes, CancellationToken ct)
    {
        var buffer = new byte[65536];
        long remaining = bytes;
        while (remaining > 0)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (read <= 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _listener?.Stop();
        _listener = null;
        if (_acceptLoop is not null) { try { await _acceptLoop; } catch { } }
        _cts?.Dispose();
        _certificate?.Dispose();
        foreach (var cred in _credentials.Values) CryptographicOperations.ZeroMemory(cred.PasswordUtf8);
        _credentials.Clear();
    }
}
