using System;

namespace XenoCapture.Engine;

// Independent check for a uniform horizontal or vertical translation.
// Ignore ambiguous matches, small moving objects and repeating textures.
internal readonly record struct CameraPan(int X, int Y)
{
    internal static CameraPan Detect(Packet? before, Packet after)
    {
        int w = after.Width, h = after.Height;
        if (before == null || w < 320 || h < 180 || before.Width != w || before.Height != h ||
            before.Layout != after.Layout || before.FullRange != after.FullRange || before.Bt601 != after.Bt601)
            return default;
        int stride = after.Layout == PixelLayout.Nv12 ? 1 : 4;
        int length = checked(w * h * stride);
        if (before.Length < length || after.Length < length) return default;
        var a = before.Bytes.AsSpan(0, length);
        var b = after.Bytes.AsSpan(0, length);
        int mx = Math.Min(160, w / 6), my = Math.Min(160, h / 6);
        Span<int> positions = stackalloc int[512];
        int moving = 0;
        for (int i = 0; i < positions.Length; i++)
        {
            // Stagger the samples to avoid lining up with a regular grid.
            int x = mx + ((i % 32 * 32 + ((i * 13 + i / 32 * 7) & 31)) * (w - mx * 2) >> 10);
            int y = my + ((i / 32 * 32 + (i * 23 & 31)) * (h - my * 2) >> 9);
            int p = (y * w + x) * stride + (stride == 4 ? 1 : 0);
            positions[i] = p;
            if (Math.Abs(a[p] - b[p]) >= 12) moving++;
        }
        if (moving < positions.Length * 3 / 8) return default;

        CameraPan candidate = default;
        int best = int.MaxValue, second = int.MaxValue;
        for (int axis = 0; axis < 2; axis++)
        {
            int range = axis == 0 ? mx : my;
            int pitch = axis == 0 ? stride : w * stride;
            for (int delta = -range; delta <= range; delta++)
            {
                if (delta == 0) continue;
                int misses = Mismatches(a, b, positions, delta * pitch);
                if (misses >= best)
                {
                    second = Math.Min(second, misses);
                    continue;
                }
                second = best;
                best = misses;
                candidate = axis == 0 ? new(delta, 0) : new(0, delta);
            }
        }
        return best <= 24 && second - best >= 4 ? candidate : default;
    }

    static int Mismatches(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<int> samples, int offset)
    {
        int misses = 0;
        // Visit different parts of the picture first. Abandon unlikely
        // offsets early and require at least 95% agreement overall.
        for (int i = 0; i < samples.Length; i++)
        {
            int p = samples[(i * 73) & (samples.Length - 1)];
            if (Math.Abs(a[p] - b[p + offset]) > 4 && ++misses >= 28) break;
        }
        return misses;
    }
}
