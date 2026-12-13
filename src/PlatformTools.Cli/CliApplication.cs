using System.Reflection;
using System.Text;
using System.Text.Json;
using PlatformTools.App.Models;
using PlatformTools.App.Services;

namespace PlatformTools.Cli;

internal sealed class CliApplication(TextWriter output, TextWriter error,
    Func<IPublishedServiceRuntime>? publishFactory = null, Func<ClientConnectionService>? connectFactory = null,
    Func<string, SystemServiceProvider>? systemServiceFactory = null)
{
    private readonly TextWriter _output = TextWriter.Synchronized(output);
    private readonly TextWriter _error = TextWriter.Synchronized(error);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All) };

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
            case "service": return await ManageServiceAsync(options, cancellationToken);
            case "local-service": return await ManageLocalServiceAsync(options, cancellationToken);
            case "signal-server": return await RunSignalServerAsync(options, cancellationToken);
            case "ftp": return await ManageFtpAsync(options, cancellationToken);
            case "serve":
                var local = options.LocalService();
                if (options.Has("check")) { _output.WriteLine(JsonSerializer.Serialize(local, Json)); return 0; }
                await using (var service = new LocalHttpService())
                {
                    await service.StartAsync(local, cancellationToken);
                    _output.WriteLine($"Local service ready: {local.LocalAddress}");
                    _error.WriteLine("Loopback only. No generated pages or uploads. Publish this address separately when needed. Ctrl+C stops the service.");
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                return 0;
            default: throw new CliUsageException("Unknown command.");
        }
    }

    private async Task<int> RunSignalServerAsync(CliOptions options, CancellationToken ct)
    {
        var port = options.Port(9090);
        var bindRaw = options.Get("bind") ?? "127.0.0.1";
        if (!System.Net.IPAddress.TryParse(bindRaw, out var bindIp))
            throw new CliUsageException("Invalid --bind IP address.");
        await using var server = new PlatformTools.Core.RemoteControl.RemoteSignalingServer();
        await server.StartAsync(bindIp, port, ct);
        _output.WriteLine($"Signaling server listening: ws://{bindIp}:{server.BoundPort}/ws");
        _error.WriteLine("Press Ctrl+C to stop the signaling server.");
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { }
        return 0;
    }

    private async Task<int> ManageLocalServiceAsync(CliOptions options, CancellationToken ct)
    {
        var action = options.Get("action") ?? "list";
        if (action is not ("list" or "create" or "install" or "start" or "stop" or "status" or "logs" or "remove"))
            throw new CliUsageException("local-service --action must be list, create, install, start, stop, status, logs or remove.");
        await using var manager = LocalServiceManager.CreateDefault(AppPaths.Current.ConfigDirectory);
        if (manager.LoadError is not null) throw new InvalidOperationException(manager.LoadError);
        if (action == "list")
        {
            var items = new List<object>();
            foreach (var item in manager.Items)
            {
                var inspection = await manager.InspectAsync(item, ct);
                items.Add(new { item.Definition.Id, item.Definition.Name, item.Definition.Kind, item.Definition.ListenAddress,
                    Ownership = inspection.Ownership.ToString(), DependencyState = inspection.DependencyState.ToString(),
                    ServiceState = inspection.ServiceState.ToString(), inspection.Detail });
            }
            _output.WriteLine(JsonSerializer.Serialize(items, Json));
            return 0;
        }
        if (action == "create")
        {
            var kind = options.Required("type").ToLowerInvariant();
            var def = BuildLocalDefinition(options, kind);
            var saved = manager.Save(def);
            _output.WriteLine(JsonSerializer.Serialize(saved.Definition, Json));
            return 0;
        }
        var target = options.Get("id") ?? options.Required("name");
        var entry = manager.Find(target);
        switch (action)
        {
            case "status":
                var status = await manager.InspectAsync(entry, ct);
                _output.WriteLine(JsonSerializer.Serialize(new { entry.Definition.Id, entry.Definition.Name, entry.Definition.Kind,
                    Ownership = status.Ownership.ToString(), DependencyState = status.DependencyState.ToString(),
                    ServiceState = status.ServiceState.ToString(), status.Detail, status.Manifest }, Json));
                return 0;
            case "install":
                var plan = await manager.PlanInstallAsync(entry, ct);
                if (!options.Has("apply"))
                {
                    _output.WriteLine(JsonSerializer.Serialize(plan, Json));
                    _error.WriteLine("Dry run only. Supply --apply to install.");
                    return 2;
                }
                await manager.InstallAsync(entry, ct);
                _output.WriteLine($"Installed: {entry.Definition.Name} ({entry.DependencyState})");
                return 0;
            case "start":
                if (entry.Ownership == ProcessOwnership.SystemService && !options.Has("apply"))
                    throw new CliUsageException("Starting an OS system service requires --apply.");
                await manager.StartAsync(entry, ct);
                _output.WriteLine($"Started: {entry.Definition.Name} ({entry.Definition.ListenAddress})");
                if (entry.Ownership == ProcessOwnership.AppManaged)
                {
                    _error.WriteLine("App-managed local service running. Press Ctrl+C to stop.");
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { await manager.StopAsync(entry); }
                }
                return 0;
            case "stop":
                if (entry.Ownership == ProcessOwnership.SystemService && !options.Has("apply"))
                    throw new CliUsageException("Stopping an OS system service requires --apply.");
                await manager.StopAsync(entry, ct);
                _output.WriteLine($"Stopped: {entry.Definition.Name}");
                return 0;
            case "logs":
                _output.Write(entry.Log);
                return 0;
            case "remove":
                await manager.RemoveAsync(entry, ct);
                _output.WriteLine($"Removed: {entry.Definition.Name}");
                return 0;
            default: return 0;
        }
    }

    private static LocalServiceDefinition BuildLocalDefinition(CliOptions options, string kind)
    {
        var name = options.Required("name");
        if (kind is "http" or "https")
        {
            var port = options.Port(kind == "https" ? 8443 : 8787);
            return new LocalServiceDefinition
            {
                Name = name, Kind = kind, ListenAddress = $"{kind}://127.0.0.1:{port}",
                DocumentRoot = options.Get("root") ?? "",
                CertificatePath = options.Get("cert") ?? "",
                PrivateKeyPath = options.Get("key") ?? ""
            };
        }
        if (kind == "ftp")
        {
            var ftp = options.FtpService();
            return new LocalServiceDefinition { Name = name, Kind = "ftp", ListenAddress = $"ftp://127.0.0.1:{ftp.Port}", FtpOptions = ftp };
        }
        if (kind is "ssh" or "rdp")
        {
            var port = options.Port(kind == "ssh" ? 22 : 3389);
            return new LocalServiceDefinition { Name = name, Kind = kind, ListenAddress = $"{kind}://127.0.0.1:{port}" };
        }
        throw new CliUsageException("local-service --type must be http, https, ftp, ssh or rdp.");
    }

    private async Task<int> ManageFtpAsync(CliOptions options, CancellationToken ct)
    {
        var action = options.Get("action") ?? "status";
        if (action is not ("status" or "install" or "start")) throw new CliUsageException("ftp --action must be status, install or start; Ctrl+C stops a running instance.");
        if (action != "install" && options.Has("apply")) throw new CliUsageException("--apply is only valid for ftp install.");
        if (action != "start" && new[] { "root", "user", "port", "passive-ports", "writable", "check" }.Any(options.Has)) throw new CliUsageException("FTP configuration options require --action start.");
        var config = action == "start" ? options.FtpService() : null;
        if (options.Has("check")) { _output.WriteLine(JsonSerializer.Serialize(config, Json)); return 0; }
        if (action == "install" && !options.Has("apply"))
        {
            var asset = RcloneDependency.CurrentAsset();
            _output.WriteLine(JsonSerializer.Serialize(new { Version = RcloneDependency.Version, Source = asset.Url, asset.Sha256, asset.Size, License = "MIT", Impact = "Download verified dependency into app data. No OS service, account or firewall changes. Add --apply to install." }, Json));
            return 0;
        }
        var dependency = new RcloneDependency();
        if (action == "status") { _output.WriteLine(JsonSerializer.Serialize(new { Version = RcloneDependency.Version, Installed = await dependency.IsInstalledAsync(ct), dependency.ExecutablePath }, Json)); return 0; }
        if (action == "install")
        {
            await dependency.InstallAsync(ct, new Progress<string>(message => _error.WriteLine(SafeText(message))));
            _output.WriteLine("FTP dependency installed: rclone " + RcloneDependency.Version); return 0;
        }
        var password = Environment.GetEnvironmentVariable("PLATFORMTOOLS_FTP_PASSWORD") ?? "";
        Environment.SetEnvironmentVariable("PLATFORMTOOLS_FTP_PASSWORD", null);
        LocalFtpOptions.ValidatePassword(password);
        await using var service = new LocalFtpService();
        await service.StartAsync(config!, password, dependency, ct);
        password = "";
        _output.WriteLine($"Local FTP ready: ftp://127.0.0.1:{config!.Port}; passive {config.PassiveStart}-{config.PassiveEnd}; {(config.Writable ? "read/write" : "read-only")}");
        _error.WriteLine("Keep this process running. Ctrl+C stops FTP and active transfers. Single-port CF publishing is not supported.");
        await service.Completion.WaitAsync(ct);
        throw new IOException("FTP process exited unexpectedly; the service has stopped.");
    }

    private async Task<int> ManageServiceAsync(CliOptions options, CancellationToken cancellationToken)
    {
        var type = options.Get("type") ?? "ssh";
        if (type is not ("ssh" or "rdp")) throw new CliUsageException("service supports --type ssh or rdp.");
        var action = options.Get("action") ?? "status";
        if (action is not ("status" or "install" or "start" or "stop")) throw new CliUsageException("--action must be status, install, start or stop.");
        if (action == "status" && options.Has("apply")) throw new CliUsageException("--apply is not valid with status.");
        var runner = new SystemCommandRunner(interactiveElevation: false);
        SystemServiceProvider service = systemServiceFactory?.Invoke(type) ?? (type == "rdp" ? new SystemRdpService(runner) : new SystemSshService(runner));
        var status = await service.InspectAsync(cancellationToken);
        if (action == "status") { _output.WriteLine(JsonSerializer.Serialize(status, Json)); return status.Supported ? 0 : 1; }
        var operation = action switch { "install" => SystemServiceAction.Install, "start" => SystemServiceAction.Start, _ => SystemServiceAction.Stop };
        var plan = service.Plan(operation, status);
        _output.WriteLine(JsonSerializer.Serialize(new { Action = action, plan.Source, plan.Impact,
            Commands = plan.Commands.Select(command => new { command.Display, RequiresAdministrator = command.Elevated }) }, Json));
        if (!options.Has("apply")) { _error.WriteLine("Plan only. Add --apply from an administrator/root terminal to execute."); return 0; }
        _error.WriteLine("Executing OS service operation. Once started it will be awaited even if Ctrl+C is pressed; do not terminate the package manager.");
        _output.WriteLine(await service.ExecuteAsync(operation, line => _error.WriteLine(SafeText(line)), cancellationToken));
        return 0;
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
        var bytes = await ShareProfile.ReadFileBytesAsync(input);
        var password = Environment.GetEnvironmentVariable("PLATFORMTOOLS_PTLINK_PASSWORD");
        return ShareProfile.ParseBytes(bytes, password);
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
        platform-tools service --type ssh --action status
        platform-tools service --type ssh --action install [--apply]
        platform-tools service --type rdp --action status
        platform-tools ftp --action install [--apply]
        platform-tools ftp --action start --root /srv/ftp --user alice [--port 2121] [--passive-ports 30000-30009] [--writable]
          Password: PLATFORMTOOLS_FTP_PASSWORD environment variable (12+ characters); not saved. Loopback FTP only; FTPS is not supported.
        platform-tools serve --protocol http --port 8080 [--root /srv/site]
        platform-tools serve --protocol https --port 8443 --cert /secure/cert.pem --key /secure/key.pem [--root /srv/site]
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
        serve: --protocol http|https, --port PORT, --root DIRECTORY (optional),
               --cert PEM --key PEM (required for https), --check
               No directory listing or uploads. An empty service returns 204 at /.
        service: --type ssh|rdp, --action status|install|start|stop
                 Mutations print a plan unless --apply is supplied; admin/root required.
                 OS services keep running after this CLI exits. Existing OS accounts are used.
                 Windows RDP start requires NLA; stop denies NEW connections without logging off sessions.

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
            var password = Environment.GetEnvironmentVariable("PLATFORMTOOLS_PTLINK_PASSWORD");
            var bytes = profile.ToBinaryPtlink(password);
            _stream.Write(bytes); _stream.Flush(true); _stream.Dispose(); _written = true;
        }
        public void Dispose()
        {
            _stream.Dispose();
            if (!_written) File.Delete(_path);
        }
    }
}
