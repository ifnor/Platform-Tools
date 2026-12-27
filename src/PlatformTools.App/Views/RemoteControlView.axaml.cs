using System;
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
    private readonly RemoteControlClient _client = new();
    private readonly RemoteSignalingHost _signalingHost = new();
    private readonly IDesktopCapture _capture = DesktopPlatformFactory.CreateCapture();
    private readonly IInputInjector _inputBridge = DesktopPlatformFactory.CreateInputInjector();
    private readonly FrameChangeDetector _changeDetector = new();
    private readonly DirtyRegionDetector _dirtyDetector = new();
    private readonly UnattendedAccessPolicy _unattendedPolicy = new();

    private RemoteViewerWindow? _viewerWindow;
    private CancellationTokenSource? _captureCts;
    private IncomingPairingRequest? _pendingIncoming;
    private int _selectedMonitorIndex;
    private int _knownMonitorCount = 1;
    private bool _wasHosting;

    public bool HasActive => _signalingHost.IsRunning || _client.HasActiveSession;

    public RemoteControlView()
    {
        InitializeComponent();
        DeviceIdBadgeText.Text = _client.DeviceId[..Math.Min(8, _client.DeviceId.Length)].ToUpperInvariant();
        AttachedToVisualTree += (_, _) => LocalizationService.Apply(this);
        ExposureModeBox.SelectionChanged += (_, _) => ApplyExposureModeUi(persist: true);
        LoadSelfHostedSettings();
        RefreshSavedPeersUi();
        BitrateSlider.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) BitrateValueText.Text = $"{(int)BitrateSlider.Value} kbps"; };
        FpsSlider.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) FpsValueText.Text = $"{(int)FpsSlider.Value} FPS"; };
        AllowClipboardBox.IsCheckedChanged += (_, _) => UpdateSessionUi();
        PermanentPairingBox.IsChecked = AppSettingsService.Current.Settings.PermanentPairingEnabled;
        if (PermanentPairingBox.IsChecked == true && !string.IsNullOrWhiteSpace(AppSettingsService.Current.Settings.PermanentPairingCode))
            HostPairingCodeBox.Text = AppSettingsService.Current.Settings.PermanentPairingCode;
        PermanentPairingBox.IsCheckedChanged += async (_, _) =>
        {
            var enabled = PermanentPairingBox.IsChecked == true;
            AppSettingsService.Current.Settings.PermanentPairingEnabled = enabled;
            if (enabled)
            {
                var code = ResolvePermanentPairingCode();
                if (!string.IsNullOrEmpty(code))
                {
                    HostPairingCodeBox.Text = code;
                    if (_client.Role == RemoteSessionRole.WaitingHost && !string.IsNullOrWhiteSpace(SignalingUrlBox.Text))
                    {
                        try { await _client.CreatePairingCodeAsync(SignalingUrlBox.Text.Trim(), permanent: true, preferredCode: code); }
                        catch { }
                    }
                }
            }
            AppSettingsService.Current.Save();
            UpdateSessionUi();
        };
        LoadUnattendedSettings();
        UnattendedPasscodeBox.IsVisible = UnattendedSwitch.IsChecked == true;
        SaveUnattendedButton.IsVisible = UnattendedSwitch.IsChecked == true;
        UnattendedSwitch.IsCheckedChanged += (_, _) =>
        {
            var enabled = UnattendedSwitch.IsChecked == true;
            UnattendedPasscodeBox.IsVisible = enabled;
            SaveUnattendedButton.IsVisible = enabled;
            _unattendedPolicy.Enabled = enabled;
            AppSettingsService.Current.Settings.UnattendedAccessEnabled = enabled;
            AppSettingsService.Current.Save();
        };
        ModeBox.SelectionChanged += (_, _) =>
        {
            var mode = CurrentMode();
            if (_client.Role == RemoteSessionRole.Hosting)
                _ = _client.SendModeSyncAsync(mode == RemoteControlMode.AllowControl);
            else
                _client.SetMode(mode);
        };

        _signalingHost.Changed += (_, _) => Dispatcher.UIThread.Post(UpdateHostUi);
        _client.StateChanged += (_, _) => Dispatcher.UIThread.Post(UpdateSessionUi);
        _client.StatusMessage += (_, msg) => Dispatcher.UIThread.Post(() => SessionStatusText.Text = msg);
        _client.PairingCodeCreated += (_, code) => Dispatcher.UIThread.Post(() =>
        {
            HostPairingCodeBox.Text = code;
            if (PermanentPairingBox.IsChecked == true)
            {
                AppSettingsService.Current.Settings.PermanentPairingCode = code;
                AppSettingsService.Current.Save();
            }
            UpdateSessionUi();
            var kind = PermanentPairingBox.IsChecked == true ? "长期配对码" : "一次性配对码";
            SessionStatusText.Text = $"{kind}已就绪（设备 ID: {_client.DeviceId}），可复制分享码或导出 .ptlink 发给控制端。";
        });
        _client.IncomingPairingRequested += (_, req) => Dispatcher.UIThread.Post(async () =>
        {
            if (_unattendedPolicy.ShouldAutoAccept(req.TargetDeviceId, req.UnattendedPasscode))
            {
                SessionStatusText.Text = $"无人值守模式已自动授权对端 {req.TargetDeviceId}（指纹 {req.SessionFingerprint}）。";
                await _client.AcceptPairingAsync(req.SessionId, req.SessionFingerprint, BuildPermissions());
                return;
            }
            _pendingIncoming = req;
            IncomingPairText.Text = $"收到控制请求 · 对端: {req.TargetDeviceId} · 指纹: {req.SessionFingerprint}";
            IncomingPairPanel.IsVisible = true;
        });
        _client.SessionPending += (_, session) => Dispatcher.UIThread.Post(() =>
        {
            PathStatusText.Text = "等待确认";
            SessionStatusText.Text = $"会话指纹: {session.SessionFingerprint} · 等待被控端点击“允许连接”…";
        });
        _client.SessionAuthorized += (_, session) => Dispatcher.UIThread.Post(() =>
        {
            if (_client.Role == RemoteSessionRole.Hosting)
            {
                _wasHosting = true;
                _selectedMonitorIndex = 0;
                _changeDetector.Reset();
                var monitors = _capture.GetMonitors();
                _ = _client.SendMonitorListAsync(monitors.Length);
                PathStatusText.Text = "被控端共享中";
                SessionStatusText.Text = $"已授权会话 {session.SessionFingerprint}，正在共享本机桌面画面…";
                StartHostCaptureLoop();
            }
            else
            {
                PathStatusText.Text = "控制端已连接";
                SessionStatusText.Text = $"会话已授权（指纹: {session.SessionFingerprint}），已打开远程桌面窗口。";
                EnsureViewerWindow();
            }
        });
        _client.FrameReceived += (_, frame) => Dispatcher.UIThread.Post(() =>
        {
            EnsureViewerWindow();
            _viewerWindow?.RenderEncodedFrame(frame);
        });
        _client.InputReceived += (_, ev) =>
        {
            var monitors = _capture.GetMonitors();
            var target = monitors.Length > 0
                ? monitors[Math.Clamp(_selectedMonitorIndex, 0, monitors.Length - 1)]
                : WindowsDesktopInputBridge.GetVirtualScreenBounds();
            _inputBridge.Inject(ev, target);
        };
        _client.HostModeSynced += (_, allowed) => Dispatcher.UIThread.Post(() =>
        {
            _viewerWindow?.SetHostAllowedControl(allowed);
            SessionStatusText.Text = allowed ? "被控端已允许远端控制。" : "被控端已锁定为仅查看模式。";
        });
        _client.MonitorListReceived += (_, count) => Dispatcher.UIThread.Post(() =>
        {
            _knownMonitorCount = Math.Max(1, count);
            _viewerWindow?.UpdateMonitorCount(_knownMonitorCount);
        });
        _client.MonitorSelectedByPeer += (_, index) =>
        {
            _selectedMonitorIndex = Math.Max(0, index);
            _changeDetector.Reset();
        };
        _client.TelemetryUpdated += (_, t) => Dispatcher.UIThread.Post(() =>
        {
            _viewerWindow?.UpdateTelemetry(t.Path, t.RttMs, _client.IsE2eeReady, _client.ActivePathDetail);
            if (_client.Role is RemoteSessionRole.Hosting or RemoteSessionRole.Controlling)
            {
                var pathLabel = _client.ActivePathDetail;
                PathStatusText.Text = t.RttMs > 0 ? $"{pathLabel} · {t.RttMs} ms" : pathLabel;
            }
        });
        _client.E2eeReady += (_, _) => Dispatcher.UIThread.Post(() =>
            _viewerWindow?.UpdateTelemetry(_client.ActivePathMode, _client.RttMs, true, _client.ActivePathDetail));
        _client.ClipboardReceived += (_, text) => Dispatcher.UIThread.Post(async () =>
        {
            if (AllowClipboardBox.IsChecked == true && TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
            {
                await cb.SetTextAsync(text);
                SessionStatusText.Text = "已收到对端同步的剪贴板文本。";
            }
        });
        _client.FileReceived += (_, info) => Dispatcher.UIThread.Post(() =>
            SessionStatusText.Text = $"已收到加密文件：{info.FileName} → {info.SavedPath}");
        _client.SessionEnded += (_, reason) => Dispatcher.UIThread.Post(async () =>
        {
            var wasHosting = _wasHosting;
            _wasHosting = false;
            StopHostCaptureLoop();
            _inputBridge.ReleaseAllPressed();
            IncomingPairPanel.IsVisible = false;
            _knownMonitorCount = 1;
            _selectedMonitorIndex = 0;
            if (_viewerWindow is { } viewer) { _viewerWindow = null; viewer.Close(); }
            PathStatusText.Text = "已停止";
            if (!string.IsNullOrWhiteSpace(reason) && reason != "stopped" && reason != "disposed")
                SessionStatusText.Text = reason;

            // Auto-refresh one-time pairing code (or re-register permanent code) after a host session ends
            if (wasHosting && reason != "disposed" && !string.IsNullOrWhiteSpace(SignalingUrlBox.Text))
            {
                try
                {
                    var permanent = PermanentPairingBox.IsChecked == true;
                    var preferred = permanent ? ResolvePermanentPairingCode() : null;
                    await _client.CreatePairingCodeAsync(SignalingUrlBox.Text.Trim(), permanent, preferred);
                }
                catch { }
            }
        });

        UpdateSessionUi();
    }

    public async Task StopAllAsync()
    {
        StopHostCaptureLoop();
        _inputBridge.ReleaseAllPressed();
        await _client.DisposeAsync();
        await _signalingHost.StopAsync();
    }

    public async Task ConnectWithProfileAsync(ShareProfile profile)
    {
        if (!profile.IsRemoteControl) return;
        SignalingUrlBox.Text = profile.Hostname;
        ConnectPairingCodeBox.Text = profile.PairingCode ?? "";
        await ConnectPeerCoreAsync();
    }

    private RemoteControlMode CurrentMode() =>
        ModeBox.SelectedIndex == 1 ? RemoteControlMode.AllowControl : RemoteControlMode.ViewOnly;

    private RemoteSessionPermissions BuildPermissions() => new(
        AllowControl: ModeBox.SelectedIndex == 1,
        AllowClipboard: AllowClipboardBox.IsChecked == true,
        BitrateKbps: (int)BitrateSlider.Value,
        TargetFps: (int)FpsSlider.Value);

    private void UpdateSessionUi()
    {
        var role = _client.Role;
        var idle = role == RemoteSessionRole.None;
        GeneratePairingButton.IsEnabled = idle;
        ConnectPeerButton.IsEnabled = idle;
        ConnectPairingCodeBox.IsEnabled = idle;
        OpenViewerButton.IsVisible = role == RemoteSessionRole.Controlling;
        OpenViewerButton.IsEnabled = role == RemoteSessionRole.Controlling;
        StopSessionButton.IsEnabled = !idle;
        SyncClipboardButton.IsEnabled = role is RemoteSessionRole.Hosting or RemoteSessionRole.Controlling && AllowClipboardBox.IsChecked == true;
        var hasCode = !string.IsNullOrWhiteSpace(HostPairingCodeBox.Text);
        CopyShareCodeButton.IsEnabled = hasCode;
        ExportPtlinkButton.IsEnabled = hasCode;
        PathStatusDot.Fill = new SolidColorBrush(Color.Parse(role switch
        {
            RemoteSessionRole.Hosting or RemoteSessionRole.Controlling => "#36B58B",
            RemoteSessionRole.WaitingHost => "#3087EF",
            _ => "#8396B0"
        }));
    }

    private void UpdateHostUi()
    {
        var selfHosted = ExposureModeBox.SelectedIndex == 3;
        var running = _signalingHost.IsRunning;
        HostStatusText.Text = selfHosted ? "自建独立节点" : _signalingHost.StatusText;
        HostStatusDot.Fill = new SolidColorBrush(Color.Parse(selfHosted ? "#1677FF" : (running ? "#36B58B" : "#8396B0")));
        StartHostButton.IsEnabled = !running && !selfHosted;
        StopHostButton.IsEnabled = running;
        CopyHostUrlButton.IsEnabled = running && !string.IsNullOrEmpty(_signalingHost.PublicWebSocketUrl);
        HostUrlText.Text = selfHosted
            ? "直接连接你的 PlatformTools.Server，无需开启本地 CF 隧道"
            : (running ? _signalingHost.PublicWebSocketUrl : "CF 仅作 WSS 握手入口，启动后自动填入地址");
    }

    private void LoadSelfHostedSettings()
    {
        var settings = AppSettingsService.Current.Settings;
        CustomStunBox.Text = settings.CustomStunServer ?? "";
        _client.CustomStunServer = string.IsNullOrWhiteSpace(settings.CustomStunServer) ? null : settings.CustomStunServer.Trim();
        if (settings.UseSelfHostedSignaling)
        {
            ExposureModeBox.SelectedIndex = 3;
            if (!string.IsNullOrWhiteSpace(settings.CustomSignalingUrl))
                SignalingUrlBox.Text = settings.CustomSignalingUrl;
        }
        ApplyExposureModeUi(persist: false);
    }

    private void ApplyExposureModeUi(bool persist)
    {
        var idx = ExposureModeBox.SelectedIndex;
        var isSelfHosted = idx == 3;
        NamedTunnelPanel.IsVisible = idx == 2;
        ToggleStunRowButton.IsVisible = isSelfHosted;
        SelfHostedActionsPanel.IsVisible = isSelfHosted;
        LocalHostButtonsPanel.IsVisible = !isSelfHosted;
        if (!isSelfHosted)
        {
            SelfHostedPanel.IsVisible = false;
            ToggleStunRowButton.Content = "▸ 高级：自定义 STUN";
        }
        else if (!string.IsNullOrWhiteSpace(CustomStunBox.Text))
        {
            SelfHostedPanel.IsVisible = true;
            ToggleStunRowButton.Content = "▾ 收起：自定义 STUN";
        }
        if (idx == 3 && !string.IsNullOrWhiteSpace(AppSettingsService.Current.Settings.CustomSignalingUrl))
            SignalingUrlBox.Text = AppSettingsService.Current.Settings.CustomSignalingUrl;
        if (persist)
        {
            AppSettingsService.Current.Settings.UseSelfHostedSignaling = idx == 3;
            AppSettingsService.Current.Save();
        }
        UpdateHostUi();
    }

    private void ToggleStunRow_Click(object? sender, RoutedEventArgs e)
    {
        SelfHostedPanel.IsVisible = !SelfHostedPanel.IsVisible;
        ToggleStunRowButton.Content = SelfHostedPanel.IsVisible ? "▾ 收起：自定义 STUN" : "▸ 高级：自定义 STUN";
    }

    private async void TestSelfHosted_Click(object? sender, RoutedEventArgs e)
    {
        TestSelfHostedButton.IsEnabled = false;
        SessionStatusText.Text = "正在测试自建节点连通性…";
        try
        {
            var (ok, rtt, msg) = await RemoteControlClient.TestSignalingConnectionAsync(SignalingUrlBox.Text ?? "");
            HostStatusText.Text = ok ? $"已连通 · {rtt} ms" : "连接失败";
            HostStatusDot.Fill = new SolidColorBrush(Color.Parse(ok ? "#36B58B" : "#EF4444"));
            SessionStatusDot.Fill = new SolidColorBrush(Color.Parse(ok ? "#36B58B" : "#EF4444"));
            SessionStatusText.Text = msg;
        }
        finally
        {
            TestSelfHostedButton.IsEnabled = true;
        }
    }

    private void SaveSelfHosted_Click(object? sender, RoutedEventArgs e)
    {
        var url = (SignalingUrlBox.Text ?? "").Trim();
        var stun = (CustomStunBox.Text ?? "").Trim();
        var settings = AppSettingsService.Current.Settings;
        settings.UseSelfHostedSignaling = true;
        settings.CustomSignalingUrl = url;
        settings.CustomStunServer = stun;
        AppSettingsService.Current.Save();
        _client.CustomStunServer = string.IsNullOrWhiteSpace(stun) ? null : stun;
        SessionStatusText.Text = string.IsNullOrWhiteSpace(stun)
            ? "自建服务器配置已保存（UDP 打洞将自动优先尝试服务器 3478 端口）。"
            : $"自建服务器与 STUN（{stun}）配置已保存。";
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
            if (PermanentPairingBox.IsChecked == true && _client.Role == RemoteSessionRole.None)
            {
                var permanentCode = ResolvePermanentPairingCode();
                if (!string.IsNullOrEmpty(permanentCode))
                {
                    try { await _client.CreatePairingCodeAsync(url, permanent: true, preferredCode: permanentCode); }
                    catch { }
                }
            }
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
        await _client.StopSessionAsync("stopped");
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
            SyncSelfHostedBeforeConnect();
            var permanent = PermanentPairingBox.IsChecked == true;
            var preferred = permanent ? ResolvePermanentPairingCode() : null;
            await _client.CreatePairingCodeAsync(SignalingUrlBox.Text ?? "", permanent, preferred);
        }
        catch (Exception ex) { SessionStatusText.Text = ex.Message; }
    }

    private void SyncSelfHostedBeforeConnect()
    {
        var stun = (CustomStunBox.Text ?? "").Trim();
        _client.CustomStunServer = string.IsNullOrWhiteSpace(stun) ? null : stun;
        if (ExposureModeBox.SelectedIndex == 3)
        {
            var url = (SignalingUrlBox.Text ?? "").Trim();
            var settings = AppSettingsService.Current.Settings;
            if (!string.IsNullOrWhiteSpace(url) &&
                (!string.Equals(settings.CustomSignalingUrl, url, StringComparison.Ordinal) ||
                 !string.Equals(settings.CustomStunServer, stun, StringComparison.Ordinal)))
            {
                settings.UseSelfHostedSignaling = true;
                settings.CustomSignalingUrl = url;
                settings.CustomStunServer = stun;
                AppSettingsService.Current.Save();
            }
        }
    }

    private string? ResolvePermanentPairingCode()
    {
        var saved = (AppSettingsService.Current.Settings.PermanentPairingCode ?? "").Trim().ToUpperInvariant();
        if (IsValidPairingCode(saved)) return saved;
        var current = (HostPairingCodeBox.Text ?? "").Trim().ToUpperInvariant();
        if (IsValidPairingCode(current))
        {
            AppSettingsService.Current.Settings.PermanentPairingCode = current;
            AppSettingsService.Current.Save();
            return current;
        }
        return null;
    }

    private static bool IsValidPairingCode(string code) =>
        code.Length is >= 6 and <= 16 && System.Linq.Enumerable.All(code, char.IsAsciiLetterOrDigit);

    private async void ConnectPeer_Click(object? sender, RoutedEventArgs e) => await ConnectPeerCoreAsync();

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
            SyncSelfHostedBeforeConnect();
            var url = (SignalingUrlBox.Text ?? "").Trim();
            var passcode = string.IsNullOrWhiteSpace(UnattendedPasscodeBox.Text) ? null : UnattendedPasscodeBox.Text.Trim();
            await _client.RequestPairingAsync(url, raw, BuildPermissions(), passcode);
            RememberRemotePeer(url, raw);
        }
        catch (Exception ex) { SessionStatusText.Text = ex.Message; }
    }

    private void RememberRemotePeer(string url, string code)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(code)) return;
        var cleanCode = code.Trim().ToUpperInvariant();
        if (cleanCode.Length > 16) return;
        var hostLabel = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;
        var label = $"{cleanCode} · {hostLabel}";
        var list = AppSettingsService.Current.Settings.SavedRemotePeers;
        list.RemoveAll(p => string.Equals(p.PairingCode, cleanCode, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(p.SignalingUrl, url, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, new SavedRemotePeer(label, url, cleanCode, DateTimeOffset.UtcNow));
        if (list.Count > 6) list.RemoveRange(6, list.Count - 6);
        AppSettingsService.Current.Save();
        RefreshSavedPeersUi();
    }

    private void RefreshSavedPeersUi()
    {
        SavedPeersPanel.Children.Clear();
        var peers = AppSettingsService.Current.Settings.SavedRemotePeers;
        SavedPeersSection.IsVisible = peers.Count > 0;
        foreach (var peer in peers.ToArray())
        {
            var container = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 2, Margin = new Avalonia.Thickness(0, 0, 6, 6) };
            var connectBtn = new Button
            {
                Content = peer.Label,
                FontSize = 11.5,
                Padding = new Avalonia.Thickness(9, 4)
            };
            connectBtn.Classes.Add("secondary");
            connectBtn.Click += async (_, _) =>
            {
                SignalingUrlBox.Text = peer.SignalingUrl;
                ConnectPairingCodeBox.Text = peer.PairingCode;
                await ConnectPeerCoreAsync();
            };
            var removeBtn = new Button
            {
                Content = "×",
                FontSize = 11,
                Padding = new Avalonia.Thickness(6, 4)
            };
            removeBtn.Classes.Add("quiet");
            removeBtn.Click += (_, _) =>
            {
                AppSettingsService.Current.Settings.SavedRemotePeers.RemoveAll(p =>
                    string.Equals(p.PairingCode, peer.PairingCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.SignalingUrl, peer.SignalingUrl, StringComparison.OrdinalIgnoreCase));
                AppSettingsService.Current.Save();
                RefreshSavedPeersUi();
            };
            container.Children.Add(connectBtn);
            container.Children.Add(removeBtn);
            SavedPeersPanel.Children.Add(container);
        }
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
            var (confirmed, password, ttl) = await ServiceDialogs.RequestPtlinkExportAsync(owner);
            if (!confirmed) return;
            var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存远程控制 .ptlink 文件",
                SuggestedFileName = $"{Environment.MachineName}-remote.ptlink",
                DefaultExtension = "ptlink",
                FileTypeChoices = [new FilePickerFileType("Platform Tools") { Patterns = ["*.ptlink"] }]
            });
            if (file is null) return;
            var profile = ShareProfile.CreateRemote(Environment.MachineName, url, code) with
            {
                ExpiresAtUtc = ttl is { } span ? DateTimeOffset.UtcNow.Add(span) : null
            };
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(profile.ToBinaryPtlink(password));
            SessionStatusText.Text = "已导出二进制 .ptlink 连接文件。";
        }
        catch (Exception ex) { SessionStatusText.Text = ex.Message; }
    }

    private async void AcceptPair_Click(object? sender, RoutedEventArgs e)
    {
        if (_pendingIncoming is not { } req) return;
        _pendingIncoming = null;
        IncomingPairPanel.IsVisible = false;
        await _client.AcceptPairingAsync(req.SessionId, req.SessionFingerprint, BuildPermissions());
    }

    private async void RejectPair_Click(object? sender, RoutedEventArgs e)
    {
        if (_pendingIncoming is not { } req) return;
        _pendingIncoming = null;
        IncomingPairPanel.IsVisible = false;
        await _client.RejectPairingAsync(req.SessionId);
        SessionStatusText.Text = "已拒绝配对请求。";
    }

    private async void StopSession_Click(object? sender, RoutedEventArgs e)
    {
        await _client.StopSessionAsync("stopped");
        SessionStatusText.Text = "会话已即时停止并撤销授权。";
    }

    private void LoadUnattendedSettings()
    {
        var s = AppSettingsService.Current.Settings;
        _unattendedPolicy.Enabled = s.UnattendedAccessEnabled;
        _unattendedPolicy.PasscodeSalt = s.UnattendedPasscodeSalt;
        _unattendedPolicy.PasscodeHash = s.UnattendedPasscodeHash;
        foreach (var id in s.TrustedRemoteDeviceIds) _unattendedPolicy.TrustedDeviceIds.Add(id);
        UnattendedSwitch.IsChecked = s.UnattendedAccessEnabled;
    }

    private void SaveUnattended_Click(object? sender, RoutedEventArgs e)
    {
        var raw = (UnattendedPasscodeBox.Text ?? "").Trim();
        _unattendedPolicy.SetPasscode(raw);
        var s = AppSettingsService.Current.Settings;
        s.UnattendedPasscodeSalt = _unattendedPolicy.PasscodeSalt;
        s.UnattendedPasscodeHash = _unattendedPolicy.PasscodeHash;
        AppSettingsService.Current.Save();
        UnattendedPasscodeBox.Text = "";
        SessionStatusText.Text = string.IsNullOrEmpty(raw)
            ? "已清除无人值守固定访问密码。"
            : "无人值守访问密码已加盐哈希保存。";
    }

    private async void SyncClipboard_Click(object? sender, RoutedEventArgs e)
    {
        if (AllowClipboardBox.IsChecked != true) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text))
        {
            SessionStatusText.Text = "当前剪贴板无文本内容。";
            return;
        }
        await _client.SendClipboardAsync(text);
        SessionStatusText.Text = "已加密发送剪贴板文本至对端。";
    }

    private void OpenViewer_Click(object? sender, RoutedEventArgs e) => EnsureViewerWindow();

    private void EnsureViewerWindow()
    {
        if (_client.Session is not { } session) return;
        if (_viewerWindow is null)
        {
            var viewer = new RemoteViewerWindow();
            viewer.Configure(session.SessionFingerprint, session.Mode);
            viewer.UpdateMonitorCount(_knownMonitorCount);
            viewer.UpdateTelemetry(_client.ActivePathMode, _client.RttMs, _client.IsE2eeReady);
            viewer.ModeChanged += (_, mode) => _client.SetMode(mode);
            viewer.MonitorSelected += async (_, index) => await _client.SendSelectMonitorAsync(index);
            viewer.FileSendRequested += async (_, path) =>
            {
                try
                {
                    SessionStatusText.Text = $"正在加密发送文件：{System.IO.Path.GetFileName(path)}…";
                    await _client.SendFileAsync(path);
                    SessionStatusText.Text = $"文件已加密发送：{System.IO.Path.GetFileName(path)}";
                }
                catch (Exception ex) { SessionStatusText.Text = ex.Message; }
            };
            viewer.InputGenerated += async (_, ev) => await _client.SendInputAsync(ev);
            viewer.StopRequested += async (_, _) =>
            {
                if (ReferenceEquals(_viewerWindow, viewer)) _viewerWindow = null;
                await _client.StopSessionAsync("stopped");
            };
            _viewerWindow = viewer;
            viewer.Show();
        }
        else
        {
            _viewerWindow.Activate();
        }
    }

    private void StartHostCaptureLoop()
    {
        StopHostCaptureLoop();
        _captureCts = new CancellationTokenSource();
        var ct = _captureCts.Token;
        _ = Task.Run(async () =>
        {
            var sw = new System.Diagnostics.Stopwatch();
            var lastMotionUtc = DateTimeOffset.MinValue;
            var lastFullFrameUtc = DateTimeOffset.MinValue;
            var lastSentWidth = 0;
            var lastSentHeight = 0;
            var needsCrispRefresh = false;
            while (!ct.IsCancellationRequested && _client.Session is { IsAuthenticated: true, IsRevoked: false } session)
            {
                try
                {
                    sw.Restart();
                    var isDirect = _client.ActivePathMode == ConnectionPathMode.Direct;
                    var now = DateTimeOffset.UtcNow;
                    var settlingCrisp = !isDirect && needsCrispRefresh && (now - lastMotionUtc).TotalMilliseconds >= 450;

                    int maxWidth;
                    if (isDirect)
                        maxWidth = 2560;
                    else if (settlingCrisp)
                        maxWidth = 1920;
                    else if (_client.RttMs > 250)
                        maxWidth = 1024;
                    else
                        maxWidth = session.Permissions.BitrateKbps >= 4000 ? 1600 : 1280;

                    var frame = _capture.CaptureMonitor(_selectedMonitorIndex, maxWidth);
                    var changed = _changeDetector.ShouldSend(frame.BgraPixels, TimeSpan.FromSeconds(3));
                    if ((changed || settlingCrisp) && session.TryAcceptFrame(frame))
                    {
                        var region = _dirtyDetector.InspectDirtyRegion(frame.BgraPixels, frame.Width, frame.Height);
                        var dirtyTiles = region.DirtyTiles;
                        int qualityOffset;
                        if (isDirect)
                        {
                            var tileBoost = dirtyTiles is > 0 and <= 8 ? 5 : 0;
                            qualityOffset = _client.AdaptiveQualityOffset + tileBoost + 8;
                            needsCrispRefresh = false;
                        }
                        else if (settlingCrisp && !changed)
                        {
                            qualityOffset = 12;
                            needsCrispRefresh = false;
                        }
                        else if (dirtyTiles > 6)
                        {
                            lastMotionUtc = now;
                            needsCrispRefresh = true;
                            qualityOffset = _client.AdaptiveQualityOffset - 10;
                        }
                        else
                        {
                            var tileBoost = dirtyTiles is > 0 and <= 4 ? 4 : 0;
                            qualityOffset = _client.AdaptiveQualityOffset + tileBoost;
                        }

                        var needFullKeyframe =
                            region.IsFullFrame ||
                            !_client.PeerSupportsDeltaFrames ||
                            settlingCrisp ||
                            frame.Width != lastSentWidth ||
                            frame.Height != lastSentHeight ||
                            (now - lastFullFrameUtc).TotalSeconds >= 5;

                        (string encoding, byte[] payload) = needFullKeyframe
                            ? RemoteFrameEncoder.Encode(frame, session.Permissions.BitrateKbps, qualityOffset)
                            : RemoteFrameEncoder.EncodeRect(frame, region.X, region.Y, region.Width, region.Height, session.Permissions.BitrateKbps, qualityOffset);

                        if (encoding == "jpeg" || encoding == "bgra-gzip")
                        {
                            lastFullFrameUtc = now;
                            lastSentWidth = frame.Width;
                            lastSentHeight = frame.Height;
                        }
                        await _client.SendEncodedFrameAsync(frame.Width, frame.Height, encoding, payload, ct);
                    }
                    var targetIntervalMs = Math.Max(16, 1000 / Math.Max(1, session.Permissions.TargetFps));
                    var remaining = targetIntervalMs - (int)sw.ElapsedMilliseconds;
                    if (remaining > 2) await Task.Delay(remaining, ct);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(250, ct); }
            }
        }, ct);
    }

    private void StopHostCaptureLoop()
    {
        _captureCts?.Cancel();
        _captureCts?.Dispose();
        _captureCts = null;
    }
}
