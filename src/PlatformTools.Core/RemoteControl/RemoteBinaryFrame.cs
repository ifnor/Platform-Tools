using System;
using System.Buffers.Binary;
using System.Text;

namespace PlatformTools.Core.RemoteControl;

/// <summary>
/// Compact binary wire format for WebSocket Binary media frames and LAN direct P2P frames.
/// Layout: "PTMF"(4) + sessionIdLen(1) + sessionId(N) + width(2 LE) + height(2 LE) + flags(1) + seq(4 LE) + payload.
/// Eliminates Base64 (+33%) and JSON serialization overhead on every frame.
/// </summary>
public static class RemoteBinaryFrame
{
    public const byte FlagJpeg = 0x01;
    public const byte FlagEncrypted = 0x02;
    private static readonly byte[] Magic = "PTMF"u8.ToArray();

    public sealed record ParsedFrame(string SessionId, int Width, int Height, byte Flags, uint Sequence, byte[] Payload)
    {
        public bool IsJpeg => (Flags & FlagJpeg) != 0;
        public bool IsEncrypted => (Flags & FlagEncrypted) != 0;
    }

    public static byte[] Pack(string sessionId, int width, int height, byte flags, uint sequence, ReadOnlySpan<byte> payload)
    {
        var sidBytes = Encoding.UTF8.GetBytes(sessionId);
        if (sidBytes.Length is < 1 or > 128) throw new ArgumentException("Invalid session ID length.");
        var headerLen = 4 + 1 + sidBytes.Length + 2 + 2 + 1 + 4;
        var output = new byte[headerLen + payload.Length];
        Magic.CopyTo(output, 0);
        output[4] = (byte)sidBytes.Length;
        sidBytes.CopyTo(output, 5);
        var pos = 5 + sidBytes.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(pos, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(pos + 2, 2), (ushort)height);
        output[pos + 4] = flags;
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(pos + 5, 4), sequence);
        payload.CopyTo(output.AsSpan(headerLen));
        return output;
    }

    public static bool TryExtractSessionId(ReadOnlySpan<byte> packet, out string sessionId)
    {
        sessionId = "";
        if (packet.Length < 15 || !packet[..4].SequenceEqual(Magic)) return false;
        int len = packet[4];
        if (len < 1 || packet.Length < 14 + len) return false;
        sessionId = Encoding.UTF8.GetString(packet.Slice(5, len));
        return true;
    }

    public static bool TryUnpack(ReadOnlySpan<byte> packet, out ParsedFrame? frame)
    {
        frame = null;
        if (packet.Length < 15 || !packet[..4].SequenceEqual(Magic)) return false;
        int len = packet[4];
        var headerLen = 14 + len;
        if (len < 1 || packet.Length < headerLen) return false;
        var sessionId = Encoding.UTF8.GetString(packet.Slice(5, len));
        var pos = 5 + len;
        var width = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(pos, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(pos + 2, 2));
        var flags = packet[pos + 4];
        var sequence = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(pos + 5, 4));
        var payload = packet[headerLen..].ToArray();
        frame = new ParsedFrame(sessionId, width, height, flags, sequence, payload);
        return true;
    }
}

/// <summary>
/// Fast strided FNV-1a sampler to detect static frames and skip redundant encoding/transmission.
/// </summary>
public sealed class FrameChangeDetector
{
    private ulong _lastHash;
    private int _lastLength;
    private DateTimeOffset _lastSent = DateTimeOffset.MinValue;

    public bool ShouldSend(ReadOnlySpan<byte> bgraPixels, TimeSpan maxKeyframeInterval)
    {
        var hash = ComputeSampledHash(bgraPixels);
        var now = DateTimeOffset.UtcNow;
        var changed = hash != _lastHash || bgraPixels.Length != _lastLength;
        if (!changed && now - _lastSent < maxKeyframeInterval) return false;
        _lastHash = hash;
        _lastLength = bgraPixels.Length;
        _lastSent = now;
        return true;
    }

    public void Reset() { _lastHash = 0; _lastLength = 0; _lastSent = DateTimeOffset.MinValue; }

    private static ulong ComputeSampledHash(ReadOnlySpan<byte> data)
    {
        ulong hash = 14695981039346656037UL;
        // Sample every 64 bytes (~16 pixels) for sub-millisecond change detection on 1280x720 frames.
        for (var i = 0; i < data.Length; i += 64)
        {
            hash ^= data[i];
            hash *= 1099511628211UL;
        }
        return hash;
    }
}
