using System.Runtime.InteropServices;
using System.Globalization;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Playback(int Multiplier, int Target, int Recovery, int Warp, int Pace, int Steady, int Refresh);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Selection(int Factor, int Active, int Reset, int Reduce);
    [DllImport(Library)] internal static extern Playback xeno_playback(FrameGenerationMode mode, int sync, int steady,
        int fullscreen, int animating, int available);
    [DllImport(Library)] internal static extern long xeno_prediction(long period, double hz, int target, int recovery, int warp);
    [DllImport(Library)] internal static extern Selection xeno_select(FrameGenerationMode mode, long period, double hz,
        int width, int height, int ready, int changed, int overloaded);
    [DllImport(Library)] internal static extern PlaybackChoices xeno_choices(in PlaybackChoices saved, int capped);
    [DllImport(Library)] internal static extern MotionControls xeno_controls(FrameGenerationMode mode, MotionQuality quality,
        int restore, int hud, int lite, int zeroMotion);
    [DllImport(Library)] internal static extern int xeno_index(FrameGenerationMode mode);
    [DllImport(Library)] internal static extern FrameGenerationMode xeno_mode(int index);
    [DllImport(Library)] internal static extern int xeno_multiplier(FrameGenerationMode mode);
    [DllImport(Library)] internal static extern MotionQuality xeno_quality(MotionQuality quality, int step, int multiplier);
    [DllImport(Library)] internal static extern int xeno_fit_display(long period, double hz, int ceiling);
    [DllImport(Library)] internal static extern int xeno_can_generate(long period, double hz, int width, int height, int multiplier);
    [DllImport(Library)] internal static extern int xeno_fallback(long period, double hz, int sync);
    [DllImport(Library)] internal static extern long xeno_lead(long period, int multiplier, double analysisMs);
    [DllImport(Library)] internal static extern int xeno_missed(long now, long due, long period, int multiplier);
    [DllImport(Library)] internal static extern int xeno_load(ref GenerationDeliveryBudget state, int replaced, long capture, long content);
    [DllImport(Library)] internal static extern void xeno_rate(ref HighRateCadence state, long now, long period, int factor);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Size(int Width, int Height)
    {
        internal (int Width, int Height) Pair => (Width, Height);
    }
    [DllImport(Library)] internal static extern Size xeno_input(Size source, int prescale);
    [DllImport(Library)] internal static extern Size xeno_target(Size source, int height, double vw, double vh);
    [DllImport(Library)] internal static extern Size xeno_ngx_target(Size source, Size fit, int target, int dlaa);
    [DllImport(Library)] internal static extern int xeno_prescale(int value);
    [DllImport(Library)] static extern void xeno_dlss(int* settings);
    [DllImport(Library)] static extern void xeno_ai(int* settings);

    internal static DlssSettings ValidateDlss(int model, int target, int quality, int scaling, int generation, int dlaa, int prescale)
    {
        int* s = stackalloc int[7] { model, target, quality, scaling, generation, dlaa, prescale };
        xeno_dlss(s);
        return new(s[0], s[1], s[2], (DlssMotion)s[3], (DlssMotion)s[4], s[5], s[6]);
    }
    internal static AiVideoSettings ValidateAi(AiVideoSettings v)
    {
        int* s = stackalloc int[7] { v.OutputHeight, v.Quality, (int)v.Model, v.Prescale, v.SecondHeight, v.SecondQuality, v.SecondStreaming ? 1 : 0 };
        xeno_ai(s);
        return s[0] == v.OutputHeight && s[1] == v.Quality && s[2] == (int)v.Model && s[3] == v.Prescale
            && s[4] == v.SecondHeight && s[5] == v.SecondQuality ? v
            : new(v.Enabled, s[0], s[1], (VideoModel)s[2], s[3], s[4], s[5], v.SecondStreaming, v.Smart);
    }

    [DllImport(Library)] internal static extern int xeno_plane(PixelLayout layout, int width, int height, int stride, uint length, out MediaCaptureBackend.VideoCopyLayout plane);
    [DllImport(Library)] internal static extern int xeno_copy(MediaCaptureBackend.VideoCopyLayout plane, nint src, uint length, byte* dst, int size);
    internal enum QueueAction { Accept, Ignore, Drop, Stop }
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct Profile(int Size, int Fps, int Mbps);
    [DllImport(Library)] static extern Profile xeno_phone(AndroidPreviewProfile profile);
    internal static (string Size, string? Fps, string Bitrate) Phone(AndroidPreviewProfile profile)
    {
        var p = xeno_phone(profile);
        return (p.Size.ToString(CultureInfo.InvariantCulture), p.Fps == 0 ? null : p.Fps.ToString(CultureInfo.InvariantCulture),
            p.Mbps.ToString(CultureInfo.InvariantCulture) + "M");
    }
}

[StructLayout(LayoutKind.Sequential, Size = 8)]
internal struct GenerationDeliveryBudget
{
    internal bool Overloaded(bool replaced, long capturePeriod, long contentPeriod) =>
        RustCore.xeno_load(ref this, replaced ? 1 : 0, capturePeriod, contentPeriod) != 0;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
internal struct HighRateCadence
{
    [FieldOffset(12)] int shortWindows;
    internal bool NeedsLowerMultiplier => shortWindows >= 2;
    internal static bool Eligible(long period) => period is >= 80_000 and <= 190_000;
    internal void Observe(long now, long period, int multiplier = 4) => RustCore.xeno_rate(ref this, now, period, multiplier);
}
