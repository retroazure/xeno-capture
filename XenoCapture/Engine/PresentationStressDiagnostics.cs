using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using XenoCapture.UI;

namespace XenoCapture.Engine;
internal static class PresentationStressDiagnostics
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeWaitHandle CreateWaitableTimerEx(nint attributes, string? name, uint flags, uint access);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, nint callback, nint argument, [MarshalAs(UnmanagedType.Bool)] bool resume);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForMultipleObjects(uint count, nint[] handles, [MarshalAs(UnmanagedType.Bool)] bool all, uint milliseconds);
    static async Task WaitFor(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition()) { if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException("Presentation check timed out."); await Task.Delay(5); }
    }
    static long Submit(Direct3DHost host, int index = 0)
    {
        using var frame = TestSignal.Frame(index, 320, 180);
        frame.Time = Clock.Now; frame.Duration = 166_667;
        host.Submit(frame); return frame.Time;
    }
    public static async Task Run(string folder, bool includeSoak = true, int cycles = 20, PreviewUpscaler upscaler = PreviewUpscaler.Standard)
    {
        Directory.CreateDirectory(folder); int bufferBaseline = Packet.LiveBuffers;
        var checks = new Dictionary<string, object>();
        CheckSourcePacingPolicy();
        checks["sourcePacingPolicy"] = "pass";
        checks["steadyFullscreenCadencePolicy"] = CheckSteadyFullscreenCadence();
        checks["quantizedSourceClock"] = CheckQuantizedClock();
        checks["adaptiveSourcePacing"] = CheckAdaptiveSourcePacing();
        void Save() => File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
        void Stage(string text) => File.WriteAllText(Path.Combine(folder, "stage.txt"), text);
        if (Environment.GetCommandLineArgs().Contains("--gpu-load"))
        {
            bool paced = Environment.GetCommandLineArgs().Contains("--paced-load");
            // Separate process so the exact same workload can accompany an
            // older executable. Limit both GPU queue depth and wall time.
            checks["load"] = await Task.Run(() =>
            {
                using var apartment = new Apartment();
                using var frame = FrameGenerationDiagnostics.Pattern(0, 1920, 1080);
                using var renderer = new D3DPreview(0, 3840, 2160);
                using var staging = renderer.LoadStaging();
                renderer.Draw(frame, 0, PreviewUpscaler.Enhanced);
                Stage("load ready");
                var elapsed = Stopwatch.StartNew();
                // Vary the size of each burst independently of the foreground
                // build. Leave the original saturation test as the default.
                int batch = !paced ? 12 : Environment.GetCommandLineArgs().Contains("--heavy-load") ? 6 : 3;
                int draws = 0;
                while (elapsed.ElapsedMilliseconds < 21_000)
                {
                    renderer.RunLoadBatch(frame, staging, batch);
                    draws += batch;
                    if (paced) Thread.Sleep(1);
                }
                return new { draws, paced, batch, elapsedMs = elapsed.Elapsed.TotalMilliseconds };
            });
            checks["result"] = "PASS";
            Save();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--warp-lifecycle"))
        {
            Stage("Frame Warp source priority and stall");
            checks["warp"] = await CheckWarpLifecycle();
            await WaitFor(() => Direct3DHost.LiveRenderers == 0 && Packet.LiveBuffers == bufferBaseline);
            checks["result"] = "PASS";
            Save();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--benchmark-pan"))
        {
            Stage("Synthetic 1080p60 pan");
            if (Environment.GetCommandLineArgs().Contains("--write-clip"))
                checks["clip"] = await RecordingDiagnostics.WritePan(folder);
            else
                checks["pan"] = await MeasurePan(folder);
            checks["result"] = "PASS";
            Save();
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--source-policy-only") >= 0)
        {
            checks["result"] = "PASS";
            Stage("complete");
            Save();
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--startup-latency-only") >= 0)
        {
            Stage("preview startup");
            var cold = new List<double>();
            var warmed = new List<double>();
            for (int trial = 0; trial < 3; trial++)
            {
                cold.Add(await MeasurePreviewStartup(warmup: false));
                warmed.Add(await MeasurePreviewStartup(warmup: true));
            }
            await WaitFor(() => Direct3DHost.LiveRenderers == 0 && Packet.LiveBuffers == bufferBaseline);
            checks["coldFirstPresentMs"] = cold;
            checks["overlappedFirstPresentMs"] = warmed;
            checks["coldMedianMs"] = cold.Order().ElementAt(1);
            checks["overlappedMedianMs"] = warmed.Order().ElementAt(1);
            checks["inputOpenDelayMs"] = 200;
            checks["measuresMonitorScanout"] = false;
            checks["result"] = "PASS";
            Stage("complete");
            Save();
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--ai-motion-pacing") >= 0)
        {
            Stage("4K Ultra fullscreen motion pacing");
            checks["aiMotionPlayback"] = await RunNativePlayback(aiMotion: true);
            checks["result"] = "PASS";
            Stage("complete");
            Save();
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--steady-pacing-only") >= 0)
        {
            Stage("steady fullscreen source cadence");
            checks["steadyFullscreenPlayback"] = await RunNativePlayback(steadyOnly: true);
            checks["result"] = "PASS";
            Stage("complete");
            Save();
            return;
        }
        Stage("readiness race regressions");
        using (var host = new Direct3DHost { Active = true })
        {
            var window = new PreviewWindow(host) { Title = "Xeno Capture — presentation regression", Width = 640, Height = 360, ShowActivated = false };
            long presented = 0, lastPresentedTime = 0; Exception? failure = null;
            host.FramePresented += frame => { Interlocked.Exchange(ref lastPresentedTime, frame.Time); Interlocked.Increment(ref presented); }; host.Failed += ex => failure = ex;
            window.Show();
            async Task<double> NextFrame()
            {
                long before = Interlocked.Read(ref presented); var clock = Stopwatch.StartNew(); Submit(host);
                await WaitFor(() => Interlocked.Read(ref presented) > before || failure != null);
                if (failure != null) throw failure;
                return clock.Elapsed.TotalMilliseconds;
            }
            try
            {
                // A pending event is a notification, not ownership of a packet.
                host.DiagnosticWake(); await WaitFor(() => host.EmptyWakeups > 0);
                double idleWake = await NextFrame();
                checks["redundantWakeToPresentMs"] = idleWake; checks["frameWaitTimeouts"] = host.FrameWaitTimeouts; Save();
                if (idleWake > 70 || host.FrameWaitTimeouts != 0) throw new InvalidOperationException($"A notification without a frame starved DXGI readiness: {idleWake:F1} ms.");

                long skipped = host.SkippedAfterWait;
                host.DiagnosticBeforeFrameLatch = () => { host.DiagnosticBeforeFrameLatch = null; host.Active = false; };
                Submit(host); await WaitFor(() => host.SkippedAfterWait > skipped);
                host.Active = true;
                double resumed = await NextFrame(); checks["pauseAfterReadinessToResumeMs"] = resumed; Save();
                if (resumed > 70 || host.FrameWaitTimeouts != 0) throw new InvalidOperationException($"Pausing after acquiring readiness starved the resumed frame: {resumed:F1} ms.");

                long before = Interlocked.Read(ref presented), replacementTime = 0;
                host.DiagnosticBeforeFrameLatch = () => { host.DiagnosticBeforeFrameLatch = null; replacementTime = Submit(host, 1); };
                Submit(host); await WaitFor(() => Interlocked.Read(ref presented) > before);
                if (Interlocked.Read(ref lastPresentedTime) != replacementTime) throw new InvalidOperationException("The renderer presented a superseded frame after waiting.");
                checks["latestFrameLatching"] = "pass";
                double burst = await NextFrame(); checks["replacementDuringWaitToNextPresentMs"] = burst;
                checks["frameWaitTimeouts"] = host.FrameWaitTimeouts; Save();
                if (burst > 70 || host.FrameWaitTimeouts != 0) throw new InvalidOperationException($"Replacing the pending frame left a stale notification that stalled the next frame: {burst:F1} ms.");

                long newest = 0, firstAfterDraw = 0;
                void RecordFirst(PresentedFrame frame) => Interlocked.CompareExchange(ref firstAfterDraw, frame.Time, 0);
                host.FramePresented += RecordFirst;
                try
                {
                    host.DiagnosticAfterSourceDraw = () =>
                    {
                        host.DiagnosticAfterSourceDraw = null;
                        Thread.Sleep(25);
                        newest = Submit(host, 2);
                    };
                    // This must differ from the burst test's last frame so the
                    // automatic duplicate filter actually reaches the draw hook.
                    Submit(host, 3);
                    await WaitFor(() => Interlocked.Read(ref firstAfterDraw) != 0 || failure != null);
                    if (failure != null) throw failure;
                    if (Interlocked.Read(ref firstAfterDraw) != newest)
                        throw new InvalidOperationException("A slow draw presented the stale capture ahead of its replacement.");
                    checks["latestFrameAfterSlowDraw"] = "pass";
                }
                finally { host.FramePresented -= RecordFirst; }
            }
            finally
            {
                host.DiagnosticBeforeFrameLatch = null;
                host.DiagnosticAfterSourceDraw = null;
                await window.CloseAsync();
            }
        }
        if (!includeSoak)
        {
            await WaitFor(() => Direct3DHost.LiveRenderers == 0 && Packet.LiveBuffers == bufferBaseline);
            checks["usesPhysicalCaptureCard"] = false; checks["measuresMonitorScanout"] = false;
            checks["result"] = "PASS"; Stage("complete"); Save(); return;
        }
        Stage("1080p60 latest-frame playback under arrival jitter");
        checks["nativeSourcePlayback"] = await RunNativePlayback();
        Save();
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--native-pacing-only") >= 0)
        {
            checks["result"] = "PASS"; Stage("complete"); Save(); return;
        }
        Stage("1080p60 fullscreen transition soak");
        int sourceWidth = upscaler == PreviewUpscaler.Enhanced ? 1280 : 1920, sourceHeight = upscaler == PreviewUpscaler.Enhanced ? 720 : 1080;
        var source = new PacedVideoBackend(sourceWidth, sourceHeight);
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => source, TimeSpan.FromSeconds(2)))
        { ShowActivated = false, Width = 1080, Height = 760, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        var samples = new List<Dictionary<string, object>>(); var allFps = new List<double>();
        var recoveryTimes = new List<double>(); var ages = new List<double>(); object ageGate = new();
        int maxRenderers = 0; long timeouts = 0, enhancedFrames = 0;
        async Task Sample(string phase, int seconds)
        {
            var host = main.DiagnosticPreview ?? throw new InvalidOperationException("No active preview after transition.");
            long originalTimeouts = host.FrameWaitTimeouts;
            void OnPresent(PresentedFrame frame) { if (host.EnhancedUpscalingActive) System.Threading.Interlocked.Increment(ref enhancedFrames); lock (ageGate) ages.Add(Math.Max(0, (Clock.Now - frame.Time) / 10000.0)); }
            host.FramePresented += OnPresent;
            try
            {
                long before = main.DiagnosticPresented; var recovery = Stopwatch.StartNew();
                await WaitFor(() => main.DiagnosticPresented > before); recoveryTimes.Add(recovery.Elapsed.TotalMilliseconds);
                await Task.Delay(250); // Exclude the window transition from steady playback buckets.
                for (int second = 0; second < seconds; second++)
                {
                    Stage(phase + " : " + (second + 1));
                    before = main.DiagnosticPresented; long inputBefore = source.Frames; var clock = Stopwatch.StartNew();
                    await Task.Delay(1000); double elapsed = clock.Elapsed.TotalSeconds;
                    double fps = (main.DiagnosticPresented - before) / elapsed, input = (source.Frames - inputBefore) / elapsed;
                    maxRenderers = Math.Max(maxRenderers, Direct3DHost.LiveRenderers); allFps.Add(fps);
                    samples.Add(new() { ["phase"] = phase, ["shownFps"] = fps, ["inputFps"] = input });
                    checks["samples"] = samples; Save();
                    if (!main.DiagnosticConnected || fps < 40 || input < 45) throw new InvalidOperationException($"Playback slowed during {phase}: {fps:F1} shown / {input:F1} input FPS.");
                }
            }
            finally { host.FramePresented -= OnPresent; timeouts += host.FrameWaitTimeouts - originalTimeouts; }
        }
        main.Show();
        try
        {
            main.DiagnosticSelectUpscaler(upscaler); main.DiagnosticPrepareInput(); await main.DiagnosticConnectFullscreen(fastestMonitor: true);
            await Sample("initial fullscreen", 8);
            int baselineHandles = Process.GetCurrentProcess().HandleCount;

            for (int cycle = 0; cycle < cycles; cycle++)
            {
                await main.DiagnosticWindowed(); await Sample($"windowed {cycle + 1}", 2);
                if (Direct3DHost.LiveRenderers != 1) throw new InvalidOperationException("Closing fullscreen retained a render thread.");
                // Also resize the retained embedded swap chain between trips.
                main.Width = cycle % 2 == 0 ? 1160 : 1000;
                main.Height = cycle % 2 == 0 ? 800 : 700;
                await main.DiagnosticFullscreen(fastestMonitor: true); await Sample($"fullscreen {cycle + 1}", 2);
            }
            await main.DiagnosticWindowed(); await Sample("final windowed", 8);
            int finalHandles = Process.GetCurrentProcess().HandleCount;
            checks["fullscreenRoundTrips"] = cycles; checks["oneSecondPlaybackBuckets"] = allFps.Count;
            checks["minimumBucketFps"] = allFps.Min(); checks["averageBucketFps"] = allFps.Average();
            checks["maximumTransitionFirstFrameMs"] = recoveryTimes.Max(); checks["maximumLiveRenderers"] = maxRenderers;
            checks["frameWaitTimeoutsDuringSoak"] = timeouts; checks["handleCountBeforeCycles"] = baselineHandles; checks["handleCountAfterCycles"] = finalHandles;
            lock (ageGate) { ages.Sort(); checks["syntheticSampleAgeAtPresentP95Ms"] = ages[(int)((ages.Count - 1) * .95)]; }
        }
        finally { await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5)); }
        await WaitFor(() => Direct3DHost.LiveRenderers == 0 && Packet.LiveBuffers == bufferBaseline && MediaFoundationUsage.ActiveWorkers == 0 && MultimediaScheduling.ActiveRegistrations == 0);
        checks["renderersAfterClose"] = Direct3DHost.LiveRenderers; checks["pooledBuffersAfterClose"] = Packet.LiveBuffers - bufferBaseline;
        foreach (var item in source.CadenceStats()) checks[item.Key] = item.Value;
        checks["mediaWorkersAfterClose"] = MediaFoundationUsage.ActiveWorkers; checks["mmcssRegistrationsAfterClose"] = MultimediaScheduling.ActiveRegistrations;
        if (MultimediaScheduling.FailedReverts != 0) throw new InvalidOperationException("MMCSS failed to release a preview/capture thread registration.");
        checks["usesPhysicalCaptureCard"] = false; checks["measuresPhysicalPixelResponse"] = false; checks["syntheticInput"] = $"{sourceWidth}x{sourceHeight} NV12 at 60 FPS"; checks["previewUpscaler"] = upscaler.ToString(); checks["enhancedFrames"] = System.Threading.Interlocked.Read(ref enhancedFrames);
        if (upscaler == PreviewUpscaler.Enhanced && enhancedFrames == 0) throw new InvalidOperationException("The enhanced presentation soak never ran its upscaling pipeline.");
        checks["result"] = "PASS"; Stage("complete"); Save();
    }
    static async Task<double> MeasurePreviewStartup(bool warmup)
    {
        var source = new TestCaptureBackend(delayOpen: true) { Produce = true };
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => source, TimeSpan.FromSeconds(2)))
        {
            ShowActivated = false,
            DiagnosticDisablePreviewWarmup = !warmup
        };
        main.DiagnosticPrepareInput();
        main.Show();
        try
        {
            Task connecting = main.DiagnosticConnect();
            await source.OpenEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await Task.Delay(200);
            var timer = Stopwatch.StartNew();
            source.ReleaseBlockedCalls();
            await connecting.WaitAsync(TimeSpan.FromSeconds(4));
            await WaitFor(() => main.DiagnosticPresented > 0 || main.DiagnosticPreviewError != null);
            if (main.DiagnosticPreviewError != null) throw main.DiagnosticPreviewError;
            return timer.Elapsed.TotalMilliseconds;
        }
        finally
        {
            source.ReleaseBlockedCalls();
            await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    static void CheckSourcePacingPolicy()
    {
        const long period = 166_667, sourceTime = 1_000_000, arrival = 1_100_000;
        var pacing = new SourceFramePacing(sourceTime, period, arrival);
        long early = arrival + period - 30_000;
        if (pacing.Deadline(sourceTime + period, period, early, 240) != early + 20_000
            || pacing.Deadline(sourceTime + period, period, early, 60) != early
            || pacing.Deadline(sourceTime + period, period, early, 360) != early + 13_888
            || pacing.Deadline(sourceTime + period, period, early, 180, useDisplayBudget: true) != early + 30_000)
            throw new InvalidOperationException("Source pacing did not respect the hold and display limits.");

        long late = arrival + period + 30_000, burst = arrival + period / 2;
        if (pacing.Deadline(sourceTime + period, period, late, 240) != late
            || pacing.Deadline(sourceTime + period, period, burst, 240) != burst
            || pacing.Deadline(sourceTime + period * 2, period, early, 240) != early
            || pacing.Deadline(sourceTime, period, early, 240) != early
            || pacing.Deadline(sourceTime + period, period / 2, early, 240) != early)
            throw new InvalidOperationException("Source pacing held a late frame, burst, or discontinuity.");

        const long lastDisplayed = arrival + 35_000, nextArrival = arrival + period - 30_000;
        if (pacing.DisplayDeadline(sourceTime + period, period, nextArrival, 240, lastDisplayed) != arrival + 163_500
            || pacing.DisplayDeadline(sourceTime + period, period, nextArrival, 180, arrival + 55_000) != arrival + 169_611
            || pacing.DisplayDeadline(sourceTime + period, period, nextArrival, 180, arrival + 55_000, drawAhead: true) != arrival + 180_000
            || pacing.DisplayDeadline(sourceTime + period, period, nextArrival, 144, lastDisplayed) != null
            || pacing.DisplayDeadline(sourceTime + period, period, nextArrival, 240, arrival - 1) != null
            || pacing.DisplayDeadline(sourceTime + period, period, late, 240, lastDisplayed) != late
            || pacing.DisplayDeadline(sourceTime + period, period, late, 180, arrival + 90_000) != arrival + 204_611
            || pacing.DisplayDeadline(sourceTime + period, period, early, 180, arrival + 65_000) != arrival + 179_611
            || pacing.DisplayDeadline(sourceTime + period, period, early, 180, arrival + 80_000) != early)
            throw new InvalidOperationException("Display pacing did not respect the refresh phase or hold limit.");
    }

    static object CheckAdaptiveSourcePacing()
    {
        var cases = new List<object>();
        void Check(int hz, long period, long jitter, bool steady, long holdLimit, long gapTolerance)
        {
            FullscreenSourceCadence cadence = default;
            long previous = 0, maxError = 0, maxHold = 0;
            for (int i = 0; i < 240; i++)
            {
                // Independent clocks drift by 8 microseconds per input frame.
                long time = 1_000_000 + i * period;
                long arrival = time + 8_000 + i * 80 + (i % 2) * jitter;
                long due = cadence.Deadline(time, period, arrival, hz, steady);
                if (due < arrival || due - arrival > holdLimit || (i < 24 && due != arrival))
                    throw new InvalidOperationException("Adaptive pacing waited during warmup or exceeded its latency budget.");
                if (i > 60) maxError = Math.Max(maxError, Math.Abs(due - previous - period));
                maxHold = Math.Max(maxHold, due - arrival);
                previous = due;
            }
            if (maxError > gapTolerance)
                throw new InvalidOperationException($"Adaptive pacing missed its cadence target at {hz} Hz ({maxError / 10000.0:F3} ms).");

            long restart = 1_000_000 + 241 * period;
            if (cadence.Deadline(restart, period, restart, hz, steady) != restart)
                throw new InvalidOperationException("Adaptive pacing retained a target across a skipped capture.");
            cases.Add(new { hz, period, steady, injectedJitterMs = jitter / 10000.0,
                maximumHoldMs = maxHold / 10000.0, maximumScheduledGapErrorMs = maxError / 10000.0 });
        }
        Check(240, 166_667, 5_000, true, 0, 5_100);
        Check(240, 166_667, 50_000, false, 20_000, 30_100);
        Check(144, 166_667, 50_000, true, 20_000, 30_100);
        Check(240, 166_667, 50_000, true, 80_000, 1_000);
        Check(180, 166_667, 50_000, true, 80_000, 1_000);
        Check(240, 83_333, 30_000, true, 41_666, 1_000);
        Check(60, 166_667, 50_000, true, 0, 50_100);
        return cases;
    }

    static object CheckQuantizedClock()
    {
        foreach (long period in new long[] { 166_666, 166_833 })
        {
            QuantizedSourceClock clock = default;
            long due = 0, time = 0;
            for (int i = 0; i <= 235; i++)
            {
                time = 1_000_000 + i * period / 160_000 * 160_000;
                long arrival = time + 7_000 + (i % 3) * 500;
                long previous = due;
                due = clock.Deadline(time, period, arrival);
                if (due < arrival || due - arrival > QuantizedSourceClock.MaximumHold
                    || (i > 25 && (due - previous is < 135_000 or > 195_000)))
                    throw new InvalidOperationException("Device clock missed its release budget.");
            }
            if (!clock.Locked) throw new InvalidOperationException("Periodic 16/32 ms clock was not recognized.");
            foreach (long delta in new[] { period, 3 * period, -period })
            {
                var test = clock;
                long arrival = time + delta + 7_000;
                if (test.Deadline(time + delta, period, arrival) != arrival || test.Locked)
                    throw new InvalidOperationException("Clock correction survived a changed delivery pattern.");
            }
        }
        GeneratedDisplayTiming grid = default;
        QuantizedSourceClock jitter = default;
        for (int i = 0; i <= 49; i++)
        {
            long time = 1_000_000 + (i + i / 24) * 160_000L;
            long arrival = time + (i == 34 ? 90_000 : 0);
            long due = jitter.Deadline(time, 166_667, arrival);
            if (i >= 24 && (!jitter.Locked || due < arrival || due - arrival > QuantizedSourceClock.MaximumHold)
                || i == 34 && due != arrival)
                throw new InvalidOperationException("Late callback delayed the frame or broke the capture clock.");
        }
        for (uint i = 1; i <= 5; i++) grid.Observe(i, i * 41_667, 240);
        if (grid.ReleaseSource(248_000, 166_666, 240, 80_000, 30_000) >= 248_000 ||
            grid.ReleaseSource(248_000, 166_666, 240, 80_000, QuantizedSourceClock.MaximumHold) != 248_000 ||
            grid.ReleaseSource(248_000, 166_666, 240, 80_000, QuantizedSourceClock.MaximumHold - 500) != 247_750 ||
            grid.ReleaseSource(980_000, 166_666, 240, 80_000, 30_000) != 980_000)
            throw new InvalidOperationException("Source display feedback freshness check failed.");
        grid.Observe(6, 290_000, 240);
        if (grid.ReleaseSource(330_000, 166_666, 240, 80_000, 30_000) != 330_000)
            throw new InvalidOperationException("Unstable refresh feedback influenced release.");
        return "pass";
    }

    static object CheckSteadyFullscreenCadence()
    {
        const long period = 166_667, baseTime = 1_000_000, lag = 8_000, jitter = 30_000;
        if (FullscreenSourceCadence.RefreshInterval(period, 144) != 0 || FullscreenSourceCadence.RefreshInterval(period, 0) != 0
            || FullscreenSourceCadence.RefreshInterval(period, 60) != 0
            || FullscreenSourceCadence.RefreshInterval(166_833, 180) != 3 || FullscreenSourceCadence.RefreshInterval(166_833, 240) != 4)
            throw new InvalidOperationException("Steady pacing accepted an incompatible refresh rate or rejected 59.94 FPS.");
        var cases = new List<object>();
        foreach (double hz in new[] { 120d, 180d, 240d })
        {
            if (FullscreenSourceCadence.RefreshInterval(period, hz) != (uint)Math.Round(hz / 60))
                throw new InvalidOperationException("Steady pacing rejected a matching refresh rate.");
            FullscreenSourceCadence cadence = default;
            long previousDue = 0, maxDeviation = 0, maxHold = 0;
            long holdLimit = FullscreenSourceCadence.MaximumHold(period);
            for (int i = 0; i < 240; i++)
            {
                long time = baseTime + i * period;
                long arrival = time + lag + (i % 2) * jitter;
                long due = cadence.Deadline(time, period, arrival, hz);
                if (due < arrival || due > arrival + holdLimit)
                    throw new InvalidOperationException("Steady pacing exceeded its hold limit.");
                if (i > 60) maxDeviation = Math.Max(maxDeviation, Math.Abs(due - previousDue - period));
                maxHold = Math.Max(maxHold, due - arrival);
                previousDue = due;
            }
            if (maxDeviation > 3_000)
                throw new InvalidOperationException("Steady pacing did not smooth alternating input jitter.");
            long settledHold = 0;
            for (int i = 240; i < 252; i++)
            {
                long time = baseTime + i * period, arrival = time + lag;
                long due = cadence.Deadline(time, period, arrival, hz);
                if (due < arrival || (i > 240 && Math.Abs(due - previousDue - period) > 5_000))
                    throw new InvalidOperationException("Steady pacing changed phase abruptly as delivery stabilized.");
                settledHold = due - arrival;
                previousDue = due;
            }
            if (settledHold > 7_500)
                throw new InvalidOperationException("Steady pacing kept an old hold after delivery stabilized.");

            long missedFrame = baseTime + 253 * period;
            if (cadence.Deadline(missedFrame, period, missedFrame + lag, hz) != missedFrame + lag)
                throw new InvalidOperationException("Steady pacing held a frame after a dropped input.");

            cadence = default;
            for (int i = 0; i < 60; i++)
            {
                long time = baseTime + i * period;
                if (cadence.Deadline(time, period, time + lag, hz) != time + lag)
                    throw new InvalidOperationException("Steady pacing delayed an on-time capture.");
            }

            const long delay = 120_000;
            long late = baseTime + 60 * period + lag + delay;
            if (cadence.Deadline(baseTime + 60 * period, period, late, hz) != late)
                throw new InvalidOperationException("Steady pacing delayed a late capture.");
            long resumed = baseTime + 61 * period + lag;
            if (cadence.Deadline(baseTime + 61 * period, period, resumed, hz) != resumed)
                throw new InvalidOperationException("A single late frame delayed the next on-time capture.");

            // A small spike must also leave the next on-time captures alone.
            long spike = resumed + period + 25_000;
            if (cadence.Deadline(baseTime + 62 * period, period, spike, hz) != spike)
                throw new InvalidOperationException("Steady pacing held an isolated delivery spike.");
            for (int i = 63; i < 70; i++)
            {
                long time = baseTime + i * period;
                if (cadence.Deadline(time, period, time + lag, hz) != time + lag)
                    throw new InvalidOperationException("An isolated delivery spike delayed the following captures.");
            }

            long shifted = baseTime + 70 * period + lag + delay;
            if (cadence.Deadline(baseTime + 70 * period, period, shifted, hz) != shifted
                || cadence.Deadline(baseTime + 71 * period, period, shifted + period, hz) != shifted + period
                || cadence.Deadline(baseTime + 72 * period, period, shifted + 2 * period, hz) != shifted + 2 * period)
                throw new InvalidOperationException("Steady pacing did not catch up to a changed delivery phase.");
            // This capture clock advances in 16 ms steps and occasionally
            // skips one step to maintain 60 frames per second on average.
            const long deviceStep = 160_000;
            long maximumDeviceHold = 0;
            cadence = default;
            for (int i = 0; i < 240; i++)
            {
                if (i % 25 == 24) continue;
                long time = baseTime + i * deviceStep, arrival = time + lag;
                maximumDeviceHold = Math.Max(maximumDeviceHold, cadence.Deadline(time, period, arrival, hz) - arrival);
            }
            if (maximumDeviceHold > 7_500)
                throw new InvalidOperationException("Steady pacing added a hold to a stable, quantized capture clock.");

            cases.Add(new { hz, maximumScheduledGapErrorMs = maxDeviation / 10000.0,
                maximumHoldMs = maxHold / 10000.0, settledHoldMs = settledHold / 10000.0,
                maximumDeviceClockHoldMs = maximumDeviceHold / 10000.0 });
        }
        return cases;
    }

    static async Task<object> CheckWarpLifecycle()
    {
        using var host = new Direct3DHost { Active = true, FrameGeneration = FrameGenerationMode.FrameWarp,
            DiagnosticRefreshRate = 120, SmoothSourcePacing = false, Duplicates = DuplicateMode.Off };
        var window = new PreviewWindow(host) { Title = "Frame Warp test", Width = 640, Height = 360, ShowActivated = false };
        long source = 0;
        Exception? failure = null;
        host.FramePresented += p => { if (p.Kind == PresentationKind.Source) Interlocked.Exchange(ref source, p.Time); };
        host.Failed += error => failure = error;
        async Task Feed(int step)
        {
            using var frame = FrameGenerationDiagnostics.Pattern(step * 12);
            frame.Time = step * frame.Duration;
            host.Submit(frame);
            await WaitFor(() => Interlocked.Read(ref source) == frame.Time || failure != null);
            if (failure != null) throw failure;
        }
        window.Show();
        try
        {
            for (int step = 1; step <= 6; step++)
            {
                await Feed(step);
                await Task.Delay(20);
            }
            await WaitFor(() => host.GeneratedPresentations > 0 && host.RepeatedPresentations > 0);
            long generated = host.GeneratedPresentations, restored = host.RepeatedPresentations;
            await Task.Delay(150);
            if (host.GeneratedPresentations != generated || restored != 1 || host.RepeatedPresentations != restored)
                throw new InvalidOperationException("Warp did not settle on the real image after a stall.");
            // Deliver the next capture between a prediction's draw and its
            // release. The very next presentation must be that real capture.
            using var replacement = FrameGenerationDiagnostics.Pattern(8 * 12);
            replacement.Time = 8 * replacement.Duration;
            var nextPresentation = new TaskCompletionSource<PresentedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
            void ObserveNext(PresentedFrame frame) => nextPresentation.TrySetResult(frame);
            host.DiagnosticAfterWarpDraw = () =>
            {
                host.DiagnosticAfterWarpDraw = null;
                host.FramePresented += ObserveNext;
                host.Submit(replacement);
            };
            using var trigger = FrameGenerationDiagnostics.Pattern(7 * 12);
            trigger.Time = 7 * trigger.Duration;
            host.Submit(trigger);
            var next = await nextPresentation.Task.WaitAsync(TimeSpan.FromSeconds(3));
            host.FramePresented -= ObserveNext;
            if (next.Kind != PresentationKind.Source || next.Time != replacement.Time)
                throw new InvalidOperationException("A stale warp was presented ahead of a newer source.");
            host.FrameGeneration = FrameGenerationMode.Off;
            await Feed(9);
            long stopped = host.GeneratedPresentations;
            await Task.Delay(70);
            if (host.GeneratedPresentations != stopped || host.FrameGenerationActive)
                throw new InvalidOperationException("Warp continued after switching to Off.");
            return new { generated, restored, sourcePriority = true };
        }
        finally { await window.CloseAsync(); }
    }

    static async Task<object> CheckEffectSwitches(MainWindow main, Direct3DHost host)
    {
        int started = host.CompletedSwitches;
        int sessions = host.VfgSessionCreations;
        async Task Switch(Action change, Func<bool> ready)
        {
            int before = host.CompletedSwitches;
            change();
            await WaitFor(() => host.CompletedSwitches > before);
            var clock = Stopwatch.StartNew();
            while (!ready())
            {
                if (host.AiVideoFallbackReason != null || clock.ElapsedMilliseconds > 15000)
                    throw new InvalidOperationException(host.AiVideoFallbackReason ?? "Effect switch did not settle.");
                await Task.Delay(10);
            }
            long shown = host.GeneratedPresentations;
            await WaitFor(() => host.GeneratedPresentations >= shown + 8);
        }

        await WaitFor(() => host.GeneratedPresentations > 12);
        await Switch(() => main.DiagnosticSelectUpscaler(PreviewUpscaler.Enhanced),
            () => host.EnhancedUpscalingActive);
        await Switch(() =>
        {
            main.AiModel.SelectedIndex = (int)VideoModel.HighBitrate;
            main.DiagnosticSelectAiVideo(true, 1440, 2);
        }, () => host.AiVideoActive);
        await Switch(() => main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Vfg2x),
            () => host.AiVideoActive && host.EffectiveFrameGenerationMultiplier == 2);
        await Switch(() => main.DiagnosticSelectAiVideo(false), () => !host.AiVideoActive);
        await Switch(() => main.DiagnosticSelectUpscaler(PreviewUpscaler.Standard),
            () => !host.EnhancedUpscalingActive);
        await Switch(() => main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Vfg3x),
            () => host.EffectiveFrameGenerationMultiplier == 3 && host.FrameGenerationStatus.Contains("NVIDIA VFG"));
        if (host.VfgSessionCreations != sessions || host.AiVideoActive)
            throw new InvalidOperationException("VFG reloaded or a retired upscaler stayed active.");
        return new { switches = host.CompletedSwitches - started, sessions, host.FrameGenerationStatus };
    }

    static async Task<object> MeasurePan(string folder)
    {
        var args = Environment.GetCommandLineArgs();
        bool fastTurns = args.Contains("--fast-turns");
        bool deviceClock = args.Contains("--clock-pan");
        bool mixed = args.Contains("--mixed-motion");
        var source = new PacedVideoBackend(1920, 1080, pan: true, fastTurns: fastTurns, deviceClock: deviceClock,
            packed: args.Contains("--packed-pan"), mixed: mixed);
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => source, TimeSpan.FromSeconds(2)))
            { ShowActivated = false };
        main.Show();
        try
        {
            main.DiagnosticPrepareInput();
            var vfg = args.Contains("--vfg-4x") ? FrameGenerationMode.Vfg4x :
                args.Contains("--vfg-3x") ? FrameGenerationMode.Vfg3x :
                args.Contains("--vfg-2x") ? FrameGenerationMode.Vfg2x : FrameGenerationMode.Off;
            if (args.Contains("--adaptive-2x"))
                main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive2x);
            if (args.Contains("--rife-2x"))
                main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Rife2x);
            if (args.Contains("--adaptive-4x"))
                main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive4x);
            if (args.Contains("--adaptive-3x"))
                main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive3x);
            if (vfg != FrameGenerationMode.Off) main.DiagnosticSelectFrameGeneration(vfg);
            if (args.Contains("--high-motion") || args.Contains("--balanced-motion"))
            {
                main.MotionQualityChoice.SelectedIndex = (int)(args.Contains("--high-motion") ? MotionQuality.High : MotionQuality.Medium);
                main.DiagnosticSetSourcePacing(false);
                main.DiagnosticSetSteadyFullscreenPacing(false);
                main.DuplicateFrames.SelectedIndex = (int)DuplicateMode.Automatic;
            }
            if (args.Contains("--dlssg-2x"))
                main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Dlss2x);
            bool combineWarp = args.Contains("--frame-warp") && main.DiagnosticFrameGeneration != FrameGenerationMode.Off;
            if (combineWarp) main.FrameWarpToggle.IsChecked = true;
            else if (args.Contains("--frame-warp")) main.DiagnosticSelectFrameGeneration(FrameGenerationMode.FrameWarp);
            await main.DiagnosticConnect();
            await WaitFor(() => main.DiagnosticHasFrame);
            var display = args.Contains("--secondary-display")
                ? System.Windows.Forms.Screen.AllScreens.First(s => !s.Primary)
                : System.Windows.Forms.Screen.PrimaryScreen!;
            await main.DiagnosticFullscreenOnDisplay(display.Bounds);
            var host = main.DiagnosticPreview!;
            int preparingFrames = 0;
            host.DiagnosticSerialPhases = args.Contains("--serial-phases");
            if (args.Contains("--steady-pan")) main.DiagnosticSetSteadyFullscreenPacing(true);
            if (args.Contains("--warp-ai"))
            {
                main.DiagnosticSelectAiVideo(true, 2160, 4);
                await WaitFor(() => host.AiVideoActive);
            }
            if (args.Contains("--auto-hud")) main.AutoHud.IsChecked = true;
            if (args.Contains("--restore-hud"))
            {
                main.HudArea.SelectedIndex = 6;
                main.HudCenter.IsChecked = main.HudUpperRight.IsChecked = true;
                main.RestoreHud.IsChecked = true;
                if (!host.RestoreHud || (host.Repair & FrameRepair.HudRegions) != (FrameRepair)(5 << 13))
                    throw new InvalidOperationException("Protected areas did not reach fullscreen.");
            }
            if (args.Contains("--smart-pan"))
            {
                main.SmartSr.IsChecked = true;
                main.DiagnosticSelectAiVideo(true, 1440, 2);
                await WaitFor(() => host.AiVideoActive);
                if (!host.AiVideoStatus.StartsWith("Smart SR", StringComparison.Ordinal))
                    throw new InvalidOperationException(host.AiVideoStatus);
            }
            if (args.Contains("--double-pan"))
            {
                main.SecondResolution.SelectedIndex = 1;
                main.SecondModel.SelectedIndex = 1;
                long before = main.DiagnosticPresented;
                main.DiagnosticSelectAiVideo(true, 1080, 2);
                var clock = Stopwatch.StartNew();
                while (!host.AiVideoStatus.StartsWith("Double SR", StringComparison.Ordinal))
                {
                    if (clock.ElapsedMilliseconds > 30000)
                        throw new InvalidOperationException($"Second pass startup failed: {host.AiVideoStatus}");
                    await Task.Delay(10);
                }
                preparingFrames = (int)(main.DiagnosticPresented - before);
            }
            if (args.Contains("--high-bitrate") || args.Contains("--streaming"))
            {
                var model = args.Contains("--streaming") ? VideoModel.Streaming : VideoModel.HighBitrate;
                main.AiModel.SelectedIndex = (int)model;
                long before = main.DiagnosticPresented;
                bool ultra = args.Contains("--ultra-pan");
                if (ultra) main.AiPrescale.SelectedValue = 4;
                main.DiagnosticSelectAiVideo(true, ultra ? 2160 : 1440, ultra ? 4 : 3);
                var clock = Stopwatch.StartNew();
                while (!host.AiVideoActive)
                {
                    if (host.AiVideoFallbackReason != null || clock.ElapsedMilliseconds > 30000)
                        throw new InvalidOperationException(host.AiVideoFallbackReason ?? "Model startup timed out.");
                    await Task.Delay(10);
                }
                preparingFrames = (int)(main.DiagnosticPresented - before);
                if (host.AiVideo.Model != model) throw new InvalidOperationException("Wrong RTX model.");
            }
            if (args.Contains("--dlss-pan") || args.Contains("--dlaa-pan"))
            {
                if (args.Contains("--fixed-qhd")) main.DlssTarget.SelectedIndex = 1;
                long before = main.DiagnosticPresented;
                main.DiagnosticSelectUpscaler(args.Contains("--dlaa-pan") ? PreviewUpscaler.Dlaa : PreviewUpscaler.Dlss);
                var startup = Stopwatch.StartNew();
                while (!host.DlssActive)
                {
                    if (host.DlssFallbackReason != null || startup.ElapsedMilliseconds > 30000)
                        throw new InvalidOperationException($"DLSS startup failed after {startup.ElapsedMilliseconds} ms. {host.DlssStatus} {host.DlssFallbackReason}");
                    await Task.Delay(10);
                }
                preparingFrames = (int)(main.DiagnosticPresented - before);
            }
            if (vfg != FrameGenerationMode.Off)
            {
                await WaitFor(() => host.VfgSessionCreations > 0 && host.FrameGenerationStatus.Contains("NVIDIA VFG"));
                if (args.Contains("--switch-effects") && vfg == FrameGenerationMode.Vfg3x)
                    return await CheckEffectSwitches(main, host);
                if (args.Contains("--vfg-switch"))
                {
                    int sessions = host.VfgSessionCreations;
                    if (combineWarp) main.FrameWarpToggle.IsChecked = false;
                    await main.DiagnosticWindowed();
                    long before = host.GeneratedPresentations;
                    await WaitFor(() => host.GeneratedPresentations >= before + 5);
                    if (combineWarp)
                    {
                        if (host.WarpWithGeneration || host.FrameGeneration != vfg)
                            throw new InvalidOperationException("Disabling warp changed VFG or lost the setting.");
                        main.FrameWarpToggle.IsChecked = true;
                    }
                    await main.DiagnosticFullscreenOnDisplay(display.Bounds);
                    before = host.GeneratedPresentations;
                    await WaitFor(() => host.GeneratedPresentations >= before + 5 && host.FrameGenerationStatus.Contains("NVIDIA VFG"));
                    if (host.VfgSessionCreations != sessions)
                        throw new InvalidOperationException("VFG reloaded after a viewport-only transition.");
                }
            }
            if (args.Contains("--dlssg-2x")) await WaitFor(() => host.FrameGenerationStatus.Contains("NVIDIA DLSS-G"));
            if (args.Contains("--rife-2x")) await WaitFor(() => host.FrameGenerationStatus.Contains("RIFE · DirectML"));
            // Retain the original short warmup for cold-transition checks.
            // A separate run measures continuous delivery after both models load.
            int warmupMs = args.Contains("--settled-models") ? 5000 : 1500;
            await Task.Delay(warmupMs);
            var stamps = new List<long>(2000);
            var sourceAges = new List<double>(720);
            var displayed = new List<(uint Present, uint Refresh)>(2000);
            void RecordDisplay(uint present, uint refresh)
            {
                lock (stamps)
                    if (displayed.Count == 0 || displayed[^1].Present != present)
                        displayed.Add((present, refresh));
            }
            long startPans = Interlocked.Read(ref host.VerifiedPanPairs);
            var reasons = new List<object>();
            host.DiagnosticRepeat = (step, reason, confidence, unmatched, generatedFraction) =>
            {
                lock (stamps)
                    if (reasons.Count < 32)
                        reasons.Add(new { index = stamps.Count, step, reason, confidence, unmatched, generatedFraction });
            };
            int repeats = 0, generated = 0, predictions = 0;
            int warpedFrames = 0, vfgFrames = 0, warpedVfgFrames = 0;
            int aiGenerated = 0, aiVfg = 0, fallbackSources = 0;
            var sourceMs = new List<double>(720);
            var generatedMs = new List<double>(1440);
            var sourceGaps = new List<long>(720);
            var generatedGaps = new List<long>(1440);
            long firstSource = 0, lastSource = 0;
            int sources = 0;
            // Separate capture-side jitter from time spent in the renderer.
            // A generated endpoint also includes its preceding interpolation phases.
            var queued = new List<double>(720);
            var render = new List<double>(720);
            var submit = new List<double>(720);
            var delivery = new List<double>(720);
            var firstPhase = new List<double>(720);
            long previousPair = 0;
            void Measure(PresentationKind kind, long arrival, long latched, long submitting, long submitted)
            {
                if (arrival <= 0 || latched < arrival || submitting < latched) return;
                lock (stamps)
                {
                    if (kind == PresentationKind.Interpolated && arrival != previousPair)
                    {
                        previousPair = arrival;
                        firstPhase.Add((submitted - arrival) / 10000.0);
                    }
                    if (kind != PresentationKind.Source) return;
                    queued.Add((latched - arrival) / 10000.0);
                    render.Add((submitting - latched) / 10000.0);
                    submit.Add((submitted - submitting) / 10000.0);
                    delivery.Add((submitted - arrival) / 10000.0);
                }
            }
            void Record(PresentedFrame frame)
            {
                lock (stamps)
                {
                    stamps.Add(Clock.Now);
                    if (stamps.Count > 1)
                    {
                        long gap = stamps[^1] - stamps[^2];
                        if (frame.Kind == PresentationKind.Source) sourceGaps.Add(gap);
                        if (frame.Kind == PresentationKind.Interpolated) generatedGaps.Add(gap);
                    }
                    if (frame.Kind == PresentationKind.Repeated) repeats++;
                    if (frame.Kind == PresentationKind.Interpolated) generated++;
                    if (frame.Kind == PresentationKind.Source) sourceMs.Add(host.LastSubmissionMs);
                    if (frame.Kind == PresentationKind.Interpolated) generatedMs.Add(host.LastSubmissionMs);
                    if (frame.Kind == PresentationKind.Interpolated && host.AiVideoActive)
                    {
                        aiGenerated++;
                        if (frame.FromVfg) aiVfg++;
                    }
                    if (frame.Kind == PresentationKind.Source &&
                        host.FrameGeneration != FrameGenerationMode.Off && !host.FrameGenerationActive)
                        fallbackSources++;
                    if (frame.Kind == PresentationKind.Predicted) predictions++;
                    if (frame.Warped) warpedFrames++;
                    if (frame.FromVfg)
                    {
                        vfgFrames++;
                        if (frame.Warped) warpedVfgFrames++;
                    }
                    if (frame.Kind == PresentationKind.Source)
                    {
                        if (sources++ == 0) firstSource = frame.Time;
                        lastSource = frame.Time;
                        sourceAges.Add((stamps[^1] - frame.Time) / 10000.0);
                    }
                }
            }
            host.DiagnosticSubmission = Measure;
            host.FramePresented += Record;
            host.DiagnosticDisplayFrame += RecordDisplay;
            try { await Task.Delay(12000); }
            finally
            {
                host.DiagnosticSubmission = null;
                host.FramePresented -= Record;
                host.DiagnosticDisplayFrame -= RecordDisplay;
                host.DiagnosticRepeat = null;
            }
            long[] times;
            double[] ages;
            uint[] refreshSteps;
            object[] repeatDetails;
            int repeatedFrames, generatedFrames;
            static double? Tail(List<long> gaps) => gaps.Count == 0 ? null : gaps.Order().ElementAt((int)(gaps.Count * .99)) / 10000.0;
            double? sourceGapP99, generatedGapP99;
            static double[] Costs(List<double> values)
            {
                if (values.Count == 0) return [];
                values.Sort();
                return [values[values.Count / 2], values[(int)(values.Count * .95)]];
            }
            double[] sourceDraw, generatedDraw;
            object latency;
            lock (stamps)
            {
                latency = new { queued = Costs(queued), render = Costs(render), submit = Costs(submit),
                    delivery = Costs(delivery), firstPhase = Costs(firstPhase) };
                sourceDraw = Costs(sourceMs);
                generatedDraw = Costs(generatedMs);
                sourceGapP99 = Tail(sourceGaps);
                generatedGapP99 = Tail(generatedGaps);
                times = stamps.ToArray();
                ages = sourceAges.Order().ToArray();
                refreshSteps = displayed.Zip(displayed.Skip(1), (a, b) =>
                    unchecked(b.Present - a.Present) == 1 ? unchecked(b.Refresh - a.Refresh) : 0u)
                    .Where(step => step > 0).Order().ToArray();
                repeatedFrames = repeats;
                generatedFrames = generated;
                repeatDetails = reasons.ToArray();
            }
            if (times.Length < 100) throw new InvalidOperationException("Insufficient preview samples.");
            double durationMs = (times[^1] - times[0]) / 10_000.0;
            if (durationMs < 11_900)
                throw new InvalidOperationException($"Incomplete pan. Received {durationMs:F1} ms of callbacks with {host.FrameWaitTimeouts} timeouts.");
            if (combineWarp && (warpedFrames == 0 || generatedFrames == 0 || predictions != 0 ||
                (vfg != FrameGenerationMode.Off && warpedVfgFrames == 0)))
                throw new InvalidOperationException("The selected provider and Frame Warp did not run together.");
            if (!combineWarp && warpedFrames != 0)
                throw new InvalidOperationException("Combined warp was active without the checkbox.");
            if (!combineWarp && args.Contains("--frame-warp") && FrameWarpTiming.Interval(166_667, DisplayTiming.RefreshRate(host.Handle)) > 0 &&
                (predictions == 0 || generatedFrames != 0))
                throw new InvalidOperationException("Camera motion did not exercise the frame warp path.");
            var intervals = times.Zip(times.Skip(1), (a, b) => (b - a) / 10000.0).Order().ToArray();
            long? dropped = deviceClock && sources > 0 ? source.DeliveredBetween(firstSource, lastSource) - sources : null;
            return new { display.Bounds.Width, display.Bounds.Height, refreshHz = DisplayTiming.RefreshRate(host.Handle),
                deviceClock, durationMs, sources, dropped, latency, host.SteadyFullscreenPacing,
                sourceAgeP95Ms = ages.Length > 0 ? ages[(int)(ages.Length * .95)] : (double?)null,
                consecutiveDisplaySamples = refreshSteps.Length,
                displayRefreshP99 = refreshSteps.Length > 0 ? refreshSteps[(int)(refreshSteps.Length * .99)] : (uint?)null,
                p50 = intervals[intervals.Length / 2], p95 = intervals[(int)(intervals.Length * .95)],
                host.DlssStatus, serial = host.DiagnosticSerialPhases,
                fps = intervals.Length * 1000 / intervals.Sum(), p99 = intervals[(int)(intervals.Length * .99)],
                gapsOver25 = intervals.Count(g => g > 25), maxGapMs = intervals[^1],
                accepted = times.Length, repeatedFrames, generatedFrames, predictions, warpedFrames, vfgFrames, warpedVfgFrames,
                sourceGapP99, generatedGapP99,
                host.VfgSessionCreations, host.FrameGenerationStatus, host.FrameWaitTimeouts,
                preparingFrames, host.DlssActive, host.AiVideoStatus, host.GenerationStatusFormats, reasons = repeatDetails, fastTurns,
                mixed, warmupMs, aiGenerated, aiVfg, fallbackSources, sourceDraw, generatedDraw, host.SmoothSourcePacing,
                host.MotionQuality, host.Duplicates, host.AiVideo.Prescale,
                panPairs = Interlocked.Read(ref host.VerifiedPanPairs) - startPans };
        }
        finally
        {
            var timer = Stopwatch.StartNew();
            bool completed = false;
            try
            {
                await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(8));
                completed = true;
            }
            finally
            {
                File.WriteAllText(Path.Combine(folder, "shutdown.json"), JsonSerializer.Serialize(new
                {
                    completed, elapsedMs = timer.Elapsed.TotalMilliseconds,
                    Direct3DHost.LiveRenderers, Packet.LiveBuffers, main.DiagnosticConnected
                }));
            }
        }
    }

    static async Task<Dictionary<string, object>> RunNativePlayback(bool aiMotion = false, bool steadyOnly = false)
    {
        const long period = 166667, arrivalJitter = 30_000;
        var args = Environment.GetCommandLineArgs();
        bool aiBurstCheck = steadyOnly && Array.IndexOf(args, "--ai-latest-during-hold") >= 0;
        bool recoveringGaps = aiMotion || (steadyOnly && Array.IndexOf(args, "--recover-gaps") >= 0);
        bool steadyUltra = aiBurstCheck || (steadyOnly && Array.IndexOf(args, "--steady-pacing-ai-ultra") >= 0);
        bool steadyAi = steadyUltra || (steadyOnly && Array.IndexOf(args, "--steady-pacing-ai") >= 0);
        long arrivalSpike = steadyOnly && Array.IndexOf(args, "--steady-pacing-short-spikes") >= 0 ? 52_000
            : steadyOnly && Array.IndexOf(args, "--steady-pacing-spikes") >= 0 ? 95_000 : 0;
        bool settle = steadyOnly && Array.IndexOf(args, "--steady-pacing-settle") >= 0;
        bool deviceClock = steadyOnly && Array.IndexOf(args, "--steady-device-clock") >= 0;
        bool fastTurns = deviceClock && Array.IndexOf(args, "--steady-fast-turns") >= 0;
        bool packed = steadyOnly && Array.IndexOf(args, "--steady-yuy2") >= 0;
        var source = new PacedVideoBackend(1920, 1080, deviceClock ? 0 : arrivalJitter, pan: aiMotion || steadyOnly,
            arrivalSpike: arrivalSpike, settle: settle, deviceClock: deviceClock, fastTurns: fastTurns, packed: packed);
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => source, TimeSpan.FromSeconds(2)))
            { ShowActivated = false };
        main.Show();
        try
        {
            main.DiagnosticPrepareInput();
            if (recoveringGaps) main.DiagnosticSelectFrameGeneration(FrameGenerationMode.RecoverGaps);
            if (aiMotion)
            {
                main.DiagnosticSelectAiVideo(true, 2160, 4);
                await main.DiagnosticConnectFullscreen(fastestMonitor: true);
                await WaitFor(() => main.DiagnosticPreview?.AiVideoActive == true);
            }
            else await main.DiagnosticConnect();
            async Task<Dictionary<string, double>> Sample(Direct3DHost host)
            {
                await Task.Delay(350);
                var frames = new List<(long At, long Time)>();
                var outputTimes = new List<long>();
                var displayed = new List<(uint Present, uint Refresh)>();
                void OnDisplay(uint present, uint refresh)
                {
                    lock (frames)
                    {
                        if (displayed.Count == 0 || displayed[^1].Present != present)
                            displayed.Add((present, refresh));
                    }
                }
                void OnPresent(PresentedFrame frame)
                {
                    long now = Clock.Now;
                    lock (frames)
                    {
                        outputTimes.Add(now);
                        if (frame.Kind == PresentationKind.Source) frames.Add((now, frame.Time));
                    }
                }
                int steadyDraws = 0;
                void OnSteadyDraw() => Interlocked.Increment(ref steadyDraws);
                host.FramePresented += OnPresent;
                host.DiagnosticDisplayFrame += OnDisplay;
                host.DiagnosticSteadySourceDraw += OnSteadyDraw;
                long initialPacingWaits = host.SourcePacingWaits;
                long initialGenerated = host.GeneratedPresentations;
                var elapsed = Stopwatch.StartNew();
                try { await Task.Delay(aiMotion || steadyOnly ? 6000 : 3000); }
                finally
                {
                    host.FramePresented -= OnPresent;
                    host.DiagnosticDisplayFrame -= OnDisplay;
                    host.DiagnosticSteadySourceDraw -= OnSteadyDraw;
                }
                (long At, long Time)[] sample;
                double[] refreshGaps, outputGaps;
                int displaySamples;
                double refreshHz = DisplayTiming.RefreshRate(host.Handle);
                lock (frames)
                {
                    sample = frames.ToArray();
                    outputGaps = outputTimes.Zip(outputTimes.Skip(1), (a, b) => (b - a) / 10000.0).Order().ToArray();
                    displaySamples = displayed.Count;
                    refreshGaps = displayed.Zip(displayed.Skip(1), (a, b) =>
                            unchecked(b.Present - a.Present) == 1 ? unchecked(b.Refresh - a.Refresh) : 0)
                        .Where(gap => gap > 0 && gap <= refreshHz)
                        .Select(gap => (double)gap).Order().ToArray();
                }
                double fps = sample.Length / elapsed.Elapsed.TotalSeconds;
                if (fps < 55 || (!recoveringGaps && host.GeneratedPresentations != 0))
                    throw new InvalidOperationException($"Native preview was not presenting the captured source at 60 FPS ({fps:F2}).");
                var gaps = sample.Zip(sample.Skip(1), (a, b) => (b.At - a.At) / 10000.0).ToArray();
                var ages = sample.Select(frame => (frame.At - frame.Time) / 10000.0).Order().ToArray();
                var deviations = gaps.Select(gap => Math.Abs(gap - period / 10000.0)).Order().ToArray();
                double At(double[] sorted, double percentile) => sorted[(int)((sorted.Length - 1) * percentile)];
                var report = new Dictionary<string, double>
                {
                    ["fps"] = fps, ["gapDeviationP95Ms"] = At(deviations, .95),
                    ["sourcePresentations"] = sample.Length,
                    ["outputGapP99Ms"] = At(outputGaps, .99),
                    ["outputGapsOver25Ms"] = outputGaps.Count(gap => gap > 25),
                    ["missingSourceFrames"] = sample.Zip(sample.Skip(1), (a, b) =>
                        Math.Max(0, Math.Round((b.Time - a.Time) / (double)period) - 1)).Sum(),
                    ["gapP99Ms"] = At(gaps.Order().ToArray(), .99), ["sampleAgeP50Ms"] = At(ages, .50),
                    ["sampleAgeP95Ms"] = At(ages, .95), ["frameWaitTimeouts"] = host.FrameWaitTimeouts,
                    ["sourcePacingWaits"] = host.SourcePacingWaits - initialPacingWaits,
                    ["steadySourceDraws"] = Volatile.Read(ref steadyDraws),
                    ["generatedPresentations"] = host.GeneratedPresentations - initialGenerated,
                    ["displayRefreshHz"] = refreshHz,
                    ["dxgiDisplaySamples"] = displaySamples,
                    ["dxgiRefreshGapSamples"] = refreshGaps.Length
                };
                if (deviceClock)
                {
                    report["droppedDeliveredFrames"] = source.DeliveredBetween(sample[0].Time, sample[^1].Time) - sample.Length;
                    // This replay stamps the source in hardware ticks. Long input
                    // intervals count clock jumps, even when every packet arrived.
                    report["sourceClockGaps"] = report["missingSourceFrames"];
                    report.Remove("missingSourceFrames");
                }
                if (settle)
                {
                    var settledAges = sample.Where(frame => source.IsSettled(frame.Time))
                        .Select(frame => (frame.At - frame.Time) / 10000.0).Order().ToArray();
                    report["settledSamples"] = settledAges.Length;
                    if (settledAges.Length > 0)
                    {
                        report["settledAgeP50Ms"] = At(settledAges, .50);
                        report["settledAgeP95Ms"] = At(settledAges, .95);
                    }
                }
                if (arrivalSpike > 0)
                {
                    var recoveryAges = sample.Where(frame => source.IsAfterSpike(frame.Time))
                        .Select(frame => (frame.At - frame.Time) / 10000.0).Order().ToArray();
                    report["spikeRecoverySamples"] = recoveryAges.Length;
                    if (recoveryAges.Length > 0) report["spikeRecoveryAgeP95Ms"] = At(recoveryAges, .95);
                }
                // Windowed and mixed-monitor paths can return sparse DXGI samples.
                if (refreshGaps.Length >= sample.Length * .75)
                {
                    int expected = (int)Math.Round(refreshHz * period / 10_000_000);
                    // A VRR or composited count can advance only once per frame
                    // even though the desktop mode advertises 180 or 240 Hz.
                    double observedHz = refreshGaps.Average() * fps;
                    report["dxgiObservedRefreshHz"] = observedHz;
                    report["dxgiRefreshGapP50"] = At(refreshGaps, .50);
                    report["dxgiRefreshGapP95"] = At(refreshGaps, .95);
                    report["dxgiRefreshGapP99"] = At(refreshGaps, .99);
                    if (Math.Abs(observedHz - refreshHz) < refreshHz * .05)
                        report["dxgiNearestCadencePercent"] = 100.0 * refreshGaps.Count(gap => gap == expected) / refreshGaps.Length;
                }
                return report;
            }
            if (aiMotion)
            {
                var aiHost = main.DiagnosticPreview ?? throw new InvalidOperationException("No fullscreen AI preview host.");
                var displayBounds = System.Windows.Forms.Screen.FromHandle(aiHost.Handle).Bounds;
                var sample = await Sample(aiHost);
                if (!aiHost.AiVideoActive)
                    throw new InvalidOperationException("AI video became unavailable during the motion sample.");
                return new()
                {
                    ["fullscreenWidth"] = displayBounds.Width, ["fullscreenHeight"] = displayBounds.Height,
                    ["aiVideo"] = aiHost.AiVideoStatus, ["injectedAlternateDelayMs"] = arrivalJitter / 10000.0,
                    ["fullscreen"] = sample
                };
            }
            if (steadyOnly)
            {
                await WaitFor(() => main.DiagnosticHasFrame);
                if (steadyAi) main.DiagnosticSelectAiVideo(true, steadyUltra ? 2160 : 1440, steadyUltra ? 4 : 3);
                bool steadyOnlySample = Array.IndexOf(args, "--steady-pacing-sample-only") >= 0;
                var displays = new List<object>();
                foreach (var screen in System.Windows.Forms.Screen.AllScreens)
                {
                    double hz = DisplayTiming.RefreshRateForDevice(screen.DeviceName);
                    if (FullscreenSourceCadence.RefreshInterval(period, hz) == 0) continue;
                    await main.DiagnosticFullscreenOnDisplay(screen.Bounds);
                    var host = main.DiagnosticPreview ?? throw new InvalidOperationException("No fullscreen host for steady pacing.");
                    if (steadyAi)
                    {
                        try { await WaitFor(() => host.AiVideoActive); }
                        catch (TimeoutException ex)
                        {
                            throw new TimeoutException($"AI startup on {hz} Hz display: {host.AiVideoStatus} {host.AiVideoFallbackReason} {main.DiagnosticPreviewError}", ex);
                        }
                    }
                    if (aiBurstCheck)
                    {
                        double replacementAgeMs = await CheckAiHoldReplacement(host);
                        displays.Add(new { hz, screen.Bounds.Width, screen.Bounds.Height, replacementAgeMs,
                            latestCapturePresentedFirst = true });
                        await main.DiagnosticWindowed();
                        continue;
                    }
                    var ordinary = steadyOnlySample ? null : await Sample(host);

                    main.DiagnosticSetSteadyFullscreenPacing(true);
                    string steadySettings = main.DiagnosticSettingsJson;
                    main.DiagnosticSetSteadyFullscreenPacing(false);
                    main.DiagnosticApplySettingsJson(steadySettings);
                    if (!host.SteadyFullscreenPacing || !main.DiagnosticIsFullscreen || !ReferenceEquals(host, main.DiagnosticEmbedded))
                        throw new InvalidOperationException("The saved cadence preference did not apply only to the fullscreen host.");
                    var steady = await Sample(host);
                    if (steadyAi && !host.AiVideoActive)
                        throw new InvalidOperationException("AI video became unavailable during steady cadence.");

                    main.DiagnosticSetSteadyFullscreenPacing(false);
                    var ordinaryRepeat = steadyOnlySample ? null : await Sample(host);
                    await main.DiagnosticWindowed();
                    displays.Add(new { hz, screen.Bounds.Width, screen.Bounds.Height, aiVideo = host.AiVideoStatus, ordinary, steady, ordinaryRepeat });
                }
                return new()
                {
                    ["displays"] = displays, ["inputLayout"] = source.Layout.ToString(),
                    ["injectedAlternateDelayMs"] = deviceClock ? 0 : arrivalJitter / 10000.0,
                    ["reproducesDeviceClockGaps"] = deviceClock, ["fastTurns"] = fastTurns,
                    ["injectedSpikeMs"] = arrivalSpike / 10000.0, ["alternatesJitterWithStableDelivery"] = settle,
                    ["recoverGaps"] = recoveringGaps, ["measuresPhysicalPixelResponse"] = false
                };
            }
            var windowed = await Sample(main.DiagnosticPreview ?? throw new InvalidOperationException("No windowed preview host."));
            await main.DiagnosticFullscreen(fastestMonitor: true);
            var fullscreen = main.DiagnosticPreview ?? throw new InvalidOperationException("No fullscreen preview host.");
            main.DiagnosticSetSourcePacing(false);
            string immediateSettings = main.DiagnosticSettingsJson;
            main.DiagnosticSetSourcePacing(true);
            main.DiagnosticApplySettingsJson(immediateSettings);
            if (fullscreen.SmoothSourcePacing || main.DiagnosticEmbedded.SmoothSourcePacing)
                throw new InvalidOperationException("The disabled source pacing setting did not reach both preview hosts.");
            var immediate = await Sample(fullscreen);
            if (immediate["sourcePacingWaits"] != 0)
                throw new InvalidOperationException("Source pacing waited with its setting off.");
            main.DiagnosticSetSourcePacing(true);
            var standard = await Sample(fullscreen);

            main.DiagnosticSelectUpscaler(PreviewUpscaler.Performance);
            string saved = main.DiagnosticSettingsJson;
            main.DiagnosticSelectUpscaler(PreviewUpscaler.Standard);
            main.DiagnosticApplySettingsJson(saved);
            if (main.DiagnosticUpscaler != PreviewUpscaler.Performance || fullscreen.Upscaler != PreviewUpscaler.Performance)
                throw new InvalidOperationException("The Performance setting did not restore to the live preview.");
            var performance = await Sample(fullscreen);
            var bounds = System.Windows.Forms.Screen.FromHandle(fullscreen.Handle).Bounds;
            return new()
            {
                ["fullscreenWidth"] = bounds.Width, ["fullscreenHeight"] = bounds.Height,
                ["windowed"] = windowed, ["fullscreen"] = standard, ["fullscreenImmediate"] = immediate, ["fullscreenPerformance"] = performance,
                ["performancePreferenceRoundTrip"] = "pass", ["injectedAlternateDelayMs"] = arrivalJitter / 10000.0,
                ["measuresPhysicalPixelResponse"] = false
            };
        }
        finally { await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    static async Task<double> CheckAiHoldReplacement(Direct3DHost host)
    {
        using var newer = new Packet(1920 * 1080 * 3 / 2, false, 1920, 1080, PixelLayout.Nv12) { Duration = 166_667 };
        Array.Fill(newer.Bytes, (byte)96, 0, 1920 * 1080);
        Array.Fill(newer.Bytes, (byte)128, 1920 * 1080, 1920 * 1080 / 2);
        var presented = new TaskCompletionSource<(long Time, long Arrival)>(TaskCreationOptions.RunContinuationsAsynchronously);
        long replacementTime = 0;

        void OnPresent(PresentedFrame frame)
        {
            if (Interlocked.Read(ref replacementTime) != 0)
                presented.TrySetResult((frame.Time, Clock.Now));
        }
        host.FramePresented += OnPresent;
        host.DiagnosticDuringSourceHold = () =>
        {
            host.DiagnosticDuringSourceHold = null;
            newer.Time = Clock.Now;
            Interlocked.Exchange(ref replacementTime, newer.Time);
            host.Submit(newer);
        };
        try
        {
            var first = await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (first.Time != replacementTime)
                throw new InvalidOperationException("The paced AI draw presented an older frame ahead of its replacement.");
            return (first.Arrival - replacementTime) / 10000.0;
        }
        finally
        {
            host.DiagnosticDuringSourceHold = null;
            host.FramePresented -= OnPresent;
        }
    }

    internal sealed class PacedVideoBackend(int width, int height, long arrivalJitter = 0, bool pan = false, long arrivalSpike = 0,
        bool settle = false, bool deviceClock = false, bool fastTurns = false, bool packed = false, bool mixed = false) : ICaptureBackend
    {
        const int SpikeInterval = 60, SettlingBlock = 120;
        const long Period = 166_667;
        internal long DeliveredBetween(long first, long last)
        {
            long firstTick = (first - origin) / 160_000, lastTick = (last - origin) / 160_000;
            return (lastTick - lastTick / 25) - (firstTick - firstTick / 25) + 1;
        }
        internal bool IsAfterSpike(long time) => (time - origin) / Period % SpikeInterval is >= 1 and <= 8;
        internal bool IsSettled(long time)
        {
            long index = (time - origin) / Period;
            return InStableBlock(index) && index % SettlingBlock >= 8;
        }
        static bool InStableBlock(long index) => index / SettlingBlock % 2 == 1;
        readonly ManualResetEvent stopped = new(false);
        SafeWaitHandle? timer; readonly nint[] waitHandles = new nint[2];
        readonly object shutdownGate = new(); bool disposed;
        long next, origin, frames, previous;
        readonly List<double> intervals = new();
        byte[]? panPattern;
        public long Frames => Interlocked.Read(ref frames);
        public PixelLayout Layout => packed ? PixelLayout.Yuy2 : PixelLayout.Nv12;
        public int AudioRate => 0;
        public int AudioChannels => 0;
        public void Open(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            timer = CreateWaitableTimerEx(0, null, 2, 0x100002);
            if (timer.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            waitHandles[0] = stopped.SafeWaitHandle.DangerousGetHandle(); waitHandles[1] = timer.DangerousGetHandle();
            if (pan)
            {
                int stride = Layout.PixelStride();
                panPattern = new byte[width * height * stride];
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int offset = (y * width + x) * stride;
                        if (packed) panPattern[offset + 1] = 128;
                        panPattern[offset] = fastTurns ? TurnTexture(x / 24, y / 24)
                            : (byte)(16 + (17 * ((x / 13 + y / 9) % 13) + 5 * (x / 47 ^ y / 29)) % 220);
                    }
            }
            origin = next = Clock.Now;
        }
        public Packet? Read()
        {
            long index = Frames;
            // 24 delivered frames for every 25 ticks of the 16 ms device clock.
            long timestamp = deviceClock ? origin + (index + index / 24) * 160_000
                : arrivalJitter == 0 ? next : origin + index * Period;
            long extra = index % 2 == 1 && (!settle || !InStableBlock(index)) ? arrivalJitter : 0;
            if (index % SpikeInterval == 0) extra += arrivalSpike;
            long delay = timestamp + extra - Clock.Now;
            if (delay > 0)
            {
                long due = -delay;
                if (!SetWaitableTimer(timer!, ref due, 0, 0, 0, false)) throw new Win32Exception(Marshal.GetLastWin32Error());
                uint result = WaitForMultipleObjects(2, waitHandles, false, 2000);
                if (result == 0) return null;
                if (result != 1) throw new Win32Exception(Marshal.GetLastWin32Error(), "Synthetic frame timer wait failed.");
            }
            if (stopped.WaitOne(0)) return null;
            long now = Clock.Now; next = Math.Max(next + Period, now);
            if (previous != 0) intervals.Add((now - previous) / 10000.0); previous = now;
            index = Interlocked.Increment(ref frames);
            int bytes = packed ? width * height * 2 : width * height * 3 / 2;
            var frame = new Packet(bytes, false, width, height, Layout) { Time = arrivalJitter == 0 && !deviceClock ? now : timestamp, Duration = Period };
            if (panPattern is { } pattern)
            {
                long shiftPixels = fastTurns ? (index + (index - 1) / 24) * 72 : index * 19;
                int stride = Layout.PixelStride(), pitch = width * stride;
                int shift = (int)(shiftPixels % width) * stride;
                // Opposite motion exercises the optical-flow and readback
                // path that a pure translation can skip. Keep YUY2 pairs intact.
                int local = (int)(index * 8 % width) * stride;
                for (int y = 0; y < height; y++)
                {
                    if (mixed) shift = y < height / 2 ? local : pitch - local;
                    int row = y * pitch;
                    pattern.AsSpan(row + shift, pitch - shift).CopyTo(frame.Bytes.AsSpan(row));
                    pattern.AsSpan(row, shift).CopyTo(frame.Bytes.AsSpan(row + pitch - shift));
                }
            }
            else if (packed) Array.Fill(frame.Bytes, (byte)128, 0, bytes);
            else Array.Fill(frame.Bytes, (byte)(index % 100 + 60), 0, width * height);
            if (!packed) Array.Fill(frame.Bytes, (byte)128, width * height, width * height / 2);
            return frame;
        }
        static byte TurnTexture(int column, int row)
        {
            uint cell = unchecked((uint)(column * 73856093 ^ row * 19349663));
            cell = unchecked((cell ^ (cell >> 13)) * 1274126177);
            return (byte)(16 + (cell ^ (cell >> 16)) % 220);
        }

        internal Dictionary<string, object> CadenceStats()
        {
            intervals.Sort();
            return new() { ["syntheticInputIntervalP1Ms"] = intervals[(int)((intervals.Count - 1) * .01)], ["syntheticInputIntervalP95Ms"] = intervals[(int)((intervals.Count - 1) * .95)],
                ["syntheticInputIntervalP99Ms"] = intervals[(int)((intervals.Count - 1) * .99)], ["syntheticInputBurstsUnder4ms"] = intervals.Count(x => x < 4) };
        }
        public void Shutdown() { lock (shutdownGate) { if (!disposed) stopped.Set(); } }
        public void Dispose() { lock (shutdownGate) { if (disposed) return; stopped.Set(); timer?.Dispose(); stopped.Dispose(); disposed = true; } }
    }
}
