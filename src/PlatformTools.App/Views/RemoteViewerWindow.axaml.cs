using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PlatformTools.Core.RemoteControl;

namespace PlatformTools.App.Views;

public partial class RemoteViewerWindow : Window
{
    public event EventHandler<RemoteControlMode>? ModeChanged;
    public event EventHandler<RemoteInputEvent>? InputGenerated;
    public event EventHandler? StopRequested;

    private bool _allowControl;
    private WindowState _restoreState = WindowState.Normal;

    public RemoteViewerWindow()
    {
        InitializeComponent();
        KeyDown += OnWindowKeyDown;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty)
                FullscreenButton.Content = WindowState == WindowState.FullScreen ? "退出全屏 (F11)" : "全屏 (F11)";
        };
        Closed += (_, _) => StopRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Configure(string fingerprint, RemoteControlMode mode)
    {
        Title = $"远程桌面 ({fingerprint}) - Platform Tools";
        HeaderStatusText.Text = $"指纹 {fingerprint} · 等待画面";
        SetMode(mode, notify: false);
    }

    public void RenderFrame(RemoteScreenFrame frame)
    {
        var bmp = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = bmp.Lock())
            Marshal.Copy(frame.BgraPixels, 0, fb.Address, Math.Min(frame.BgraPixels.Length, fb.RowBytes * fb.Size.Height));
        FrameImage.Source = bmp;
        FrameImage.IsVisible = true;
        PlaceholderPanel.IsVisible = false;
        HeaderStatusText.Text = $"实时画面 · {frame.Width}×{frame.Height}";
    }

    private void ViewOnly_Click(object? sender, RoutedEventArgs e) => SetMode(RemoteControlMode.ViewOnly, notify: true);
    private void AllowControl_Click(object? sender, RoutedEventArgs e) => SetMode(RemoteControlMode.AllowControl, notify: true);

    private void SetMode(RemoteControlMode mode, bool notify)
    {
        _allowControl = mode == RemoteControlMode.AllowControl;
        ViewOnlyButton.Classes.Set("active", !_allowControl);
        AllowControlButton.Classes.Set("active", _allowControl);
        if (notify) ModeChanged?.Invoke(this, mode);
    }

    private void Fullscreen_Click(object? sender, RoutedEventArgs e) => ToggleFullscreen();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && WindowState == WindowState.FullScreen)
        {
            WindowState = _restoreState;
            e.Handled = true;
        }
    }

    private void ToggleFullscreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _restoreState;
        }
        else
        {
            _restoreState = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            WindowState = WindowState.FullScreen;
        }
    }

    private void Stop_Click(object? sender, RoutedEventArgs e) => Close();

    private void Frame_PointerMoved(object? sender, PointerEventArgs e) => EmitPointer(RemoteInputKind.MouseMove, e, 0);
    private void Frame_PointerPressed(object? sender, PointerPressedEventArgs e) => EmitPointer(RemoteInputKind.MouseDown, e, e.GetCurrentPoint(FrameImage).Properties.IsRightButtonPressed ? 2 : 1);
    private void Frame_PointerReleased(object? sender, PointerReleasedEventArgs e) => EmitPointer(RemoteInputKind.MouseUp, e, 1);

    private void EmitPointer(RemoteInputKind kind, PointerEventArgs e, int button)
    {
        if (!_allowControl) return;
        var bounds = FrameImage.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var pos = e.GetPosition(FrameImage);
        InputGenerated?.Invoke(this, new RemoteInputEvent(kind, pos.X / bounds.Width, pos.Y / bounds.Height, button));
    }
}
