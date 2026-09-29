using System;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

public sealed class CloudflaredManager
{
    private const long MaxDownload = 128L * 1024 * 1024;
    private readonly GitHubTransfer _transfer;
    private readonly string? _executablePath;
    public CloudflaredManager(HttpClient? client = null) : this(client, null, null) { }
    internal CloudflaredManager(HttpClient? client, string? executablePath, GitHubTransferOptions? options)
    { _transfer = new(client, options); _executablePath = executablePath; }
    public string ExecutablePath => _executablePath ?? CloudflaredExecutable.Path;

    public async Task<string> GetInstalledVersionAsync()
    {
        if (!File.Exists(ExecutablePath)) return "未安装";
        var info = new ProcessStartInfo { FileName = ExecutablePath, UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        AppPaths.Current.ConfigureCloudflared(info);
        info.ArgumentList.Add("--version");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法读取 cloudflared 版本。");
        var output = await process.StandardOutput.ReadToEndAsync(); await process.WaitForExitAsync();
        return output.Trim();
    }

    public async Task<string> GetLatestVersionAsync(CancellationToken cancellationToken = default, IProgress<string>? status = null)
    {
        return (await GetReleaseAsync(cancellationToken, status)).Tag;
    }

    public async Task UpdateAsync(CancellationToken cancellationToken = default, IProgress<string>? status = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        var release = await GetReleaseAsync(ct, status);
        var directory = Path.GetDirectoryName(ExecutablePath)!;
        Directory.CreateDirectory(directory);
        var staging = Path.Combine(directory, "update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var download = Path.Combine(staging, release.Asset);
            var url = GitHubTransfer.ReleaseAssetUrl("cloudflare/cloudflared", release.Tag, release.Asset);
            await _transfer.DownloadAsync(url, url, null, download, MaxDownload, release.Size, release.Sha256, null, ct, status);
            var candidate = download;
            if (release.Asset.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            {
                candidate = Path.Combine(staging, "cloudflared");
                await ExtractBinaryAsync(download, candidate, ct);
            }
            ct.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(candidate, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.Move(candidate, ExecutablePath, overwrite: true);
        }
        finally { Directory.Delete(staging, recursive: true); }
    }

    private sealed record Release(string Tag, string Asset, long Size, string Sha256);
    private Task<Release> GetReleaseAsync(CancellationToken cancellationToken, IProgress<string>? status)
        => _transfer.GetJsonAsync(new Uri("https://api.github.com/repos/cloudflare/cloudflared/releases/latest"), null, root =>
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tag_name", out var tagValue)
                || tagValue.ValueKind != JsonValueKind.String || !Regex.IsMatch(tagValue.GetString() ?? "", @"^\d+\.\d+\.\d+$")
                || !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("cloudflared 版本信息无效。");
            var name = GetAssetName();
            var candidates = assets.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == name).ToArray();
            if (candidates.Length != 1) throw new InvalidDataException("cloudflared 更新附件缺失或重复。");
            var asset = candidates[0];
            if (!asset.TryGetProperty("size", out var sizeValue) || sizeValue.ValueKind != JsonValueKind.Number || !sizeValue.TryGetInt64(out var size)
                || size <= 0 || size > MaxDownload || !asset.TryGetProperty("digest", out var hash) || hash.ValueKind != JsonValueKind.String
                || !Regex.IsMatch(hash.GetString() ?? "", "^sha256:[a-fA-F0-9]{64}$"))
                throw new InvalidDataException("cloudflared 更新包缺少有效大小或 SHA256 信息，请稍后重试。");
            return new Release(tagValue.GetString()!, name, size, hash.GetString()![7..]);
        }, cancellationToken, status);

    internal static async Task ExtractBinaryAsync(string archivePath, string destination, CancellationToken cancellationToken)
    {
        await using var archive = File.OpenRead(archivePath);
        await using var gzip = new GZipStream(archive, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var found = false;
        while (await tar.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
        {
            if (entry.Name is not ("cloudflared" or "./cloudflared")) continue;
            if (found || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                || entry.Length <= 0 || entry.Length > MaxDownload || entry.DataStream is null)
                throw new InvalidDataException("cloudflared 压缩包内容无效。");
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await entry.DataStream.CopyToAsync(output, cancellationToken);
            found = true;
        }
        if (!found) throw new InvalidDataException("压缩包中没有 cloudflared 可执行文件。");
    }

    public static string GetAssetName() => (OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), System.Runtime.InteropServices.RuntimeInformation.OSArchitecture) switch
    {
        (true, _, _) => "cloudflared-windows-amd64.exe",
        (_, true, System.Runtime.InteropServices.Architecture.Arm64) => "cloudflared-darwin-arm64.tgz",
        (_, true, _) => "cloudflared-darwin-amd64.tgz",
        (_, _, System.Runtime.InteropServices.Architecture.Arm64) => "cloudflared-linux-arm64",
        _ => "cloudflared-linux-amd64"
    };

}
