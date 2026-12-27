using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace PlatformTools.Core.RemoteControl;

public sealed record SignalingDeviceSnapshot(string DeviceId, DateTimeOffset LastHeartbeatUtc);
public sealed record SignalingSessionSnapshot(string SessionId, string HostDeviceId, string ControllerDeviceId, bool Authorized, DateTimeOffset ExpiresAtUtc, long RelayedBytes);
public sealed record SignalingEventEntry(DateTimeOffset TimestampUtc, string Level, string Kind, string Detail);
public sealed record SignalingServerSnapshot(
    int DeviceCount,
    int ActiveSessionCount,
    int PairingCodeCount,
    long TotalRelayedBytes,
    SignalingDeviceSnapshot[] Devices,
    SignalingSessionSnapshot[] Sessions,
    SignalingEventEntry[]? RecentEvents = null);

/// <summary>
/// Self-hosted WebSocket signaling server for P2P remote control.
/// Enforces device identity signature verification, short-lived one-time pairing codes with rate limiting,
/// explicit host authorization, bounded SDP/ICE relay, and strict session ownership isolation.
/// </summary>
public sealed class RemoteSignalingServer : IAsyncDisposable
{
    private string? _accessToken;
    private long _maxRelayBytesPerSecond;
    private long _totalRelayedBytes;
    private WebApplication? _app;
    private readonly ConcurrentDictionary<string, RegisteredDevice> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PairingTicket> _pairings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RelaySession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FailedAttemptTracker> _failedPairings = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<SignalingEventEntry> _events = new();

    private void RecordEvent(string level, string kind, string detail)
    {
        _events.Enqueue(new SignalingEventEntry(DateTimeOffset.UtcNow, level, kind, detail));
        while (_events.Count > 50 && _events.TryDequeue(out _)) { }
    }

    public RemoteSignalingServer(string? accessToken = null)
    {
        SetAccessToken(accessToken);
    }

    public void SetAccessToken(string? accessToken) =>
        Volatile.Write(ref _accessToken, string.IsNullOrWhiteSpace(accessToken) ? null : accessToken.Trim());

    /// <summary>
    /// Sets per-session binary relay bandwidth cap in kbps (0 = unlimited). Takes effect immediately.
    /// </summary>
    public void SetMaxRelayKbpsPerSession(int maxKbps)
    {
        var bytesPerSec = maxKbps <= 0 ? 0L : Math.Clamp(maxKbps, 64, 1_000_000) * 125L;
        Volatile.Write(ref _maxRelayBytesPerSecond, bytesPerSec);
    }

    public int BoundPort { get; private set; }
    public int DeviceCount => _devices.Count;
    public int SessionCount => _sessions.Count;
    public long TotalRelayedBytes => Interlocked.Read(ref _totalRelayedBytes);
    public Uri WebSocketUri => new($"ws://127.0.0.1:{BoundPort}/ws");

    public SignalingServerSnapshot GetSnapshot()
    {
        CleanupExpired();
        var devices = _devices.Values
            .Select(d => new SignalingDeviceSnapshot(d.DeviceId, d.LastHeartbeat))
            .OrderByDescending(d => d.LastHeartbeatUtc)
            .ToArray();
        var sessions = _sessions.Values
            .Where(s => !s.Revoked)
            .Select(s => new SignalingSessionSnapshot(s.SessionId, s.HostDeviceId, s.ControllerDeviceId, s.Authorized, s.ExpiresAt, Interlocked.Read(ref s.RelayedBytes)))
            .ToArray();
        var events = _events.ToArray();
        Array.Reverse(events);
        return new SignalingServerSnapshot(devices.Length, sessions.Length, _pairings.Count, TotalRelayedBytes, devices, sessions, events);
    }

    public async Task<bool> RevokeSessionAsync(string sessionId, string reason = "管理员已断开此会话。")
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || session.Revoked)
            return false;
        session.Revoked = true;
        session.Authorized = false;
        foreach (var peerId in new[] { session.HostDeviceId, session.ControllerDeviceId })
        {
            if (_devices.TryGetValue(peerId, out var peer) && peer.Socket.State == WebSocketState.Open)
            {
                try
                {
                    await SendAsync(peer, new SignalingMessage { Type = "session_revoked", SessionId = sessionId, Reason = reason }, CancellationToken.None);
                }
                catch { }
            }
        }
        return true;
    }

    private sealed record RegisteredDevice(string DeviceId, string PublicKey, WebSocket Socket, SemaphoreSlim SendGate)
    {
        public DateTimeOffset LastHeartbeat { get; set; } = DateTimeOffset.UtcNow;
    }

    private sealed record PairingTicket(string Code, string HostDeviceId, string HostPublicKey, DateTimeOffset ExpiresAt, bool Permanent = false);

    private sealed class RelaySession(string sessionId, string hostId, string hostKey, string controllerId, string controllerKey, DateTimeOffset expiresAt)
    {
        public string SessionId { get; } = sessionId;
        public string HostDeviceId { get; } = hostId;
        public string HostPublicKey { get; } = hostKey;
        public string ControllerDeviceId { get; } = controllerId;
        public string ControllerPublicKey { get; } = controllerKey;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public bool Authorized { get; set; }
        public bool Revoked { get; set; }
        public string? ResumeToken { get; set; }
        public int CandidateCount;
        public long RelayedBytes;
        public long WindowStartTickMs;
        public long WindowRelayedBytes;
    }

    private sealed class FailedAttemptTracker
    {
        public int Count;
        public DateTimeOffset WindowStart = DateTimeOffset.UtcNow;
    }

    public async Task StartAsync(IPAddress bindAddress, int port = 0, CancellationToken ct = default, int maxConnections = 512, Action<WebApplication>? configureApp = null)
    {
        if (_app is not null) throw new InvalidOperationException("Signaling server is already running.");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(bindAddress, port);
            options.Limits.MaxConcurrentConnections = Math.Clamp(maxConnections, 16, 10000);
        });

        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10) });
        app.Map("/ws", HandleWebSocketAsync);
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok", devices = _devices.Count, sessions = _sessions.Count }));
        configureApp?.Invoke(app);
        await app.StartAsync(ct);

        var addresses = app.Urls.FirstOrDefault();
        if (addresses is not null && Uri.TryCreate(addresses, UriKind.Absolute, out var uri))
            BoundPort = uri.Port;
        _app = app;
    }

    private async Task HandleWebSocketAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = 400;
            return;
        }
        var expectedToken = Volatile.Read(ref _accessToken);
        if (expectedToken is not null)
        {
            var provided = context.Request.Query["token"].FirstOrDefault()
                ?? context.Request.Headers["X-PlatformTools-Token"].FirstOrDefault()
                ?? "";
            var expectedBytes = Encoding.UTF8.GetBytes(expectedToken);
            var providedBytes = Encoding.UTF8.GetBytes(provided);
            if (expectedBytes.Length != providedBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
            {
                var remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                RecordEvent("warn", "auth_denied", $"401 密钥校验失败 ({remoteIp})");
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        RegisteredDevice? current = null;
        var buffer = new byte[64 * 1024];

        try
        {
            while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (ms.Length + result.Count > SignalingMessage.MaxMediaMessageBytes)
                    {
                        await SendRawAsync(socket, new SemaphoreSlim(1, 1), new SignalingMessage { Type = "error", Reason = "Message exceeds 4 MiB limit." }, context.RequestAborted);
                        await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Too big", context.RequestAborted);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var payload = ms.GetBuffer();
                var totalBytes = (int)ms.Length;
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    if (current is not null)
                        await RelayBinaryFrameAsync(current, payload.AsMemory(0, totalBytes), context.RequestAborted);
                    continue;
                }
                var msg = JsonSerializer.Deserialize<SignalingMessage>(payload.AsSpan(0, totalBytes));
                if (msg is null) continue;
                if (msg.Type != "media_frame" && totalBytes > SignalingMessage.MaxMessageBytes)
                {
                    await SendRawAsync(socket, new SemaphoreSlim(1, 1), new SignalingMessage { Type = "error", Reason = "Message exceeds 64 KiB limit." }, context.RequestAborted);
                    continue;
                }

                if (msg.Type == "register")
                {
                    current = await HandleRegisterAsync(socket, msg, context.RequestAborted);
                    continue;
                }
                if (current is null)
                {
                    await SendRawAsync(socket, new SemaphoreSlim(1, 1), new SignalingMessage { Type = "error", Reason = "Device not registered." }, context.RequestAborted);
                    continue;
                }
                await HandleAuthenticatedMessageAsync(current, msg, context.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            if (current is not null)
            {
                _devices.TryRemove(new KeyValuePair<string, RegisteredDevice>(current.DeviceId, current));
                RecordEvent("info", "device_offline", $"设备离线 {current.DeviceId[..Math.Min(8, current.DeviceId.Length)]}");
                await NotifyPeerDisconnectAsync(current.DeviceId);
            }
        }
    }

    private async Task NotifyPeerDisconnectAsync(string disconnectedDeviceId)
    {
        foreach (var kv in _sessions)
        {
            var session = kv.Value;
            if (session.Revoked) continue;
            if (session.HostDeviceId != disconnectedDeviceId && session.ControllerDeviceId != disconnectedDeviceId)
                continue;
            session.Revoked = true;
            session.Authorized = false;
            var peerId = session.HostDeviceId == disconnectedDeviceId ? session.ControllerDeviceId : session.HostDeviceId;
            if (_devices.TryGetValue(peerId, out var peer) && peer.Socket.State == WebSocketState.Open)
            {
                try
                {
                    await SendAsync(peer, new SignalingMessage
                    {
                        Type = "session_revoked",
                        SessionId = session.SessionId,
                        Reason = "对端已断开连接。"
                    }, CancellationToken.None);
                }
                catch { }
            }
        }
    }

    private async Task<RegisteredDevice?> HandleRegisterAsync(WebSocket socket, SignalingMessage msg, CancellationToken ct)
    {
        var sendGate = new SemaphoreSlim(1, 1);
        if (string.IsNullOrWhiteSpace(msg.DeviceId) || string.IsNullOrWhiteSpace(msg.PublicKey) || string.IsNullOrWhiteSpace(msg.Signature))
        {
            await SendRawAsync(socket, sendGate, new SignalingMessage { Type = "error", Reason = "Missing device credentials." }, ct);
            return null;
        }
        if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - msg.Timestamp) > 300)
        {
            await SendRawAsync(socket, sendGate, new SignalingMessage { Type = "error", Reason = "Registration timestamp expired." }, ct);
            return null;
        }
        if (!DeviceIdentity.VerifyBase64(msg.PublicKey, $"register:{msg.DeviceId}:{msg.Timestamp}", msg.Signature))
        {
            await SendRawAsync(socket, sendGate, new SignalingMessage { Type = "error", Reason = "Invalid device signature." }, ct);
            return null;
        }
        var device = new RegisteredDevice(msg.DeviceId, msg.PublicKey, socket, sendGate);
        _devices[msg.DeviceId] = device;
        RecordEvent("ok", "device_online", $"设备上线 {device.DeviceId[..Math.Min(8, device.DeviceId.Length)]}");
        await SendAsync(device, new SignalingMessage { Type = "registered", DeviceId = device.DeviceId }, ct);
        return device;
    }

    private async Task HandleAuthenticatedMessageAsync(RegisteredDevice sender, SignalingMessage msg, CancellationToken ct)
    {
        CleanupExpired();
        switch (msg.Type)
        {
            case "heartbeat":
                sender.LastHeartbeat = DateTimeOffset.UtcNow;
                await SendAsync(sender, new SignalingMessage { Type = "heartbeat_ack" }, ct);
                break;

            case "create_pairing":
            {
                var permanent = msg.PermanentPairing;
                var preferred = (msg.PairingCode ?? "").Trim().ToUpperInvariant();
                var code = permanent && preferred.Length is >= 6 and <= 16 && preferred.All(char.IsAsciiLetterOrDigit)
                    ? preferred
                    : Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToUpperInvariant();
                var expires = permanent ? DateTimeOffset.MaxValue : DateTimeOffset.UtcNow.AddMinutes(5);
                _pairings[code] = new PairingTicket(code, sender.DeviceId, sender.PublicKey, expires, permanent);
                RecordEvent("info", "pairing_created", $"{(permanent ? "长期" : "一次性")}配对码 {code} · {sender.DeviceId[..Math.Min(8, sender.DeviceId.Length)]}");
                await SendAsync(sender, new SignalingMessage { Type = "pairing_created", PairingCode = code, PermanentPairing = permanent }, ct);
                break;
            }

            case "pair_request":
            {
                if (IsRateLimited(sender.DeviceId))
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Rate limited due to failed pairing attempts." }, ct);
                    break;
                }
                var lookupCode = (msg.PairingCode ?? "").Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(lookupCode) || !_pairings.TryGetValue(lookupCode, out var ticket) || ticket.ExpiresAt < DateTimeOffset.UtcNow)
                {
                    RecordFailedPairing(sender.DeviceId);
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Invalid or expired pairing code." }, ct);
                    break;
                }
                if (!ticket.Permanent)
                    _pairings.TryRemove(lookupCode, out _);
                if (!_devices.TryGetValue(ticket.HostDeviceId, out var host))
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Host device is offline." }, ct);
                    break;
                }
                var sessionId = Guid.NewGuid().ToString("N");
                var fingerprint = DeviceIdentity.ComputeSessionFingerprint(host.PublicKey, sender.PublicKey, sessionId);
                var session = new RelaySession(sessionId, host.DeviceId, host.PublicKey, sender.DeviceId, sender.PublicKey, DateTimeOffset.UtcNow.AddHours(4))
                {
                    ResumeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()
                };
                _sessions[sessionId] = session;

                // Forward pairing request to host for explicit user confirmation; server never auto-authorizes.
                await SendAsync(host, new SignalingMessage
                {
                    Type = "pair_incoming",
                    SessionId = sessionId,
                    TargetDeviceId = sender.DeviceId,
                    PeerPublicKey = sender.PublicKey,
                    SessionFingerprint = fingerprint,
                    ResumeToken = session.ResumeToken,
                    UnattendedPasscode = msg.UnattendedPasscode
                }, ct);
                await SendAsync(sender, new SignalingMessage
                {
                    Type = "pair_pending",
                    SessionId = sessionId,
                    TargetDeviceId = host.DeviceId,
                    PeerPublicKey = host.PublicKey,
                    SessionFingerprint = fingerprint
                }, ct);
                break;
            }

            case "pair_response":
            {
                if (string.IsNullOrWhiteSpace(msg.SessionId) || !_sessions.TryGetValue(msg.SessionId, out var session) ||
                    session.HostDeviceId != sender.DeviceId || session.Revoked)
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Unauthorized pairing response." }, ct);
                    break;
                }
                session.Authorized = msg.Accepted;
                if (!msg.Accepted) session.Revoked = true;
                if (_devices.TryGetValue(session.ControllerDeviceId, out var controller))
                {
                    await SendAsync(controller, new SignalingMessage
                    {
                        Type = "pair_result",
                        SessionId = session.SessionId,
                        Accepted = msg.Accepted,
                        ResumeToken = msg.Accepted ? session.ResumeToken : null,
                        Reason = msg.Reason
                    }, ct);
                }
                break;
            }

            case "session_resume":
            {
                if (string.IsNullOrWhiteSpace(msg.SessionId) || string.IsNullOrWhiteSpace(msg.ResumeToken) ||
                    !_sessions.TryGetValue(msg.SessionId, out var session) ||
                    !session.Authorized || session.Revoked || session.ExpiresAt < DateTimeOffset.UtcNow ||
                    string.IsNullOrEmpty(session.ResumeToken))
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Cannot resume session." }, ct);
                    break;
                }
                if (sender.DeviceId != session.HostDeviceId && sender.DeviceId != session.ControllerDeviceId)
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Unauthorized session resume." }, ct);
                    break;
                }
                if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(session.ResumeToken), Encoding.UTF8.GetBytes(msg.ResumeToken)))
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Invalid resume token." }, ct);
                    break;
                }
                await SendAsync(sender, new SignalingMessage { Type = "session_resumed", SessionId = session.SessionId }, ct);
                var peerId = sender.DeviceId == session.HostDeviceId ? session.ControllerDeviceId : session.HostDeviceId;
                if (_devices.TryGetValue(peerId, out var peer))
                    await SendAsync(peer, new SignalingMessage { Type = "session_resumed", SessionId = session.SessionId }, ct);
                break;
            }

            case "sdp_offer":
            case "sdp_answer":
            case "ice_candidate":
            case "media_frame":
            case "input_event":
            case "e2ee_key":
            case "frame_ack":
            case "direct_candidates":
            case "udp_candidates":
            case "monitor_list":
            case "select_monitor":
            case "mode_sync":
            case "clipboard_sync":
            case "file_offer":
            case "file_chunk":
            case "file_complete":
            case "audio_frame":
            {
                if (string.IsNullOrWhiteSpace(msg.SessionId) || !_sessions.TryGetValue(msg.SessionId, out var session))
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Unknown session." }, ct);
                    break;
                }
                if (!session.Authorized || session.Revoked || session.ExpiresAt < DateTimeOffset.UtcNow)
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Session is not authorized or has expired." }, ct);
                    break;
                }
                if (sender.DeviceId != session.HostDeviceId && sender.DeviceId != session.ControllerDeviceId)
                {
                    // Reject cross-session forwarding attempts.
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "Cross-session relay rejected." }, ct);
                    break;
                }
                if (msg.Type == "ice_candidate" && Interlocked.Increment(ref session.CandidateCount) > SignalingMessage.MaxIceCandidatesPerSession)
                {
                    await SendAsync(sender, new SignalingMessage { Type = "error", Reason = "ICE candidate limit exceeded." }, ct);
                    break;
                }
                var peerId = sender.DeviceId == session.HostDeviceId ? session.ControllerDeviceId : session.HostDeviceId;
                if (_devices.TryGetValue(peerId, out var peer))
                {
                    await SendAsync(peer, msg with { DeviceId = sender.DeviceId }, ct);
                }
                break;
            }

            case "session_revoke":
            {
                if (string.IsNullOrWhiteSpace(msg.SessionId) || !_sessions.TryGetValue(msg.SessionId, out var session)) break;
                if (sender.DeviceId != session.HostDeviceId && sender.DeviceId != session.ControllerDeviceId) break;
                session.Revoked = true;
                session.Authorized = false;
                var peerId = sender.DeviceId == session.HostDeviceId ? session.ControllerDeviceId : session.HostDeviceId;
                if (_devices.TryGetValue(peerId, out var peer))
                    await SendAsync(peer, new SignalingMessage { Type = "session_revoked", SessionId = session.SessionId, Reason = msg.Reason }, ct);
                break;
            }
        }
    }

    private bool IsRateLimited(string deviceId)
    {
        if (!_failedPairings.TryGetValue(deviceId, out var tracker)) return false;
        if (DateTimeOffset.UtcNow - tracker.WindowStart > TimeSpan.FromMinutes(1))
        {
            _failedPairings.TryRemove(deviceId, out _);
            return false;
        }
        return tracker.Count >= 5;
    }

    private void RecordFailedPairing(string deviceId)
    {
        var tracker = _failedPairings.GetOrAdd(deviceId, _ => new FailedAttemptTracker());
        lock (tracker)
        {
            if (DateTimeOffset.UtcNow - tracker.WindowStart > TimeSpan.FromMinutes(1))
            {
                tracker.WindowStart = DateTimeOffset.UtcNow;
                tracker.Count = 1;
            }
            else
            {
                tracker.Count++;
            }
        }
    }

    private void CleanupExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _pairings)
            if (kv.Value.ExpiresAt < now) _pairings.TryRemove(kv.Key, out _);
        foreach (var kv in _sessions)
            if (kv.Value.ExpiresAt < now || kv.Value.Revoked) _sessions.TryRemove(kv.Key, out _);
    }

    private async Task RelayBinaryFrameAsync(RegisteredDevice sender, ReadOnlyMemory<byte> frameBytes, CancellationToken ct)
    {
        if (!RemoteBinaryFrame.TryExtractSessionId(frameBytes.Span, out var sessionId)) return;
        if (!_sessions.TryGetValue(sessionId, out var session)) return;
        if (!session.Authorized || session.Revoked || session.ExpiresAt < DateTimeOffset.UtcNow) return;
        if (sender.DeviceId != session.HostDeviceId && sender.DeviceId != session.ControllerDeviceId) return;
        var peerId = sender.DeviceId == session.HostDeviceId ? session.ControllerDeviceId : session.HostDeviceId;
        if (!_devices.TryGetValue(peerId, out var peer) || peer.Socket.State != WebSocketState.Open) return;

        // Optional per-session relay bandwidth throttle (drops excess video frames gracefully)
        var maxBps = Volatile.Read(ref _maxRelayBytesPerSecond);
        if (maxBps > 0 && frameBytes.Length > 1024)
        {
            var nowTick = Environment.TickCount64;
            lock (session)
            {
                if (nowTick - session.WindowStartTickMs >= 1000)
                {
                    session.WindowStartTickMs = nowTick;
                    session.WindowRelayedBytes = 0;
                }
                if (session.WindowRelayedBytes + frameBytes.Length > maxBps)
                    return;
                session.WindowRelayedBytes += frameBytes.Length;
            }
        }

        await peer.SendGate.WaitAsync(ct);
        try
        {
            if (peer.Socket.State == WebSocketState.Open)
            {
                await peer.Socket.SendAsync(frameBytes, WebSocketMessageType.Binary, true, ct);
                Interlocked.Add(ref _totalRelayedBytes, frameBytes.Length);
                Interlocked.Add(ref session.RelayedBytes, frameBytes.Length);
            }
        }
        finally { peer.SendGate.Release(); }
    }

    private static Task SendAsync(RegisteredDevice device, SignalingMessage msg, CancellationToken ct) =>
        SendRawAsync(device.Socket, device.SendGate, msg, ct);

    private static async Task SendRawAsync(WebSocket socket, SemaphoreSlim gate, SignalingMessage msg, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open) return;
        var json = JsonSerializer.SerializeToUtf8Bytes(msg);
        await gate.WaitAsync(ct);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(json, WebSocketMessageType.Text, true, ct);
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        try { await _app.StopAsync(); }
        finally { await _app.DisposeAsync(); _app = null; }
    }
}
