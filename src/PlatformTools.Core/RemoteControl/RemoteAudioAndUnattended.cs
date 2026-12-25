using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PlatformTools.Core.RemoteControl;

/// <summary>
/// Probes hardware-accelerated desktop capture capabilities across Windows (DXGI Desktop Duplication),
/// Linux (Wayland XDG Desktop Portal + PipeWire), and macOS (ScreenCaptureKit vs CoreGraphics).
/// </summary>
public static class HardwareCaptureProbe
{
    public sealed record CapabilityReport(
        CaptureBackendKind PreferredBackend,
        bool HardwareAcceleratedAvailable,
        string Detail);

    public static CapabilityReport ProbeCurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            var hasDxgi = NativeLibrary.TryLoad("dxgi.dll", out var hDxgi);
            if (hasDxgi) NativeLibrary.Free(hDxgi);
            var hasD3d11 = NativeLibrary.TryLoad("d3d11.dll", out var hD3d);
            if (hasD3d11) NativeLibrary.Free(hD3d);
            return hasDxgi && hasD3d11
                ? new CapabilityReport(CaptureBackendKind.WindowsDxgiDesktopDuplication, true, "DXGI 1.2 + D3D11 Desktop Duplication available (automatic GDI fallback in Session 0/RDP).")
                : new CapabilityReport(CaptureBackendKind.WindowsGdiStretchBlt, false, "DXGI unavailable; using GDI StretchBlt capture.");
        }
        if (OperatingSystem.IsLinux())
        {
            var env = LinuxDesktopSessionDetector.Detect();
            if (env.Backend == "wayland")
                return new CapabilityReport(
                    CaptureBackendKind.LinuxWaylandPortal,
                    env.Available,
                    "Wayland XDG Desktop Portal (org.freedesktop.portal.ScreenCast + RemoteDesktop over PipeWire).");
            return new CapabilityReport(CaptureBackendKind.LinuxX11, env.Available, "Linux X11 XGetImage + XTest capture/input.");
        }
        if (OperatingSystem.IsMacOS())
        {
            var hasSck = OperatingSystem.IsMacOSVersionAtLeast(12, 3);
            return new CapabilityReport(
                CaptureBackendKind.MacOsCoreGraphics,
                hasSck,
                hasSck
                    ? "macOS ScreenCaptureKit (12.3+) supported; CoreGraphics CGDisplayCreateImage fallback active."
                    : "macOS CoreGraphics CGDisplayCreateImage capture active.");
        }
        return new CapabilityReport(CaptureBackendKind.WindowsGdiStretchBlt, false, "Unsupported OS.");
    }
}

/// <summary>
/// Host-side Unattended Access policy: salted SHA-256 fixed passcode verification + trusted DeviceId whitelist.
/// The signaling server never sees plaintext passcodes and never auto-authorizes sessions.
/// </summary>
public sealed class UnattendedAccessPolicy
{
    public bool Enabled { get; set; }
    public string PasscodeSalt { get; set; } = "";
    public string PasscodeHash { get; set; } = "";
    public HashSet<string> TrustedDeviceIds { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void SetPasscode(string passcode)
    {
        if (string.IsNullOrWhiteSpace(passcode))
        {
            PasscodeSalt = "";
            PasscodeHash = "";
            return;
        }
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        PasscodeSalt = salt;
        PasscodeHash = ComputeHash(passcode.Trim(), salt);
    }

    public bool VerifyPasscode(string? candidatePasscode)
    {
        if (string.IsNullOrWhiteSpace(candidatePasscode) || string.IsNullOrEmpty(PasscodeSalt) || string.IsNullOrEmpty(PasscodeHash))
            return false;
        var expected = Encoding.UTF8.GetBytes(PasscodeHash);
        var actual = Encoding.UTF8.GetBytes(ComputeHash(candidatePasscode.Trim(), PasscodeSalt));
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public bool ShouldAutoAccept(string? peerDeviceId, string? incomingPasscode)
    {
        if (!Enabled) return false;
        if (!string.IsNullOrWhiteSpace(peerDeviceId) && TrustedDeviceIds.Contains(peerDeviceId.Trim()))
            return true;
        return VerifyPasscode(incomingPasscode);
    }

    public static string ComputeHash(string passcode, string salt) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"pt-unattended:{salt}:{passcode}"))).ToLowerInvariant();
}

/// <summary>
/// Optional system audio forwarding frame and WASAPI Loopback availability probe.
/// </summary>
public sealed record RemoteAudioFrame(byte[] Pcm16Data, int SampleRate, int Channels);

public static class RemoteAudioBridge
{
    public static bool IsWasapiLoopbackAvailable()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var loaded = NativeLibrary.TryLoad("mmdevapi.dll", out var handle);
        if (loaded) NativeLibrary.Free(handle);
        return loaded;
    }

    public static byte[] DownmixStereoFloatToPcm16Mono(ReadOnlySpan<float> stereoSamples)
    {
        var frames = stereoSamples.Length / 2;
        var pcm = new byte[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var avg = Math.Clamp((stereoSamples[i * 2] + stereoSamples[i * 2 + 1]) * 0.5f, -1f, 1f);
            var sample = (short)Math.Round(avg * short.MaxValue);
            pcm[i * 2] = (byte)(sample & 0xFF);
            pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }
        return pcm;
    }
}
