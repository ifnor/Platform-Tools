using System;
using System.IO;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PlatformTools.App.Controls;
using PlatformTools.App.Models;
using PlatformTools.App.Services;
using PlatformTools.Core.RemoteControl;

namespace PlatformTools.App.Views;

public partial class RemoteControlView : UserControl
{
    private readonly DeviceIdentity _identity = new();
    private readonly RemoteSignalingHost _signalingHost = new();
    private readonly WindowsDesktopCapture _capture = new();
    private readonly WindowsDesktopInputBridge _inputBridge = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private enum SessionRole { None, WaitingHost, Hosting, Controlling }

    private RemoteControlSession? _session;
    private SessionRole _role = SessionRole.None;
    private RemoteViewerWindow? _viewerWindow;
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _receiveCts;
    private CancellationTokenSource? _captureCts;
    private string? _pendingIncomingSessionId;
    private string? _pendingIncomingFingerprint;

    public bool HasActive => _signalingHost.IsRunning || _session is not null;

    public RemoteControlView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => LocalizationService.Apply(this);
        ExposureModeBox.SelectionChanged += (_, _) => NamedTunnelPanel.IsVisible = ExposureModeBox.SelectedIndex == 2;
        BitrateSlider.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) BitrateValueText.Text = $"{(int)BitrateSlider.Value} kbps"; };
        FpsSlider.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) FpsValueText.Text = $"{(int)FpsSlider.Value} FPS"; };
        ModeBox.SelectionChanged += (_, _) =>
        {
            var mode = ModeBox.SelectedIndex == 1 ? RemoteControlMode.AllowControl : RemoteControlMode.ViewOnly;
            _session?.SetMode(mode);
        };
        _signalingHost.Changed += (_, _) => Dispatcher.UIThread.Post(UpdateHostUi);
        UpdateSessionUi();
    }

    private void UpdateSessionUi()
    {
        var idle = _role == SessionRole.None;
        GeneratePairingButton.IsEnabled = idle;
        ConnectPeerButton.IsEnabled = idle;
        ConnectPairingCodeBox.IsEnabled = idle;
        OpenViewerButton.IsVisible = _role == SessionRole.Controlling;
        OpenViewerButton.IsEnabled = _role == SessionRole.Controlling;
        StopSessionButton.IsEnabled = !idle;
        var hasCode = !string.IsNullOrWhiteSpace(HostPairingCodeBox.Text);
        CopyShareCodeButton.IsEnabled = hasCode;
        ExportPtlinkButton.IsEnabled = hasCode;
        PathStatusDot.Fill = new SolidColorBrush(Color.Parse(_role switch
        {
            SessionRole.Hosting or SessionRole.Controlling => "#36B58B",
            SessionRole.WaitingHost => "#3087EF",
            _ => "#8396B0"
        }));
    }

    public async Task StopAllAsync()
    {
        await StopSessionCoreAsync();
        await _signalingHost.StopAsync();
    }

    private void UpdateHostUi()
    {
        var running = _signalingHost.IsRunning;
        HostStatusText.Text = _signalingHost.StatusText;
        HostStatusDot.Fill = new SolidColorBrush(Color.Parse(running ? "#36B58B" : "#8396B0"));
        StartHostButton.IsEnabled = !running;
        StopHostButton.IsEnabled = running;
        CopyHostUrlButton.IsEnabled = running && !string.IsNullOrEmpty(_signalingHost.PublicWebSocketUrl);
        HostUrlText.Text = running ? _signalingHost.PublicWebSocketUrl : "";
    }

    private async void StartHost_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            StartHostButton.IsEnabled = false;
            HostStatusText.Text = "启动中…";
            var mode = ExposureModeBox.SelectedIndex switch
            {
                0 => SignalingExposureMode.LocalOnly,
                2 => SignalingExposureMode.CloudflareNamed,
                _ => SignalingExposureMode.CloudflareQuick
            };
            var url = await _signalingHost.StartAsync(new SignalingHostOptions(
                mode, 0, SignalTunnelBox.Text ?? "", SignalHostnameBox.Text ?? ""));
            SignalingUrlBox.Text = url;
            SessionStatusText.Text = "信令服务已开启，可生成配对码并分享信令地址。";
        }
        catch (Exception ex)
        {
            HostStatusText.Text = "启动失败";
            SessionStatusText.Text = ex.Message;
            UpdateHostUi();
        }
    }

    private async void StopHost_Click(object? sender, RoutedEventArgs e)
    {
        await StopSessionCoreAsync();
        await _signalingHost.StopAsync();
        SessionStatusText.Text = "信令服务已关闭。";
    }

    private async void CopyHostUrl_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && !string.IsNullOrEmpty(_signalingHost.PublicWebSocketUrl))
        {
            await clipboard.SetTextAsync(_signalingHost.PublicWebSocketUrl);
            SessionStatusText.Text = "信令地址已复制。";
        }
    }

    private async void GeneratePairing_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            await EnsureConnectedAsync();
            await SendAsync(new SignalingMessage { Type = "create_pairing" });
        }
        catch (Exception ex) { SessionStatusText.Text = ex.Message; }
    }

    private async void ConnectPeer_Click(object? sender, RoutedEventArgs e) => await ConnectPeerCoreAsync();

    public async Task ConnectWithProfileAsync(ShareProfile profile)
    {
        if (!profile.IsRemoteControl) return;
        SignalingUrlBox.Text = profile.Hostname;
        ConnectPairingCodeBox.Text = profile.PairingCode ?? "";
        await ConnectPeerCoreAsync();
    }

    private async Task ConnectPeerCoreAsync()
    {
        try
        {
            var raw = (ConnectPairingCodeBox.Text ?? "").Trim();
            if (raw.Length > 20)
            {
                try
                {
                    var parsed = ShareProfile.Parse(raw);
                    if (parsed.IsRemoteControl)
                    {
                        SignalingUrlBox.Text = parsed.Hostname;
                        raw = parsed.PairingCode ?? "";
                        ConnectPairingCodeBox.Text = raw;
                    }
                }
                catch { }
            }
            if (string.IsNullOrWhiteSpace(raw)) { SessionStatusText.Text = "请输入对端配对码或分享码 / Enter pairing or share code."; return; }
            await EnsureConnectedAsync();
            await SendAsync(new SignalingMessage { Type = "pair_request", PairingCode = raw });
        }
        catch (Exception ex) { SessionStatusText.Text = ex.Message; }
    }

    private async void CopyShareCode_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var code = (HostPairingCodeBox.Text ?? "").Trim();
            var url = (SignalingUrlBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(url)) return;
            var profile = ShareProfile.CreateRemote(Environment.MachineName, url, code);
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(profile.ToShareCode());
                SessionStatusText.Text = "一键连接分享码已复制，对方可在“连接服务”粘贴并直接连接。";
            }
        }
        catch (Exception ex) { SessionStatusText.Text = ex.Message; }
    }

    private async void ExportPtlink_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var code = (HostPairingCodeBox.Text ?? "").Trim();
            var url = (SignalingUrlBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(url)) return;
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            var (confirmed, password) = await ServiceDialogs.RequestPtlinkPasswordAsync(owner, creating: true);
            if (!confirmed) return;
            var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存远程控制 .ptlink 文件",
                SuggestedFileName = $"{Environment.MachineName}-remote.ptlink",
                DefaultExtension = "ptlink",
                FileTypeChoices = [new FilePickerFileType("Platform Tools") { Patterns = ["*.ptlink"] }]
            });
            if (file is null) return;
            var profile = ShareProfile.CreateRemote(Environment.MachineName, url, code);
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(profile.ToBinaryPtlink(password));
            SessionStatusText.Text = "已导出二进制 .ptlink 连接文件。";
        }
        catch (Exception ex) { SessionStatusText.Text = ex.Message; }
    }

    private async void AcceptPair_Click(object? sender, RoutedEventArgs e)
    {
        if (_pendingIncomingSessionId is null) return;
        var sessionId = _pendingIncomingSessionId;
        var fp = _pendingIncomingFingerprint ?? "";
        IncomingPairPanel.IsVisible = false;
        _pendingIncomingSessionId = null;

        var perms = new RemoteSessionPermissions(
            AllowControl: ModeBox.SelectedIndex == 1,
            BitrateKbps: (int)BitrateSlider.Value,
            TargetFps: (int)FpsSlider.Value);
        _session = new RemoteControlSession(sessionId, fp, perms);
        _session.Authorize(ConnectionPathMode.Relayed);
        _role = SessionRole.Hosting;
        UpdateSessionUi();

        await SendAsync(new SignalingMessage { Type = "pair_response", SessionId = sessionId, Accepted = true });
        PathStatusText.Text = "被控端共享中";
        SessionStatusText.Text = $"已授权会话 {fp}，正在共享本机桌面画面…";
        StartHostCaptureLoop();
    }

    private async void RejectPair_Click(object? sender, RoutedEventArgs e)
    {
        if (_pendingIncomingSessionId is null) return;
        var sessionId = _pendingIncomingSessionId;
        IncomingPairPanel.IsVisible = false;
        _pendingIncomingSessionId = null;
        await SendAsync(new SignalingMessage { Type = "pair_response", SessionId = sessionId, Accepted = false, Reason = "Host rejected" });
        SessionStatusText.Text = "已拒绝配对请求。";
    }

    private async void StopSession_Click(object? sender, RoutedEventArgs e)
    {
        await StopSessionCoreAsync();
        SessionStatusText.Text = "会话已即时停止并撤销授权。";
    }

    private async Task StopSessionCoreAsync()
    {
        _captureCts?.Cancel();
        _captureCts?.Dispose();
        _captureCts = null;
        _inputBridge.ReleaseAllPressed();
        if (_session is { } active && _socket is { State: WebSocketState.Open })
        {
            try { await SendAsync(new SignalingMessage { Type = "session_revoke", SessionId = active.SessionId, Reason = "stopped" }); }
            catch { }
        }
        _session?.Revoke();
        _session = null;
        _role = SessionRole.None;
        UpdateSessionUi();
        _receiveCts?.Cancel();
        _receiveCts?.Dispose();
        _receiveCts = null;
        _socket?.Dispose();
        _socket = null;
        IncomingPairPanel.IsVisible = false;
        if (_viewerWindow is { } viewer)
        {
            _viewerWindow = null;
            viewer.Close();
        }
        PathStatusText.Text = "已停止";
    }

    private async Task EnsureConnectedAsync()
    {
        if (_socket is { State: WebSocketState.Open }) return;
        _receiveCts?.Cancel();
        _socket?.Dispose();
        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(new Uri((SignalingUrlBox.Text ?? "").Trim()), default);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await SendAsync(new SignalingMessage
        {
            Type = "register",
            DeviceId = _identity.DeviceId,
            PublicKey = _identity.PublicKeySpkiBase64,
            Timestamp = ts,
            Signature = _identity.SignBase64($"register:{_identity.DeviceId}:{ts}")
        });
        _receiveCts = new CancellationTokenSource();
        _ = ReceiveLoopAsync(_socket, _receiveCts.Token);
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
                Dispatcher.UIThread.Post(() => HandleSignalingMessage(msg));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => SessionStatusText.Text = ex.Message); }
    }

    private void HandleSignalingMessage(SignalingMessage msg)
    {
        switch (msg.Type)
        {
            case "registered":
                PathStatusText.Text = "信令已连接";
                break;
            case "pairing_created":
                HostPairingCodeBox.Text = msg.PairingCode;
                UpdateSessionUi();
                SessionStatusText.Text = $"本机配对码已生成（设备 ID: {_identity.DeviceId}），可复制分享码或导出 .ptlink 发给控制端。";
                break;
            case "pair_pending":
                if (msg.SessionId is not null && msg.SessionFingerprint is not null)
                {
                    var perms = new RemoteSessionPermissions(
                        AllowControl: ModeBox.SelectedIndex == 1,
                        BitrateKbps: (int)BitrateSlider.Value,
                        TargetFps: (int)FpsSlider.Value);
                    _session = new RemoteControlSession(msg.SessionId, msg.SessionFingerprint, perms);
                    _role = SessionRole.WaitingHost;
                    UpdateSessionUi();
                    PathStatusText.Text = "等待确认";
                    SessionStatusText.Text = $"会话指纹: {msg.SessionFingerprint} · 等待被控端点击“允许连接”…";
                }
                break;
            case "pair_incoming":
                _pendingIncomingSessionId = msg.SessionId;
                _pendingIncomingFingerprint = msg.SessionFingerprint;
                IncomingPairText.Text = $"收到控制请求 · 对端: {msg.TargetDeviceId} · 指纹: {msg.SessionFingerprint}";
                IncomingPairPanel.IsVisible = true;
                break;
            case "pair_result":
                if (msg.Accepted && _session is not null)
                {
                    _session.Authorize(ConnectionPathMode.Relayed);
                    _role = SessionRole.Controlling;
                    UpdateSessionUi();
                    PathStatusText.Text = "控制端已连接";
                    SessionStatusText.Text = $"会话已授权（指纹: {_session.SessionFingerprint}），已打开远程桌面窗口。";
                    EnsureViewerWindow();
                }
                else
                {
                    _session?.Revoke();
                    _session = null;
                    _role = SessionRole.None;
                    UpdateSessionUi();
                    PathStatusText.Text = "已拒绝";
                    SessionStatusText.Text = msg.Reason ?? "对端拒绝了连接请求。";
                }
                break;
            case "media_frame":
                if (_session is null || msg.FramePayloadBase64 is null || msg.FrameWidth <= 0 || msg.FrameHeight <= 0) break;
                var compressed = Convert.FromBase64String(msg.FramePayloadBase64);
                var bgra = FrameCodec.DecompressBgra(compressed, msg.FrameWidth * msg.FrameHeight * 4);
                var frame = new RemoteScreenFrame(msg.FrameWidth, msg.FrameHeight, bgra, DateTimeOffset.UtcNow);
                if (_session.TryAcceptFrame(frame))
                {
                    EnsureViewerWindow();
                    _viewerWindow?.RenderFrame(frame);
                }
                break;
            case "input_event":
                if (_session is null || msg.InputEventJson is null) break;
                var ev = JsonSerializer.Deserialize<RemoteInputEvent>(msg.InputEventJson);
                if (ev is not null && _session.TryAcceptInput(ev))
                    _inputBridge.Inject(ev, WindowsDesktopInputBridge.GetVirtualScreenBounds());
                break;
            case "session_revoked":
                _ = StopSessionCoreAsync();
                SessionStatusText.Text = "会话已被对端撤销。";
                break;
            case "error":
                SessionStatusText.Text = msg.Reason ?? "信令错误";
                break;
        }
    }

    private void StartHostCaptureLoop()
    {
        _captureCts?.Cancel();
        _captureCts = new CancellationTokenSource();
        var ct = _captureCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && _session is { IsAuthenticated: true, IsRevoked: false })
            {
                try
                {
                    var frame = _capture.CaptureMonitor(0);
                    if (_session.TryAcceptFrame(frame))
                    {
                        var compressed = FrameCodec.CompressBgra(frame.BgraPixels);
                        var maxBinaryBytes = (SignalingMessage.MaxMediaMessageBytes - 2048) * 3 / 4;
                        if (compressed.Length <= maxBinaryBytes)
                        {
                            await SendAsync(new SignalingMessage
                            {
                                Type = "media_frame",
                                SessionId = _session.SessionId,
                                FrameWidth = frame.Width,
                                FrameHeight = frame.Height,
                                FramePayloadBase64 = Convert.ToBase64String(compressed)
                            });
                        }
                    }
                    var delayMs = Math.Max(30, 1000 / Math.Max(1, _session.Permissions.TargetFps));
                    await Task.Delay(delayMs, ct);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(250, ct); }
            }
        }, ct);
    }

    private void OpenViewer_Click(object? sender, RoutedEventArgs e) => EnsureViewerWindow();

    private void EnsureViewerWindow()
    {
        if (_session is null) return;
        if (_viewerWindow is null)
        {
            var viewer = new RemoteViewerWindow();
            viewer.Configure(_session.SessionFingerprint, _session.Mode);
            viewer.ModeChanged += (_, mode) => _session?.SetMode(mode);
            viewer.InputGenerated += async (_, ev) =>
            {
                if (_session is { IsAuthenticated: true, Mode: RemoteControlMode.AllowControl })
                    await SendAsync(new SignalingMessage { Type = "input_event", SessionId = _session.SessionId, InputEventJson = JsonSerializer.Serialize(ev) });
            };
            viewer.StopRequested += async (_, _) =>
            {
                if (ReferenceEquals(_viewerWindow, viewer)) _viewerWindow = null;
                await StopSessionCoreAsync();
            };
            _viewerWindow = viewer;
            viewer.Show();
        }
        else
        {
            _viewerWindow.Activate();
        }
    }

    private async Task SendAsync(SignalingMessage msg)
    {
        if (_socket is not { State: WebSocketState.Open }) return;
        await _sendGate.WaitAsync();
        try
        {
            if (_socket is { State: WebSocketState.Open })
                await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(msg), WebSocketMessageType.Text, true, default);
        }
        finally { _sendGate.Release(); }
    }
}
