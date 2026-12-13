using PlatformTools.Core.RemoteControl;

namespace PlatformTools.Tests;

public sealed class RemoteControlPlatformTests
{
    [Fact]
    public void CoordinateMapper_MapsNormalizedCoordinatesAcrossDpiAndOffsetMonitors()
    {
        var secondary = new MonitorBounds(1, Left: 1920, Top: -200, Width: 2560, Height: 1440, DpiScale: 1.5);
        Assert.Equal((1920, -200), CoordinateMapper.MapNormalizedToMonitor(0.0, 0.0, secondary));
        Assert.Equal((1920 + 2559, -200 + 1439), CoordinateMapper.MapNormalizedToMonitor(1.0, 1.0, secondary));
        Assert.Equal((1920, -200), CoordinateMapper.MapNormalizedToMonitor(-0.5, -0.2, secondary));
    }

    [Fact]
    public void WindowsInputBridge_ReleasesAllPressedKeysAndButtonsOnDisconnect()
    {
        var emitted = new List<RemoteInputEvent>();
        var bridge = new WindowsDesktopInputBridge((ev, _) => emitted.Add(ev));
        var monitor = new MonitorBounds(0, 0, 0, 1920, 1080);

        bridge.Inject(new RemoteInputEvent(RemoteInputKind.KeyDown, ButtonOrKeyCode: 0x11 /* VK_CONTROL */), monitor);
        bridge.Inject(new RemoteInputEvent(RemoteInputKind.MouseDown, 0.5, 0.5, ButtonOrKeyCode: 1), monitor);
        bridge.ReleaseAllPressed();

        Assert.Contains(emitted, e => e.Kind == RemoteInputKind.KeyUp && e.ButtonOrKeyCode == 0x11);
        Assert.Contains(emitted, e => e.Kind == RemoteInputKind.MouseUp && e.ButtonOrKeyCode == 1);
    }

    [Fact]
    public void LinuxDesktopSessionDetector_DistinguishesX11WaylandAndHeadless()
    {
        var x11 = LinuxDesktopSessionDetector.Detect(k => k == "DISPLAY" ? ":0" : null);
        Assert.True(x11.Available);
        Assert.Equal("x11", x11.Backend);
        Assert.False(x11.RequiresPortalGrant);

        var waylandWithPortal = LinuxDesktopSessionDetector.Detect(
            k => k == "XDG_SESSION_TYPE" ? "wayland" : null,
            p => p == "/usr/libexec/xdg-desktop-portal");
        Assert.True(waylandWithPortal.Available);
        Assert.Equal("wayland", waylandWithPortal.Backend);
        Assert.True(waylandWithPortal.RequiresPortalGrant);

        var headless = LinuxDesktopSessionDetector.Detect(_ => null);
        Assert.False(headless.Available);
        Assert.Equal("none", headless.Backend);
    }

    [Fact]
    public async Task RemoteSignalingHost_StartsAndStopsLocally_AndConvertsHttpsToWss()
    {
        Assert.Equal("wss://demo-host.trycloudflare.com/ws", RemoteSignalingHost.ToWssUrl("https://demo-host.trycloudflare.com"));

        await using var host = new RemoteSignalingHost();
        var url = await host.StartAsync(new SignalingHostOptions(SignalingExposureMode.LocalOnly));
        Assert.True(host.IsRunning);
        Assert.StartsWith("ws://127.0.0.1:", url);
        Assert.EndsWith("/ws", url);

        await host.StopAsync();
        Assert.False(host.IsRunning);
        Assert.Empty(host.PublicWebSocketUrl);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            host.StartAsync(new SignalingHostOptions(SignalingExposureMode.CloudflareNamed, 0, "", "")));
    }
}
