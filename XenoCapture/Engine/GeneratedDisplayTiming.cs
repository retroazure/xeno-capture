using System;

namespace XenoCapture.Engine;

// Use a short run of measured DXGI sync samples. A changing refresh period,
// a missing clock or an old sample leaves the original media deadline intact.
internal struct GeneratedDisplayTiming
{
    uint refreshCount;
    long lastSync;
    int stableSamples;

    internal void Observe(uint count, long sync, double hz)
    {
        if (sync == lastSync && count == refreshCount) return;
        uint ticks = unchecked(count - refreshCount);
        double expected = ticks * 10_000_000.0 / hz;
        bool stable = lastSync > 0 && ticks is > 0 and <= 12
            && Math.Abs(sync - lastSync - expected) <= expected * .02;
        stableSamples = stable ? Math.Min(4, stableSamples + 1) : 0;
        lastSync = sync;
        refreshCount = count;
    }

    internal readonly long ReleaseSource(long due, long interval, double hz, long previous, long hold)
    {
        if (stableSamples < 4 || FullscreenSourceCadence.RefreshInterval(interval, hz) == 0) return due;
        double refresh = 10_000_000.0 / hz;
        if (due < lastSync || due - lastSync > 10 * refresh) return due;
        // Keep early captures clear of the latch without adding a refresh of latency.
        double phase = (due - lastSync) % refresh;
        // Taper the advance as the 16/32 ms device clock uses up its
        // reserve. Pulling that last source forward widens the long gap.
        long headroom = Math.Clamp((QuantizedSourceClock.MaximumHold - hold) / 2, 0, 16_000);
        long advance = (long)Math.Clamp(phase - .38 * refresh, 0, headroom);
        return Math.Min(due, Math.Max(previous + interval * 3 / 4, due - advance));
    }

    internal readonly long Release(long due, long interval, double hz, long previous)
    {
        if (stableSamples < 4 || hz <= 1) return due;
        double refresh = 10_000_000.0 / hz;
        if (interval / refresh is < .9 or > 2.6 || refresh < 30_000 ||
            due < lastSync || due - lastSync > 6 * refresh) return due;

        // Move only submissions close to the latch. Apply the same rule to
        // generated and captured images and leave the underlying clock unchanged.
        long edge = lastSync + (long)Math.Round(Math.Round((due - lastSync) / refresh) * refresh);
        long margin = Math.Min(9_000, (long)(refresh * .20));
        if (due < edge - margin || due > edge + 1_500) return due;
        long earliest = previous + interval * 3 / 4;
        return Math.Min(due, Math.Max(earliest, edge - margin));
    }
}
