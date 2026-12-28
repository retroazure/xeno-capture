using System.Runtime.InteropServices;
namespace XenoCapture.Engine;

internal static partial class RustCore
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Stamp(long Time, long Duration, long Arrival);
    [DllImport(Library)] internal static extern int xeno_headroom(double hz, long period);
    [DllImport(Library)] internal static extern uint xeno_refresh(long period, double hz);
    [DllImport(Library)] internal static extern long xeno_hold(long period);
    [DllImport(Library)] internal static extern int xeno_deadline(Stamp previous, Stamp next, double hz,
        int budget, int display, long at, out long result);
    [DllImport(Library)] internal static extern long xeno_fullscreen(ref FullscreenSourceCadence state, Stamp next, double hz, int steady);
    [DllImport(Library)] internal static extern long xeno_quantized(ref QuantizedSourceClock state, Stamp next);
    [DllImport(Library)] internal static extern void xeno_observe(ref GeneratedDisplayTiming state, uint count, long sync, double hz);
    [DllImport(Library)] internal static extern long xeno_release(in GeneratedDisplayTiming state, long due,
        long interval, double hz, long previous, int source, long hold);
}

internal readonly record struct SourceFramePacing(long Time, long Duration, long Arrival, uint? PresentCount = null)
{
    internal static bool HasRefreshHeadroom(double refreshHz, long period) => RustCore.xeno_headroom(refreshHz, period) != 0;
    internal long Deadline(long time, long duration, long arrival, double refreshHz, bool useDisplayBudget = false)
    {
        RustCore.xeno_deadline(new(Time, Duration, Arrival), new(time, duration, arrival), refreshHz,
            useDisplayBudget ? 1 : 0, 0, 0, out long result);
        return result;
    }
    internal long? DisplayDeadline(long time, long duration, long arrival, double refreshHz, long displayedAt,
        bool drawAhead = false) => RustCore.xeno_deadline(new(Time, Duration, Arrival), new(time, duration, arrival),
            refreshHz, drawAhead ? 1 : 0, 1, displayedAt, out long result) == 1 ? result : null;
}

[StructLayout(LayoutKind.Sequential, Size = 80)]
internal struct FullscreenSourceCadence
{
    internal static uint RefreshInterval(long duration, double refreshHz) => RustCore.xeno_refresh(duration, refreshHz);
    internal static long MaximumHold(long duration) => RustCore.xeno_hold(duration);
    internal long Deadline(long time, long duration, long arrival, double refreshHz, bool steady = true) =>
        RustCore.xeno_fullscreen(ref this, new(time, duration, arrival), refreshHz, steady ? 1 : 0);
}

[StructLayout(LayoutKind.Explicit, Size = 40)]
internal struct QuantizedSourceClock
{
    internal const long MaximumHold = 135_000;
    [FieldOffset(24)] long anchor;
    internal readonly bool Locked => anchor != 0;
    internal long Deadline(long time, long duration, long arrival) =>
        RustCore.xeno_quantized(ref this, new(time, duration, arrival));
}

[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct GeneratedDisplayTiming
{
    internal void Observe(uint count, long sync, double hz) => RustCore.xeno_observe(ref this, count, sync, hz);
    internal readonly long Release(long due, long interval, double hz, long previous) =>
        RustCore.xeno_release(in this, due, interval, hz, previous, 0, 0);
    internal readonly long ReleaseSource(long due, long interval, double hz, long previous, long hold) =>
        RustCore.xeno_release(in this, due, interval, hz, previous, 1, hold);
}
