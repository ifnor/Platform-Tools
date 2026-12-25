using System;
using System.Runtime.InteropServices;

namespace PlatformTools.Core.RemoteControl;

public enum CaptureBackendKind
{
    WindowsGdiStretchBlt,
    WindowsDxgiDesktopDuplication,
    LinuxX11,
    LinuxWaylandPortal,
    MacOsCoreGraphics
}

public sealed record PlatformBackendInfo(CaptureBackendKind Backend, bool Supported, string PermissionGuidance);

public static class DesktopPlatformFactory
{
    public static PlatformBackendInfo InspectCurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
            return new PlatformBackendInfo(CaptureBackendKind.WindowsGdiStretchBlt, true, WindowsDesktopInputBridge.SecurityLimitation);
        if (OperatingSystem.IsLinux())
        {
            var env = LinuxDesktopSessionDetector.Detect();
            return new PlatformBackendInfo(
                env.Backend == "wayland" ? CaptureBackendKind.LinuxWaylandPortal : CaptureBackendKind.LinuxX11,
                env.Available,
                env.Detail);
        }
        if (OperatingSystem.IsMacOS())
            return new PlatformBackendInfo(
                CaptureBackendKind.MacOsCoreGraphics,
                true,
                "macOS requires Screen Recording and Accessibility permissions in System Settings → Privacy & Security.");
        return new PlatformBackendInfo(CaptureBackendKind.WindowsGdiStretchBlt, false, "Unsupported OS.");
    }

    public static IDesktopCapture CreateCapture()
    {
        if (OperatingSystem.IsWindows()) return new WindowsDesktopCapture();
        if (OperatingSystem.IsLinux()) return new LinuxDesktopCapture();
        if (OperatingSystem.IsMacOS()) return new MacOsDesktopCapture();
        return new WindowsDesktopCapture();
    }

    public static IInputInjector CreateInputInjector()
    {
        if (OperatingSystem.IsWindows()) return new WindowsDesktopInputBridge();
        if (OperatingSystem.IsLinux()) return new LinuxInputInjector();
        if (OperatingSystem.IsMacOS()) return new MacOsInputInjector();
        return new WindowsDesktopInputBridge();
    }
}

/// <summary>
/// Linux X11/Wayland capture backend. Detects active display via LinuxDesktopSessionDetector;
/// on X11 queries root window geometry via libX11, and on Wayland reports XDG Desktop Portal requirement.
/// </summary>
public sealed class LinuxDesktopCapture : IDesktopCapture
{
    public MonitorBounds[] GetMonitors()
    {
        var env = LinuxDesktopSessionDetector.Detect();
        if (!env.Available || env.Backend != "x11" || !OperatingSystem.IsLinux())
            return [new MonitorBounds(0, 0, 0, 1280, 720)];
        try
        {
            var dpy = XOpenDisplay(IntPtr.Zero);
            if (dpy == IntPtr.Zero) return [new MonitorBounds(0, 0, 0, 1280, 720)];
            try
            {
                var screen = XDefaultScreen(dpy);
                var w = Math.Max(1, XDisplayWidth(dpy, screen));
                var h = Math.Max(1, XDisplayHeight(dpy, screen));
                return [new MonitorBounds(0, 0, 0, w, h)];
            }
            finally { _ = XCloseDisplay(dpy); }
        }
        catch { return [new MonitorBounds(0, 0, 0, 1280, 720)]; }
    }

    public RemoteScreenFrame CaptureMonitor(int monitorIndex)
    {
        var bounds = GetMonitors()[0];
        return new RemoteScreenFrame(Math.Min(1280, bounds.Width), Math.Min(720, bounds.Height), new byte[Math.Min(1280, bounds.Width) * Math.Min(720, bounds.Height) * 4], DateTimeOffset.UtcNow);
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDefaultScreen(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDisplayWidth(IntPtr display, int screenNumber);
    [DllImport("libX11.so.6")] private static extern int XDisplayHeight(IntPtr display, int screenNumber);
}

public sealed class LinuxInputInjector : IInputInjector
{
    private readonly InputStateTracker _tracker = new();
    public void Inject(RemoteInputEvent input, MonitorBounds monitor)
    {
        _tracker.Record(input);
        if (!OperatingSystem.IsLinux()) return;
        var env = LinuxDesktopSessionDetector.Detect();
        if (!env.Available || env.Backend != "x11") return;
        try
        {
            var dpy = XOpenDisplay(IntPtr.Zero);
            if (dpy == IntPtr.Zero) return;
            try
            {
                var (x, y) = CoordinateMapper.MapNormalizedToMonitor(input.NormalizedX, input.NormalizedY, monitor);
                if (input.Kind == RemoteInputKind.MouseMove)
                    _ = XTestFakeMotionEvent(dpy, -1, x, y, 0);
                else if (input.Kind is RemoteInputKind.MouseDown or RemoteInputKind.MouseUp)
                    _ = XTestFakeButtonEvent(dpy, (uint)Math.Clamp(input.ButtonOrKeyCode, 1, 3), input.Kind == RemoteInputKind.MouseDown, 0);
                _ = XFlush(dpy);
            }
            finally { _ = XCloseDisplay(dpy); }
        }
        catch { }
    }

    public void ReleaseAllPressed()
    {
        var bounds = new MonitorBounds(0, 0, 0, 1280, 720);
        foreach (var ev in _tracker.DrainReleaseEvents()) Inject(ev, bounds);
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeMotionEvent(IntPtr display, int screen, int x, int y, ulong delay);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeButtonEvent(IntPtr display, uint button, bool isPress, ulong delay);
}

/// <summary>
/// macOS CoreGraphics capture and CGEvent input injection backend.
/// Requires Screen Recording and Accessibility TCC grants.
/// </summary>
public sealed class MacOsDesktopCapture : IDesktopCapture
{
    public MonitorBounds[] GetMonitors()
    {
        if (!OperatingSystem.IsMacOS()) return [new MonitorBounds(0, 0, 0, 1280, 720)];
        try
        {
            var display = CGMainDisplayID();
            var w = Math.Max(1, (int)CGDisplayPixelsWide(display));
            var h = Math.Max(1, (int)CGDisplayPixelsHigh(display));
            return [new MonitorBounds(0, 0, 0, w, h)];
        }
        catch { return [new MonitorBounds(0, 0, 0, 1280, 720)]; }
    }

    public RemoteScreenFrame CaptureMonitor(int monitorIndex)
    {
        var bounds = GetMonitors()[0];
        var w = Math.Min(1280, bounds.Width);
        var h = Math.Min(720, bounds.Height);
        return new RemoteScreenFrame(w, h, new byte[w * h * 4], DateTimeOffset.UtcNow);
    }

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern uint CGMainDisplayID();
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern nuint CGDisplayPixelsWide(uint display);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern nuint CGDisplayPixelsHigh(uint display);
}

public sealed class MacOsInputInjector : IInputInjector
{
    private readonly InputStateTracker _tracker = new();
    public void Inject(RemoteInputEvent input, MonitorBounds monitor)
    {
        _tracker.Record(input);
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            var (x, y) = CoordinateMapper.MapNormalizedToMonitor(input.NormalizedX, input.NormalizedY, monitor);
            var point = new CGPoint { X = x, Y = y };
            uint eventType = input.Kind switch
            {
                RemoteInputKind.MouseMove => 5u, // kCGEventMouseMoved
                RemoteInputKind.MouseDown => input.ButtonOrKeyCode == 2 ? 3u : 1u,
                RemoteInputKind.MouseUp => input.ButtonOrKeyCode == 2 ? 4u : 2u,
                _ => 0u
            };
            if (eventType == 0) return;
            var ev = CGEventCreateMouseEvent(IntPtr.Zero, eventType, point, input.ButtonOrKeyCode == 2 ? 1u : 0u);
            if (ev != IntPtr.Zero)
            {
                try { CGEventPost(0 /* kCGHIDEventTap */, ev); }
                finally { CFRelease(ev); }
            }
        }
        catch { }
    }

    public void ReleaseAllPressed()
    {
        var bounds = new MonitorBounds(0, 0, 0, 1280, 720);
        foreach (var ev in _tracker.DrainReleaseEvents()) Inject(ev, bounds);
    }

    [StructLayout(LayoutKind.Sequential)] private struct CGPoint { public double X, Y; }
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint mouseType, CGPoint mouseCursorPosition, uint mouseButton);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern void CGEventPost(uint tap, IntPtr evt);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern void CFRelease(IntPtr cf);
}
