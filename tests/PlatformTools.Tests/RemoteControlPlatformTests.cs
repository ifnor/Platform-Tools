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

    [Fact]
    public void DeviceIdentity_PersistsAcrossRestarts_ViaSecretStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PlatformTools.App.Services.SecretStore(dir);
            using var first = DeviceIdentity.LoadOrCreate(store);
            using var second = DeviceIdentity.LoadOrCreate(store);
            Assert.Equal(first.DeviceId, second.DeviceId);
            Assert.Equal(first.PublicKeySpkiBase64, second.PublicKeySpkiBase64);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void RemoteFrameEncoder_EncodesJpeg_AndMapsBitrateToQuality()
    {
        Assert.Equal(35, PlatformTools.App.Services.RemoteFrameEncoder.QualityForBitrate(500));
        Assert.Equal(85, PlatformTools.App.Services.RemoteFrameEncoder.QualityForBitrate(16000));
        var frame = new RemoteScreenFrame(4, 4, new byte[4 * 4 * 4], DateTimeOffset.UtcNow);
        var (encoding, payload) = PlatformTools.App.Services.RemoteFrameEncoder.Encode(frame, 4000);
        Assert.Equal("jpeg", encoding);
        Assert.True(payload.Length > 10);
        Assert.Equal(0xFF, payload[0]);
        Assert.Equal(0xD8, payload[1]);
    }

    [Fact]
    public void RemoteViewerWindow_MapsCommonKeysToWin32VirtualKeys()
    {
        Assert.True(PlatformTools.App.Views.RemoteViewerWindow.TryMapKeyToVirtualKey(Avalonia.Input.Key.A, out var vkA));
        Assert.Equal(0x41, vkA);
        Assert.True(PlatformTools.App.Views.RemoteViewerWindow.TryMapKeyToVirtualKey(Avalonia.Input.Key.Enter, out var vkEnter));
        Assert.Equal(0x0D, vkEnter);
        Assert.True(PlatformTools.App.Views.RemoteViewerWindow.TryMapKeyToVirtualKey(Avalonia.Input.Key.LeftCtrl, out var vkCtrl));
        Assert.Equal(0x11, vkCtrl);
    }

    [Fact]
    public async Task SingleInstanceIpc_ForwardsPtlinkPathToRunningInstance()
    {
        var scope = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
        var received = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new PlatformTools.App.Services.SingleInstanceIpc(scope);
        server.StartListening(msg => received.TrySetResult(msg));
        await Task.Delay(50);

        using var client = new PlatformTools.App.Services.SingleInstanceIpc(scope);
        Assert.True(client.TryForwardToExisting(@"C:\demo\test.ptlink"));
        Assert.Equal(@"C:\demo\test.ptlink", await received.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }
}
