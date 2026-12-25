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

    public RemoteScreenFrame CaptureMonitor(int monitorIndex, int maxWidth = 1920)
    {
        var bounds = GetMonitors()[0];
        var capW = Math.Clamp(maxWidth, 640, 3840);
        var targetW = Math.Min(capW, bounds.Width);
        var targetH = targetW == bounds.Width ? bounds.Height : Math.Max(1, (int)Math.Round(bounds.Height * (targetW / (double)bounds.Width)));
        if (!OperatingSystem.IsLinux())
            return new RemoteScreenFrame(targetW, targetH, new byte[targetW * targetH * 4], DateTimeOffset.UtcNow);
        var env = LinuxDesktopSessionDetector.Detect();
        if (!env.Available || env.Backend != "x11")
            return new RemoteScreenFrame(targetW, targetH, new byte[targetW * targetH * 4], DateTimeOffset.UtcNow);
        try
        {
            var dpy = XOpenDisplay(IntPtr.Zero);
            if (dpy == IntPtr.Zero) return new RemoteScreenFrame(targetW, targetH, new byte[targetW * targetH * 4], DateTimeOffset.UtcNow);
            try
            {
                var screen = XDefaultScreen(dpy);
                var root = XRootWindow(dpy, screen);
                var imgPtr = XGetImage(dpy, root, 0, 0, (uint)bounds.Width, (uint)bounds.Height, ~0UL, 2 /* ZPixmap */);
                if (imgPtr == IntPtr.Zero)
                    return new RemoteScreenFrame(targetW, targetH, new byte[targetW * targetH * 4], DateTimeOffset.UtcNow);
                try
                {
                    var img = Marshal.PtrToStructure<XImage>(imgPtr);
                    if (img.data == IntPtr.Zero || img.bytes_per_line <= 0 || img.bits_per_pixel < 24)
                        return new RemoteScreenFrame(targetW, targetH, new byte[targetW * targetH * 4], DateTimeOffset.UtcNow);
                    var bpp = img.bits_per_pixel / 8;
                    var srcLen = img.bytes_per_line * img.height;
                    var src = new byte[srcLen];
                    Marshal.Copy(img.data, src, 0, srcLen);
                    var bgra = DownscaleToBgra(src, img.width, img.height, img.bytes_per_line, bpp, targetW, targetH);
                    return new RemoteScreenFrame(targetW, targetH, bgra, DateTimeOffset.UtcNow);
                }
                finally { _ = XDestroyImage(imgPtr); }
            }
            finally { _ = XCloseDisplay(dpy); }
        }
        catch { return new RemoteScreenFrame(targetW, targetH, new byte[targetW * targetH * 4], DateTimeOffset.UtcNow); }
    }

    internal static byte[] DownscaleToBgra(byte[] src, int srcW, int srcH, int srcStride, int srcBpp, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        for (var y = 0; y < dstH; y++)
        {
            var sy = Math.Min(srcH - 1, y * srcH / dstH);
            var srcRow = sy * srcStride;
            var dstRow = y * dstW * 4;
            for (var x = 0; x < dstW; x++)
            {
                var sx = Math.Min(srcW - 1, x * srcW / dstW);
                var sp = srcRow + sx * srcBpp;
                var dp = dstRow + x * 4;
                if (sp + 2 < src.Length)
                {
                    dst[dp] = src[sp];
                    dst[dp + 1] = src[sp + 1];
                    dst[dp + 2] = src[sp + 2];
                    dst[dp + 3] = 255;
                }
            }
        }
        return dst;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XImage
    {
        public int width, height, xoffset, format;
        public IntPtr data;
        public int byte_order, bitmap_unit, bitmap_bit_order, bitmap_pad, depth, bytes_per_line, bits_per_pixel;
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XDefaultScreen(IntPtr display);
    [DllImport("libX11.so.6")] private static extern IntPtr XRootWindow(IntPtr display, int screenNumber);
    [DllImport("libX11.so.6")] private static extern int XDisplayWidth(IntPtr display, int screenNumber);
    [DllImport("libX11.so.6")] private static extern int XDisplayHeight(IntPtr display, int screenNumber);
    [DllImport("libX11.so.6")] private static extern IntPtr XGetImage(IntPtr display, IntPtr drawable, int x, int y, uint width, uint height, ulong planeMask, int format);
    [DllImport("libX11.so.6")] private static extern int XDestroyImage(IntPtr ximage);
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
                {
                    _ = XTestFakeMotionEvent(dpy, -1, x, y, 0);
                }
                else if (input.Kind is RemoteInputKind.MouseDown or RemoteInputKind.MouseUp)
                {
                    _ = XTestFakeButtonEvent(dpy, (uint)Math.Clamp(input.ButtonOrKeyCode, 1, 3), input.Kind == RemoteInputKind.MouseDown, 0);
                }
                else if (input.Kind == RemoteInputKind.MouseWheel && input.WheelDelta != 0)
                {
                    uint btn = input.WheelDelta > 0 ? 4u : 5u;
                    _ = XTestFakeButtonEvent(dpy, btn, true, 0);
                    _ = XTestFakeButtonEvent(dpy, btn, false, 0);
                }
                else if (input.Kind is RemoteInputKind.KeyDown or RemoteInputKind.KeyUp && MapWin32VkToX11KeySym(input.ButtonOrKeyCode, out var keysym))
                {
                    var keycode = XKeysymToKeycode(dpy, keysym);
                    if (keycode != 0)
                        _ = XTestFakeKeyEvent(dpy, keycode, input.Kind == RemoteInputKind.KeyDown, 0);
                }
                _ = XFlush(dpy);
            }
            finally { _ = XCloseDisplay(dpy); }
        }
        catch { }
    }

    public static bool MapWin32VkToX11KeySym(int vk, out ulong keysym)
    {
        if (vk is >= 0x41 and <= 0x5A) { keysym = (ulong)(vk + 0x20); return true; } // a-z
        if (vk is >= 0x30 and <= 0x39) { keysym = (ulong)vk; return true; } // 0-9
        if (vk is >= 0x70 and <= 0x7B) { keysym = (ulong)(0xFFBE + (vk - 0x70)); return true; } // F1-F12
        keysym = vk switch
        {
            0x08 => 0xFF08, // BackSpace
            0x09 => 0xFF09, // Tab
            0x0D => 0xFF0D, // Return
            0x10 => 0xFFE1, // Shift_L
            0x11 => 0xFFE3, // Control_L
            0x12 => 0xFFE9, // Alt_L
            0x1B => 0xFF1B, // Escape
            0x20 => 0x0020, // Space
            0x25 => 0xFF51, // Left
            0x26 => 0xFF52, // Up
            0x27 => 0xFF53, // Right
            0x28 => 0xFF54, // Down
            0x2E => 0xFFFF, // Delete
            0x5B => 0xFFEB, // Super_L
            _ => 0
        };
        return keysym != 0;
    }

    public void ReleaseAllPressed()
    {
        var bounds = new MonitorBounds(0, 0, 0, 1280, 720);
        foreach (var ev in _tracker.DrainReleaseEvents()) Inject(ev, bounds);
    }

    [DllImport("libX11.so.6")] private static extern IntPtr XOpenDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(IntPtr display);
    [DllImport("libX11.so.6")] private static extern int XFlush(IntPtr display);
    [DllImport("libX11.so.6")] private static extern uint XKeysymToKeycode(IntPtr display, ulong keysym);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeMotionEvent(IntPtr display, int screen, int x, int y, ulong delay);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeButtonEvent(IntPtr display, uint button, bool isPress, ulong delay);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, bool isPress, ulong delay);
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

    public RemoteScreenFrame CaptureMonitor(int monitorIndex, int maxWidth = 1920)
    {
        var bounds = GetMonitors()[0];
        var capW = Math.Clamp(maxWidth, 640, 3840);
        var w = Math.Min(capW, bounds.Width);
        var h = w == bounds.Width ? bounds.Height : Math.Max(1, (int)Math.Round(bounds.Height * (w / (double)bounds.Width)));
        if (!OperatingSystem.IsMacOS())
            return new RemoteScreenFrame(w, h, new byte[w * h * 4], DateTimeOffset.UtcNow);
        try
        {
            var display = CGMainDisplayID();
            var cgImg = CGDisplayCreateImage(display);
            if (cgImg == IntPtr.Zero) return new RemoteScreenFrame(w, h, new byte[w * h * 4], DateTimeOffset.UtcNow);
            try
            {
                var srcW = (int)CGImageGetWidth(cgImg);
                var srcH = (int)CGImageGetHeight(cgImg);
                var stride = (int)CGImageGetBytesPerRow(cgImg);
                var provider = CGImageGetDataProvider(cgImg);
                var cfData = CGDataProviderCopyData(provider);
                if (cfData == IntPtr.Zero) return new RemoteScreenFrame(w, h, new byte[w * h * 4], DateTimeOffset.UtcNow);
                try
                {
                    var len = (int)CFDataGetLength(cfData);
                    var ptr = CFDataGetBytePtr(cfData);
                    if (ptr == IntPtr.Zero || len <= 0) return new RemoteScreenFrame(w, h, new byte[w * h * 4], DateTimeOffset.UtcNow);
                    var src = new byte[len];
                    Marshal.Copy(ptr, src, 0, len);
                    var bgra = LinuxDesktopCapture.DownscaleToBgra(src, srcW, srcH, stride, 4, w, h);
                    return new RemoteScreenFrame(w, h, bgra, DateTimeOffset.UtcNow);
                }
                finally { CFRelease(cfData); }
            }
            finally { CGImageRelease(cgImg); }
        }
        catch { return new RemoteScreenFrame(w, h, new byte[w * h * 4], DateTimeOffset.UtcNow); }
    }

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern uint CGMainDisplayID();
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern nuint CGDisplayPixelsWide(uint display);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern nuint CGDisplayPixelsHigh(uint display);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern IntPtr CGDisplayCreateImage(uint display);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern void CGImageRelease(IntPtr image);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern nuint CGImageGetWidth(IntPtr image);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern nuint CGImageGetHeight(IntPtr image);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern nuint CGImageGetBytesPerRow(IntPtr image);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern IntPtr CGImageGetDataProvider(IntPtr image);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern IntPtr CGDataProviderCopyData(IntPtr provider);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern nint CFDataGetLength(IntPtr data);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern IntPtr CFDataGetBytePtr(IntPtr data);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern void CFRelease(IntPtr cf);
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
            if (input.Kind == RemoteInputKind.TextInput && !string.IsNullOrEmpty(input.Text))
            {
                var chars = input.Text.ToCharArray();
                var down = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, true);
                var up = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, false);
                try
                {
                    if (down != IntPtr.Zero) { CGEventKeyboardSetUnicodeString(down, (nuint)chars.Length, chars); CGEventPost(0, down); }
                    if (up != IntPtr.Zero) { CGEventKeyboardSetUnicodeString(up, (nuint)chars.Length, chars); CGEventPost(0, up); }
                }
                finally { if (down != IntPtr.Zero) CFRelease(down); if (up != IntPtr.Zero) CFRelease(up); }
                return;
            }
            if (input.Kind is RemoteInputKind.KeyDown or RemoteInputKind.KeyUp && MapWin32VkToMacKeyCode(input.ButtonOrKeyCode, out var macKey))
            {
                var keyEv = CGEventCreateKeyboardEvent(IntPtr.Zero, macKey, input.Kind == RemoteInputKind.KeyDown);
                if (keyEv != IntPtr.Zero) { try { CGEventPost(0, keyEv); } finally { CFRelease(keyEv); } }
                return;
            }
            if (input.Kind == RemoteInputKind.MouseWheel && input.WheelDelta != 0)
            {
                var wheelEv = CGEventCreateScrollWheelEvent(IntPtr.Zero, 1 /* pixel */, 1, input.WheelDelta / 12);
                if (wheelEv != IntPtr.Zero) { try { CGEventPost(0, wheelEv); } finally { CFRelease(wheelEv); } }
                return;
            }
            var (x, y) = CoordinateMapper.MapNormalizedToMonitor(input.NormalizedX, input.NormalizedY, monitor);
            var point = new CGPoint { X = x, Y = y };
            uint eventType = input.Kind switch
            {
                RemoteInputKind.MouseMove => 5u,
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

    public static bool MapWin32VkToMacKeyCode(int vk, out ushort macKeyCode)
    {
        macKeyCode = vk switch
        {
            0x41 => 0, 0x53 => 1, 0x44 => 2, 0x46 => 3, 0x48 => 4, 0x47 => 5, 0x5A => 6, 0x58 => 7,
            0x43 => 8, 0x56 => 9, 0x42 => 11, 0x51 => 12, 0x57 => 13, 0x45 => 14, 0x52 => 15, 0x59 => 16,
            0x54 => 17, 0x31 => 18, 0x32 => 19, 0x33 => 20, 0x34 => 21, 0x36 => 22, 0x35 => 23, 0x39 => 25,
            0x37 => 26, 0x38 => 28, 0x30 => 29, 0x4F => 31, 0x55 => 32, 0x49 => 34, 0x50 => 35, 0x0D => 36,
            0x4C => 37, 0x4A => 38, 0x4B => 40, 0x4E => 45, 0x4D => 46, 0x09 => 48, 0x20 => 49, 0x08 => 51,
            0x1B => 53, 0x5B => 55, 0x10 => 56, 0x12 => 58, 0x11 => 59,
            0x25 => 123, 0x27 => 124, 0x28 => 125, 0x26 => 126,
            _ => ushort.MaxValue
        };
        return macKeyCode != ushort.MaxValue;
    }

    public void ReleaseAllPressed()
    {
        var bounds = new MonitorBounds(0, 0, 0, 1280, 720);
        foreach (var ev in _tracker.DrainReleaseEvents()) Inject(ev, bounds);
    }

    [StructLayout(LayoutKind.Sequential)] private struct CGPoint { public double X, Y; }
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint mouseType, CGPoint mouseCursorPosition, uint mouseButton);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort virtualKey, bool keyDown);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern void CGEventKeyboardSetUnicodeString(IntPtr evt, nuint stringLength, [In] char[] unicodeString);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern IntPtr CGEventCreateScrollWheelEvent(IntPtr source, uint units, uint wheelCount, int wheel1);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] private static extern void CGEventPost(uint tap, IntPtr evt);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")] private static extern void CFRelease(IntPtr cf);
}
