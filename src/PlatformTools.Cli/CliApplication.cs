using System.Reflection;
using System.Text;
using System.Text.Json;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.Cli;

internal sealed class CliApplication(TextWriter output, TextWriter error,
    Func<IPublishedServiceRuntime>? publishFactory = null, Func<ClientConnectionService>? connectFactory = null)
{
    private readonly TextWriter _output = TextWriter.Synchronized(output);
    private readonly TextWriter _error = TextWriter.Synchronized(error);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public async Task<int> RunAsync(CliOptions options, CancellationToken cancellationToken)
    {
        if (options.Has("help") || (options.Command == "help" && !options.Has("version"))) { _output.WriteLine(Help); return 0; }
        if (options.Has("version") || options.Command == "version")
        {
            _output.WriteLine(typeof(CliApplication).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]); return 0;
        }
        switch (options.Command)
        {
            case "login":
                RequireCloudflared();
                _output.WriteLine("Open the authorization URL below in a browser on any computer. Keep this command running until authorization completes.");
                await new CloudflareLoginService(AppPaths.Current, CloudflaredExecutable.Path, openBrowser: _ => { })
                    .LoginAsync(line => _error.WriteLine(SafeText(line)), cancellationToken);
                _output.WriteLine("Cloudflare login saved."); return 0;
            case "doctor":
                _output.WriteLine($"Data: {AppPaths.Current.ConfigDirectory}");
                _output.WriteLine($"cloudflared: {CloudflaredExecutable.Path}");
                RequireCloudflared();
                _output.WriteLine(SafeText(await new CloudflaredManager().GetInstalledVersionAsync()));
                _output.WriteLine(File.Exists(AppPaths.Current.CertificatePath) ? "Login certificate: present (not remotely verified)" : "Login certificate: absent; run platform-tools login for named publishing.");
                return 0;
            case "inspect":
                _output.WriteLine(JsonSerializer.Serialize(await ReadProfileAsync(options), Json)); return 0;
            case "connect": return await ConnectAsync(options, cancellationToken);
            case "publish": return await PublishAsync(options, cancellationToken);
            default: throw new CliUsageException("Unknown command.");
        }
    }

    private async Task<int> PublishAsync(CliOptions options, CancellationToken cancellationToken)
    {
        var definition = options.Publication();
        // Validate everything before login checks, file writes or cloud mutations.
        if (options.Has("check")) { _output.WriteLine(JsonSerializer.Serialize(definition, Json)); return 0; }
        if (publishFactory is null) RequireCloudflared();
        if (!definition.IsQuick && !File.Exists(AppPaths.Current.CertificatePath)) throw new CliUsageException("Run platform-tools login before publishing a named tunnel.");
        var token = definition.ProtectedAccess ? Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN") : null;
        if (definition.ProtectedAccess && string.IsNullOrWhiteSpace(token)) throw new CliUsageException("Protected publishing requires CLOUDFLARE_API_TOKEN in the environment (Access: Apps and Policies Write). Do not pass it on the command line.");
        if (definition.ProtectedAccess) Environment.SetEnvironmentVariable("CLOUDFLARE_API_TOKEN", null);
        // Reserve the destination before creating cloud resources; never overwrite user files.
        using var export = options.Get("export") is { } path ? new ShareExport(path) : null;
        await using var runtime = publishFactory?.Invoke() ?? new PublishedServiceRuntime();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.LogReceived += (_, line) => Log(line);
        runtime.Exited += (_, code) => exited.TrySetResult(code);
        var address = await runtime.StartAsync(definition, token, cancellationToken);
        token = null;
        if (exited.Task.IsCompleted) throw new InvalidOperationException($"Tunnel exited ({await exited.Task}).");
        var profile = CreateProfile(definition, address);
        export?.Write(profile);
        _output.WriteLine($"Published: {SafeText(address)}");
        _output.WriteLine($"Share code: {profile.ToShareCode()}");
        _error.WriteLine("Tunnel registered; origin availability and application login are separate. Keep this process running. Ctrl+C stops the tunnel; named tunnel/DNS/Access resources are retained.");
        var exitCode = await exited.Task.WaitAsync(cancellationToken);
        throw new InvalidOperationException($"Tunnel exited unexpectedly ({exitCode}).");
    }

    private async Task<int> ConnectAsync(CliOptions options, CancellationToken cancellationToken)
    {
        var profile = await ReadProfileAsync(options);
        var port = options.Port(OperatingSystem.IsWindows() && profile.Protocol == "smb" ? 445 : profile.SuggestedLocalPort);
        if (options.Has("user") && profile.Protocol != "ssh") throw new CliUsageException("--user is only valid for SSH.");
        if (options.Has("share") && profile.Protocol != "smb") throw new CliUsageException("--share is only valid for SMB.");
        var command = ConnectionInstructions.Build(profile, port, options.Get("user"), options.Get("share"), OperatingSystem.IsWindows());
        if (ServiceProtocols.IsWeb(profile.Protocol)) { _output.WriteLine(SafeText(profile.Hostname)); return 0; }
        if (connectFactory is null) RequireCloudflared();
        await using var connection = connectFactory?.Invoke() ?? new ClientConnectionService();
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.LogReceived += (_, line) => Log(line);
        connection.Changed += (_, _) => { if (connection.State == ClientConnectionState.Failed) failed.TrySetResult(connection.Error); };
        if (options.Has("show-auth-url")) connection.AuthorizationUrlReceived += (_, url) => _error.WriteLine("Access authorization URL (private): " + SafeText(url));
        await connection.ConnectAsync(profile, port, cancellationToken);
        if (failed.Task.IsCompleted) throw new InvalidOperationException(await failed.Task);
        _output.WriteLine($"Local proxy ready: {ConnectionInstructions.Endpoint(port)}");
        _output.WriteLine(SafeText(command));
        _error.WriteLine(SafeText(ConnectionInstructions.Guidance(profile, OperatingSystem.IsWindows())));
        _error.WriteLine("Use another terminal/client for application login. Keep this process running; Ctrl+C disconnects.");
        throw new InvalidOperationException(await failed.Task.WaitAsync(cancellationToken));
    }

    internal static ShareProfile CreateProfile(PublishedServiceDefinition definition, string address)
    {
        // A fixed HTTP origin is exposed through an HTTPS public hostname.
        var protocol = ServiceProtocols.IsWeb(definition.Protocol) ? new Uri(address).Scheme : definition.Protocol;
        var profile = new ShareProfile(1, definition.Name, protocol, address, definition.SuggestedPort, definition.ProtectedAccess) { ClientPreset = definition.ClientPreset };
        return ShareProfile.Parse(profile.ToShareCode());
    }

    internal static async Task<ShareProfile> ReadProfileAsync(CliOptions options)
    {
        if (options.Has("file") == options.Has("code")) throw new CliUsageException("Provide exactly one of --file or --code.");
        if (options.Get("code") is { } code) return ShareProfile.Parse(code);
        await using var input = File.OpenRead(options.Required("file"));
        return ShareProfile.Parse(await ShareProfile.ReadFileContentAsync(input));
    }

    private static void RequireCloudflared()
    {
        if (!File.Exists(CloudflaredExecutable.Path)) throw new FileNotFoundException("cloudflared is missing. Use the bundled package, install it on PATH, or set --cloudflared /absolute/path/to/cloudflared.");
    }
    private void Log(string line) => _error.WriteLine(SafeText(ClientConnectionService.RedactLog(line)));
    internal static string SafeText(string value) => new(value.Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t').ToArray());

    internal const string Help = """
        Platform Tools CLI — publish and connect without a desktop

        platform-tools login
        platform-tools publish --url http://localhost:8080 [--quick] [--export web.ptlink]
        platform-tools publish --url ssh://localhost:22 --hostname ssh.example.com --tunnel my-ssh --export ssh.ptlink
        platform-tools connect --file ssh.ptlink --port 2222 --user alice [--show-auth-url]
        platform-tools inspect --file ssh.ptlink
        platform-tools doctor
        platform-tools --version

        Global: --data-dir PATH, --cloudflared PATH, --lang zh|en, --help
        publish: --name TEXT, --protocol http|https|ssh|rdp|smb|tcp, --url ADDRESS,
                 --quick OR --hostname HOST --tunnel NAME, --port CLIENT_PORT,
                 --preset mysql|postgresql|redis|sqlserver, --export FILE,
                 --protected --emails a@example.com,b@example.com [--account-id ID],
                 --check (validate and print configuration; no cloud changes)
        connect: exactly one of --file FILE / --code CODE, optional --port PORT,
                 --user SSH_USER, --share SMB_SHARE, --show-auth-url
        inspect: exactly one of --file FILE / --code CODE; prints validated JSON

        Access publishing reads CLOUDFLARE_API_TOKEN from the environment only.
        login prints a browser authorization link, usable on another computer.
        --show-auth-url prints private Access links for headless connections;
        use it only in a private terminal, not in shared logs.
        HTTP(S) connect prints the URL without launching a browser.
        SSH/RDP/SMB/TCP connect keeps a loopback proxy alive; use your own client.
        Ctrl+C / SIGTERM / SIGHUP stops child processes; cloud resources remain.
        Exit codes: 0 success/controlled stop, 1 runtime error, 2 usage error.
        """;

    private sealed class ShareExport : IDisposable
    {
        private readonly string _path;
        private readonly FileStream _stream;
        private bool _written;
        public ShareExport(string path)
        {
            _path = Path.GetFullPath(path);
            _stream = new FileStream(_path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        public void Write(ShareProfile profile)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(profile, Json));
            _stream.Write(bytes); _stream.Flush(true); _stream.Dispose(); _written = true;
        }
        public void Dispose()
        {
            _stream.Dispose();
            if (!_written) File.Delete(_path);
        }
    }
}
