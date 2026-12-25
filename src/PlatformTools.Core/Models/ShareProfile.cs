using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace PlatformTools.App.Models;

public sealed class ShareProfilePasswordRequiredException()
    : FormatException("此 .ptlink 文件已加密，请输入密码 / This .ptlink file is password-protected.");

public sealed record ShareProfile(int Version, string Name, string Protocol, string Hostname, int SuggestedLocalPort, bool RequiresAccess)
{
    public const int MaxInputLength = 16 * 1024;
    public const int MaxBinaryLength = 32 * 1024;
    private static readonly byte[] BinaryMagic = "PTLK"u8.ToArray();
    private const byte BinaryFormatVersion = 0x02;
    private const byte FlagEncrypted = 0x01;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HashSize = 32;
    private const int Pbkdf2Iterations = 100_000;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientPreset { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PairingCode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpiresAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReadOnly { get; init; }
    [JsonIgnore]
    public bool IsRemoteControl => Protocol == "remote";

    public static ShareProfile CreateRemote(string name, string signalingUrl, string pairingCode)
    {
        var port = Uri.TryCreate(signalingUrl, UriKind.Absolute, out var uri) && uri.Port > 0 ? uri.Port : 9090;
        return new ShareProfile(1, string.IsNullOrWhiteSpace(name) ? "远程桌面" : name.Trim(), "remote", signalingUrl.Trim(), port, false)
        {
            PairingCode = pairingCode.Trim()
        };
    }
    public string ToShareCode() => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public byte[] ToBinaryPtlink(string? password = null)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(this);
        var compressed = Compress(jsonBytes);
        var encrypted = !string.IsNullOrEmpty(password);

        byte[] body;
        var header = new byte[6];
        BinaryMagic.CopyTo(header, 0);
        header[4] = BinaryFormatVersion;
        header[5] = encrypted ? FlagEncrypted : (byte)0x00;

        if (encrypted)
        {
            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var tag = new byte[TagSize];
            var cipher = new byte[compressed.Length];
            var key = DeriveKey(password!, salt);
            try
            {
                using var aes = new AesGcm(key, TagSize);
                aes.Encrypt(nonce, compressed, cipher, tag, header);
            }
            finally { CryptographicOperations.ZeroMemory(key); }

            body = new byte[header.Length + SaltSize + NonceSize + TagSize + cipher.Length];
            header.CopyTo(body, 0);
            salt.CopyTo(body, 6);
            nonce.CopyTo(body, 6 + SaltSize);
            tag.CopyTo(body, 6 + SaltSize + NonceSize);
            cipher.CopyTo(body, 6 + SaltSize + NonceSize + TagSize);
        }
        else
        {
            body = new byte[header.Length + compressed.Length];
            header.CopyTo(body, 0);
            compressed.CopyTo(body, header.Length);
        }

        var hash = SHA256.HashData(body);
        var output = new byte[body.Length + HashSize];
        body.CopyTo(output, 0);
        hash.CopyTo(output, body.Length);
        return output;
    }

    public static bool IsBinaryPtlink(ReadOnlySpan<byte> data) =>
        data.Length >= 6 + HashSize && data[..4].SequenceEqual(BinaryMagic);

    public static bool RequiresPassword(ReadOnlySpan<byte> data) =>
        IsBinaryPtlink(data) && data[4] == BinaryFormatVersion && (data[5] & FlagEncrypted) != 0;

    public static ShareProfile ParseBytes(ReadOnlySpan<byte> data, string? password = null)
    {
        if (data.Length > MaxBinaryLength) throw new FormatException("分享资料过大 / Share profile is too large.");
        if (!IsBinaryPtlink(data)) return Parse(Encoding.UTF8.GetString(data));

        if (data[4] != BinaryFormatVersion) throw new FormatException("不支持的 .ptlink 二进制版本 / Unsupported .ptlink binary version.");
        var body = data[..^HashSize];
        var expectedHash = data[^HashSize..];
        var actualHash = SHA256.HashData(body);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
            throw new FormatException(".ptlink 文件校验失败，可能已被修改或损坏 / .ptlink integrity check failed.");

        var header = body[..6];
        var flags = body[5];
        byte[] compressed;
        if ((flags & FlagEncrypted) != 0)
        {
            if (body.Length < 6 + SaltSize + NonceSize + TagSize + 1)
                throw new FormatException(".ptlink 加密数据无效 / Invalid encrypted .ptlink payload.");
            if (string.IsNullOrEmpty(password)) throw new ShareProfilePasswordRequiredException();

            var salt = body.Slice(6, SaltSize);
            var nonce = body.Slice(6 + SaltSize, NonceSize);
            var tag = body.Slice(6 + SaltSize + NonceSize, TagSize);
            var cipher = body[(6 + SaltSize + NonceSize + TagSize)..];
            compressed = new byte[cipher.Length];
            var key = DeriveKey(password, salt);
            try
            {
                using var aes = new AesGcm(key, TagSize);
                aes.Decrypt(nonce, cipher, tag, compressed, header);
            }
            catch (AuthenticationTagMismatchException)
            {
                throw new FormatException("密码错误或 .ptlink 文件已损坏 / Incorrect password or corrupted .ptlink file.");
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        else
        {
            compressed = body[6..].ToArray();
        }

        var json = Encoding.UTF8.GetString(Decompress(compressed));
        return Deserialize(json);
    }

    public static async Task<byte[]> ReadFileBytesAsync(Stream stream)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            if (ms.Length + read > MaxBinaryLength) throw new FormatException("分享资料过大 / Share profile is too large.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);

    private static byte[] Compress(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(input, 0, input.Length);
        return ms.ToArray();
    }

    private static byte[] Decompress(byte[] input)
    {
        using var src = new MemoryStream(input);
        using var deflate = new DeflateStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (dst.Length + read > MaxInputLength) throw new FormatException("分享资料过大 / Share profile is too large.");
            dst.Write(buffer, 0, read);
        }
        return dst.ToArray();
    }

    public static ShareProfile Parse(string value)
    {
        if (value.Length > MaxInputLength) throw new FormatException("分享资料过大 / Share profile is too large.");
        value = value.Trim();
        if (value.StartsWith('{')) return Deserialize(value);
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Deserialize(Encoding.UTF8.GetString(Convert.FromBase64String(padded)));
    }

    public static async Task<string> ReadFileContentAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var buffer = new char[MaxInputLength + 1];
        var count = await reader.ReadBlockAsync(buffer);
        if (count > MaxInputLength) throw new FormatException("分享资料过大 / Share profile is too large.");
        return new string(buffer, 0, count);
    }

    private static ShareProfile Deserialize(string json)
    {
        var profile = JsonSerializer.Deserialize<ShareProfile>(json) ?? throw new FormatException("分享资料为空。");
        if (profile.Version != 1) throw new FormatException("不支持的分享资料版本。");
        if (profile.ExpiresAtUtc is { } exp && exp < DateTimeOffset.UtcNow)
            throw new FormatException($"此分享文件已于 {exp.ToLocalTime():yyyy-MM-dd HH:mm} 过期 / This share profile has expired.");
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 100) throw new FormatException("服务名称无效。");
        if (profile.Protocol != "remote" && ServiceProtocols.Find(profile.Protocol) is null) throw new FormatException("服务协议无效。");
        if (profile.ClientPreset is { Length: > 0 } && (profile.Protocol != "tcp" || ServiceProtocols.FindPreset(profile.ClientPreset) is null))
            throw new FormatException("TCP 预设无效 / Invalid TCP preset.");
        if (profile.SuggestedLocalPort is < 1 or > 65535) throw new FormatException("本地端口无效。");
        if (profile.Protocol == "remote")
        {
            if (!Uri.TryCreate(profile.Hostname, UriKind.Absolute, out var wsUri) || wsUri.Scheme is not ("ws" or "wss")
                || string.IsNullOrEmpty(wsUri.Host) || wsUri.UserInfo.Length > 0)
                throw new FormatException("远程控制信令地址无效 / Invalid remote control signaling URL.");
            if (string.IsNullOrWhiteSpace(profile.PairingCode) || profile.PairingCode.Length > 32 || profile.PairingCode.Any(c => !char.IsAsciiLetterOrDigit(c)))
                throw new FormatException("远程控制配对码无效 / Invalid remote control pairing code.");
        }
        else if (profile.Protocol is "http" or "https")
        {
            if (!Uri.TryCreate(profile.Hostname, UriKind.Absolute, out var uri) || uri.Scheme != profile.Protocol
                || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0) throw new FormatException("服务网址无效。");
        }
        else if (string.IsNullOrWhiteSpace(profile.Hostname) || profile.Hostname.Length > 253
                 || Uri.CheckHostName(profile.Hostname) != UriHostNameType.Dns || !profile.Hostname.Contains('.')
                 || profile.Hostname.Contains(':')) throw new FormatException("服务域名无效。");
        return profile;
    }
}
