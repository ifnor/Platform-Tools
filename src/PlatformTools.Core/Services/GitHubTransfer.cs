using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlatformTools.App.Services;

internal sealed record GitHubChannel(string Name, string? Prefix);
internal sealed record GitHubTransferOptions(TimeSpan MetadataTimeout, TimeSpan HeaderTimeout, TimeSpan ReadTimeout)
{
    public static GitHubTransferOptions Default { get; } = new(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15));
}

// Shared by application and cloudflared updates. Each retry owns a new request,
// response and temporary file; credentials never enter public mirror requests.
internal sealed class GitHubTransfer(HttpClient? client = null, GitHubTransferOptions? options = null)
{
    internal static IReadOnlyList<GitHubChannel> Channels { get; } = Array.AsReadOnly(new[]
    {
        new GitHubChannel("GitHub", null),
        new GitHubChannel("GH-Proxy", "https://gh-proxy.org/"),
        new GitHubChannel("GH-Proxy EdgeOne", "https://edgeone.gh-proxy.org/"),
        new GitHubChannel("GH-Proxy HK", "https://hk.gh-proxy.org/"),
        new GitHubChannel("GH-Proxy CDN", "https://cdn.gh-proxy.org/")
    });
    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _http = client ?? DefaultClient;
    private readonly GitHubTransferOptions _options = options ?? GitHubTransferOptions.Default;

    public Task<T> GetJsonAsync<T>(Uri uri, string? token, Func<JsonElement, T> parse, CancellationToken cancellationToken, IProgress<string>? status = null)
        => ExecuteAsync(uri, uri, token, async (request, attemptToken) =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
            deadline.CancelAfter(_options.MetadataTimeout);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            ValidateResponse(response);
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var data = new MemoryStream();
            var buffer = new byte[8192]; int count;
            while ((count = await ReadNetworkAsync(input, buffer, deadline.Token)) > 0)
            {
                if (data.Length + count > 4 * 1024 * 1024) throw new InvalidDataException("GitHub 版本信息过大。");
                data.Write(buffer, 0, count);
            }
            using var document = JsonDocument.Parse(data.ToArray());
            return parse(document.RootElement);
        }, cancellationToken, status);

    public async Task DownloadAsync(Uri origin, Uri publicUrl, string? token, string path, long limit, long? expectedSize,
        string? sha256, IProgress<double>? progress, CancellationToken cancellationToken, IProgress<string>? status = null,
        Func<string, CancellationToken, Task>? validate = null)
    {
        if (limit <= 0 || expectedSize is <= 0 || expectedSize > limit) throw new ArgumentOutOfRangeException(nameof(limit));
        if (sha256 is not null && !Regex.IsMatch(sha256, "^[a-fA-F0-9]{64}$")) throw new InvalidDataException("SHA256 校验值无效。");
        await ExecuteAsync(origin, publicUrl, token, async (request, attemptToken) =>
        {
            request.Headers.Accept.Clear();
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".partial";
            progress?.Report(0);
            try
            {
                using var headers = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
                headers.CancelAfter(_options.HeaderTimeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
                headers.CancelAfter(Timeout.InfiniteTimeSpan);
                ValidateResponse(response);
                if (response.Content.Headers.ContentLength is { } length && (length > limit || expectedSize is { } size && length != size))
                    throw new InvalidDataException("下载文件大小与版本信息不一致。");
                await using (var input = await response.Content.ReadAsStreamAsync(attemptToken))
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[81920]; long total = 0;
                    while (true)
                    {
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(attemptToken);
                        idle.CancelAfter(_options.ReadTimeout);
                        var count = await ReadNetworkAsync(input, buffer, idle.Token);
                        if (count == 0) break;
                        total += count;
                        if (total > limit) throw new InvalidDataException("下载文件超过预期大小。");
                        hash.AppendData(buffer, 0, count);
                        await output.WriteAsync(buffer.AsMemory(0, count), attemptToken);
                        progress?.Report(Math.Min(99, total * 100d / (expectedSize ?? limit)));
                    }
                    if (total == 0 || expectedSize is { } required && total != required) throw new InvalidDataException("下载文件不完整。");
                    if (sha256 is not null && !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("下载文件 SHA256 校验失败，已停止安装。");
                }
                if (validate is not null) await validate(temporary, attemptToken);
                attemptToken.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
                progress?.Report(100);
                return true;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }, cancellationToken, status);
    }

    private async Task<T> ExecuteAsync<T>(Uri origin, Uri publicUrl, string? token,
        Func<HttpRequestMessage, CancellationToken, Task<T>> operation, CancellationToken cancellationToken, IProgress<string>? status)
    {
        ValidateSource(origin); ValidateSource(publicUrl);
        var authenticated = !string.IsNullOrWhiteSpace(token);
        var count = authenticated ? 1 : Channels.Count;
        var failures = new List<string>();
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var channel = Channels[index];
            var uri = channel.Prefix is null ? origin : new Uri(channel.Prefix + publicUrl.AbsoluteUri);
            status?.Report(RuntimeText.T($"正在尝试更新通道 {index + 1}/{count}：{channel.Name}", $"Trying update channel {index + 1}/{count}: {channel.Name}"));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("PlatformTools", "1.0"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            if (authenticated) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token!.Trim());
            try { return await operation(request, cancellationToken); }
            catch (Exception ex) when (IsRetryable(ex, cancellationToken, index > 0))
            {
                if (authenticated) throw;
                var reason = ex is OperationCanceledException ? RuntimeText.T("超时", "timed out")
                    : ex is HttpRequestException http && http.StatusCode is { } code ? $"HTTP {(int)code}"
                    : RuntimeText.T("连接或内容校验失败", "connection or content validation failed");
                failures.Add(channel.Name + ": " + reason);
                if (index + 1 == count)
                    throw new InvalidOperationException(RuntimeText.T("所有更新通道均失败：", "All update channels failed: ") + string.Join("; ", failures), ex);
            }
        }
        throw new InvalidOperationException("No GitHub update channel is available.");
    }

    private static bool IsRetryable(Exception ex, CancellationToken cancellationToken, bool mirror)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        if (ex is OperationCanceledException or JsonException or InvalidDataException) return true;
        if (ex is HttpRequestException http)
            return http.StatusCode is null || http.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden
                || (int)http.StatusCode >= 500 || mirror && http.StatusCode == HttpStatusCode.NotFound;
        return false;
    }

    private static async Task<int> ReadNetworkAsync(Stream input, byte[] buffer, CancellationToken cancellationToken)
    {
        try { return await input.ReadAsync(buffer, cancellationToken); }
        catch (IOException ex) { throw new HttpRequestException("下载连接中断。", ex); }
    }

    private static void ValidateSource(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || uri.Host is not ("github.com" or "api.github.com") || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Only credential-free GitHub HTTPS source URLs can use update channels.");
    }
    private static void ValidateResponse(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(response.StatusCode == HttpStatusCode.NotFound
                ? "没有找到正式发布版本或文件；私有仓库请检查 GitHub Token 权限。"
                : $"GitHub 更新请求失败（HTTP {(int)response.StatusCode}）。", null, response.StatusCode);
        if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
            throw new InvalidDataException("更新通道返回了网页，未获得有效文件。");
    }

    internal static Uri ReleaseAssetUrl(string repository, string tag, string name)
    {
        if (!Regex.IsMatch(repository, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$") || string.IsNullOrWhiteSpace(tag)
            || string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\') || name is "." or "..")
            throw new ArgumentException("Invalid GitHub release asset.");
        return new Uri($"https://github.com/{repository}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}");
    }
}
