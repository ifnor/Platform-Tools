using System;
using System.Runtime.InteropServices;
using PlatformTools.Core.RemoteControl;
using SkiaSharp;

namespace PlatformTools.App.Services;

/// <summary>
/// Encodes captured BGRA desktop frames to JPEG using bundled SkiaSharp,
/// mapping the user's target bitrate slider (500–16000 kbps) to JPEG quality (35–85).
/// </summary>
internal static class RemoteFrameEncoder
{
    public static int QualityForBitrate(int bitrateKbps, int adaptiveOffset = 0) =>
        Math.Clamp(35 + (bitrateKbps - 500) * 50 / 15500 + adaptiveOffset, 25, 85);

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
}
