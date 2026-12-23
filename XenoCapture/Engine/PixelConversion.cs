using System;
namespace XenoCapture.Engine;
internal static class PixelConversion
{
    // CPU conversion is only used for recording resize and explicit PNG export.
    public static Packet ToBgra(Packet input)
    {
        input.ValidateVideoBuffer();
        if (input.Layout == PixelLayout.Bgr32) return input.Retain();
        var output = new Packet(input.Width * input.Height * 4, false, input.Width, input.Height)
            { Time = input.Time, Duration = input.Duration, VideoRate = input.VideoRate };
        bool packed = input.Layout == PixelLayout.Yuy2;
        int w = input.Width, h = input.Height; var src = input.Bytes; var dst = output.Bytes;
        double yScale = input.FullRange ? 1 : 255.0 / 219, chromaScale = input.FullRange ? 1 : 255.0 / 224;
        double red = input.Bt601 ? 1.402 : 1.5748, gu = input.Bt601 ? 0.344136 : 0.187324, gv = input.Bt601 ? 0.714136 : 0.468124, blue = input.Bt601 ? 1.772 : 1.8556;
        for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
        {
            int i = y * w + x, o = i * 4;
            int uv = packed ? (i & ~1) * 2 + 1 : w * h + (y / 2) * w + (x & ~1);
            double u = src[uv], v = src[uv + (packed ? 2 : 1)];
            if (packed && (x & 1) != 0 && x + 1 < w)
            {
                u = (u + src[uv + 4]) * .5;
                v = (v + src[uv + 6]) * .5;
            }
            double luma = (src[packed ? 2 * i : i] - (input.FullRange ? 0 : 16)) * yScale;
            u = (u - 128) * chromaScale;
            v = (v - 128) * chromaScale;
            dst[o] = (byte)Math.Clamp((int)Math.Round(luma + blue * u), 0, 255);
            dst[o + 1] = (byte)Math.Clamp((int)Math.Round(luma - gu * u - gv * v), 0, 255);
            dst[o + 2] = (byte)Math.Clamp((int)Math.Round(luma + red * v), 0, 255); dst[o + 3] = 255;
        }
        return output;
    }
}
