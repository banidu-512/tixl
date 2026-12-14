using System;
using System.IO;
using StbImageWriteSharp;
using T3.Core.DataTypes;
using T3.Graphics;

namespace T3.Editor.ControlSurfaces;

/// <summary>
/// Encodes single video-feed frames for video-texture dashboard widgets: GPU readback of the
/// bound texture, optional nearest-neighbor downscale, JPEG encode. Runs synchronously on the
/// calling (editor UI) thread, so callers must throttle and only encode while somebody watches.
/// </summary>
internal static class ControlSurfaceVideoFeed
{
    /// <summary>
    /// Reads back a texture and encodes it as a JPEG frame. Returns false for unsupported
    /// pixel formats or failed readbacks; the dashboard keeps showing the previous frame then.
    /// </summary>
    public static bool TryEncodeFrame(Texture2D texture, int maxWidth, int quality, out byte[] jpeg)
    {
        jpeg = [];
        if (texture is null || texture.IsDisposed)
            return false;

        // TextureObject is protected on the generic wrapper; the implicit conversion hands us
        // the compat texture whose GpuTexture property is public.
        var gpuTexture = ((T3.Graphics.Compat.Texture2D)texture).GpuTexture;
        if (gpuTexture is null)
            return false;

        try
        {
            using var readback = T3.Core.Resource.ResourceManager.Device.Backend
                                            .ReadbackAsync(gpuTexture, 0, 0).GetAwaiter().GetResult();
            var description = texture.Description;
            var format = description.Format;
            var swapChannels = format is Format.B8G8R8A8_UNorm or Format.B8G8R8A8_Typeless or Format.B8G8R8A8_UNorm_SRgb;

            // Render pipelines (e.g. CommandOutputUi) resolve into RGBA16F; convert half-floats.
            var isHalfFloat = format == Format.R16G16B16A16_Float;
            if (!swapChannels
                && !isHalfFloat
                && format is not (Format.R8G8B8A8_Typeless or Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb))
            {
                return false;
            }

            var source = readback.Data.Span;
            if (source.IsEmpty)
                return false;

            var width = description.Width;
            var height = description.Height;
            var bytesPerPixel = FormatSizes.BytesPerPixel(format);
            if (bytesPerPixel != (isHalfFloat ? 8 : 4) || width <= 0 || height <= 0)
                return false;

            // Nearest-neighbor downscale keeps the feed cheap for large render targets; the
            // row pitch is honored because D3D11 readbacks pad rows.
            var stepX = Math.Max(1, width / Math.Max(1, maxWidth));
            var stepY = stepX;
            var outWidth = (width + stepX - 1) / stepX;
            var outHeight = (height + stepY - 1) / stepY;
            var rgba = new byte[outWidth * outHeight * 4];
            for (var y = 0; y < outHeight; y++)
            {
                var sourceRow = y * stepY;
                var sourceOffset = sourceRow * readback.RowPitch;
                var targetOffset = y * outWidth * 4;
                for (var x = 0; x < outWidth; x++)
                {
                    var sourceIndex = sourceOffset + x * stepX * bytesPerPixel;
                    var targetIndex = targetOffset + x * 4;
                    if (sourceIndex + bytesPerPixel - 1 >= source.Length)
                        break;

                    byte r;
                    byte g;
                    byte b;
                    byte a;
                    if (isHalfFloat)
                    {
                        r = EncodeHalf(source, sourceIndex);
                        g = EncodeHalf(source, sourceIndex + 2);
                        b = EncodeHalf(source, sourceIndex + 4);
                        a = EncodeHalf(source, sourceIndex + 6);
                    }
                    else
                    {
                        r = source[sourceIndex];
                        g = source[sourceIndex + 1];
                        b = source[sourceIndex + 2];
                        a = source[sourceIndex + 3];
                        if (swapChannels)
                            (r, b) = (b, r);
                    }

                    rgba[targetIndex] = r;
                    rgba[targetIndex + 1] = g;
                    rgba[targetIndex + 2] = b;
                    rgba[targetIndex + 3] = a;
                }
            }

            using var jpegStream = new MemoryStream();
            new ImageWriter().WriteJpg(rgba, outWidth, outHeight, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, jpegStream, quality);
            jpeg = jpegStream.ToArray();
            return jpeg.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Converts a little-endian IEEE half-float channel to a clamped 8-bit value.</summary>
    private static byte EncodeHalf(ReadOnlySpan<byte> source, int offset)
    {
        var bits = (ushort)(source[offset] | (source[offset + 1] << 8));
        var value = Math.Clamp((float)BitConverter.UInt16BitsToHalf(bits), 0f, 1f);
        return (byte)MathF.Round(value * 255f);
    }
}
