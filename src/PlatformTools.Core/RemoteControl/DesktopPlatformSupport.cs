using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace PlatformTools.Core.RemoteControl;

public sealed record MonitorBounds(int Index, int Left, int Top, int Width, int Height, double DpiScale = 1.0);

public sealed record LinuxDesktopEnvironment(bool Available, string Backend, bool RequiresPortalGrant, string Detail);

public interface IDesktopCapture
{
    MonitorBounds[] GetMonitors();
    RemoteScreenFrame CaptureMonitor(int monitorIndex, int maxWidth = 1920);
}

public interface IInputInjector
{
    void Inject(RemoteInputEvent input, MonitorBounds monitor);
    void ReleaseAllPressed();
}

public static class CoordinateMapper
{
    public static (int X, int Y) MapNormalizedToMonitor(double normalizedX, double normalizedY, MonitorBounds monitor)
    {
        var cx = Math.Clamp(normalizedX, 0.0, 1.0);
        var cy = Math.Clamp(normalizedY, 0.0, 1.0);
        var x = monitor.Left + (int)Math.Round(cx * Math.Max(1, monitor.Width - 1));
        var y = monitor.Top + (int)Math.Round(cy * Math.Max(1, monitor.Height - 1));
        return (x, y);
    }
}

/// <summary>
/// Tracks currently pressed keys and mouse buttons so that on disconnect, revocation, or exit,
/// all held inputs are released cleanly without leaving stuck modifiers.
/// </summary>
public sealed class InputStateTracker
{
    private readonly HashSet<int> _pressedKeys = [];
    private readonly HashSet<int> _pressedButtons = [];
    private readonly object _sync = new();

    public void Record(RemoteInputEvent input)
    {
        lock (_sync)
        {
            switch (input.Kind)
            {
                case RemoteInputKind.KeyDown: _pressedKeys.Add(input.ButtonOrKeyCode); break;
                case RemoteInputKind.KeyUp: _pressedKeys.Remove(input.ButtonOrKeyCode); break;
                case RemoteInputKind.MouseDown: _pressedButtons.Add(input.ButtonOrKeyCode); break;
                case RemoteInputKind.MouseUp: _pressedButtons.Remove(input.ButtonOrKeyCode); break;
            }
        }
    }

    public RemoteInputEvent[] DrainReleaseEvents()
    {
        lock (_sync)
        {
            var list = new List<RemoteInputEvent>(_pressedKeys.Count + _pressedButtons.Count);
            foreach (var key in _pressedKeys) list.Add(new RemoteInputEvent(RemoteInputKind.KeyUp, ButtonOrKeyCode: key));
            foreach (var btn in _pressedButtons) list.Add(new RemoteInputEvent(RemoteInputKind.MouseUp, ButtonOrKeyCode: btn));
            _pressedKeys.Clear();
            _pressedButtons.Clear();
            return [.. list];
        }
    }
}

public static class LinuxDesktopSessionDetector
{
    public static LinuxDesktopEnvironment Detect(Func<string, string?>? getEnv = null, Func<string, bool>? fileExists = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        fileExists ??= File.Exists;

        var sessionType = (getEnv("XDG_SESSION_TYPE") ?? "").Trim().ToLowerInvariant();
        var waylandDisplay = getEnv("WAYLAND_DISPLAY");
        var x11Display = getEnv("DISPLAY");

        if (sessionType == "wayland" || !string.IsNullOrWhiteSpace(waylandDisplay))
        {
            var hasPortal = fileExists("/usr/libexec/xdg-desktop-portal") || fileExists("/usr/lib/xdg-desktop-portal");
            return new LinuxDesktopEnvironment(
                hasPortal,
                "wayland",
                true,
                hasPortal
                    ? "Wayland session detected; screen capture and input require XDG Desktop Portal authorization."
                    : "Wayland session detected without xdg-desktop-portal; remote capture/input is unavailable.");
        }

        if (sessionType == "x11" || !string.IsNullOrWhiteSpace(x11Display))
        {
            return new LinuxDesktopEnvironment(true, "x11", false, "X11 graphical session detected.");
        }

        return new LinuxDesktopEnvironment(false, "none", false, "No active X11 or Wayland graphical session detected; remote desktop unavailable.");
    }
}

public sealed class WindowsDesktopInputBridge : IInputInjector
{
    private readonly InputStateTracker _tracker = new();
    private readonly Action<RemoteInputEvent, MonitorBounds>? _dispatch;

    public const string SecurityLimitation =
        "Standard user sessions cannot capture or inject input into UAC secure desktops or the Windows lock screen without a SYSTEM service.";

    public WindowsDesktopInputBridge(Action<RemoteInputEvent, MonitorBounds>? dispatch = null)
    {
        _dispatch = dispatch;
    }

    public static MonitorBounds GetVirtualScreenBounds()
    {
        if (!OperatingSystem.IsWindows())
            return new MonitorBounds(0, 0, 0, 1920, 1080, 1.0);
        return new MonitorBounds(
            0,
            GetSystemMetrics(76 /* SM_XVIRTUALSCREEN */),
            GetSystemMetrics(77 /* SM_YVIRTUALSCREEN */),
            Math.Max(1, GetSystemMetrics(78 /* SM_CXVIRTUALSCREEN */)),
            Math.Max(1, GetSystemMetrics(79 /* SM_CYVIRTUALSCREEN */)));
    }

    public void Inject(RemoteInputEvent input, MonitorBounds monitor)
    {
        _tracker.Record(input);
        if (_dispatch is not null)
        {
            _dispatch(input, monitor);
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        SendWin32Input(input, monitor);
    }

    public void ReleaseAllPressed()
    {
        var bounds = GetVirtualScreenBounds();
        foreach (var release in _tracker.DrainReleaseEvents())
        {
            if (_dispatch is not null) _dispatch(release, bounds);
            else if (OperatingSystem.IsWindows()) SendWin32Input(release, bounds);
        }
    }

    private static void SendWin32Input(RemoteInputEvent ev, MonitorBounds monitor)
    {
        var (x, y) = CoordinateMapper.MapNormalizedToMonitor(ev.NormalizedX, ev.NormalizedY, monitor);
        var virtualBounds = GetVirtualScreenBounds();
        var absX = (int)Math.Round((x - virtualBounds.Left) * 65535.0 / Math.Max(1, virtualBounds.Width - 1));
        var absY = (int)Math.Round((y - virtualBounds.Top) * 65535.0 / Math.Max(1, virtualBounds.Height - 1));

        var input = new INPUT();
        if (ev.Kind is RemoteInputKind.MouseMove or RemoteInputKind.MouseDown or RemoteInputKind.MouseUp or RemoteInputKind.MouseWheel)
        {
            input.type = 0; // INPUT_MOUSE
            input.U.mi.dx = absX;
            input.U.mi.dy = absY;
            if (ev.Kind == RemoteInputKind.MouseWheel)
            {
                input.U.mi.mouseData = unchecked((uint)ev.WheelDelta);
                input.U.mi.dwFlags = 0x0800u; // MOUSEEVENTF_WHEEL
            }
            else
            {
                input.U.mi.dwFlags = 0x8000 /* MOUSEEVENTF_ABSOLUTE */ | 0x4000 /* MOUSEEVENTF_VIRTUALDESK */ | ev.Kind switch
                {
                    RemoteInputKind.MouseMove => 0x0001u,
                    RemoteInputKind.MouseDown => ev.ButtonOrKeyCode switch { 2 => 0x0008u, 3 => 0x0020u, _ => 0x0002u },
                    RemoteInputKind.MouseUp => ev.ButtonOrKeyCode switch { 2 => 0x0010u, 3 => 0x0040u, _ => 0x0004u },
                    _ => 0u
                };
            }
        }
        else if (ev.Kind == RemoteInputKind.TextInput && !string.IsNullOrEmpty(ev.Text))
        {
            var inputs = new List<INPUT>(ev.Text.Length * 2);
            foreach (var ch in ev.Text)
            {
                var down = new INPUT { type = 1 };
                down.U.ki.wScan = ch;
                down.U.ki.dwFlags = 0x0004u; // KEYEVENTF_UNICODE
                var up = new INPUT { type = 1 };
                up.U.ki.wScan = ch;
                up.U.ki.dwFlags = 0x0004u | 0x0002u; // KEYEVENTF_UNICODE | KEYEVENTF_KEYUP
                inputs.Add(down);
                inputs.Add(up);
            }
            if (inputs.Count > 0) _ = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
            return;
        }
        else
        {
            input.type = 1; // INPUT_KEYBOARD
            input.U.ki.wVk = (ushort)ev.ButtonOrKeyCode;
            input.U.ki.dwFlags = ev.Kind == RemoteInputKind.KeyUp ? 0x0002u /* KEYEVENTF_KEYUP */ : 0u;
        }
        _ = SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }
}

public static class FrameCodec
{
    public static byte[] CompressBgra(byte[] bgra)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            gz.Write(bgra, 0, bgra.Length);
        return ms.ToArray();
    }

    public static byte[] DecompressBgra(byte[] compressed, int expectedLength)
    {
        var output = new byte[expectedLength];
        using var ms = new MemoryStream(compressed);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        var offset = 0;
        while (offset < expectedLength)
        {
            var read = gz.Read(output, offset, expectedLength - offset);
            if (read <= 0) break;
            offset += read;
        }
        return output;
    }
}

public sealed class WindowsDesktopCapture : IDesktopCapture
{
    public MonitorBounds[] GetMonitors()
    {
        var all = WindowsDesktopInputBridge.GetVirtualScreenBounds();
        if (!OperatingSystem.IsWindows()) return [all];
        var list = new List<MonitorBounds> { all };
        var idx = 1;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT rect, IntPtr _) =>
        {
            var w = Math.Max(1, rect.Right - rect.Left);
            var h = Math.Max(1, rect.Bottom - rect.Top);
            list.Add(new MonitorBounds(idx++, rect.Left, rect.Top, w, h));
            return true;
        }, IntPtr.Zero);
        return [.. list];
    }

    public MonitorBounds GetMonitorBounds(int monitorIndex)
    {
        var monitors = GetMonitors();
        return monitorIndex >= 0 && monitorIndex < monitors.Length ? monitors[monitorIndex] : monitors[0];
    }

    public RemoteScreenFrame CaptureMonitor(int monitorIndex, int maxWidth = 1920)
    {
        var bounds = GetMonitorBounds(monitorIndex);
        if (!OperatingSystem.IsWindows())
            return new RemoteScreenFrame(1, 1, [0, 0, 0, 255], DateTimeOffset.UtcNow);

        var srcW = Math.Max(1, bounds.Width);
        var srcH = Math.Max(1, bounds.Height);
        var capW = Math.Clamp(maxWidth, 640, 3840);
        var dstW = srcW > capW ? capW : srcW;
        var dstH = dstW == srcW ? srcH : Math.Max(1, (int)Math.Round(srcH * (dstW / (double)srcW)));

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) throw new InvalidOperationException("Failed to acquire screen DC.");
        var memDc = CreateCompatibleDC(screenDc);
        var hBitmap = CreateCompatibleBitmap(screenDc, dstW, dstH);
        var oldBitmap = SelectObject(memDc, hBitmap);
        try
        {
            if (dstW == srcW && dstH == srcH)
            {
                BitBlt(memDc, 0, 0, dstW, dstH, screenDc, bounds.Left, bounds.Top, 0x00CC0020 /* SRCCOPY */);
            }
            else
            {
                SetStretchBltMode(memDc, 4 /* HALFTONE */);
                SetBrushOrgEx(memDc, 0, 0, IntPtr.Zero);
                StretchBlt(memDc, 0, 0, dstW, dstH, screenDc, bounds.Left, bounds.Top, srcW, srcH, 0x00CC0020 /* SRCCOPY */);
            }
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = dstW,
                    biHeight = -dstH, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };
            var buffer = new byte[dstW * dstH * 4];
            GetDIBits(memDc, hBitmap, 0, (uint)dstH, buffer, ref bmi, 0);
            return new RemoteScreenFrame(dstW, dstH, buffer, DateTimeOffset.UtcNow);
        }
        finally
        {
            SelectObject(memDc, oldBitmap);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }
}
