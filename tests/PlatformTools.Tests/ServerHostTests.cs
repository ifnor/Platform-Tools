using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.Tasks;
using PlatformTools.Core.RemoteControl;
using PlatformTools.Server;

namespace PlatformTools.Tests;

public sealed class ServerHostTests
{
    [Fact]
    public void ServerOptions_Parse_HandlesDefaultsFlagsAndEnvironment()
    {
        var defaults = ServerOptions.Parse([], _ => null);
        Assert.Equal(IPAddress.Any, defaults.BindAddress);
        Assert.Equal(9090, defaults.Port);
        Assert.Equal(3478, defaults.StunPort);
        Assert.True(defaults.EnableStun);
        Assert.Null(defaults.AccessToken);

        var env = new Dictionary<string, string?>
        {
            ["PT_SERVER_HOST"] = "127.0.0.1",
            ["PT_SERVER_PORT"] = "19090",
            ["PT_STUN_PORT"] = "0",
            ["PT_SERVER_TOKEN"] = "env-secret"
        };
        var fromEnv = ServerOptions.Parse([], k => env.GetValueOrDefault(k));
        Assert.Equal(IPAddress.Loopback, fromEnv.BindAddress);
        Assert.Equal(19090, fromEnv.Port);
        Assert.False(fromEnv.EnableStun);
        Assert.Equal("env-secret", fromEnv.AccessToken);

        var fromArgs = ServerOptions.Parse(["--listen", "[::]:8443", "--stun-port", "3479", "--token", "cli-secret"], _ => null);
        Assert.Equal(IPAddress.IPv6Any, fromArgs.BindAddress);
        Assert.Equal(8443, fromArgs.Port);
        Assert.Equal(3479, fromArgs.StunPort);
        Assert.True(fromArgs.EnableStun);
        Assert.Equal("cli-secret", fromArgs.AccessToken);

        Assert.Throws<ArgumentException>(() => ServerOptions.Parse(["--unknown"], _ => null));
        Assert.Throws<ArgumentException>(() => ServerOptions.Parse(["--port", "99999"], _ => null));
    }

    [Fact]
    public async Task StunUdpServer_RespondsToRfc5389BindingRequest()
    {
        await using var stunServer = new StunUdpServer();
        stunServer.Start(IPAddress.Loopback, 0);
        Assert.True(stunServer.BoundPort > 0);

        using var clientUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var clientPort = ((IPEndPoint)clientUdp.Client.LocalEndPoint!).Port;
        var discovered = await StunClient.DiscoverPublicEndpointAsync(
            clientUdp,
            [$"127.0.0.1:{stunServer.BoundPort}"],
            timeoutMs: 2000);

        Assert.NotNull(discovered);
        Assert.Equal(IPAddress.Loopback, discovered!.Address);
        Assert.Equal(clientPort, discovered.Port);
    }

    [Fact]
    public async Task RemoteSignalingServer_WithAccessToken_EnforcesTokenAndServesHealthz()
    {
        var root = Path.Combine(Path.GetTempPath(), "pt-srv-token-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var server = new RemoteSignalingServer(accessToken: "super-secret-123");
            await server.StartAsync(IPAddress.Loopback, 0);

            // Healthz stays publicly accessible for Docker/systemd/load-balancer probes
            using var http = new HttpClient();
            var health = await http.GetAsync($"http://127.0.0.1:{server.BoundPort}/healthz");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);

            // Missing or wrong token is rejected with 401
            using var badSocket = new ClientWebSocket();
            await Assert.ThrowsAnyAsync<WebSocketException>(() =>
                badSocket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundPort}/ws"), default));

            using var wrongSocket = new ClientWebSocket();
            await Assert.ThrowsAnyAsync<WebSocketException>(() =>
                wrongSocket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.BoundPort}/ws?token=wrong"), default));

            // Existing RemoteControlClient works seamlessly by passing ?token=... in the URL
            await using var client = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(root));
            var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.PairingCodeCreated += (_, c) => codeTcs.TrySetResult(c);
            await client.CreatePairingCodeAsync($"ws://127.0.0.1:{server.BoundPort}/ws?token=super-secret-123");
            var code = await codeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(string.IsNullOrWhiteSpace(code));
            Assert.Equal(1, server.DeviceCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ServerRuntimeManager_ServesWebUi_AndHotReloadsConfigFromApi()
    {
        var root = Path.Combine(Path.GetTempPath(), "pt-srv-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cfgPath = Path.Combine(root, "server-config.json");
            var initial = new ServerConfig
            {
                BindAddress = "127.0.0.1",
                Port = 0, // Let Kestrel pick an ephemeral port
                EnableStun = false,
                StunPort = 0,
                AccessToken = "",
                EnableWebUi = true
            };
            // Bind to an available port via loopback so Port matches actual listener
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            initial.Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            await using var runtime = new ServerRuntimeManager(initial, cfgPath, "0.3.21");
            await runtime.StartAsync();

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{runtime.BoundPort}") };

            // 1. Dashboard HTML is served at /
            var html = await http.GetStringAsync("/");
            Assert.Contains("PlatformTools.Server", html);
            Assert.Contains("saveConfig", html);

            // 2. Status API works when open
            var statusRes = await http.GetAsync("/api/status");
            Assert.Equal(HttpStatusCode.OK, statusRes.StatusCode);

            // 3. Hot-update AccessToken & PublicHost via POST /api/config
            var updated = runtime.CurrentConfig;
            updated.AccessToken = "ui-token-xyz";
            updated.PublicHost = "relay.example.com";
            updated.UseTlsForShareUrl = true;
            var json = System.Text.Json.JsonSerializer.Serialize(updated);
            var postRes = await http.PostAsync("/api/config", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, postRes.StatusCode);

            // 4. Persisted on disk & immediately enforced on /api/status
            Assert.True(File.Exists(cfgPath));
            var persisted = ServerConfig.Load(cfgPath);
            Assert.Equal("ui-token-xyz", persisted.AccessToken);
            Assert.Equal("relay.example.com", persisted.PublicHost);

            var unauth = await http.GetAsync("/api/status");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            using var authedReq = new HttpRequestMessage(HttpMethod.Get, "/api/status");
            authedReq.Headers.Add("X-PlatformTools-Token", "ui-token-xyz");
            var authedRes = await http.SendAsync(authedReq);
            Assert.Equal(HttpStatusCode.OK, authedRes.StatusCode);
            var body = await authedRes.Content.ReadAsStringAsync();
            Assert.Contains("wss://relay.example.com/ws?token=ui-token-xyz", body);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RemoteControlClient_BuildStunServerList_PrioritizesCustomAndSelfHostedStun()
    {
        // Explicit custom STUN is placed first
        var custom = RemoteControlClient.BuildStunServerList(null, "1.2.3.4:3479", "wss://relay.example.com/ws");
        Assert.NotNull(custom);
        Assert.Equal("1.2.3.4:3479", custom![0]);

        // Self-hosted signaling URL automatically prepends <host>:3478
        var auto = RemoteControlClient.BuildStunServerList(null, null, "wss://relay.example.com/ws?token=abc");
        Assert.NotNull(auto);
        Assert.Equal("relay.example.com:3478", auto![0]);

        // Loopback & trycloudflare quick tunnels do not inject bogus :3478 STUN
        Assert.Null(RemoteControlClient.BuildStunServerList(null, null, "ws://127.0.0.1:9090/ws"));
        Assert.Null(RemoteControlClient.BuildStunServerList(null, null, "wss://foo-bar.trycloudflare.com/ws"));
    }

    [Fact]
    public async Task RemoteControlClient_TestSignalingConnectionAsync_ReportsSuccessAnd401()
    {
        await using var server = new RemoteSignalingServer(accessToken: "probe-key");
        await server.StartAsync(IPAddress.Loopback, 0);

        var bad = await RemoteControlClient.TestSignalingConnectionAsync($"ws://127.0.0.1:{server.BoundPort}/ws");
        Assert.False(bad.Ok);
        Assert.Contains("401", bad.Message);

        var ok = await RemoteControlClient.TestSignalingConnectionAsync($"ws://127.0.0.1:{server.BoundPort}/ws?token=probe-key");
        Assert.True(ok.Ok);
        Assert.True(ok.RttMs >= 1);
    }

    [Fact]
    public void ServerRuntimeManager_ClassifiesVirtualAndProxyInterfaces()
    {
        Assert.True(ServerRuntimeManager.IsVirtualOrProxyInterface("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", "172.27.96.1"));
        Assert.True(ServerRuntimeManager.IsVirtualOrProxyInterface("水牛云", "Wintun Userspace Tunnel", "198.18.0.1"));
        Assert.True(ServerRuntimeManager.IsVirtualOrProxyInterface("docker0", "Docker Bridge", "172.17.0.1"));
        Assert.False(ServerRuntimeManager.IsVirtualOrProxyInterface("WLAN", "Intel Wi-Fi 6E AX211", "192.168.31.176"));
        Assert.False(ServerRuntimeManager.IsVirtualOrProxyInterface("eth0", "VirtIO Network Device", "10.0.0.5"));
    }

    [Fact]
    public void DirtyRegionDetector_And_DeltaRectPayload_RoundTripLocalizedPatch()
    {
        var detector = new DirtyRegionDetector();
        const int w = 640, h = 480;
        var frameA = new byte[w * h * 4];
        var first = detector.InspectDirtyRegion(frameA, w, h);
        Assert.True(first.IsFullFrame);

        var frameB = (byte[])frameA.Clone();
        // Modify only a small 16x16 patch in the top-left tile
        for (var y = 4; y < 20; y++)
            for (var x = 4; x < 20; x++)
                frameB[(y * w + x) * 4] = 0xFF;

        var delta = detector.InspectDirtyRegion(frameB, w, h);
        Assert.False(delta.IsFullFrame);
        Assert.Equal(1, delta.DirtyTiles);
        Assert.True(delta.Width < w && delta.Height < h);

        var packed = RemoteBinaryFrame.PackDeltaRectPayload(delta.X, delta.Y, delta.Width, delta.Height, [0xFF, 0xD8, 1, 2]);
        Assert.True(RemoteBinaryFrame.TryUnpackDeltaRectPayload(packed, out var ux, out var uy, out var uw, out var uh, out var jpeg));
        Assert.Equal(delta.X, ux);
        Assert.Equal(delta.Y, uy);
        Assert.Equal(delta.Width, uw);
        Assert.Equal(delta.Height, uh);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 1, 2 }, jpeg);
    }

    [Fact]
    public void ServiceInstaller_BuildsValidSystemdAndLaunchdTemplates()
    {
        var opts = ServerOptions.Parse(["--install-service"], _ => null);
        Assert.True(opts.InstallService);
        var unit = ServiceInstaller.BuildLinuxUnit("/opt/pt/PlatformTools.Server", "/opt/pt/server-config.json");
        Assert.Contains("ExecStart=\"/opt/pt/PlatformTools.Server\" --config \"/opt/pt/server-config.json\"", unit);
        var plist = ServiceInstaller.BuildMacPlist("/usr/local/bin/PlatformTools.Server", "/etc/pt/server-config.json");
        Assert.Contains("<string>tools.platform.server</string>", plist);
    }
}
