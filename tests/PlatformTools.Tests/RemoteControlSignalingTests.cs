using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PlatformTools.Core.RemoteControl;

namespace PlatformTools.Tests;

public sealed class RemoteControlSignalingTests
{
    [Fact]
    public async Task SignalingServer_EnforcesAuth_Pairing_Fingerprint_RateLimit_CrossSessionIsolation_AndRevocation()
    {
        await using var server = new RemoteSignalingServer();
        await server.StartAsync(IPAddress.Loopback, 0);

        using var hostId = new DeviceIdentity();
        using var ctrlId = new DeviceIdentity();
        using var attackerId = new DeviceIdentity();

        using var hostWs = await ConnectAndRegisterAsync(server.WebSocketUri, hostId);
        using var ctrlWs = await ConnectAndRegisterAsync(server.WebSocketUri, ctrlId);
        using var attackerWs = await ConnectAndRegisterAsync(server.WebSocketUri, attackerId);

        // 1. Host creates a short-lived one-time pairing code.
        await SendAsync(hostWs, new SignalingMessage { Type = "create_pairing" });
        var created = await ReceiveAsync(hostWs);
        Assert.Equal("pairing_created", created.Type);
        Assert.False(string.IsNullOrWhiteSpace(created.PairingCode));

        // 2. Controller requests pairing; host receives pair_incoming with matching fingerprint.
        await SendAsync(ctrlWs, new SignalingMessage { Type = "pair_request", PairingCode = created.PairingCode });
        var pending = await ReceiveAsync(ctrlWs);
        var incoming = await ReceiveAsync(hostWs);
        Assert.Equal("pair_pending", pending.Type);
        Assert.Equal("pair_incoming", incoming.Type);
        Assert.Equal(pending.SessionId, incoming.SessionId);
        Assert.Equal(pending.SessionFingerprint, incoming.SessionFingerprint);

        // 3. Before host accepts, SDP relay must be rejected.
        await SendAsync(ctrlWs, new SignalingMessage { Type = "sdp_offer", SessionId = pending.SessionId, Sdp = "v=0..." });
        var unauth = await ReceiveAsync(ctrlWs);
        Assert.Equal("error", unauth.Type);

        // 4. Host explicitly authorizes pairing.
        await SendAsync(hostWs, new SignalingMessage { Type = "pair_response", SessionId = incoming.SessionId, Accepted = true });
        var result = await ReceiveAsync(ctrlWs);
        Assert.Equal("pair_result", result.Type);
        Assert.True(result.Accepted);

        // 5. Cross-session forwarding from attacker must be rejected.
        await SendAsync(attackerWs, new SignalingMessage { Type = "sdp_offer", SessionId = pending.SessionId, Sdp = "evil" });
        var cross = await ReceiveAsync(attackerWs);
        Assert.Equal("error", cross.Type);
        Assert.Contains("Cross-session", cross.Reason);

        // 6. Authorized SDP relay succeeds.
        await SendAsync(ctrlWs, new SignalingMessage { Type = "sdp_offer", SessionId = pending.SessionId, Sdp = "v=0-offer" });
        var offer = await ReceiveAsync(hostWs);
        Assert.Equal("sdp_offer", offer.Type);
        Assert.Equal("v=0-offer", offer.Sdp);

        // 6b. Authorized media_frame & input_event relay succeed.
        var compressed = FrameCodec.CompressBgra([1, 2, 3, 255]);
        await SendAsync(hostWs, new SignalingMessage
        {
            Type = "media_frame",
            SessionId = pending.SessionId,
            FrameWidth = 1,
            FrameHeight = 1,
            FramePayloadBase64 = Convert.ToBase64String(compressed)
        });
        var relayedFrame = await ReceiveAsync(ctrlWs);
        Assert.Equal("media_frame", relayedFrame.Type);
        Assert.Equal(new byte[] { 1, 2, 3, 255 }, FrameCodec.DecompressBgra(Convert.FromBase64String(relayedFrame.FramePayloadBase64!), 4));

        // 6c. Real captured monitor frame fits within MaxMediaMessageBytes and relays cleanly.
        var captured = new WindowsDesktopCapture().CaptureMonitor(0);
        var capturedCompressed = FrameCodec.CompressBgra(captured.BgraPixels);
        Assert.True(capturedCompressed.Length <= (SignalingMessage.MaxMediaMessageBytes - 2048) * 3 / 4);
        await SendAsync(hostWs, new SignalingMessage
        {
            Type = "media_frame",
            SessionId = pending.SessionId,
            FrameWidth = captured.Width,
            FrameHeight = captured.Height,
            FramePayloadBase64 = Convert.ToBase64String(capturedCompressed)
        });
        var relayedCaptured = await ReceiveAsync(ctrlWs);
        Assert.Equal("media_frame", relayedCaptured.Type);
        Assert.Equal(captured.Width, relayedCaptured.FrameWidth);
        Assert.Equal(captured.Height, relayedCaptured.FrameHeight);

        // 7. Revoking session blocks further relay.
        await SendAsync(hostWs, new SignalingMessage { Type = "session_revoke", SessionId = pending.SessionId, Reason = "user_stopped" });
        var revoked = await ReceiveAsync(ctrlWs);
        Assert.Equal("session_revoked", revoked.Type);

        await SendAsync(ctrlWs, new SignalingMessage { Type = "ice_candidate", SessionId = pending.SessionId, IceCandidate = "candidate:1" });
        var afterRevoke = await ReceiveAsync(ctrlWs);
        Assert.Equal("error", afterRevoke.Type);

        // 8. Failed pairing attempts are rate-limited after 5 failures.
        for (var i = 0; i < 5; i++)
        {
            await SendAsync(attackerWs, new SignalingMessage { Type = "pair_request", PairingCode = "BADCODE" });
            var err = await ReceiveAsync(attackerWs);
            Assert.Equal("error", err.Type);
        }
        await SendAsync(attackerWs, new SignalingMessage { Type = "pair_request", PairingCode = "BADCODE" });
        var limited = await ReceiveAsync(attackerWs);
        Assert.Contains("Rate limited", limited.Reason);
    }

    [Fact]
    public void SessionGate_And_TurnCredentials_EnforceSecurityDefaults()
    {
        var anonymousTurn = new IceServerConfig(["stun:stun.example.com"], ["turn:turn.example.com"], TurnSharedSecret: null, RequireAuthenticatedTurn: true);
        Assert.Throws<ArgumentException>(() => anonymousTurn.Validate());

        var creds = TurnCredentialGenerator.Create("super-secret", "dev-1", TimeSpan.FromMinutes(10));
        Assert.Contains(":dev-1", creds.Username);
        Assert.False(string.IsNullOrWhiteSpace(creds.Credential));

        var session = new RemoteControlSession("s1", "fp1", new RemoteSessionPermissions(AllowControl: false, TargetFps: 2));
        Assert.False(session.Permissions.AllowClipboard);
        Assert.False(session.Permissions.AllowFileTransfer);
        Assert.False(session.Permissions.UnattendedAccess);

        var frame = new RemoteScreenFrame(1, 1, [0, 0, 0, 255], DateTimeOffset.UtcNow);
        var input = new RemoteInputEvent(RemoteInputKind.MouseMove, 0.5, 0.5);

        // Before auth: both frame and input are rejected.
        Assert.False(session.TryAcceptFrame(frame));
        Assert.False(session.TryAcceptInput(input));

        // After auth in ViewOnly mode: frames accepted (up to rate limit), inputs rejected.
        session.Authorize(ConnectionPathMode.Direct);
        Assert.True(session.TryAcceptFrame(frame));
        Assert.True(session.TryAcceptFrame(frame));
        Assert.False(session.TryAcceptFrame(frame)); // FPS rate limit = 2
        Assert.False(session.TryAcceptInput(input)); // ViewOnly

        // AllowControl enables input; Revoke immediately blocks everything.
        session.SetMode(RemoteControlMode.AllowControl);
        Assert.True(session.TryAcceptInput(input));
        session.Revoke();
        Assert.False(session.TryAcceptInput(input));
        Assert.False(session.TryAcceptFrame(frame));
    }

    private static async Task<ClientWebSocket> ConnectAndRegisterAsync(Uri uri, DeviceIdentity id)
    {
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(uri, default);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sig = id.SignBase64($"register:{id.DeviceId}:{ts}");
        await SendAsync(ws, new SignalingMessage
        {
            Type = "register",
            DeviceId = id.DeviceId,
            PublicKey = id.PublicKeySpkiBase64,
            Timestamp = ts,
            Signature = sig
        });
        var reg = await ReceiveAsync(ws);
        Assert.Equal("registered", reg.Type);
        return ws;
    }

    private static async Task SendAsync(ClientWebSocket ws, SignalingMessage msg)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, default);
    }

    private static async Task<SignalingMessage> ReceiveAsync(ClientWebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, default);
            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        return JsonSerializer.Deserialize<SignalingMessage>(ms.GetBuffer().AsSpan(0, (int)ms.Length))!;
    }
}
