using System.Net;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlatformTools.App.Services;

namespace PlatformTools.Tests;

public sealed class GitHubTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PlatformTools.TransferTests", Guid.NewGuid().ToString("N"));
    private static readonly Uri Metadata = new("https://api.github.com/repos/ifnor/Platform-Tools/releases/latest");
    private static readonly Uri AssetApi = new("https://api.github.com/repos/ifnor/Platform-Tools/releases/assets/10");
    private static readonly Uri Asset = new("https://github.com/ifnor/Platform-Tools/releases/download/v1.0.0/app.zip");
    private static readonly GitHubTransferOptions FastTimeouts = new(TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(60));
    public GitHubTransferTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task OriginSuccessDoesNotContactMirrors()
    {
        var handler = new Handler((_, _, _) => Task.FromResult(Json("{\"tag_name\":\"v1.0.0\"}")));
        Assert.Equal("v1.0.0", await Transfer(handler).GetJsonAsync(Metadata, null, root => root.GetProperty("tag_name").GetString(), default));
        Assert.Equal([Metadata.AbsoluteUri], handler.Urls);
    }

    [Fact]
    public async Task MetadataTimeoutAndErrorsReachTheFifthChannelInOrder()
    {
        var handler = new Handler(async (_, index, ct) =>
        {
            if (index == 0) await Task.Delay(Timeout.Infinite, ct);
            return index switch
            {
                1 => new(HttpStatusCode.BadGateway),
                2 => Json("<html>proxy landing page</html>"),
                3 => new(HttpStatusCode.TooManyRequests),
                _ => Json("{\"tag_name\":\"v1.0.0\"}")
            };
        });
        var statuses = new List<string>();
        Assert.Equal("v1.0.0", await Transfer(handler).GetJsonAsync(Metadata, null, root => root.GetProperty("tag_name").GetString(), default, new InlineProgress<string>(statuses.Add)));
        Assert.True(GitHubTransfer.Channels.Count >= 5);
        Assert.Equal(GitHubTransfer.Channels.Select(channel => (channel.Prefix ?? "") + Metadata.AbsoluteUri), handler.Urls);
        Assert.Equal(5, statuses.Count);
        Assert.All(handler.Tokens, token => Assert.Null(token));
    }

    [Fact]
    public async Task MetadataBodyStallFallsBack()
    {
        var handler = new Handler((_, index, _) => Task.FromResult(index == 0
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(Encoding.UTF8.GetBytes("{"))) }
            : Json("{\"ok\":true}")));
        Assert.True(await Transfer(handler).GetJsonAsync(Metadata, null, root => root.GetProperty("ok").GetBoolean(), default));
        Assert.Equal(2, handler.Urls.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task AuthenticatedRequestsNeverSendTokensToMirrors(HttpStatusCode code)
    {
        var handler = new Handler((_, _, _) => Task.FromResult(new HttpResponseMessage(code)));
        await Assert.ThrowsAsync<HttpRequestException>(() => Transfer(handler).GetJsonAsync(Metadata, "private-token", _ => true, default));
        Assert.Equal([Metadata.AbsoluteUri], handler.Urls);
        Assert.Equal(["private-token"], handler.Tokens);
    }

    [Fact]
    public async Task AuthenticatedHeaderTimeoutAlsoStopsWithoutMirror()
    {
        var handler = new Handler(async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return Json("{}"); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transfer(handler).GetJsonAsync(Metadata, "private-token", _ => true, default));
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task Origin404DoesNotProbeMirrorsForPotentiallyPrivateRepository()
    {
        var handler = new Handler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        await Assert.ThrowsAsync<HttpRequestException>(() => Transfer(handler).GetJsonAsync(Metadata, null, _ => true, default));
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task DownloadRetriesUsePublicAssetUrlAndDiscardBadPartialData()
    {
        var expected = Encoding.UTF8.GetBytes("verified archive content");
        var handler = new Handler((_, index, _) => Task.FromResult(index switch
        {
            0 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream([1, 2, 3])) },
            1 => Bytes(new byte[expected.Length]), // Correct length, wrong checksum.
            _ => Bytes(expected)
        }));
        var destination = Path.Combine(_root, "download");
        var progress = new List<double>();
        await Transfer(handler).DownloadAsync(AssetApi, Asset, null, destination, expected.Length, expected.Length, Hash(expected), new InlineProgress<double>(progress.Add), default);
        Assert.Equal(expected, File.ReadAllBytes(destination));
        Assert.Equal(AssetApi.AbsoluteUri, handler.Urls[0]);
        Assert.Equal(GitHubTransfer.Channels[1].Prefix + Asset.AbsoluteUri, handler.Urls[1]);
        Assert.Equal(3, progress.Count(value => value == 0));
        Assert.Equal(100, progress[^1]);
        Assert.Empty(Directory.GetFiles(_root, "*.partial"));
    }

    [Fact]
    public async Task SocketReadFailureFallsBackWithoutKeepingPrefix()
    {
        var expected = Encoding.UTF8.GetBytes("whole file");
        var handler = new Handler((_, index, _) => Task.FromResult(index == 0
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream([1], disconnected: true)) }
            : Bytes(expected)));
        var path = Path.Combine(_root, "download");
        await Transfer(handler).DownloadAsync(Asset, Asset, null, path, 100, expected.Length, Hash(expected), null, default);
        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public async Task UserCancellationStopsImmediatelyAndPreservesExistingFile()
    {
        using var stop = new CancellationTokenSource();
        var handler = new Handler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new StallingStream([1, 2, 3])) }));
        var path = Path.Combine(_root, "existing");
        await File.WriteAllTextAsync(path, "old file");
        var progress = new InlineProgress<double>(value => { if (value > 0) stop.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Transfer(handler).DownloadAsync(Asset, Asset, null, path, 100, null, null, progress, stop.Token));
        Assert.Single(handler.Urls);
        Assert.Equal("old file", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_root, "*.partial"));
    }

    [Fact]
    public async Task AllCorruptChannelsFailAndPreserveExistingFile()
    {
        var handler = new Handler((_, _, _) => Task.FromResult(Bytes([1, 2, 3])));
        var path = Path.Combine(_root, "existing");
        await File.WriteAllTextAsync(path, "old file");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Transfer(handler).DownloadAsync(Asset, Asset, null, path, 3, 3, Hash([4, 5, 6]), null, default));
        Assert.IsType<InvalidDataException>(failure.InnerException);
        Assert.Equal(5, handler.Urls.Count);
        Assert.Equal("old file", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_root, "*.partial"));
    }

    [Theory]
    [InlineData("https://example.com/file")]
    [InlineData("http://github.com/file")]
    [InlineData("https://user:secret@github.com/file")]
    [InlineData("https://api.github.com/file?token=secret")]
    public async Task RejectsUntrustedOrCredentialBearingSourceUrls(string url)
    {
        var handler = new Handler((_, _, _) => throw new Exception("Should not send"));
        await Assert.ThrowsAsync<ArgumentException>(() => Transfer(handler).GetJsonAsync(new Uri(url), null, _ => true, default));
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task AppMetadataAndChecksumAndPackageAllUseFallback()
    {
        var package = Encoding.UTF8.GetBytes("verified application package");
        const string name = "PlatformTools-1.0.0-win-x64-portable.zip";
        var handler = new Handler((request, _, _) =>
        {
            if (request.RequestUri!.Host == "api.github.com") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (request.RequestUri.AbsolutePath.EndsWith("/latest")) return Task.FromResult(Json(JsonSerializer.Serialize(new
            {
                tag_name = "v1.0.0", draft = false, prerelease = false, body = "test",
                assets = new[] { new { name, id = 10, size = package.Length, digest = "sha256:" + Hash(package) }, new { name = "SHA256SUMS.txt", id = 11, size = 200, digest = "" } }
            })));
            return Task.FromResult(request.RequestUri.AbsolutePath.EndsWith("SHA256SUMS.txt") ? Bytes(Encoding.UTF8.GetBytes(Hash(package) + "  " + name)) : Bytes(package));
        });
        var service = new AppUpdateService(new HttpClient(handler), _root, FastTimeouts);
        var release = await service.CheckAsync(null, default, "0.3.11", "win-x64");
        var download = await service.DownloadAsync(release!, null, null, default);
        Assert.Equal(package, await File.ReadAllBytesAsync(download.FilePath));
        Assert.Equal(6, handler.Urls.Count);
        Assert.Contains("/releases/download/v1.0.0/SHA256SUMS.txt", handler.Urls[3]);
        Assert.All(handler.Tokens, token => Assert.Null(token));
    }

    [Fact]
    public async Task MismatchedManifestCannotOverrideReleaseDigest()
    {
        var package = Encoding.UTF8.GetBytes("verified application package");
        var name = "PlatformTools-1.0.0-win-x64-portable.zip";
        var handler = new Handler((_, _, _) => Task.FromResult(Bytes(Encoding.UTF8.GetBytes(new string('0', 64) + "  " + name))));
        var service = new AppUpdateService(new HttpClient(handler), _root, FastTimeouts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadAsync(new("v1.0.0", "", name, 10, 11, package.Length, Hash(package)), null, null, default));
        Assert.Empty(Directory.GetFiles(_root, "*.zip", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloudflaredUsesPinnedVersionAndVerifiedFallbackBeforeReplacement(bool corrupt)
    {
        var binary = Encoding.UTF8.GetBytes("new cloudflared binary");
        var package = OperatingSystem.IsMacOS() ? TarGzip("cloudflared", binary) : binary;
        var target = Path.Combine(_root, "cloudflared");
        await File.WriteAllTextAsync(target, "original cloudflared");
        var handler = new Handler((request, _, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.Host is "api.github.com" or "github.com") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            if (uri.AbsolutePath.EndsWith("/latest")) return Task.FromResult(Json(JsonSerializer.Serialize(new
            {
                tag_name = "2026.9.3", assets = new[] { new { name = CloudflaredManager.GetAssetName(), size = package.Length, digest = "sha256:" + Hash(package) } }
            })));
            Assert.Contains("/releases/download/2026.9.3/", uri.AbsoluteUri);
            return Task.FromResult(Bytes(corrupt ? new byte[package.Length] : package));
        });
        var manager = new CloudflaredManager(new HttpClient(handler), target, FastTimeouts);
        Assert.Equal("2026.9.3", await manager.GetLatestVersionAsync());
        if (corrupt)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UpdateAsync());
            Assert.Equal("original cloudflared", await File.ReadAllTextAsync(target));
        }
        else
        {
            await manager.UpdateAsync();
            Assert.Equal(binary, await File.ReadAllBytesAsync(target));
        }
        Assert.Empty(Directory.GetDirectories(_root, "update-*"));
    }

    [Theory]
    [InlineData("cloudflared", true)]
    [InlineData("./cloudflared", true)]
    [InlineData("../cloudflared", false)]
    [InlineData("other", false)]
    public async Task MacArchiveExtractsOnlyTheExpectedBinary(string name, bool valid)
    {
        var binary = Encoding.UTF8.GetBytes("binary content");
        var archive = Path.Combine(_root, "download.tgz");
        var target = Path.Combine(_root, "extracted");
        await File.WriteAllBytesAsync(archive, TarGzip(name, binary));
        if (valid)
        {
            await CloudflaredManager.ExtractBinaryAsync(archive, target, default);
            Assert.Equal(binary, await File.ReadAllBytesAsync(target));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => CloudflaredManager.ExtractBinaryAsync(archive, target, default));
            Assert.False(File.Exists(target));
        }
    }

    [Fact]
    public async Task HtmlDownloadIsRejectedBeforeTryingAnotherChannel()
    {
        var package = Encoding.UTF8.GetBytes("verified file");
        var handler = new Handler((_, index, _) => Task.FromResult(index == 0
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>landing page</html>", Encoding.UTF8, "text/html") }
            : Bytes(package)));
        var target = Path.Combine(_root, "file");
        await Transfer(handler).DownloadAsync(Asset, Asset, null, target, 1024, package.Length, Hash(package), null, default);
        Assert.Equal(2, handler.Urls.Count);
        Assert.Equal(package, await File.ReadAllBytesAsync(target));
    }

    private static byte[] TarGzip(string name, byte[] binary)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        using (var data = new MemoryStream(binary))
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data });
        return output.ToArray();
    }

    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Bytes(byte[] value) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(value) };
    private static GitHubTransfer Transfer(Handler handler) => new(new HttpClient(handler), FastTimeouts);
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T> { public void Report(T value) => report(value); }
    private sealed class Handler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public List<string?> Tokens { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Urls.Count;
            Urls.Add(request.RequestUri!.AbsoluteUri); Tokens.Add(request.Headers.Authorization?.Parameter);
            return send(request, index, cancellationToken);
        }
    }
    private sealed class StallingStream(byte[] prefix, bool disconnected = false) : MemoryStream(prefix)
    {
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length) return await base.ReadAsync(buffer, cancellationToken);
            if (disconnected) throw new IOException("connection reset");
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
