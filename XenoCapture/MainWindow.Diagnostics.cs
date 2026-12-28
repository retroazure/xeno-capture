using System;
using System.Linq;
using System.Runtime.InteropServices;

using System.Windows.Interop;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using XenoCapture.Engine;

namespace XenoCapture;
// Internal diagnostic entry points invoke the production handlers. Hardware
// discovery and preference writes are disabled by the diagnostic constructor.
public partial class MainWindow
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    static extern nint SendDiagnosticWindowMessage(nint hwnd, int message, nint wParam, nint lParam);

    internal Exception? DiagnosticPreviewError {get;private set;}
    internal bool DiagnosticDisablePreviewWarmup { get; set; }
    readonly TaskCompletionSource diagnosticClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void DiagnosticPrepareInput(bool withAudio = false)
    {
        var device = new CaptureDevice("Synthetic video", "diagnostic-video", false);
        VideoDevices.ItemsSource = new[] { device }; VideoDevices.SelectedIndex = 0;
        VideoModes.ItemsSource = new[] { new VideoMode(0, 320, 180, 30, 1, Keys.Rgb32) }; VideoModes.SelectedIndex = 0;
        AudioDevices.Items.Clear(); AudioDevices.Items.Add("No audio"); AudioDevices.SelectedIndex = 0;
        if (withAudio) { AudioDevices.Items.Add(new CaptureDevice("Synthetic audio", "diagnostic-audio", true)); AudioDevices.SelectedIndex = 1; }
        SetControls();
    }
    internal AiVideoSettings DiagnosticAiVideo=>SelectedAiVideo;
    internal bool DiagnosticAiControlsEnabled=>AiVideoControls.IsEnabled;
    internal void DiagnosticSelectAiVideo(bool enabled,int height=0,int quality=3)
    {
        AiVideoResolution.SelectedIndex = Math.Max(0, Array.IndexOf(AiVideoSettings.Heights, height));
        AiVideoQuality.SelectedIndex=Math.Clamp(quality-1,0,3);AiVideoToggle.IsChecked=enabled;
    }
    internal bool DiagnosticCapped30Game => SelectedDuplicates == DuplicateMode.HalfRate;
    internal void DiagnosticSelectCapped30Game(bool enabled) =>
        DuplicateFrames.SelectedIndex = (int)(enabled ? DuplicateMode.HalfRate : DuplicateMode.Automatic);
    internal FrameGenerationMode DiagnosticFrameGeneration => SelectedFrameGeneration;
    internal void DiagnosticSetSourcePacing(bool enabled) => SourcePacingToggle.IsChecked = enabled;
    internal void DiagnosticSetSteadyFullscreenPacing(bool enabled) => SteadyFullscreenPacingToggle.IsChecked = enabled;
    FrameGenerationMode? diagnosticFrameGenerationOverride;
    internal void DiagnosticSelectFrameGeneration(FrameGenerationMode mode)
    {
        int index = FrameGenerationPolicy.SelectionIndex(mode);
        diagnosticFrameGenerationOverride = mode != FrameGenerationMode.Off && index == 0 ? mode : null;
        if (PreviewFrameGeneration.SelectedIndex == index) ApplyFrameGeneration();
        else PreviewFrameGeneration.SelectedIndex = index;
    }
    internal PreviewUpscaler DiagnosticUpscaler => SelectedUpscaler;
    internal XenoCapture.UI.Direct3DHost DiagnosticEmbedded => embeddedPreview;
    internal void DiagnosticSelectUpscaler(PreviewUpscaler mode) => PreviewUpscaling.SelectedIndex = (int)mode;
    internal string DiagnosticSettingsJson => System.Text.Json.JsonSerializer.Serialize(CurrentPreferences());
    internal void DiagnosticApplySettingsJson(string json)
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<Preferences>(json);
        if (settings != null) ApplyPreferences(settings);
    }
    internal Task DiagnosticConnect() => connectionStart.Run(ConnectSelected);
    internal async Task DiagnosticConnectFullscreen(bool fastestMonitor = false)
    {
        await DiagnosticConnect();
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (!DiagnosticHasFrame && DiagnosticConnected && timeout.ElapsedMilliseconds < 5000)
            await Task.Delay(10);
        await DiagnosticFullscreen(fastestMonitor);
        if (fullscreen == null) throw new InvalidOperationException("The diagnostic video could not enter fullscreen.");
    }
    internal Task DiagnosticDemo() => StartDemo();
    internal long DiagnosticPresented => System.Threading.Interlocked.Read(ref presentedFrames);
    internal XenoCapture.UI.Direct3DHost? DiagnosticPreview => activePreview;
    internal async Task DiagnosticFullscreen(bool fastestMonitor = false)
    {
        if (fastestMonitor)
        {
            var screen = System.Windows.Forms.Screen.AllScreens
                .OrderByDescending(s => DisplayTiming.RefreshRateForDevice(s.DeviceName)).First();
            await ToggleFullscreenOnDisplay(() => screen.Bounds);
        }
        else await ToggleFullscreen();
    }
    internal Task DiagnosticFullscreenOnDisplay(System.Drawing.Rectangle bounds) => ToggleFullscreenOnDisplay(() => bounds);
    internal bool DiagnosticIsFullscreen => fullscreen != null && embeddedPreview.IsFullscreen;
    internal Task DiagnosticWindowed() => fullscreen != null ? ToggleFullscreen() : Task.CompletedTask;
    internal Task DiagnosticDisconnect() => Disconnect();
    bool diagnosticCpuRecordingResize;
    internal void DiagnosticRecordingSettings(int resolution, int bitrate, bool useCpu)
    {
        OutputResolution.SelectedIndex = resolution;
        Bitrate.SelectedIndex = bitrate;
        diagnosticCpuRecordingResize = useCpu;
    }
    internal Task DiagnosticRecord(string directory) { folder = directory; return StartOrStopRecording(); }
    protected override void OnClosed(EventArgs e)
    {
        try { base.OnClosed(e); }
        finally { diagnosticClosed.TrySetResult(); }
    }

    internal Task DiagnosticClose()
    {
        if (!closing && !diagnosticClosed.Task.IsCompleted) Close();
        return diagnosticClosed.Task;
    }
    internal string DiagnosticStatus => Status.Text;
    internal int DiagnosticSession => sessions.Generation;
    internal bool DiagnosticActive => sessions.Active;
    internal bool DiagnosticConnected => Connected;
    internal bool DiagnosticKeepsAwake => capturePower?.Active == true;
    internal bool DiagnosticBusy => busy;
    internal bool DiagnosticRecording => recorder != null || pendingRecorder != null;
    internal bool DiagnosticHasFrame { get { lock (frameGate) return latest != null; } }
    internal long DiagnosticFrameTime { get { lock (frameGate) return latest?.Time ?? 0; } }
    internal Recorder? DiagnosticRecorder { get { lock (recorderGate) return recorder; } }
    internal void DiagnosticRecordingFailure(int session, Recorder owner) => ReportRecordingFailure(session, owner, new InvalidOperationException("Late encoder callback"));
    internal string? DiagnosticRecordingPath => lastRecording;
    internal void DiagnosticStaleFrame(int session, Packet frame) => OnData(session, frame, 2);
    internal void DiagnosticStaleFailure(int session) => ReportInputFailure(session, new InvalidOperationException("Late diagnostic callback"));

    internal static async Task CheckPhonePreviewDefaults()
    {
        var window = new MainWindow(false, false, null);
        try
        {
            foreach (var mode in FrameGenerationPolicy.Choices.ToArray())
            {
                window.ApplyPreferences(window.CurrentPreferences() with { Interpolation = (int)mode, MotionQuality = 4, WarpWithGeneration = true,
                    Upscaling = (int)PreviewUpscaler.Dlss, DlssScalingMotion = 2, DlssGenerationMotion = 1 });
                if (window.SelectedFrameGeneration != mode || window.CurrentPreferences().Interpolation != (int)mode
                    || window.CurrentPreferences().DlssScalingMotion != 2 || window.CurrentPreferences().DlssGenerationMotion != 1
                    || window.embeddedPreview.MotionQuality != MotionQuality.HighMedium || window.SelectedUpscaler != PreviewUpscaler.Dlss)
                    throw new InvalidOperationException("Motion or DLSS preference failed to load.");
                bool combined = mode is not (FrameGenerationMode.Off or FrameGenerationMode.FrameWarp);
                if (!window.CurrentPreferences().WarpWithGeneration || window.embeddedPreview.WarpWithGeneration != combined ||
                    (window.FrameWarpToggle.Visibility == Visibility.Visible) != combined)
                    throw new InvalidOperationException($"Unexpected Frame Warp availability for {mode}.");
            }
            window.DiagnosticSelectFrameGeneration(FrameGenerationMode.Vfg3x);
            window.DuplicateFrames.SelectedIndex = (int)DuplicateMode.OriginalsOnly;
            if (window.embeddedPreview.WarpWithGeneration || window.FrameWarpToggle.Visibility == Visibility.Visible)
                throw new InvalidOperationException("Original frames only kept Frame Warp active.");
            window.DuplicateFrames.SelectedIndex = (int)DuplicateMode.Automatic;
            window.PlaybackProfile.SelectedIndex = (int)PlaybackMode.Instant;
            if (window.embeddedPreview.WarpWithGeneration) throw new InvalidOperationException("Instant kept Frame Warp active.");
            window.PlaybackProfile.SelectedIndex = (int)PlaybackMode.Custom;
            if (!window.embeddedPreview.WarpWithGeneration || window.SelectedFrameGeneration != FrameGenerationMode.Vfg3x)
                throw new InvalidOperationException("Custom did not restore VFG and Frame Warp together.");
            window.FrameWarpToggle.IsChecked = false;
            if (window.embeddedPreview.WarpWithGeneration || window.CurrentPreferences().WarpWithGeneration ||
                window.embeddedPreview.FrameGeneration != FrameGenerationMode.Vfg3x)
                throw new InvalidOperationException("Changing Frame Warp changed the generator.");
            window.ApplyPreferences(window.CurrentPreferences() with { Interpolation = 7, MotionQuality = 99 });
            if (window.SelectedFrameGeneration != FrameGenerationMode.Off || window.SelectedMotionQuality != MotionQuality.Auto)
                throw new InvalidOperationException("Obsolete motion settings enabled a new feature.");
            window.DiagnosticSelectUpscaler(PreviewUpscaler.RtxVideo);
            window.DiagnosticSelectAiVideo(true, 1080, 3);
            window.ApplyStartupPreferences(window.CurrentPreferences());
            if (window.SelectedAiVideo != new AiVideoSettings(false, 1080, 3)
                || window.embeddedPreview.AiVideo.Enabled || window.SelectedUpscaler != PreviewUpscaler.Standard
                || window.embeddedPreview.Upscaler != PreviewUpscaler.Standard)
                throw new InvalidOperationException("Startup did not use Standard scaling with AI upscaling off.");

            window.DiagnosticSelectUpscaler(PreviewUpscaler.Enhanced);
            window.DiagnosticSelectAiVideo(true, 1080, 3);
            window.ApplyPhonePreviewDefaults();
            if (window.SelectedAiVideo.Enabled || window.embeddedPreview.AiVideo.Enabled
                || window.SelectedUpscaler != PreviewUpscaler.Standard || window.embeddedPreview.Upscaler != PreviewUpscaler.Standard)
                throw new InvalidOperationException("Phone preview inherited AI upscaling from another input.");
            var saved = window.CurrentPreferences();
            if (!saved.AiEnabled || saved.Upscaling != (int)PreviewUpscaler.Enhanced)
                throw new InvalidOperationException("Phone preview overwrote the saved upscaling preferences.");
            window.DiagnosticSelectAiVideo(true, 1080, 3);
            if (!window.embeddedPreview.AiVideo.Enabled)
                throw new InvalidOperationException("Phone AI upscaling could not be enabled manually.");
            window.RestorePreviewAfterPhone();
            if (!window.SelectedAiVideo.Enabled || window.SelectedUpscaler != PreviewUpscaler.Enhanced)
                throw new InvalidOperationException("Disconnect did not restore the previous upscaling settings.");
            window.CheckConsoleProfile();
        }
        finally { await window.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    void CheckConsoleProfile()
    {
        ApplyPreferences(CurrentPreferences() with
        {
            Interpolation = (int)FrameGenerationMode.Vfg3x, DuplicateFrames = (int)DuplicateMode.Automatic,
            SmoothSourcePacing = false, WarpWithGeneration = true, FullscreenEdgeSmoothing = true,
            AiEnabled = true, AiModel = (int)VideoModel.Game, AiResolution = 2160, EffectStrength = 0.6,
            DlssModel = 2, DlssTarget = 2, DlssQuality = 1, DlssScalingMotion = 0, DlssPrescale = 4
        });
        var custom = CurrentPreferences();
        var saved = custom with { PlaybackProfile = (int)PlaybackMode.Console30 };
        void CheckActive()
        {
            if (embeddedPreview.FrameGeneration != FrameGenerationMode.Vfg2x || embeddedPreview.WarpWithGeneration
                || embeddedPreview.Duplicates != DuplicateMode.HalfRate || !embeddedPreview.SmoothSourcePacing
                || SelectedSteadyFullscreenPacing || PreviewFrameGeneration.IsEnabled || ManualTiming.IsEnabled)
                throw new InvalidOperationException("30 FPS preset did not apply synchronized VFG 2×.");
            var dlss = embeddedPreview.Dlss;
            if (embeddedPreview.AiVideo.Enabled || embeddedPreview.Upscaler != PreviewUpscaler.Dlss
                || dlss is not { Model: 1, Target: 0, Prescale: 0, Quality: 0, ScalingMotion: DlssMotion.Zero }
                || dlss.Output(1920, 1080, 2560, 1440, false) != (2560, 1440)
                || EffectStrength.Value != 1 || FullscreenEdgeSmoothing.IsChecked == true
                || PreviewUpscaling.IsEnabled || AiVideoToggle.IsEnabled || DlssControls.IsEnabled)
                throw new InvalidOperationException("30 FPS preset did not apply display-sized DLSS M.");
            if (CurrentPreferences() != saved)
                throw new InvalidOperationException("30 FPS preset overwrote a manual preference.");
        }

        PlaybackProfile.SelectedIndex = saved.PlaybackProfile;
        CheckActive();
        var serialized = DiagnosticSettingsJson;
        PlaybackProfile.SelectedIndex = (int)PlaybackMode.Balanced;
        if (!embeddedPreview.AiVideo.Enabled || !AiVideoToggle.IsEnabled || !DlssControls.IsEnabled)
            throw new InvalidOperationException("A motion-only preset kept the console picture overrides.");
        PlaybackProfile.SelectedIndex = (int)PlaybackMode.Custom;
        if (CurrentPreferences() != custom) throw new InvalidOperationException("Preset cycling changed Custom.");

        ApplyStartupPreferences(System.Text.Json.JsonSerializer.Deserialize<Preferences>(serialized)!);
        CheckActive();
        ApplyPhonePreviewDefaults();
        if (Console30Profile.IsEnabled || embeddedPreview.Duplicates != DuplicateMode.Automatic
            || embeddedPreview.Upscaler != PreviewUpscaler.Standard || CurrentPreferences() != saved)
            throw new InvalidOperationException("Phone preview inherited or overwrote the console preset.");
        RestorePreviewAfterPhone();
        CheckActive();
        PlaybackProfile.SelectedIndex = (int)PlaybackMode.Custom;
        if (CurrentPreferences() != custom || !embeddedPreview.WarpWithGeneration || !embeddedPreview.AiVideo.Enabled)
            throw new InvalidOperationException("Custom did not restore manual controls after restart.");
    }

    internal static async Task CheckAppearance(string folder)
    {
        System.IO.Directory.CreateDirectory(folder);
        var sources = new System.Collections.Generic.Queue<TestCaptureBackend>();
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => sources.Dequeue(), TimeSpan.FromSeconds(2))) { ShowActivated = false };
        try
        {
            main.DiagnosticPrepareInput(withAudio: true);
            main.Show();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Capture("dark");
            string originalSettings = main.DiagnosticSettingsJson;
            Require(main.FullscreenDisplay.IsVisible && main.PreviewFrameGeneration.IsVisible &&
                main.PreviewUpscaling.IsVisible && main.VfgSetupButton.IsVisible &&
                !main.DuplicateFrames.IsVisible && !main.Sharpness.IsVisible, "Unexpected initial output controls.");
            main.MotionGroup.IsExpanded = true;
            main.PictureGroup.IsExpanded = true;
            main.UpdateLayout();
            Require(main.DuplicateFrames.IsVisible && main.Sharpness.IsVisible && main.RestoreHud.IsVisible &&
                main.SourcePacingToggle.IsVisible, "Advanced playback options are unreachable.");
            main.SettingsScroll.ScrollToVerticalOffset(main.MotionGroup.TranslatePoint(new Point(), main.SettingsScroll).Y);
            Capture("motion");
            main.MotionGroup.IsExpanded = main.PictureGroup.IsExpanded = false;
            main.SettingsScroll.ScrollToHome();
            main.UpdateLayout();
            Require(originalSettings == main.DiagnosticSettingsJson, "Expanding controls changed playback settings.");
            main.AiModel.SelectedIndex = (int)VideoModel.Game;
            main.AiVideoToggle.IsChecked = true;
            string gameSettings = main.DiagnosticSettingsJson;
            main.DiagnosticApplySettingsJson(originalSettings);
            main.DiagnosticApplySettingsJson(gameSettings);
            Require(main.DiagnosticAiVideo is { Model: VideoModel.Game, SmartActive: true } &&
                main.GameSrHint.Visibility == Visibility.Visible, "Game SR did not survive the settings round trip.");
            main.DiagnosticApplySettingsJson(originalSettings);
            main.PreviewFrameGeneration.SelectedIndex = 1;
            main.FrameWarpToggle.IsChecked = true;
            main.DuplicateFrames.SelectedIndex = (int)DuplicateMode.HalfRate;
            string custom = main.DiagnosticSettingsJson;
            foreach (var profile in new[] { PlaybackMode.Instant, PlaybackMode.Balanced, PlaybackMode.Smooth })
            {
                main.PlaybackProfile.SelectedIndex = (int)profile;
                main.UpdateLayout();
                Require(main.PlaybackProfile.IsTabStop && main.PlaybackProfile.Focusable && main.ProfileHint.IsVisible
                    && !main.PreviewFrameGeneration.IsEnabled && !main.ManualTiming.IsEnabled
                    && main.SelectedFrameGeneration == FrameGenerationMode.Off
                    && main.SelectedSourcePacing == (profile != PlaybackMode.Instant)
                    && main.SelectedSteadyFullscreenPacing == (profile == PlaybackMode.Smooth)
                    && main.SelectedDuplicates == (profile == PlaybackMode.Instant ? DuplicateMode.Off : DuplicateMode.Automatic),
                    $"Incorrect overrides for {profile}.");
            }
            Capture("smooth");
            string savedProfile = main.DiagnosticSettingsJson;
            main.PlaybackProfile.SelectedIndex = 0;
            Require(main.DiagnosticSettingsJson == custom, "Custom motion did not survive profile switching.");
            main.DiagnosticApplySettingsJson(savedProfile);
            Require(main.PlaybackProfile.SelectedIndex == (int)PlaybackMode.Smooth && main.SelectedSteadyFullscreenPacing,
                "Saved playback profile was not applied.");
            main.PlaybackProfile.SelectedIndex = 0;
            Require(main.ManualTiming.IsEnabled && main.PreviewFrameGeneration.IsEnabled && main.DiagnosticSettingsJson == custom,
                "Reloading a preset lost the manual settings.");
            main.DiagnosticApplySettingsJson(originalSettings);
            SwitchTheme();
            Require(main.lightTheme && main.ThemeAction.Text == "Dark mode", "The light-mode toggle did not update.");
            Require(((SolidColorBrush)main.Background).Color == Color.FromRgb(242, 242, 246), "The light palette did not reach the window.");
            Capture("light");
            main.Width = main.MinWidth; main.Height = main.MinHeight;
            Capture("light-compact");

            string legacy = System.IO.Path.Combine(folder, "theme-test-arc.json");
            string current = System.IO.Path.Combine(folder, "theme-test-xeno.json");
            System.IO.File.WriteAllText(legacy, """{"Folder":"C:\\Captures","Video":"fixture-video","Resolution":2,"Bitrate":3}""");
            var imported = ReadPreferences(current, legacy);
            Require(imported is { LightTheme: false, Video: "fixture-video", Resolution: 2, Bitrate: 3 },
                "Legacy settings did not carry over with the dark default.");
            main.preferenceFile = current;
            main.SaveSettings();
            main.SaveSettings();
            Require(!System.IO.File.Exists(current) && main.saveTimer.IsEnabled, "An edit blocked on a settings write.");
            await Task.Delay(500);
            Require(!main.saveTimer.IsEnabled && System.IO.File.Exists(current), "Deferred settings did not flush.");
            main.SaveSettings();
            main.FlushSettings();
            Require(!main.saveTimer.IsEnabled, "Closing left a pending preference write.");
            main.preferenceFile = null;
            var saved = ReadPreferences(current, legacy);
            Require(saved is { LightTheme: true }, "The saved theme did not round-trip.");
            SwitchTheme();
            Require(!main.lightTheme && ((SolidColorBrush)main.Background).Color == Color.FromRgb(21, 23, 29), "The dark palette did not restore.");
            main.ApplyPreferences(saved!);
            Require(main.lightTheme, "The loaded preference did not select light mode.");
            main.DiagnosticApplySettingsJson("""{"Folder":"C:\\Captures\\ARC Capture\\","InterfaceSounds":false,"InterfaceMotion":false}""");
            Require(main.folder == @"C:\Captures\Xeno Capture" && main.FolderLabel.Text == main.folder,
                "The legacy recording folder did not migrate to Xeno Capture.");
            main.ApplyPreferences(new Preferences("C:\\Captures\\invalid\0folder", null, null, 0, 0, 0, InterfaceSounds: false, InterfaceMotion: false));
            Require(main.folder == @"C:\Captures\Xeno Capture", "An invalid saved recording path replaced the current folder.");
            var feedback = System.Text.Json.JsonSerializer.Deserialize<Preferences>(main.DiagnosticSettingsJson);
            Require(feedback is { InterfaceSounds: false, InterfaceMotion: false }, "The feedback preferences did not round-trip.");
            var transform = main.BrandMark.RenderTransform;
            main.AnimateFeedback(main.BrandMark);
            Require(ReferenceEquals(transform, main.BrandMark.RenderTransform), "The disabled animation setting was ignored.");
            main.FeedbackButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Require(main.FeedbackPopup.IsOpen && main.FeedbackPopup.PopupAnimation == System.Windows.Controls.Primitives.PopupAnimation.None,
                "The feedback menu did not open with reduced motion.");
            main.FeedbackPopup.IsOpen = false;
            await main.CheckWindowChrome(Capture);
            main.ApplyPreferences(saved!);
            Require(main.folder == saved!.Folder, "A custom recording path did not survive the migration.");
            foreach (var cue in Enum.GetValues<UI.InterfaceCue>())
            {
                var wave = UI.InterfaceSounds.Wave(cue);
                Require(wave.Length is > 2000 and < 15000 && wave.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                    && System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(40, 4)) == wave.Length - 44,
                    "An interface sound has an invalid WAV container.");
            }

            await main.DiagnosticDemo();
            var host = main.DiagnosticPreview;
            await WaitForFrames(main.DiagnosticPresented);
            SwitchTheme();
            await WaitForFrames(main.DiagnosticPresented);
            Require(ReferenceEquals(host, main.DiagnosticPreview), "Changing the theme replaced the live preview.");
            await main.DiagnosticDisconnect();

            await CheckFullscreenDisplays();
            CheckDockClock();
            if (SystemParameters.ClientAreaAnimation) await CheckLiveExit();
            var animated = await CheckFullscreenEntry(true, exit: ExitWithHover);
            var appDisplay = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(main).Handle);
            var secondDisplay = System.Windows.Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName != appDisplay.DeviceName);
            (int Frames, int WindowRegionUpdates, int ExitRegionUpdates, int ExitWindowMoves, long ExitPresents)? crossDisplay = secondDisplay == null ? null
                : await CheckFullscreenEntry(true, secondDisplay.Bounds, exit: ExitWithHover);
            var interrupted = await CheckFullscreenEntry(true, interruptEntry: true);
            await CheckFullscreenEntry(false,
                exit: _ => SendDiagnosticWindowMessage(main.embeddedPreview.Handle, 0x0100, 122, 0));
            var reducedMotion = await CheckFullscreenEntry(false, secondDisplay?.Bounds,
                exit: _ => PressShortcut(System.Windows.Input.Key.F11));
            main.WindowState = WindowState.Maximized;
            await Task.Delay(350);
            await CheckFullscreenEntry(true, interruptEntry: true);
            await CheckFullscreenEntry(false);
            Require(main.WindowState == WindowState.Maximized, "Interrupted or reduced-motion exit lost maximized state.");
            main.WindowState = WindowState.Normal;
            await Task.Delay(350);
            await main.CheckWindowChrome(_ => { });
            await Task.Run(PreviewDiagnostics.Run);
            await CheckFullscreenClose();
            var entry = new { animationEnabledByWindows = SystemParameters.ClientAreaAnimation,
                animatedFrames = animated.Frames, animatedRegionUpdates = animated.WindowRegionUpdates,
                reducedMotionFrames = reducedMotion.Frames, reducedMotionRegionUpdates = reducedMotion.WindowRegionUpdates,
                exitRegionUpdates = animated.ExitRegionUpdates, reducedMotionExitRegionUpdates = reducedMotion.ExitRegionUpdates,
                displaysChecked = System.Windows.Forms.Screen.AllScreens.Length, crossDisplayExitRegionUpdates = crossDisplay?.ExitRegionUpdates,
                exitWindowMoves = animated.ExitWindowMoves, crossDisplayExitWindowMoves = crossDisplay?.ExitWindowMoves,
                exitPresents = animated.ExitPresents, crossDisplayExitPresents = crossDisplay?.ExitPresents,
                interruptedExitRegionUpdates = interrupted.ExitRegionUpdates, dockViewportReadback = "pass", sharedWindowAndVideoHandles = "pass" };
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "fullscreen-entry.json"), System.Text.Json.JsonSerializer.Serialize(entry));
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "appearance-result.txt"), "PASS");
        }
        finally { await main.DiagnosticClose(); }

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        void SwitchTheme() => main.ThemeButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

        void Capture(string name)
        {
            main.UpdateLayout();
            var content = (FrameworkElement)main.Content;
            int width = (int)Math.Ceiling(content.ActualWidth + content.Margin.Left + content.Margin.Right);
            int height = (int)Math.Ceiling(content.ActualHeight + content.Margin.Top + content.Margin.Bottom);
            var image = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            image.Render(main);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
            using var file = System.IO.File.Create(System.IO.Path.Combine(folder, name + ".png"));
            png.Save(file);
        }

        async Task CheckFullscreenClose()
        {
            sources.Enqueue(new TestCaptureBackend { Produce = true, OneFrame = true });
            main.MotionToggle.IsChecked = false;
            main.DiagnosticPrepareInput();
            long before = main.DiagnosticPresented;
            await main.DiagnosticConnect();
            await WaitForFrames(before, 1);
            await main.ToggleFullscreenOnDisplay(main.ResolveFullscreenBounds);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
            var window = main.fullscreen!;
            var host = main.embeddedPreview;
            int x = main.ResolveFullscreenBounds().Width / 2;
            SendDiagnosticWindowMessage(host.Handle, 0x0200, 0, (nint)((3 << 16) | x));
            var panel = window.DiagnosticExitButton?.Parent as System.Windows.Controls.StackPanel;
            Require(panel?.Children.Count == 3, "Missing fullscreen close button.");
            ((System.Windows.Controls.Button)panel!.Children[2]).RaiseEvent(
                new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            await main.diagnosticClosed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(main.fullscreen == null && !main.IsVisible && !main.DiagnosticActive && window.DiagnosticExitButton == null,
                "Closing from fullscreen left a window, overlay or session running.");
        }

        async Task CheckFullscreenDisplays()
        {
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
            {
                main.fullscreenDisplayDevice = screen.DeviceName;
                main.RefreshFullscreenDisplays();
                Require(main.FullscreenDisplay.SelectedItem is DisplayChoice { Device: var device } && device == screen.DeviceName,
                    "The display selector did not restore a connected monitor.");
                sources.Enqueue(new TestCaptureBackend { Produce = true, OneFrame = true });
                main.MotionToggle.IsChecked = false;
                main.DiagnosticPrepareInput();
                long before = main.DiagnosticPresented;
                await main.DiagnosticConnect();
                try
                {
                    await WaitForFrames(before, 1);
                    var testHost = main.embeddedPreview;
                    await main.ToggleFullscreenOnDisplay(main.ResolveFullscreenBounds);
                    var window = main.fullscreen!;
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
                    int deviceX = screen.Bounds.Width / 2;
                    SendDiagnosticWindowMessage(testHost.Handle, 0x0200, 0, (nint)((3 << 16) | deviceX));
                    var panel = window.DiagnosticExitButton?.Parent as System.Windows.Controls.StackPanel;
                    Require(panel?.Children.Count == 3, "The fullscreen actions were missing.");
                    ((System.Windows.Controls.Button)panel!.Children[0]).RaiseEvent(
                        new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Require(main.WindowState == WindowState.Minimized && window.DiagnosticExitButton == null,
                        "Fullscreen minimize did not dismiss the overlay and minimize the owner.");
                    SystemCommands.RestoreWindow(main);
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Require(main.WindowState == WindowState.Normal && main.IsVisible && main.DiagnosticIsFullscreen && window.DiagnosticExitButton == null,
                        "Restoring from fullscreen minimize lost the preview or left a stale overlay.");
                    var topLeft = testHost.PointToScreen(new Point());
                    var bottomRight = testHost.PointToScreen(new Point(testHost.ActualWidth, testHost.ActualHeight));
                    Require(Math.Abs(topLeft.X - screen.Bounds.Left) <= 1 && Math.Abs(topLeft.Y - screen.Bounds.Top) <= 1
                        && Math.Abs(bottomRight.X - screen.Bounds.Right) <= 1 && Math.Abs(bottomRight.Y - screen.Bounds.Bottom) <= 1,
                        "The fullscreen window did not fill the chosen display in physical pixels.");
                }
                finally { await main.DiagnosticWindowed(); await main.DiagnosticDisconnect(); }
            }

            main.fullscreenDisplayDevice = "missing diagnostic display";
            main.RefreshFullscreenDisplays();
            string savedDisplay = main.DiagnosticSettingsJson;
            main.fullscreenDisplayDevice = null;
            main.DiagnosticApplySettingsJson(savedDisplay);
            Require(main.fullscreenDisplayDevice == "missing diagnostic display"
                && main.ResolveFullscreenBounds() == System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(main).Handle).Bounds,
                "An unavailable display did not round-trip and fall back to the app's monitor.");
            main.fullscreenDisplayDevice = null;
            main.RefreshFullscreenDisplays();
        }

        void PressShortcut(System.Windows.Input.Key key)
        {
            var shortcut = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(main), 0, key)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
            main.RaiseEvent(shortcut);
            Require(shortcut.Handled, $"The main window did not handle {key}.");
        }

        void ExitWithHover(FullscreenSession window)
        {
            var host = main.embeddedPreview;
            var dpi = VisualTreeHelper.GetDpi(host);
            int width = (int)Math.Round(host.ActualWidth * dpi.DpiScaleX);
            int height = (int)Math.Round(host.ActualHeight * dpi.DpiScaleY);
            var screenCorner = host.PointToScreen(new Point(host.ActualWidth - 3, 3));
            nint screenPosition = (nint)(((int)screenCorner.Y << 16) | ((int)screenCorner.X & 0xFFFF));
            Require(SendDiagnosticWindowMessage(host.Handle, 0x0084, 0, screenPosition) == 1,
                "The fullscreen video host rejected native pointer hit testing.");
            void Move(int x, int y) => SendDiagnosticWindowMessage(host.Handle, 0x0200, 0, (nint)((y << 16) | x));

            Move(width / 2, height / 2);
            Require(window.DiagnosticExitButton == null, "The fullscreen exit control was visible outside the corner.");
            bool mainWasActive = main.IsActive;
            Move(width / 2, 3);
            Require(window.DiagnosticExitButton != null, "The fullscreen controls did not reveal at the top center.");
            var centerButton = window.DiagnosticExitButton!;
            centerButton.UpdateLayout();
            var center = centerButton.PointToScreen(new Point(centerButton.ActualWidth / 2, 0));
            Require(Math.Abs(center.X - host.PointToScreen(new Point(host.ActualWidth / 2, 0)).X) < 3 * dpi.DpiScaleX,
                "The fullscreen controls did not center on the selected display.");
            Move(width / 2, height / 2);
            Move(width - 3, 3);
            Require(window.DiagnosticExitButton != null, "The fullscreen exit control did not reveal on native hover.");
            Require(main.IsActive == mainWasActive, "The hover control changed window focus.");
            Move(width / 2, height / 2);
            Require(window.DiagnosticExitButton == null, "The fullscreen exit control stayed visible outside the corner.");
            Move(width - 3, 3);
            var button = window.DiagnosticExitButton!;
            button.UpdateLayout();
            var buttonTopLeft = button.PointToScreen(new Point());
            var buttonBottomRight = button.PointToScreen(new Point(button.ActualWidth, button.ActualHeight));
            var bounds = System.Windows.Forms.Screen.FromHandle(host.Handle).Bounds;
            Require(button.ActualWidth > 0 && button.ActualHeight > 0 && buttonTopLeft.X > bounds.Right - 200 * dpi.DpiScaleX
                && buttonTopLeft.Y >= bounds.Top && buttonBottomRight.X <= bounds.Right
                && buttonBottomRight.Y <= bounds.Top + 80 * dpi.DpiScaleY,
                "The hover control did not stay in the selected display's top-right corner.");
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Require(window.DiagnosticExitButton == null, "The exit control stayed visible after it was clicked.");
        }

        async Task CheckLiveExit()
        {
            var runs = new System.Collections.Generic.List<object>();
            sources.Enqueue(new TestCaptureBackend { Produce = true });
            main.MotionToggle.IsChecked = true;
            main.DiagnosticPrepareInput();
            long before = main.DiagnosticPresented;
            await main.DiagnosticConnect();
            try
            {
                await WaitForFrames(before);
                var player = main.embeddedPreview;
                var screens = System.Windows.Forms.Screen.AllScreens;
                var hwnd = new WindowInteropHelper(main).Handle;
                var placement = UI.WindowPlacement.Capture(hwnd);
                foreach (var screen in screens) await MeasureExit(screen);

                // A maximized owner first returns to Normal for fullscreen.
                // Its original restore rectangle and preview must both survive.
                foreach (var screen in screens)
                {
                    var area = screen.WorkingArea;
                    UI.WindowPlacement.Position(hwnd, new System.Drawing.Rectangle(area.X + 20, area.Y + 20,
                        Math.Min(1240, area.Width - 40), Math.Min(850, area.Height - 40)));
                    main.WindowState = WindowState.Maximized;
                    await Task.Delay(350);
                    await MeasureExit(screen);
                    var other = screens.FirstOrDefault(item => item.DeviceName != screen.DeviceName);
                    if (other != null) await MeasureExit(other);
                    main.WindowState = WindowState.Normal;
                    placement.Restore(hwnd, minimized: false);
                    await Task.Delay(350);
                }

                async Task MeasureExit(System.Windows.Forms.Screen screen)
                {
                    main.UpdateLayout();
                    var state = main.WindowState;
                    var target = main.EmbeddedPreviewBounds() ?? throw new InvalidOperationException("No preview to return to.");
                    bool sameDisplay = screen.Bounds.Contains(target);
                    var restore = main.RestoreBounds;
                    var video = player.Handle;
                    var entryFrames = new System.Collections.Concurrent.ConcurrentQueue<long>();
                    void ObserveEntry(PresentedFrame frame)
                    {
                        if (player.IsFullscreen) entryFrames.Enqueue(Clock.Now);
                    }
                    player.FramePresented += ObserveEntry;
                    try
                    {
                        await main.DiagnosticFullscreenOnDisplay(screen.Bounds);
                        await Task.Delay(500);
                    }
                    finally { player.FramePresented -= ObserveEntry; }
                    var times = entryFrames.ToArray();
                    Require(times.Length > 1, "The fullscreen entry did not present video.");
                    var entryGaps = times.TakeWhile(t => t - times[0] < UI.FullscreenMotion.Duration)
                        .Zip(times.Skip(1), (a, b) => (b - a) / 10000.0).Order().ToArray();
                    var surface = UI.FullscreenWindowPop.WindowBounds(video);
                    Require(surface == screen.Bounds, $"Expected full {screen.Bounds} for {state}, got {surface}.");
                    var motion = main.fullscreen!.Motion!;
                    Require(!motion.RegionActive && motion.RegionUpdates > 3,
                        $"{state} entry on {screen.DeviceName} did not settle. {times.Length} frames, {motion.RegionUpdates} clips, active={motion.RegionActive}, scale={motion.Expansion?.PresentedScale}.");
                    if (state == WindowState.Maximized)
                    {
                        Require(motion.Expansion is { PresentedScale: 1 } && motion.FirstEntryBounds is { } initial &&
                            screen.Bounds.Contains(initial) && (!sameDisplay || initial == target),
                            $"Maximized entry started at {motion.FirstEntryBounds} from {target} or did not finish expanding.");
                    }
                    else Require(motion.Expansion == null, "Normal entry lost its centered pop.");
                    int previousUpdates = motion.RegionUpdates;
                    var samples = new System.Collections.Generic.List<(long At, long Source)>(160);
                    var resumed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Observe(PresentedFrame frame)
                    {
                        if (player.IsFullscreen) samples.Add((Clock.Now, frame.Time));
                        else resumed.TrySetResult(Clock.Now);
                    }
                    player.FramePresented += Observe;
                    long restored;
                    try
                    {
                        await main.DiagnosticWindowed();
                        restored = await resumed.Task.WaitAsync(TimeSpan.FromSeconds(4));
                    }
                    finally { player.FramePresented -= Observe; }
                    Require(samples.Count >= 3 && motion.LandingBounds.HasValue, "Live fullscreen exit did not land.");
                    int distinctFrames = samples.Select(s => s.Source).Distinct().Count();
                    Require(distinctFrames >= 3, "The preview froze while returning from fullscreen.");
                    var gaps = samples.Zip(samples.Skip(1), (a, b) => (b.At - a.At) / 10000.0).Order().ToArray();
                    double Percentile(double p) => gaps[(int)Math.Ceiling(p * gaps.Length) - 1];
                    var first = main.EmbeddedPreviewBounds();
                    await Task.Delay(250);
                    var settled = main.EmbeddedPreviewBounds();
                    Require(main.WindowState == state && new WindowInteropHelper(main).Handle == hwnd && player.Handle == video,
                        $"Fullscreen exit lost the {state} state or changed the share target.");
                    Require(motion.FirstDockBounds is { } start && start.Size != target.Size && (motion.DockWindowMoves == 0) == sameDisplay,
                        $"The {state} exit skipped the animation or moved the window unexpectedly.");
                    Require(target == motion.LandingBounds && first == target && settled == target,
                        $"Preview moved on {state} exit. Expected {target}, landed {motion.LandingBounds}, first {first}, settled {settled}.");
                    Require(state != WindowState.Maximized || main.RestoreBounds == restore,
                        $"Maximized exit changed RestoreBounds from {restore} to {main.RestoreBounds}.");
                    runs.Add(new
                    {
                        state = state.ToString(), sameDisplay,
                        preview = target.ToString(), entry = motion.FirstEntryBounds?.ToString(), windowMoves = motion.DockWindowMoves,
                        entryPresents = entryGaps.Length, entryRegionUpdates = previousUpdates,
                        entryP95Ms = entryGaps[(int)Math.Ceiling(.95 * entryGaps.Length) - 1], entryMaxMs = entryGaps[^1],
                        screen.Bounds.Width, screen.Bounds.Height, hz = DisplayTiming.RefreshRateForDevice(screen.DeviceName),
                        presents = samples.Count, distinctFrames, durationMs = gaps.Sum(),
                        regionUpdates = motion.RegionUpdates - previousUpdates,
                        p50Ms = Percentile(.50), p95Ms = Percentile(.95), p99Ms = Percentile(.99),
                        gapsOver25Ms = gaps.Count(g => g > 25), returnMs = (restored - samples[^1].At) / 10000.0
                    });
                }

                await main.DiagnosticFullscreen();
                await main.DiagnosticWindowed();
                await WaitForFrames(main.DiagnosticPresented);
                Require(!main.DiagnosticIsFullscreen && main.AppLayout.IsVisible && ReferenceEquals(player, main.DiagnosticPreview),
                    "Immediately reversing fullscreen lost the live preview.");
            }
            finally { await main.DiagnosticDisconnect(); }
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "fullscreen-exit.json"),
                System.Text.Json.JsonSerializer.Serialize(runs));
        }

        static void CheckDockClock()
        {
            var window = new System.Drawing.Rectangle(100, 100, 1000, 600);
            var start = new System.Drawing.Rectangle(200, 150, 800, 500);
            var target = new System.Drawing.Rectangle(160, 280, 640, 360);
            var dock = new UI.FullscreenDockMotion(window, start, target, 42);
            const long firstPresent = 8_000_000;
            var initial = dock.Sample(firstPresent);
            Require(initial.Window == window && !initial.Complete && initial.Diameter == 42
                && initial.Clip == new System.Drawing.Rectangle(100, 50, 800, 500),
                "Waiting for the renderer changed the initial exit pose.");

            dock.Presented(firstPresent);
            Require(dock.Sample(firstPresent) == initial, "The first exit presentation did not start at the initial pose.");
            var catchPose = dock.Sample(firstPresent + UI.FullscreenMotion.Duration * 82 / 100).Clip;
            Require(catchPose.Width is >= 624 and < 640 && catchPose.Height is >= 351 and < 360 &&
                catchPose.Left + catchPose.Right == 760 && catchPose.Top + catchPose.Bottom == 720,
                "The preview did not settle gently around the center of the video slot.");
            long afterGap = dock.NextPose(firstPresent + 300_000, 55_556);
            Require(afterGap > firstPresent && afterGap - firstPresent <= 100_000,
                "A compositor stall skipped too much of the exit motion.");
            var landing = dock.Sample(firstPresent + UI.FullscreenMotion.Duration);
            Require(landing.Window == window && landing.Complete && landing.Diameter == 0
                && landing.Clip == new System.Drawing.Rectangle(60, 180, 640, 360),
                "Exit did not reach the preview after the shared animation duration.");
        }

        async Task<(int Frames, int WindowRegionUpdates, int ExitRegionUpdates, int ExitWindowMoves, long ExitPresents)> CheckFullscreenEntry(bool motion,
            System.Drawing.Rectangle? display = null, bool interruptEntry = false, Action<FullscreenSession>? exit = null)
        {
            sources.Enqueue(new TestCaptureBackend { Produce = true, OneFrame = true });
            main.MotionToggle.IsChecked = motion;
            main.DiagnosticPrepareInput();
            long before = main.DiagnosticPresented;
            await main.DiagnosticConnect();
            await WaitForFrames(before, 1);
            before = main.DiagnosticPresented;
            int expected = main.MotionEnabled && !interruptEntry ? 5 : 1;
            var target = main.EmbeddedPreviewBounds();
            Require(target.HasValue, "The embedded preview had no desktop bounds.");
            var fullscreenBounds = display ?? main.ResolveFullscreenBounds();
            var player = main.embeddedPreview;
            nint hwnd = new WindowInteropHelper(main).Handle, video = player.Handle;
            int windowCount = Application.Current.Windows.Count;
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(main);
            var style = main.WindowStyle;
            var resize = main.ResizeMode;
            void CheckShareTarget(bool fullscreen)
            {
                Require(ReferenceEquals(chrome, System.Windows.Shell.WindowChrome.GetWindowChrome(main)) &&
                    style == main.WindowStyle && resize == main.ResizeMode && main.AppLayout.Opacity == 1,
                    "The outer frame was replaced or the controls dimmed during fullscreen.");
                Require(main.IsVisible && main.DiagnosticIsFullscreen == fullscreen &&
                    Application.Current.Windows.Count == windowCount && new WindowInteropHelper(main).Handle == hwnd &&
                    ReferenceEquals(main.DiagnosticPreview, player) && player.IsVisible && player.Handle == video && video != 0,
                    "The visible window or native video target changed during fullscreen.");
            }
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var interrupted = new TaskCompletionSource<FullscreenSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            int shown = 0, updates = 0;
            long beforeExit = 0;

            FullscreenSession BeginExit()
            {
                CheckShareTarget(true);
                var state = main.fullscreen!;
                var animation = state.Motion!;
                if (interruptEntry && main.MotionEnabled)
                    Require(animation.RegionActive, "The interruption missed the active fullscreen entry.");
                shown = (int)(main.DiagnosticPresented - before);
                updates = animation.RegionUpdates;
                beforeExit = player.RepeatedPresentations;
                player.FramePresented += _ => { if (!player.IsFullscreen) resumed.TrySetResult(); };
                Require(!main.AppLayout.IsVisible, "App controls were visible over fullscreen video.");
                if (exit != null) exit(state);
                else PressShortcut(System.Windows.Input.Key.Escape);
                return state;
            }

            // Trigger Esc from the first accepted frame. A delayed test
            // continuation can otherwise arrive after the entry has settled.
            void InterruptOnFirstFrame(PresentedFrame frame)
            {
                if (!player.IsFullscreen) return;
                player.FramePresented -= InterruptOnFirstFrame;
                main.Dispatcher.InvokeAsync(() =>
                {
                    try { interrupted.TrySetResult(BeginExit()); }
                    catch (Exception error) { interrupted.TrySetException(error); }
                }, System.Windows.Threading.DispatcherPriority.Send);
            }

            if (interruptEntry) player.FramePresented += InterruptOnFirstFrame;
            await main.ToggleFullscreenOnDisplay(() => fullscreenBounds);
            FullscreenSession window;
            if (interruptEntry) window = await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            else
            {
                await WaitForFrames(before, expected);
                await Task.Delay(400);
                long settled = main.DiagnosticPresented;
                await Task.Delay(100);
                long count = settled - before;
                Require(main.DiagnosticPresented == settled && (main.MotionEnabled ? count >= expected && count <= 42 : count == 1),
                    "Fullscreen motion did not produce bounded redraws and settle when the source paused.");
                var animation = main.fullscreen!.Motion!;
                Require(!animation.RegionActive && (main.MotionEnabled ? animation.RegionUpdates > 3 : animation.RegionUpdates == 0),
                    "Fullscreen window motion did not apply and remove its rounded region.");
                window = BeginExit();
            }
            var motionState = window.Motion!;
            await window.Finished.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(4));
            CheckShareTarget(false);
            Require(!motionState.RegionActive && main.EmbeddedPreviewBounds() == target,
                "The shared window did not return to the original preview bounds.");
            int exitUpdates = motionState.RegionUpdates - updates;
            Require(main.fullscreen == null && (main.MotionEnabled ? exitUpdates > 3 : exitUpdates == 0),
                "Fullscreen exit did not reverse the motion or respect reduced motion.");
            Require(main.FullscreenButton.IsVisible, "The main window did not restore the fullscreen action.");
            if (main.MotionEnabled)
            {
                // Esc on the first maximized frame can reverse before any growth.
                bool fromPreview = interruptEntry && window.WasMaximized && fullscreenBounds.Contains(target!.Value);
                Require(motionState.FirstDockBounds is { } start && motionState.LandingBounds == target &&
                    (fromPreview ? motionState.FirstEntryBounds == target && start.Contains(target!.Value) : start.Size != target!.Value.Size),
                    $"Incorrect fullscreen return from {motionState.FirstDockBounds} to {motionState.LandingBounds}, expected {target}.");
                Require(fullscreenBounds.Contains(target!.Value) ? motionState.DockWindowMoves == 0 : motionState.DockWindowMoves > 0,
                    "The fullscreen window moved unnecessarily or failed to travel to the destination display.");
            }
            else Require(motionState.FirstEntryBounds == null && motionState.LandingBounds == null,
                "Reduced motion moved the fullscreen window.");
            await main.DiagnosticDisconnect();
            return (shown, updates, exitUpdates, motionState.DockWindowMoves, player.RepeatedPresentations - beforeExit);
        }

        async Task WaitForFrames(long before, int minimum = 3)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (main.DiagnosticPresented < before + minimum)
            {
                Require(timer.ElapsedMilliseconds < 5000, "The synthetic preview stopped presenting.");
                await Task.Delay(20);
            }
        }
    }
}


