using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using PlatformTools.App.Services;

namespace PlatformTools.Core.RemoteControl;

public enum ConnectionPathMode { Direct, Relayed, Failed }
public enum RemoteControlMode { ViewOnly, AllowControl }

public sealed record RemoteSessionPermissions(
    bool AllowControl = false,
    bool AllowClipboard = false,
    bool AllowFileTransfer = false,
    bool UnattendedAccess = false,
    int BitrateKbps = 4000,
    int TargetFps = 30);

public sealed record IceServerConfig(
    string[] StunUrls,
    string[] TurnUrls,
    string? TurnSharedSecret = null,
    bool RequireAuthenticatedTurn = true)
{
    public void Validate()
    {
        if (TurnUrls.Length > 0 && RequireAuthenticatedTurn && string.IsNullOrWhiteSpace(TurnSharedSecret))
            throw new ArgumentException("Public/configured TURN relays must not be anonymous; supply a shared secret for short-term credentials.");
    }
}

public sealed record TurnCredentials(string Username, string Credential, DateTimeOffset ExpiresAt);

public static class TurnCredentialGenerator
{
    public static TurnCredentials Create(string sharedSecret, string deviceId, TimeSpan ttl, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(sharedSecret)) throw new ArgumentException("TURN shared secret is required.");
        if (string.IsNullOrWhiteSpace(deviceId)) throw new ArgumentException("Device ID is required.");
        var expiresAt = (now ?? DateTimeOffset.UtcNow).Add(ttl);
        var username = $"{expiresAt.ToUnixTimeSeconds()}:{deviceId}";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(sharedSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(username));
        return new TurnCredentials(username, Convert.ToBase64String(hash), expiresAt);
    }
}

public sealed class DeviceIdentity : IDisposable
{
    private readonly ECDsa _key;
    public string DeviceId { get; }
    public string PublicKeySpkiBase64 { get; }

    public DeviceIdentity() : this(ECDsa.Create(ECCurve.NamedCurves.nistP256)) { }

    private DeviceIdentity(ECDsa key)
    {
        _key = key;
        var spki = _key.ExportSubjectPublicKeyInfo();
        PublicKeySpkiBase64 = Convert.ToBase64String(spki);
        DeviceId = Convert.ToHexString(SHA256.HashData(spki))[..16].ToLowerInvariant();
    }

    internal static DeviceIdentity LoadOrCreate(SecretStore store, string secretName = "remote-device-identity")
    {
        var saved = store.Load(secretName);
        if (!string.IsNullOrWhiteSpace(saved))
        {
            try
            {
                var pkcs8 = Convert.FromBase64String(saved);
                try
                {
                    var key = ECDsa.Create();
                    key.ImportPkcs8PrivateKey(pkcs8, out _);
                    return new DeviceIdentity(key);
                }
                finally { CryptographicOperations.ZeroMemory(pkcs8); }
            }
            catch { /* Regenerate if stored key is unreadable. */ }
        }
        var created = new DeviceIdentity();
        var exported = created._key.ExportPkcs8PrivateKey();
        try { store.Save(secretName, Convert.ToBase64String(exported)); }
        finally { CryptographicOperations.ZeroMemory(exported); }
        return created;
    }

    public string SignBase64(string message) =>
        Convert.ToBase64String(_key.SignData(Encoding.UTF8.GetBytes(message), HashAlgorithmName.SHA256));

    public static bool VerifyBase64(string publicKeySpkiBase64, string message, string signatureBase64)
    {
        try
        {
            var spki = Convert.FromBase64String(publicKeySpkiBase64);
            var sig = Convert.FromBase64String(signatureBase64);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out _);
            return key.VerifyData(Encoding.UTF8.GetBytes(message), sig, HashAlgorithmName.SHA256);
        }
        catch { return false; }
    }

    public static string ComputeSessionFingerprint(string hostPublicKeyBase64, string controllerPublicKeyBase64, string sessionId)
    {
        var input = Encoding.UTF8.GetBytes($"{hostPublicKeyBase64}|{controllerPublicKeyBase64}|{sessionId}");
        return Convert.ToHexString(SHA256.HashData(input))[..24].ToLowerInvariant();
    }

    public void Dispose() => _key.Dispose();
}

public sealed record SignalingMessage
{
    public const int MaxMessageBytes = 64 * 1024;
    public const int MaxMediaMessageBytes = 4 * 1024 * 1024;
    public const int MaxIceCandidatesPerSession = 32;

    public string Type { get; init; } = "";
    public string? DeviceId { get; init; }
    public string? PublicKey { get; init; }
    public string? Signature { get; init; }
    public long Timestamp { get; init; }
    public string? PairingCode { get; init; }
    public string? SessionId { get; init; }
    public string? TargetDeviceId { get; init; }
    public string? PeerPublicKey { get; init; }
    public string? SessionFingerprint { get; init; }
    public string? Sdp { get; init; }
    public string? IceCandidate { get; init; }
    public bool Accepted { get; init; }
    public string? Reason { get; init; }
    public int FrameWidth { get; init; }
    public int FrameHeight { get; init; }
    public string? FrameEncoding { get; init; }
    public string? FramePayloadBase64 { get; init; }
    public string? InputEventJson { get; init; }
    public string? EphemeralPublicKey { get; init; }
    public string? EphemeralSignature { get; init; }
    public uint Sequence { get; init; }
    public string[]? DirectCandidates { get; init; }
    public string[]? UdpCandidates { get; init; }
    public int MonitorIndex { get; init; }
    public int MonitorCount { get; init; }
    public bool AllowControl { get; init; }
    public string? ClipboardText { get; init; }
    public string? ResumeToken { get; init; }
    public string? FileTransferId { get; init; }
    public string? FileName { get; init; }
    public long FileSize { get; init; }
    public int ChunkIndex { get; init; }
    public int TotalChunks { get; init; }
    public string? FileChunkBase64 { get; init; }
    public string? UnattendedPasscode { get; init; }
    public string? AudioPayloadBase64 { get; init; }
    public int AudioSampleRate { get; init; }
    public int AudioChannels { get; init; }
    public bool PermanentPairing { get; init; }
    public bool DirectControlSupported { get; init; }
    public bool DeltaFramesSupported { get; init; }
}
