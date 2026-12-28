using System;
using System.Runtime.InteropServices;

namespace XenoCapture.Engine;

// Saved values enter this boundary as IDs. Controls receive row indices.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PlaybackChoices(int Resolution, int Bitrate, int Hud, int Regions, int Upscaler,
    int Generation, int Quality, int Flow, int Duplicates, int First, int Second, int Tier, int Level, int Model, int Profile)
{
    internal PlaybackChoices Rows(bool capped)
    {
#if XENO_RUST
        return RustCore.xeno_choices(this, capped ? 1 : 0);
#else
        return new(Math.Clamp(Resolution, 0, 3), Math.Clamp(Bitrate, 0, 3),
            Hud is >= 0 and <= 6 ? Hud : 0, Regions is >= 0 and <= 31 ? Regions : 0,
            Upscaler is >= 0 and <= (int)PreviewUpscaler.Dlaa ? Upscaler : 0,
            FrameGenerationPolicy.SelectionIndex((FrameGenerationMode)Generation),
            Quality is >= 0 and <= (int)MotionQuality.MediumLow ? Quality : 0,
            Flow switch { 720 => 1, 864 => 2, 1080 => 3, _ => 0 },
            Duplicates is >= 0 and <= 3 ? Duplicates : capped ? (int)DuplicateMode.HalfRate : (int)DuplicateMode.Automatic,
            Math.Max(0, Array.IndexOf(AiVideoSettings.Heights, First)),
            Math.Max(0, Array.IndexOf(AiVideoSettings.Heights, Second) - 2),
            Tier is >= 0 and <= 5 ? Tier : 1, Level is >= 1 and <= 4 ? Level - 1 : 2,
            Model is >= 0 and <= (int)VideoModel.Denoise ? Model : 0, Profile is >= 1 and <= 3 ? Profile : 0);
#endif
    }

    internal static MotionControls Controls(FrameGenerationMode mode, MotionQuality quality, bool restore,
        int hud, bool lite, DlssMotion motion)
    {
#if XENO_RUST
        return RustCore.xeno_controls(mode, quality, restore ? 1 : 0, hud, lite ? 1 : 0, motion == DlssMotion.Zero ? 1 : 0);
#else
        bool generating = mode is not (FrameGenerationMode.Off or FrameGenerationMode.RecoverGaps);
        bool dlss = FrameGenerationPolicy.UsesDlss(mode);
        bool rife = mode is FrameGenerationMode.Rife2x or FrameGenerationMode.Rife3x;
        bool vfg = FrameGenerationPolicy.UsesVfg(mode);
        int multiplier = FrameGenerationPolicy.Multiplier(mode);
        bool medium = quality is MotionQuality.Auto or MotionQuality.Medium or MotionQuality.MediumLow ||
            (quality == MotionQuality.HighMedium && (multiplier > 2 || mode == FrameGenerationMode.VfgAuto));
        MotionControls state = 0;
        if (generating || restore) state |= MotionControls.Hud;
        if (generating) state |= MotionControls.AutoHud;
        if (hud == 6) state |= MotionControls.Regions;
        if (vfg && medium) state |= MotionControls.Flow;
        if (dlss || rife || vfg) state |= MotionControls.Repair;
        if (!dlss || (lite && motion != DlssMotion.Zero)) state |= MotionControls.Refine;
        if (dlss) state |= MotionControls.Dlss;
        if (multiplier > 1 && !dlss && !rife) state |= MotionControls.Motion;
        if (multiplier > 1) state |= MotionControls.Warp;
        return state;
#endif
    }
}

[Flags]
internal enum MotionControls : uint
{
    Hud = 1, AutoHud = 2, Regions = 4, Flow = 8, Repair = 16, Refine = 32, Dlss = 64, Motion = 128, Warp = 256
}
