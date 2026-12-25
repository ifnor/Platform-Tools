using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using PlatformTools.App.Models;
using PlatformTools.App.Services;
using PlatformTools.Cli;

namespace PlatformTools.Tests;

public sealed class LocalFtpTests
{
    [Theory]
    [InlineData("a\nb", 2121, 30000, 30009)]
    [InlineData("user with spaces", 2121, 30000, 30009)]
    [InlineData("user", 21, 30000, 30009)]
    [InlineData("user", 30000, 30000, 30009)]
    [InlineData("user", 2121, 30000, 30100)]
    [InlineData("user", 2121, 30009, 30000)]
    public void InvalidAuthAndPortRangesAreRejected(string user, int port, int start, int end)
        => Assert.Throws<ArgumentException>(() => new LocalFtpOptions(Path.GetTempPath(), user, port, start, end).Validate());

    [Fact]
    public void EmptyOrAnonymousUserEnablesAnonymousMode()
    {
        var empty = new LocalFtpOptions(Path.GetTempPath(), "").Validate();
        Assert.True(empty.IsAnonymous);
        var anon = new LocalFtpOptions(Path.GetTempPath(), "anonymous").Validate();
        Assert.True(anon.IsAnonymous);
        var info = LocalFtpService.BuildStartInfo(empty, "", "rclone");
        Assert.False(info.Environment.ContainsKey("RCLONE_USER"));
        Assert.False(info.Environment.ContainsKey("RCLONE_PASS"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("long-enough\npassword")]
    public void EmptyWeakAndControlCharacterPasswordsAreRejected(string password)
        => Assert.Throws<ArgumentException>(() => LocalFtpOptions.ValidatePassword(password));

    [Fact]
    public void UntestedFtpsConfigurationIsRejected()
    {
        Assert.Throws<CliUsageException>(() => CliOptions.Parse(["ftp", "--action", "start", "--cert", "cert.pem"]));
    }

    [Fact]
    public void LaunchUsesIsolatedLocalBackendAndCredentialsNeverAppearInArguments()
    {
        const string secret = "test-secret-do-not-log";
        var options = new LocalFtpOptions(Path.GetTempPath(), "alice");
        var info = LocalFtpService.BuildStartInfo(options, secret, "rclone");
        Assert.DoesNotContain(secret, string.Join(' ', info.ArgumentList));
        Assert.Equal(secret, info.Environment["RCLONE_PASS"]);
        Assert.Equal("alice", info.Environment["RCLONE_USER"]);
        Assert.Equal(new[] { "RCLONE_PASS", "RCLONE_USER" }, info.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).Order().ToArray());
        Assert.Contains(":local:" + options.Root, info.ArgumentList);
        Assert.Contains("127.0.0.1:2121", info.ArgumentList);
        Assert.Contains("30000-30010", info.ArgumentList);
        Assert.Contains("--read-only=true", info.ArgumentList);
        Assert.Contains("--copy-links=false", info.ArgumentList);
        Assert.Contains("--vfs-cache-mode=off", info.ArgumentList);
        Assert.False(info.UseShellExecute);
    }

    [Fact]
    public void SinglePassivePortIsAdaptedToTheDependencyExclusiveUpperBound()
    {
        var options = new LocalFtpOptions(Path.GetTempPath(), "alice", PassiveStart: 65535, PassiveEnd: 65535).Validate();
        Assert.Contains("65535-65536", LocalFtpService.BuildStartInfo(options, "test-password-123", "rclone").ArgumentList);
    }

    [Fact]
    public async Task FtpCheckDoesNotDownloadInspectOrNeedAPassword()
    {
        var output = new StringWriter();
        var app = new CliApplication(output, new StringWriter());
        Assert.Equal(0, await app.RunAsync(CliOptions.Parse(["ftp", "--action", "start", "--root", Path.GetTempPath(), "--user", "alice", "--check"]), default));
        Assert.Contains("\"Writable\": false", output.ToString());
        Assert.DoesNotContain("Password", output.ToString());
    }

    [Theory]
    [InlineData("ftp --action status --apply")]
    [InlineData("ftp --action restart")]
    [InlineData("ftp --action install --writable")]
    [InlineData("ftp --action status --check")]
    public async Task InvalidOperationsFailBeforeDependencyInitialization(string args)
        => await Assert.ThrowsAsync<CliUsageException>(() => new CliApplication(new StringWriter(), new StringWriter()).RunAsync(CliOptions.Parse(args.Split(' ')), default));

    [Fact]
    public void SinglePortCloudflarePublishingExplicitlyRejectsFtp()
    {
        var error = Assert.Throws<CliUsageException>(() => CliOptions.Parse(["publish", "--url", "ftp://localhost:2121"]).Publication());
        Assert.Contains("control and data", error.Message);
    }

    private sealed class DownloadHandler(byte[] archive) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        { Requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) }); }
    }

    [Fact]
    public async Task VerifiedInstallIsReusableAndDetectsChangedBinaryWithoutOverwritingIt()
    {
        using var zipData = new MemoryStream();
        using (var zip = new ZipArchive(zipData, ZipArchiveMode.Create, true))
        {
            using (var output = new StreamWriter(zip.CreateEntry("rclone-v1.75.1-windows-amd64/rclone.exe").Open()))
                output.Write("fake executable fixture - never executed");
            // An unrelated traversal entry must never be extracted.
            using var ignored = new StreamWriter(zip.CreateEntry("../../outside.txt").Open()); ignored.Write("ignore");
        }
        var bytes = zipData.ToArray();
        var root = Path.Combine(Path.GetTempPath(), "pt-ftp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var handler = new DownloadHandler(bytes);
            using var client = new HttpClient(handler);
            var asset = new RcloneAsset("windows-amd64", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
            var dependency = new RcloneDependency(root, client, asset);
            await dependency.InstallAsync();
            Assert.True(await dependency.IsInstalledAsync());
            Assert.False(File.Exists(Path.Combine(root, "dependencies", "rclone", "outside.txt")));
            await dependency.InstallAsync(); Assert.Equal(1, handler.Requests);
            await File.WriteAllTextAsync(dependency.ExecutablePath, "locally changed");
            Assert.False(await dependency.IsInstalledAsync());
            await Assert.ThrowsAsync<IOException>(() => dependency.InstallAsync());
            Assert.Equal("locally changed", await File.ReadAllTextAsync(dependency.ExecutablePath));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task BadArchiveHashNeverCreatesInstalledExecutable()
    {
        var root = Path.Combine(Path.GetTempPath(), "pt-ftp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var client = new HttpClient(new DownloadHandler([1, 2, 3]));
            var dependency = new RcloneDependency(root, client, new RcloneAsset("windows-amd64", 3, new string('0', 64)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => dependency.InstallAsync());
            Assert.False(Directory.Exists(dependency.DirectoryPath));
            Assert.Empty(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
