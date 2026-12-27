using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.Tests;

public sealed class LocalHttpServiceTests : IDisposable
{
    private static int _nextTestPort = 41000 + Random.Shared.Next(0, 8000);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
    private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
    private PublishedServiceDefinition Definition(bool folder = true)
    {
        for (var i = 0; i < 32; i++)
        {
            var candidate = Interlocked.Increment(ref _nextTestPort);
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, candidate);
                probe.Start();
                probe.Stop();
                return new()
                {
                    Name = "HTTP service", LocalServiceKind = "http", SharedDirectory = folder ? _root : "",
                    LocalAddress = $"http://127.0.0.1:{candidate}"
                };
            }
            catch (SocketException) { }
        }
        return new()
        {
            Name = "HTTP service", LocalServiceKind = "http", SharedDirectory = folder ? _root : "",
            LocalAddress = $"http://127.0.0.1:{ClientConnectionService.SuggestAvailablePort()}"
        };
    }

    [Fact]
    public async Task ServesUserIndexAndAssets_WithoutGeneratingPagesOrAllowingUploads()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_root, "index.html"), "<h1>User content</h1>");
        await File.WriteAllTextAsync(Path.Combine(_root, "style.css"), "body {color:red}");
        await File.WriteAllTextAsync(Path.Combine(_root, "sub", "index.html"), "subdirectory");
        var definition = Definition();
        await using var service = new LocalHttpService();
        await service.StartAsync(definition, default);
        using var response = await _client.GetAsync(definition.LocalAddress);
        Assert.Equal("<h1>User content</h1>", await response.Content.ReadAsStringAsync());
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Null(response.Content.Headers.ContentDisposition);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
        using var css = await _client.GetAsync(definition.LocalAddress + "/style.css");
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        using var noRedirect = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        using var directory = await noRedirect.GetAsync(definition.LocalAddress + "/sub?q=1");
        Assert.Equal(HttpStatusCode.PermanentRedirect, directory.StatusCode);
        Assert.Equal("/sub/?q=1", directory.Headers.Location?.OriginalString);
        Assert.Equal("subdirectory", await _client.GetStringAsync(definition.LocalAddress + "/sub/"));
        using var post = await _client.PostAsync(definition.LocalAddress, new StringContent("upload"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [Fact]
    public async Task EmptyRootReturns204_AndDirectoryWithoutIndexReturns404_WithoutFailingStartup()
    {
        var empty = Definition(false);
        await using (var service = new LocalHttpService())
        {
            await service.StartAsync(empty, default);
            using var response = await _client.GetAsync(empty.LocalAddress);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "visible.txt"), "not a listing");
        var folder = Definition();
        await using var runtime = new PublishedServiceRuntime();
        await runtime.StartLocalAsync(folder, default);
        using var missing = await _client.GetAsync(folder.LocalAddress);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty(await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task FileNamesDecodeOnce_AndRangesHeadAndValidatorsWork()
    {
        Directory.CreateDirectory(_root);
        foreach (var name in new[] { "literal%20.txt", "literal%2F.txt", "中文 & #.txt" })
            await File.WriteAllTextAsync(Path.Combine(_root, name), name);
        await File.WriteAllTextAsync(Path.Combine(_root, "data.txt"), "0123456789");
        var definition = Definition();
        await using var service = new LocalHttpService();
        await service.StartAsync(definition, default);
        foreach (var name in new[] { "literal%20.txt", "literal%2F.txt", "中文 & #.txt" })
            Assert.Equal(name, await _client.GetStringAsync(definition.LocalAddress + "/" + Uri.EscapeDataString(name)));
        using var head = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, definition.LocalAddress + "/data.txt"));
        Assert.Equal(10, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        using var range = new HttpRequestMessage(HttpMethod.Get, definition.LocalAddress + "/data.txt");
        range.Headers.Range = new RangeHeaderValue(2, 5);
        range.Headers.IfRange = new RangeConditionHeaderValue(head.Headers.ETag!);
        using var response = await _client.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("2345", await response.Content.ReadAsStringAsync());
        await File.WriteAllTextAsync(Path.Combine(_root, "data.txt"), "replacement");
        using var stale = new HttpRequestMessage(HttpMethod.Get, definition.LocalAddress + "/data.txt");
        stale.Headers.Range = new RangeHeaderValue(2, 5);
        stale.Headers.IfRange = new RangeConditionHeaderValue(head.Headers.ETag!);
        using var changed = await _client.SendAsync(stale);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("replacement", await changed.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/.secret")]
    [InlineData("/%2e%2e%2fsecret.txt")]
    [InlineData("/..%5csecret.txt")]
    [InlineData("/data.txt:stream")]
    [InlineData("/CON")]
    public async Task RejectsHiddenTraversalAndSpecialPaths(string path)
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, ".secret"), "secret");
        var definition = Definition();
        await using var service = new LocalHttpService();
        await service.StartAsync(definition, default);
        using var response = await _client.GetAsync(definition.LocalAddress + path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task JunctionsAndLinkedRootsCannotExposeFiles()
    {
        Directory.CreateDirectory(_root);
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "secret");
        var link = Path.Combine(_root, "link");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
                info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-NonInteractive"); info.ArgumentList.Add("-Command");
                info.ArgumentList.Add("New-Item -ItemType Junction -Path $env:PT_TEST_LINK -Target $env:PT_TEST_TARGET -ErrorAction Stop | Out-Null");
                info.Environment["PT_TEST_LINK"] = link; info.Environment["PT_TEST_TARGET"] = outside;
                using var process = Process.Start(info)!;
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                Assert.True(process.ExitCode == 0, await error);
            }
            else Directory.CreateSymbolicLink(link, outside);
            var definition = Definition();
            await using var service = new LocalHttpService();
            await service.StartAsync(definition, default);
            using var response = await _client.GetAsync(definition.LocalAddress + "/link/secret.txt");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            await using var linked = new LocalHttpService();
            await Assert.ThrowsAsync<IOException>(() => linked.StartAsync(definition with { SharedDirectory = link }, default));
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }
    }

    [Fact]
    public async Task HttpsUsesTheSuppliedCertificate_AndDoesNotAcceptPlainHttp()
    {
        Directory.CreateDirectory(_root);
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var certPath = Path.Combine(_root, "cert.pem"); var keyPath = Path.Combine(_root, "key.pem");
        await File.WriteAllTextAsync(certPath, certificate.ExportCertificatePem());
        await File.WriteAllTextAsync(keyPath, rsa.ExportPkcs8PrivateKeyPem());
        var definition = Definition(false) with { Protocol = "https", LocalServiceKind = "https", CertificatePath = certPath, PrivateKeyPath = keyPath };
        definition = definition with { LocalAddress = definition.LocalAddress.Replace("http:", "https:") };
        await using var service = new LocalHttpService();
        await service.StartAsync(definition, default);
        using var handler = new HttpClientHandler { UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == certificate.Thumbprint };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        using var response = await client.GetAsync(definition.LocalAddress);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAsync(definition.LocalAddress));
        Assert.Throws<ArgumentException>(() => (definition with { SharedDirectory = _root }).NormalizeAndValidate([]));
    }

    [Fact]
    public async Task BusyPortFails_AndStopReleasesThePort()
    {
        var definition = Definition(false);
        await using (var service = new LocalHttpService())
        {
            await service.StartAsync(definition, default);
            await using var competitor = new LocalHttpService();
            await Assert.ThrowsAnyAsync<IOException>(() => competitor.StartAsync(definition, default));
        }
        using var listener = new TcpListener(IPAddress.Loopback, new Uri(definition.LocalAddress).Port);
        listener.Start();
        Assert.True(listener.Server.IsBound);
    }

    [Fact]
    public void DefinitionsRequireLoopbackAndAbsolutePaths()
    {
        Assert.Throws<ArgumentException>(() => (Definition() with { LocalAddress = "http://0.0.0.0:8787" }).NormalizeAndValidate([]));
        Assert.Throws<ArgumentException>(() => (Definition() with { Protocol = "ssh", LocalAddress = "ssh://127.0.0.1:22" }).NormalizeAndValidate([]));
        Assert.Throws<ArgumentException>(() => (Definition() with { SharedDirectory = "relative" }).NormalizeAndValidate([]));
        Assert.Equal(_root, Definition().NormalizeAndValidate([]).SharedDirectory);
    }

    public void Dispose()
    {
        _client.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
