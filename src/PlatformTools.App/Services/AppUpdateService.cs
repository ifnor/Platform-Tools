using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

internal sealed record AppRelease(string Tag, string Notes, string AssetName, long AssetId, long ChecksumId, long Size, string? Sha256 = null);
internal sealed record AppUpdateDownload(AppRelease Release, string FilePath);

internal sealed class AppUpdateService(HttpClient? client = null, string? updateDirectory = null, GitHubTransferOptions? transferOptions = null)
{
    internal const string Repository = "ifnor/Platform-Tools";
    public const string ReleasesUrl = "https://github.com/" + Repository + "/releases";
    private const long MaxDownload = 512L * 1024 * 1024;
    private readonly GitHubTransfer _transfer = new(client, transferOptions);
    public static string CurrentVersion => typeof(AppUpdateService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
    public static string RuntimeId => (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + "-" + (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64");

    internal static bool IsNewer(string tag, string current)
    {
        var candidate = tag.TrimStart('v');
        if (!Regex.IsMatch(candidate, @"^\d+\.\d+\.\d+$")) return false;
        var local = current.Split('+')[0];
        if (!Version.TryParse(candidate, out var latest) || !Version.TryParse(local.Split('-')[0], out var installed)) return false;
        return latest > installed || latest == installed && local.Contains('-');
    }
    internal static string PackageName(string tag, string rid) => $"PlatformTools-{tag.TrimStart('v')}-{rid}" + (rid.StartsWith("win-", StringComparison.Ordinal) ? "-portable.zip" : rid.StartsWith("osx-", StringComparison.Ordinal) ? ".dmg" : ".AppImage");

    public Task<AppRelease?> CheckAsync(string? token, CancellationToken cancellationToken, string? currentVersion = null, string? runtimeId = null, IProgress<string>? status = null)
    {
        return _transfer.GetJsonAsync<AppRelease?>(new Uri("https://api.github.com/repos/" + Repository + "/releases/latest"), token, root =>
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tag_name", out var tagElement) || tagElement.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("draft", out var draft) || draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("assets", out var assetList) || assetList.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("更新通道返回的版本信息无效。");
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean() || !IsNewer(tag, currentVersion ?? CurrentVersion)) return null;
            var assetName = PackageName(tag, runtimeId ?? RuntimeId);
            var assets = assetList.EnumerateArray().ToArray();
            var packages = assets.Where(a => HasName(a, assetName)).ToArray();
            var manifests = assets.Where(a => HasName(a, "SHA256SUMS.txt")).ToArray();
            if (packages.Length != 1 || manifests.Length != 1) throw new InvalidDataException("发现新版本，但此平台的安装包或 SHA256SUMS.txt 缺失或重复，请稍后重试。");
            var asset = packages[0]; var checksums = manifests[0];
            var size = ReadPositiveInteger(asset, "size");
            if (size > MaxDownload) throw new InvalidDataException("更新包大小无效。");
            var digest = asset.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var sha256 = digest is not null && Regex.IsMatch(digest, "^sha256:[a-fA-F0-9]{64}$") ? digest[7..] : null;
            return new(tag, root.TryGetProperty("body", out var notes) && notes.ValueKind == JsonValueKind.String ? notes.GetString()! : "", assetName, ReadPositiveInteger(asset, "id"), ReadPositiveInteger(checksums, "id"), size, sha256);
            }, cancellationToken, status);
    }

    public async Task<AppUpdateDownload> DownloadAsync(AppRelease release, string? token, IProgress<double>? progress, CancellationToken cancellationToken, IProgress<string>? status = null)
    {
        if (Path.GetFileName(release.AssetName) != release.AssetName || release.AssetName.Contains('/') || release.AssetName.Contains('\\')
            || release.AssetName is "." or ".." || release.Size <= 0 || release.Size > MaxDownload)
            throw new InvalidDataException("更新文件名或大小无效。");
        var directory = Path.Combine(updateDirectory ?? Path.Combine(AppPaths.Current.ConfigDirectory, "updates"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var checksumPath = Path.Combine(directory, "SHA256SUMS.txt");
        var destination = Path.Combine(directory, release.AssetName);
        try
        {
            await _transfer.DownloadAsync(AssetApi(release.ChecksumId), GitHubTransfer.ReleaseAssetUrl(Repository, release.Tag, "SHA256SUMS.txt"), token,
                checksumPath, 1024 * 1024, null, null, null, cancellationToken, status, async (path, ct) =>
                {
                    var checksum = ReadChecksum(await File.ReadAllTextAsync(path, ct), release.AssetName);
                    if (release.Sha256 is not null && !checksum.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("校验清单与 GitHub 版本信息不一致。");
                });
            var expected = ReadChecksum(await File.ReadAllTextAsync(checksumPath, cancellationToken), release.AssetName);
            await _transfer.DownloadAsync(AssetApi(release.AssetId), GitHubTransfer.ReleaseAssetUrl(Repository, release.Tag, release.AssetName), token,
                destination, release.Size, release.Size, expected, progress, cancellationToken, status);
            return new(release, destination);
        }
        catch { File.Delete(destination); File.Delete(checksumPath); throw; }
    }
    internal static string ReadChecksum(string manifest, string assetName)
    {
        var matches = manifest.Split('\n').Select(l => Regex.Match(l.Trim(), @"^([0-9a-fA-F]{64})\s+\*?(.+)$"))
            .Where(m => m.Success && m.Groups[2].Value == assetName).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("无法确认更新包的 SHA256 校验值。");
        return matches[0].Groups[1].Value;
    }
    internal static async Task VerifyChecksumAsync(string path, string expected, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新包 SHA256 校验失败，已停止安装。");
    }
    private static Uri AssetApi(long id) => new("https://api.github.com/repos/" + Repository + "/releases/assets/" + id);
    private static bool HasName(JsonElement asset, string name) => asset.ValueKind == JsonValueKind.Object
        && asset.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == name;
    private static long ReadPositiveInteger(JsonElement asset, string name)
    {
        if (!asset.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var result) || result <= 0)
            throw new InvalidDataException("更新附件信息无效。");
        return result;
    }
}
