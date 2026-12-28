using System;
namespace XenoCapture.Engine;
internal enum VideoModel { Standard, HighBitrate, Streaming, Deblur, Denoise, Game }

internal sealed record AiVideoSettings(bool Enabled = false, int OutputHeight = 0, int Quality = 3,
    VideoModel Model = VideoModel.Standard, int Prescale = 0, int SecondHeight = 0, int SecondQuality = 2,
    bool SecondStreaming = false, bool Smart = false)
{
    internal static readonly AiVideoSettings Off = new();
    internal static readonly int[] Heights = [0, 720, 1080, 1440, 2160, 2880, 3456, 4032, 4320];
#if XENO_RUST
    internal static int ValidPrescale(int value) => RustCore.xeno_prescale(value);
    internal static (int Width, int Height) InputSize(int w, int h, int prescale) => RustCore.xeno_input(new(w, h), prescale).Pair;
    internal static AiVideoSettings Validate(AiVideoSettings value) => RustCore.ValidateAi(value);
#else
    internal static int ValidPrescale(int value) => value is >= 0 and <= 4 or >= 50 and <= 90 ? value : 0;
    internal static (int Width, int Height) InputSize(int w, int h, int prescale)
    {
        int height = prescale switch { 1 => 720, 2 => 900, 3 => 1080, 4 => 1440, _ => 0 };
        double scale = height > 0
            ? Math.Min(height / (double)Math.Min(w, h), height * 16.0 / (9 * Math.Max(w, h)))
            : prescale / 100.0;
        if (scale <= 0 || scale >= 1) return (w, h);
        int Even(int dimension) => Math.Max(2, (int)(dimension * scale + 1e-6) & ~1);
        return (Even(w), Even(h));
    }
    internal static AiVideoSettings Validate(AiVideoSettings value)
    {
        int quality = value.Quality is >= 1 and <= 4 ? value.Quality : 3;
        var model = value.Model is >= VideoModel.Standard and <= VideoModel.Game ? value.Model : VideoModel.Standard;
        if (model == VideoModel.Streaming) quality = quality <= 2 ? 2 : 4;
        int height = Array.IndexOf(Heights, value.OutputHeight) >= 0 ? value.OutputHeight : 0;
        int prescale = ValidPrescale(value.Prescale);
        int second = Array.IndexOf(Heights, value.SecondHeight) >= 3 ? value.SecondHeight : 0;
        int tier = value.SecondQuality is >= 1 and <= 4 ? value.SecondQuality : 2;
        if (value.SecondStreaming) tier = tier <= 2 ? 2 : 4;
        return quality == value.Quality && model == value.Model && height == value.OutputHeight && prescale == value.Prescale
            && second == value.SecondHeight && tier == value.SecondQuality
            ? value : new(value.Enabled, height, quality, model, prescale, second, tier, value.SecondStreaming, value.Smart);
    }
#endif
    internal bool DoubleSr => SecondHeight > 0 && !NativeOnly;
    internal bool SmartActive => Enabled && !DoubleSr &&
        (Model == VideoModel.Standard && Smart || Model == VideoModel.Game && Prescale == 0);
    internal uint SecondLevel => (uint)((SecondStreaming ? 19 : 15) + SecondQuality);
    internal bool NativeOnly => Model is VideoModel.Deblur or VideoModel.Denoise;
    internal uint Level => (uint)(Model switch
    {
        VideoModel.HighBitrate => 15 + Quality,
        VideoModel.Streaming => 19 + Quality,
        VideoModel.Deblur => 11 + Quality,
        VideoModel.Denoise => 7 + Quality,
        _ => Quality
    });
    internal string QualityName => Quality switch { 1 => "Performance", 2 => "Balanced", 4 => "Ultra", _ => "High" };
    internal (int Width,int Height) Target(int sw,int sh,double viewportWidth,double viewportHeight)
    {
        if (NativeOnly) return (sw, sh);
        // Give soft, native-size feeds a real reconstruction pass even when
        // their capture size already fills the display. Manual targets win.
        if (Model == VideoModel.Game && OutputHeight == 0 && !DoubleSr)
        {
            double scale = Math.Min(2, Math.Min(2560.0 / sw, 1440.0 / sh));
            viewportWidth = Math.Max(viewportWidth, sw * scale);
            viewportHeight = Math.Max(viewportHeight, sh * scale);
        }
        return Fit(sw, sh, OutputHeight, viewportWidth, viewportHeight);
    }
    internal static (int Width, int Height) Fit(int sw, int sh, int height, double viewportWidth = 0, double viewportHeight = 0)
    {
#if XENO_RUST
        return RustCore.xeno_target(new(sw, sh), height, viewportWidth, viewportHeight).Pair;
#else
        double bw=height==0?viewportWidth:height*16.0/9,bh=height==0?viewportHeight:height;
        // Fit the source aspect ratio inside the requested output. Never reduce source detail.
        double factor=Math.Max(1,Math.Min(bw/sw,bh/sh));
        return(Math.Max(sw,(int)Math.Round(sw*factor)),Math.Max(sh,(int)Math.Round(sh*factor)));
#endif
    }
}
