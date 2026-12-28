using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace XenoCapture.Engine;
internal enum FrameGenerationMode
{
    Off, Adaptive2x, Adaptive3x, Adaptive4x,
    // IDs 4–7 remain reserved for old settings and diagnostic playback.
    Predictive60, Predictive120, Predictive180, RecoverGaps,
    Adaptive5x = 8, Adaptive6x, Adaptive7x, Adaptive8x, Auto, Smooth2x, Rife2x, Rife3x,
    Dlss2x, Dlss3x, Dlss4x, Dlss6x,
    Vfg2x, Vfg3x, Vfg4x, Vfg5x, Vfg6x, Vfg7x, Vfg8x, VfgSmooth2x, VfgAuto,
    FrameWarp
}
internal enum PresentationKind { Source, Interpolated, Repeated, Predicted }
internal enum FrameSlotWait { Ready, Interrupted, TimedOut, NonblockingProbe }
internal readonly record struct PresentedFrame(long Time, long Duration, PresentationKind Kind = PresentationKind.Source)
{
    internal bool Warped { get; init; }
    internal bool FromVfg { get; init; }
}
#if !XENO_RUST
internal readonly record struct SourceFramePacing(long Time, long Duration, long Arrival, uint? PresentCount = null)
{
    internal static bool HasRefreshHeadroom(double refreshHz, long period) =>
        period is >= 80_000 and <= 500_000
        && refreshHz + Math.Max(1.1, refreshHz * .01) >= 20_000_000.0 / period;

    internal long Deadline(long time, long duration, long arrival, double refreshHz, bool useDisplayBudget = false)
    {
        if (Arrival == 0 || time <= Time || !HasRefreshHeadroom(refreshHz, duration)
            || Duration < duration - duration / 16 || Duration > duration + duration / 16)
            return arrival;

        long sourceGap = time - Time, arrivalGap = arrival - Arrival;
        // Use the capture clock as the cadence reference. Bypass discontinuities
        // and bursts that are too large for a short correction.
        if (sourceGap < duration - duration / 12 || sourceGap > duration + duration / 12
            || arrivalGap < sourceGap * 3 / 4 || arrivalGap > sourceGap - 7_500)
            return arrival;

        long maximumHold = useDisplayBudget ? MaximumDisplayHold(duration, 10_000_000 / refreshHz)
            : Math.Min(20_000, Math.Min(duration / 8, (long)(5_000_000 / refreshHz)));
        return arrival + Math.Min(sourceGap - arrivalGap, maximumHold);
    }

    internal long? DisplayDeadline(long time, long duration, long arrival, double refreshHz, long displayedAt,
        bool drawAhead = false)
    {
        long sourceGap = time - Time, arrivalGap = arrival - Arrival;
        if (!HasRefreshHeadroom(refreshHz, duration) || Math.Abs(Duration - duration) > duration / 16
            || sourceGap < duration - duration / 12 || sourceGap > duration + duration / 12
            || arrivalGap < sourceGap * 3 / 4)
            return null;

        double refreshPeriod = 10_000_000 / refreshHz;
        double slots = duration / refreshPeriod, wholeSlots = Math.Round(slots);
        if (wholeSlots < 2 || Math.Abs(slots - wholeSlots) > .08
            || displayedAt < Arrival || displayedAt - Arrival > 2 * refreshPeriod || displayedAt > arrival)
            return null;

        // Submit inside the intended refresh window. An already prepared image
        // can use a larger guard against uncertainty in DXGI's vblank timestamp.
        long guard = drawAhead ? (long)Math.Round(refreshPeriod / 4) : 3_500;
        long start = displayedAt + (long)Math.Round((wholeSlots - 1) * refreshPeriod) + guard;
        return start > arrival && start - arrival <= MaximumDisplayHold(duration, refreshPeriod) ? start : arrival;
    }

    static long MaximumDisplayHold(long duration, double refreshPeriod) =>
        Math.Min(60_000, Math.Min(duration / 3, (long)refreshPeriod));
}

internal struct FullscreenSourceCadence
{
    const int Warmup = 24;
    const long StartJitter = 10_000, StopJitter = 4_500;
    long previousTime, previousDuration, previousArrival;
    double clockOffset, drift, jitter;
    int samples, quietIntervals, excursion;
    long? targetOffset;
    long previousDesired;

    internal static uint RefreshInterval(long duration, double refreshHz)
    {
        if (!SourceFramePacing.HasRefreshHeadroom(refreshHz, duration)) return 0;
        double refreshes = duration * refreshHz / 10_000_000;
        double whole = Math.Round(refreshes);
        return whole is >= 2 and <= 4 && Math.Abs(refreshes - whole) <= .05 ? (uint)whole : 0;
    }

    internal static long MaximumHold(long duration) => Math.Min(80_000, duration / 2);

    internal long Deadline(long time, long duration, long arrival, double refreshHz, bool steady = true)
    {
        if (arrival <= 0 || !SourceFramePacing.HasRefreshHeadroom(refreshHz, duration))
        {
            this = default;
            return arrival;
        }

        // Measure delivery jitter against the capture timestamps, including
        // clocks that advance in regular 16 ms steps on a nominal 60 Hz feed.
        long elapsed = arrival - previousArrival, step = time - previousTime;
        long phase = arrival - time, budget = MaximumHold(duration);
        double error = phase - clockOffset;
        int outside = Math.Abs(error) > budget ? Math.Sign(error) : 0;
        if (previousArrival == 0 || Math.Abs(duration - previousDuration) > duration / 32
            || step < duration - duration / 10 || step > duration + duration / 10
            || elapsed <= 0 || elapsed > 2 * duration || (outside != 0 && outside == excursion))
        {
            // A dropped input, changed mode or sustained clock jump invalidates the fit.
            this = new() { previousTime = time, previousDuration = duration, previousArrival = arrival, clockOffset = phase };
            return arrival;
        }
        previousTime = time;
        previousDuration = duration;
        previousArrival = arrival;
        excursion = outside;
        samples = Math.Min(samples + 1, Warmup);

        // A single late callback must not move the clock or build a large reserve.
        if (outside == 0)
        {
            clockOffset += drift + error / Math.Min(samples + 1, 10);
            if (samples >= 10) drift += error / 400;
        }
        long deviation = Math.Min(budget, Math.Abs(elapsed - step));
        jitter += (deviation - jitter) / 25;
        quietIntervals = deviation < StopJitter ? Math.Min(quietIntervals + 1, 3) : 0;
        if (samples < Warmup || jitter < (targetOffset.HasValue ? StopJitter : StartJitter))
        {
            targetOffset = null;
            return arrival;
        }

        // Only Steady on a matching display may use more than 2 ms. For alternating
        // delivery the mean is half a jitter interval early. Add a small margin
        // and slew the phase instead of following each late callback.
        long limit = steady && RefreshInterval(duration, refreshHz) != 0 ? budget : Math.Min(20_000, budget);
        long desired = (long)Math.Round(clockOffset + Math.Min(limit / 2, jitter * .55));
        // Alternating early/late USB callbacks can move the estimated clock in
        // opposite directions every frame. Cancel that oscillation in the
        // estimate without queuing a frame or changing the hold limit.
        long paired = targetOffset.HasValue ? previousDesired + (desired - previousDesired) / 2 : desired;
        previousDesired = desired;
        long target = targetOffset ?? desired;
        if (quietIntervals >= 3)
        {
            // Once delivery settles, shed up to 0.5 ms per frame and then bypass.
            target -= 5_000;
            if (target <= phase)
            {
                jitter = 0;
                targetOffset = null;
                return arrival;
            }
        }
        else
        {
            long slew = duration / 200;
            target += Math.Clamp(paired - target, -slew, slew);
        }
        targetOffset = target;
        return arrival + Math.Clamp(target - phase, 0, limit);
    }
}

#endif
internal static class FrameGenerationPolicy
{
    internal const int MaximumMultiplier = 8;
    internal static ReadOnlySpan<FrameGenerationMode> Choices =>
    [
        FrameGenerationMode.Off, FrameGenerationMode.Adaptive2x, FrameGenerationMode.Adaptive3x,
        FrameGenerationMode.Adaptive4x, FrameGenerationMode.Adaptive5x, FrameGenerationMode.Adaptive6x,
        FrameGenerationMode.Adaptive7x, FrameGenerationMode.Adaptive8x, FrameGenerationMode.Auto, FrameGenerationMode.Smooth2x,
        FrameGenerationMode.Rife2x, FrameGenerationMode.Rife3x,
        FrameGenerationMode.Dlss2x, FrameGenerationMode.Dlss3x, FrameGenerationMode.Dlss4x, FrameGenerationMode.Dlss6x,
        FrameGenerationMode.Vfg2x, FrameGenerationMode.Vfg3x, FrameGenerationMode.Vfg4x,
        FrameGenerationMode.Vfg5x, FrameGenerationMode.Vfg6x, FrameGenerationMode.Vfg7x,
        FrameGenerationMode.Vfg8x, FrameGenerationMode.VfgSmooth2x, FrameGenerationMode.VfgAuto,
        FrameGenerationMode.FrameWarp
    ];
#if XENO_RUST
    internal static int SelectionIndex(FrameGenerationMode mode) => RustCore.xeno_index(mode);
    internal static FrameGenerationMode FromSelection(int index) => RustCore.xeno_mode(index);
    internal static int Multiplier(FrameGenerationMode mode) => RustCore.xeno_multiplier(mode);
#else
    internal static int SelectionIndex(FrameGenerationMode mode) => Math.Max(0, Choices.IndexOf(mode));
    internal static FrameGenerationMode FromSelection(int index) =>
        (uint)index < Choices.Length ? Choices[index] : FrameGenerationMode.Off;

    internal static int Multiplier(FrameGenerationMode mode) => mode switch
    {
        FrameGenerationMode.FrameWarp => 1,
        FrameGenerationMode.Auto or FrameGenerationMode.Smooth2x or FrameGenerationMode.Rife2x or FrameGenerationMode.Dlss2x => 2,
        FrameGenerationMode.Rife3x or FrameGenerationMode.Dlss3x => 3,
        FrameGenerationMode.Dlss4x => 4,
        FrameGenerationMode.Dlss6x => 6,
        >= FrameGenerationMode.Vfg2x and <= FrameGenerationMode.Vfg8x => mode - FrameGenerationMode.Vfg2x + 2,
        FrameGenerationMode.VfgSmooth2x or FrameGenerationMode.VfgAuto => 2,
        _ => SelectionIndex(mode) + 1
    };
#endif
    internal static bool UsesVfg(FrameGenerationMode mode) => mode is >= FrameGenerationMode.Vfg2x and <= FrameGenerationMode.VfgAuto;
    internal static bool IsSmooth(FrameGenerationMode mode) => mode is FrameGenerationMode.Smooth2x or FrameGenerationMode.VfgSmooth2x;
    internal static bool UsesDlss(FrameGenerationMode mode) => mode is >= FrameGenerationMode.Dlss2x and <= FrameGenerationMode.Dlss6x;

    internal static int FitDisplay(long period, double refreshHz, int ceiling = MaximumMultiplier)
    {
#if XENO_RUST
        return RustCore.xeno_fit_display(period, refreshHz, ceiling);
#else
        double slots = period * refreshHz / 10_000_000;
        int best = 1;
        for (int factor = ceiling; factor >= 2; --factor)
        {
            double refreshes = slots / factor;
            if (refreshes < .99) continue;
            if (best == 1) best = factor;
            // An integer number of display refreshes avoids alternating short and long holds.
            if (Math.Abs(refreshes - Math.Round(refreshes)) <= .015) return factor;
        }
        return best;
#endif
    }

    internal static bool PromoteSmoothPair(long capturePeriod, long contentPeriod, long span) =>
        capturePeriod is >= 160_000 and <= 175_000 && Math.Abs(contentPeriod - 2 * capturePeriod) <= 5_000
            && span > contentPeriod * 5 / 4 && span <= contentPeriod * 7 / 4;
    internal static int PredictiveTarget(FrameGenerationMode mode) => mode switch
    { FrameGenerationMode.Predictive60 => 60, FrameGenerationMode.Predictive120 => 120, FrameGenerationMode.Predictive180 => 180, _ => 0 };
    internal static string WaitingStatus(FrameGenerationMode mode) => mode == FrameGenerationMode.Off ? "Off"
        : mode == FrameGenerationMode.FrameWarp ? "Frame Warp · estimates camera motion from recent video without waiting for the next frame"
        : PredictiveTarget(mode) > 0 || mode == FrameGenerationMode.RecoverGaps
            ? "Waiting for video · no frame buffering" : "Waiting for video · adds one frame of delay";
    internal static long GapRecoveryGrace(long period) => Math.Min(15_000, period / 8);
    internal static long GapRecoveryExpiry(long period) => period + Math.Min(80_000, period / 2);
    internal static long PredictionInterval(int target, double refreshHz, long contentPeriod)
    {
        if (target <= 0 || refreshHz <= 1 || contentPeriod is < 80_000 or > 700_000) return 0;
        long interval = (long)Math.Round(10_000_000 / Math.Min(target, refreshHz));
        return contentPeriod >= interval + interval / 4 ? interval : 0;
    }
    internal static bool CanGenerate(long period, double refreshHz, int width, int height, int multiplier) =>
#if XENO_RUST
        RustCore.xeno_can_generate(period, refreshHz, width, height, multiplier) != 0;
#else
        multiplier is >= 2 and <= MaximumMultiplier && period >= 80_000 && period <= 700_000 && refreshHz > 1 && 10_000_000.0 * multiplier / period <= refreshHz + Math.Max(1.1, refreshHz * .01) && width > 0 && height > 0 && (long)width * height <= 1920L * 1080;
#endif
    internal static bool Is60Hz(long period) => period is >= 160_000 and <= 175_000;
    internal static long Content30Period(long period) => Is60Hz(period) ? period * 2 : period;
    internal static bool IsHalfRateIntermediate(long time, long previous, long duration) =>
        Is60Hz(duration) && time > previous && time - previous < duration * 3 / 2;
    internal static long CadenceLead(long period, int multiplier, double analysisMs)
    {
#if XENO_RUST
        return RustCore.xeno_lead(period, multiplier, analysisMs);
#else
        // Leave room for the measured work and a small wake-up margin. Bound
        // the delay even when GPU initialization was unusually expensive.
        long maximum = Math.Clamp(period / (2 * multiplier), 10_000, 40_000);
        return (long)Math.Clamp(analysisMs * 10_000 + 2_500, 10_000, maximum);
#endif
    }


    internal static int HighRateFallbackMultiplier(long period, double refreshHz, bool synchronizedFullscreen)
    {
#if XENO_RUST
        return RustCore.xeno_fallback(period, refreshHz, synchronizedFullscreen ? 1 : 0);
#else
        if (!synchronizedFullscreen) return 3;
        double refreshesPerCapture = period * refreshHz / 10_000_000;
        bool Even(int multiplier)
        {
            double refreshes = refreshesPerCapture / multiplier;
            return refreshes >= .98 && Math.Abs(refreshes - Math.Round(refreshes)) < .02;
        }

        // For example, 120 FPS fills two refreshes per frame on a fixed 240 Hz display.
        return Even(2) && !Even(3) ? 2 : 3;
#endif
    }

    internal static long GameCadenceCorrection(long desired, long due, long period)
    {
        long error = desired - due;
        return Math.Abs(error) > period / 2 ? 0 : Math.Clamp(error / 8, -2_000, 2_000);
    }
    internal static bool ShouldPresentPhase(PresentationKind kind, bool intermediate, long pair, long lastGeneratedPair)
        => kind != PresentationKind.Repeated || !intermediate || pair == 0 || pair != lastGeneratedPair;

    internal static long PhaseTime(long start, long period, int step, int multiplier) => start + period * step / multiplier;
    internal static long PhaseExpiry(long due, long interval) => due + interval * 9 / 10 + 1;
    internal static int MissedPhases(long now, long due, long period, int multiplier)
    {
#if XENO_RUST
        return RustCore.xeno_missed(now, due, period, multiplier);
#else
        long interval = period / multiplier;
        long late = now - due;
        return now < PhaseExpiry(due, interval) ? 0 : (int)Math.Min(multiplier, (late + interval / 10) / interval);
#endif
    }
}

#if !XENO_RUST
// Count overwritten pending captures, not duplicate filtering, clock jitter,
// HDMI gaps or a deliberately low game frame rate.
internal struct GenerationDeliveryBudget
{
    int samples, replacements;
    internal bool Overloaded(bool replaced, long capturePeriod, long contentPeriod)
    {
        // A 30 FPS game carried in a 60 Hz stream deliberately replaces
        // packets between distinct images. They are not missed deadlines.
        if (capturePeriod != contentPeriod)
        {
            this = default;
            return false;
        }
        if (replaced) replacements++;
        if (++samples < 12) return false;
        bool overloaded = replacements >= 4;
        this = default;
        return overloaded;
    }
}

// Observe accepted presentations, since the monitor's advertised refresh
// does not guarantee that DXGI can sustain that rate on this output path.
internal struct HighRateCadence
{
    const long ObservationWindow = 5_000_000;
    long startedAt;
    int accepted, consecutiveShortWindows;
    internal bool NeedsLowerMultiplier => consecutiveShortWindows >= 2;

    internal static bool Eligible(long period) => period is >= 80_000 and <= 190_000;

    internal void Observe(long now, long period, int multiplier = 4)
    {
        if (NeedsLowerMultiplier) return;
        if (startedAt == 0) { startedAt = now; return; }
        accepted++;
        long elapsed = now - startedAt;
        if (elapsed < ObservationWindow) return;

        consecutiveShortWindows = accepted * (double)period < elapsed * .9 * multiplier
            ? consecutiveShortWindows + 1 : 0;
        startedAt = now;
        accepted = 0;
    }
}

internal sealed unsafe class FrameDeadlineWaiter : IDisposable
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeWaitHandle CreateWaitableTimerEx(nint attributes, string? name, uint flags, uint access);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint callback, nint argument, [MarshalAs(UnmanagedType.Bool)] bool resume);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForMultipleObjects(uint count, nint[] handles, [MarshalAs(UnmanagedType.Bool)] bool all, uint milliseconds);
    readonly SafeWaitHandle timer;
    readonly nint[] handles = new nint[2];
    public FrameDeadlineWaiter(AutoResetEvent signal)
    {
        timer = CreateWaitableTimerEx(0, null, 2, 0x100002);
        if (timer.IsInvalid) { int error = Marshal.GetLastWin32Error(); timer.Dispose(); throw new System.ComponentModel.Win32Exception(error); }
        handles[0] = signal.SafeWaitHandle.DangerousGetHandle(); handles[1] = timer.DangerousGetHandle();
    }
    public void WaitUntil(long deadline)
    {
        long due = Clock.Now - deadline;
        if (due >= 0) return;
        if (!SetWaitableTimer(timer, ref due, 0, 0, 0, false)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        uint result = WaitForMultipleObjects(2, handles, false, 20);
        if (result is not (0 or 1 or 258)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    public void Dispose() => timer.Dispose();
}
internal static unsafe class DisplayTiming
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct MonitorInfo
    { public uint Size; public int Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom; public uint Flags; public fixed char Device[32]; }
    [StructLayout(LayoutKind.Explicit, Size = 220)] struct DisplayMode
    { [FieldOffset(68)] public ushort Size; [FieldOffset(184)] public uint Frequency; }
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool GetMonitorInfo(nint monitor, MonitorInfo* info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode, ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool EnumDisplaySettings(string? device, int index, DisplayMode* mode);
    internal static double RefreshRateForDevice(string device)
    {
        var mode=new DisplayMode{Size=220};
        return EnumDisplaySettings(device,-1,&mode)&&mode.Frequency is >1 and <1000 ? mode.Frequency:0;
    }
    internal static double RefreshRate(nint window)
    {
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) }; var mode = new DisplayMode { Size = 220 };
        if (!GetMonitorInfo(MonitorFromWindow(window, 2), &info)) return 0;
        return EnumDisplaySettings(new string(info.Device), -1, &mode) && mode.Frequency is > 1 and < 1000 ? mode.Frequency : 0;
    }
}
#endif
