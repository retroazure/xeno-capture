using System;

namespace XenoCapture.Engine;

// Some capture devices stamp a 60 Hz stream in 16 ms ticks. In each cycle
// the early frames buy back the extra tick on the last delivery. Never
// extrapolate a frame across a gap or change its media timestamp.
internal struct QuantizedSourceClock
{
    const long Tick = 160_000;
    // Reserve 2.5 ms before the next 16 ms callback so that a late timer
    // wake or flip does not discard the frame we just finished drawing.
    internal const long MaximumHold = Tick - 25_000;
    long lastTime, lastArrival, period, anchor;
    int singles;
    internal readonly bool Locked => anchor != 0;

    internal long Deadline(long time, long duration, long arrival)
    {
        long step = time - lastTime, elapsed = arrival - lastArrival;
        bool single = step is >= Tick - 2_000 and <= Tick + 2_000;
        // A late callback followed by an on-time one changes two arrival
        // intervals. Check the learned phase before discarding a good clock.
        bool onGrid = Locked && single && arrival - (anchor + (singles + 1) * Tick) is >= -40_000 and <= 100_000;
        if (duration is < 166_500 or > 167_000 || Math.Abs(duration - period) > 1 || lastArrival == 0
            || elapsed <= 0 || (!onGrid && Math.Abs((double)elapsed - step) > 40_000))
        {
            this = new() { lastTime = time, lastArrival = arrival, period = duration };
            return arrival;
        }

        lastTime = time;
        lastArrival = arrival;
        if (single)
        {
            singles = Math.Min(27, singles + 1);
            if (singles > 25) anchor = 0;
        }
        else
        {
            bool cycle = step is >= 2 * Tick - 2_000 and <= 2 * Tick + 2_000
                && singles >= (Locked ? 21 : 10) && singles <= 25;
            if (cycle)
            {
                // Follow slow drift without adopting the USB callback's jitter.
                long expected = anchor + (singles + 1) * duration;
                anchor = Locked && Math.Abs(expected - arrival) < 20_000
                    ? expected + (arrival - expected) / 4 : arrival;
            }
            else anchor = 0;
            singles = 0;
        }
        if (!Locked) return arrival;
        long target = anchor + singles * duration - 12_500;
        return Math.Clamp(target, arrival, arrival + MaximumHold);
    }
}
