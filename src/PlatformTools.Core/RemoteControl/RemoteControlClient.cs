using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PlatformTools.App.Services;

namespace PlatformTools.Core.RemoteControl;

public enum RemoteSessionRole { None, WaitingHost, Hosting, Controlling }

public sealed record IncomingPairingRequest(string SessionId, string TargetDeviceId, string SessionFingerprint, string? UnattendedPasscode = null);
public sealed record EncodedRemoteFrame(int Width, int Height, string Encoding, byte[] Payload);

/// <summary>
/// Core P2P remote control client coordinating persistent DeviceIdentity, WebSocket signaling,
/// pairing authorization, E2EE (ECDH P-256 + AES-256-GCM), LAN direct P2P data channel,
/// binary media framing with RTT backpressure, heartbeat keep-alive, and session gating.
/// </summary>
public sealed class RemoteControlClient : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ConcurrentDictionary<uint, DateTimeOffset> _sentAt = new();
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _receiveCts;
    private CancellationTokenSource? _heartbeatCts;
    private RemoteSessionCipher? _cipher;
    private LanDirectTransport? _lanDirect;
    private UdpHolePunchTransport? _udpP2p;
    private string[]? _pendingPeerUdpCandidates;
    private bool _peerSupportsDirectControl;
    public bool PeerSupportsDeltaFrames { get; private set; }
    private RemoteSessionPermissions _pendingPermissions = new();
    private string? _peerIdentityPublicKey;
    private string? _lastSignalingUrl;
    private string? _resumeToken;
    private readonly ConcurrentDictionary<string, IncomingFileTransfer> _incomingFiles = new(StringComparer.Ordinal);
    private int _inFlightFrames;
    private uint _nextSeq;
    private DateTimeOffset _lastFrameSentAt = DateTimeOffset.MinValue;
    private volatile bool _explicitlyStopped;

    public string DeviceId => _identity.DeviceId;
    public RemoteControlSession? Session { get; private set; }
    public RemoteSessionRole Role { get; private set; } = RemoteSessionRole.None;
    public bool HasActiveSession => Session is not null || Role != RemoteSessionRole.None;
    public int RttMs { get; private set; }
    public int AdaptiveQualityOffset { get; private set; }
    public ConnectionPathMode ActivePathMode { get; private set; } = ConnectionPathMode.Relayed;
    public string ActivePathDetail { get; private set; } = "中继";
    public string[]? StunServers { get; set; }
    public string? CustomStunServer { get; set; }
    public string? FileReceiveDirectory { get; set; }
    public string? ResumeToken => _resumeToken;
    public bool IsE2eeReady => _cipher?.IsReady == true;

    public event EventHandler<string>? PairingCodeCreated;
    public event EventHandler<IncomingPairingRequest>? IncomingPairingRequested;
    public event EventHandler<RemoteControlSession>? SessionPending;
    public event EventHandler<RemoteControlSession>? SessionAuthorized;
    public event EventHandler<string>? SessionEnded;
    public event EventHandler<EncodedRemoteFrame>? FrameReceived;
    public event EventHandler<RemoteInputEvent>? InputReceived;
    public event EventHandler<string>? StatusMessage;
    public event EventHandler? StateChanged;
    public event EventHandler<bool>? HostModeSynced;
    public event EventHandler<int>? MonitorListReceived;
    public event EventHandler<int>? MonitorSelectedByPeer;
    public event EventHandler<string>? ClipboardReceived;
    public event EventHandler<(ConnectionPathMode Path, int RttMs)>? TelemetryUpdated;
    public event EventHandler? E2eeReady;
    public event EventHandler<string>? SessionResumed;
    public event EventHandler<(string FileName, string SavedPath)>? FileReceived;
    public event EventHandler<RemoteAudioFrame>? AudioFrameReceived;

    private sealed class IncomingFileTransfer(string fileName, string tempPath, FileStream stream, long expectedSize, int totalChunks) : IDisposable
    {
        public string FileName { get; } = fileName;
        public string TempPath { get; } = tempPath;
        public FileStream Stream { get; } = stream;
        public long ExpectedSize { get; } = expectedSize;
        public int TotalChunks { get; } = totalChunks;
        public int ReceivedChunks;
        public void Dispose()
        {
            Stream.Dispose();
            try { if (File.Exists(TempPath)) File.Delete(TempPath); } catch { }
        }
    }

    public RemoteControlClient() : this(null) { }

    internal RemoteControlClient(SecretStore? secretStore)
    {
        _identity = DeviceIdentity.LoadOrCreate(secretStore ?? new SecretStore());
    }

    public static async Task<(bool Ok, int RttMs, string Message)> TestSignalingConnectionAsync(string signalingUrl, int timeoutMs = 5000, CancellationToken ct = default)
    {
        var trimmed = (signalingUrl ?? "").Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || (uri.Scheme != "ws" && uri.Scheme != "wss"))
            return (false, 0, "地址格式不正确，需以 ws:// 或 wss:// 开头。");

        using var socket = new ClientWebSocket();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeoutMs);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await socket.ConnectAsync(uri, linked.Token);
            sw.Stop();
            var rtt = Math.Max(1, (int)sw.ElapsedMilliseconds);
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "test", CancellationToken.None); } catch { }
            return (true, rtt, $"连接成功（{rtt} ms）· 信令节点与密钥均可用。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, 0, "连接超时：请检查服务器 IP、端口以及防火墙是否已放行。");
        }
        catch (WebSocketException ex)
        {
            var msg = ex.Message ?? "";
            if (msg.Contains("401", StringComparison.OrdinalIgnoreCase))
                return (false, 0, "连接被拒绝（401）：访问密钥（token）缺失或不正确。");
            if (uri.Scheme == "wss" && (msg.Contains("SSL", StringComparison.OrdinalIgnoreCase) || msg.Contains("TLS", StringComparison.OrdinalIgnoreCase) || msg.Contains("remote server", StringComparison.OrdinalIgnoreCase)))
                return (false, 0, "无法建立 WSS 连接：若未配置 HTTPS 反向代理，请将 wss:// 改为 ws://。");
            return (false, 0, $"连接失败：{msg}");
        }
        catch (Exception ex)
        {
            return (false, 0, $"连接失败：{ex.Message}");
        }
    }

    public async Task ConnectSignalingAsync(string signalingUrl, CancellationToken ct = default)
    {
        if (_socket is { State: WebSocketState.Open }) return;
        _explicitlyStopped = false;
        _lastSignalingUrl = signalingUrl.Trim();
        _receiveCts?.Cancel();
        _heartbeatCts?.Cancel();
        _socket?.Dispose();
        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(new Uri(_lastSignalingUrl), ct);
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
        _heartbeatCts = new CancellationTokenSource();
        _ = ReceiveLoopAsync(_socket, _receiveCts.Token);
        _ = HeartbeatLoopAsync(_socket, _heartbeatCts.Token);
    }

    public async Task CreatePairingCodeAsync(string signalingUrl, bool permanent = false, string? preferredCode = null, CancellationToken ct = default)
    {
        await ConnectSignalingAsync(signalingUrl, ct);
        await SendAsync(new SignalingMessage
        {
            Type = "create_pairing",
            PermanentPairing = permanent,
            PairingCode = permanent ? preferredCode : null
        }, ct);
    }

    public async Task RequestPairingAsync(string signalingUrl, string pairingCode, RemoteSessionPermissions permissions, string? unattendedPasscode = null, CancellationToken ct = default)
    {
        _pendingPermissions = permissions;
        await ConnectSignalingAsync(signalingUrl, ct);
        await SendAsync(new SignalingMessage
        {
            Type = "pair_request",
            PairingCode = pairingCode.Trim(),
            UnattendedPasscode = string.IsNullOrWhiteSpace(unattendedPasscode) ? null : unattendedPasscode.Trim()
        }, ct);
    }

    public async Task AcceptPairingAsync(string sessionId, string fingerprint, RemoteSessionPermissions permissions, CancellationToken ct = default)
    {
        ResetTelemetry();
        Session = new RemoteControlSession(sessionId, fingerprint, permissions);
        Session.Authorize(ConnectionPathMode.Relayed);
        ActivePathMode = ConnectionPathMode.Relayed;
        Role = RemoteSessionRole.Hosting;
        StateChanged?.Invoke(this, EventArgs.Empty);

        await SendAsync(new SignalingMessage { Type = "pair_response", SessionId = sessionId, Accepted = true }, ct);

        _cipher?.Dispose();
        _cipher = new RemoteSessionCipher();
        await SendE2eeKeyAsync(sessionId, ct);

        await StartHostLanDirectAsync(sessionId, fingerprint, ct);
        _ = StartUdpP2pAsync(sessionId, fingerprint);
        await SendModeSyncAsync(permissions.AllowControl, ct);

        SessionAuthorized?.Invoke(this, Session);
    }

    public async Task RejectPairingAsync(string sessionId, string reason = "Host rejected", CancellationToken ct = default)
    {
        await SendAsync(new SignalingMessage { Type = "pair_response", SessionId = sessionId, Accepted = false, Reason = reason }, ct);
    }

    public void SetMode(RemoteControlMode mode) => Session?.SetMode(mode);

    public async Task SendModeSyncAsync(bool allowControl, CancellationToken ct = default)
    {
        Session?.SetMode(allowControl ? RemoteControlMode.AllowControl : RemoteControlMode.ViewOnly);
        if (Session is not { IsAuthenticated: true, IsRevoked: false }) return;
        await SendAsync(new SignalingMessage
        {
            Type = "mode_sync",
            SessionId = Session.SessionId,
            AllowControl = allowControl
        }, ct);
    }

    public async Task SendMonitorListAsync(int monitorCount, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, IsRevoked: false }) return;
        await SendAsync(new SignalingMessage
        {
            Type = "monitor_list",
            SessionId = Session.SessionId,
            MonitorCount = Math.Max(1, monitorCount)
        }, ct);
    }

    public async Task SendSelectMonitorAsync(int monitorIndex, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, IsRevoked: false }) return;
        await SendAsync(new SignalingMessage
        {
            Type = "select_monitor",
            SessionId = Session.SessionId,
            MonitorIndex = Math.Max(0, monitorIndex)
        }, ct);
    }

    public async Task SendClipboardAsync(string text, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, IsRevoked: false }) return;
        if (string.IsNullOrEmpty(text) || text.Length > 32768) return;
        var payload = text;
        if (_cipher is { IsReady: true } cipher)
        {
            var encrypted = cipher.Encrypt(Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes("clip:" + Session.SessionId));
            payload = "e2ee:" + Convert.ToBase64String(encrypted);
        }
        await SendAsync(new SignalingMessage
        {
            Type = "clipboard_sync",
            SessionId = Session.SessionId,
            ClipboardText = payload
        }, ct);
    }

    public async Task ResumeSessionAsync(CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, IsRevoked: false } active || string.IsNullOrEmpty(_resumeToken))
            return;
        await SendAsync(new SignalingMessage
        {
            Type = "session_resume",
            SessionId = active.SessionId,
            ResumeToken = _resumeToken
        }, ct);
    }

    public async Task SendFileAsync(string filePath, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, IsRevoked: false } session) return;
        var info = new FileInfo(filePath);
        if (!info.Exists) throw new FileNotFoundException("File not found.", filePath);
        const long maxFileBytes = 50L * 1024 * 1024;
        if (info.Length > maxFileBytes) throw new InvalidOperationException("单文件传输上限为 50 MiB / File exceeds 50 MiB limit.");

        const int chunkBytes = 32 * 1024;
        var transferId = Guid.NewGuid().ToString("N")[..12];
        var totalChunks = (int)Math.Max(1, (info.Length + chunkBytes - 1) / chunkBytes);
        var safeName = Path.GetFileName(info.Name);

        await SendAsync(new SignalingMessage
        {
            Type = "file_offer",
            SessionId = session.SessionId,
            FileTransferId = transferId,
            FileName = safeName,
            FileSize = info.Length,
            TotalChunks = totalChunks
        }, ct);

        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[chunkBytes];
        for (var i = 0; i < totalChunks; i++)
        {
            var read = await fs.ReadAsync(buffer.AsMemory(0, chunkBytes), ct);
            var slice = buffer.AsSpan(0, read);
            string encoded;
            if (_cipher is { IsReady: true } cipher)
            {
                var aad = Encoding.UTF8.GetBytes($"file:{session.SessionId}:{transferId}:{i}");
                encoded = "e2ee:" + Convert.ToBase64String(cipher.Encrypt(slice, aad));
            }
            else
            {
                encoded = Convert.ToBase64String(slice);
            }
            await SendAsync(new SignalingMessage
            {
                Type = "file_chunk",
                SessionId = session.SessionId,
                FileTransferId = transferId,
                ChunkIndex = i,
                TotalChunks = totalChunks,
                FileChunkBase64 = encoded
            }, ct);
        }

        await SendAsync(new SignalingMessage
        {
            Type = "file_complete",
            SessionId = session.SessionId,
            FileTransferId = transferId
        }, ct);
    }

    public async Task SendAudioFrameAsync(byte[] pcm16Data, int sampleRate = 24000, int channels = 1, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, IsRevoked: false } session || pcm16Data.Length == 0 || pcm16Data.Length > 32768)
            return;
        string payload;
        if (_cipher is { IsReady: true } cipher)
        {
            var encrypted = cipher.Encrypt(pcm16Data, Encoding.UTF8.GetBytes("audio:" + session.SessionId));
            payload = "e2ee:" + Convert.ToBase64String(encrypted);
        }
        else
        {
            payload = Convert.ToBase64String(pcm16Data);
        }
        await SendAsync(new SignalingMessage
        {
            Type = "audio_frame",
            SessionId = session.SessionId,
            AudioPayloadBase64 = payload,
            AudioSampleRate = sampleRate,
            AudioChannels = channels
        }, ct);
    }

    public async Task SendEncodedFrameAsync(int width, int height, string encoding, byte[] payload, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, IsRevoked: false } session) return;

        // Backpressure: allow 3 in-flight frames on Direct P2P or low-RTT domestic relay (<150ms), 2 on high-RTT relay.
        var maxInFlight = ActivePathMode == ConnectionPathMode.Direct || (RttMs > 0 && RttMs < 150) ? 3 : 2;
        if (Volatile.Read(ref _inFlightFrames) >= maxInFlight)
        {
            if (DateTimeOffset.UtcNow - _lastFrameSentAt < TimeSpan.FromSeconds(1.5))
                return;
            Interlocked.Exchange(ref _inFlightFrames, 0);
        }

        var seq = Interlocked.Increment(ref _nextSeq);
        byte flags = string.Equals(encoding, "jpeg-rect", StringComparison.OrdinalIgnoreCase)
            ? (byte)(RemoteBinaryFrame.FlagJpeg | RemoteBinaryFrame.FlagDeltaRect)
            : (string.Equals(encoding, "jpeg", StringComparison.OrdinalIgnoreCase) ? RemoteBinaryFrame.FlagJpeg : (byte)0);

        var wirePayload = payload;
        if (_cipher is { IsReady: true } cipher)
        {
            flags |= RemoteBinaryFrame.FlagEncrypted;
            wirePayload = cipher.Encrypt(payload, BuildFrameAad(session.SessionId, seq));
        }

        var packet = RemoteBinaryFrame.Pack(session.SessionId, width, height, flags, seq, wirePayload);
        if (packet.Length > SignalingMessage.MaxMediaMessageBytes) return;

        Interlocked.Increment(ref _inFlightFrames);
        _lastFrameSentAt = DateTimeOffset.UtcNow;
        _sentAt[seq] = _lastFrameSentAt;

        if (_lanDirect is { IsConnected: true } direct)
        {
            try
            {
                await direct.SendFrameAsync(packet, ct);
                return;
            }
            catch
            {
                ActivePathMode = _udpP2p is { IsConnected: true } ? ConnectionPathMode.Direct : ConnectionPathMode.Relayed;
                ActivePathDetail = _udpP2p is { IsConnected: true } u ? (u.IsLanRemote ? "局域网 UDP 直连" : "公网 UDP 直连") : "中继";
                TelemetryUpdated?.Invoke(this, (ActivePathMode, RttMs));
            }
        }

        if (_udpP2p is { IsConnected: true } udp)
        {
            try
            {
                await udp.SendFrameAsync(packet, ct);
                return;
            }
            catch
            {
                ActivePathMode = ConnectionPathMode.Relayed;
                ActivePathDetail = "中继";
                TelemetryUpdated?.Invoke(this, (ActivePathMode, RttMs));
            }
        }

        await SendBinaryAsync(packet, ct);
    }

    public async Task SendInputAsync(RemoteInputEvent ev, CancellationToken ct = default)
    {
        if (Session is not { IsAuthenticated: true, Mode: RemoteControlMode.AllowControl } session) return;
        var json = JsonSerializer.Serialize(ev);
        if (_cipher is { IsReady: true } cipher)
        {
            var encrypted = cipher.Encrypt(Encoding.UTF8.GetBytes(json), Encoding.UTF8.GetBytes("input:" + session.SessionId));
            json = "e2ee:" + Convert.ToBase64String(encrypted);
        }

        // Send input directly over LAN/UDP P2P when peer supports Direct P2P control (avoids cloud relay latency),
        // falling back to WebSocket signaling automatically for older peers or relay-only sessions.
        if (_peerSupportsDirectControl)
        {
            var directPacket = RemoteBinaryFrame.PackInput(json);
            if (await TrySendDirectAsync(directPacket, ct))
                return;
        }

        await SendAsync(new SignalingMessage
        {
            Type = "input_event",
            SessionId = session.SessionId,
            InputEventJson = json
        }, ct);
    }

    public async Task StopSessionAsync(string reason = "stopped")
    {
        _explicitlyStopped = true;
        if (Session is { } active && _socket is { State: WebSocketState.Open })
        {
            try { await SendAsync(new SignalingMessage { Type = "session_revoke", SessionId = active.SessionId, Reason = reason }, CancellationToken.None); }
            catch { }
        }
        Session?.Revoke();
        Session = null;
        Role = RemoteSessionRole.None;
        _peerIdentityPublicKey = null;
        _resumeToken = null;
        foreach (var kv in _incomingFiles)
            if (_incomingFiles.TryRemove(kv.Key, out var transfer)) transfer.Dispose();
        ResetTelemetry();

        _heartbeatCts?.Cancel();
        _heartbeatCts?.Dispose();
        _heartbeatCts = null;

        _receiveCts?.Cancel();
        _receiveCts?.Dispose();
        _receiveCts = null;

        if (_lanDirect is { } direct)
        {
            _lanDirect = null;
            await direct.DisposeAsync();
        }
        if (_udpP2p is { } udp)
        {
            _udpP2p = null;
            await udp.DisposeAsync();
        }
        _pendingPeerUdpCandidates = null;
        _cipher?.Dispose();
        _cipher = null;

        _socket?.Dispose();
        _socket = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
        SessionEnded?.Invoke(this, reason);
    }

    private void ResetTelemetry()
    {
        Interlocked.Exchange(ref _inFlightFrames, 0);
        _nextSeq = 0;
        _sentAt.Clear();
        _peerSupportsDirectControl = false;
        PeerSupportsDeltaFrames = false;
        RttMs = 0;
        AdaptiveQualityOffset = 0;
        ActivePathMode = ConnectionPathMode.Relayed;
        ActivePathDetail = "中继";
    }

    private async Task SendE2eeKeyAsync(string sessionId, CancellationToken ct = default)
    {
        if (_cipher is null) return;
        await SendAsync(new SignalingMessage
        {
            Type = "e2ee_key",
            SessionId = sessionId,
            EphemeralPublicKey = _cipher.EphemeralPublicKeyBase64,
            EphemeralSignature = _cipher.SignEphemeralKey(_identity, sessionId),
            DirectControlSupported = true,
            DeltaFramesSupported = true
        }, ct);
    }

    private async Task StartHostLanDirectAsync(string sessionId, string fingerprint, CancellationToken ct)
    {
        try
        {
            if (_lanDirect is { } prev) await prev.DisposeAsync();
            var direct = new LanDirectTransport();
            direct.FrameReceived += (_, bytes) => HandleBinaryFrame(bytes);
            direct.Connected += (_, _) =>
            {
                ActivePathMode = ConnectionPathMode.Direct;
                ActivePathDetail = direct.IsIpv6Connection ? "IPv6 直连" : "局域网直连";
                TelemetryUpdated?.Invoke(this, (ActivePathMode, RttMs));
                StateChanged?.Invoke(this, EventArgs.Empty);
            };
            var candidates = direct.StartHostListener(sessionId, fingerprint);
            _lanDirect = direct;
            if (candidates.Length > 0)
            {
                await SendAsync(new SignalingMessage
                {
                    Type = "direct_candidates",
                    SessionId = sessionId,
                    DirectCandidates = candidates
                }, ct);
            }
        }
        catch { /* LAN direct listener is best-effort; relay remains active. */ }
    }

    private async Task TryConnectLanDirectAsync(string sessionId, string fingerprint, string[] candidates)
    {
        var direct = new LanDirectTransport();
        direct.FrameReceived += (_, bytes) => HandleBinaryFrame(bytes);
        try
        {
            if (await direct.TryConnectControllerAsync(candidates, sessionId, fingerprint, timeoutMs: 500))
            {
                if (_lanDirect is { } prev) await prev.DisposeAsync();
                _lanDirect = direct;
                ActivePathMode = ConnectionPathMode.Direct;
                ActivePathDetail = direct.IsIpv6Connection ? "IPv6 直连" : "局域网直连";
                TelemetryUpdated?.Invoke(this, (ActivePathMode, RttMs));
                StateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }
        catch { }
        await direct.DisposeAsync();
    }

    private async Task StartUdpP2pAsync(string sessionId, string fingerprint)
    {
        try
        {
            if (_udpP2p is { } prev) await prev.DisposeAsync();
            var udp = new UdpHolePunchTransport();
            udp.FrameReceived += (_, bytes) => HandleBinaryFrame(bytes);
            udp.Connected += (_, _) =>
            {
                if (_lanDirect is not { IsConnected: true })
                {
                    ActivePathMode = ConnectionPathMode.Direct;
                    ActivePathDetail = udp.IsLanRemote ? "局域网 UDP 直连" : "公网 UDP 直连";
                    TelemetryUpdated?.Invoke(this, (ActivePathMode, RttMs));
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
            };
            var candidates = await udp.StartAndGatherCandidatesAsync(sessionId, fingerprint, ResolveStunServers());
            _udpP2p = udp;
            if (candidates.Length > 0)
            {
                await SendAsync(new SignalingMessage
                {
                    Type = "udp_candidates",
                    SessionId = sessionId,
                    UdpCandidates = candidates
                }, CancellationToken.None);
            }
            if (_pendingPeerUdpCandidates is { Length: > 0 } pending)
            {
                _pendingPeerUdpCandidates = null;
                udp.StartPunching(pending);
            }
        }
        catch { /* UDP hole punching is best-effort; relay remains active. */ }
    }

    internal string[]? ResolveStunServers() => BuildStunServerList(StunServers, CustomStunServer, _lastSignalingUrl);

    internal static string[]? BuildStunServerList(string[]? explicitServers, string? customStun, string? signalingUrl)
    {
        var list = new System.Collections.Generic.List<string>();
        if (!string.IsNullOrWhiteSpace(customStun))
        {
            var trimmed = customStun.Trim();
            list.Add(trimmed.Contains(':') ? trimmed : $"{trimmed}:3478");
        }
        else if (!string.IsNullOrWhiteSpace(signalingUrl) && Uri.TryCreate(signalingUrl.Trim(), UriKind.Absolute, out var uri))
        {
            var host = uri.Host;
            if (!string.IsNullOrWhiteSpace(host) &&
                !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                !host.Equals("127.0.0.1", StringComparison.Ordinal) &&
                !host.Equals("::1", StringComparison.Ordinal) &&
                !host.EndsWith(".trycloudflare.com", StringComparison.OrdinalIgnoreCase))
            {
                var formatted = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
                list.Add($"{formatted}:3478");
            }
        }

        if (explicitServers is { Length: > 0 })
            list.AddRange(explicitServers);
        else if (list.Count > 0)
            list.AddRange(StunClient.DefaultStunServers);

        return list.Count > 0 ? System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Distinct(list, StringComparer.OrdinalIgnoreCase)) : null;
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (socket.State != WebSocketState.Open) break;
                await SendAsync(new SignalingMessage { Type = "heartbeat" }, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var unexpectedDisconnect = false;
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await socket.ReceiveAsync(buffer, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        unexpectedDisconnect = !_explicitlyStopped;
                        return;
                    }
                    if (ms.Length + res.Count > SignalingMessage.MaxMediaMessageBytes)
                        throw new InvalidOperationException("Received frame exceeds 4 MiB limit.");
                    ms.Write(buffer, 0, res.Count);
                }
                while (!res.EndOfMessage);

                var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
                if (res.MessageType == WebSocketMessageType.Binary)
                {
                    HandleBinaryFrame(span);
                    continue;
                }

                var msg = JsonSerializer.Deserialize<SignalingMessage>(span);
                if (msg is null) continue;
                HandleMessage(msg);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            unexpectedDisconnect = !_explicitlyStopped;
            StatusMessage?.Invoke(this, ex.Message);
        }
        finally
        {
            if (unexpectedDisconnect && !ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(_lastSignalingUrl))
                _ = TryReconnectSignalingAsync(_lastSignalingUrl);
        }
    }

    private async Task TryReconnectSignalingAsync(string url)
    {
        int[] delaysMs = [1000, 2000, 4000];
        for (var i = 0; i < delaysMs.Length; i++)
        {
            if (_explicitlyStopped) return;
            StatusMessage?.Invoke(this, $"信令连接中断，正在尝试第 {i + 1}/{delaysMs.Length} 次重连…");
            await Task.Delay(delaysMs[i]);
            if (_explicitlyStopped) return;
            try
            {
                await ConnectSignalingAsync(url);
                if (Session is { IsAuthenticated: true, IsRevoked: false } && !string.IsNullOrEmpty(_resumeToken))
                    await ResumeSessionAsync();
                StatusMessage?.Invoke(this, "信令已自动重连。");
                return;
            }
            catch { }
        }
        StatusMessage?.Invoke(this, "信令重连失败，请检查网络或重新连接。");
    }

    private void HandleBinaryFrame(ReadOnlySpan<byte> packet)
    {
        if (RemoteBinaryFrame.TryUnpackAck(packet, out var ackSeq))
        {
            _peerSupportsDirectControl = true;
            HandleFrameAck(ackSeq);
            return;
        }
        if (RemoteBinaryFrame.TryUnpackInput(packet, out var directInputJson))
        {
            _peerSupportsDirectControl = true;
            HandleInputJson(directInputJson);
            return;
        }
        if (Session is null || !RemoteBinaryFrame.TryUnpack(packet, out var frame) || frame is null) return;
        if (!string.Equals(frame.SessionId, Session.SessionId, StringComparison.Ordinal)) return;

        var payload = frame.Payload;
        if (frame.IsEncrypted)
        {
            if (_cipher is not { IsReady: true } cipher) return;
            try { payload = cipher.Decrypt(payload, BuildFrameAad(frame.SessionId, frame.Sequence)); }
            catch { return; }
        }

        var encoding = frame.IsDeltaRect ? "jpeg-rect" : (frame.IsJpeg ? "jpeg" : "bgra-gzip");
        var gateFrame = new RemoteScreenFrame(frame.Width, frame.Height, payload, DateTimeOffset.UtcNow);
        if (Session.TryAcceptFrame(gateFrame))
            FrameReceived?.Invoke(this, new EncodedRemoteFrame(frame.Width, frame.Height, encoding, payload));

        // Send frame ACK over Direct P2P when connected (sub-5ms on LAN instead of cloud relay RTT!)
        var seq = frame.Sequence;
        var sid = Session.SessionId;
        _ = SendAckFastAsync(sid, seq);
    }

    private async Task SendAckFastAsync(string sessionId, uint sequence)
    {
        if (_peerSupportsDirectControl && await TrySendDirectAsync(RemoteBinaryFrame.PackAck(sequence), CancellationToken.None))
            return;
        await SendAsync(new SignalingMessage
        {
            Type = "frame_ack",
            SessionId = sessionId,
            Sequence = sequence
        }, CancellationToken.None);
    }

    private async Task<bool> TrySendDirectAsync(byte[] packet, CancellationToken ct)
    {
        if (_lanDirect is { IsConnected: true } direct)
        {
            try { await direct.SendFrameAsync(packet, ct); return true; }
            catch { }
        }
        if (_udpP2p is { IsConnected: true } udp)
        {
            try { await udp.SendFrameAsync(packet, ct); return true; }
            catch { }
        }
        return false;
    }

    private void HandleFrameAck(uint sequence)
    {
        if (Interlocked.Decrement(ref _inFlightFrames) < 0)
            Interlocked.Exchange(ref _inFlightFrames, 0);
        if (_sentAt.TryRemove(sequence, out var sent))
        {
            RttMs = Math.Max(1, (int)(DateTimeOffset.UtcNow - sent).TotalMilliseconds);
            AdaptiveQualityOffset = ActivePathMode == ConnectionPathMode.Direct
                ? 10
                : (RttMs > 350 ? -18 : RttMs > 220 ? -12 : RttMs > 120 ? -6 : 0);
            TelemetryUpdated?.Invoke(this, (ActivePathMode, RttMs));
        }
        if (_sentAt.Count > 32)
        {
            var cutoff = DateTimeOffset.UtcNow.AddSeconds(-5);
            foreach (var kv in _sentAt)
                if (kv.Value < cutoff) _sentAt.TryRemove(kv.Key, out _);
        }
    }

    private void HandleInputJson(string inputJson)
    {
        if (Session is null) return;
        if (inputJson.StartsWith("e2ee:", StringComparison.Ordinal))
        {
            if (_cipher is not { IsReady: true } cipher) return;
            try
            {
                var plain = cipher.Decrypt(Convert.FromBase64String(inputJson[5..]), Encoding.UTF8.GetBytes("input:" + Session.SessionId));
                inputJson = Encoding.UTF8.GetString(plain);
            }
            catch { return; }
        }
        var ev = JsonSerializer.Deserialize<RemoteInputEvent>(inputJson);
        if (ev is not null && Session.TryAcceptInput(ev))
            InputReceived?.Invoke(this, ev);
    }

    private void HandleMessage(SignalingMessage msg)
    {
        switch (msg.Type)
        {
            case "registered":
                StatusMessage?.Invoke(this, "信令已连接");
                break;
            case "heartbeat_ack":
                break;
            case "pairing_created":
                if (!string.IsNullOrEmpty(msg.PairingCode))
                    PairingCodeCreated?.Invoke(this, msg.PairingCode);
                break;
            case "pair_pending":
                if (msg.SessionId is not null && msg.SessionFingerprint is not null)
                {
                    _peerIdentityPublicKey = msg.PeerPublicKey;
                    Session = new RemoteControlSession(msg.SessionId, msg.SessionFingerprint, _pendingPermissions);
                    Role = RemoteSessionRole.WaitingHost;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    SessionPending?.Invoke(this, Session);
                }
                break;
            case "pair_incoming":
                if (msg.SessionId is not null && msg.TargetDeviceId is not null && msg.SessionFingerprint is not null)
                {
                    _peerIdentityPublicKey = msg.PeerPublicKey;
                    _resumeToken = msg.ResumeToken;
                    IncomingPairingRequested?.Invoke(this, new IncomingPairingRequest(msg.SessionId, msg.TargetDeviceId, msg.SessionFingerprint, msg.UnattendedPasscode));
                }
                break;
            case "pair_result":
                if (msg.Accepted && Session is not null)
                {
                    ResetTelemetry();
                    _resumeToken = msg.ResumeToken;
                    Session.Authorize(ConnectionPathMode.Relayed);
                    ActivePathMode = ConnectionPathMode.Relayed;
                    Role = RemoteSessionRole.Controlling;
                    _cipher?.Dispose();
                    _cipher = new RemoteSessionCipher();
                    _ = SendE2eeKeyAsync(Session.SessionId);
                    _ = StartUdpP2pAsync(Session.SessionId, Session.SessionFingerprint);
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
            case "session_resume_token":
                if (Session is not null && msg.SessionId == Session.SessionId && !string.IsNullOrEmpty(msg.ResumeToken))
                    _resumeToken = msg.ResumeToken;
                break;
            case "session_resumed":
                if (Session is not null && msg.SessionId == Session.SessionId)
                {
                    StatusMessage?.Invoke(this, "会话已无感恢复。");
                    SessionResumed?.Invoke(this, Session.SessionId);
                }
                break;
            case "file_offer":
                HandleFileOffer(msg);
                break;
            case "file_chunk":
                HandleFileChunk(msg);
                break;
            case "file_complete":
                HandleFileComplete(msg);
                break;
            case "audio_frame":
                HandleAudioFrame(msg);
                break;
            case "e2ee_key":
                if (Session is null || string.IsNullOrWhiteSpace(msg.EphemeralPublicKey) || string.IsNullOrWhiteSpace(msg.EphemeralSignature)) break;
                if (!string.IsNullOrWhiteSpace(_peerIdentityPublicKey) &&
                    !RemoteSessionCipher.VerifyPeerEphemeralKey(_peerIdentityPublicKey, Session.SessionId, msg.EphemeralPublicKey, msg.EphemeralSignature))
                {
                    StatusMessage?.Invoke(this, "E2EE 密钥签名校验失败，已终止会话。");
                    _ = StopSessionAsync("E2EE signature verification failed");
                    break;
                }
                _cipher ??= new RemoteSessionCipher();
                _cipher.DeriveSharedKey(msg.EphemeralPublicKey, Session.SessionId);
                if (msg.DirectControlSupported) _peerSupportsDirectControl = true;
                if (msg.DeltaFramesSupported) PeerSupportsDeltaFrames = true;
                E2eeReady?.Invoke(this, EventArgs.Empty);
                StateChanged?.Invoke(this, EventArgs.Empty);
                break;
            case "direct_candidates":
                if (Session is { IsAuthenticated: true } activeSession && Role == RemoteSessionRole.Controlling && msg.DirectCandidates is { Length: > 0 })
                    _ = TryConnectLanDirectAsync(activeSession.SessionId, activeSession.SessionFingerprint, msg.DirectCandidates);
                break;
            case "udp_candidates":
                if (Session is { IsAuthenticated: true } && msg.UdpCandidates is { Length: > 0 })
                {
                    if (_udpP2p is { } activeUdp)
                        activeUdp.StartPunching(msg.UdpCandidates);
                    else
                        _pendingPeerUdpCandidates = msg.UdpCandidates;
                }
                break;
            case "frame_ack":
                HandleFrameAck(msg.Sequence);
                break;
            case "mode_sync":
                if (Session is null) break;
                Session.SetMode(msg.AllowControl ? RemoteControlMode.AllowControl : RemoteControlMode.ViewOnly);
                HostModeSynced?.Invoke(this, msg.AllowControl);
                break;
            case "monitor_list":
                MonitorListReceived?.Invoke(this, Math.Max(1, msg.MonitorCount));
                break;
            case "select_monitor":
                MonitorSelectedByPeer?.Invoke(this, Math.Max(0, msg.MonitorIndex));
                break;
            case "clipboard_sync":
                if (Session is null || string.IsNullOrEmpty(msg.ClipboardText)) break;
                var clipText = msg.ClipboardText;
                if (clipText.StartsWith("e2ee:", StringComparison.Ordinal))
                {
                    if (_cipher is not { IsReady: true } cipher) break;
                    try
                    {
                        var plain = cipher.Decrypt(Convert.FromBase64String(clipText[5..]), Encoding.UTF8.GetBytes("clip:" + Session.SessionId));
                        clipText = Encoding.UTF8.GetString(plain);
                    }
                    catch { break; }
                }
                ClipboardReceived?.Invoke(this, clipText);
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
                if (msg.InputEventJson is not null)
                    HandleInputJson(msg.InputEventJson);
                break;
            case "session_revoked":
                _ = StopSessionAsync("会话已被对端撤销。");
                break;
            case "error":
                StatusMessage?.Invoke(this, msg.Reason ?? "信令错误");
                break;
        }
    }

    private void HandleFileOffer(SignalingMessage msg)
    {
        if (Session is null || string.IsNullOrWhiteSpace(msg.FileTransferId) || string.IsNullOrWhiteSpace(msg.FileName)) return;
        const long maxFileBytes = 50L * 1024 * 1024;
        if (msg.FileSize < 0 || msg.FileSize > maxFileBytes || msg.TotalChunks <= 0) return;
        var safeName = Path.GetFileName(msg.FileName);
        if (string.IsNullOrWhiteSpace(safeName)) return;
        try
        {
            var dir = !string.IsNullOrWhiteSpace(FileReceiveDirectory)
                ? FileReceiveDirectory
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "PlatformTools-Received");
            Directory.CreateDirectory(dir);
            var tempPath = Path.Combine(dir, $".{msg.FileTransferId}.part");
            var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
            _incomingFiles[msg.FileTransferId] = new IncomingFileTransfer(safeName, tempPath, fs, msg.FileSize, msg.TotalChunks);
        }
        catch { }
    }

    private void HandleFileChunk(SignalingMessage msg)
    {
        if (Session is null || string.IsNullOrWhiteSpace(msg.FileTransferId) || string.IsNullOrEmpty(msg.FileChunkBase64)) return;
        if (!_incomingFiles.TryGetValue(msg.FileTransferId, out var transfer)) return;
        try
        {
            byte[] data;
            if (msg.FileChunkBase64.StartsWith("e2ee:", StringComparison.Ordinal))
            {
                if (_cipher is not { IsReady: true } cipher) return;
                var aad = Encoding.UTF8.GetBytes($"file:{Session.SessionId}:{msg.FileTransferId}:{msg.ChunkIndex}");
                data = cipher.Decrypt(Convert.FromBase64String(msg.FileChunkBase64[5..]), aad);
            }
            else
            {
                data = Convert.FromBase64String(msg.FileChunkBase64);
            }
            lock (transfer)
            {
                transfer.Stream.Write(data, 0, data.Length);
                transfer.ReceivedChunks++;
            }
        }
        catch
        {
            if (_incomingFiles.TryRemove(msg.FileTransferId, out var failed)) failed.Dispose();
        }
    }

    private void HandleFileComplete(SignalingMessage msg)
    {
        if (string.IsNullOrWhiteSpace(msg.FileTransferId) || !_incomingFiles.TryRemove(msg.FileTransferId, out var transfer)) return;
        try
        {
            string tempPath;
            string safeName;
            lock (transfer)
            {
                transfer.Stream.Flush();
                transfer.Stream.Dispose();
                tempPath = transfer.TempPath;
                safeName = transfer.FileName;
            }
            var dir = Path.GetDirectoryName(tempPath)!;
            var target = Path.Combine(dir, safeName);
            if (File.Exists(target))
            {
                var stem = Path.GetFileNameWithoutExtension(safeName);
                var ext = Path.GetExtension(safeName);
                target = Path.Combine(dir, $"{stem}-{DateTime.Now:HHmmss}{ext}");
            }
            File.Move(tempPath, target);
            FileReceived?.Invoke(this, (safeName, target));
        }
        catch { transfer.Dispose(); }
    }

    private void HandleAudioFrame(SignalingMessage msg)
    {
        if (Session is null || string.IsNullOrEmpty(msg.AudioPayloadBase64)) return;
        try
        {
            byte[] pcm;
            if (msg.AudioPayloadBase64.StartsWith("e2ee:", StringComparison.Ordinal))
            {
                if (_cipher is not { IsReady: true } cipher) return;
                pcm = cipher.Decrypt(Convert.FromBase64String(msg.AudioPayloadBase64[5..]), Encoding.UTF8.GetBytes("audio:" + Session.SessionId));
            }
            else
            {
                pcm = Convert.FromBase64String(msg.AudioPayloadBase64);
            }
            AudioFrameReceived?.Invoke(this, new RemoteAudioFrame(pcm, msg.AudioSampleRate > 0 ? msg.AudioSampleRate : 24000, msg.AudioChannels > 0 ? msg.AudioChannels : 1));
        }
        catch { }
    }

    private static byte[] BuildFrameAad(string sessionId, uint seq)
    {
        var sid = Encoding.UTF8.GetBytes(sessionId);
        var aad = new byte[sid.Length + 4];
        sid.CopyTo(aad, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(aad.AsSpan(sid.Length, 4), seq);
        return aad;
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

    private async Task SendBinaryAsync(byte[] packet, CancellationToken ct)
    {
        if (_socket is not { State: WebSocketState.Open }) return;
        await _sendGate.WaitAsync(ct);
        try
        {
            if (_socket is { State: WebSocketState.Open })
                await _socket.SendAsync(packet, WebSocketMessageType.Binary, true, ct);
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
