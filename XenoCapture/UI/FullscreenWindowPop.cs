using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Threading;
using XenoCapture.Engine;

namespace XenoCapture.UI;

internal static class FullscreenMotion
{
    internal const long Duration = 3_400_000; // 340 ms in capture-clock ticks.

    internal static float Scale(long elapsed)
    {
#if XENO_RUST
        return RustCore.xeno_scale(elapsed);
#else
        double progress = Math.Clamp(elapsed / (double)Duration, 0, 1);
        if (progress < .68)
        {
            double remaining = 1 - progress / .68;
            return (float)(.994 - .414 * remaining * remaining * remaining);
        }
        if (progress < .84)
            return (float)(.994 - .019 * Smooth((progress - .68) / .16));
        return (float)(.975 + .025 * Smooth((progress - .84) / .16));
#endif
    }

    internal static double Smooth(double progress) => progress * progress * (3 - 2 * progress);
}

// The centered pop can start smaller than a maximized preview. Reuse its
// curve, including the bounce, to animate the four preview margins to zero.
internal sealed class FullscreenExpansion(Rectangle source, Rectangle preview)
{
    static readonly float initialScale = FullscreenMotion.Scale(0);
    internal volatile float PresentedScale;
    internal volatile Action? NotifyFrame;

    internal Rectangle Clip(int width, int height, float scale)
    {
        // On the original monitor the first frame is pixel exact. A different
        // destination preserves the relative position, including at another DPI.
        double remaining = Math.Clamp((1.0 - scale) / (1.0 - initialScale), 0, 1);
        int X(int margin) => (int)Math.Round(margin * remaining * width / source.Width);
        int Y(int margin) => (int)Math.Round(margin * remaining * height / source.Height);
        return Rectangle.FromLTRB(X(preview.Left - source.Left), Y(preview.Top - source.Top),
            width - X(source.Right - preview.Right), height - Y(source.Bottom - preview.Bottom));
    }
}

// The UI window and the video draw use the same screen-space animation sample.
internal sealed class FullscreenDockMotion(Rectangle window, Rectangle start, Rectangle target, int startDiameter,
    Action? notifyFrame = null)
{
    readonly bool fixedWindow = window.Contains(target);
    internal Size CanvasSize { get; } = new(Math.Max(window.Width, target.Width), Math.Max(window.Height, target.Height));
    long startedAt, presentedAt, pausedTicks;
    internal long PresentedAt => Volatile.Read(ref presentedAt);
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The compositor can miss a few refreshes when leaving fullscreen.
    // Ease through that interruption instead of jumping ahead by its full
    // duration. Limit the extra time well inside the exit timeout.
    internal long NextPose(long now, long interval)
    {
#if XENO_RUST
        return RustCore.xeno_next_pose(now, interval, PresentedAt, ref pausedTicks);
#else
        long previous = PresentedAt;
        if (previous == 0) return now;
        long maxStep = Math.Max(90_000, interval * 3 / 2);
        long late = now - pausedTicks - previous - maxStep;
        if (late > 0) pausedTicks = Math.Min(600_000, pausedTicks + late);
        return now - pausedTicks;
#endif
    }

    internal void Presented(long sampleTime)
    {
        if (startedAt == 0) Volatile.Write(ref startedAt, sampleTime);
        Volatile.Write(ref presentedAt, sampleTime);
        notifyFrame?.Invoke();
    }
    internal bool Landed { get; set; }

    internal (Rectangle Window, Rectangle Clip, int Diameter, bool Complete) Sample(long now)
    {
        long started = Volatile.Read(ref startedAt);
#if XENO_RUST
        var pose = RustCore.xeno_dock(window, start, target, startDiameter, fixedWindow ? 1 : 0, started == 0 ? 0 : now - started);
        return (pose.Window, pose.Clip, pose.Diameter, pose.Complete != 0);
#else
        double progress = started == 0 ? 0 : Math.Clamp((now - started) / (double)FullscreenMotion.Duration, 0, 1);
        // A quick glide that brakes before the preview. Compress by 1.6%
        // around its center, then settle without overshooting its edges.
        const double arrival = .82;
        double t = Math.Min(1, progress / arrival);
        double eased = t * t * t * (20 + t * (-45 + t * (36 - 10 * t)));
        double settle = FullscreenMotion.Smooth(Math.Max(0, progress - arrival) / (1 - arrival));
        double inset = .008 * eased * (1 - settle);
        int Blend(int a, int b) => (int)Math.Round(a + (b - a) * eased);
        int dx = (int)Math.Round(target.Width * inset), dy = (int)Math.Round(target.Height * inset);
        var visible = Rectangle.FromLTRB(Blend(start.Left, target.Left) + dx, Blend(start.Top, target.Top) + dy,
            Blend(start.Right, target.Right) - dx, Blend(start.Bottom, target.Bottom) - dy);
        // On the same display we can dock by clipping a stationary swap chain.
        // A destination outside it needs the fixed-size canvas to travel.
        var outer = fixedWindow ? window : new Rectangle(
            visible.X - (CanvasSize.Width - visible.Width) / 2,
            visible.Y - (CanvasSize.Height - visible.Height) / 2, CanvasSize.Width, CanvasSize.Height);
        var clip = new Rectangle(visible.X - outer.X, visible.Y - outer.Y, visible.Width, visible.Height);
        double round = Math.Sin(Math.PI * progress);
        int diameter = (int)Math.Round(startDiameter * (1 - eased) + 64 * round * round);
        return (outer, clip, diameter, progress >= 1);
#endif
    }
}

// Change the visible region of the real window while keeping its swap chain at a stable size.
internal sealed class FullscreenWindowPop
{
    readonly nint hwnd;
    readonly Direct3DHost host;
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    readonly Action applyQueuedMotionFrame;
    int motionFrameQueued;
    readonly long openedAt = Clock.Now;
    (int Left, int Top, int Right, int Bottom, int Diameter) previous;
    bool rendering;
    FullscreenDockMotion? docking;
    long appliedSample;
    float appliedEntryScale;
    Rectangle dockWindow;
    internal int DockWindowMoves { get; private set; }
    internal Rectangle? LandingBounds { get; private set; }
    internal Rectangle? FirstDockBounds { get; private set; }
    internal bool RegionActive { get; private set; }
    internal int RegionUpdates { get; private set; }

    internal FullscreenExpansion? Expansion { get; }
    internal Rectangle? FirstEntryBounds { get; private set; }

    internal FullscreenWindowPop(nint hwnd, Direct3DHost host, bool animateEntry, FullscreenExpansion? expansion)
    {
        this.hwnd = hwnd;
        this.host = host;
        Expansion = expansion;
        applyQueuedMotionFrame = ApplyQueuedMotionFrame;
        if (expansion != null) expansion.NotifyFrame = QueueMotionFrame;
        if (animateEntry)
        {
            Apply(0);
            StartRendering();
        }
    }

    void StartRendering()
    {
        if (rendering) return;
        CompositionTarget.Rendering += Render;
        rendering = true;
    }

    internal static Rectangle? WindowBounds(nint hwnd) =>
        GetWindowRect(hwnd, out var bounds)
            ? Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)
            : null;

    internal async Task<bool> PlayExitAsync(Rectangle target)
    {
        if (WindowBounds(hwnd) is not { } window) return false;
        var start = RegionActive
            ? Rectangle.FromLTRB(window.X + previous.Left, window.Y + previous.Top, window.X + previous.Right, window.Y + previous.Bottom)
            : window;
        if (start.Width < 2 || start.Height < 2) return false;

        var motion = new FullscreenDockMotion(window, start, target, RegionActive ? previous.Diameter : 0, QueueMotionFrame);
        dockWindow = window;
        var first = motion.Sample(0);
        if (first.Window != window && !ApplyDockSample(first.Window, first.Clip, first.Diameter)) return false;

        docking = motion;
        if (!host.StartFullscreenExit(motion)) return false;
        StartRendering();
        // Bound teardown if the desktop or renderer stops delivering frames.
        await Task.WhenAny(motion.Finished.Task, Task.Delay(TimeSpan.FromMilliseconds(FullscreenMotion.Duration / 10_000.0 + 180)));
        return motion.Landed;
    }

    void QueueMotionFrame()
    {
        // Apply the latest accepted video pose without waiting for another WPF
        // composition tick. A busy dispatcher only needs the newest pose.
        if (Interlocked.Exchange(ref motionFrameQueued, 1) == 0)
            dispatcher.BeginInvoke(DispatcherPriority.Render, applyQueuedMotionFrame);
    }

    void ApplyQueuedMotionFrame()
    {
        Volatile.Write(ref motionFrameQueued, 0);
        if (rendering) RenderFrame();
    }

    void ApplyLatestDockFrame(FullscreenDockMotion motion)
    {
        long sampleTime = motion.PresentedAt;
        if (sampleTime == 0 || sampleTime == appliedSample) return;
        var sample = motion.Sample(sampleTime);
        if (!ApplyDockSample(sample.Window, sample.Clip, sample.Diameter)) return;
        appliedSample = sampleTime;
        var visible = sample.Clip;
        visible.Offset(sample.Window.Location);
        FirstDockBounds ??= visible;
        if (sample.Complete)
        {
            LandingBounds = visible;
            motion.Landed = true;
            Stop(clear: false);
        }
    }

    void Render(object? sender, EventArgs e) => RenderFrame();

    void RenderFrame()
    {
        if (docking is { } motion)
        {
            // Retry a move if a DPI change interrupted it.
            ApplyLatestDockFrame(motion);
            return;
        }
        long now = Clock.Now;
        long start = host.FullscreenEntryStarted;
        // Give a cold renderer time to show its first image, then run the
        // window motion even if the input or AI startup is still waiting.
        if (start == 0 && now - openedAt >= 3_000_000)
            start = host.StartFullscreenEntry(now);
        long elapsed = start == 0 ? 0 : now - start;
        if (elapsed >= FullscreenMotion.Duration || Expansion?.PresentedScale == 1) Stop(clear: true);
        else Apply(elapsed);
    }

    bool ApplyDockSample(Rectangle window, Rectangle clip, int diameter)
    {
        if (dockWindow != window)
        {
            // A DPI change can reposition a moving window. Retry on the next composition tick.
            if (!WindowPlacement.TryPosition(hwnd, window) || WindowBounds(hwnd) != window) return false;
            dockWindow = window;
            DockWindowMoves++;
        }
        return ApplyRegion(clip, diameter);
    }

    void Apply(long elapsed)
    {
        float scale = Expansion?.PresentedScale ?? 0;
        if (scale > 0 && scale == appliedEntryScale) return;
        if (!GetWindowRect(hwnd, out var bounds)) return;
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        if (width < 2 || height < 2) return;
        // Follow the last accepted video draw instead of revealing pixels
        // ahead of the renderer. Keep the existing clock for cold startup.
        if (scale == 0) scale = FullscreenMotion.Scale(elapsed);
        Rectangle clip;
        if (Expansion != null) clip = Expansion.Clip(width, height, scale);
        else
        {
            int x = (int)Math.Round(width * (1 - scale) / 2);
            int y = (int)Math.Round(height * (1 - scale) / 2);
            clip = Rectangle.FromLTRB(x, y, width - x, height - y);
        }
        double remaining = 1 - Math.Clamp(elapsed / (double)FullscreenMotion.Duration, 0, 1);
        int diameter = Math.Max(2, (int)Math.Round(Math.Clamp(height * .085, 26, 96) * remaining));
        if (!ApplyRegion(clip, diameter)) return;
        appliedEntryScale = scale;
        FirstEntryBounds ??= new Rectangle(bounds.Left + clip.Left, bounds.Top + clip.Top, clip.Width, clip.Height);
    }

    bool ApplyRegion(Rectangle clip, int diameter)
    {
        var shape = (clip.Left, clip.Top, clip.Right, clip.Bottom, diameter);
        if (shape == previous) return true;
        nint region = diameter > 1
            ? CreateRoundRectRgn(clip.Left, clip.Top, clip.Right, clip.Bottom, diameter, diameter)
            : CreateRectRgn(clip.Left, clip.Top, clip.Right, clip.Bottom);
        if (region == 0) return false;
        // The accepted DXGI frame already paints the visible pixels. Asking
        // USER32 to repaint the frame as well causes a flash on each crop.
        bool redraw = docking == null && (Expansion == null || !RegionActive);
        if (SetWindowRgn(hwnd, region, redraw) == 0)
        {
            DeleteObject(region);
            return false;
        }
        // Windows takes ownership after a successful SetWindowRgn call.
        previous = shape;
        RegionActive = true;
        RegionUpdates++;
        return true;
    }

    internal void Stop(bool clear, bool redraw = true)
    {
        if (Expansion != null) Expansion.NotifyFrame = null;
        if (rendering) { CompositionTarget.Rendering -= Render; rendering = false; }
        if (clear && RegionActive && SetWindowRgn(hwnd, 0, redraw) != 0)
        {
            RegionActive = false;
            previous = default;
        }
        docking?.Finished.TrySetResult();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetWindowRect(nint window, out WindowRect rect);

    [DllImport("user32.dll", ExactSpelling = true)]
    static extern int SetWindowRgn(nint window, nint region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeleteObject(nint handle);
}
