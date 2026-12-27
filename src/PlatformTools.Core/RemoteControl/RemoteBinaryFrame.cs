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
    public const byte FlagDeltaRect = 0x04;
    private static readonly byte[] Magic = "PTMF"u8.ToArray();

    public sealed record ParsedFrame(string SessionId, int Width, int Height, byte Flags, uint Sequence, byte[] Payload)
    {
        public bool IsJpeg => (Flags & FlagJpeg) != 0;
        public bool IsEncrypted => (Flags & FlagEncrypted) != 0;
        public bool IsDeltaRect => (Flags & FlagDeltaRect) != 0;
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

    private static readonly byte[] AckMagic = "PTMA"u8.ToArray();
    private static readonly byte[] InputMagic = "PTMI"u8.ToArray();

    public static byte[] PackAck(uint sequence)
    {
        var buf = new byte[8];
        AckMagic.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), sequence);
        return buf;
    }

    public static bool TryUnpackAck(ReadOnlySpan<byte> packet, out uint sequence)
    {
        sequence = 0;
        if (packet.Length != 8 || !packet[..4].SequenceEqual(AckMagic)) return false;
        sequence = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(4, 4));
        return true;
    }

    public static byte[] PackInput(string inputJson)
    {
        var bytes = Encoding.UTF8.GetBytes(inputJson);
        var buf = new byte[4 + bytes.Length];
        InputMagic.CopyTo(buf, 0);
        bytes.CopyTo(buf, 4);
        return buf;
    }

    public static bool TryUnpackInput(ReadOnlySpan<byte> packet, out string inputJson)
    {
        inputJson = "";
        if (packet.Length < 5 || !packet[..4].SequenceEqual(InputMagic)) return false;
        inputJson = Encoding.UTF8.GetString(packet[4..]);
        return true;
    }

    public static byte[] PackDeltaRectPayload(int x, int y, int width, int height, ReadOnlySpan<byte> jpegBytes)
    {
        var buf = new byte[16 + jpegBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), x);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), y);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), height);
        jpegBytes.CopyTo(buf.AsSpan(16));
        return buf;
    }

    public static bool TryUnpackDeltaRectPayload(ReadOnlySpan<byte> payload, out int x, out int y, out int width, out int height, out byte[] jpegBytes)
    {
        x = y = width = height = 0;
        jpegBytes = [];
        if (payload.Length <= 16) return false;
        x = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
        y = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
        width = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8, 4));
        height = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(12, 4));
        if (x < 0 || y < 0 || width <= 0 || height <= 0) return false;
        jpegBytes = payload[16..].ToArray();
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

/// <summary>
/// 8x8 grid dirty-region detector for tile-based frame diffing and adaptive bandwidth optimization.
/// </summary>
public sealed class DirtyRegionDetector
{
    public const int GridCols = 8;
    public const int GridRows = 8;
    private readonly ulong[] _tileHashes = new ulong[GridCols * GridRows];
    private int _lastWidth;
    private int _lastHeight;

    public readonly record struct DirtyRegionResult(int DirtyTiles, int X, int Y, int Width, int Height, bool IsFullFrame);

    public int CountDirtyTiles(ReadOnlySpan<byte> bgraPixels, int width, int height) =>
        InspectDirtyRegion(bgraPixels, width, height).DirtyTiles;

    public DirtyRegionResult InspectDirtyRegion(ReadOnlySpan<byte> bgraPixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
            return new DirtyRegionResult(0, 0, 0, 0, 0, true);
        var fullReset = width != _lastWidth || height != _lastHeight;
        _lastWidth = width;
        _lastHeight = height;

        var dirty = 0;
        var minX = width;
        var minY = height;
        var maxX = 0;
        var maxY = 0;
        var tileW = Math.Max(1, width / GridCols);
        var tileH = Math.Max(1, height / GridRows);
        var stride = width * 4;

        for (var r = 0; r < GridRows; r++)
        {
            var y0 = r * tileH;
            var y1 = r == GridRows - 1 ? height : Math.Min(height, y0 + tileH);
            for (var c = 0; c < GridCols; c++)
            {
                var x0 = c * tileW;
                var x1 = c == GridCols - 1 ? width : Math.Min(width, x0 + tileW);
                ulong h = 14695981039346656037UL;
                for (var y = y0; y < y1; y += 4)
                {
                    var row = y * stride;
                    for (var x = x0; x < x1; x += 4)
                    {
                        var idx = row + x * 4;
                        if (idx + 2 < bgraPixels.Length)
                        {
                            h ^= bgraPixels[idx]; h *= 1099511628211UL;
                            h ^= bgraPixels[idx + 1]; h *= 1099511628211UL;
                            h ^= bgraPixels[idx + 2]; h *= 1099511628211UL;
                        }
                    }
                }
                var slot = r * GridCols + c;
                if (fullReset || _tileHashes[slot] != h)
                {
                    _tileHashes[slot] = h;
                    dirty++;
                    if (x0 < minX) minX = x0;
                    if (y0 < minY) minY = y0;
                    if (x1 > maxX) maxX = x1;
                    if (y1 > maxY) maxY = y1;
                }
            }
        }
        if (dirty == 0)
            return new DirtyRegionResult(0, 0, 0, 0, 0, false);

        var rw = Math.Max(1, maxX - minX);
        var rh = Math.Max(1, maxY - minY);
        var areaRatio = (double)(rw * (long)rh) / (width * (long)height);
        var isFull = fullReset || dirty >= 36 || areaRatio > 0.65;
        return new DirtyRegionResult(dirty, isFull ? 0 : minX, isFull ? 0 : minY, isFull ? width : rw, isFull ? height : rh, isFull);
    }

    public void Reset()
    {
        Array.Clear(_tileHashes);
        _lastWidth = 0;
        _lastHeight = 0;
    }
}
