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
        Assert.Equal(62, PlatformTools.App.Services.RemoteFrameEncoder.QualityForBitrate(500));
        Assert.Equal(92, PlatformTools.App.Services.RemoteFrameEncoder.QualityForBitrate(16000));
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

    [Fact]
    public void RemoteSessionCipher_PerformsSignedEcdh_AndAuthenticatesAesGcm()
    {
        using var hostId = new DeviceIdentity();
        using var ctrlId = new DeviceIdentity();
        using var hostCipher = new RemoteSessionCipher();
        using var ctrlCipher = new RemoteSessionCipher();
        const string sid = "session-e2ee-test";

        var hostSig = hostCipher.SignEphemeralKey(hostId, sid);
        var ctrlSig = ctrlCipher.SignEphemeralKey(ctrlId, sid);
        Assert.True(RemoteSessionCipher.VerifyPeerEphemeralKey(hostId.PublicKeySpkiBase64, sid, hostCipher.EphemeralPublicKeyBase64, hostSig));
        Assert.False(RemoteSessionCipher.VerifyPeerEphemeralKey(ctrlId.PublicKeySpkiBase64, sid, hostCipher.EphemeralPublicKeyBase64, hostSig));

        hostCipher.DeriveSharedKey(ctrlCipher.EphemeralPublicKeyBase64, sid);
        ctrlCipher.DeriveSharedKey(hostCipher.EphemeralPublicKeyBase64, sid);
        Assert.True(hostCipher.IsReady);
        Assert.True(ctrlCipher.IsReady);

        var plaintext = "hello-remote-desktop-你好"u8.ToArray();
        var aad = "frame:1"u8.ToArray();
        var encrypted = hostCipher.Encrypt(plaintext, aad);
        Assert.Equal(plaintext, ctrlCipher.Decrypt(encrypted, aad));

        encrypted[^1] ^= 0xFF;
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => ctrlCipher.Decrypt(encrypted, aad));
    }

    [Fact]
    public void RemoteBinaryFrame_And_FrameChangeDetector_RoundtripAndSkipStaticFrames()
    {
        var payload = new byte[] { 0xFF, 0xD8, 0x01, 0x02, 0x03 };
        var packet = RemoteBinaryFrame.Pack("sess42", 1280, 720, RemoteBinaryFrame.FlagJpeg | RemoteBinaryFrame.FlagEncrypted, 99, payload);

        Assert.True(RemoteBinaryFrame.TryExtractSessionId(packet, out var extractedSid));
        Assert.Equal("sess42", extractedSid);
        Assert.True(RemoteBinaryFrame.TryUnpack(packet, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(1280, parsed!.Width);
        Assert.Equal(720, parsed.Height);
        Assert.Equal(99u, parsed.Sequence);
        Assert.True(parsed.IsJpeg);
        Assert.True(parsed.IsEncrypted);
        Assert.Equal(payload, parsed.Payload);

        var detector = new FrameChangeDetector();
        var frameA = new byte[4096];
        Assert.True(detector.ShouldSend(frameA, TimeSpan.FromSeconds(5)));
        Assert.False(detector.ShouldSend(frameA, TimeSpan.FromSeconds(5)));
        frameA[256] = 0xAB;
        Assert.True(detector.ShouldSend(frameA, TimeSpan.FromSeconds(5)));
        Assert.True(detector.ShouldSend(frameA, TimeSpan.Zero));
    }

    [Fact]
    public async Task LanDirectTransport_AuthenticatesAndDeliversBinaryFramesOverLoopback()
    {
        await using var host = new LanDirectTransport();
        await using var controller = new LanDirectTransport();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.FrameReceived += (_, data) => received.TrySetResult(data);

        var candidates = host.StartHostListener("sess-lan", "fp-123456");
        Assert.Contains(candidates, c => c.StartsWith("127.0.0.1:", StringComparison.Ordinal));

        var connected = await controller.TryConnectControllerAsync([$"127.0.0.1:{host.BoundPort}"], "sess-lan", "fp-123456", timeoutMs: 1000);
        Assert.True(connected);
        Assert.True(controller.IsConnected);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (!host.IsConnected && DateTimeOffset.UtcNow < deadline) await Task.Delay(20);
        Assert.True(host.IsConnected);

        var sample = RemoteBinaryFrame.Pack("sess-lan", 640, 360, RemoteBinaryFrame.FlagJpeg, 7, [1, 2, 3, 4]);
        await host.SendFrameAsync(sample);
        Assert.Equal(sample, await received.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task RemoteControlClient_EndToEnd_E2eeBinaryFrames_ModeSync_Monitors_Clipboard_AndUnicodeInput()
    {
        var dirA = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
        var dirB = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var server = new RemoteSignalingServer();
            await server.StartAsync(System.Net.IPAddress.Loopback, 0);
            var wsUrl = server.WebSocketUri.ToString();

            await using var host = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(dirA));
            await using var ctrl = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(dirB));

            var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var incomingTcs = new TaskCompletionSource<IncomingPairingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostE2eeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ctrlE2eeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var frameTcs = new TaskCompletionSource<EncodedRemoteFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ackTelemetryTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var modeSyncTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var monitorListTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var monitorSelTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clipTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inputTcs = new TaskCompletionSource<RemoteInputEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

            host.PairingCodeCreated += (_, c) => codeTcs.TrySetResult(c);
            host.IncomingPairingRequested += (_, req) => incomingTcs.TrySetResult(req);
            host.E2eeReady += (_, _) => hostE2eeTcs.TrySetResult(true);
            host.TelemetryUpdated += (_, t) => { if (t.RttMs > 0) ackTelemetryTcs.TrySetResult(t.RttMs); };
            host.MonitorSelectedByPeer += (_, idx) => monitorSelTcs.TrySetResult(idx);
            host.InputReceived += (_, ev) => inputTcs.TrySetResult(ev);

            ctrl.E2eeReady += (_, _) => ctrlE2eeTcs.TrySetResult(true);
            ctrl.FrameReceived += (_, f) => frameTcs.TrySetResult(f);
            ctrl.HostModeSynced += (_, allow) => modeSyncTcs.TrySetResult(allow);
            ctrl.MonitorListReceived += (_, count) => monitorListTcs.TrySetResult(count);
            ctrl.ClipboardReceived += (_, txt) => clipTcs.TrySetResult(txt);

            await host.CreatePairingCodeAsync(wsUrl);
            var code = await codeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await ctrl.RequestPairingAsync(wsUrl, code, new RemoteSessionPermissions(AllowControl: true));
            var req = await incomingTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

            await host.AcceptPairingAsync(req.SessionId, req.SessionFingerprint, new RemoteSessionPermissions(AllowControl: true));
            Assert.True(await hostE2eeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(await ctrlE2eeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(await modeSyncTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            var jpegBytes = new byte[] { 0xFF, 0xD8, 0xDE, 0xAD, 0xBE, 0xEF };
            await host.SendEncodedFrameAsync(800, 600, "jpeg", jpegBytes);
            var receivedFrame = await frameTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("jpeg", receivedFrame.Encoding);
            Assert.Equal(jpegBytes, receivedFrame.Payload);
            Assert.True(await ackTelemetryTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)) >= 1);

            await host.SendMonitorListAsync(2);
            Assert.Equal(2, await monitorListTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await ctrl.SendSelectMonitorAsync(1);
            Assert.Equal(1, await monitorSelTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            await host.SendClipboardAsync("剪贴板同步测试-E2EE");
            Assert.Equal("剪贴板同步测试-E2EE", await clipTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            await ctrl.SendInputAsync(new RemoteInputEvent(RemoteInputKind.TextInput, Text: "你好世界"));
            var receivedInput = await inputTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(RemoteInputKind.TextInput, receivedInput.Kind);
            Assert.Equal("你好世界", receivedInput.Text);
        }
        finally
        {
            if (Directory.Exists(dirA)) Directory.Delete(dirA, true);
            if (Directory.Exists(dirB)) Directory.Delete(dirB, true);
        }
    }

    [Fact]
    public void DesktopPlatformFactory_And_AdaptiveEncoder_WorkOnCurrentOs()
    {
        var info = DesktopPlatformFactory.InspectCurrentPlatform();
        if (!OperatingSystem.IsLinux()) Assert.True(info.Supported);
        Assert.False(string.IsNullOrWhiteSpace(info.PermissionGuidance));
        var capture = DesktopPlatformFactory.CreateCapture();
        Assert.NotEmpty(capture.GetMonitors());
        Assert.NotNull(DesktopPlatformFactory.CreateInputInjector());
        Assert.Equal(45, PlatformTools.App.Services.RemoteFrameEncoder.QualityForBitrate(500, -20));
    }

    [Fact]
    public async Task LanDirectTransport_SupportsIpv6DualStack_AndClassifiesGlobalUnicast()
    {
        Assert.True(LanDirectTransport.IsGlobalUnicastIpv6(System.Net.IPAddress.Parse("240e:390:1::1")));
        Assert.True(LanDirectTransport.IsGlobalUnicastIpv6(System.Net.IPAddress.Parse("2606:4700:4700::1111")));
        Assert.False(LanDirectTransport.IsGlobalUnicastIpv6(System.Net.IPAddress.Parse("fe80::1")));
        Assert.False(LanDirectTransport.IsGlobalUnicastIpv6(System.Net.IPAddress.Parse("fc00::1")));
        Assert.False(LanDirectTransport.IsGlobalUnicastIpv6(System.Net.IPAddress.IPv6Loopback));
        Assert.False(LanDirectTransport.IsGlobalUnicastIpv6(System.Net.IPAddress.Parse("192.168.1.1")));

        await using var host = new LanDirectTransport();
        await using var ctrl = new LanDirectTransport();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        ctrl.FrameReceived += (_, b) => received.TrySetResult(b);

        var candidates = host.StartHostListener("sess-v6", "fp-v6");
        Assert.Contains(candidates, c => c.StartsWith("[::1]:", StringComparison.Ordinal));

        var ok = await ctrl.TryConnectControllerAsync([$"[::1]:{host.BoundPort}"], "sess-v6", "fp-v6", timeoutMs: 1000);
        Assert.True(ok);
        Assert.True(ctrl.IsIpv6Connection);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (!host.IsConnected && DateTimeOffset.UtcNow < deadline) await Task.Delay(20);
        Assert.True(host.IsConnected);

        var payload = RemoteBinaryFrame.Pack("sess-v6", 320, 240, RemoteBinaryFrame.FlagJpeg, 1, [9, 8, 7]);
        await host.SendFrameAsync(payload);
        Assert.Equal(payload, await received.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task StunClient_EncodesDecodesXorMappedAddress_AndDiscoversFromMockServer()
    {
        var txId = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var expectedV4 = new System.Net.IPEndPoint(System.Net.IPAddress.Parse("203.0.113.42"), 54321);
        var respV4 = StunClient.BuildBindingResponse(txId, expectedV4);
        Assert.True(StunClient.TryParseBindingResponse(respV4, txId, out var parsedV4));
        Assert.Equal(expectedV4, parsedV4);

        var expectedV6 = new System.Net.IPEndPoint(System.Net.IPAddress.Parse("240e:390::cafe"), 45678);
        var respV6 = StunClient.BuildBindingResponse(txId, expectedV6);
        Assert.True(StunClient.TryParseBindingResponse(respV6, txId, out var parsedV6));
        Assert.Equal(expectedV6, parsedV6);

        // Live loopback mock STUN server test
        using var mockServer = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var serverPort = ((System.Net.IPEndPoint)mockServer.Client.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var serverTask = Task.Run(async () =>
        {
            var req = await mockServer.ReceiveAsync(cts.Token);
            var reqTxId = req.Buffer.AsSpan(8, 12).ToArray();
            var reply = StunClient.BuildBindingResponse(reqTxId, req.RemoteEndPoint);
            await mockServer.SendAsync(reply, req.RemoteEndPoint, cts.Token);
        }, cts.Token);

        using var clientUdp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var clientPort = ((System.Net.IPEndPoint)clientUdp.Client.LocalEndPoint!).Port;
        var discovered = await StunClient.DiscoverPublicEndpointAsync(clientUdp, [$"127.0.0.1:{serverPort}"], timeoutMs: 1500, cts.Token);
        await serverTask;
        Assert.NotNull(discovered);
        Assert.Equal(clientPort, discovered!.Port);
    }

    [Fact]
    public async Task UdpHolePunchTransport_SimultaneousPunch_AndMultiChunkFrameReassembly()
    {
        // Spin up a fast loopback mock STUN server
        using var mockStun = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var stunPort = ((System.Net.IPEndPoint)mockStun.Client.LocalEndPoint!).Port;
        using var stunCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _ = Task.Run(async () =>
        {
            try
            {
                while (!stunCts.IsCancellationRequested)
                {
                    var req = await mockStun.ReceiveAsync(stunCts.Token);
                    var reply = StunClient.BuildBindingResponse(req.Buffer.AsSpan(8, 12), req.RemoteEndPoint);
                    await mockStun.SendAsync(reply, req.RemoteEndPoint, stunCts.Token);
                }
            }
            catch { }
        }, stunCts.Token);

        await using var peerA = new UdpHolePunchTransport();
        await using var peerB = new UdpHolePunchTransport();
        var connectedA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectedB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedFrame = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        peerA.Connected += (_, _) => connectedA.TrySetResult(true);
        peerB.Connected += (_, _) => connectedB.TrySetResult(true);
        peerB.FrameReceived += (_, frame) => receivedFrame.TrySetResult(frame);

        var candsA = await peerA.StartAndGatherCandidatesAsync("sess-udp", "fp-udp", [$"127.0.0.1:{stunPort}"], stunTimeoutMs: 1000);
        var candsB = await peerB.StartAndGatherCandidatesAsync("sess-udp", "fp-udp", [$"127.0.0.1:{stunPort}"], stunTimeoutMs: 1000);
        Assert.NotNull(peerA.PublicEndPoint);
        Assert.NotNull(peerB.PublicEndPoint);

        peerA.StartPunching(candsB, durationMs: 3000);
        peerB.StartPunching(candsA, durationMs: 3000);

        Assert.True(await connectedA.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await connectedB.Task.WaitAsync(TimeSpan.FromSeconds(3)));

        // Send a 12 KiB frame that requires >10 UDP chunks to verify MTU fragmentation + reassembly
        var bigPayload = new byte[12 * 1024];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bigPayload);
        await peerA.SendFrameAsync(bigPayload);

        var reassembled = await receivedFrame.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(bigPayload, reassembled);
    }

    [Fact]
    public async Task RemoteControlClient_SessionResume_And_E2eeFileTransfer_WorkEndToEnd()
    {
        var root = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
        var dirA = Path.Combine(root, "a");
        var dirB = Path.Combine(root, "b");
        var recvDir = Path.Combine(root, "recv");
        Directory.CreateDirectory(root);
        var srcFile = Path.Combine(root, "sample-transfer.bin");
        var fileBytes = new byte[70 * 1024]; // Multi-chunk (> 2 x 32 KiB)
        System.Security.Cryptography.RandomNumberGenerator.Fill(fileBytes);
        await File.WriteAllBytesAsync(srcFile, fileBytes);

        try
        {
            await using var server = new RemoteSignalingServer();
            await server.StartAsync(System.Net.IPAddress.Loopback, 0);
            var wsUrl = server.WebSocketUri.ToString();

            await using var host = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(dirA)) { FileReceiveDirectory = recvDir };
            await using var ctrl = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(dirB)) { FileReceiveDirectory = recvDir };

            var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var incomingTcs = new TaskCompletionSource<IncomingPairingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostE2eeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ctrlE2eeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fileReceivedTcs = new TaskCompletionSource<(string FileName, string SavedPath)>(TaskCreationOptions.RunContinuationsAsynchronously);

            host.PairingCodeCreated += (_, c) => codeTcs.TrySetResult(c);
            host.IncomingPairingRequested += (_, req) => incomingTcs.TrySetResult(req);
            host.E2eeReady += (_, _) => hostE2eeTcs.TrySetResult(true);
            host.FileReceived += (_, info) => fileReceivedTcs.TrySetResult(info);
            ctrl.E2eeReady += (_, _) => ctrlE2eeTcs.TrySetResult(true);
            ctrl.SessionResumed += (_, sid) => resumedTcs.TrySetResult(sid);

            await host.CreatePairingCodeAsync(wsUrl);
            var code = await codeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await ctrl.RequestPairingAsync(wsUrl, code, new RemoteSessionPermissions(AllowControl: true));
            var req = await incomingTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await host.AcceptPairingAsync(req.SessionId, req.SessionFingerprint, new RemoteSessionPermissions(AllowControl: true));

            Assert.True(await hostE2eeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(await ctrlE2eeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            // Verify session_resume succeeds with the issued token
            Assert.False(string.IsNullOrEmpty(ctrl.ResumeToken));
            await ctrl.ResumeSessionAsync();
            Assert.Equal(req.SessionId, await resumedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            // Verify multi-chunk E2EE file transfer
            await ctrl.SendFileAsync(srcFile);
            var (name, savedPath) = await fileReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("sample-transfer.bin", name);
            Assert.Equal(fileBytes, await File.ReadAllBytesAsync(savedPath));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void DirtyRegionDetector_And_CrossPlatformKeyMappers_Work()
    {
        var detector = new DirtyRegionDetector();
        var frame = new byte[64 * 64 * 4];
        Assert.Equal(64, detector.CountDirtyTiles(frame, 64, 64));
        Assert.Equal(0, detector.CountDirtyTiles(frame, 64, 64));
        frame[0] = 0xFF; // Modify single tile (0,0)
        Assert.Equal(1, detector.CountDirtyTiles(frame, 64, 64));

        Assert.True(LinuxInputInjector.MapWin32VkToX11KeySym(0x41, out var xSymA));
        Assert.Equal(0x61UL, xSymA);
        Assert.True(LinuxInputInjector.MapWin32VkToX11KeySym(0x0D, out var xSymEnter));
        Assert.Equal(0xFF0DUL, xSymEnter);

        Assert.True(MacOsInputInjector.MapWin32VkToMacKeyCode(0x41, out var macA));
        Assert.Equal((ushort)0, macA);
        Assert.True(MacOsInputInjector.MapWin32VkToMacKeyCode(0x0D, out var macEnter));
        Assert.Equal((ushort)36, macEnter);
    }

    [Fact]
    public void HardwareCaptureProbe_UnattendedPolicy_AudioDownmix_And_PtlinkExpiry_Work()
    {
        var cap = HardwareCaptureProbe.ProbeCurrentPlatform();
        Assert.False(string.IsNullOrWhiteSpace(cap.Detail));

        var policy = new UnattendedAccessPolicy { Enabled = false };
        policy.SetPasscode("my-secret-pass");
        Assert.False(policy.ShouldAutoAccept("dev1", "my-secret-pass")); // Disabled

        policy.Enabled = true;
        Assert.True(policy.ShouldAutoAccept("dev1", "my-secret-pass"));
        Assert.False(policy.ShouldAutoAccept("dev1", "wrong-pass"));
        policy.TrustedDeviceIds.Add("trusted-dev");
        Assert.True(policy.ShouldAutoAccept("trusted-dev", null));

        var pcm = RemoteAudioBridge.DownmixStereoFloatToPcm16Mono([1.0f, 1.0f, -1.0f, -1.0f, 0.0f, 0.0f]);
        Assert.Equal(6, pcm.Length);

        var validProfile = PlatformTools.App.Models.ShareProfile.CreateRemote("PC", "wss://a.example.com/ws", "ABCD1234") with
        {
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
        };
        var validBin = validProfile.ToBinaryPtlink("pwd123");
        var parsedValid = PlatformTools.App.Models.ShareProfile.ParseBytes(validBin, "pwd123");
        Assert.Equal("PC", parsedValid.Name);

        var expiredProfile = validProfile with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5) };
        var expiredBin = expiredProfile.ToBinaryPtlink("pwd123");
        Assert.Throws<FormatException>(() => PlatformTools.App.Models.ShareProfile.ParseBytes(expiredBin, "pwd123"));
    }

    [Fact]
    public async Task RemoteControlClient_E2eeAudioFrame_And_UnattendedPasscodeForwarding_Work()
    {
        var root = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var server = new RemoteSignalingServer();
            await server.StartAsync(System.Net.IPAddress.Loopback, 0);
            var wsUrl = server.WebSocketUri.ToString();

            await using var host = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(Path.Combine(root, "a")));
            await using var ctrl = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(Path.Combine(root, "b")));

            var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var incomingTcs = new TaskCompletionSource<IncomingPairingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var audioTcs = new TaskCompletionSource<RemoteAudioFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostE2ee = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ctrlE2ee = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            host.PairingCodeCreated += (_, c) => codeTcs.TrySetResult(c);
            host.IncomingPairingRequested += (_, req) => incomingTcs.TrySetResult(req);
            host.E2eeReady += (_, _) => hostE2ee.TrySetResult(true);
            ctrl.E2eeReady += (_, _) => ctrlE2ee.TrySetResult(true);
            ctrl.AudioFrameReceived += (_, f) => audioTcs.TrySetResult(f);

            await host.CreatePairingCodeAsync(wsUrl);
            var code = await codeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await ctrl.RequestPairingAsync(wsUrl, code, new RemoteSessionPermissions(), unattendedPasscode: "unattended-42");

            var req = await incomingTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("unattended-42", req.UnattendedPasscode);

            await host.AcceptPairingAsync(req.SessionId, req.SessionFingerprint, new RemoteSessionPermissions());
            Assert.True(await hostE2ee.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(await ctrlE2ee.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            var samplePcm = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            await host.SendAudioFrameAsync(samplePcm, 24000, 1);
            var received = await audioTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(samplePcm, received.Pcm16Data);
            Assert.Equal(24000, received.SampleRate);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RemoteSignaling_NotifiesPeerOnAbruptDisconnect_AndSupportsPermanentPairingCode()
    {
        var root = Path.Combine(Path.GetTempPath(), "PlatformTools.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var server = new RemoteSignalingServer();
            await server.StartAsync(System.Net.IPAddress.Loopback, 0);
            var wsUrl = server.WebSocketUri.ToString();

            await using var host = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(Path.Combine(root, "h")));
            var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstIncoming = new TaskCompletionSource<IncomingPairingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hostEnded = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.PairingCodeCreated += (_, c) => codeTcs.TrySetResult(c);
            host.IncomingPairingRequested += (_, req) => firstIncoming.TrySetResult(req);
            host.SessionEnded += (_, reason) => hostEnded.TrySetResult(reason);

            await host.CreatePairingCodeAsync(wsUrl, permanent: true, preferredCode: "PERM9988");
            Assert.Equal("PERM9988", await codeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            // Controller 1 pairs and then abruptly disconnects
            var ctrl1 = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(Path.Combine(root, "c1")));
            var ctrl1Auth = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ctrl1.SessionAuthorized += (_, _) => ctrl1Auth.TrySetResult(true);
            await ctrl1.RequestPairingAsync(wsUrl, "PERM9988", new RemoteSessionPermissions());
            var req1 = await firstIncoming.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await host.AcceptPairingAsync(req1.SessionId, req1.SessionFingerprint, new RemoteSessionPermissions());
            Assert.True(await ctrl1Auth.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            await ctrl1.DisposeAsync();
            var reason = await hostEnded.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(string.IsNullOrWhiteSpace(reason));

            // Host re-registers permanent code; Controller 2 can reuse the exact same permanent code
            var secondIncoming = new TaskCompletionSource<IncomingPairingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.IncomingPairingRequested += (_, req) => secondIncoming.TrySetResult(req);
            await host.CreatePairingCodeAsync(wsUrl, permanent: true, preferredCode: "PERM9988");

            await using var ctrl2 = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(Path.Combine(root, "c2")));
            await ctrl2.RequestPairingAsync(wsUrl, "PERM9988", new RemoteSessionPermissions());
            var req2 = await secondIncoming.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotEqual(req1.SessionId, req2.SessionId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void RemoteBinaryFrame_PackAckAndInput_RoundTripsCorrectly()
    {
        var ackBytes = RemoteBinaryFrame.PackAck(42);
        Assert.Equal(8, ackBytes.Length);
        Assert.True(RemoteBinaryFrame.TryUnpackAck(ackBytes, out var seq));
        Assert.Equal(42u, seq);
        Assert.False(RemoteBinaryFrame.TryUnpackInput(ackBytes, out _));

        const string sampleJson = """{"Kind":0,"X":0.5,"Y":0.25}""";
        var inputBytes = RemoteBinaryFrame.PackInput(sampleJson);
        Assert.True(RemoteBinaryFrame.TryUnpackInput(inputBytes, out var unpackedJson));
        Assert.Equal(sampleJson, unpackedJson);
        Assert.False(RemoteBinaryFrame.TryUnpackAck(inputBytes, out _));
    }

    [Fact]
    public async Task DirectP2p_EndToEnd_DeliversFrameAckAndInputOverLanDirect()
    {
        var root = Path.Combine(Path.GetTempPath(), "pt-direct-input-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var server = new RemoteSignalingServer();
            await server.StartAsync(System.Net.IPAddress.Loopback, 0);
            var wsUrl = server.WebSocketUri.ToString();

            await using var host = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(Path.Combine(root, "h")));
            await using var ctrl = new RemoteControlClient(new PlatformTools.App.Services.SecretStore(Path.Combine(root, "c")));

            var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var incomingTcs = new TaskCompletionSource<IncomingPairingRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ctrlAuthTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var directTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inputTcs = new TaskCompletionSource<RemoteInputEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ackRttTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            host.PairingCodeCreated += (_, c) => codeTcs.TrySetResult(c);
            host.IncomingPairingRequested += (_, req) => incomingTcs.TrySetResult(req);
            host.InputReceived += (_, ev) => inputTcs.TrySetResult(ev);
            host.TelemetryUpdated += (_, t) => { if (t.RttMs > 0) ackRttTcs.TrySetResult(t.RttMs); };
            ctrl.SessionAuthorized += (_, _) => ctrlAuthTcs.TrySetResult(true);
            ctrl.TelemetryUpdated += (_, t) => { if (t.Path == ConnectionPathMode.Direct) directTcs.TrySetResult(true); };

            await host.CreatePairingCodeAsync(wsUrl);
            var code = await codeTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await ctrl.RequestPairingAsync(wsUrl, code, new RemoteSessionPermissions(AllowControl: true));
            var req = await incomingTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await host.AcceptPairingAsync(req.SessionId, req.SessionFingerprint, new RemoteSessionPermissions(AllowControl: true));
            Assert.True(await ctrlAuthTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(await directTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            // Wait briefly for E2EE key exchange to finish
            var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
            while ((!host.IsE2eeReady || !ctrl.IsE2eeReady) && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(20);
            Assert.True(host.IsE2eeReady);
            Assert.True(ctrl.IsE2eeReady);

            // Send a frame over Direct P2P and verify Direct ACK RTT updates
            await host.SendEncodedFrameAsync(640, 360, "jpeg", [0xFF, 0xD8, 1, 2, 3]);
            Assert.True(await ackRttTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)) >= 1);

            // Send mouse click over Direct P2P and verify Host receives it
            await ctrl.SendInputAsync(new RemoteInputEvent(RemoteInputKind.MouseDown, 0.42, 0.73, 1));
            var received = await inputTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(RemoteInputKind.MouseDown, received.Kind);
            Assert.Equal(0.42, received.NormalizedX);
            Assert.Equal(0.73, received.NormalizedY);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
