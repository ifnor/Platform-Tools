using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using PlatformTools.App.Models;
using PlatformTools.App.Services;
using PlatformTools.Core.RemoteControl;

namespace PlatformTools.Android;

public partial class MobileShellView : UserControl
{
    private readonly RemoteControlClient _client = new();
    private ManagedFtpServer? _ftpServer;
    private ShareProfile? _parsedProfile;
    private AndroidReleaseInfo? _availableRelease;
    private Bitmap? _decodedBitmap;
    private WriteableBitmap? _reusableBgra;
    private SkiaSharp.SKBitmap? _compositeCanvas;
    private int _frameWidth = 1280;
    private int _frameHeight = 720;
    private bool _allowControl = true;
    private bool _hostAllowsControl = true;
    private bool _trackpadMode;
    private bool _isLandscape;
    private bool _isImmersive = true;
    private bool _pointerDown;
    private bool _isPinching;
    private Point _lastPointerPos;
    private double _cursorX = 0.5;
    private double _cursorY = 0.5;
    private double _zoom = 1.0;
    private double _panX;
    private double _panY;
    private double _lastPinchDist;
    private Point _lastPinchMid;
    private readonly Dictionary<int, Point> _activePointers = new();
    private readonly List<(string Url, string Code)> _mobileSavedPeers = new();
    private string _savedTheme = "system";
    private DateTimeOffset _lastPointerUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _twoFingerStartUtc = DateTimeOffset.MinValue;
    private bool _twoFingerMoved;
    private Point _pressStartPos;
    private bool _longPressTriggered;
    private System.Threading.CancellationTokenSource? _longPressCts;
    private System.Threading.CancellationTokenSource? _snackbarCts;
    private readonly DispatcherTimer _statsTimer;
    private int _rxFrameCount;
    private long _rxByteCount;
    private int _lastRttMs;

    public MobileShellView()
    {
        InitializeComponent();
        DeviceIdText.Text = _client.DeviceId;
        AppVersionText.Text = $"Platform Tools Android · v{AndroidAppUpdater.CurrentVersion} · E2EE + P2P";
        FtpRootBox.Text = ResolveDefaultFtpDirectory();
        LoadMobileRemoteSettings();
        SignalingUrlBox.TextChanged += (_, _) => UpdateNodeSummary();
        UpdateNodeSummary();
        AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.InsetsManager is { } insets)
            {
                insets.DisplayEdgeToEdgePreference = true;
                insets.SystemBarColor = Colors.Transparent;
                ApplySafeAreaInsets(insets.SafeAreaPadding);
                insets.SafeAreaChanged += (_, e) => ApplySafeAreaInsets(e.SafeAreaPadding);
            }
        };

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) => UpdateViewerMetrics();

        _client.StatusMessage += (_, msg) => Dispatcher.UIThread.Post(() =>
        {
            RemoteStatusText.Text = msg;
            if (ConnectingOverlay.IsVisible && (msg.Contains("失败") || msg.Contains("Invalid") || msg.Contains("expired") || msg.Contains("offline") || msg.Contains("错误")))
            {
                ConnectingOverlay.IsVisible = false;
                ShowSnackbar(msg);
            }
        });
        _client.SessionPending += (_, s) => Dispatcher.UIThread.Post(() =>
        {
            RemoteStatusText.Text = $"指纹 {s.SessionFingerprint} · 等待电脑端确认…";
            ConnectingTitleText.Text = "等待电脑端确认连接";
            ConnectingSubtitleText.Text = "请在电脑端点击「允许连接」（若电脑开启无人值守将自动通过）";
            ConnectingFingerprintText.Text = s.SessionFingerprint;
            ConnectingFingerprintCard.IsVisible = true;
            ConnectingOverlay.IsVisible = true;
        });
        _client.SessionAuthorized += (_, s) => Dispatcher.UIThread.Post(() =>
        {
            ConnectingOverlay.IsVisible = false;
            ConnectingFingerprintCard.IsVisible = false;
            RemoteStatusText.Text = $"已连接（指纹 {s.SessionFingerprint}）";
            StopRemoteButton.IsEnabled = true;
            StopRemoteButton.IsVisible = true;
            ConnectRemoteButton.IsEnabled = false;
            RemoteViewerOverlay.IsVisible = true;
            Background = new SolidColorBrush(Color.Parse("#070A0F"));
            _activePointers.Clear();
            _isPinching = false;
            _pointerDown = false;
            ResetZoom();
            ApplyImmersiveMode(true);
            SetControlMode(s.Mode == RemoteControlMode.AllowControl);
            System.Threading.Interlocked.Exchange(ref _rxFrameCount, 0);
            System.Threading.Interlocked.Exchange(ref _rxByteCount, 0);
            _lastRttMs = 0;
            ViewerTelemetryText.Text = $"E2EE · {_client.ActivePathDetail}";
            ViewerMetricsText.Text = "0 FPS · 0 KB/s";
            ViewerCollapsedPill.Content = "▼ 展开控制栏";
            _statsTimer.Start();
        });
        _client.HostModeSynced += (_, allowed) => Dispatcher.UIThread.Post(() =>
        {
            _hostAllowsControl = allowed;
            HostLockedBanner.IsVisible = !allowed;
            TouchControlToggleBtn.IsEnabled = allowed;
            SetControlMode(allowed);
            if (!allowed) TouchControlToggleBtn.Content = "仅查看(锁定)";
        });
        _client.TelemetryUpdated += (_, t) => Dispatcher.UIThread.Post(() =>
        {
            _lastRttMs = t.RttMs;
            var e2ee = _client.IsE2eeReady ? "E2EE · " : "";
            ViewerTelemetryText.Text = $"{e2ee}{_client.ActivePathDetail}";
        });
        _client.FrameReceived += (_, frame) => OnFrameReceivedBackground(frame);
        _client.ClipboardReceived += (_, text) => Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
                {
                    await cb.SetTextAsync(text);
                    ViewerMetricsText.Text = "已收到电脑剪贴板（E2EE）";
                }
            }
            catch { }
        });
        _client.FileReceived += (_, info) => Dispatcher.UIThread.Post(() =>
        {
            ViewerMetricsText.Text = $"已收到文件：{info.FileName}";
            RemoteStatusText.Text = $"已收到加密文件：{info.FileName} → {info.SavedPath}";
        });
        _client.FileReceiveDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "ReceivedFiles");
        MainActivity.AppResumed += (_, _) =>
        {
            if (_client.HasActiveSession)
                _ = Task.Run(async () => { try { await _client.ResumeSessionAsync(); } catch { } });
        };
        _client.SessionEnded += (_, reason) => Dispatcher.UIThread.Post(() =>
        {
            _statsTimer.Stop();
            ConnectingOverlay.IsVisible = false;
            ConnectingFingerprintCard.IsVisible = false;
            RemoteViewerOverlay.IsVisible = false;
            ClearValue(BackgroundProperty);
            _isLandscape = false;
            OrientationBtn.Content = "横屏";
            OrientationBtn.Classes.Set("active", false);
            ApplyImmersiveMode(false);
            MainActivity.SetLandscape(false);
            _activePointers.Clear();
            _isPinching = false;
            _pointerDown = false;
            ResetZoom();
            ViewerCollapsedPill.Content = "▼ 展开控制栏";
            StopRemoteButton.IsEnabled = false;
            StopRemoteButton.IsVisible = false;
            ConnectRemoteButton.IsEnabled = true;
            DisposeBitmaps();
            if (!string.IsNullOrWhiteSpace(reason) && reason != "stopped")
                RemoteStatusText.Text = reason;
        });

        MainActivity.PtlinkBytesReceived += (_, bytes) => LoadPtlinkBytes(bytes);
    }

    private void ApplySafeAreaInsets(Thickness safeArea)
    {
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        if (scale < 1.0) scale = 1.0;
        // Avalonia Android InsetsManager can report raw physical pixels on high-DPI displays; normalize to DIPs and clamp safely.
        var topDip = safeArea.Top > 70 ? safeArea.Top / scale : safeArea.Top;
        var bottomDip = safeArea.Bottom > 48 ? safeArea.Bottom / scale : safeArea.Bottom;
        var top = Math.Clamp(topDip + 10, 38, 58);
        var bottomDock = Math.Clamp(bottomDip + 6, 14, 32);
        var scrollBottom = bottomDock + 86;
        foreach (var sv in new[] { TabRemote, TabConnect, TabFtp, TabSettings })
            sv.Padding = new Thickness(18, top, 18, scrollBottom);
        BottomNavDock.Margin = new Thickness(18, 0, 18, bottomDock);
        SnackbarBanner.Margin = new Thickness(18, 0, 18, bottomDock + 74);
    }

    private void UpdateNodeSummary()
    {
        var url = (SignalingUrlBox.Text ?? "").Trim();
        NodeSummaryText.Text = string.IsNullOrWhiteSpace(url) ? "点击配置信令服务地址" : url;
    }

    private void SelectTab(Control activeTab, Button activeBtn)
    {
        MainActivity.PerformHapticTick();
        foreach (var tab in new Control[] { TabRemote, TabConnect, TabFtp, TabSettings })
            tab.IsVisible = ReferenceEquals(tab, activeTab);
        foreach (var btn in new[] { NavRemoteBtn, NavConnectBtn, NavFtpBtn, NavSettingsBtn })
            btn.Classes.Set("active", ReferenceEquals(btn, activeBtn));
    }

    private void ShowSnackbar(string message)
    {
        try { _snackbarCts?.Cancel(); _snackbarCts?.Dispose(); } catch { }
        var cts = new System.Threading.CancellationTokenSource();
        _snackbarCts = cts;
        SnackbarText.Text = message;
        SnackbarBanner.IsVisible = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2600, cts.Token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!cts.IsCancellationRequested)
                        SnackbarBanner.IsVisible = false;
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void NavRemote_Click(object? s, RoutedEventArgs e) => SelectTab(TabRemote, NavRemoteBtn);
    private void NavConnect_Click(object? s, RoutedEventArgs e) => SelectTab(TabConnect, NavConnectBtn);
    private void NavFtp_Click(object? s, RoutedEventArgs e) => SelectTab(TabFtp, NavFtpBtn);
    private void NavSettings_Click(object? s, RoutedEventArgs e) => SelectTab(TabSettings, NavSettingsBtn);

    private void ToggleNodeEditor_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        NodeEditorPanel.IsVisible = !NodeEditorPanel.IsVisible;
        NodeChevronText.Text = NodeEditorPanel.IsVisible ? "▴" : "▾";
    }

    private async void PastePairingCode_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } cb) return;
            var text = await ClipboardExtensions.TryGetTextAsync(cb);
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowSnackbar("剪贴板为空");
                return;
            }
            PairingCodeBox.Text = text.Trim();
            ShowSnackbar("已粘贴配对码 / 分享码");
        }
        catch { }
    }

    private async void TestSignaling_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        TestSignalingButton.IsEnabled = false;
        QuickTestNodeBtn.IsEnabled = false;
        RemoteStatusText.Text = "正在测试信令服务器连通性…";
        try
        {
            var url = (SignalingUrlBox.Text ?? "").Trim();
            NodeSummaryText.Text = string.IsNullOrWhiteSpace(url) ? "未配置地址" : url;
            var (ok, rtt, msg) = await RemoteControlClient.TestSignalingConnectionAsync(url);
            NodeSummaryDot.Fill = new SolidColorBrush(Color.Parse(ok ? "#10B981" : "#EF4444"));
            RemoteStatusDot.Fill = new SolidColorBrush(Color.Parse(ok ? "#10B981" : "#EF4444"));
            RemoteStatusText.Text = msg;
            ShowSnackbar(ok ? $"节点连通正常（{rtt} ms）" : msg);
        }
        finally
        {
            TestSignalingButton.IsEnabled = true;
            QuickTestNodeBtn.IsEnabled = true;
        }
    }

    private void SaveSignaling_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        var url = (SignalingUrlBox.Text ?? "").Trim();
        var stun = (CustomStunBox.Text ?? "").Trim();
        _client.CustomStunServer = string.IsNullOrWhiteSpace(stun) ? null : stun;
        SaveMobileRemoteSettings(url, stun);
        NodeSummaryText.Text = string.IsNullOrWhiteSpace(url) ? "未配置地址" : url;
        RemoteStatusText.Text = "自建信令配置已保存。";
        ShowSnackbar("节点配置已保存");
    }

    private async void ConnectRemote_Click(object? s, RoutedEventArgs e) => await ConnectRemoteCoreAsync();

    private async Task ConnectRemoteCoreAsync()
    {
        try
        {
            var raw = (PairingCodeBox.Text ?? "").Trim();
            if (raw.Length > 20)
            {
                try
                {
                    var parsed = ShareProfile.Parse(raw);
                    if (parsed.IsRemoteControl)
                    {
                        SignalingUrlBox.Text = parsed.Hostname;
                        raw = parsed.PairingCode ?? "";
                        PairingCodeBox.Text = raw;
                    }
                }
                catch { }
            }
            if (string.IsNullOrWhiteSpace(raw))
            {
                RemoteStatusText.Text = "请输入配对码或粘贴一键分享码。";
                return;
            }
            var url = (SignalingUrlBox.Text ?? "").Trim();
            var stun = (CustomStunBox.Text ?? "").Trim();
            _client.CustomStunServer = string.IsNullOrWhiteSpace(stun) ? null : stun;
            SaveMobileRemoteSettings(url, stun);
            var pass = string.IsNullOrWhiteSpace(UnattendedPassBox.Text) ? null : UnattendedPassBox.Text.Trim();
            MainActivity.PerformHapticTick();
            ConnectingTitleText.Text = "正在连接信令服务…";
            ConnectingSubtitleText.Text = $"目标节点：{url}";
            ConnectingFingerprintCard.IsVisible = false;
            ConnectingOverlay.IsVisible = true;
            RemoteStatusText.Text = "正在连接信令服务…";
            await _client.RequestPairingAsync(url, raw, new RemoteSessionPermissions(AllowControl: true), pass);
            RememberMobilePeer(url, raw);
        }
        catch (Exception ex)
        {
            ConnectingOverlay.IsVisible = false;
            RemoteStatusText.Text = ex.Message;
            ShowSnackbar(ex.Message);
        }
    }

    private static string MobileSettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "mobile-remote-settings.json");

    private void LoadMobileRemoteSettings()
    {
        try
        {
            if (!File.Exists(MobileSettingsPath)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(MobileSettingsPath));
            if (doc.RootElement.TryGetProperty("signalingUrl", out var u) && !string.IsNullOrWhiteSpace(u.GetString()))
            {
                SignalingUrlBox.Text = u.GetString();
                NodeSummaryText.Text = u.GetString();
            }
            if (doc.RootElement.TryGetProperty("customStun", out var s) && !string.IsNullOrWhiteSpace(s.GetString()))
            {
                CustomStunBox.Text = s.GetString();
                _client.CustomStunServer = s.GetString()!.Trim();
            }
            if (doc.RootElement.TryGetProperty("theme", out var th) && !string.IsNullOrWhiteSpace(th.GetString()))
            {
                _savedTheme = th.GetString()!;
                ApplySavedTheme(_savedTheme);
            }
            if (doc.RootElement.TryGetProperty("peers", out var peersEl) && peersEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                _mobileSavedPeers.Clear();
                foreach (var item in peersEl.EnumerateArray())
                {
                    var pUrl = item.TryGetProperty("url", out var pu) ? pu.GetString() : null;
                    var pCode = item.TryGetProperty("code", out var pc) ? pc.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(pUrl) && !string.IsNullOrWhiteSpace(pCode))
                        _mobileSavedPeers.Add((pUrl!, pCode!));
                }
                RefreshMobileSavedPeersUi();
            }
        }
        catch { }
    }

    private void SaveMobileRemoteSettings(string url, string stun)
    {
        try
        {
            var payload = new
            {
                signalingUrl = string.IsNullOrWhiteSpace(url) ? (SignalingUrlBox.Text ?? "").Trim() : url,
                customStun = stun,
                theme = _savedTheme,
                peers = _mobileSavedPeers.Select(p => new { url = p.Url, code = p.Code }).ToArray()
            };
            File.WriteAllText(MobileSettingsPath, System.Text.Json.JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    private void RememberMobilePeer(string url, string code)
    {
        var cleanCode = (code ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(url) || cleanCode.Length is < 4 or > 16) return;
        _mobileSavedPeers.RemoveAll(p => string.Equals(p.Code, cleanCode, StringComparison.OrdinalIgnoreCase) &&
                                         string.Equals(p.Url, url, StringComparison.OrdinalIgnoreCase));
        _mobileSavedPeers.Insert(0, (url, cleanCode));
        if (_mobileSavedPeers.Count > 6) _mobileSavedPeers.RemoveRange(6, _mobileSavedPeers.Count - 6);
        SaveMobileRemoteSettings(url, (CustomStunBox.Text ?? "").Trim());
        RefreshMobileSavedPeersUi();
    }

    private void RefreshMobileSavedPeersUi()
    {
        MobileSavedPeersPanel.Children.Clear();
        MobileSavedPeersSection.IsVisible = _mobileSavedPeers.Count > 0;
        foreach (var peer in _mobileSavedPeers.ToArray())
        {
            var host = Uri.TryCreate(peer.Url, UriKind.Absolute, out var u) ? u.Host : peer.Url;
            var btn = new Button
            {
                Content = $"{peer.Code} · {host}",
                FontSize = 12.5
            };
            btn.Classes.Add("m3-chip");
            btn.Click += async (_, _) =>
            {
                SignalingUrlBox.Text = peer.Url;
                PairingCodeBox.Text = peer.Code;
                await ConnectRemoteCoreAsync();
            };
            MobileSavedPeersPanel.Children.Add(btn);
        }
    }

    private async void StopRemote_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        ConnectingOverlay.IsVisible = false;
        ConnectingFingerprintCard.IsVisible = false;
        await _client.StopSessionAsync("stopped");
        RemoteStatusText.Text = "会话已断开。";
        ShowSnackbar("已断开远程会话");
    }

    private EncodedRemoteFrame? _pendingFrame;
    private int _decodingFrame;

    private void OnFrameReceivedBackground(EncodedRemoteFrame encoded)
    {
        System.Threading.Interlocked.Increment(ref _rxFrameCount);
        System.Threading.Interlocked.Add(ref _rxByteCount, encoded.Payload.Length);
        System.Threading.Interlocked.Exchange(ref _pendingFrame, encoded);
        if (System.Threading.Interlocked.Exchange(ref _decodingFrame, 1) != 0) return;

        Task.Run(() =>
        {
            try
            {
                while (System.Threading.Interlocked.Exchange(ref _pendingFrame, null) is { } nextFrame)
                {
                    if (string.Equals(nextFrame.Encoding, "jpeg", StringComparison.OrdinalIgnoreCase))
                    {
                        using var decoded = SkiaSharp.SKBitmap.Decode(nextFrame.Payload);
                        if (decoded is not null)
                        {
                            var bgra = CompositeFullFrameOffUi(decoded);
                            var w = decoded.Width;
                            var h = decoded.Height;
                            Dispatcher.UIThread.Post(() => BlitBgraToCanvas(w, h, bgra));
                        }
                    }
                    else if (string.Equals(nextFrame.Encoding, "jpeg-rect", StringComparison.OrdinalIgnoreCase))
                    {
                        if (RemoteBinaryFrame.TryUnpackDeltaRectPayload(nextFrame.Payload, out var rx, out var ry, out _, out _, out var patchJpeg))
                        {
                            using var patch = SkiaSharp.SKBitmap.Decode(patchJpeg);
                            if (patch is not null)
                            {
                                var bgra = CompositeDeltaPatchOffUi(nextFrame.Width, nextFrame.Height, rx, ry, patch);
                                if (bgra is not null)
                                {
                                    var w = nextFrame.Width;
                                    var h = nextFrame.Height;
                                    Dispatcher.UIThread.Post(() => BlitBgraToCanvas(w, h, bgra));
                                }
                            }
                        }
                    }
                    else
                    {
                        var bgra = FrameCodec.DecompressBgra(nextFrame.Payload, nextFrame.Width * nextFrame.Height * 4);
                        var w = nextFrame.Width;
                        var h = nextFrame.Height;
                        Dispatcher.UIThread.Post(() => BlitBgraToCanvas(w, h, bgra));
                    }
                }
            }
            catch { }
            finally { System.Threading.Interlocked.Exchange(ref _decodingFrame, 0); }
        });
    }

    private void UpdateViewerMetrics()
    {
        var fps = System.Threading.Interlocked.Exchange(ref _rxFrameCount, 0);
        var bytes = System.Threading.Interlocked.Exchange(ref _rxByteCount, 0);
        var rate = FormatRate(bytes);
        var rttPart = _lastRttMs > 0 ? $" · {_lastRttMs} ms" : "";
        ViewerMetricsText.Text = $"{fps} FPS · {rate}{rttPart} · {_frameWidth}×{_frameHeight}";
        ViewerCollapsedPill.Content = _lastRttMs > 0
            ? $"▼ {fps} FPS · {rate} · {_lastRttMs} ms"
            : $"▼ {fps} FPS · {rate}";
    }

    private static string FormatRate(long bytesPerSec) => bytesPerSec switch
    {
        >= 1024 * 1024 => $"{bytesPerSec / (1024.0 * 1024.0):0.00} MB/s",
        >= 1024 => $"{bytesPerSec / 1024.0:0.0} KB/s",
        _ => $"{bytesPerSec} B/s"
    };

    private byte[] CompositeFullFrameOffUi(SkiaSharp.SKBitmap decoded)
    {
        if (_compositeCanvas is null || _compositeCanvas.Width != decoded.Width || _compositeCanvas.Height != decoded.Height)
        {
            _compositeCanvas?.Dispose();
            _compositeCanvas = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(decoded.Width, decoded.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
        }
        using (var canvas = new SkiaSharp.SKCanvas(_compositeCanvas))
            canvas.DrawBitmap(decoded, 0, 0);
        return _compositeCanvas.Bytes;
    }

    private byte[]? CompositeDeltaPatchOffUi(int fullW, int fullH, int rx, int ry, SkiaSharp.SKBitmap patch)
    {
        if (_compositeCanvas is null || _compositeCanvas.Width != fullW || _compositeCanvas.Height != fullH)
            return null;
        using (var canvas = new SkiaSharp.SKCanvas(_compositeCanvas))
            canvas.DrawBitmap(patch, rx, ry);
        return _compositeCanvas.Bytes;
    }

    private void BlitBgraToCanvas(int width, int height, byte[] bgra)
    {
        _frameWidth = Math.Max(1, width);
        _frameHeight = Math.Max(1, height);
        if (_reusableBgra is null || _reusableBgra.PixelSize.Width != width || _reusableBgra.PixelSize.Height != height)
        {
            _reusableBgra?.Dispose();
            _reusableBgra = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            RemoteCanvas.Source = _reusableBgra;
        }
        using (var fb = _reusableBgra.Lock())
            Marshal.Copy(bgra, 0, fb.Address, Math.Min(bgra.Length, fb.RowBytes * fb.Size.Height));
        RemoteCanvas.InvalidateVisual();
    }

    private void DisposeBitmaps()
    {
        RemoteCanvas.Source = null;
        _decodedBitmap?.Dispose(); _decodedBitmap = null;
        _reusableBgra?.Dispose(); _reusableBgra = null;
        _compositeCanvas?.Dispose(); _compositeCanvas = null;
    }

    private void ToggleControl_Click(object? s, RoutedEventArgs e)
    {
        if (_hostAllowsControl) SetControlMode(!_allowControl);
    }

    private void SetControlMode(bool allow)
    {
        _allowControl = allow && _hostAllowsControl;
        _client.SetMode(_allowControl ? RemoteControlMode.AllowControl : RemoteControlMode.ViewOnly);
        TouchControlToggleBtn.Content = _allowControl ? "控制中" : "仅查看";
        TouchControlToggleBtn.Classes.Set("active", _allowControl);
    }

    private void ToggleTouchMode_Click(object? s, RoutedEventArgs e)
    {
        _trackpadMode = !_trackpadMode;
        TouchModeToggleBtn.Content = _trackpadMode ? "触控板" : "直触";
    }

    private async void Canvas_PointerPressed(object? s, PointerPressedEventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        if (_activePointers.Count > 0 && (now - _lastPointerUtc).TotalSeconds > 2)
        {
            _activePointers.Clear();
            _isPinching = false;
            _pointerDown = false;
        }
        _lastPointerUtc = now;

        var pos = e.GetPosition(CanvasHost);
        _activePointers[e.Pointer.Id] = pos;

        if (_activePointers.Count >= 2)
        {
            CancelLongPress();
            // Entering two-finger pinch-to-zoom / pan (or quick two-finger tap = right-click)
            if (_pointerDown && !_trackpadMode && _allowControl && !_longPressTriggered)
            {
                await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseUp, _cursorX, _cursorY, 1));
            }
            _pointerDown = false;
            _isPinching = true;
            _twoFingerStartUtc = now;
            _twoFingerMoved = false;
            var pts = _activePointers.Values.Take(2).ToArray();
            _lastPinchDist = Distance(pts[0], pts[1]);
            _lastPinchMid = Midpoint(pts[0], pts[1]);
            return;
        }

        if (!_allowControl) return;
        _isPinching = false;
        _pointerDown = true;
        _longPressTriggered = false;
        _pressStartPos = pos;
        _lastPointerPos = pos;
        if (!_trackpadMode && TryNormalize(pos, out var nx, out var ny))
        {
            _cursorX = nx; _cursorY = ny;
            await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseMove, _cursorX, _cursorY));
            await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseDown, _cursorX, _cursorY, 1));
        }
        StartLongPressRightClick();
    }

    private void StartLongPressRightClick()
    {
        CancelLongPress();
        var cts = new System.Threading.CancellationTokenSource();
        _longPressCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(550, cts.Token);
                Dispatcher.UIThread.Post(async () =>
                {
                    if (cts.IsCancellationRequested || !_pointerDown || _isPinching || _longPressTriggered || !_allowControl) return;
                    _longPressTriggered = true;
                    if (!_trackpadMode)
                        await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseUp, _cursorX, _cursorY, 1));
                    await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseDown, _cursorX, _cursorY, 2));
                    await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseUp, _cursorX, _cursorY, 2));
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void CancelLongPress()
    {
        try { _longPressCts?.Cancel(); _longPressCts?.Dispose(); } catch { }
        _longPressCts = null;
    }

    private async void Canvas_PointerMoved(object? s, PointerEventArgs e)
    {
        _lastPointerUtc = DateTimeOffset.UtcNow;
        var pos = e.GetPosition(CanvasHost);
        if (_activePointers.ContainsKey(e.Pointer.Id))
            _activePointers[e.Pointer.Id] = pos;

        if (_isPinching && _activePointers.Count >= 2)
        {
            var pts = _activePointers.Values.Take(2).ToArray();
            var dist = Distance(pts[0], pts[1]);
            var mid = Midpoint(pts[0], pts[1]);
            var distDelta = Math.Abs(dist - _lastPinchDist);
            var dy = mid.Y - _lastPinchMid.Y;
            if (distDelta > 8 || Distance(mid, _lastPinchMid) > 8)
                _twoFingerMoved = true;

            // In trackpad mode, parallel vertical two-finger swipe scrolls the remote mouse wheel naturally
            if (_trackpadMode && _allowControl && distDelta < 8 && Math.Abs(dy) >= 4)
            {
                var wheelDelta = Math.Clamp((int)Math.Round(dy * 8), -360, 360);
                if (wheelDelta != 0)
                    await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseWheel, _cursorX, _cursorY, WheelDelta: wheelDelta));
                _lastPinchDist = dist;
                _lastPinchMid = mid;
                return;
            }

            if (_lastPinchDist > 10 && dist > 10)
            {
                _zoom = Math.Clamp(_zoom * (dist / _lastPinchDist), 1.0, 4.0);
            }
            _panX += mid.X - _lastPinchMid.X;
            _panY += dy;
            _lastPinchDist = dist;
            _lastPinchMid = mid;
            ApplyCanvasTransform();
            return;
        }

        if (!_allowControl || !_pointerDown || _longPressTriggered) return;
        if (Distance(pos, _pressStartPos) > 12) CancelLongPress();
        var bounds = CanvasHost.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        if (_trackpadMode)
        {
            _cursorX = Math.Clamp(_cursorX + (pos.X - _lastPointerPos.X) / (bounds.Width * _zoom), 0, 1);
            _cursorY = Math.Clamp(_cursorY + (pos.Y - _lastPointerPos.Y) / (bounds.Height * _zoom), 0, 1);
            _lastPointerPos = pos;
        }
        else if (TryNormalize(pos, out var nx, out var ny))
        {
            _cursorX = nx; _cursorY = ny;
        }
        await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseMove, _cursorX, _cursorY));
    }

    private async void Canvas_PointerReleased(object? s, PointerReleasedEventArgs e)
    {
        _activePointers.Remove(e.Pointer.Id);
        CancelLongPress();
        if (_isPinching)
        {
            if (_activePointers.Count == 0)
            {
                _isPinching = false;
                if (!_twoFingerMoved && _allowControl && (DateTimeOffset.UtcNow - _twoFingerStartUtc).TotalMilliseconds < 280)
                {
                    await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseDown, _cursorX, _cursorY, 2));
                    await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseUp, _cursorX, _cursorY, 2));
                }
            }
            return;
        }
        if (!_allowControl || !_pointerDown) return;
        _pointerDown = false;
        if (_longPressTriggered) { _longPressTriggered = false; return; }
        if (_trackpadMode)
        {
            var pos = e.GetPosition(CanvasHost);
            if (Math.Abs(pos.X - _lastPointerPos.X) < 8 && Math.Abs(pos.Y - _lastPointerPos.Y) < 8)
            {
                await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseDown, _cursorX, _cursorY, 1));
                await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseUp, _cursorX, _cursorY, 1));
            }
        }
        else
        {
            await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseUp, _cursorX, _cursorY, 1));
        }
    }

    private void Canvas_PointerCaptureLost(object? s, PointerCaptureLostEventArgs e)
    {
        _activePointers.Remove(e.Pointer.Id);
        if (_activePointers.Count == 0) { _isPinching = false; _pointerDown = false; }
    }

    private void ResetZoom_Click(object? s, RoutedEventArgs e) => ResetZoom();

    private void ResetZoom()
    {
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        ApplyCanvasTransform();
    }

    private void ApplyCanvasTransform()
    {
        if (_zoom <= 1.02)
        {
            _zoom = 1.0;
            _panX = 0;
            _panY = 0;
        }
        else
        {
            var bounds = CanvasHost.Bounds;
            var maxPanX = bounds.Width * (_zoom - 1.0) * 0.55;
            var maxPanY = bounds.Height * (_zoom - 1.0) * 0.55;
            _panX = Math.Clamp(_panX, -maxPanX, maxPanX);
            _panY = Math.Clamp(_panY, -maxPanY, maxPanY);
        }
        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(_zoom, _zoom));
        group.Children.Add(new TranslateTransform(_panX, _panY));
        RemoteCanvas.RenderTransform = group;
        ZoomResetBtn.Content = $"{(int)Math.Round(_zoom * 100)}%";
        ZoomResetBtn.Classes.Set("active", _zoom > 1.02);
    }

    private static double Distance(Point a, Point b) { var dx = a.X - b.X; var dy = a.Y - b.Y; return Math.Sqrt(dx * dx + dy * dy); }
    private static Point Midpoint(Point a, Point b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    private bool TryNormalize(Point hostPos, out double nx, out double ny)
    {
        var bounds = CanvasHost.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) { nx = ny = 0; return false; }
        // Invert center-origin scale + pan transform back into unscaled CanvasHost coordinates
        var cx = bounds.Width * 0.5;
        var cy = bounds.Height * 0.5;
        var unscaledX = (hostPos.X - cx - _panX) / _zoom + cx;
        var unscaledY = (hostPos.Y - cy - _panY) / _zoom + cy;

        // Compute exact displayed image rect inside Uniform letterboxed Image control
        var scale = Math.Min(bounds.Width / _frameWidth, bounds.Height / _frameHeight);
        var imgW = _frameWidth * scale;
        var imgH = _frameHeight * scale;
        var offsetX = (bounds.Width - imgW) / 2.0;
        var offsetY = (bounds.Height - imgH) / 2.0;
        nx = Math.Clamp((unscaledX - offsetX) / imgW, 0, 1);
        ny = Math.Clamp((unscaledY - offsetY) / imgH, 0, 1);
        return true;
    }

    private void ToggleIme_Click(object? s, RoutedEventArgs e)
    {
        ImeInputBar.IsVisible = !ImeInputBar.IsVisible;
        if (ImeInputBar.IsVisible) ImeTextBox.Focus();
    }

    private async void SendImeText_Click(object? s, RoutedEventArgs e)
    {
        var text = ImeTextBox.Text;
        if (!_allowControl || string.IsNullOrEmpty(text)) return;
        await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.TextInput, Text: text));
        ImeTextBox.Text = "";
    }

    private async void SyncClipboard_Click(object? s, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } cb) return;
            var text = await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(cb);
            if (string.IsNullOrEmpty(text))
            {
                ViewerMetricsText.Text = "手机剪贴板为空";
                return;
            }
            await _client.SendClipboardAsync(text);
            ViewerMetricsText.Text = "已同步剪贴板到电脑（E2EE）";
        }
        catch (Exception ex) { ViewerMetricsText.Text = $"剪贴板同步失败: {ex.Message}"; }
    }

    private async void SendFile_Click(object? s, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } sp) return;
            var files = await sp.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择要发送到电脑的文件（最大 50 MB）", AllowMultiple = false });
            if (files.Count == 0) return;
            var file = files[0];
            var tmpDir = Path.Combine(Path.GetTempPath(), "pt-send");
            Directory.CreateDirectory(tmpDir);
            var safeName = Path.GetFileName(file.Name);
            var tmpPath = Path.Combine(tmpDir, string.IsNullOrWhiteSpace(safeName) ? "upload.bin" : safeName);
            await using (var src = await file.OpenReadAsync())
            await using (var dst = File.Create(tmpPath))
                await src.CopyToAsync(dst);
            ViewerMetricsText.Text = $"正在加密发送 {safeName}…";
            await _client.SendFileAsync(tmpPath);
            ViewerMetricsText.Text = $"已发送：{safeName}";
            try { File.Delete(tmpPath); } catch { }
        }
        catch (Exception ex) { ViewerMetricsText.Text = $"发送失败: {ex.Message}"; }
    }

    private async void RightClick_Click(object? s, RoutedEventArgs e)
    {
        if (!_allowControl) return;
        await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseDown, _cursorX, _cursorY, 2));
        await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseUp, _cursorX, _cursorY, 2));
    }

    private async void WheelUp_Click(object? s, RoutedEventArgs e) { if (_allowControl) await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseWheel, _cursorX, _cursorY, WheelDelta: 240)); }
    private async void WheelDown_Click(object? s, RoutedEventArgs e) { if (_allowControl) await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseWheel, _cursorX, _cursorY, WheelDelta: -240)); }
    private async void KeyBack_Click(object? s, RoutedEventArgs e) => await SendKeyComboAsync(0x08);
    private async void KeyEnter_Click(object? s, RoutedEventArgs e) => await SendKeyComboAsync(0x0D);
    private async void KeyEsc_Click(object? s, RoutedEventArgs e) => await SendKeyComboAsync(0x1B);
    private async void KeyWinD_Click(object? s, RoutedEventArgs e) => await SendKeyComboAsync(0x5B, 0x44);
    private async void KeyAltTab_Click(object? s, RoutedEventArgs e) => await SendKeyComboAsync(0x12, 0x09);
    private async void KeyTaskMgr_Click(object? s, RoutedEventArgs e) => await SendKeyComboAsync(0x11, 0x10, 0x1B);

    private void ToggleLandscape_Click(object? s, RoutedEventArgs e)
    {
        _isLandscape = !_isLandscape;
        OrientationBtn.Content = _isLandscape ? "竖屏" : "横屏";
        OrientationBtn.Classes.Set("active", _isLandscape);
        MainActivity.SetLandscape(_isLandscape);
        if (_isLandscape && _isImmersive)
            ApplyImmersiveMode(true);
    }

    private void ToggleImmersive_Click(object? s, RoutedEventArgs e) => ApplyImmersiveMode(!_isImmersive);

    private void ApplyImmersiveMode(bool enabled)
    {
        _isImmersive = enabled;
        ImmersiveBtn.Classes.Set("active", enabled);
        MainActivity.SetImmersiveFullscreen(enabled);
        if (TopLevel.GetTopLevel(this)?.InsetsManager is { } insets)
        {
            insets.DisplayEdgeToEdgePreference = enabled;
            insets.IsSystemBarVisible = !enabled;
        }
    }

    private void CollapseViewerHud_Click(object? s, RoutedEventArgs e)
    {
        ViewerTopHud.IsVisible = false;
        ViewerBottomDock.IsVisible = false;
        ViewerCollapsedPill.IsVisible = true;
    }

    private void ExpandViewerHud_Click(object? s, RoutedEventArgs e)
    {
        ViewerTopHud.IsVisible = true;
        ViewerBottomDock.IsVisible = true;
        ViewerCollapsedPill.IsVisible = false;
    }

    private async Task SendKeyComboAsync(params int[] vks)
    {
        if (!_allowControl) return;
        foreach (var vk in vks) await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.KeyDown, ButtonOrKeyCode: vk));
        for (var i = vks.Length - 1; i >= 0; i--) await _client.SendInputAsync(new RemoteInputEvent(RemoteInputKind.KeyUp, ButtonOrKeyCode: vks[i]));
    }

    // --- Tab 2: .ptlink & Share Code ---
    private void ParseShare_Click(object? s, RoutedEventArgs e)
    {
        try
        {
            _parsedProfile = ShareProfile.Parse(ShareCodeBox.Text ?? "");
            ShowParsedProfile(_parsedProfile);
        }
        catch (Exception ex) { ConnectResultBox.IsVisible = true; ConnectResultText.Text = ex.Message; OpenParsedActionButton.IsVisible = false; }
    }

    private async void ImportPtlink_Click(object? s, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "选择 .ptlink 文件", AllowMultiple = false });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            var bytes = await ShareProfile.ReadFileBytesAsync(stream);
            LoadPtlinkBytes(bytes);
        }
        catch (Exception ex) { ConnectResultText.Text = ex.Message; }
    }

    private void LoadPtlinkBytes(byte[] bytes)
    {
        SelectTab(TabConnect, NavConnectBtn);
        try
        {
            var pwd = string.IsNullOrEmpty(PtlinkPasswordBox.Text) ? null : PtlinkPasswordBox.Text;
            _parsedProfile = ShareProfile.ParseBytes(bytes, pwd);
            ShowParsedProfile(_parsedProfile);
        }
        catch (Exception ex) { ConnectResultBox.IsVisible = true; ConnectResultText.Text = ex.Message; OpenParsedActionButton.IsVisible = false; }
    }

    private void ShowParsedProfile(ShareProfile p)
    {
        ConnectResultBox.IsVisible = true;
        ConnectResultText.Text = $"名称：{p.Name}\n协议：{p.Protocol.ToUpperInvariant()}\n目标：{p.Hostname}";
        OpenParsedActionButton.IsVisible = p.IsRemoteControl || p.Protocol is "http" or "https";
        OpenParsedActionButton.Content = p.IsRemoteControl ? "一键连接远程桌面" : "在浏览器中打开";
    }

    private async void OpenParsedAction_Click(object? s, RoutedEventArgs e)
    {
        if (_parsedProfile is null) return;
        if (_parsedProfile.IsRemoteControl)
        {
            SignalingUrlBox.Text = _parsedProfile.Hostname;
            PairingCodeBox.Text = _parsedProfile.PairingCode ?? "";
            SelectTab(TabRemote, NavRemoteBtn);
            await ConnectRemoteCoreAsync();
        }
        else if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher && Uri.TryCreate(_parsedProfile.Hostname, UriKind.Absolute, out var uri))
        {
            await launcher.LaunchUriAsync(uri);
        }
    }

    // --- Tab 3: Phone FTP ---
    private static string ResolveDefaultFtpDirectory()
    {
        try
        {
            var extDir = global::Android.App.Application.Context.GetExternalFilesDir(null)?.AbsolutePath;
            var baseDir = !string.IsNullOrWhiteSpace(extDir) ? Path.Combine(extDir, "shared") : Path.Combine(AppPaths.Current.ConfigDirectory, "ftp-shared");
            Directory.CreateDirectory(baseDir);
            return baseDir;
        }
        catch
        {
            var fallback = Path.Combine(AppPaths.Current.ConfigDirectory, "ftp-shared");
            try { Directory.CreateDirectory(fallback); } catch { }
            return fallback;
        }
    }

    private async void PickFtpFolder_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            { Title = "选择手机 FTP 共享目录", AllowMultiple = false });
            if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path)
            {
                FtpRootBox.Text = path;
                ShowSnackbar("已更新 FTP 共享目录");
            }
        }
        catch (Exception ex) { FtpStateText.Text = ex.Message; }
    }

    private void FtpAnon_Changed(object? s, RoutedEventArgs e)
    {
        if (FtpCredPanel is not null)
            FtpCredPanel.IsVisible = FtpAnonSwitch.IsChecked != true;
    }

    private async void StartFtp_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        try
        {
            var sharedDir = string.IsNullOrWhiteSpace(FtpRootBox.Text) ? ResolveDefaultFtpDirectory() : FtpRootBox.Text.Trim();
            FtpRootBox.Text = sharedDir;
            Directory.CreateDirectory(sharedDir);
            var port = int.TryParse((FtpPortBox.Text ?? "").Trim(), out var parsedPort) && parsedPort is >= 1024 and <= 65535 ? parsedPort : 2121;
            var anonymous = FtpAnonSwitch.IsChecked == true;
            var user = anonymous ? "" : (FtpUserBox.Text ?? "").Trim();
            var options = new LocalFtpOptions(
                sharedDir,
                user,
                Port: port,
                PassiveStart: 30000,
                PassiveEnd: 30009,
                Writable: false).Validate();

            _ftpServer = new ManagedFtpServer();
            var passwords = options.IsAnonymous
                ? new Dictionary<string, string>()
                : new Dictionary<string, string> { [options.User] = FtpPassBox.Text ?? "" };
            await _ftpServer.StartAsync(options, passwords);

            var allIps = LanDirectTransport.GetLocalIpv4Candidates(port)
                .Where(c => !c.StartsWith("127.0.0.1", StringComparison.Ordinal))
                .OrderBy(c => c.StartsWith("192.168.", StringComparison.Ordinal) ? 0
                            : c.StartsWith("10.", StringComparison.Ordinal) ? 1
                            : c.StartsWith("172.", StringComparison.Ordinal) ? 2 : 3)
                .ToArray();
            var urls = allIps.Length > 0
                ? allIps.Select(ip => $"ftp://{ip}").ToArray()
                : new[] { $"ftp://127.0.0.1:{port}" };

            FtpStatusDot.Fill = new SolidColorBrush(Color.Parse("#10B981"));
            FtpStateText.Text = $"运行中（{(options.IsAnonymous ? "匿名只读" : options.User)}）· 点按下方地址复制";
            FtpIpsPanel.Children.Clear();
            foreach (var u in urls)
            {
                var chip = new Button { Content = u, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left };
                chip.Classes.Add("m3-chip");
                chip.Click += async (_, _) =>
                {
                    MainActivity.PerformHapticTick();
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
                    {
                        await cb.SetTextAsync(u);
                        ShowSnackbar($"已复制 {u}");
                    }
                };
                FtpIpsPanel.Children.Add(chip);
            }
            FtpIpsPanel.IsVisible = true;
            FtpStartButton.IsEnabled = false;
            FtpStopButton.IsEnabled = true;
            ShowSnackbar("手机 FTP 已开启");
        }
        catch (Exception ex) { FtpStateText.Text = ex.Message; ShowSnackbar(ex.Message); }
    }

    private async void StopFtp_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        if (_ftpServer is { } srv)
        {
            _ftpServer = null;
            await srv.DisposeAsync();
        }
        FtpStatusDot.Fill = new SolidColorBrush(Color.Parse("#94A3B8"));
        FtpStateText.Text = "FTP 未启动";
        FtpIpsPanel.Children.Clear();
        FtpIpsPanel.IsVisible = false;
        FtpStartButton.IsEnabled = true;
        FtpStopButton.IsEnabled = false;
        ShowSnackbar("手机 FTP 已停止");
    }

    // --- Tab 4: Settings & Self-Update ---
    private void ApplySavedTheme(string theme)
    {
        var (variant, btn) = theme switch
        {
            "light" => (ThemeVariant.Light, ThemeLightBtn),
            "dark" => (ThemeVariant.Dark, ThemeDarkBtn),
            _ => (ThemeVariant.Default, ThemeSystemBtn)
        };
        if (Application.Current is { } a) a.RequestedThemeVariant = variant;
        foreach (var b in new[] { ThemeLightBtn, ThemeDarkBtn, ThemeSystemBtn })
            b.Classes.Set("active", ReferenceEquals(b, btn));
    }

    private void SetThemeUi(string key, ThemeVariant variant, Button activeBtn)
    {
        MainActivity.PerformHapticTick();
        _savedTheme = key;
        if (Application.Current is { } a) a.RequestedThemeVariant = variant;
        foreach (var btn in new[] { ThemeLightBtn, ThemeDarkBtn, ThemeSystemBtn })
            btn.Classes.Set("active", ReferenceEquals(btn, activeBtn));
        SaveMobileRemoteSettings((SignalingUrlBox.Text ?? "").Trim(), (CustomStunBox.Text ?? "").Trim());
    }

    private void ThemeSystem_Click(object? s, RoutedEventArgs e) => SetThemeUi("system", ThemeVariant.Default, ThemeSystemBtn);
    private void ThemeLight_Click(object? s, RoutedEventArgs e) => SetThemeUi("light", ThemeVariant.Light, ThemeLightBtn);
    private void ThemeDark_Click(object? s, RoutedEventArgs e) => SetThemeUi("dark", ThemeVariant.Dark, ThemeDarkBtn);

    private async void CopyDeviceId_Click(object? s, RoutedEventArgs e)
    {
        MainActivity.PerformHapticTick();
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } cb)
        {
            await cb.SetTextAsync(_client.DeviceId);
            ShowSnackbar("设备 ID 已复制");
        }
    }

    private async void CheckUpdate_Click(object? s, RoutedEventArgs e)
    {
        CheckUpdateBtn.IsEnabled = false;
        InstallUpdateBtn.IsVisible = false;
        OpenReleasesBtn.IsVisible = true;
        UpdateStatusText.Text = "正在检查最新版本…";
        try
        {
            var latest = await AndroidAppUpdater.CheckForUpdateAsync();
            if (latest is null)
            {
                UpdateStatusText.Text = $"当前已是最新版本（v{AndroidAppUpdater.CurrentVersion}），或最新稳定版尚未附带 APK。";
            }
            else if (AndroidAppUpdater.IsNewerVersion(latest.Version, AndroidAppUpdater.CurrentVersion))
            {
                _availableRelease = latest;
                UpdateStatusText.Text = $"发现新版本 v{latest.Version}（当前 v{AndroidAppUpdater.CurrentVersion}）";
                InstallUpdateBtn.IsVisible = true;
                OpenReleasesBtn.IsVisible = false;
            }
            else
            {
                UpdateStatusText.Text = $"当前已是最新版本（v{AndroidAppUpdater.CurrentVersion}）。";
            }
        }
        catch (Exception ex) { UpdateStatusText.Text = ex.Message; }
        finally { CheckUpdateBtn.IsEnabled = true; }
    }

    private async void InstallUpdate_Click(object? s, RoutedEventArgs e)
    {
        if (_availableRelease is not { } release) return;
        CheckUpdateBtn.IsEnabled = false;
        InstallUpdateBtn.IsEnabled = false;
        UpdateProgressBar.Value = 0;
        UpdateProgressBar.IsVisible = true;
        try
        {
            var progress = new Progress<double>(pct => Dispatcher.UIThread.Post(() => UpdateProgressBar.Value = pct));
            var status = new Progress<string>(msg => Dispatcher.UIThread.Post(() => UpdateStatusText.Text = msg));
            var apkPath = await AndroidAppUpdater.DownloadAndVerifyApkAsync(release, progress, status);
            UpdateStatusText.Text = "校验通过，正在调起系统安装器…";
            AndroidAppUpdater.LaunchApkInstaller(apkPath);
        }
        catch (Exception ex) { UpdateStatusText.Text = "更新失败：" + ex.Message; }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
            InstallUpdateBtn.IsEnabled = true;
        }
    }

    private async void OpenReleases_Click(object? s, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
            await launcher.LaunchUriAsync(new Uri(_availableRelease?.HtmlUrl ?? AndroidAppUpdater.ReleasesPageUrl));
    }
}
