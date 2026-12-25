using System;
using System.Security.Cryptography;
using System.Text;

namespace PlatformTools.Core.RemoteControl;

/// <summary>
/// Per-session end-to-end encryption using ephemeral ECDH P-256 key agreement + AES-256-GCM.
/// Ephemeral public keys are signed by each peer's DeviceIdentity so a signaling relay cannot MITM the session.
/// </summary>
public sealed class RemoteSessionCipher : IDisposable
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly ECDiffieHellman _ecdh;
    private byte[]? _sessionKey;

    public string EphemeralPublicKeyBase64 { get; }
    public bool IsReady => _sessionKey is not null;

    public RemoteSessionCipher()
    {
        _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        EphemeralPublicKeyBase64 = Convert.ToBase64String(_ecdh.PublicKey.ExportSubjectPublicKeyInfo());
    }

    public string SignEphemeralKey(DeviceIdentity identity, string sessionId) =>
        identity.SignBase64($"ecdh:{sessionId}:{EphemeralPublicKeyBase64}");

    public static bool VerifyPeerEphemeralKey(string peerIdentityPubKeyBase64, string sessionId, string peerEphemeralPubKeyBase64, string signatureBase64) =>
        DeviceIdentity.VerifyBase64(peerIdentityPubKeyBase64, $"ecdh:{sessionId}:{peerEphemeralPubKeyBase64}", signatureBase64);

    public void DeriveSharedKey(string peerEphemeralPublicKeyBase64, string sessionId)
    {
        var peerSpki = Convert.FromBase64String(peerEphemeralPublicKeyBase64);
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerSpki, out _);
        var rawSecret = _ecdh.DeriveRawSecretAgreement(peer.PublicKey);
        try
        {
            var salt = Encoding.UTF8.GetBytes("platform-tools-e2ee:" + sessionId);
            _sessionKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, rawSecret, 32, salt, "media-and-input"u8.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawSecret);
        }
    }

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        if (_sessionKey is null) throw new InvalidOperationException("Session cipher key not derived.");
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipher = new byte[plaintext.Length];
        using var aes = new AesGcm(_sessionKey, TagSize);
        aes.Encrypt(nonce, plaintext, cipher, tag, associatedData);

        var output = new byte[NonceSize + TagSize + cipher.Length];
        nonce.CopyTo(output, 0);
        tag.CopyTo(output, NonceSize);
        cipher.CopyTo(output, NonceSize + TagSize);
        return output;
    }

    public byte[] Decrypt(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> associatedData)
    {
        if (_sessionKey is null) throw new InvalidOperationException("Session cipher key not derived.");
        if (packet.Length < NonceSize + TagSize) throw new CryptographicException("Encrypted packet too short.");
        var nonce = packet[..NonceSize];
        var tag = packet.Slice(NonceSize, TagSize);
        var cipher = packet[(NonceSize + TagSize)..];
        var plaintext = new byte[cipher.Length];
        using var aes = new AesGcm(_sessionKey, TagSize);
        aes.Decrypt(nonce, cipher, tag, plaintext, associatedData);
        return plaintext;
    }

    public void Dispose()
    {
        if (_sessionKey is not null)
        {
            CryptographicOperations.ZeroMemory(_sessionKey);
            _sessionKey = null;
        }
        _ecdh.Dispose();
    }
}
