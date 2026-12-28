using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Media;
using XenoCapture.Engine;
using XenoCapture.UI;
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
#if XENO_RUST
using Screen = XenoCapture.Engine.Display;
#else
using Screen = System.Windows.Forms.Screen;
#endif

namespace XenoCapture;

public partial class MainWindow
{
    sealed record DisplayChoice(string? Device, string Label)
    {
        public override string ToString() => Label;
    }
    string? fullscreenDisplayDevice;
    bool refreshingFullscreenDisplays;

    void FullscreenDisplayOpened(object sender, EventArgs e) => RefreshFullscreenDisplays();

    void RefreshFullscreenDisplays()
    {
        var choices = Screen.AllScreens.OrderBy(screen => screen.DeviceName, StringComparer.OrdinalIgnoreCase)
            .Select(screen => new DisplayChoice(screen.DeviceName,
                $"{screen.DeviceName[(screen.DeviceName.LastIndexOf('\\') + 1)..]} · {screen.Bounds.Width} × {screen.Bounds.Height}"
                + (screen.Primary ? " · Primary" : "")))
            .Prepend(new DisplayChoice(null, "Same display as the app")).ToList();
        if (fullscreenDisplayDevice != null && choices.All(choice => choice.Device != fullscreenDisplayDevice))
            choices.Add(new DisplayChoice(fullscreenDisplayDevice, "Saved display unavailable · Using app display"));

        refreshingFullscreenDisplays = true;
        try
        {
            FullscreenDisplay.ItemsSource = choices;
            FullscreenDisplay.SelectedItem = choices.Find(choice => choice.Device == fullscreenDisplayDevice);
        }
        finally { refreshingFullscreenDisplays = false; }
    }

    void FullscreenDisplayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingFullscreenDisplays || FullscreenDisplay.SelectedItem is not DisplayChoice choice) return;
        fullscreenDisplayDevice = choice.Device;
        if (IsLoaded) SaveSettings();
    }

    System.Drawing.Rectangle ResolveFullscreenBounds()
    {
        if (fullscreenDisplayDevice != null)
        {
            var selected = Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == fullscreenDisplayDevice);
            if (selected != null) return selected.Bounds;
        }
        return Screen.FromHandle(new WindowInteropHelper(this).Handle).Bounds;
    }

    System.Drawing.Rectangle? EmbeddedPreviewBounds()
    {
        if (!IsVisible || WindowState == WindowState.Minimized || !PreviewSurface.IsVisible || PresentationSource.FromVisual(PreviewSurface) == null)
            return null;
        var topLeft = PreviewSurface.PointToScreen(new Point());
        var bottomRight = PreviewSurface.PointToScreen(new Point(PreviewSurface.ActualWidth, PreviewSurface.ActualHeight));
        var bounds = System.Drawing.Rectangle.FromLTRB((int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y),
            (int)Math.Round(bottomRight.X), (int)Math.Round(bottomRight.Y));
        return bounds.Width > 1 && bounds.Height > 1 ? bounds : null;
    }

    void FullscreenEdgeSmoothingChanged(object sender, RoutedEventArgs e)
    {
        if (fullscreen != null) embeddedPreview.EdgeSmoothing = FullscreenEdgeSmoothing.IsChecked == true;
        if (IsLoaded) SaveSettings();
    }

    async void Fullscreen(object sender, RoutedEventArgs e) => await RunUi(ToggleFullscreen);
    Task ToggleFullscreen() => ToggleFullscreenOnDisplay(ResolveFullscreenBounds);

    // Keep the main window, video HWND and DXGI swap chain alive. Only the
    // window placement, controls and preview viewport change during F11.
    sealed class FullscreenSession
    {
        internal readonly WindowPlacement Placement;
        internal readonly bool WasMaximized;
        internal readonly System.Drawing.Rectangle? Landing;
        internal readonly Func<System.Drawing.Rectangle> Display;
        internal readonly double MinWidth, MinHeight;
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal FullscreenExitControl? Controls;
        internal FullscreenWindowPop? Motion;
        internal bool Exiting;
        internal Button? DiagnosticExitButton => Controls?.VisibleButton;

        internal FullscreenSession(MainWindow window, Func<System.Drawing.Rectangle> display)
        {
            Placement = WindowPlacement.Capture(new WindowInteropHelper(window).Handle);
            WasMaximized = window.WindowState == WindowState.Maximized;
            Landing = window.EmbeddedPreviewBounds();
            Display = display;
            MinWidth = window.MinWidth;
            MinHeight = window.MinHeight;
        }
    }

    // Fullscreen already animates the live video. Windows would otherwise
    // add its own restore/maximize zoom when we change the saved placement.
    // Scope this to the synchronous placement change on Xeno's window.
    readonly struct FullscreenPlacementScope : IDisposable
    {
        const uint TransitionsForceDisabled = 3; // DWMWA_TRANSITIONS_FORCEDISABLED
        readonly nint window;

        internal FullscreenPlacementScope(MainWindow owner, FullscreenSession state)
        {
            if (!state.WasMaximized || owner.WindowState == WindowState.Minimized) return;
            var hwnd = new WindowInteropHelper(owner).Handle;
            int disable = 1;
            if (DwmSetWindowAttribute(hwnd, TransitionsForceDisabled, ref disable, sizeof(int)) >= 0)
                window = hwnd;
        }

        public void Dispose()
        {
            if (window == 0) return;
            int disable = 0;
            _ = DwmSetWindowAttribute(window, TransitionsForceDisabled, ref disable, sizeof(int));
        }
    }

    void FitFullscreen()
    {
        if (fullscreen is not { Exiting: false } state || closing || WindowState == WindowState.Minimized) return;
        state.Controls?.Hide();
        var bounds = state.Display();
        WindowPlacement.Position(new WindowInteropHelper(this).Handle, bounds);
        embeddedPreview.SetFullscreenViewportSize(bounds.Width, bounds.Height);
        UpdateLayout();
    }

    void RefreshFullscreen(object? sender, EventArgs e)
    {
        if (fullscreen is not { Exiting: false } state) return;
        state.Controls?.Hide();
        if (WindowState != WindowState.Minimized)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (fullscreen != state) return;
                try { FitFullscreen(); }
                catch (System.ComponentModel.Win32Exception error)
                {
                    SetStatus(FriendlyError(error), true);
                    PostUi(() => fullscreen == state ? ToggleFullscreen() : Task.CompletedTask);
                }
            }));
    }

    void EnterFullscreen(FullscreenSession state, bool animate)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        FullscreenExpansion? expansion = null;
        if (animate && state.WasMaximized && state.Landing is { } preview)
        {
            // Read the monitor before restoring the normal window, which may
            // have last been positioned on another display.
            var source = Screen.FromHandle(hwnd).Bounds;
            if (source.Contains(preview)) expansion = new FullscreenExpansion(source, preview);
        }
        fullscreen = state;
        HideWindowDock(this, EventArgs.Empty);
        FeedbackPopup.IsOpen = false;
        AppLayout.Visibility = Visibility.Collapsed;
        PlayerLayout.Background = Brushes.Black;
        using var placement = new FullscreenPlacementScope(this, state);
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        MinWidth = MinHeight = 0;
        // WindowChrome already extends the client area across the title bar.
        // Leave it attached so Windows never paints a temporary system frame.
        FitFullscreen();
        StateChanged += RefreshFullscreen;
        state.Motion = new FullscreenWindowPop(hwnd, embeddedPreview, animate, expansion);
        state.Controls = new FullscreenExitControl(this, embeddedPreview,
            () => PostUi(() => fullscreen == state ? ToggleFullscreen() : Task.CompletedTask),
            () => state.Motion.RegionActive, () => MotionEnabled);
    }

    void RestoreWindow(FullscreenSession state)
    {
        if (fullscreen != state) return;
        state.Exiting = true;
        StateChanged -= RefreshFullscreen;
        state.Controls?.Dispose();
        using var placement = new FullscreenPlacementScope(this, state);
        state.Motion?.Stop(clear: true, redraw: false);
        try
        {
            if (!closing)
            {
                MinWidth = state.MinWidth;
                MinHeight = state.MinHeight;
                // A maximize can pass through the normal restore size first.
                // Keep the controls collapsed until the final client size is known.
                try { state.Placement.Restore(new WindowInteropHelper(this).Handle, WindowState == WindowState.Minimized); }
                finally
                {
                    AppLayout.Visibility = Visibility.Visible;
                    PlayerLayout.Background = null;
                }
                UpdateLayout();
            }
        }
        finally
        {
            fullscreen = null;
            state.Finished.TrySetResult();
        }
    }

    async Task ToggleFullscreenOnDisplay(Func<System.Drawing.Rectangle> displayBounds)
    {
        if (fullscreenTransition || closing || !Connected || !sessions.Active || Interlocked.Read(ref lastFrameAt) == 0) return;
        fullscreenTransition = true;
        var leaving = fullscreen;
        int session = sessions.Generation;
        bool Current() => sessions.IsCurrent(session) && !closing;
        try
        {
            PlayCue(leaving != null ? InterfaceCue.FullscreenExit : InterfaceCue.Tap);
            if (leaving != null)
            {
                leaving.Exiting = true;
                leaving.Controls?.Hide();
                if (MotionEnabled && leaving.Motion != null && leaving.Landing is { } target && WindowState != WindowState.Minimized)
                {
                    try { await leaving.Motion.PlayExitAsync(target); }
                    catch (InvalidOperationException error) { SetStatus(FriendlyError(error), true); }
                }
            }
            if (!Current()) return;
            await embeddedPreview.PauseForLayoutAsync();
            if (!Current()) return;
            try
            {
                if (leaving != null) RestoreWindow(leaving);
                else EnterFullscreen(new FullscreenSession(this, displayBounds), MotionEnabled);
            }
            catch
            {
                if (fullscreen is { } failed) RestoreWindow(failed);
                throw;
            }
            finally
            {
                if (Current())
                {
                    bool full = fullscreen != null;
                    embeddedPreview.EdgeSmoothing = full && FullscreenEdgeSmoothing.IsChecked == true;
                    embeddedPreview.SteadyFullscreenPacing = full && SelectedSteadyFullscreenPacing;
                    embeddedPreview.ResumeAfterLayout(full, MotionEnabled, fullscreen?.Motion?.Expansion);
                    lock (frameGate) { if (latest != null) embeddedPreview.Submit(latest); }
                    if (discoverHardware && IsActive)
                    {
                        if (full) embeddedPreview.Focus();
                        else FullscreenButton.Focus();
                    }
                }
            }
        }
        finally { fullscreenTransition = false; }
    }

    async void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (DismissWindowDock(e)) return;
        if (e.Key != Key.F11 && !(fullscreen != null && e.Key == Key.Escape)) return;
        e.Handled = true;
        if (!e.IsRepeat) await RunUi(ToggleFullscreen);
    }
}
