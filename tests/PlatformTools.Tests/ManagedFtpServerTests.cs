using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.Tests;

public sealed class ManagedFtpServerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MultiAccount_Quota_AtomicUpload_Resume_And_ConnectionLimit_Work()
    {
        var roDir = Path.Combine(_root, "ro");
        var rwDir = Path.Combine(_root, "rw");
        Directory.CreateDirectory(roDir);
        Directory.CreateDirectory(rwDir);
        await File.WriteAllTextAsync(Path.Combine(roDir, "readme.txt"), "hello-ro");

        var port = ClientConnectionService.SuggestAvailablePort();
        var passiveStart = ClientConnectionService.SuggestAvailablePort();
        var options = new LocalFtpOptions(roDir, "alice", port, passiveStart, Math.Min(65535, passiveStart + 20), Writable: false,
            MaxConnections: 8, UploadQuotaMiB: 1,
            Accounts:
            [
                new FtpAccountOptions("alice", roDir, Writable: false, UploadQuotaMiB: 1, MaxConnections: 1),
                new FtpAccountOptions("bob", rwDir, Writable: true, UploadQuotaMiB: 1, MaxConnections: 4)
            ]);

        await using var server = new ManagedFtpServer();
        await server.StartAsync(options, new Dictionary<string, string>
        {
            ["alice"] = "alice-password-1234",
            ["bob"] = "bob-password-123456"
        });

        // 1. Alice: read-only, connection limit = 1
        using var alice1 = new TcpClient();
        await alice1.ConnectAsync(IPAddress.Loopback, port);
        using var r1 = new StreamReader(alice1.GetStream(), Encoding.UTF8, leaveOpen: true);
        using var w1 = new StreamWriter(alice1.GetStream(), new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
        Assert.StartsWith("220", await r1.ReadLineAsync());
        await w1.WriteLineAsync("USER alice");
        Assert.StartsWith("331", await r1.ReadLineAsync());
        await w1.WriteLineAsync("PASS alice-password-1234");
        Assert.StartsWith("230", await r1.ReadLineAsync());

        // Second concurrent connection for Alice must be rejected with 421.
        using (var alice2 = new TcpClient())
        {
            await alice2.ConnectAsync(IPAddress.Loopback, port);
            using var r2 = new StreamReader(alice2.GetStream(), Encoding.UTF8, leaveOpen: true);
            using var w2 = new StreamWriter(alice2.GetStream(), new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            await r2.ReadLineAsync();
            await w2.WriteLineAsync("USER alice");
            await r2.ReadLineAsync();
            await w2.WriteLineAsync("PASS alice-password-1234");
            Assert.StartsWith("421", await r2.ReadLineAsync());
        }

        // Alice cannot upload (550 Read-only account).
        await w1.WriteLineAsync("EPSV");
        var epsv = await r1.ReadLineAsync();
        Assert.StartsWith("229", epsv);
        await w1.WriteLineAsync("STOR nope.txt");
        Assert.StartsWith("550", await r1.ReadLineAsync());

        // 2. Bob: writable, atomic upload, resume (APPE), and quota limit (1 MiB)
        using var bob = new TcpClient();
        await bob.ConnectAsync(IPAddress.Loopback, port);
        using var rb = new StreamReader(bob.GetStream(), Encoding.UTF8, leaveOpen: true);
        using var wb = new StreamWriter(bob.GetStream(), new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
        await rb.ReadLineAsync();
        await wb.WriteLineAsync("USER bob"); await rb.ReadLineAsync();
        await wb.WriteLineAsync("PASS bob-password-123456"); Assert.StartsWith("230", await rb.ReadLineAsync());

        // Upload "hello" via STOR
        await UploadAsync(wb, rb, "STOR", "data.txt", "hello"u8.ToArray(), null);
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(rwDir, "data.txt")));

        // Resume/append " world" via APPE
        await UploadAsync(wb, rb, "APPE", "data.txt", " world"u8.ToArray(), null);
        Assert.Equal("hello world", await File.ReadAllTextAsync(Path.Combine(rwDir, "data.txt")));

        // Exceed 1 MiB quota
        var tooBig = new byte[1024 * 1024 + 1024];
        await wb.WriteLineAsync("EPSV");
        var dataPort = ParseEpsvPort((await rb.ReadLineAsync())!);
        await wb.WriteLineAsync("STOR big.bin");
        Assert.StartsWith("150", await rb.ReadLineAsync());
        using (var dataClient = new TcpClient())
        {
            await dataClient.ConnectAsync(IPAddress.Loopback, dataPort);
            await dataClient.GetStream().WriteAsync(tooBig);
        }
        Assert.StartsWith("552", await rb.ReadLineAsync());
        Assert.False(File.Exists(Path.Combine(rwDir, "big.bin")));
    }

    [Fact]
    public async Task ExplicitFtps_AuthTls_Pbsz0_ProtP_And_EncryptedDataChannel_Succeed()
    {
        Directory.CreateDirectory(_root);
        var ftpDir = Path.Combine(_root, "ftps-root");
        Directory.CreateDirectory(ftpDir);

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certPath = Path.Combine(_root, "ftps.crt");
        var keyPath = Path.Combine(_root, "ftps.key");
        await File.WriteAllTextAsync(certPath, cert.ExportCertificatePem());
        await File.WriteAllTextAsync(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        var port = ClientConnectionService.SuggestAvailablePort();
        var passiveStart = ClientConnectionService.SuggestAvailablePort();
        var options = new LocalFtpOptions(ftpDir, "alice", port, passiveStart, Math.Min(65535, passiveStart + 20), Writable: true,
            EnableFtps: true, CertificatePath: certPath, PrivateKeyPath: keyPath);

        await using var server = new ManagedFtpServer();
        await server.StartAsync(options, new Dictionary<string, string> { ["alice"] = "alice-ftps-secret-123" });

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        Stream stream = tcp.GetStream();
        var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

        Assert.StartsWith("220", await reader.ReadLineAsync());
        await writer.WriteLineAsync("AUTH TLS");
        Assert.StartsWith("234", await reader.ReadLineAsync());

        var ssl = new SslStream(stream, leaveInnerStreamOpen: false, (_, presented, _, _) => presented?.GetCertHashString() == cert.GetCertHashString());
        await ssl.AuthenticateAsClientAsync("localhost");
        reader = new StreamReader(ssl, Encoding.UTF8, leaveOpen: true);
        writer = new StreamWriter(ssl, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

        await writer.WriteLineAsync("PBSZ 0");
        Assert.StartsWith("200", await reader.ReadLineAsync());
        await writer.WriteLineAsync("PROT P");
        Assert.StartsWith("200", await reader.ReadLineAsync());

        await writer.WriteLineAsync("USER alice");
        Assert.StartsWith("331", await reader.ReadLineAsync());
        await writer.WriteLineAsync("PASS alice-ftps-secret-123");
        Assert.StartsWith("230", await reader.ReadLineAsync());

        await UploadAsync(writer, reader, "STOR", "secret.txt", "encrypted-payload"u8.ToArray(), cert);
        Assert.Equal("encrypted-payload", await File.ReadAllTextAsync(Path.Combine(ftpDir, "secret.txt")));
        await ssl.DisposeAsync();
    }

    private static async Task UploadAsync(StreamWriter writer, StreamReader reader, string cmd, string name, byte[] payload, X509Certificate2? ftpsCert)
    {
        await writer.WriteLineAsync("EPSV");
        var port = ParseEpsvPort((await reader.ReadLineAsync())!);
        await writer.WriteLineAsync($"{cmd} {name}");
        Assert.StartsWith("150", await reader.ReadLineAsync());
        using (var data = new TcpClient())
        {
            await data.ConnectAsync(IPAddress.Loopback, port);
            Stream ds = data.GetStream();
            if (ftpsCert is not null)
            {
                var ssl = new SslStream(ds, leaveInnerStreamOpen: true, (_, presented, _, _) => presented?.GetCertHashString() == ftpsCert.GetCertHashString());
                await ssl.AuthenticateAsClientAsync("localhost");
                ds = ssl;
            }
            await ds.WriteAsync(payload);
            await ds.FlushAsync();
            if (ds is SslStream s) { await s.ShutdownAsync(); await s.DisposeAsync(); }
            data.Client.Shutdown(SocketShutdown.Send);
            Assert.StartsWith("226", await reader.ReadLineAsync());
        }
    }

    private static int ParseEpsvPort(string line)
    {
        var start = line.IndexOf("(|||", StringComparison.Ordinal);
        var end = line.IndexOf("|)", StringComparison.Ordinal);
        return int.Parse(line[(start + 4)..end]);
    }

    [Fact]
    public async Task AnonymousFtp_EmptyUserAndPassword_AllowsLoginAndRead()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "hello.txt"), "anon-ok");

        var port = ClientConnectionService.SuggestAvailablePort();
        var passiveStart = ClientConnectionService.SuggestAvailablePort();
        var options = new LocalFtpOptions(_root, "", port, passiveStart, Math.Min(65535, passiveStart + 10), Writable: false);

        await using var server = new ManagedFtpServer();
        await server.StartAsync(options, new Dictionary<string, string>());

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        using var reader = new StreamReader(tcp.GetStream(), Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(tcp.GetStream(), new UTF8Encoding(false), leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };

        Assert.StartsWith("220", await reader.ReadLineAsync());
        await writer.WriteLineAsync("USER anonymous");
        Assert.StartsWith("331", await reader.ReadLineAsync());
        await writer.WriteLineAsync("PASS");
        Assert.StartsWith("230", await reader.ReadLineAsync());
        await writer.WriteLineAsync("SIZE hello.txt");
        Assert.StartsWith("213 7", await reader.ReadLineAsync());
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
}
