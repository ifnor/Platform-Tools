using System;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Services;

namespace PlatformTools.Core.RemoteControl;

public enum RemoteSessionRole { None, WaitingHost, Hosting, Controlling }

public sealed record IncomingPairingRequest(string SessionId, string TargetDeviceId, string SessionFingerprint);
public sealed record EncodedRemoteFrame(int Width, int Height, string Encoding, byte[] Payload);

/// <summary>
/// Core P2P remote control client coordinating persistent DeviceIdentity, WebSocket signaling,
/// pairing authorization, session gating, and media/input transport without UI dependencies.
/// </summary>
public sealed class RemoteControlClient : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _receiveCts;

    public string DeviceId => _identity.DeviceId;
    public RemoteControlSession? Session { get; private set; }
    public RemoteSessionRole Role { get; private set; } = RemoteSessionRole.None;
    public bool HasActiveSession => Session is not null || Role != RemoteSessionRole.None;

    public event EventHandler<string>? PairingCodeCreated;
    public event EventHandler<IncomingPairingRequest>? IncomingPairingRequested;
    public event EventHandler<RemoteControlSession>? SessionPending;
    public event EventHandler<RemoteControlSession>? SessionAuthorized;
    public event EventHandler<string>? SessionEnded;
    public event EventHandler<EncodedRemoteFrame>? FrameReceived;
    public event EventHandler<RemoteInputEvent>? InputReceived;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler? StateChanged;

    public RemoteControlClient() : this(null) { }

    internal RemoteControlClient(SecretStore? secretStore)
    {
        _identity = DeviceIdentity.LoadOrCreate(secretStore ?? new SecretStore());
    }

    public async Task ConnectSignalingAsync(string signalingUrl, CancellationToken ct = default)
    {
        if (_socket is { State: WebSocketState.Open }) return;
        _receiveCts?.Cancel();
        _socket?.Dispose();
        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(new Uri(signalingUrl.Trim()), ct);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await SendAsync(new SignalingMessage
        {
            Type = "register",
            DeviceId = _identity.DeviceId,
            PublicKey = _identity.PublicKeySpkiBase64,
            Timestamp = ts,
            Signature = _identity.SignBase64($"register:{_identity.DeviceId}:{ts}")
        }, ct);
        _receiveCts = new CancellationTokenSource();
        _ = ReceiveLoopAsync(_socket, _receiveCts.Token);
    }

    public async Task CreatePairingCodeAsync(string signalingUrl, CancellationToken ct = default)
    {
        await ConnectSignalingAsync(signalingUrl, ct);
        await SendAsync(new SignalingMessage { Type = "create_pairing" }, ct);
    }

    public async Task RequestPairingAsync(string signalingUrl, string pairingCode, RemoteSessionPermissions permissions, CancellationToken ct = default)
    {
        _pendingPermissions = permissions;
        await ConnectSignalingAsync(signalingUrl, ct);
        await SendAsync(new SignalingMessage { Type = "pair_request", PairingCode = pairingCode.Trim() }, ct);
    }

    private RemoteSessionPermissions _pendingPermissions = new();

    public async Task AcceptPairingAsync(string sessionId, string fingerprint, RemoteSessionPermissions permissions, CancellationToken ct = default)
    {
        Session = new RemoteControlSession(sessionId, fingerprint, permissions);
        Session.Authorize(ConnectionPathMode.Relayed);
        Role = RemoteSessionRole.Hosting;
        StateChanged?.Invoke(this, EventArgs.Empty);
        await SendAsync(new SignalingMessage { Type = "pair_response", SessionId = sessionId, Accepted = true }, ct);
        SessionAuthorized?.Invoke(this, Session);
    }

    public async Task RejectPairingAsync(string sessionId, string reason = "Host rejected", CancellationToken ct = default)
    {
        await SendAsync(new SignalingMessage { Type = "pair_response", SessionId = sessionId, Accepted = false, Reason = reason }, ct);
    }

    public void SetMode(RemoteControlMode mode) => Session?.SetMode(mode);

    public async Task SendEncodedFrameAsync(int width, int height, string encoding, byte[] payload, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, IsRevoked: false }) return;
        var maxBinaryBytes = (SignalingMessage.MaxMediaMessageBytes - 2048) * 3 / 4;
        if (payload.Length > maxBinaryBytes) return;
        await SendAsync(new SignalingMessage
        {
            Type = "media_frame",
            SessionId = Session.SessionId,
            FrameWidth = width,
            FrameHeight = height,
            FrameEncoding = encoding,
            FramePayloadBase64 = Convert.ToBase64String(payload)
        }, ct);
    }

    public async Task SendInputAsync(RemoteInputEvent ev, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, Mode: RemoteControlMode.AllowControl }) return;
        await SendAsync(new SignalingMessage
        {
            Type = "input_event",
            SessionId = Session.SessionId,
            InputEventJson = JsonSerializer.Serialize(ev)
        }, ct);
    }

    public async Task StopSessionAsync(string reason = "stopped")
    {
        if (Session is { } active && _socket is { State: WebSocketState.Open })
        {
            try { await SendAsync(new SignalingMessage { Type = "session_revoke", SessionId = active.SessionId, Reason = reason }, CancellationToken.None); }
            catch { }
        }
        Session?.Revoke();
        Session = null;
        Role = RemoteSessionRole.None;
        _receiveCts?.Cancel();
        _receiveCts?.Dispose();
        _receiveCts = null;
        _socket?.Dispose();
        _socket = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
        SessionEnded?.Invoke(this, reason);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await socket.ReceiveAsync(buffer, ct);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    if (ms.Length + res.Count > SignalingMessage.MaxMediaMessageBytes)
                        throw new InvalidOperationException("Received frame exceeds 4 MiB limit.");
                    ms.Write(buffer, 0, res.Count);
                }
                while (!res.EndOfMessage);

                var msg = JsonSerializer.Deserialize<SignalingMessage>(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                if (msg is null) continue;
                HandleMessage(msg);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusMessage?.Invoke(this, ex.Message); }
    }

    private void HandleMessage(SignalingMessage msg)
    {
        switch (msg.Type)
        {
            case "registered":
                StatusMessage?.Invoke(this, "信令已连接");
                break;
            case "pairing_created":
                if (!string.IsNullOrEmpty(msg.PairingCode))
                    PairingCodeCreated?.Invoke(this, msg.PairingCode);
                break;
            case "pair_pending":
                if (msg.SessionId is not null && msg.SessionFingerprint is not null)
                {
                    Session = new RemoteControlSession(msg.SessionId, msg.SessionFingerprint, _pendingPermissions);
                    Role = RemoteSessionRole.WaitingHost;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    SessionPending?.Invoke(this, Session);
                }
                break;
            case "pair_incoming":
                if (msg.SessionId is not null && msg.TargetDeviceId is not null && msg.SessionFingerprint is not null)
                    IncomingPairingRequested?.Invoke(this, new IncomingPairingRequest(msg.SessionId, msg.TargetDeviceId, msg.SessionFingerprint));
                break;
            case "pair_result":
                if (msg.Accepted && Session is not null)
                {
                    Session.Authorize(ConnectionPathMode.Relayed);
                    Role = RemoteSessionRole.Controlling;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    SessionAuthorized?.Invoke(this, Session);
                }
                else
                {
                    Session?.Revoke();
                    Session = null;
                    Role = RemoteSessionRole.None;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    SessionEnded?.Invoke(this, msg.Reason ?? "对端拒绝了连接请求。");
                }
                break;
            case "media_frame":
                if (Session is null || msg.FramePayloadBase64 is null || msg.FrameWidth <= 0 || msg.FrameHeight <= 0) break;
                var payload = Convert.FromBase64String(msg.FramePayloadBase64);
                var encoding = string.IsNullOrWhiteSpace(msg.FrameEncoding) ? "bgra-gzip" : msg.FrameEncoding;
                var gateFrame = new RemoteScreenFrame(msg.FrameWidth, msg.FrameHeight, payload, DateTimeOffset.UtcNow);
                if (Session.TryAcceptFrame(gateFrame))
                    FrameReceived?.Invoke(this, new EncodedRemoteFrame(msg.FrameWidth, msg.FrameHeight, encoding, payload));
                break;
            case "input_event":
                if (Session is null || msg.InputEventJson is null) break;
                var ev = JsonSerializer.Deserialize<RemoteInputEvent>(msg.InputEventJson);
                if (ev is not null && Session.TryAcceptInput(ev))
                    InputReceived?.Invoke(this, ev);
                break;
            case "session_revoked":
                _ = StopSessionAsync("会话已被对端撤销。");
                break;
            case "error":
                StatusMessage?.Invoke(this, msg.Reason ?? "信令错误");
                break;
        }
    }

    private async Task SendAsync(SignalingMessage msg, CancellationToken ct)
    {
        if (_socket is not { State: WebSocketState.Open }) return;
        await _sendGate.WaitAsync(ct);
        try
        {
            if (_socket is { State: WebSocketState.Open })
                await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(msg), WebSocketMessageType.Text, true, ct);
        }
        finally { _sendGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await StopSessionAsync("disposed");
        _identity.Dispose();
        _sendGate.Dispose();
    }
}
