using System;
using System.Runtime.InteropServices;
using PlatformTools.Core.RemoteControl;
using SkiaSharp;

namespace PlatformTools.App.Services;

/// <summary>
/// Encodes captured BGRA desktop frames (full or dirty-rect delta) to JPEG using bundled SkiaSharp,
/// mapping the user's target bitrate slider (500–16000 kbps) to JPEG quality (45–94).
/// </summary>
internal static class RemoteFrameEncoder
{
    public static int QualityForBitrate(int bitrateKbps, int adaptiveOffset = 0) =>
        Math.Clamp(62 + (bitrateKbps - 500) * 30 / 15500 + adaptiveOffset, 45, 94);

    public static (string Encoding, byte[] Payload) Encode(RemoteScreenFrame frame, int bitrateKbps, int adaptiveQualityOffset = 0)
    {
        try
        {
            var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var handle = GCHandle.Alloc(frame.BgraPixels, GCHandleType.Pinned);
            try
            {
                using var image = SKImage.FromPixels(info, handle.AddrOfPinnedObject(), frame.Width * 4);
                if (image is not null)
                {
                    using var data = image.Encode(SKEncodedImageFormat.Jpeg, QualityForBitrate(bitrateKbps, adaptiveQualityOffset));
                    if (data is not null) return ("jpeg", data.ToArray());
                }
            }
            finally { handle.Free(); }
        }
        catch
        {
            // Fallback to GZip BGRA if Skia encoding is unavailable on a platform.
        }
        return ("bgra-gzip", FrameCodec.CompressBgra(frame.BgraPixels));
    }

    public static (string Encoding, byte[] Payload) EncodeRect(RemoteScreenFrame frame, int x, int y, int width, int height, int bitrateKbps, int adaptiveQualityOffset = 0)
    {
        try
        {
            var clampedX = Math.Clamp(x, 0, Math.Max(0, frame.Width - 1));
            var clampedY = Math.Clamp(y, 0, Math.Max(0, frame.Height - 1));
            var clampedW = Math.Clamp(width, 1, frame.Width - clampedX);
            var clampedH = Math.Clamp(height, 1, frame.Height - clampedY);
            var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var handle = GCHandle.Alloc(frame.BgraPixels, GCHandleType.Pinned);
            try
            {
                using var image = SKImage.FromPixels(info, handle.AddrOfPinnedObject(), frame.Width * 4);
                if (image is not null)
                {
                    using var sub = image.Subset(new SKRectI(clampedX, clampedY, clampedX + clampedW, clampedY + clampedH));
                    if (sub is not null)
                    {
                        using var data = sub.Encode(SKEncodedImageFormat.Jpeg, QualityForBitrate(bitrateKbps, adaptiveQualityOffset));
                        if (data is not null)
                            return ("jpeg-rect", RemoteBinaryFrame.PackDeltaRectPayload(clampedX, clampedY, clampedW, clampedH, data.AsSpan()));
                    }
                }
            }
            finally { handle.Free(); }
        }
        catch { }
        return Encode(frame, bitrateKbps, adaptiveQualityOffset);
    }
}
