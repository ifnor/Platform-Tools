using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

internal sealed record RcloneAsset(string Platform, long Size, string Sha256)
{
    public string FileName => $"rclone-v{RcloneDependency.Version}-{Platform}.zip";
    public Uri Url => GitHubTransfer.ReleaseAssetUrl("rclone/rclone", "v" + RcloneDependency.Version, FileName);
    public string BinaryName => Platform.StartsWith("windows-", StringComparison.Ordinal) ? "rclone.exe" : "rclone";
    public string EntryName => $"rclone-v{RcloneDependency.Version}-{Platform}/{BinaryName}";
}

internal sealed class RcloneDependency
{
    public const string Version = "1.75.1";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly GitHubTransfer _transfer;
    public RcloneAsset Asset { get; }
    public string DirectoryPath { get; }
    public string ExecutablePath => Path.Combine(DirectoryPath, Asset.BinaryName);
    public RcloneDependency(string? dataDirectory = null, HttpClient? client = null, RcloneAsset? asset = null)
    {
        Asset = asset ?? CurrentAsset();
        DirectoryPath = Path.Combine(dataDirectory ?? AppPaths.Current.ConfigDirectory, "dependencies", "rclone", Version, Asset.Platform);
        _transfer = new(client);
    }

    public static RcloneAsset CurrentAsset()
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "unsupported";
        var arch = RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => "amd64", Architecture.Arm64 => "arm64", _ => "unsupported" };
        return (os + "-" + arch) switch
        {
            "windows-amd64" => new("windows-amd64", 31488864, "200eb602c126d82aa38b51e0f6b9ae837473ff99b51278d3f6f837574c494d6e"),
            "windows-arm64" => new("windows-arm64", 28424328, "c3c6cd0424dd49076ad179c30c3f9e5cde2c004ec07ea9fe6911f23e32eafe0f"),
            "linux-amd64" => new("linux-amd64", 31470505, "982b5aa772841168f8e380f139e9e787b2a105403e32b94da8676a0e1c0a13ab"),
            "linux-arm64" => new("linux-arm64", 28640903, "03f2504174034b6d004152ed7369251c9a9ec1f7e0836eda420f5c7a5ec0dff9"),
            _ => throw new PlatformNotSupportedException("FTP 当前支持 Windows/Linux x64/ARM64 / FTP supports Windows/Linux x64/ARM64.")
        };
    }

    public async Task<bool> IsInstalledAsync(CancellationToken ct = default)
    {
        if (!File.Exists(ExecutablePath) || !File.Exists(Path.Combine(DirectoryPath, Asset.FileName))) return false;
        try
        {
            await using var archiveFile = File.OpenRead(Path.Combine(DirectoryPath, Asset.FileName));
            if (archiveFile.Length != Asset.Size || !Convert.ToHexString(await SHA256.HashDataAsync(archiveFile, ct)).Equals(Asset.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            archiveFile.Position = 0;
            using var archive = new ZipArchive(archiveFile, ZipArchiveMode.Read);
            var entry = BinaryEntry(archive, Asset);
            await using var expected = entry.Open();
            await using var installed = File.OpenRead(ExecutablePath);
            var expectedHash = await SHA256.HashDataAsync(expected, ct);
            var installedHash = await SHA256.HashDataAsync(installed, ct);
            return CryptographicOperations.FixedTimeEquals(expectedHash, installedHash);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return false; }
    }

    public async Task InstallAsync(CancellationToken ct = default, IProgress<string>? status = null)
    {
        await Gate.WaitAsync(ct);
        string? staging = null;
        try
        {
            if (await IsInstalledAsync(ct)) return;
            // Never replace a potentially running or locally modified installation silently.
            if (Directory.Exists(DirectoryPath)) throw new IOException("依赖目录校验失败，请移走该目录后重新安装 / Dependency integrity check failed; move aside this directory before reinstalling: " + DirectoryPath);
            var parent = Path.GetDirectoryName(DirectoryPath)!;
            Directory.CreateDirectory(parent);
            staging = Path.Combine(parent, ".install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var zip = Path.Combine(staging, Asset.FileName);
            await _transfer.DownloadAsync(Asset.Url, Asset.Url, null, zip, 64 * 1024 * 1024, Asset.Size, Asset.Sha256, null, deadline.Token, status);
            using (var archive = ZipFile.OpenRead(zip))
            {
                // Extract only the exact binary; never interpret arbitrary archive paths.
                var entry = BinaryEntry(archive, Asset);
                await using var input = entry.Open();
                await using var output = new FileStream(Path.Combine(staging, Asset.BinaryName), FileMode.CreateNew);
                await input.CopyToAsync(output, deadline.Token);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(staging, Asset.BinaryName), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, DirectoryPath);
            staging = null;
        }
        finally
        {
            try
            {
                if (staging is not null)
                {
                    // This private staging directory contains only the two explicitly created files.
                    foreach (var name in new[] { Asset.FileName, Asset.BinaryName }) File.Delete(Path.Combine(staging, name));
                    Directory.Delete(staging);
                }
            }
            finally { Gate.Release(); }
        }
    }

    public async Task UninstallAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true);
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Downloads and verifies a target asset into staging and atomically replaces the current installation,
    /// rolling back to the previous installation on failure or cancellation.
    /// </summary>
    public async Task UpgradeAsync(RcloneAsset targetAsset, CancellationToken ct = default, IProgress<string>? status = null)
    {
        await Gate.WaitAsync(ct);
        string? staging = null;
        string? backup = null;
        try
        {
            var parent = Path.GetDirectoryName(DirectoryPath)!;
            Directory.CreateDirectory(parent);
            staging = Path.Combine(parent, ".upgrade-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var zip = Path.Combine(staging, targetAsset.FileName);
            await _transfer.DownloadAsync(targetAsset.Url, targetAsset.Url, null, zip, 64 * 1024 * 1024, targetAsset.Size, targetAsset.Sha256, null, deadline.Token, status);
            using (var archive = ZipFile.OpenRead(zip))
            {
                var entry = BinaryEntry(archive, targetAsset);
                await using var input = entry.Open();
                await using var output = new FileStream(Path.Combine(staging, targetAsset.BinaryName), FileMode.CreateNew);
                await input.CopyToAsync(output, deadline.Token);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(staging, targetAsset.BinaryName), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ct.ThrowIfCancellationRequested();

            if (Directory.Exists(DirectoryPath))
            {
                backup = Path.Combine(parent, ".backup-" + Guid.NewGuid().ToString("N"));
                Directory.Move(DirectoryPath, backup);
            }
            try
            {
                Directory.Move(staging, DirectoryPath);
                staging = null;
                if (backup is not null && Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
                backup = null;
            }
            catch
            {
                if (backup is not null && Directory.Exists(backup) && !Directory.Exists(DirectoryPath))
                    Directory.Move(backup, DirectoryPath);
                throw;
            }
        }
        finally
        {
            try
            {
                if (staging is not null && Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
            finally { Gate.Release(); }
        }
    }

    private static ZipArchiveEntry BinaryEntry(ZipArchive zip, RcloneAsset asset)
    {
        var entries = zip.Entries.Where(e => e.FullName == asset.EntryName).ToArray();
        if (entries.Length != 1 || entries[0].Length is < 1 or > 256 * 1024 * 1024) throw new InvalidDataException("Invalid rclone archive.");
        return entries[0];
    }
}
