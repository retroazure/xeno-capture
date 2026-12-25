using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Windows.Graphics.Capture;
using XenoCapture.UI;

namespace XenoCapture.Engine;

internal static class WindowCaptureDiagnostics
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    internal static async Task Run(string directory)
    {
        if (!GraphicsCaptureSession.IsSupported())
            throw new InvalidOperationException("Windows Graphics Capture is unavailable on this test machine.");

        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--share-fullscreen") >= 0)
        {
            await CheckFullscreenShare(directory);
            return;
        }

        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--high-rate") >= 0)
        {
            await CheckHighRate(directory);
            return;
        }

        int initialBuffers = Packet.LiveBuffers;
        var target = new Window
        {
            Title = "Xeno Capture synthetic receiver",
            Width = 320,
            Height = 220,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
            ShowInTaskbar = false,
            Background = Brushes.DeepSkyBlue
        };
        target.Show();

        bool targetClosed = false;
        try
        {
            nint window = new WindowInteropHelper(target).Handle;
            var first = new TaskCompletionSource<(int Width, int Height)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resized = new TaskCompletionSource<(int Width, int Height)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstInput = NewInput(window);
            int frameCount = 0;
            firstInput.Data += packet =>
            {
                Interlocked.Increment(ref frameCount);
                int center = (packet.Width * (packet.Height / 2) + packet.Width / 2) * 4;
                byte blue = packet.Bytes[center], red = packet.Bytes[center + 2];
                if (blue > 150 && red < 80) first.TrySetResult((packet.Width, packet.Height));
                if (red > 150 && blue < 80 && first.Task.IsCompletedSuccessfully && packet.Width > first.Task.Result.Width && packet.Height > first.Task.Result.Height)
                    resized.TrySetResult((packet.Width, packet.Height));
            };
            firstInput.Failed += error => { first.TrySetException(error); resized.TrySetException(error); };
            (int Width, int Height) initial, updated;
            try
            {
                await firstInput.Start().WaitAsync(Timeout);
                initial = await first.Task.WaitAsync(Timeout);
                target.Width = 420;
                target.Height = 280;
                target.Background = Brushes.OrangeRed;
                try { updated = await resized.Task.WaitAsync(Timeout); }
                catch (TimeoutException)
                {
                    throw new InvalidOperationException($"The receiver resize did not produce a matching frame after {Volatile.Read(ref frameCount)} frames. The test window measured {target.ActualWidth} × {target.ActualHeight}.");
                }
                if (updated.Width <= initial.Width || updated.Height <= initial.Height)
                    throw new InvalidOperationException("The window capture did not apply the new frame size.");
            }
            finally { await firstInput.Stop(); }
            int stoppedCount = Volatile.Read(ref frameCount);
            target.Background = Brushes.DeepSkyBlue;
            await Task.Delay(150);
            if (Volatile.Read(ref frameCount) != stoppedCount)
                throw new InvalidOperationException("A frame was published after window capture stopped.");

            var secondInput = NewInput(window);
            var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            secondInput.Data += _ => restarted.TrySetResult();
            secondInput.Failed += error => { restarted.TrySetException(error); closed.TrySetResult(error); };
            try
            {
                await secondInput.Start().WaitAsync(Timeout);
                await restarted.Task.WaitAsync(Timeout);
                target.Close();
                targetClosed = true;
                var reason = await closed.Task.WaitAsync(Timeout);
                if (!reason.Message.Contains("preview window closed", StringComparison.Ordinal))
                    throw new InvalidOperationException("Closing the test window did not retire its capture session.", reason);
            }
            finally { await secondInput.Stop(); }

            if (Packet.LiveBuffers != initialBuffers)
                throw new InvalidOperationException("A window capture frame buffer was retained after stopping.");
            File.WriteAllText(Path.Combine(directory, "results.json"), JsonSerializer.Serialize(new
            {
                passed = true,
                initialWidth = initial.Width,
                initialHeight = initial.Height,
                resizedWidth = updated.Width,
                resizedHeight = updated.Height,
                disconnected = true,
                receiverClosed = true,
                retainedBuffers = Packet.LiveBuffers - initialBuffers
            }));
        }
        finally
        {
            if (!targetClosed) target.Close();
        }
    }

    // One capture item follows the app across every transition. Sample the
    // changing gray test signal inside the video, away from the controls.
    static async Task CheckFullscreenShare(string directory)
    {
        int initialBuffers = Packet.LiveBuffers;
        var source = new TestCaptureBackend { Produce = true };
        var main = new MainWindow(false, false, (_, _) =>
            new CaptureStream(() => source, TimeSpan.FromSeconds(2))) { ShowActivated = false };
        var samples = new System.Collections.Generic.List<object>();
        try
        {
            main.Show();
            main.DiagnosticPrepareInput();
            await main.DiagnosticConnect();
            var handle = new WindowInteropHelper(main).Handle;
            var video = main.DiagnosticEmbedded.Handle;
            var share = NewInput(handle);
            var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            share.Failed += error => failure.TrySetResult(error);
            try
            {
                await share.Start().WaitAsync(Timeout);
                var original = await Observe("preview");
                foreach (var display in System.Windows.Forms.Screen.AllScreens)
                {
                    await main.DiagnosticFullscreenOnDisplay(display.Bounds);
                    await Observe("fullscreen", (display.Bounds.Width, display.Bounds.Height));
                    await ObserveExit();
                    await Observe("restored", original);

                    var placement = WindowPlacement.Capture(handle);
                    var area = display.WorkingArea;
                    WindowPlacement.Position(handle, new System.Drawing.Rectangle(area.X + 20, area.Y + 20,
                        Math.Min(1240, area.Width - 40), Math.Min(850, area.Height - 40)));
                    main.WindowState = WindowState.Maximized;
                    var maximized = await Observe("maximized");
                    await main.DiagnosticFullscreenOnDisplay(display.Bounds);
                    await Observe("fullscreen from maximized", (display.Bounds.Width, display.Bounds.Height));
                    await ObserveExit();
                    await Observe("restored maximized", maximized);
                    if (main.WindowState != WindowState.Maximized)
                        throw new InvalidOperationException("Fullscreen lost the maximized window state.");
                    main.WindowState = WindowState.Normal;
                    placement.Restore(handle, minimized: false);
                    await Observe("normal", original);
                }
            }
            finally { await share.Stop(); }

            async Task ObserveExit()
            {
                // Sample only this synthetic window, including the handoff to
                // the restored controls. The video can move anywhere on it.
                int frames = 0, missing = 0, flashes = 0;
                void Sample(Packet packet)
                {
                    int gray = 0, bright = 0, total = 0;
                    for (int y = 8; y < packet.Height; y += 16)
                    for (int x = 8; x < packet.Width; x += 16)
                    {
                        int index = (y * packet.Width + x) * 4;
                        int b = packet.Bytes[index], g = packet.Bytes[index + 1], r = packet.Bytes[index + 2];
                        if (b is >= 36 and <= 175 && Math.Abs(b - r) <= 2 && Math.Abs(g - r) <= 2) gray++;
                        if (b > 235 && g > 235 && r > 235) bright++;
                        total++;
                    }
                    Interlocked.Increment(ref frames);
                    if (gray * 100 < total) Interlocked.Increment(ref missing);
                    if (bright * 10 > total * 9) Interlocked.Increment(ref flashes);
                }
                share.Data += Sample;
                try
                {
                    await main.DiagnosticWindowed();
                    await Task.Delay(150);
                }
                finally { share.Data -= Sample; }
                samples.Add(new { stage = "exit", frames, missing, flashes });
                if (frames == 0 || missing != 0 || flashes != 0)
                    throw new InvalidOperationException($"Exit capture sampled {frames} frames, {missing} without video and {flashes} white flashes.");
            }

            async Task<(int, int)> Observe(string stage, (int, int)? expected = null)
            {
                await Task.Delay(450);
                if (new WindowInteropHelper(main).Handle != handle || main.DiagnosticEmbedded.Handle != video)
                    throw new InvalidOperationException($"Share target changed at {stage}.");
                var changed = new TaskCompletionSource<(int, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
                int first = -1;
                int lastWidth = 0, lastHeight = 0;
                void Sample(Packet packet)
                {
                    lastWidth = packet.Width;
                    lastHeight = packet.Height;
                    if (expected.HasValue && expected.Value != (packet.Width, packet.Height)) return;
                    int offset = (packet.Width * (packet.Height / 2) + packet.Width / 3) * 4;
                    int gray = packet.Bytes[offset];
                    if (gray is < 36 or > 175 || Math.Abs(gray - packet.Bytes[offset + 2]) > 2) return;
                    if (first < 0) first = gray;
                    if (Math.Abs(gray - first) >= 5) changed.TrySetResult((packet.Width, packet.Height));
                }
                share.Data += Sample;
                try
                {
                    if (await Task.WhenAny(changed.Task, failure.Task, Task.Delay(Timeout)) == failure.Task)
                        throw await failure.Task;
                    if (!changed.Task.IsCompletedSuccessfully)
                        throw new InvalidOperationException($"Did not capture changing video at {stage}. Expected {expected}, received {lastWidth} × {lastHeight}.");
                    var (width, height) = await changed.Task;
                    samples.Add(new { stage, width, height });
                    return (width, height);
                }
                finally { share.Data -= Sample; }
            }
        }
        finally { await main.DiagnosticClose(); }
        if (Packet.LiveBuffers != initialBuffers)
            throw new InvalidOperationException("Sharing retained capture buffers after shutdown.");
        File.WriteAllText(Path.Combine(directory, "results.json"),
            JsonSerializer.Serialize(new { passed = true, captureItems = 1, samples }));
    }

    static async Task CheckHighRate(string directory)
    {
        const int width = 320, height = 220, inputFps = 120;
        int initialBuffers = Packet.LiveBuffers;
        var target = new Window
        {
            Title = "Xeno Capture high-rate receiver diagnostic",
            Width = width,
            Height = height,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        target.SourceInitialized += (_, _) =>
        {
            nint handle = new WindowInteropHelper(target).Handle;
            if (!WindowPlacement.TryPosition(handle, new System.Drawing.Rectangle(30000, 30000, width, height)))
                throw new InvalidOperationException("Could not position the off-screen test receiver.");
        };
        target.Show();
        try
        {
            nint window = new WindowInteropHelper(target).Handle;
            var input = NewInput(window, highFrameRate: true);
            var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            int captured = 0;
            int lastRed = -1;
            input.Data += packet =>
            {
                byte red = packet.Bytes[(packet.Width * (packet.Height / 2) + packet.Width / 2) * 4 + 2];
                if (red == lastRed) return;
                lastRed = red;
                Interlocked.Increment(ref captured);
            };
            input.Failed += error => failed.TrySetResult(error);
            try
            {
                await input.Start().WaitAsync(Timeout);
                var playback = Task.Run(() =>
                {
                    using var renderer = new D3DPreview(window, width, height);
                    using var frame = new Packet(width * height * 4, width: width, height: height);
                    using var signal = new AutoResetEvent(false);
                    using var waiter = new FrameDeadlineWaiter(signal);
                    long start = Clock.Now;
                    for (int i = 0; i < inputFps * 3; i++)
                    {
                        waiter.WaitUntil(start + i * TimeSpan.TicksPerSecond / inputFps);
                        if (renderer.WaitForFrameSlot(signal.SafeWaitHandle.DangerousGetHandle(), 8) != FrameSlotWait.Ready)
                            continue;
                        Array.Fill(frame.Bytes, (byte)i, 0, frame.Length);
                        renderer.Draw(frame, 0);
                        renderer.Present(allowBlocking: false, syncInterval: 0);
                    }
                });
                await Task.Delay(400);
                int before = Volatile.Read(ref captured);
                var clock = Stopwatch.StartNew();
                if (await Task.WhenAny(playback, failed.Task).WaitAsync(Timeout) == failed.Task)
                    throw await failed.Task;
                await playback;
                double measuredFps = (Volatile.Read(ref captured) - before) / clock.Elapsed.TotalSeconds;
                if (measuredFps <= 60)
                    throw new InvalidOperationException($"Off-screen capture delivered only {measuredFps:F1} distinct FPS.");
                File.WriteAllText(Path.Combine(directory, "results.json"), JsonSerializer.Serialize(new
                {
                    passed = true, sourceFps = inputFps, capturedFps = measuredFps, physicalPhone = false
                }));
            }
            finally { await input.Stop(); }
        }
        finally { target.Close(); }

        if (Packet.LiveBuffers != initialBuffers)
            throw new InvalidOperationException("A high-rate capture buffer was retained after stopping.");
    }

    static CaptureStream NewInput(nint window, bool highFrameRate = false)
    {
        var item = WindowCaptureBackend.CreateItem(window);
        return new CaptureStream(() => new WindowCaptureBackend(item, highFrameRate), TimeSpan.FromSeconds(2));
    }
}
