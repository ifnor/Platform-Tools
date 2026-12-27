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
}
