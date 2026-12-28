namespace XenoCapture.Engine;

// These bits are shared with FrameInterpolation.hlsl.
[System.Flags]
internal enum FrameRepair : uint
{
    None = 0,
    Refine = 32,
    Borders = 64,
    Flicker = 128,
    HudCenter = 256,
    HudTopLeft = 512,
    HudTopRight = 768,
    HudBottomLeft = 1024,
    HudBottomRight = 1280,
    HudMask = 1792,
    Subtitles = 2048,
    AutoHud = 4096,
    HudRegions = 31 << 13,
    Text = 1 << 18,
    FixedAreas = HudMask | Subtitles | HudRegions
}

// Persisted by value. Mixed settings name the central phase first.
internal enum MotionQuality
{
    Auto = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    HighMedium = 4,
    HighLow = 5,
    MediumLow = 6
}

internal static class MotionQualityPolicy
{
    internal static MotionQuality ForPhase(MotionQuality quality, int step, int multiplier)
    {
#if XENO_RUST
        return RustCore.xeno_quality(quality, step, multiplier);
#else
        // The middle is farthest from the real frames. Break ties in favor
        // of the later phase (for example 2/3 at 3×), so only one gets priority.
        bool central = step == (multiplier + 1) / 2;
        return quality switch
        {
            MotionQuality.HighMedium => central ? MotionQuality.High : MotionQuality.Medium,
            MotionQuality.HighLow => central ? MotionQuality.High : MotionQuality.Low,
            MotionQuality.MediumLow => central ? MotionQuality.Medium : MotionQuality.Low,
            MotionQuality.Low or MotionQuality.Medium or MotionQuality.High => quality,
            _ => MotionQuality.Auto
        };
#endif
    }
}
