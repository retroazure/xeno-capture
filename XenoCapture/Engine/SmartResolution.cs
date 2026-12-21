using System;

namespace XenoCapture.Engine;

// A bilinear enlargement leaves a periodic variation in adjacent-pixel
// differences. Look for its expected phase in both axes of the source.
// Never infer resolution from softness alone or from generated frames.
internal struct SmartResolution
{
    int width, height, samplesUntilProbe, candidate, confirmations, probe;
    internal int Height { get; private set; }

    internal void Observe(Packet frame)
    {
        if (width != frame.Width || height != frame.Height)
            this = new SmartResolution { width = frame.Width, height = frame.Height };
        if (samplesUntilProbe-- > 0) return;
        int estimate = Estimate(frame, probe++);
        if (estimate != candidate) { candidate = estimate; confirmations = 0; }
        if (++confirmations >= 3) Height = estimate;
        samplesUntilProbe = Height == estimate ? 11 : 3;
    }

    internal static int Estimate(Packet frame, int probe)
    {
        int w = frame.Width, h = frame.Height;
        if (h is not (720 or 1080 or 1440 or 2160) || w != h * 16 / 9) return 0;
        int pitch = frame.Layout == PixelLayout.Nv12 ? 1 : 4;
        if (frame.Length < w * h * pitch) return 0;
        var image = frame.Bytes.AsSpan(0, frame.Length);
        // 12 small patches instead of a full-frame scan or GPU readback.
        // Bin boundaries modulo 12 to test 1/2, 2/3, 3/4 and 5/6 scales.
        Span<int> horizontal = stackalloc int[12], vertical = stackalloc int[12];
        horizontal.Clear();
        vertical.Clear();
        int active = 0;
        for (int tile = 0; tile < 12; tile++)
        {
            int x = (2 * (tile % 4) + 1) * w / 8 - 24 + ((probe * 13 + tile * 7) & 31);
            int y = (2 * (tile / 4) + 1) * h / 6 - 24 + ((probe * 7 + tile * 13) & 31);
            int energy = 0;
            for (int row = y; row < y + 24; row++)
            {
                int i = (row * w + x) * pitch + (pitch == 4 ? 1 : 0);
                for (int col = x; col < x + 24; col++, i += pitch)
                {
                    int dx = Math.Min(112, Math.Abs(image[i] - image[i - pitch]));
                    int dy = Math.Min(112, Math.Abs(image[i] - image[i - w * pitch]));
                    horizontal[col % 12] += dx * dx;
                    vertical[row % 12] += dy * dy;
                    energy += dx + dy;
                }
            }
            if (energy > 24 * 24 * 5) active++;
        }
        if (active < 6) return 0;
        int across = Scale(horizontal), down = Scale(vertical);
        if (across == 0 || across != down || w * across % 24 != 0 || h * across % 24 != 0) return 0;
        return h * across / 12;
    }

    static int Scale(ReadOnlySpan<int> bins)
    {
        double energy = 0;
        foreach (int value in bins) energy += value;
        if (energy < 6912 * 9) return 0;
        double best = 0, runnerUp = 0;
        int result = 0;
        ReadOnlySpan<int> scales = [6, 8, 9, 10];
        foreach (int scale in scales)
        {
            double response = 0;
            for (int i = 0; i < bins.Length; i++)
                response += bins[i] * Math.Cos(Math.Tau * i * scale / 12);
            response /= energy;
            if (response > best) { runnerUp = best; best = response; result = scale; }
            else runnerUp = Math.Max(runnerUp, response);
        }
        return best >= .18 && best - runnerUp >= .10 ? result : 0;
    }
}
