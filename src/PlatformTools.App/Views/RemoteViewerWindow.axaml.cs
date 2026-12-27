using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using PlatformTools.Core.RemoteControl;

namespace PlatformTools.App.Views;

public partial class RemoteViewerWindow : Window
{
    public event EventHandler<RemoteControlMode>? ModeChanged;
    public event EventHandler<RemoteInputEvent>? InputGenerated;
    public event EventHandler<int>? MonitorSelected;
    public event EventHandler<string>? FileSendRequested;
    public event EventHandler? StopRequested;

    private bool _allowControl;
    private bool _hostAllowsControl = true;
    private bool _updatingMonitors;
    private bool _nativeScale;
    private WindowState _restoreState = WindowState.Normal;
    private WriteableBitmap? _reusableBgra;
    private SkiaSharp.SKBitmap? _compositeCanvas;
    private Bitmap? _currentDecodedBitmap;
    private EncodedRemoteFrame? _lastFrame;
    private DateTimeOffset _statsWindowStart = DateTimeOffset.UtcNow;
    private int _framesInWindow;
    private long _bytesInWindow;
    private int _currentFps;
    private int _currentKbps;
    private ConnectionPathMode _lastPathMode = ConnectionPathMode.Relayed;
    private int _lastRttMs;
    private bool _lastE2eeReady;
    private string? _lastPathLabel;

    public RemoteViewerWindow()
    {
        InitializeComponent();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);
        KeyDown += OnWindowKeyDown;
        KeyUp += OnWindowKeyUp;
        TextInput += OnWindowTextInput;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
            {
                var isFull = WindowState == WindowState.FullScreen;
                FullscreenButton.Content = isFull ? "退出全屏 (F11)" : "全屏 (F11)";
                if (isFull) SetHudCollapsed(true);
            }
        };
        Closed += (_, _) =>
        {
            DisposeBitmaps();
            StopRequested?.Invoke(this, EventArgs.Empty);
        };
    }

    public void Configure(string fingerprint, RemoteControlMode mode)
    {
        Title = $"远程桌面 ({fingerprint}) - Platform Tools";
        HeaderStatusText.Text = $"指纹 {fingerprint} · 等待画面";
        SetMode(mode, notify: false);
    }

    public void UpdateTelemetry(ConnectionPathMode pathMode, int rttMs, bool e2eeReady, string? pathLabelOverride = null)
    {
        _lastPathMode = pathMode;
        _lastRttMs = rttMs;
        _lastE2eeReady = e2eeReady;
        _lastPathLabel = pathLabelOverride;
        RefreshTelemetryBadge();
    }

    private void RefreshTelemetryBadge()
    {
        var pathLabel = !string.IsNullOrWhiteSpace(_lastPathLabel)
            ? _lastPathLabel
            : (_lastPathMode == ConnectionPathMode.Direct ? "直连" : "中继");
        var lockPrefix = _lastE2eeReady ? "E2EE · " : "";
        var rttPart = _lastRttMs > 0 ? $" · {_lastRttMs} ms" : "";
        var ratePart = _currentFps > 0 ? $" · {_currentFps} FPS · {(_currentKbps >= 1000 ? $"{_currentKbps / 1000.0:F1} Mbps" : $"{_currentKbps} kbps")}" : "";
        TelemetryBadgeText.Text = $"{lockPrefix}{pathLabel}{rttPart}{ratePart}";
    }

    public void UpdateMonitorCount(int count)
    {
        _updatingMonitors = true;
        try
        {
            MonitorBox.Items.Clear();
            var total = Math.Max(1, count);
            for (var i = 0; i < total; i++)
                MonitorBox.Items.Add($"显示器 {i + 1}");
            MonitorBox.SelectedIndex = 0;
            MonitorBox.IsVisible = total > 1;
        }
        finally { _updatingMonitors = false; }
    }

    public void SetHostAllowedControl(bool allowed)
    {
        _hostAllowsControl = allowed;
        AllowControlButton.IsEnabled = allowed;
        AllowControlButton.Content = allowed ? "允许控制" : "被控端锁定";
        if (!allowed && _allowControl)
            SetMode(RemoteControlMode.ViewOnly, notify: false);
    }

    public void RenderEncodedFrame(EncodedRemoteFrame encoded)
    {
        _lastFrame = encoded;
        if (string.Equals(encoded.Encoding, "jpeg", StringComparison.OrdinalIgnoreCase))
        {
            using var decoded = SkiaSharp.SKBitmap.Decode(encoded.Payload);
            if (decoded is not null)
            {
                EnsureCompositeCanvas(decoded.Width, decoded.Height);
                using (var canvas = new SkiaSharp.SKCanvas(_compositeCanvas!))
                    canvas.DrawBitmap(decoded, 0, 0);
                BlitCompositeToWriteableBitmap();
            }
        }
        else if (string.Equals(encoded.Encoding, "jpeg-rect", StringComparison.OrdinalIgnoreCase))
        {
            if (_compositeCanvas is not null &&
                _compositeCanvas.Width == encoded.Width &&
                _compositeCanvas.Height == encoded.Height &&
                RemoteBinaryFrame.TryUnpackDeltaRectPayload(encoded.Payload, out var rx, out var ry, out _, out _, out var patchJpeg))
            {
                using var patch = SkiaSharp.SKBitmap.Decode(patchJpeg);
                if (patch is not null)
                {
                    using (var canvas = new SkiaSharp.SKCanvas(_compositeCanvas))
                        canvas.DrawBitmap(patch, rx, ry);
                    BlitCompositeToWriteableBitmap();
                }
            }
        }
        else
        {
            var bgra = FrameCodec.DecompressBgra(encoded.Payload, encoded.Width * encoded.Height * 4);
            RenderBgraPixels(encoded.Width, encoded.Height, bgra);
        }

        FrameImage.IsVisible = true;
        PlaceholderPanel.IsVisible = false;
        HeaderStatusText.Text = $"实时画面 · {encoded.Width}×{encoded.Height}";

        _framesInWindow++;
        _bytesInWindow += encoded.Payload.Length;
        var elapsed = (DateTimeOffset.UtcNow - _statsWindowStart).TotalSeconds;
        if (elapsed >= 1.0)
        {
            _currentFps = (int)Math.Round(_framesInWindow / elapsed);
            _currentKbps = (int)Math.Round(_bytesInWindow * 8.0 / 1000.0 / elapsed);
            _framesInWindow = 0;
            _bytesInWindow = 0;
            _statsWindowStart = DateTimeOffset.UtcNow;
            RefreshTelemetryBadge();
        }
    }

    private void EnsureCompositeCanvas(int width, int height)
    {
        if (_compositeCanvas is not null && _compositeCanvas.Width == width && _compositeCanvas.Height == height)
            return;
        _compositeCanvas?.Dispose();
        _compositeCanvas = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
    }

    private void BlitCompositeToWriteableBitmap()
    {
        if (_compositeCanvas is null) return;
        var w = _compositeCanvas.Width;
        var h = _compositeCanvas.Height;
        if (_reusableBgra is null || _reusableBgra.PixelSize.Width != w || _reusableBgra.PixelSize.Height != h)
        {
            _reusableBgra?.Dispose();
            _reusableBgra = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            FrameImage.Source = _reusableBgra;
        }
        using (var fb = _reusableBgra.Lock())
        {
            var bytes = _compositeCanvas.Bytes;
            Marshal.Copy(bytes, 0, fb.Address, Math.Min(bytes.Length, fb.RowBytes * fb.Size.Height));
        }
        FrameImage.InvalidateVisual();
    }

    private void RenderBgraPixels(int width, int height, byte[] bgra)
    {
        if (_reusableBgra is null || _reusableBgra.PixelSize.Width != width || _reusableBgra.PixelSize.Height != height)
        {
            _reusableBgra?.Dispose();
            _reusableBgra = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            FrameImage.Source = _reusableBgra;
        }
        using (var fb = _reusableBgra.Lock())
            Marshal.Copy(bgra, 0, fb.Address, Math.Min(bgra.Length, fb.RowBytes * fb.Size.Height));
        FrameImage.InvalidateVisual();
    }

    private void DisposeBitmaps()
    {
        FrameImage.Source = null;
        _reusableBgra?.Dispose();
        _reusableBgra = null;
        _currentDecodedBitmap?.Dispose();
        _currentDecodedBitmap = null;
    }

    private void ViewOnly_Click(object? sender, RoutedEventArgs e) => SetMode(RemoteControlMode.ViewOnly, notify: true);
    private void AllowControl_Click(object? sender, RoutedEventArgs e)
    {
        if (_hostAllowsControl) SetMode(RemoteControlMode.AllowControl, notify: true);
    }
    private void CollapseHud_Click(object? sender, RoutedEventArgs e) => SetHudCollapsed(true);
    private void ExpandHud_Click(object? sender, RoutedEventArgs e) => SetHudCollapsed(false);

    private void MonitorBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingMonitors || MonitorBox.SelectedIndex < 0) return;
        MonitorSelected?.Invoke(this, MonitorBox.SelectedIndex);
    }

    private void ShortcutWinD_Click(object? sender, RoutedEventArgs e) => EmitKeyCombo(0x5B, 0x44);
    private void ShortcutAltTab_Click(object? sender, RoutedEventArgs e) => EmitKeyCombo(0x12, 0x09);
    private void ShortcutTaskMgr_Click(object? sender, RoutedEventArgs e) => EmitKeyCombo(0x11, 0x10, 0x1B);

    private void ScaleMode_Click(object? sender, RoutedEventArgs e)
    {
        _nativeScale = !_nativeScale;
        FrameImage.Stretch = _nativeScale ? Avalonia.Media.Stretch.None : Avalonia.Media.Stretch.Uniform;
        var vis = _nativeScale ? Avalonia.Controls.Primitives.ScrollBarVisibility.Auto : Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
        CanvasScroller.HorizontalScrollBarVisibility = vis;
        CanvasScroller.VerticalScrollBarVisibility = vis;
        ScaleModeButton.Content = _nativeScale ? "1:1 原始" : "自适应";
    }

    private async void Screenshot_Click(object? sender, RoutedEventArgs e)
    {
        if (_lastFrame is not { } frame) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存远程桌面截图",
            SuggestedFileName = $"remote-screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png",
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG Image") { Patterns = ["*.png"] }]
        });
        if (file is null) return;
        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        if (string.Equals(frame.Encoding, "jpeg", StringComparison.OrdinalIgnoreCase))
        {
            using var img = SkiaSharp.SKImage.FromEncodedData(frame.Payload);
            using var png = img?.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            if (png is not null) png.SaveTo(stream);
        }
        else
        {
            var bgra = FrameCodec.DecompressBgra(frame.Payload, frame.Width * frame.Height * 4);
            var info = new SkiaSharp.SKImageInfo(frame.Width, frame.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
            var handle = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                using var img = SkiaSharp.SKImage.FromPixels(info, handle.AddrOfPinnedObject(), frame.Width * 4);
                using var png = img?.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                if (png is not null) png.SaveTo(stream);
            }
            finally { handle.Free(); }
        }
        HeaderStatusText.Text = "截图已保存";
    }

    private async void SendFile_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要加密发送给对端的文件（上限 50 MiB）",
            AllowMultiple = false
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
            FileSendRequested?.Invoke(this, path);
    }

    private void OnWindowDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is not { } files) return;
        foreach (var item in files)
        {
            if (item.TryGetLocalPath() is { } path && File.Exists(path))
            {
                FileSendRequested?.Invoke(this, path);
                break;
            }
        }
    }

    private void EmitKeyCombo(params int[] virtualKeys)
    {
        if (!_allowControl) return;
        foreach (var vk in virtualKeys)
            InputGenerated?.Invoke(this, new RemoteInputEvent(RemoteInputKind.KeyDown, ButtonOrKeyCode: vk));
        for (var i = virtualKeys.Length - 1; i >= 0; i--)
            InputGenerated?.Invoke(this, new RemoteInputEvent(RemoteInputKind.KeyUp, ButtonOrKeyCode: virtualKeys[i]));
    }

    private void SetHudCollapsed(bool collapsed)
    {
        HudExpandedBar.IsVisible = !collapsed;
        HudCollapsedPill.IsVisible = collapsed;
    }

    private void SetMode(RemoteControlMode mode, bool notify)
    {
        _allowControl = mode == RemoteControlMode.AllowControl && _hostAllowsControl;
        ViewOnlyButton.Classes.Set("active", !_allowControl);
        AllowControlButton.Classes.Set("active", _allowControl);
        ShortcutsPanel.IsVisible = _allowControl;
        if (notify) ModeChanged?.Invoke(this, _allowControl ? RemoteControlMode.AllowControl : RemoteControlMode.ViewOnly);
    }

    private void Fullscreen_Click(object? sender, RoutedEventArgs e) => ToggleFullscreen();

    private void OnWindowTextInput(object? sender, TextInputEventArgs e)
    {
        if (!_allowControl || string.IsNullOrEmpty(e.Text)) return;
        if (e.Text.Length == 1 && char.IsControl(e.Text[0])) return;
        InputGenerated?.Invoke(this, new RemoteInputEvent(RemoteInputKind.TextInput, Text: e.Text));
        e.Handled = true;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && WindowState == WindowState.FullScreen)
        {
            WindowState = _restoreState;
            SetHudCollapsed(false);
            e.Handled = true;
            return;
        }
        var hasCommandModifier = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
        if (_allowControl && (hasCommandModifier || IsNonPrintableKey(e.Key)) && TryMapKeyToVirtualKey(e.Key, out var vk))
        {
            InputGenerated?.Invoke(this, new RemoteInputEvent(RemoteInputKind.KeyDown, ButtonOrKeyCode: vk));
            e.Handled = true;
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        var hasCommandModifier = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0;
        if (_allowControl && e.Key != Key.F11 && (hasCommandModifier || IsNonPrintableKey(e.Key)) && TryMapKeyToVirtualKey(e.Key, out var vk))
        {
            InputGenerated?.Invoke(this, new RemoteInputEvent(RemoteInputKind.KeyUp, ButtonOrKeyCode: vk));
            e.Handled = true;
        }
    }

    private static bool IsNonPrintableKey(Key key) => key is
        Key.Back or Key.Tab or Key.Enter or Key.Escape or
        Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.CapsLock or
        Key.PageUp or Key.PageDown or Key.End or Key.Home or
        Key.Left or Key.Up or Key.Right or Key.Down or Key.Insert or Key.Delete or
        (>= Key.F1 and <= Key.F12);

    private void ToggleFullscreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _restoreState;
            SetHudCollapsed(false);
        }
        else
        {
            _restoreState = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            WindowState = WindowState.FullScreen;
        }
    }

    private void Stop_Click(object? sender, RoutedEventArgs e) => Close();

    private void Frame_PointerMoved(object? sender, PointerEventArgs e) => EmitPointer(RemoteInputKind.MouseMove, e, 0);

    private void Frame_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var button = e.GetCurrentPoint(FrameImage).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.RightButtonPressed => 2,
            PointerUpdateKind.MiddleButtonPressed => 3,
            _ => 1
        };
        EmitPointer(RemoteInputKind.MouseDown, e, button);
    }

    private void Frame_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var button = e.GetCurrentPoint(FrameImage).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.RightButtonReleased => 2,
            PointerUpdateKind.MiddleButtonReleased => 3,
            _ => 1
        };
        EmitPointer(RemoteInputKind.MouseUp, e, button);
    }

    private void Frame_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!_allowControl) return;
        var bounds = FrameImage.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var pos = e.GetPosition(FrameImage);
        var delta = (int)Math.Round(e.Delta.Y * 120);
        if (delta != 0)
            InputGenerated?.Invoke(this, new RemoteInputEvent(RemoteInputKind.MouseWheel, pos.X / bounds.Width, pos.Y / bounds.Height, WheelDelta: delta));
    }

    private void EmitPointer(RemoteInputKind kind, PointerEventArgs e, int button)
    {
        if (!_allowControl) return;
        var bounds = FrameImage.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var pos = e.GetPosition(FrameImage);
        InputGenerated?.Invoke(this, new RemoteInputEvent(kind, pos.X / bounds.Width, pos.Y / bounds.Height, button));
    }

    internal static bool TryMapKeyToVirtualKey(Key key, out int vk)
    {
        if (key is >= Key.A and <= Key.Z) { vk = 0x41 + (key - Key.A); return true; }
        if (key is >= Key.D0 and <= Key.D9) { vk = 0x30 + (key - Key.D0); return true; }
        if (key is >= Key.F1 and <= Key.F12) { vk = 0x70 + (key - Key.F1); return true; }
        vk = key switch
        {
            Key.Back => 0x08,
            Key.Tab => 0x09,
            Key.Enter => 0x0D,
            Key.LeftShift or Key.RightShift => 0x10,
            Key.LeftCtrl or Key.RightCtrl => 0x11,
            Key.LeftAlt or Key.RightAlt => 0x12,
            Key.CapsLock => 0x14,
            Key.Escape => 0x1B,
            Key.Space => 0x20,
            Key.PageUp => 0x21,
            Key.PageDown => 0x22,
            Key.End => 0x23,
            Key.Home => 0x24,
            Key.Left => 0x25,
            Key.Up => 0x26,
            Key.Right => 0x27,
            Key.Down => 0x28,
            Key.Insert => 0x2D,
            Key.Delete => 0x2E,
            Key.LWin => 0x5B,
            Key.RWin => 0x5C,
            Key.OemSemicolon => 0xBA,
            Key.OemPlus => 0xBB,
            Key.OemComma => 0xBC,
            Key.OemMinus => 0xBD,
            Key.OemPeriod => 0xBE,
            Key.OemQuestion => 0xBF,
            Key.OemTilde => 0xC0,
            Key.OemOpenBrackets => 0xDB,
            Key.OemPipe => 0xDC,
            Key.OemCloseBrackets => 0xDD,
            Key.OemQuotes => 0xDE,
            _ => 0
        };
        return vk != 0;
    }
}
