using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using XenoCapture.Engine;

namespace XenoCapture;

public partial class MainWindow
{
    static string OriginalSettings => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XenoCapture", "settings.json");
#if XENO_RUST
    static string SettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XenoCaptureRust", "settings.json");
#else
    static string SettingsPath => OriginalSettings;
#endif
    static string LegacySettingsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ArcCapture", "settings.json");

    void LoadSettings()
    {
        var settings = ReadPreferences(SettingsPath, File.Exists(OriginalSettings) ? OriginalSettings : LegacySettingsPath);
        if (settings != null) ApplyStartupPreferences(settings);
        UpdateFolderLabel();
    }

    void ApplyStartupPreferences(Preferences settings) =>
        ApplyPreferences(settings.PlaybackProfile == (int)PlaybackMode.Console30
            ? settings
            : settings with { Upscaling = (int)PreviewUpscaler.Standard, AiEnabled = false });

    static Preferences? ReadPreferences(string current, string legacy)
    {
        try
        {
#if XENO_RUST
            using var file = RustCore.LoadSettings(current, legacy);
#else
            using var file = new FileStream(File.Exists(current) ? current : legacy, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 64 * 1024) return null;
#endif
            using var reader = new StreamReader(file);
            return JsonSerializer.Deserialize<Preferences>(reader.ReadToEnd());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    static string? RecordingFolderFromPreferences(string? saved)
    {
        if (string.IsNullOrEmpty(saved) || !Path.IsPathFullyQualified(saved)) return null;
        try
        {
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(saved));
            string? parent = Path.GetDirectoryName(normalized);
            return parent != null && string.Equals(Path.GetFileName(normalized), "ARC Capture", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(parent, "Xeno Capture")
                : normalized;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    void ApplyDlssScaling(DlssSettings dlss)
    {
        DlssPrescale.SelectedValue = dlss.Prescale;
        DlssScalingMotion.SelectedIndex = (int)dlss.ScalingMotion;
        DlssModel.SelectedIndex = dlss.Model;
        DlssTarget.SelectedIndex = dlss.Target;
        DlssQuality.SelectedIndex = dlss.Quality;
    }

    void ApplyPreferences(Preferences settings)
    {
        var rows = new PlaybackChoices(settings.Resolution, settings.Bitrate, settings.HudArea, settings.HudRegions,
            settings.Upscaling, settings.Interpolation, settings.MotionQuality, settings.MediumFlowHeight,
            settings.DuplicateFrames, settings.AiResolution, settings.SecondHeight, settings.SecondModel,
            settings.AiQuality, settings.AiModel, settings.PlaybackProfile).Rows(settings.Capped30Game);
        PlaybackProfile.SelectedIndex = (int)PlaybackMode.Custom;
        ApplyTheme(settings.LightTheme);
        SoundsToggle.IsChecked = settings.InterfaceSounds;
        MotionToggle.IsChecked = settings.InterfaceMotion;
        fullscreenDisplayDevice = settings.FullscreenDisplayDevice;
        FullscreenEdgeSmoothing.IsChecked = settings.FullscreenEdgeSmoothing;
        if (IsLoaded) RefreshFullscreenDisplays();
        folder = RecordingFolderFromPreferences(settings.Folder) ?? folder;
        preferredVideo = settings.Video;
        preferredAudio = settings.Audio;
        OutputResolution.SelectedIndex = rows.Resolution;
        Bitrate.SelectedIndex = rows.Bitrate;
        Sharpness.Value = Math.Clamp(settings.Sharpness, 0, 1);
        EffectStrength.Value = Math.Clamp(settings.EffectStrength, 0, 1);
        var dlss = DlssSettings.Validate(settings.DlssModel, settings.DlssTarget, settings.DlssQuality,
            settings.DlssScalingMotion, settings.DlssGenerationMotion, settings.DlaaTarget, settings.DlssPrescale);
        ApplyDlssScaling(dlss);
        DlssGenerationMotion.SelectedIndex = (int)dlss.GenerationMotion;
        DlaaTarget.SelectedIndex = dlss.DlaaTarget;
        DlssLite.IsChecked = settings.DlssLite;
        RefineEdges.IsChecked = settings.RefineEdges;
        RepairBorders.IsChecked = settings.RepairBorders;
        ReduceFlicker.IsChecked = settings.ReduceFlicker;
        HudArea.SelectedIndex = rows.Hud;
        int regions = rows.Regions;
        HudCenter.IsChecked = (regions & 1) != 0;
        HudUpperLeft.IsChecked = (regions & 2) != 0;
        HudUpperRight.IsChecked = (regions & 4) != 0;
        HudLowerLeft.IsChecked = (regions & 8) != 0;
        HudLowerRight.IsChecked = (regions & 16) != 0;
        RestoreHud.IsChecked = settings.RestoreHud;
        ProtectHudText.IsChecked = settings.ProtectHudText;
        HoldSubtitles.IsChecked = settings.HoldSubtitles;
        AutoHud.IsChecked = settings.AutoHud;
        SmartSr.IsChecked = settings.SmartSr;
        PreviewUpscaling.SelectedIndex = rows.Upscaler;
        PreviewFrameGeneration.SelectedIndex = rows.Generation;
        FrameWarpToggle.IsChecked = settings.WarpWithGeneration;
        MotionQualityChoice.SelectedIndex = rows.Quality;
        VfgFlowChoice.SelectedIndex = rows.Flow;
        DuplicateFrames.SelectedIndex = rows.Duplicates;
        SourcePacingToggle.IsChecked = settings.SmoothSourcePacing;
        SteadyFullscreenPacingToggle.IsChecked = settings.SteadyFullscreenPacing;
        AiVideoResolution.SelectedIndex = rows.First;
        AiPrescale.SelectedValue = AiVideoSettings.ValidPrescale(settings.AiPrescale);
        SecondResolution.SelectedIndex = rows.Second;
        SecondModel.SelectedIndex = rows.Tier;
        AiVideoQuality.SelectedIndex = rows.Level;
        StreamingQuality.SelectedIndex = settings.AiQuality == 4 ? 1 : 0;
        AiModel.SelectedIndex = rows.Model;
        AiVideoToggle.IsChecked = settings.AiEnabled;
        PlaybackProfile.SelectedIndex = rows.Profile;
        UpdateFolderLabel();
    }
    Preferences CurrentPreferences()
    {
        var aiVideo = SelectedAiVideo;
        var dlss = beforeConsole?.Dlss ?? SelectedDlss;
        var motion = manualMotion ?? CurrentMotion;
        return new Preferences(
            Folder: folder,
            Video: (VideoDevices.SelectedItem as CaptureDevice)?.Id,
            Audio: (AudioDevices.SelectedItem as CaptureDevice)?.Id,
            Resolution: OutputResolution.SelectedIndex,
            Bitrate: Bitrate.SelectedIndex,
            Sharpness: Sharpness.Value,
            EffectStrength: beforeConsole?.Strength ?? EffectStrength.Value,
            Upscaling: (int)(beforeConsole?.Upscaler ?? previewBeforePhone?.Upscaler ?? SelectedUpscaler),
            Interpolation: (int)motion.Generation,
            WarpWithGeneration: beforeConsole?.Warp ?? FrameWarpToggle.IsChecked == true,
            MotionQuality: (int)SelectedMotionQuality,
            MediumFlowHeight: SelectedMediumFlow,
            DlssModel: dlss.Model, DlssTarget: dlss.Target, DlssQuality: dlss.Quality,
            DlaaTarget: dlss.DlaaTarget, DlssPrescale: dlss.Prescale,
            DlssLite: DlssLite.IsChecked == true,
            RefineEdges: RefineEdges.IsChecked == true, RepairBorders: RepairBorders.IsChecked == true,
            ReduceFlicker: ReduceFlicker.IsChecked == true,
            HudArea: HudArea.SelectedIndex, HoldSubtitles: HoldSubtitles.IsChecked == true,
            HudRegions: SelectedHudRegions, RestoreHud: RestoreHud.IsChecked == true,
            ProtectHudText: ProtectHudText.IsChecked == true,
            SecondHeight: aiVideo.SecondHeight, SecondModel: SecondModel.SelectedIndex,
            DlssScalingMotion: (int)dlss.ScalingMotion, DlssGenerationMotion: (int)dlss.GenerationMotion,
            DuplicateFrames: (int)motion.Duplicates,
            AiEnabled: beforeConsole?.AiEnabled ?? previewBeforePhone?.AiEnabled ?? aiVideo.Enabled,
            AiResolution: aiVideo.OutputHeight,
            AiQuality: aiVideo.Quality,
            AiModel: (int)aiVideo.Model,
            AiPrescale: aiVideo.Prescale,
            AutoHud: AutoHud.IsChecked == true, SmartSr: aiVideo.Smart,
            LightTheme: lightTheme,
            InterfaceSounds: SoundsToggle.IsChecked == true,
            InterfaceMotion: MotionToggle.IsChecked == true,
            FullscreenDisplayDevice: fullscreenDisplayDevice,
            FullscreenEdgeSmoothing: beforeConsole?.EdgeSmoothing ?? FullscreenEdgeSmoothing.IsChecked == true,
            SmoothSourcePacing: motion.Sync,
            SteadyFullscreenPacing: motion.Steady,
            PlaybackProfile: ResumeConsoleAfterPhone ? (int)PlaybackMode.Console30 : PlaybackProfile.SelectedIndex);
    }

    // Apply controls immediately, then commit a burst of edits in one atomic write.
    // The closing handler flushes synchronously before releasing the UI.
    readonly System.Windows.Threading.DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    string? preferenceFile;

    void SaveSettings()
    {
        if (preferenceFile == null || closing) return;
        saveTimer.Stop();
        saveTimer.Start();
    }

    void FlushSettings()
    {
        saveTimer.Stop();
        if (preferenceFile == null) return;
        try
        {
#if XENO_RUST
            RustCore.SaveSettings(preferenceFile, JsonSerializer.SerializeToUtf8Bytes(CurrentPreferences()));
#else
            string directory = Path.GetDirectoryName(preferenceFile)!;
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, Path.GetRandomFileName());
            bool created = false;
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    JsonSerializer.Serialize(file, CurrentPreferences());
                }
                File.Move(temporary, preferenceFile, overwrite: true);
                created = false;
            }
            finally { if (created) File.Delete(temporary); }
#endif
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save Xeno Capture preferences ({0}).", error.GetType().Name);
        }
    }
    void UpdateFolderLabel() { FolderLabel.Text = folder; FolderLabel.ToolTip = folder; }
    sealed record Preferences(string Folder, string? Video, string? Audio, int Resolution, int Bitrate, double Sharpness,
        int Upscaling = 0, int Interpolation = 0, bool Capped30Game = false, bool AiEnabled = false, int AiResolution = 0,
        int AiQuality = 3, bool LightTheme = false, bool InterfaceSounds = true, bool InterfaceMotion = true,
        string? FullscreenDisplayDevice = null, bool FullscreenEdgeSmoothing = true, bool SmoothSourcePacing = true,
        bool SteadyFullscreenPacing = false, int MotionQuality = 0, int DlssModel = 0, int DlssTarget = 0,
        int DlssQuality = 0, bool DlssLite = false, int DlssScalingMotion = 1, int DlssGenerationMotion = 0,
        int DlaaTarget = 0, int DlssPrescale = 0, bool RefineEdges = true,
        bool RepairBorders = false, bool ReduceFlicker = false, int AiModel = 0, double EffectStrength = 1, int AiPrescale = 0,
        int SecondHeight = 0, int SecondModel = 1, int HudArea = 0, bool HoldSubtitles = false,
        int MediumFlowHeight = 540, bool AutoHud = false, bool SmartSr = false,
        int HudRegions = 0, bool RestoreHud = false, int DuplicateFrames = -1, int PlaybackProfile = 0,
        bool ProtectHudText = true, bool WarpWithGeneration = false);
}
