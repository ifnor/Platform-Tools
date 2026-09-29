using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;

namespace PlatformTools.App.Services;

public sealed record NamedTunnelResult(string TunnelId, string ConfigPath, string AccountId);

public sealed class NamedTunnelService : IAsyncDisposable
{
    private static readonly Regex TunnelIdPattern = new(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private Process? _process;
    public event EventHandler<string>? LogReceived;
    public event EventHandler<int>? Exited;
    public bool IsRunning => _process is { HasExited: false };

    public async Task<NamedTunnelResult> PrepareAsync(string name, string hostname, string serviceUrl, CancellationToken cancellationToken = default)
    {
        await StopAsync();
        var tunnelId = await FindTunnelIdAsync(name, cancellationToken);
        if (string.IsNullOrWhiteSpace(tunnelId))
        {
            var createOutput = await RunCommandAsync(["tunnel", "create", name], cancellationToken: cancellationToken);
            tunnelId = TunnelIdPattern.Match(createOutput).Value;
            if (string.IsNullOrWhiteSpace(tunnelId)) throw new InvalidOperationException("隧道已创建，但没有找到隧道 ID。");
        }

        await EnsureCredentialsAsync(tunnelId,
            AppPaths.Current.CredentialsDirectory,
            arguments => RunCommandAsync(arguments, logOutput: false, cancellationToken: cancellationToken));
        var (configPath, accountId) = CreateConfig(tunnelId, hostname, serviceUrl);
        await RunCommandAsync(["tunnel", "--config", configPath, "ingress", "validate"], cancellationToken: cancellationToken);
        await EnsureDnsRouteAsync(tunnelId, hostname,
            arguments => RunCommandAsync(arguments, cancellationToken: cancellationToken));

        return new NamedTunnelResult(tunnelId, configPath, accountId);
    }

    public async Task<NamedTunnelResult> CreateAndStartAsync(string name, string hostname, string serviceUrl)
    {
        var result = await PrepareAsync(name, hostname, serviceUrl);
        StartPrepared(result);
        return result;
    }

    public void StartPrepared(NamedTunnelResult result) => StartLongRunning(["tunnel", "--no-autoupdate", "--config", result.ConfigPath, "run", result.TunnelId]);

    internal static async Task EnsureDnsRouteAsync(string tunnelId, string hostname, Func<string[], Task<string>> runCommand)
    {
        try
        {
            // cloudflared treats an existing route to this same tunnel as success.
            await runCommand(["tunnel", "route", "dns", tunnelId, hostname]);
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("An A, AAAA, or CNAME record with that host already exists", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(RuntimeText.T(
                $"域名 {hostname} 已有 DNS 记录，无法绑定到当前隧道。请停止服务后编辑：改用未占用的子域名；若这是以前发布的服务，请填写原来的隧道名称。若要迁移此域名，请先在 Cloudflare DNS 中核对并将对应记录改为代理 CNAME，目标为 {tunnelId}.cfargotunnel.com，然后重试。原有 DNS 记录未被修改。",
                $"{hostname} already has a DNS record and cannot be assigned to this tunnel. Edit the stopped service to use an unused hostname, or use the original tunnel name for a previously published service. To migrate this hostname, review its record in Cloudflare DNS and change it to a proxied CNAME targeting {tunnelId}.cfargotunnel.com, then retry. Existing DNS records were not changed."), ex);
        }
    }

    private async Task<string?> FindTunnelIdAsync(string name, CancellationToken cancellationToken)
        => await FindTunnelIdAsync(name, arguments => RunCommandAsync(arguments, cancellationToken: cancellationToken));

    internal static async Task<string?> FindTunnelIdAsync(string name, Func<string[], Task<string>> runCommand)
    {
        try
        {
            var output = await runCommand(["tunnel", "list", "--name", name, "--output", "json"]);
            foreach (var item in ParseTunnelList(output))
                if (item.TryGetProperty("name", out var tunnelName) && string.Equals(tunnelName.GetString(), name, StringComparison.OrdinalIgnoreCase)
                    && item.TryGetProperty("id", out var id)) return id.GetString();
        }
        catch (JsonException) { throw new InvalidDataException("无法解析 Cloudflare 隧道列表，已停止启动；不会据此创建新隧道。"); }
        return null;
    }

    internal static JsonElement[] ParseTunnelList(string output)
    {
        using var json = JsonDocument.Parse(output);
        // cloudflared serializes an empty Go slice as null after a successful lookup.
        if (json.RootElement.ValueKind == JsonValueKind.Null) return [];
        if (json.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Cloudflare 隧道列表格式异常，已停止操作，请稍后重试。");
        var items = json.RootElement.EnumerateArray().ToArray();
        foreach (var item in items)
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                !Guid.TryParse(id.GetString(), out _))
                throw new InvalidDataException("Cloudflare 隧道列表内容异常，已停止操作，请稍后重试。");
        return items.Select(item => item.Clone()).ToArray();
    }

    public async Task StopAsync()
    {
        var process = _process; _process = null;
        if (process is null) return;
        try { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }

    internal static async Task EnsureCredentialsAsync(string tunnelId, string directory, Func<string[], Task<string>> runCommand)
    {
        if (!Guid.TryParse(tunnelId, out _)) throw new InvalidDataException("隧道 ID 无效。");
        var credentials = Path.Combine(directory, tunnelId + ".json");
        if (File.Exists(credentials)) return;

        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, tunnelId + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await runCommand(["tunnel", "token", "--cred-file", temporaryPath, tunnelId]);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(temporaryPath));
            var root = json.RootElement;
            if (!root.TryGetProperty("TunnelID", out var id) ||
                !Guid.TryParse(id.GetString(), out var recoveredId) || recoveredId != Guid.Parse(tunnelId) ||
                !root.TryGetProperty("AccountTag", out var account) || string.IsNullOrWhiteSpace(account.GetString()) ||
                !root.TryGetProperty("TunnelSecret", out var secret) || string.IsNullOrWhiteSpace(secret.GetString()))
                throw new InvalidDataException("隧道凭据无效。");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporaryPath, credentials, overwrite: false);
        }
        catch (Exception ex) when (ex is not CloudflareRateLimitException && ex is IOException or InvalidDataException or InvalidOperationException or JsonException or UnauthorizedAccessException)
        {
            // Do not propagate command output: it may contain a tunnel token.
            throw new InvalidOperationException("无法获取此隧道的运行凭据。请确认当前 Cloudflare 登录账户拥有该隧道；也可从原设备恢复凭据 JSON，或使用新的隧道名称创建隧道。");
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private async Task<string> RunCommandAsync(string[] arguments, bool logOutput = true, CancellationToken cancellationToken = default)
        => await CloudflareCommandThrottle.Current.RunAsync(() => RunCommandCoreAsync(arguments, logOutput, cancellationToken), cancellationToken);

    private async Task<string> RunCommandCoreAsync(string[] arguments, bool logOutput, CancellationToken cancellationToken)
    {
        var info = CreateStartInfo(arguments);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("无法启动 cloudflared。");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(cancellationToken); }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            await Task.WhenAll(stdoutTask, stderrTask);
        }
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (logOutput) { Receive(stdout); Receive(stderr); }
        if (process.ExitCode != 0) throw new InvalidOperationException((stdout + stderr).Trim());
        return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
    }

    private void StartLongRunning(string[] arguments)
    {
        _process = new Process { StartInfo = CreateStartInfo(arguments), EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => Receive(e.Data); _process.ErrorDataReceived += (_, e) => Receive(e.Data);
        var runningProcess = _process;
        _process.Exited += (_, _) => { if (ReferenceEquals(_process, runningProcess)) Exited?.Invoke(this, runningProcess.ExitCode); };
        if (!_process.Start()) throw new InvalidOperationException("无法运行命名隧道。");
        _process.BeginOutputReadLine(); _process.BeginErrorReadLine();
    }

    private ProcessStartInfo CreateStartInfo(string[] arguments)
    {
        var executable = CloudflaredExecutable.Path;
        if (!File.Exists(executable)) throw new FileNotFoundException("未找到 cloudflared。", executable);
        var info = new ProcessStartInfo { FileName = executable, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        AppPaths.Current.ConfigureCloudflared(info);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    private static (string ConfigPath, string AccountId) CreateConfig(string tunnelId, string hostname, string serviceUrl)
    {
        var credentials = Path.Combine(AppPaths.Current.CredentialsDirectory, tunnelId + ".json");
        if (!File.Exists(credentials)) throw new FileNotFoundException("没有找到隧道凭据，请重试发布以获取凭据。", credentials);
        using var credentialJson = JsonDocument.Parse(File.ReadAllText(credentials));
        var accountId = credentialJson.RootElement.TryGetProperty("AccountTag", out var tag) ? tag.GetString() : null;
        if (string.IsNullOrWhiteSpace(accountId)) throw new InvalidDataException("隧道凭据中缺少 Cloudflare Account ID。");
        var directory = Path.Combine(AppPaths.Current.TunnelsDirectory, tunnelId);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.yml");
        File.WriteAllText(path, BuildConfig(tunnelId, credentials, hostname, serviceUrl));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return (path, accountId);
    }

    internal static string BuildConfig(string tunnelId, string credentials, string hostname, string serviceUrl)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        return $"tunnel: {tunnelId}\ncredentials-file: {Quote(credentials)}\ningress:\n  - hostname: {Quote(hostname)}\n    service: {Quote(serviceUrl)}\n  - service: http_status:404\n";
    }

    private void Receive(string? line, StringBuilder? output = null) { if (string.IsNullOrWhiteSpace(line)) return; output?.AppendLine(line); LogReceived?.Invoke(this, line); }
    public async ValueTask DisposeAsync() => await StopAsync();
}
