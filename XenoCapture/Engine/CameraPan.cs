using System;

namespace XenoCapture.Engine;

// Independent check for a uniform translation. Warp also checks short diagonals.
// Ignore ambiguous matches, small moving objects and repeating textures.
internal readonly record struct CameraPan(int X, int Y)
{
    internal static CameraPan Detect(Packet? before, Packet after, bool warp = false)
    {
        int w = after.Width, h = after.Height;
        if (before == null || w is < 320 or > 16384 || h is < 180 or > 16384 ||
            !after.Layout.ValidSize(w, h) || before.Width != w || before.Height != h ||
            before.Layout != after.Layout || before.FullRange != after.FullRange || before.Bt601 != after.Bt601)
            return default;
        int stride = after.Layout.PixelStride();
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
        if (warp && best > 24)
        {
            int finalists = 0;
            for (int y = -12; y <= 12; y++)
            for (int x = -16; x <= 16; x++)
            {
                if (x == 0 || y == 0) continue;
                int offset = (y * w + x) * stride;
                if (Mismatches(a, b, positions, offset, 16, 4) >= 4) continue;
                if (++finalists > 32) return default;
                int misses = Mismatches(a, b, positions, offset);
                if (misses >= best) { second = Math.Min(second, misses); continue; }
                second = best;
                best = misses;
                candidate = new(x, y);
            }
        }
        if (best > 24 || second - best < 4) return default;
        return VerifyColor(before, after, candidate) ? candidate : default;
    }

    // Verify against an independent grid reaching to the picture boundaries.
    // A luma match alone can mistake unrelated colors or a static overlay for motion.
    static bool VerifyColor(Packet before, Packet after, CameraPan pan)
    {
        int w = after.Width, h = after.Height, plane = w * h;
        bool rgb = after.Layout == PixelLayout.Bgr32, packed = after.Layout == PixelLayout.Yuy2;
        if (!packed && !rgb && (before.Length < plane + plane / 2 || after.Length < plane + plane / 2))
            return false;
        var a = before.Bytes;
        var b = after.Bytes;
        int misses = 0;
        for (int row = 0; row < 18; row++)
        for (int col = 0; col < 32; col++)
        {
            int x = Math.Max(0, -pan.X) + (2 * col + 1) * (w - Math.Abs(pan.X)) / 64;
            int y = Math.Max(0, -pan.Y) + (2 * row + 1) * (h - Math.Abs(pan.Y)) / 36;
            int i = y * w + x, j = i + pan.Y * w + pan.X;
            bool matches;
            if (rgb)
                matches = Math.Abs(a[4 * i] - b[4 * j]) <= 12 && Math.Abs(a[4 * i + 1] - b[4 * j + 1]) <= 12
                    && Math.Abs(a[4 * i + 2] - b[4 * j + 2]) <= 12;
            else
            {
                int u = packed ? (i & ~1) * 2 + 1 : plane + y / 2 * w + (x & ~1);
                int v = packed ? (j & ~1) * 2 + 1 : plane + (y + pan.Y) / 2 * w + ((x + pan.X) & ~1);
                int step = packed ? 2 : 1;
                matches = Math.Abs(a[i * step] - b[j * step]) <= 8 && Math.Abs(a[u] - b[v]) <= 16
                    && Math.Abs(a[u + step] - b[v + step]) <= 16;
            }
            if (!matches && ++misses > 28) return false;
        }
        return true;
    }

    static int Mismatches(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<int> samples, int offset,
        int count = 512, int cutoff = 28)
    {
        int misses = 0;
        // Visit different parts of the picture first. Abandon unlikely
        // offsets early and require at least 95% agreement overall.
        for (int i = 0; i < count; i++)
        {
            int p = samples[(i * 73) & (samples.Length - 1)];
            if (Math.Abs(a[p] - b[p + offset]) > 4 && ++misses >= cutoff) break;
        }
        return misses;
    }
}
