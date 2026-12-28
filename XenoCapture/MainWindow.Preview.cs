using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using XenoCapture.Engine;
using XenoCapture.UI;

namespace XenoCapture;

public partial class MainWindow
{
    Direct3DHost NewPreview()
    {
        var host = new Direct3DHost(previewRenderer)
        {
            Sharpness = Sharpness.Value,
            EffectStrength = (float)EffectStrength.Value,
            Upscaler = SelectedUpscaler,
            Dlss = SelectedDlss,
            FrameGeneration = SelectedFrameGeneration,
            WarpWithGeneration = SelectedFrameWarp,
            MotionQuality = SelectedMotionQuality,
            MediumFlowHeight = SelectedMediumFlow,
            Repair = SelectedRepair,
            RestoreHud = RestoreHud.IsChecked == true,
            ProtectHudText = ProtectHudText.IsChecked == true,
            LiteGeneration = DlssLite.IsChecked == true,
            SmoothSourcePacing = SelectedSourcePacing,
            Duplicates = SelectedDuplicates,
            AiVideo = SelectedAiVideo
        };

        host.FramePresented += _ => Interlocked.Increment(ref presentedFrames);
        host.Failed += error =>
        {
            if (!discoverHardware) DiagnosticPreviewError = error;
            int session = sessions.Generation;
            PostUi(async () =>
            {
                if (!sessions.IsCurrent(session) || !ReferenceEquals(activePreview, host)) return;
                await Disconnect();
                if (!closing) SetStatus("Direct3D preview failed: " + FriendlyError(error), true);
            });
        };
        host.ExitRequested += () =>
        {
            int session = sessions.Generation;
            PostUi(async () =>
            {
                if (sessions.IsCurrent(session) && ReferenceEquals(activePreview, host))
                    await ToggleFullscreen();
            });
        };
        return host;
    }
    void UpdateMetrics(object? sender, EventArgs e)
    {
        RefreshPhoneVolume();
        if (Connected) UpdatePlaybackStatus();
        long now = Clock.Now;
        double seconds = Math.Max(.001, (now - previousMetricTime) / 10_000_000.0);
        previousMetricTime = now;

        long count = Interlocked.Read(ref receivedFrames);
        double fps = (count - previousFrames) / seconds;
        previousFrames = count;
        double age = lastFrameAt == 0 ? 0 : Math.Max(0, (Clock.Now - lastFrameAt) / 10000.0);

        long shown = Interlocked.Read(ref presentedFrames);
        double displayFps = (shown - previousPresented) / seconds;
        previousPresented = shown;

        var metricHost = activePreview;
        long generated = metricHost?.GeneratedPresentations ?? 0;
        double generatedFps = ReferenceEquals(metricHost, previousMetricHost)
            ? Math.Max(0, generated - previousGenerated) / seconds : 0;
        previousMetricHost = metricHost;
        previousGenerated = generated;
        Metrics.Text = Connected ? $"{displayFps:0} fps shown  ·  {generatedFps:0} generated  ·  {fps:0} input" : "— fps shown  ·  — fps input";

        if (Connected && !phoneWindowPreview && lastFrameAt > 0 && age > 2500)
            SetStatus("No recent video frames. Check the HDMI signal and input device.", true);
        double l = Clock.Now - Interlocked.Read(ref lastAudioAt) < 1_000_000 ? Volatile.Read(ref peakL) : 0;
        double r = Clock.Now - Interlocked.Read(ref lastAudioAt) < 1_000_000 ? Volatile.Read(ref peakR) : 0;
        LeftMeter.Value = Meter(l); RightMeter.Value = Meter(r); LeftDb.Text = Db(l); RightDb.Text = Db(r);
        if (recorder != null) { var elapsed = TimeSpan.FromTicks(Clock.Now - recordedAt); RecordTime.Text = $"● REC  {elapsed:hh\\:mm\\:ss}"; }
    }
    static double Meter(double v) => v < 0.001 ? 0 : Math.Clamp((20 * Math.Log10(v) + 60) / 60, 0, 1);
    static string Db(double v) => v < 0.001 ? "−∞ dB" : $"{20 * Math.Log10(v):0} dB";

    FrameGenerationMode SelectedFrameGeneration => SelectedDuplicates == DuplicateMode.OriginalsOnly
        ? FrameGenerationMode.Off : ConfiguredFrameGeneration;
    FrameGenerationMode ConfiguredFrameGeneration => diagnosticFrameGenerationOverride ??
        FrameGenerationPolicy.FromSelection(PreviewFrameGeneration?.SelectedIndex ?? 0);

    enum PlaybackMode { Custom, Instant, Balanced, Smooth, Console30 }
    readonly record struct MotionSettings(FrameGenerationMode Generation, DuplicateMode Duplicates, bool Sync, bool Steady);
    MotionSettings? manualMotion;
    MotionSettings CurrentMotion => new(ConfiguredFrameGeneration, SelectedDuplicates, SelectedSourcePacing, SelectedSteadyFullscreenPacing);

    void PlaybackProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ManualTiming == null || PlaybackProfile.SelectedIndex < 0) return;
        var profile = (PlaybackMode)PlaybackProfile.SelectedIndex;
        bool custom = profile == PlaybackMode.Custom;
        // Snapshot once. Cycling between presets must never replace the user's choices.
        var settings = manualMotion ?? CurrentMotion;
        manualMotion = custom ? null : settings;
        if (!custom)
#if XENO_RUST
        {
            var preset = RustCore.xeno_preset((int)profile);
            settings = new(preset.Generation, preset.Duplicates, preset.Sync != 0, preset.Steady != 0);
        }
#else
            settings = profile == PlaybackMode.Console30
                ? new(FrameGenerationMode.Vfg2x, DuplicateMode.HalfRate, true, false)
                : new(FrameGenerationMode.Off, profile == PlaybackMode.Instant ? DuplicateMode.Off : DuplicateMode.Automatic,
                    profile != PlaybackMode.Instant, profile == PlaybackMode.Smooth);
#endif

        PreviewFrameGeneration.SelectedIndex = FrameGenerationPolicy.SelectionIndex(settings.Generation);
        DuplicateFrames.SelectedIndex = (int)settings.Duplicates;
        SourcePacingToggle.IsChecked = settings.Sync;
        SteadyFullscreenPacingToggle.IsChecked = settings.Steady;
        SetConsoleOverrides(profile == PlaybackMode.Console30);
        ManualTiming.IsEnabled = custom;
        PreviewFrameGeneration.IsEnabled = custom && settings.Duplicates != DuplicateMode.OriginalsOnly;
        ProfileHint.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        ProfileHint.Text = profile switch
        {
            PlaybackMode.Instant => "Sync off. Tearing is possible. Choose Custom to edit motion.",
            PlaybackMode.Balanced => "Sync on. Early frames may wait up to 2 ms. Choose Custom to edit motion.",
            PlaybackMode.Smooth => "Fullscreen can hold early frames up to 13.5 ms. Choose Custom to edit motion.",
            PlaybackMode.Console30 => "For 30 FPS games on a 60 FPS feed. Display sync on · DLSS M · Zero vectors. Choose Custom to restore your settings.",
            _ => ""
        };
        UpdateOptionSummaries();
        if (IsLoaded) SaveSettings();
    }

    // Only the console preset owns picture controls. Keep the original values
    // separate so a save during playback never makes the overrides permanent.
    sealed record ConsoleSettings(bool AiEnabled, PreviewUpscaler Upscaler, DlssSettings Dlss,
        bool EdgeSmoothing, bool Warp, double Strength);
    ConsoleSettings? beforeConsole;

    void SetConsoleOverrides(bool active)
    {
        if (active == (beforeConsole != null)) return;
        var settings = beforeConsole ?? new ConsoleSettings(SelectedAiVideo.Enabled, SelectedUpscaler,
            SelectedDlss, FullscreenEdgeSmoothing.IsChecked == true, FrameWarpToggle.IsChecked == true, EffectStrength.Value);
        beforeConsole = active ? settings : null;
        if (active)
            settings = new(false, PreviewUpscaler.Dlss, new DlssSettings(Model: 1, ScalingMotion: DlssMotion.Zero),
                EdgeSmoothing: false, Warp: false, Strength: 1);

        FrameWarpToggle.IsChecked = settings.Warp;
        FullscreenEdgeSmoothing.IsChecked = settings.EdgeSmoothing;
        EffectStrength.Value = settings.Strength;
        ApplyDlssScaling(settings.Dlss);
        PreviewUpscaling.SelectedIndex = (int)settings.Upscaler;
        AiVideoToggle.IsChecked = settings.AiEnabled;
        FrameWarpToggle.IsEnabled = AiVideoToggle.IsEnabled = DlssControls.IsEnabled = EffectStrengthControls.IsEnabled = !active;
        UpdateUpscalingStatus();
    }

    void FrameGenerationChanged(object sender, SelectionChangedEventArgs e) => ApplyFrameGeneration();

    bool CanCombineWarp => FrameGenerationPolicy.Multiplier(SelectedFrameGeneration) > 1;
    bool SelectedFrameWarp => CanCombineWarp && FrameWarpToggle?.IsChecked == true;

    void FrameWarpChanged(object sender, RoutedEventArgs e)
    {
        if (embeddedPreview != null) embeddedPreview.WarpWithGeneration = SelectedFrameWarp;
        if (IsLoaded) SaveSettings();
    }

    void OpenGpuSetup(object sender, RoutedEventArgs e)
    {
        var dialog = new GpuSetupDialog(lightTheme) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Installed && !closing) embeddedPreview.RequestVfxRetry();
    }

    void OpenVfxSetup(object sender, RoutedEventArgs e)
    {
        var dialog = new VfxSetupDialog(lightTheme) { Owner = this };
        dialog.ShowDialog();
        if (closing) return;
        UpdateVfgSetupButton();
        if (!dialog.Verified) return;
        embeddedPreview.RequestVfxRetry();
    }

    void UpdateVfgSetupButton()
    {
#if XENO_OPEN_RUNTIME
        GpuSetupButton.Visibility = Visibility.Visible;
#endif
        VfgSetupButton.Content = VfxRuntime.HasPackage ? "VFG setup" : "Install VFG";
    }

    MotionQuality SelectedMotionQuality => MotionQualityChoice?.SelectedIndex is >= 0 and <= (int)MotionQuality.MediumLow
        ? (MotionQuality)MotionQualityChoice.SelectedIndex : MotionQuality.Auto;

    int SelectedMediumFlow => VfgFlowChoice?.SelectedIndex switch { 1 => 720, 2 => 864, 3 => 1080, _ => 540 };

    void MotionQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateRepairOptions();
        if (embeddedPreview != null) embeddedPreview.MediumFlowHeight = SelectedMediumFlow;
        if (embeddedPreview != null) embeddedPreview.MotionQuality = SelectedMotionQuality;
        if (IsLoaded) SaveSettings();
    }

    void GenerationCostChanged(object sender, RoutedEventArgs e)
    {
        bool lite = DlssLite.IsChecked == true;
        UpdateRepairOptions();
        if (embeddedPreview != null) embeddedPreview.LiteGeneration = lite;
        if (IsLoaded) SaveSettings();
    }

    int SelectedHudRegions => (HudCenter?.IsChecked == true ? 1 : 0) |
        (HudUpperLeft?.IsChecked == true ? 2 : 0) | (HudUpperRight?.IsChecked == true ? 4 : 0) |
        (HudLowerLeft?.IsChecked == true ? 8 : 0) | (HudLowerRight?.IsChecked == true ? 16 : 0);

    FrameRepair SelectedRepair =>
        (RefineEdges?.IsChecked == true ? FrameRepair.Refine : 0) |
        (RepairBorders?.IsChecked == true ? FrameRepair.Borders : 0) |
        (ReduceFlicker?.IsChecked == true ? FrameRepair.Flicker : 0) |
        (AutoHud?.IsChecked == true ? FrameRepair.AutoHud : 0) |
        (FrameRepair)(HudArea?.SelectedIndex == 6 ? SelectedHudRegions << 13 : Math.Max(0, HudArea?.SelectedIndex ?? 0) << 8) |
        (HoldSubtitles?.IsChecked == true ? FrameRepair.Subtitles : 0);

    void FrameRepairChanged(object sender, RoutedEventArgs e)
    {
        UpdateHudOptions(CurrentControls);
        void Apply(Direct3DHost? host)
        {
            if (host == null) return;
            host.Repair = SelectedRepair;
            host.RestoreHud = RestoreHud?.IsChecked == true;
            host.ProtectHudText = ProtectHudText?.IsChecked == true;
        }
        Apply(embeddedPreview);
        UpdateOptionSummaries();
        if (IsLoaded) SaveSettings();
    }

    MotionControls CurrentControls => PlaybackChoices.Controls(SelectedFrameGeneration, SelectedMotionQuality,
        RestoreHud?.IsChecked == true, HudArea?.SelectedIndex ?? 0, DlssLite?.IsChecked == true, SelectedDlss.GenerationMotion);

    static Visibility ShowControl(MotionControls flags, MotionControls option) =>
        (flags & option) != 0 ? Visibility.Visible : Visibility.Collapsed;

    void UpdateHudOptions(MotionControls controls)
    {
        if (HudOptions == null || PreviewFrameGeneration == null) return;
        HudOptions.Visibility = ShowControl(controls, MotionControls.Hud);
        if (AutoHud != null) AutoHud.Visibility = ShowControl(controls, MotionControls.AutoHud);
        if (HudRegions != null) HudRegions.Visibility = ShowControl(controls, MotionControls.Regions);
    }

    void UpdateRepairOptions() => UpdateRepairOptions(CurrentControls);

    void UpdateRepairOptions(MotionControls controls)
    {
        if (FrameRepairOptions == null || RefineEdges == null) return;
        if (VfgFlowOptions != null) VfgFlowOptions.Visibility = ShowControl(controls, MotionControls.Flow);
        FrameRepairOptions.Visibility = ShowControl(controls, MotionControls.Repair);
        UpdateHudOptions(controls);
        RefineEdges.Visibility = ShowControl(controls, MotionControls.Refine);
    }

    void ApplyFrameGeneration()
    {
        var controls = CurrentControls;
        UpdateRepairOptions(controls);
        if (DlssLite != null) DlssLite.Visibility = ShowControl(controls, MotionControls.Dlss);
        if (DlssGenerationOptions != null) DlssGenerationOptions.Visibility = ShowControl(controls, MotionControls.Dlss);
        if (MotionOptions != null) MotionOptions.Visibility = ShowControl(controls, MotionControls.Motion);
        if (FrameWarpToggle != null) FrameWarpToggle.Visibility = ShowControl(controls, MotionControls.Warp);
        if (embeddedPreview != null)
        {
            embeddedPreview.WarpWithGeneration = SelectedFrameWarp;
            embeddedPreview.FrameGeneration = SelectedFrameGeneration;
        }
        UpdateUpscalingStatus(); if (IsLoaded) SaveSettings();
    }
    bool SelectedSourcePacing => SourcePacingToggle?.IsChecked == true;
    void SourcePacingChanged(object sender, RoutedEventArgs e)
    {
        if (embeddedPreview != null) embeddedPreview.SmoothSourcePacing = SelectedSourcePacing;
        UpdateUpscalingStatus(); if (IsLoaded) SaveSettings();
    }
    bool SelectedSteadyFullscreenPacing => SteadyFullscreenPacingToggle?.IsChecked == true;
    void SteadyFullscreenPacingChanged(object sender, RoutedEventArgs e)
    {
        if (fullscreen != null) embeddedPreview.SteadyFullscreenPacing = SelectedSteadyFullscreenPacing;
        UpdateOptionSummaries();
        if (IsLoaded) SaveSettings();
    }
    DuplicateMode SelectedDuplicates => DuplicateFrames?.SelectedIndex is >= 0 and <= 3
        ? (DuplicateMode)DuplicateFrames.SelectedIndex : DuplicateMode.Automatic;
    void DuplicateFramesChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PreviewFrameGeneration == null) return;
        PreviewFrameGeneration.IsEnabled = manualMotion == null && SelectedDuplicates != DuplicateMode.OriginalsOnly;
        if (embeddedPreview != null) embeddedPreview.Duplicates = SelectedDuplicates;
        ApplyFrameGeneration();
    }
    AiVideoSettings SelectedAiVideo
    {
        get
        {
            int height = AiVideoSettings.Heights[Math.Max(0, AiVideoResolution?.SelectedIndex ?? 0)];
            int quality = AiVideoQuality?.SelectedIndex is >= 0 and <= 3
                ? AiVideoQuality.SelectedIndex + 1 : 3;
            var model = (VideoModel)Math.Max(0, AiModel?.SelectedIndex ?? 0);
            if (model == VideoModel.Streaming) quality = StreamingQuality?.SelectedIndex == 1 ? 4 : 2;
            int pass = SecondResolution?.SelectedIndex ?? 0;
            int tier = Math.Max(0, SecondModel?.SelectedIndex ?? 1);
            return new(AiVideoToggle?.IsChecked == true, height, quality, model,
                AiPrescale?.SelectedValue is int value ? value : 0,
                pass > 0 ? AiVideoSettings.Heights[pass + 2] : 0,
                tier switch { 4 => 2, 5 => 4, _ => tier + 1 }, tier >= 4, SmartSr?.IsChecked == true);
        }
    }
    void AiVideoChanged(object sender,RoutedEventArgs e)
    {
        var settings=SelectedAiVideo;
        if (SmartSr != null) SmartSr.Visibility = settings.Model == VideoModel.Standard && !settings.DoubleSr
            ? Visibility.Visible : Visibility.Collapsed;
        if (GameSrHint != null) GameSrHint.Visibility = settings.Model == VideoModel.Game ? Visibility.Visible : Visibility.Collapsed;
        if (AiPrescale != null) AiPrescale.IsEnabled = settings.Model == VideoModel.Game || !settings.SmartActive;
        if (SecondPassOptions != null) SecondPassOptions.Visibility = settings.NativeOnly ? Visibility.Collapsed : Visibility.Visible;
        if (SecondModel != null) SecondModel.Visibility = settings.DoubleSr ? Visibility.Visible : Visibility.Collapsed;
        if (AiVideoQuality != null && StreamingQuality != null)
        {
            bool streaming = settings.Model == VideoModel.Streaming;
            StreamingQuality.Visibility = streaming ? Visibility.Visible : Visibility.Collapsed;
            AiVideoQuality.Visibility = streaming ? Visibility.Collapsed : Visibility.Visible;
        }
        if (AiInputOptions != null && AiResolutionLabel != null && AiVideoResolution != null)
            AiInputOptions.Visibility = AiResolutionLabel.Visibility = AiVideoResolution.Visibility = settings.NativeOnly
                ? Visibility.Collapsed : Visibility.Visible;
        if(embeddedPreview!=null)embeddedPreview.AiVideo=settings;
        if(AiVideoControls!=null)AiVideoControls.IsEnabled=settings.Enabled;
        UpdateUpscalingStatus();if(IsLoaded)SaveSettings();
    }
    PreviewUpscaler SelectedUpscaler => PreviewUpscaling?.SelectedIndex switch
    {
        1 => PreviewUpscaler.Enhanced, 2 => PreviewUpscaler.RtxVideo,
        3 => PreviewUpscaler.Performance, 4 => PreviewUpscaler.Dlss, 5 => PreviewUpscaler.Dlaa, _ => PreviewUpscaler.Standard
    };
    DlssSettings SelectedDlss => DlssSettings.Validate(DlssModel?.SelectedIndex ?? 0, DlssTarget?.SelectedIndex ?? 0,
        DlssQuality?.SelectedIndex ?? 0, DlssScalingMotion?.SelectedIndex ?? 1, DlssGenerationMotion?.SelectedIndex ?? 0,
        DlaaTarget?.SelectedIndex ?? 0, DlssPrescale?.SelectedValue is int value ? value : 0);

    void DlssChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateRepairOptions();
        var settings = SelectedDlss;
        if (embeddedPreview != null) embeddedPreview.Dlss = settings;
        UpdateOptionSummaries();
        if (IsLoaded) SaveSettings();
    }
    void UpscalingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (embeddedPreview != null) embeddedPreview.Upscaler = SelectedUpscaler;
        UpdateUpscalingStatus(); if (IsLoaded) SaveSettings();
    }
    void UpdateOptionSummaries()
    {
        if (RestoreHud == null) return;
        string sync = !SelectedSourcePacing ? "Unsynced"
            : SelectedSteadyFullscreenPacing ? "Steady" : "Synced";
        string duplicates = SelectedDuplicates switch
        {
            DuplicateMode.Off => "All frames",
            DuplicateMode.HalfRate => "Half rate",
            DuplicateMode.OriginalsOnly => "Originals",
            _ => "Auto"
        };
        MotionGroup.Tag = $"{duplicates} · {sync}";
        PictureGroup.Tag = RestoreHud.IsChecked == true ? "HUD protected"
            : ProtectHudText.IsChecked == true ? "Text protected"
            : !Sharpness.IsEnabled ? "Basic scaling" : $"Sharpness {Sharpness.Value:P0}";
        ModelGroup.Tag = DlssModel.SelectedIndex switch { 1 => "Model M", 2 => "Model L", _ => "Model K" };
        var ai = SelectedAiVideo;
        RtxGroup.Tag = ai.DoubleSr ? "Two passes" : ai.SmartActive ? "Smart SR"
            : ai.Prescale > 0 ? "Pre-scaled" : "Default";
    }

    void UpdateUpscalingStatus()
    {
        bool aiEnabled = AiVideoToggle?.IsChecked == true;
        if (PreviewUpscaling != null) PreviewUpscaling.IsEnabled = !aiEnabled && beforeConsole == null;
        bool temporal = SelectedUpscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa;
        if (EffectStrengthControls != null)
            EffectStrengthControls.Visibility = aiEnabled || temporal || SelectedUpscaler == PreviewUpscaler.RtxVideo
                ? Visibility.Visible : Visibility.Collapsed;
        if (DlssControls != null) DlssControls.Visibility = temporal && !aiEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (DlaaResolutionControls != null)
            DlaaResolutionControls.Visibility = SelectedUpscaler == PreviewUpscaler.Dlaa ? Visibility.Visible : Visibility.Collapsed;
        if (DlssResolutionControls != null)
            DlssResolutionControls.Visibility = SelectedUpscaler == PreviewUpscaler.Dlss ? Visibility.Visible : Visibility.Collapsed;
        bool performance = SelectedUpscaler == PreviewUpscaler.Performance && !aiEnabled;
        if (Sharpness != null) Sharpness.IsEnabled = !performance;
        if (FullscreenEdgeSmoothing != null) FullscreenEdgeSmoothing.IsEnabled = !performance && beforeConsole == null;
        UpdateOptionSummaries();
        UpdatePlaybackStatus();
    }

    void UpdatePlaybackStatus()
    {
        bool aiEnabled = AiVideoToggle?.IsChecked == true;
        bool temporal = SelectedUpscaler is PreviewUpscaler.Dlss or PreviewUpscaler.Dlaa;
        bool performance = SelectedUpscaler == PreviewUpscaler.Performance && !aiEnabled;
        if (FrameGenerationHint != null) FrameGenerationHint.Text = SelectedDuplicates == DuplicateMode.OriginalsOnly
            ? "Generation paused · original frames only"
            : SelectedFrameGeneration == FrameGenerationMode.Off
            ? (SelectedSourcePacing ? "Off · display sync enabled" : "Off · lowest preview delay")
            : activePreview?.FrameGenerationStatus ?? FrameGenerationPolicy.WaitingStatus(SelectedFrameGeneration);
        if (AiVideoHint != null)
            AiVideoHint.Text = aiEnabled ? (Connected ? activePreview?.AiVideoStatus : null) ?? "Waiting for video · AI preview only"
                : "Off · uses the selected preview filter";
        if (EnhancementStatus == null) return;
        if(aiEnabled)
        {
            EnhancementStatus.Text=!Connected?"AI VIDEO · WAITING FOR INPUT":activePreview?.AiVideoActive==true ? activePreview.AiVideoStatus.ToUpperInvariant():activePreview?.AiVideoFallbackReason!=null?"AI VIDEO · FALLBACK":"AI VIDEO · PREPARING";
            EnhancementStatus.ToolTip=activePreview?.AiVideoFallbackReason??"NVIDIA video AI processing at the selected resolution. Higher quality adds GPU work. Higher-resolution sources keep their size. Recording is unchanged.";
            if(RtxVideoHint!=null)RtxVideoHint.Visibility=Visibility.Collapsed;return;
        }
        if (temporal)
        {
            string name = SelectedUpscaler == PreviewUpscaler.Dlaa ? "DLAA" : "DLSS";
            string? reason = activePreview?.DlssFallbackReason;
            string hint = reason ?? (SelectedUpscaler == PreviewUpscaler.Dlaa && DlaaTarget?.SelectedIndex == 0
                ? "Native DLAA uses the capture resolution. Only the final picture is fitted to the display."
                : "Experimental RTX processing. Xeno estimates movement and depth from the capture. Large targets can reduce FPS.");
            EnhancementStatus.Text = !Connected ? name + " · WAITING FOR INPUT"
                : activePreview?.DlssActive == true ? activePreview.DlssStatus.ToUpperInvariant()
                : reason != null ? name + " · FALLBACK" : name + " · PREPARING";
            EnhancementStatus.ToolTip = hint;
            if (RtxVideoHint != null)
            {
                RtxVideoHint.Visibility = Visibility.Visible;
                RtxVideoHint.Text = hint;
            }
            return;
        }
        string? fallback = activePreview?.UpscalingFallbackReason;
        bool rtx = SelectedUpscaler == PreviewUpscaler.RtxVideo;
        bool enhanced = activePreview?.EnhancedUpscalingActive == true;
        EnhancementStatus.Text = SelectedUpscaler switch
        {
            PreviewUpscaler.Standard => "STANDARD · LATEST FRAME",
            PreviewUpscaler.Performance => "PERFORMANCE · LOWEST GPU LOAD",
            PreviewUpscaler.RtxVideo when fallback != null => enhanced
                ? "NORMAL · RTX VIDEO UNAVAILABLE" : "STANDARD · RTX VIDEO UNAVAILABLE",
            PreviewUpscaler.RtxVideo => activePreview?.RtxVideoRequested == true
                ? "RTX VIDEO · AI ACTIVE" : "RTX VIDEO · READY TO UPSCALE",
            _ when fallback != null => "STANDARD · NORMAL UNAVAILABLE",
            _ => enhanced ? "NORMAL · ADAPTIVE UPSCALING" : "NORMAL · READY TO UPSCALE"
        };
        EnhancementStatus.ToolTip = performance ? "Basic scaling with preview sharpening and fullscreen edge smoothing bypassed."
            : fallback ?? (rtx ? "Direct NVIDIA RTX Video SDK Super Resolution. AI Active confirms successful model evaluation. Requires a supported NVIDIA RTX GPU and an enlarged preview. Adds GPU work; the model initializes on first use."
            : "Normal retains NVIDIA Image Scaling when fitting lower-resolution input to your screen. Standard retains fast scaling.");
        if (RtxVideoHint != null) { RtxVideoHint.Visibility = rtx ? Visibility.Visible : Visibility.Collapsed; RtxVideoHint.Text = fallback ?? "Direct NVIDIA AI upscaling runs when the preview is enlarged. AI Active confirms model evaluation. Adds GPU work; first use initializes the model."; }
    }
    void EffectStrengthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (embeddedPreview != null) embeddedPreview.EffectStrength = (float)e.NewValue;
        if (EffectStrengthValue != null) EffectStrengthValue.Text = $"{e.NewValue:P0}";
    }

    void SharpnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (embeddedPreview != null) embeddedPreview.Sharpness = e.NewValue;
        if (SharpnessValue != null) SharpnessValue.Text = $"{e.NewValue:P0}";
        UpdateOptionSummaries();
    }
}
