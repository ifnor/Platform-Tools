using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using AndroidX.Core.Content;

namespace PlatformTools.Android;

public sealed record AndroidReleaseInfo(
    string Version,
    string TagName,
    string Notes,
    string ApkAssetName,
    string ApkDownloadUrl,
    string? ChecksumsUrl,
    string HtmlUrl);

public static class AndroidAppUpdater
{
    public const string ReleasesPageUrl = "https://github.com/ifnor/Platform-Tools/releases";
    private const string LatestApiUrl = "https://api.github.com/repos/ifnor/Platform-Tools/releases/latest";

    private static readonly string[] MirrorPrefixes =
    [
        "",
        "https://gh-proxy.org/",
        "https://edgeone.gh-proxy.org/",
        "https://hk.gh-proxy.org/",
        "https://cdn.gh-proxy.org/"
    ];

    public static string CurrentVersion
    {
        get
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
            return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.3.20";
        }
    }

    public static async Task<AndroidReleaseInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        using var http = CreateClient(TimeSpan.FromSeconds(10));
        string? json = null;
        foreach (var prefix in MirrorPrefixes)
        {
            try
            {
                var url = string.IsNullOrEmpty(prefix) ? LatestApiUrl : prefix + LatestApiUrl;
                using var resp = await http.GetAsync(url, ct);
                if (resp.IsSuccessStatusCode)
                {
                    json = await resp.Content.ReadAsStringAsync(ct);
                    break;
                }
            }
            catch { }
        }
        if (string.IsNullOrWhiteSpace(json))
            throw new IOException("无法连接到 GitHub Releases，请检查网络或稍后重试。");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) return null;

        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var ver = tag.TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(ver)) return null;

        var htmlUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";

        string? apkName = null;
        string? apkUrl = null;
        string? checksumsUrl = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                var dl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                if (name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(dl))
                {
                    apkName = name;
                    apkUrl = dl;
                }
                else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(dl))
                {
                    checksumsUrl = dl;
                }
            }
        }
        if (apkName is null || apkUrl is null) return null;

        return new AndroidReleaseInfo(ver, tag, notes, apkName, apkUrl, checksumsUrl, htmlUrl);
    }

    public static bool IsNewerVersion(string latest, string current)
    {
        var l = ParseCoreVersion(latest);
        var c = ParseCoreVersion(current);
        return l > c;
    }

    private static Version ParseCoreVersion(string value)
    {
        var dash = value.IndexOf('-');
        var core = dash > 0 ? value[..dash] : value;
        return Version.TryParse(core, out var v) ? v : new Version(0, 0, 0);
    }

    public static async Task<string> DownloadAndVerifyApkAsync(
        AndroidReleaseInfo release,
        IProgress<double>? progress = null,
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        var cacheRoot = global::Android.App.Application.Context.CacheDir?.AbsolutePath
            ?? throw new IOException("无法访问应用缓存目录。");
        var updateDir = Path.Combine(cacheRoot, "updates");
        Directory.CreateDirectory(updateDir);
        var targetApk = Path.Combine(updateDir, release.ApkAssetName);

        string? expectedSha256 = null;
        if (!string.IsNullOrEmpty(release.ChecksumsUrl))
        {
            status?.Report("正在获取 SHA256 校验清单…");
            expectedSha256 = await FetchExpectedSha256Async(release.ChecksumsUrl, release.ApkAssetName, ct);
        }

        Exception? lastError = null;
        foreach (var prefix in MirrorPrefixes)
        {
            var channel = string.IsNullOrEmpty(prefix) ? "GitHub" : new Uri(prefix).Host;
            var url = string.IsNullOrEmpty(prefix) ? release.ApkDownloadUrl : prefix + release.ApkDownloadUrl;
            var tempFile = targetApk + ".part";
            try
            {
                status?.Report($"正在通过 {channel} 下载 {release.ApkAssetName}…");
                using var http = CreateClient(TimeSpan.FromMinutes(10));
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? -1L;
                await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[32 * 1024];
                    long downloaded = 0;
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                        downloaded += read;
                        if (total > 0)
                            progress?.Report(Math.Clamp(downloaded * 100.0 / total, 0, 100));
                    }
                }

                if (!string.IsNullOrEmpty(expectedSha256))
                {
                    status?.Report("正在校验 APK 完整性 (SHA256)…");
                    await using var fs = File.OpenRead(tempFile);
                    var actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
                    if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("APK SHA256 校验失败，已拒绝安装。");
                }

                File.Move(tempFile, targetApk, overwrite: true);
                progress?.Report(100);
                return targetApk;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex;
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            }
        }
        throw lastError ?? new IOException("所有下载通道均失败。");
    }

    public static void LaunchApkInstaller(string apkPath)
    {
        var context = global::Android.App.Application.Context;
        var javaFile = new Java.IO.File(apkPath);
        var uri = FileProvider.GetUriForFile(context, "com.ifnor.platformtools.fileprovider", javaFile);
        var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, "application/vnd.android.package-archive");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
        context.StartActivity(intent);
    }

    private static async Task<string?> FetchExpectedSha256Async(string checksumsUrl, string fileName, CancellationToken ct)
    {
        using var http = CreateClient(TimeSpan.FromSeconds(10));
        foreach (var prefix in MirrorPrefixes)
        {
            try
            {
                var url = string.IsNullOrEmpty(prefix) ? checksumsUrl : prefix + checksumsUrl;
                var text = await http.GetStringAsync(url, ct);
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && parts[^1].TrimStart('*').Equals(fileName, StringComparison.OrdinalIgnoreCase))
                        return parts[0].Trim().ToLowerInvariant();
                }
            }
            catch { }
        }
        return null;
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"PlatformTools-Android/{CurrentVersion}");
        return client;
    }
}
