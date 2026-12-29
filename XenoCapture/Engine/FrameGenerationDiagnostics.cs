using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using XenoCapture.UI;

namespace XenoCapture.Engine;
internal static class FrameGenerationDiagnostics
{
    static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    public static async Task Run(string folder, bool soak = false)
    {
        Directory.CreateDirectory(folder);
        if (Environment.GetCommandLineArgs().Contains("--profiles-only"))
        {
            await MainWindow.CheckPhonePreviewDefaults();
            await File.WriteAllTextAsync(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new { profiles = "PASS" }));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--warp-pixels"))
        {
            await Task.Run(() => CheckFrameWarp(folder));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--vfx-setup-only"))
        {
            await CheckVfxSetup(folder);
            await Task.Run(() => UpscalingDiagnostics.CheckEffects(Directory.CreateDirectory(Path.Combine(folder, "effects")).FullName));
            await Task.Run(() => UpscalingDiagnostics.CheckDoubleSr(Directory.CreateDirectory(Path.Combine(folder, "double")).FullName));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--pan-pixels"))
        {
            await Task.Run(() => CheckPanPixels(folder));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--vfg-flow"))
        {
            await Task.Run(() => CheckVfgFlow(folder));
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--vfg-only") >= 0)
        {
            await Task.Run(() => CheckVfg(folder));
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--dlssg-only") >= 0)
        {
            await Task.Run(() => CheckDlssGeneration(folder));
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--rife-only") >= 0)
        {
            var report = await Task.Run(() => CheckRife(folder));
            await File.WriteAllTextAsync(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(report));
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--extended-motion-only") >= 0)
        {
            var extended = await RunExtendedMotion(folder);
            extended["result"] = "PASS";
            await File.WriteAllTextAsync(Path.Combine(folder, "results.json"),
                JsonSerializer.Serialize(extended, new JsonSerializerOptions { WriteIndented = true }));
            return;
        }
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--gap-recovery-only") >= 0)
        {
            var recovery = await RunGapRecoveryUi();
            recovery["result"] = "PASS";
            await File.WriteAllTextAsync(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(recovery));
            return;
        }
        if(Array.IndexOf(Environment.GetCommandLineArgs(),"--high-rate-only")>=0)
        {
            bool test1440p = Array.IndexOf(Environment.GetCommandLineArgs(), "--1440p-output") >= 0;
            var rate=await RunHighRateUi(folder, test1440p);rate["result"]="PASS";
            await File.WriteAllTextAsync(Path.Combine(folder,"results.json"),JsonSerializer.Serialize(rate,new JsonSerializerOptions{WriteIndented=true}));return;
        }
        var results = await Task.Run(() => RunGpu(folder));
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--gpu-only") < 0)
        {
            foreach (var item in await RunUi(folder, soak ? 20 : 0)) results[item.Key] = item.Value;
            foreach (var item in await RunGapRecoveryUi()) results[item.Key] = item.Value;
            foreach (var item in await RunHighRateUi(folder)) results[item.Key] = item.Value;
        }
        results["result"] = "PASS";
        await File.WriteAllTextAsync(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    }
    static void CheckVfgFlow(string folder)
    {
        using var apartment = new Apartment();
        using var renderer = new D3DPreview(0, 1920, 1080)
        {
            UseVfg = true, DisableFrameBudgetForDiagnostics = true, Repair = FrameRepair.None
        };
        using var a = Pattern(0, 1920, 1080);
        using var b = Pattern(24, 1920, 1080);
        using var expected = Pattern(12, 1920, 1080);
        b.Time = a.Time + a.Duration;
        Require(renderer.PrepareInterpolation(a) && renderer.PrepareInterpolation(b), "VFG test pair missing.");
        var models = new List<object>();
        var hashes = new HashSet<string>();
        string? baseline = null;
        foreach (int height in new[] { 540, 720, 864, 1080, 540 })
        {
            File.WriteAllText(Path.Combine(folder, "stage.txt"), $"Flow {height}");
            renderer.MediumFlowHeight = height;
            renderer.RenderMidpoint(0, PreviewUpscaler.Standard);
            Require(renderer.VfgGenerated > 0, renderer.VfgFailure ?? "VFG not active.");
            var pixels = renderer.Readback();
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
            a.Time = b.Time + a.Duration;
            b.Time = a.Time + a.Duration;
            Require(renderer.PrepareInterpolation(a) && renderer.PrepareInterpolation(b), "VFG repeat pair missing.");
            renderer.RenderMidpoint(0, PreviewUpscaler.Standard);
            Require(pixels.AsSpan().SequenceEqual(renderer.Readback()), "Flow size did not persist across pairs.");
            baseline ??= hash;
            Require(height != 540 || baseline == hash, "Default VFG changed after a flow switch.");
            Require(Environment.GetEnvironmentVariable("FGX_LARGE_FLOW_RESOLUTION") == null, "VFG flow override leaked.");
            hashes.Add(hash);
            double error = Error(pixels, expected.Bytes, 1920, 1080);
            Require(error < Error(a.Bytes, expected.Bytes, 1920, 1080) * .85, "VFG lost motion.");
            models.Add(new { height, hash, error });
            File.WriteAllText(Path.Combine(folder, "models.json"), JsonSerializer.Serialize(models));
        }
        Require(hashes.Count == 4, "VFG did not produce four distinct flow outputs.");
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new { result = "PASS", models }));
    }

    static async Task CheckVfxSetup(string folder)
    {
        // Offline only. Exercise the public layout without touching the user's install.
        VfxRuntime.UseIsolatedTestFolder(folder);
        VfxRuntime.VerifyBridge();
        Require(VfxRuntime.Resolve() == null, "Use a public build without a bundled VFX runtime.");
        await CheckDialog(false);
        await CheckDialog(true);
        try
        {
            using var invalid = new MemoryStream(new byte[64]);
            await VfxInstaller.InstallVerifiedAsync(invalid, VfxRuntime.Root, CancellationToken.None);
            throw new InvalidOperationException("Truncated package accepted.");
        }
        catch (InvalidDataException) { }
        await using var package = File.OpenRead(Path.Combine(folder, VfxInstaller.Package));
        using (var corrupt = new FileStream(Path.Combine(VfxRuntime.Root, "invalid.whl"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
        {
            corrupt.SetLength(package.Length);
            try
            {
                await VfxInstaller.InstallVerifiedAsync(corrupt, VfxRuntime.Root, CancellationToken.None);
                throw new InvalidOperationException("Incorrect package hash accepted.");
            }
            catch (InvalidDataException ex) when (ex.Message == "NVIDIA package verification failed.") { }
        }
        try
        {
            await VfxInstaller.InstallVerifiedAsync(package, VfxRuntime.Root, new CancellationToken(true));
            throw new InvalidOperationException("Canceled install succeeded.");
        }
        catch (OperationCanceledException) { }
        Require(!Directory.EnumerateFileSystemEntries(VfxRuntime.Root).Any(), "Failed install left staged files.");
        await Task.Run(() => CheckVfg(folder, package));
        string version = Path.Combine(VfxRuntime.Root, VfxInstaller.Version);
        Require(VfxRuntime.Resolve() == VfxRuntime.Libraries(version), "Wrong installed runtime.");
        Require(Directory.GetFiles(Path.Combine(version, VfxInstaller.Licenses)).Length == 5, "Missing license files.");
        await CheckDialog(false, installed: true);

        async Task CheckDialog(bool light, bool installed = false)
        {
            var dialog = new VfxSetupDialog(light) { ShowActivated = false };
            dialog.Show();
            try
            {
                var clock = Stopwatch.StartNew();
                while (dialog.Status.Text.StartsWith("Checking", StringComparison.Ordinal))
                {
                    if (clock.ElapsedMilliseconds > 10000) throw new TimeoutException("Video Effects setup stalled.");
                    await Task.Delay(20);
                }
                dialog.UpdateLayout();
                Require(dialog.Verified == installed && dialog.Install.IsVisible != installed && !dialog.Install.IsEnabled &&
                    (installed ? dialog.Status.Text.StartsWith("Verified") : dialog.Consent.IsChecked == false),
                    "Unexpected setup state. " + dialog.Status.Text);
                if (!installed)
                {
                    dialog.Consent.IsChecked = true;
                    Require(dialog.Install.IsEnabled, "Consent did not enable the download.");
                    dialog.Consent.IsChecked = false;
                }
                var image = new RenderTargetBitmap((int)Math.Ceiling(dialog.ActualWidth), (int)Math.Ceiling(dialog.ActualHeight),
                    96, 96, PixelFormats.Pbgra32);
                image.Render(dialog);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(image));
                using var output = File.Create(Path.Combine(folder, installed ? "installed.png" : light ? "light.png" : "dark.png"));
                png.Save(output);
            }
            finally { dialog.Close(); }
        }
    }

    static void CheckVfg(string folder, Stream? installPackage = null)
    {
        using var apartment = new Apartment();
        var report = new Dictionary<string, object>();
        using var renderer = new D3DPreview(0, 1920, 1080) { UseVfg = true, DisableFrameBudgetForDiagnostics = true };
        using var first = Pattern(0, 1920, 1080);
        using var last = Pattern(24, 1920, 1080);
        first.Time = Clock.Now;
        last.Time = first.Time + 333333;
        Require(renderer.PrepareInterpolation(first) && renderer.PrepareInterpolation(last) && renderer.CanGenerateMidpoint,
            "Missing VFG pair.");
        if (installPackage != null)
        {
            // Keep the renderer on its original thread across setup, like an active preview.
            renderer.MotionQuality = MotionQuality.Medium;
            renderer.RenderIntermediate(1, 2, 0, PreviewUpscaler.Standard);
            Require(renderer.VfgFailure != null && renderer.VfgGenerated == 0, "Expected missing VFG runtime.");
            VfxInstaller.InstallVerifiedAsync(installPackage, VfxRuntime.Root, CancellationToken.None).GetAwaiter().GetResult();
            renderer.RetryVideoEffects();
            renderer.RenderIntermediate(1, 2, 0, PreviewUpscaler.Standard);
            Require(renderer.VfgGenerated == 1, renderer.VfgFailure ?? "Active renderer did not recover after setup.");
            report["retryAfterInstall"] = "PASS";
        }
        foreach (var quality in new[] { MotionQuality.Medium, MotionQuality.HighMedium, MotionQuality.HighLow, MotionQuality.MediumLow })
        {
            renderer.MotionQuality = quality;
            renderer.Repair = quality == MotionQuality.MediumLow
                ? FrameRepair.Refine | FrameRepair.Borders | FrameRepair.Flicker : FrameRepair.Refine;
            foreach (int factor in new[] { 2, 3, 4, 5, 6, 7, 8 })
            {
                string test = $"{quality}-{factor}";
                File.WriteAllText(Path.Combine(folder, "stage.txt"), test);
                var phases = new List<object>();
                // Changing the model can start a fresh session and reset its counter.
                long previousCount = 0;
                for (int step = 1; step < factor; step++)
                {
                    var timer = Stopwatch.StartNew();
                    var frame = renderer.RenderIntermediate(step, factor, 0, PreviewUpscaler.Standard);
                    var pixels = renderer.Readback();
                    double ms = timer.Elapsed.TotalMilliseconds;
                    Require(renderer.VfgGenerated > previousCount && frame.Kind == PresentationKind.Interpolated,
                        renderer.VfgFailure ?? "VFG inference inactive");
                    previousCount = renderer.VfgGenerated;
                    using var reference = Pattern((int)Math.Round(24.0 * step / factor), 1920, 1080);
                    double error = Error(pixels, reference.Bytes, 1920, 1080);
                    double held = Math.Min(Error(pixels, first.Bytes, 1920, 1080), Error(pixels, last.Bytes, 1920, 1080));
                    Require(error < held * .85, $"VFG {test} phase {step} missed the pan ({error:F2} vs {held:F2}).");
                    phases.Add(new { step, ms, error });
                }
                report[test] = phases;
            }
        }
        int sessions = renderer.VfgSessionCreations;
        renderer.ResetForLayout(FrameGenerationMode.Vfg2x);
        Require(!renderer.HasInterpolationFrame && !renderer.CanGenerateMidpoint,
            "VFG retained motion history across a layout change.");
        using var a = Pattern(48, 1920, 1080);
        using var b = Pattern(72, 1920, 1080);
        a.Time = last.Time + 333333;
        b.Time = a.Time + 333333;
        Require(renderer.PrepareInterpolation(a) && !renderer.HasInterpolationPair &&
            renderer.PrepareInterpolation(b) && renderer.CanGenerateMidpoint, "Missing fresh VFG pair after resizing.");
        long count = renderer.VfgGenerated;
        int hits = renderer.PreparedVfgHits;
        renderer.PrepareVfgPhase(1, 2);
        renderer.PrepareVfgPhase(1, 2);
        Require(renderer.VfgGenerated == count, "VFG counted preparation as a rendered image.");
        renderer.RenderIntermediate(1, 2, 0, PreviewUpscaler.Standard);
        Require(renderer.PreparedVfgHits == hits + 1, "The prepared VFG estimate was not consumed once.");
        Require(renderer.VfgSessionCreations == sessions && renderer.VfgGenerated == count + 1,
            "The same VFG model was reloaded or bypassed after a layout change.");
        using var center = Pattern(60, 1920, 1080);
        var image = renderer.Readback();
        Require(Error(image, center.Bytes, 1920, 1080) < Error(image, a.Bytes, 1920, 1080) * .85,
            "VFG used stale input after a layout change.");
        if (renderer.HardwareOpticalFlowActive)
        {
            renderer.ResetForLayout(FrameGenerationMode.Vfg2x);
            renderer.Repair = FrameRepair.Refine;
            for (int i = 0; i < 3; i++)
            {
                using var input = Pattern(i * 24, 1920, 1080);
                input.Duration = 166_667;
                input.Time = b.Time + (i + 1) * input.Duration;
                Require(renderer.PrepareInterpolation(input, checkPan: true, warpMultiplier: 2), "VFG pan preparation failed.");
            }
            Require(renderer.VerifiedPan == new CameraPan(24, 0), "Expected a verified pan with VFG.");
            renderer.PrepareVfgPhase(1, 3);
            var combined = renderer.RenderIntermediate(1, 2, 0, PreviewUpscaler.Standard);
            Require(renderer.PreparedVfgHits == hits + 1, "VFG reused an estimate after the multiplier changed.");
            Require(combined.FromVfg && combined.Warped && renderer.VfgSessionCreations == sessions,
                "VFG and warp did not share the original provider session.");
            using var target = Pattern(39, 1920, 1080);
            using var midpoint = Pattern(36, 1920, 1080);
            var output = renderer.Readback();
            double error = Error(output, target.Bytes, 1920, 1080);
            double unshifted = Error(output, midpoint.Bytes, 1920, 1080);
            Require(error < unshifted * .5, $"VFG warp missed expected motion ({error:F2} vs {unshifted:F2}).");
            report["verifiedPanWithWarp"] = new { error, unshifted };
        }
        report["layoutReuse"] = "PASS";
        report["result"] = "PASS";
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(report));
    }

    static void CheckDlssGeneration(string folder)
    {
        using var apartment = new Apartment();
        var report = new Dictionary<string, object>();
        using var renderer = new D3DPreview(0, 1920, 1080) { UseDlssGeneration = true, DisableFrameBudgetForDiagnostics = true };
        using var a = Pattern(0, 1920, 1080);
        using var b = Pattern(12, 1920, 1080);
        a.Time = Clock.Now;
        b.Time = a.Time + 333333;
        Require(renderer.PrepareInterpolation(a) && renderer.PrepareInterpolation(b) && renderer.CanGenerateMidpoint, "Missing DLSS-G pair.");
        foreach (bool lite in new[] { true, false })
        foreach (int factor in new[] { 2, 3, 4, 6 })
        {
            string engine = lite ? "dlssg-lite" : "dlssg";
            File.WriteAllText(Path.Combine(folder, "stage.txt"), $"{engine} {factor}×");
            renderer.LiteGeneration = lite;
            var times = new List<double>();
            var errors = new List<double>();
            byte[]? last = null;
            for (int step = 1; step < factor; step++)
            {
                var elapsed = Stopwatch.StartNew();
                var frame = renderer.RenderIntermediate(step, factor, 0, PreviewUpscaler.Standard);
                var pixels = renderer.Readback();
                times.Add(elapsed.Elapsed.TotalMilliseconds);
                Require(renderer.DlssGenerated == step && frame.Kind == PresentationKind.Interpolated,
                    renderer.DlssGenerationFailure ?? "DLSS-G evaluation failed.");
                UpscalingDiagnostics.SavePng(Path.Combine(folder, $"{engine}-{factor}-{step}.png"), pixels, 1920, 1080);
                using var reference = Pattern(12 * step / factor, 1920, 1080);
                double error = Error(pixels, reference.Bytes, 1920, 1080);
                double nearest = Math.Min(Error(pixels, a.Bytes, 1920, 1080), Error(pixels, b.Bytes, 1920, 1080));
                Require(error < nearest * .75, $"{engine} {factor}× phase {step} missed the pan ({error:F2} vs {nearest:F2}).");
                errors.Add(error);
                Require(!pixels.AsSpan().SequenceEqual(a.Bytes.AsSpan(0, a.Length)) &&
                    !pixels.AsSpan().SequenceEqual(b.Bytes.AsSpan(0, b.Length)) &&
                    (last == null || !pixels.AsSpan().SequenceEqual(last)), "DLSS-G repeated a frame.");
                last = pixels;
            }
            report[$"{engine}{factor}xReadbackMs"] = times;
            report[$"{engine}{factor}xMeanErrors"] = errors;
        }
        renderer.Dlss = new(GenerationMotion: DlssMotion.Zero);
        var reduced = renderer.RenderIntermediate(1, 4, 0, PreviewUpscaler.Standard);
        Require(reduced.Kind == PresentationKind.Interpolated && renderer.DlssGenerated == 1,
            renderer.DlssGenerationFailure ?? "DLSS-G 6× to 4× zero-vector transition failed.");
        renderer.Dlss = DlssSettings.Default;
        File.WriteAllText(Path.Combine(folder, "stage.txt"), "DLSS-G + DLSS SR at QHD");
        renderer.Resize(2560, 1440);
        renderer.ResetInterpolation();
        Require(renderer.PrepareInterpolation(a), "Could not prime DLSS-G at QHD.");
        renderer.RenderCachedFrame(0, PreviewUpscaler.Dlss);
        var before = renderer.Readback();
        Require(renderer.PrepareInterpolation(b) && renderer.CanGenerateMidpoint, "Missing QHD pair.");
        var middle = renderer.RenderIntermediate(1, 2, 0, PreviewUpscaler.Dlss);
        var generated = renderer.Readback();
        Require(renderer.DlssGenerated == 1 && middle.Kind == PresentationKind.Interpolated &&
            renderer.DlssActive && renderer.DlssStatus.Contains("2560×1440") &&
            !before.AsSpan().SequenceEqual(generated),
            renderer.DlssGenerationFailure ?? renderer.DlssFallbackReason ?? "Combined DLSS evaluation failed.");
        report["combinedQhd"] = renderer.DlssStatus;
        report["result"] = "PASS";
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(report));
    }
    static Dictionary<string, object> CheckRife(string folder)
    {
        using var apartment = new Apartment();
        var report = new Dictionary<string, object>();
        foreach (int factor in new[] { 2, 3 })
        {
            using var renderer = new D3DPreview(0, 640, 360) { UseRife = true, DisableFrameBudgetForDiagnostics = true };
            using var a = Pattern(0);
            using var b = Pattern(12);
            a.Time = Clock.Now;
            b.Time = a.Time + 333333;
            Require(renderer.PrepareInterpolation(a) && renderer.PrepareInterpolation(b) && renderer.CanGenerateMidpoint, "Missing RIFE pair.");
            var times = new List<double>();
            for (int i = 0; i < 10; i++)
            {
                int step = i % (factor - 1) + 1;
                var timer = Stopwatch.StartNew();
                var frame = renderer.RenderIntermediate(step, factor, 0, PreviewUpscaler.Standard);
                var output = renderer.Readback();
                times.Add(timer.Elapsed.TotalMilliseconds);
                Require(renderer.RifeEvaluations == i + 1 && frame.Kind == PresentationKind.Interpolated,
                    renderer.RifeFailure ?? "RIFE inference was bypassed.");
                if (i >= factor - 1) continue;
                using var reference = Pattern(12 * step / factor);
                UpscalingDiagnostics.SavePng(Path.Combine(folder, $"rife-{factor}-{step}.png"), output, 640, 360);
                Require(Error(output, reference.Bytes) < .75 * Error(a.Bytes, reference.Bytes), "RIFE missed the known pan.");
            }
            report[$"rife{factor}xReadbackMs"] = times;
            using var full = new D3DPreview(0, 1920, 1080) { UseRife = true, DisableFrameBudgetForDiagnostics = true };
            using var x = Pattern(0, 1920, 1080);
            using var y = Pattern(12, 1920, 1080);
            x.Time = Clock.Now;
            y.Time = x.Time + 333333;
            Require(full.PrepareInterpolation(x) && full.PrepareInterpolation(y) && full.CanGenerateMidpoint, "Missing 1080p pair.");
            full.RenderIntermediate(1, factor, 0, PreviewUpscaler.Standard);
            full.Readback();
            var elapsed = Stopwatch.StartNew();
            for (int j = 0; j < 12; j++) full.RenderIntermediate(1 + j % (factor - 1), factor, 0, PreviewUpscaler.Standard);
            full.Readback();
            Require(full.RifeEvaluations == 13, full.RifeFailure ?? "1080p inference failed.");
            report[$"rife{factor}x1080pMeanMs"] = elapsed.Elapsed.TotalMilliseconds / 12;
        }
        report["result"] = "PASS";
        return report;
    }
    static void CheckHighRateCadence()
    {
        const long period = 166_667, start = 1_000_000;
        var budget = new GenerationDeliveryBudget();
        for (int i = 0; i < 36; i++)
        {
            bool replaced = i < 3 || (i is >= 12 and < 24 && i % 3 == 0);
            Require(budget.Overloaded(replaced, period, period) == (i == 23),
                "The delivery budget missed sustained overload or penalized a short burst.");
        }
        for (int i = 0; i < 36; i++)
            Require(!budget.Overloaded(true, period, 2 * period), "Half-rate transport triggered overload.");
        var stable = new HighRateCadence();
        var limited = new HighRateCadence();
        for (int i = 0; i < 270; i++)
            stable.Observe(start + i * 41_667L, period);
        for (int i = 0; i < 100; i++)
            limited.Observe(start + i * 55_556L, period);
        Require(!stable.NeedsLowerMultiplier && !limited.NeedsLowerMultiplier, "A sustainable rate or a short stall triggered a downgrade.");
        for (int i = 100; i < 205; i++)
            limited.Observe(start + i * 55_556L, period);
        Require(limited.NeedsLowerMultiplier && !HighRateCadence.Eligible(333_333), "Sustained missed high-refresh slots did not select the steadier cadence.");
        Require(FrameGenerationPolicy.HighRateFallbackMultiplier(166_667, 240, true) == 2 &&
                FrameGenerationPolicy.HighRateFallbackMultiplier(166_833, 239.76, true) == 2 &&
                FrameGenerationPolicy.HighRateFallbackMultiplier(166_667, 360, true) == 3 &&
                FrameGenerationPolicy.HighRateFallbackMultiplier(166_667, 240, false) == 3,
            "The high-rate fallback did not preserve an even refresh cadence when possible.");
    }

    static void CheckDisplayTiming()
    {
        Require(FrameGenerationPolicy.FitDisplay(166_833, 179.82) == 3 &&
            FrameGenerationPolicy.FitDisplay(166_667, 240) == 4 &&
            FrameGenerationPolicy.FitDisplay(333_333, 240) == 8 &&
            FrameGenerationPolicy.FitDisplay(333_333, 240, 7) == 4 &&
            FrameGenerationPolicy.FitDisplay(166_667, 60) == 1, "Auto did not fit the active refresh rate.");
        Require(FrameGenerationPolicy.PromoteSmoothPair(166_667, 333_334, 500_000) &&
            !FrameGenerationPolicy.PromoteSmoothPair(166_667, 333_334, 333_334) &&
            !FrameGenerationPolicy.PromoteSmoothPair(166_667, 333_334, 666_668) &&
            !FrameGenerationPolicy.PromoteSmoothPair(333_333, 333_333, 500_000), "Smooth promotion crossed a transport boundary.");
        foreach (var mode in FrameGenerationPolicy.Choices)
            Require(FrameGenerationPolicy.FromSelection(FrameGenerationPolicy.SelectionIndex(mode)) == mode, "A selectable mode cannot round-trip.");
        for (int id = 4; id <= 7; id++)
            Require(FrameGenerationPolicy.SelectionIndex((FrameGenerationMode)id) == 0, "A legacy setting enabled new interpolation.");

        var grid = new GeneratedDisplayTiming();
        const long start = 10_000_000, tick = 50_000, due = start + 6 * tick - 500;
        for (uint i = 0; i <= 5; i++) grid.Observe(i, start + i * tick, 200);
        long release = grid.Release(due, tick, 200, due - tick);
        Require(release < due && release >= due - 9_000 && grid.Release(due - 15_000, tick, 200, 0) == due - 15_000 &&
            grid.Release(due + 12 * tick, tick, 200, 0) == due + 12 * tick &&
            grid.Release(due, tick, 200, due - tick / 2) == due, "Display release moved an unqualified or crowded phase.");
        grid.Observe(6, start + 6 * tick - 8_000, 200);
        Require(grid.Release(due, tick, 200, 0) == due, "Unstable display measurements advanced a phase.");
        Require(MotionQualityPolicy.ForPhase(MotionQuality.HighMedium, 1, 2) == MotionQuality.High &&
            MotionQualityPolicy.ForPhase(MotionQuality.HighLow, 1, 3) == MotionQuality.Low &&
            MotionQualityPolicy.ForPhase(MotionQuality.HighLow, 2, 3) == MotionQuality.High &&
            MotionQualityPolicy.ForPhase(MotionQuality.MediumLow, 4, 8) == MotionQuality.Medium, "Mixed motion quality missed the central phase.");
    }

    static void CheckPackedMotion()
    {
        const int width = 640, height = 360;
        using var a = new Packet(width * height * 2, false, width, height, PixelLayout.Yuy2)
            { Time = 1_000_000, Duration = 166_667, FullRange = true };
        using var b = new Packet(a.Length, false, width, height, PixelLayout.Yuy2)
            { Time = a.Time + a.Duration, Duration = a.Duration, FullRange = true };
        var noise = new Random(41);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = 2 * (y * width + x), j = 2 * (y * width + (x + 16) % width);
            a.Bytes[i] = b.Bytes[j] = (byte)noise.Next(256);
            a.Bytes[i + 1] = b.Bytes[j + 1] = 128;
        }
        Require(Math.Abs(CameraPan.Detect(a, b).X) == 16, "Packed luma sampling missed the pan.");
        using var renderer = new D3DPreview(0, width, height) { DisableFrameBudgetForDiagnostics = true };
        Require(renderer.PrepareInterpolation(a) && renderer.PrepareInterpolation(b), "YUY2 interpolation upload failed.");
        renderer.RenderCachedFrame(0, PreviewUpscaler.Standard);
        using var expected = PixelConversion.ToBgra(b);
        Require(expected.Bytes.AsSpan(0, expected.Length).SequenceEqual(renderer.Readback()),
            "The cached YUY2 source changed during generation.");
    }

    internal static Dictionary<string, object> RunGpu(string folder)
    {
        Directory.CreateDirectory(folder); using var apartment = new Apartment();
        var checks = new Dictionary<string, object>();
        CheckHighRateCadence();
        CheckDisplayTiming();
        checks["generatedDisplayTiming"] = "pass";
        checks["adaptiveHighRateCadence"] = "pass";
        CheckPackedMotion();
        checks["packedSourcePan"] = "pass";
        CheckPrediction(checks);
        using var first = Pattern(0); using var second = Pattern(16); using var expected = Pattern(8);
        first.Time = Clock.Now; second.Time = first.Time + 333333; expected.Time = first.Time + 166667;
        using (var renderer = new D3DPreview(0, 640, 360) { DisableFrameBudgetForDiagnostics = true })
        {
            Require(renderer.PrepareInterpolation(first), renderer.FrameGenerationFailure ?? "First-frame preparation failed.");
            Require(renderer.PrepareInterpolation(second), renderer.FrameGenerationFailure ?? "Second-frame preparation failed.");
            checks["cameraMotionConfidence"] = renderer.FrameMotionConfidence; checks["analysisMs"] = renderer.FrameAnalysisMs;
            checks["hardwareOpticalFlowActive"]=renderer.HardwareOpticalFlowActive;checks["opticalFlowFallback"]=renderer.OpticalFlowFallbackReason??"none";
            File.WriteAllText(Path.Combine(folder,"gpu-stage.json"),JsonSerializer.Serialize(checks));
            Require(renderer.CanGenerateMidpoint, "Known camera translation was rejected: " + renderer.FrameGenerationDetail);
            var info = renderer.RenderMidpoint(0, PreviewUpscaler.Standard); byte[] middle = renderer.Readback();
            Require(info.Kind == PresentationKind.Interpolated, "No motion-interpolated frame was rendered.");
            double generatedError = Error(middle, expected.Bytes), repeatError = Error(first.Bytes, expected.Bytes);
            checks["midpointMeanAbsoluteError"] = generatedError; checks["repeatedFrameMeanAbsoluteError"] = repeatError;
            checks["translationUnmatchedHighContrastFraction"] = renderer.UnmatchedHighContrastFraction;
            Require(generatedError < repeatError * .65, "The generated frame did not approach the known midpoint image.");
            UpscalingDiagnostics.SavePng(Path.Combine(folder, "previous.png"), first.Bytes, 640, 360);
            UpscalingDiagnostics.SavePng(Path.Combine(folder, "generated.png"), middle, 640, 360);
            UpscalingDiagnostics.SavePng(Path.Combine(folder, "expected.png"), expected.Bytes, 640, 360);
            int hudDifferences = 0;
            for (int y = 30; y < 68; y++) for (int x = 40; x < 200; x++)
            for (int channel = 0; channel < 3; channel++) if (middle[(y * 640 + x) * 4 + channel] != expected.Bytes[(y * 640 + x) * 4 + channel]) hudDifferences++;
            Require(hudDifferences == 0, "Static HUD pixels moved or ghosted."); checks["staticHudDifferences"] = hudDifferences;
            renderer.RenderCachedFrame(0, PreviewUpscaler.Standard); Require(second.Bytes.AsSpan(0, second.Length).SequenceEqual(renderer.Readback()), "Source frames changed during frame-generation presentation.");
            double analysisTotal = 0; int confidentPairs = 0; long benchmarkTime = second.Time;
            for (int pass = 0; pass < 16; pass++)
            {
                var input = pass % 2 == 0 ? first : second; benchmarkTime += 333333; input.Time = benchmarkTime;
                renderer.PrepareInterpolation(input); if (pass >= 4) analysisTotal += renderer.FrameAnalysisMs;
                if (renderer.CanGenerateMidpoint) confidentPairs++;
            }
            checks["warmAnalysisMeanMs"] = analysisTotal / 12; checks["confidentPairsIn16MotionSamples"] = confidentPairs;
            second.Time = first.Time + 40 * 333333L; renderer.PrepareInterpolation(second);
            second.Time += 333333; renderer.PrepareInterpolation(second); renderer.RenderMidpoint(0, PreviewUpscaler.Standard);
            Require(!renderer.CanGenerateMidpoint && second.Bytes.AsSpan(0, second.Length).SequenceEqual(renderer.Readback()), "Static input produced invented pixels.");
            using var cut = new Packet(640 * 360 * 4, false, 640, 360) { Time = second.Time + 333333, Duration = 333333 };
            for (int i = 0; i < cut.Length; i += 4) { cut.Bytes[i] = 240; cut.Bytes[i + 1] = 10; cut.Bytes[i + 2] = 10; cut.Bytes[i + 3] = 255; }
            renderer.PrepareInterpolation(cut); var fallback = renderer.RenderMidpoint(0, PreviewUpscaler.Standard);
            Require(!renderer.CanGenerateMidpoint && fallback.Kind == PresentationKind.Repeated && second.Bytes.AsSpan(0, second.Length).SequenceEqual(renderer.Readback()), "A scene cut blended unrelated images.");
            checks["sceneCutFallback"] = "pass"; checks["surfaceBytesAt640x360"] = renderer.FrameGenerationSurfaceBytes;
            renderer.ResetInterpolation(); Require(renderer.FrameGenerationSurfaceBytes == 0, "Disabling frame generation retained its frame history.");
        }
        using (var renderer = new D3DPreview(0, 1920, 1080) { DisableFrameBudgetForDiagnostics = true })
        using (var a = Pattern(0,1920,1080)) using (var b = Pattern(12,1920,1080))
        {
            long time = Clock.Now; double total = 0; int active = 0;
            for (int pass = 0; pass < 14; pass++)
            {
                var frame = pass % 2 == 0 ? a : b; frame.Time = time; frame.Duration = 166667; time += 166667;
                Require(renderer.PrepareInterpolation(frame), renderer.FrameGenerationFailure ?? "1080p interpolation preparation failed.");
                if (pass >= 4) { total += renderer.FrameAnalysisMs; if (renderer.CanGenerateMidpoint) active++; }
                renderer.RenderMidpoint(.25, PreviewUpscaler.Standard);
            }
            renderer.Readback(); checks["warm1080pAnalysisMeanMs"] = total / 10; checks["confident1080pPairs"] = active;
            checks["surfaceBytesAt1080p"] = renderer.FrameGenerationSurfaceBytes;
            Require(active > 5, "1080p motion interpolation was not effective.");
            Require(renderer.FrameGenerationSurfaceBytes < 32 * 1024 * 1024, "The 32 MiB GPU surface budget was exceeded.");
        }
        using (var unsupported = new D3DPreview(0,640,360) { ForceFrameGenerationUnavailable = true })
        {
            Require(!unsupported.PrepareInterpolation(first) && unsupported.FrameGenerationFailure != null && unsupported.FrameGenerationSurfaceBytes == 0, "Unsupported frame generation did not fall back cleanly.");
            unsupported.Draw(first,0); Require(first.Bytes.AsSpan(0,first.Length).SequenceEqual(unsupported.Readback()), "Unsupported frame generation damaged native preview.");
        }
        Require(FrameGenerationPolicy.CanGenerate(333333, 59, 1920,1080, 2), "Fractional refresh-rate rounding was not tolerated.");
        Require(FrameGenerationPolicy.CanGenerate(333333, 60, 1920,1080, 2), "30-to-60 policy rejected a supported screen.");
        for (int multiplier = 2; multiplier <= FrameGenerationPolicy.MaximumMultiplier; multiplier++)
        {
            Require(FrameGenerationPolicy.Multiplier(FrameGenerationPolicy.FromSelection(multiplier - 1)) == multiplier, "A saved mode maps to the wrong multiplier.");
            Require(FrameGenerationPolicy.CanGenerate(166667, 60 * multiplier, 1920,1080, multiplier), "60 FPS refresh policy rejected factor " + multiplier);
            Require(!FrameGenerationPolicy.CanGenerate(166667, 60, 1920,1080, multiplier), "A high-rate mode was enabled on a 60 Hz screen.");
            Require(!FrameGenerationPolicy.CanGenerate(166667, 240, 3840,2160, multiplier), "The lightweight source-resolution budget was ignored.");
            long previous = 10_000;
            for (int step = 1; step <= multiplier; step++)
            {
                long due = FrameGenerationPolicy.PhaseTime(10_000, 333333, step, multiplier);
                Require(due > previous && due == 10_000 + 333333L * step / multiplier, "Fractional deadlines drifted or repeated.");
                Require(FrameGenerationPolicy.MissedPhases(due + 333333L * 3 / (4 * multiplier), due, 333333, multiplier) == 0,
                    "DXGI readiness within the current interval discarded a valid phase.");
                long interval = 333333 / multiplier;
                long expiry = FrameGenerationPolicy.PhaseExpiry(due, interval);
                Require(FrameGenerationPolicy.MissedPhases(expiry - 1, due, 333333, multiplier) == 0
                    && FrameGenerationPolicy.MissedPhases(expiry, due, 333333, multiplier) == 1,
                    "The GPU slot deadline disagrees with phase recovery.");
                Require(FrameGenerationPolicy.MissedPhases(due + interval, due, 333333, multiplier) == 1
                    && FrameGenerationPolicy.MissedPhases(due + 333333, due, 333333, multiplier) == multiplier,
                    "A missed phase or a full source interval was classified incorrectly.");
                previous = due;
            }
            Require(previous == 343333, "The fractional schedule changed the source frame boundary.");
        }
        Require(!FrameGenerationPolicy.CanGenerate(166667,240,1920,1080,5) && FrameGenerationPolicy.Multiplier((FrameGenerationMode)99) == 1, "Invalid factors were accepted.");
        Require(FrameGenerationPolicy.ShouldPresentPhase(PresentationKind.Interpolated, true, 10, 0)
            && !FrameGenerationPolicy.ShouldPresentPhase(PresentationKind.Repeated, true, 10, 10)
            && FrameGenerationPolicy.ShouldPresentPhase(PresentationKind.Source, false, 10, 10)
            && FrameGenerationPolicy.ShouldPresentPhase(PresentationKind.Repeated, true, 11, 10),
            "A rejected late phase could rewind the visible frame or suppress a new pair.");
        checks["latePhaseDoesNotRewind"] = "pass";
        using (var renderer = new D3DPreview(0,640,360) { DisableFrameBudgetForDiagnostics = true })
        using (var a = Pattern(0)) using (var b = Pattern(12))
        {
            a.Time = 1_000_000; b.Time = a.Time + 333333;
            Require(renderer.PrepareInterpolation(a) && renderer.PrepareInterpolation(b) && renderer.CanGenerateMidpoint, "Fractional-frame motion was rejected.");
            long bytes = renderer.FrameGenerationSurfaceBytes;
            for (int multiplier = 3; multiplier <= FrameGenerationPolicy.MaximumMultiplier; multiplier++)
            {
                byte[]? previousPixels = null; var errors = new List<double>();
                for (int step = 1; step < multiplier; step++)
                {
                    using var expectedStep = Pattern((int)Math.Round(12.0 * step / multiplier));
                    var info = renderer.RenderIntermediate(step,multiplier,0,PreviewUpscaler.Standard); var pixels = renderer.Readback();
                    double error = Error(pixels,expectedStep.Bytes); errors.Add(error);
                    Require(info.Kind == PresentationKind.Interpolated && info.Time == a.Time + 333333L * step / multiplier && info.Duration == 333333 / multiplier, "Generated-frame metadata has the wrong fractional timing.");
                    Require(error < Error(a.Bytes,expectedStep.Bytes) * .65, "An intermediate frame did not approach its known image.");
                    Require(previousPixels == null || !pixels.AsSpan().SequenceEqual(previousPixels), "Different interpolation fractions produced identical images.");
                    for (int y = 30; y < 68; y++) for (int x = 40; x < 200; x++)
                    for (int channel = 0; channel < 3; channel++) Require(pixels[(y*640+x)*4+channel] == expectedStep.Bytes[(y*640+x)*4+channel], "A fractional frame altered the static HUD.");
                    UpscalingDiagnostics.SavePng(Path.Combine(folder,$"generated-{multiplier}x-{step}.png"),pixels,640,360); previousPixels = pixels;
                }
                checks[$"fractional{multiplier}xMeanAbsoluteErrors"] = errors;
                Require(renderer.FrameGenerationSurfaceBytes == bytes, "A higher factor allocated additional history or output surfaces.");
            }
            foreach (var tier in Enum.GetValues<MotionQuality>())
            {
                renderer.MotionQuality = tier;
                for (int step = 1; step <= 3; step++)
                    Require(renderer.RenderIntermediate(step, 4, 0, PreviewUpscaler.Standard).Kind == PresentationKind.Interpolated,
                        $"Motion quality {tier} rejected a known pan.");
            }
            checks["motionQualityTiers"] = "pass";
            renderer.MotionQuality = MotionQuality.Auto;
            renderer.RenderMidpoint(0,PreviewUpscaler.Standard); var oldMidpoint = renderer.Readback();
            renderer.RenderIntermediate(1,2,0,PreviewUpscaler.Standard); Require(oldMidpoint.AsSpan().SequenceEqual(renderer.Readback()), "The 2x midpoint changed.");
            using var cut = new Packet(640*360*4,false,640,360) { Time = b.Time+333333, Duration = 333333 };
            Array.Fill(cut.Bytes,(byte)255,0,cut.Length); renderer.PrepareInterpolation(cut);
            for (int multiplier = 3; multiplier <= FrameGenerationPolicy.MaximumMultiplier; multiplier++) for (int step = 1; step < multiplier; step++)
            {
                var fallback = renderer.RenderIntermediate(step,multiplier,0,PreviewUpscaler.Standard);
                Require(fallback.Kind == PresentationKind.Repeated && fallback.Time == b.Time && b.Bytes.AsSpan(0,b.Length).SequenceEqual(renderer.Readback()), "A scene cut generated pixels at a higher factor.");
            }
            checks["fractionalTimingHudCutAndSurfaceReuse"] = "pass";
        }
        checks["refreshRateAndMemoryLimits"] = "pass"; checks["staticSourceIdentity"] = "pass"; checks["sourceFrameIdentity"] = "pass";
        foreach(var item in HardwareInterpolationDiagnostics.Run(folder))checks[item.Key]=item.Value;
        checks["captureHardware"] = "not exercised"; checks["measuresButtonToScreenLatency"] = false; return checks;
    }
    internal static async Task<Dictionary<string, object>> RunUi(string folder, int cycles = 0)
    {
        var checks = new Dictionary<string, object>();
        async Task Wait(Func<bool> condition)
        { var clock = Stopwatch.StartNew(); while (!condition()) { if (clock.ElapsedMilliseconds > 8000) throw new TimeoutException("Frame-generation UI check timed out."); await Task.Delay(10); } }
        var source = new FrameGenerationTestSource();
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => source, TimeSpan.FromSeconds(2))) { ShowActivated = false };
        main.Show();
        try
        {
            main.DiagnosticApplySettingsJson(JsonSerializer.Serialize(new { Folder = folder, Resolution = 0, Bitrate = 1, Sharpness = .25, Upscaling = 1 }));
            Require(main.DiagnosticFrameGeneration == FrameGenerationMode.Off, "Old settings unexpectedly enabled buffering.");
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive2x); string saved = main.DiagnosticSettingsJson;
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Off); main.DiagnosticApplySettingsJson(saved);
            Require(main.DiagnosticFrameGeneration == FrameGenerationMode.Adaptive2x, "The frame-generation preference did not restore.");
            main.DiagnosticPrepareInput(); await main.DiagnosticConnectFullscreen();
            await Wait(() => main.DiagnosticPreview?.FrameGenerationActive == true);
            var host = main.DiagnosticPreview!; long shown = 0, generated = 0; double latency = 0;
            void OnPresent(PresentedFrame frame) { Interlocked.Increment(ref shown); if (frame.Kind == PresentationKind.Interpolated) Interlocked.Increment(ref generated); latency = Math.Max(latency,(Clock.Now-frame.Time)/10000.0); }
            host.FramePresented += OnPresent;
            try
            {
                await Task.Delay(300); Interlocked.Exchange(ref shown,0); Interlocked.Exchange(ref generated,0);
                long input = source.Frames; var clock = Stopwatch.StartNew(); await Task.Delay(4000);
                double elapsed = clock.Elapsed.TotalSeconds;
                checks["liveInputFps"] = (source.Frames-input)/elapsed; checks["liveOutputFps"] = Interlocked.Read(ref shown)/elapsed;
                checks["motionInterpolatedPresentations"] = Interlocked.Read(ref generated); checks["maximumSyntheticSampleAgeMs"] = latency;
                checks["frameGenerationStatus"] = host.FrameGenerationStatus;
                Require((double)checks["liveOutputFps"] > 50 && (double)checks["liveInputFps"] > 26, "The 30-to-60 presentation path stalled.");
                Require(generated > 10, "The live test only repeated frames and did not interpolate motion.");
            }
            finally { host.FramePresented -= OnPresent; }

            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Predictive60);
            await Wait(() => host.FrameGenerationActive && host.FrameGenerationStatus.Contains("no frame buffering", StringComparison.Ordinal));
            long sources = 0, predictions = 0;
            void CountPrediction(PresentedFrame frame)
            {
                if (frame.Kind == PresentationKind.Source) Interlocked.Increment(ref sources);
                if (frame.Kind == PresentationKind.Predicted) Interlocked.Increment(ref predictions);
            }
            host.FramePresented += CountPrediction;
            var predictiveSample = Stopwatch.StartNew();
            try { await Task.Delay(2000); }
            finally { host.FramePresented -= CountPrediction; }
            double sourceFps = Interlocked.Read(ref sources) / predictiveSample.Elapsed.TotalSeconds;
            double predictionFps = Interlocked.Read(ref predictions) / predictiveSample.Elapsed.TotalSeconds;
            checks["predictiveSourceFps"] = sourceFps;
            checks["predictiveGeneratedFps"] = predictionFps;
            Require(sourceFps > 26 && predictionFps > 5, "Prediction did not fill spare slots while keeping the source cadence.");

            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Off);
            await Wait(() => main.DiagnosticPreview?.FrameGenerationActive == false);
            Require(main.DiagnosticEmbedded.FrameGeneration == FrameGenerationMode.Off, "Off did not reach the windowed host.");
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive2x);
            await Wait(() => main.DiagnosticPreview?.FrameGenerationActive == true);
            await main.DiagnosticWindowed(); await Wait(() => main.DiagnosticPreview?.FrameGenerationActive == true);
            await main.DiagnosticFullscreen(); await Wait(() => main.DiagnosticPreview?.FrameGenerationActive == true);
            var buckets = new List<double>(); long soakGenerated = 0;
            async Task Sample(string phase)
            {
                File.WriteAllText(Path.Combine(folder,"stage.txt"),phase);
                await Wait(() => main.DiagnosticPreview?.FrameGenerationActive == true); await Task.Delay(250);
                var current = main.DiagnosticPreview!; long count = 0;
                void OnFrame(PresentedFrame frame) { Interlocked.Increment(ref count); if (frame.Kind == PresentationKind.Interpolated) Interlocked.Increment(ref soakGenerated); }
                current.FramePresented += OnFrame;
                try { var clock = Stopwatch.StartNew(); await Task.Delay(1000); double fps = Interlocked.Read(ref count)/clock.Elapsed.TotalSeconds; buckets.Add(fps); Require(fps>48,"Generated output stalled during "+phase+": "+fps); }
                finally { current.FramePresented -= OnFrame; }
            }
            for (int cycle=0; cycle<cycles; cycle++)
            {
                await main.DiagnosticWindowed(); await Sample("windowed "+(cycle+1));
                await main.DiagnosticFullscreen(); await Sample("fullscreen "+(cycle+1));
                if (cycle%5==4) { main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Off); await Wait(()=>main.DiagnosticPreview?.FrameGenerationActive==false); main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive2x); await Wait(()=>main.DiagnosticPreview?.FrameGenerationActive==true); }
            }
            if (cycles>0)
            {
                checks["soakFullscreenRoundTrips"]=cycles; checks["soakMinimumOutputFps"]=System.Linq.Enumerable.Min(buckets); checks["soakAverageOutputFps"]=System.Linq.Enumerable.Average(buckets); checks["soakMotionInterpolatedFrames"]=soakGenerated;
                Require(soakGenerated>cycles*20,"Soak did not exercise enough motion-interpolated presentations.");
            }
            await main.DiagnosticRecord(folder); var recording = main.DiagnosticRecorder ?? throw new InvalidOperationException("Recording did not start during frame generation.");
            await Task.Delay(1100); await main.DiagnosticRecord(folder);
            Require(recording.VideoSamplesWritten>=20 && recording.VideoSamplesWritten<=45,"Frame generation changed the recording's source frame rate.");
            checks["sourceRateRecordingWhileGenerating"] = recording.VideoSamplesWritten;
            await main.DiagnosticWindowed(); await Task.Delay(100); main.UpdateLayout();
            var image = new RenderTargetBitmap((int)Math.Ceiling(main.ActualWidth), (int)Math.Ceiling(main.ActualHeight), 96,96,PixelFormats.Pbgra32); image.Render(main);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image)); using (var file = File.Create(Path.Combine(folder,"interface.png"))) png.Save(file);
            main.DiagnosticStaleFailure(main.DiagnosticSession); await Wait(()=>!main.DiagnosticConnected && !main.DiagnosticBusy);
            await main.DiagnosticDisconnect(); Require(!main.DiagnosticConnected && !main.DiagnosticBusy, "Disconnect failed with generated output pending.");
            checks["settingsAndLiveSwitching"] = "pass"; checks["fullscreenAndDisconnectWhileGenerating"] = "pass";
        }
        finally { await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5)); }
        for (int multiplier = 3; multiplier <= 4; multiplier++)
            foreach (var item in await RunMultiplierUi(folder,multiplier,cycles > 0 ? 6 : 2)) checks[item.Key] = item.Value;
        return checks;
    }
    static async Task<Dictionary<string, object>> RunExtendedMotion(string folder)
    {
        await MainWindow.CheckPhonePreviewDefaults();
        bool hd = Environment.GetCommandLineArgs().Contains("--1080p-input");
        int width = hd ? 1920 : 640, height = hd ? 1080 : 360;
        var source = new FrameGenerationTestSource(60, 30, width: width, height: height, stretchPairs: true);
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => source, TimeSpan.FromSeconds(2)))
            { ShowActivated = false };
        var checks = new Dictionary<string, object> { ["preferences"] = "pass" };
        main.Show();
        try
        {
            main.DiagnosticPrepareInput();
            main.DiagnosticSelectCapped30Game(true);
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Smooth2x);
            await main.DiagnosticConnectFullscreen(fastestMonitor: true);
            var host = main.DiagnosticPreview!;
            double hz = DisplayTiming.RefreshRate(host.Handle);
            checks["refreshHz"] = hz;
            checks["sourceSize"] = $"{width}×{height}";
            bool vfgOnly = Environment.GetCommandLineArgs().Contains("--vfg-live");
            var modes = vfgOnly ? new[] { FrameGenerationMode.Vfg2x, FrameGenerationMode.Vfg3x,
                FrameGenerationMode.Vfg4x, FrameGenerationMode.Vfg5x, FrameGenerationMode.Vfg6x,
                FrameGenerationMode.Vfg7x, FrameGenerationMode.Vfg8x, FrameGenerationMode.VfgAuto, FrameGenerationMode.VfgSmooth2x }
                : new[] { FrameGenerationMode.Smooth2x, FrameGenerationMode.Rife2x, FrameGenerationMode.Rife3x,
                FrameGenerationMode.Dlss2x, FrameGenerationMode.Dlss3x, FrameGenerationMode.Dlss4x, FrameGenerationMode.Dlss6x,
                FrameGenerationMode.Auto, FrameGenerationMode.Adaptive5x,
                FrameGenerationMode.Adaptive6x, FrameGenerationMode.Adaptive7x, FrameGenerationMode.Adaptive8x };
            foreach (var mode in modes)
            {
                int target = mode is FrameGenerationMode.Auto or FrameGenerationMode.VfgAuto ? FrameGenerationPolicy.FitDisplay(333_332, hz)
                    : FrameGenerationPolicy.Multiplier(mode);
                if (!FrameGenerationPolicy.CanGenerate(333_332, hz, width, height, target)) continue;
                main.DiagnosticSelectFrameGeneration(mode);
                var elapsed = Stopwatch.StartNew();
                while (!host.FrameGenerationActive || host.EffectiveFrameGenerationMultiplier != target)
                {
                    if (elapsed.ElapsedMilliseconds > 7000) throw new TimeoutException(host.FrameGenerationStatus);
                    await Task.Delay(10);
                }
                if (mode is FrameGenerationMode.Rife2x or FrameGenerationMode.Rife3x)
                {
                    while (!host.FrameGenerationStatus.Contains("RIFE · DirectML", StringComparison.Ordinal))
                    {
                        if (elapsed.ElapsedMilliseconds > 20000) throw new TimeoutException(host.FrameGenerationStatus);
                        await Task.Delay(20);
                    }
                }
                if (vfgOnly)
                {
                    while (!host.FrameGenerationStatus.Contains("NVIDIA VFG", StringComparison.Ordinal))
                    {
                        if (elapsed.ElapsedMilliseconds > 20000) throw new TimeoutException(host.FrameGenerationStatus);
                        await Task.Delay(20);
                    }
                }
                if (FrameGenerationPolicy.UsesDlss(mode))
                {
                    while (!host.FrameGenerationStatus.Contains("NVIDIA DLSS-G", StringComparison.Ordinal))
                    {
                        if (elapsed.ElapsedMilliseconds > 30000) throw new TimeoutException(host.FrameGenerationStatus);
                        await Task.Delay(20);
                    }
                }
                await Task.Delay(250);
                int shown = 0, generated = 0, consecutive = 0, promoted = 0;
                void Observe(PresentedFrame f)
                {
                    Interlocked.Increment(ref shown);
                    if (f.Kind != PresentationKind.Interpolated) { consecutive = 0; return; }
                    Interlocked.Increment(ref generated);
                    if (++consecutive == 2) Interlocked.Increment(ref promoted);
                }
                host.FramePresented += Observe;
                elapsed.Restart();
                try { await Task.Delay(2100); }
                finally { host.FramePresented -= Observe; }
                double fps = shown / elapsed.Elapsed.TotalSeconds;
                checks[mode.ToString()] = new { target, actual = host.EffectiveFrameGenerationMultiplier, fps, generated, host.FrameGenerationStatus };
                if (FrameGenerationPolicy.IsSmooth(mode)) checks["stretchedPairs"] = promoted;
                File.WriteAllText(Path.Combine(folder, "extended.json"), JsonSerializer.Serialize(checks));
                Require(generated > 25 && fps > 45, $"Live {mode} did not interpolate motion.");
                if (FrameGenerationPolicy.IsSmooth(mode)) Require(promoted >= 2, "Smooth 2× missed stretched game frames.");
            }
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Off);
            await main.DiagnosticDisconnect();
        }
        finally { await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5)); }
        return checks;
    }

    static async Task<Dictionary<string, object>> RunGapRecoveryUi()
    {
        var source = new FrameGenerationTestSource(60, dropEvery: 8);
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => source, TimeSpan.FromSeconds(2)))
            { ShowActivated = false };
        var checks = new Dictionary<string, object>();
        main.Show();
        try
        {
            main.DiagnosticPrepareInput();
            await main.DiagnosticConnectFullscreen(fastestMonitor: true);
            var host = main.DiagnosticPreview!;
            double refresh = DisplayTiming.RefreshRate(host.Handle);
            checks["gapRecoveryRefreshHz"] = refresh;
            if (!SourceFramePacing.HasRefreshHeadroom(refresh, 166_666))
            {
                checks["gapRecovery"] = "not exercised: display refresh below requirement";
                return checks;
            }
            async Task<(double LongGapsPerSecond, double SourceFps, double PredictedFps)> Sample()
            {
                await Task.Delay(400);
                long previous = 0;
                int longGaps = 0, sources = 0, predictions = 0;
                var gate = new object();
                void Count(PresentedFrame frame)
                {
                    if (frame.Kind is not (PresentationKind.Source or PresentationKind.Predicted)) return;
                    lock (gate)
                    {
                        long now = Clock.Now;
                        if (previous != 0 && now - previous > 270_000) longGaps++;
                        previous = now;
                        if (frame.Kind == PresentationKind.Source) sources++;
                        else predictions++;
                    }
                }
                host.FramePresented += Count;
                var watch = Stopwatch.StartNew();
                try { await Task.Delay(3000); }
                finally { host.FramePresented -= Count; }
                double seconds = watch.Elapsed.TotalSeconds;
                lock (gate) return (longGaps / seconds, sources / seconds, predictions / seconds);
            }

            var baseline = await Sample();
            foreach (var retiredMode in new[] { FrameGenerationMode.Predictive60, FrameGenerationMode.Predictive120,
                FrameGenerationMode.Predictive180, FrameGenerationMode.RecoverGaps })
            {
                main.DiagnosticSelectFrameGeneration(retiredMode);
                string saved = main.DiagnosticSettingsJson;
                main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive2x);
                main.DiagnosticApplySettingsJson(saved);
                Require(host.FrameGeneration == FrameGenerationMode.Off, "A retired frame generation setting did not fall back to Off.");
            }
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.RecoverGaps);
            var recovered = await Sample();
            Require(baseline.PredictedFps == 0 && recovered.PredictedFps > 2 && recovered.PredictedFps < 10,
                "Gap recovery did not selectively fill missing frames.");
            Require(recovered.SourceFps > 48 && recovered.LongGapsPerSecond < baseline.LongGapsPerSecond * .85,
                $"Gap recovery did not reduce long gaps while preserving source delivery ({baseline.LongGapsPerSecond:F1} to {recovered.LongGapsPerSecond:F1}/s).");
            main.DiagnosticSetSteadyFullscreenPacing(true);
            var recoveredSteady = await Sample();
            Require(recoveredSteady.PredictedFps > 2 && recoveredSteady.PredictedFps < 10 && recoveredSteady.SourceFps > 48
                && recoveredSteady.LongGapsPerSecond < baseline.LongGapsPerSecond * .85,
                $"Steady cadence did not preserve gap recovery ({baseline.LongGapsPerSecond:F1} to {recoveredSteady.LongGapsPerSecond:F1} long gaps/s).");
            checks["gapRecovery"] = new
            {
                baselineLongGapsPerSecond = baseline.LongGapsPerSecond, recoveryLongGapsPerSecond = recovered.LongGapsPerSecond,
                baselineSourceFps = baseline.SourceFps, recoverySourceFps = recovered.SourceFps, predictedFps = recovered.PredictedFps,
                steadyLongGapsPerSecond = recoveredSteady.LongGapsPerSecond, steadySourceFps = recoveredSteady.SourceFps,
                steadyPredictedFps = recoveredSteady.PredictedFps
            };
            return checks;
        }
        finally { await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    static async Task<Dictionary<string,object>> RunMultiplierUi(string folder, int multiplier, int cycles)
    {
        var checks = new Dictionary<string,object>(); var source = new FrameGenerationTestSource(60 / multiplier);
        var main = new MainWindow(false,false,(_,_) => new CaptureStream(() => source,TimeSpan.FromSeconds(2))) { ShowActivated = false };
        var mode = (FrameGenerationMode)(multiplier-1); main.Show();
        async Task Wait(Func<bool> condition)
        { var clock = Stopwatch.StartNew(); while (!condition()) { if (clock.ElapsedMilliseconds>8000) throw new TimeoutException(multiplier+"x UI check timed out: "+main.DiagnosticPreview?.FrameGenerationStatus); await Task.Delay(10); } }
        try
        {
            main.DiagnosticApplySettingsJson(JsonSerializer.Serialize(new { Folder = folder, Resolution = 0, Bitrate = 1, Sharpness = .25, Upscaling = 1, Interpolation = 99 }));
            Require(main.DiagnosticFrameGeneration == FrameGenerationMode.Off,"Unknown saved mode did not default to Off.");
            main.DiagnosticSelectFrameGeneration(mode); string saved = main.DiagnosticSettingsJson;
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Off); main.DiagnosticApplySettingsJson(saved);
            Require(main.DiagnosticFrameGeneration == mode,"A higher-factor preference did not restore.");
            main.DiagnosticPrepareInput(); await main.DiagnosticConnectFullscreen();
            await Wait(()=>main.DiagnosticPreview?.FrameGenerationActive==true);
            var host = main.DiagnosticPreview!; long shown = 0, generated = 0;
            void Count(PresentedFrame frame) { Interlocked.Increment(ref shown); if (frame.Kind==PresentationKind.Interpolated) Interlocked.Increment(ref generated); }
            await Task.Delay(500); host.FramePresented += Count;
            try
            {
                long input = source.Frames; var clock = Stopwatch.StartNew(); await Task.Delay(3000); double seconds = clock.Elapsed.TotalSeconds;
                double outputFps = Interlocked.Read(ref shown)/seconds; double inputFps = (source.Frames-input)/seconds;
                checks[$"live{multiplier}xInputFps"] = inputFps; checks[$"live{multiplier}xOutputFps"] = outputFps; checks[$"live{multiplier}xGeneratedFrames"] = Interlocked.Read(ref generated);
                Require(outputFps>50 && outputFps/inputFps>multiplier*.85,"The higher-factor preview did not multiply its presentation rate.");
                Require(Interlocked.Read(ref generated)>30*(multiplier-1),"The higher-factor preview only repeated real frames.");
                Require(host.FrameGenerationStatus.StartsWith(multiplier+"×"),"The active factor was not displayed.");
            }
            finally { host.FramePresented -= Count; }
            for (int cycle=0; cycle<cycles; cycle++)
            {
                await main.DiagnosticWindowed(); await Wait(()=>main.DiagnosticPreview?.FrameGenerationActive==true); await Task.Delay(100);
                await main.DiagnosticFullscreen(); await Wait(()=>main.DiagnosticPreview?.FrameGenerationActive==true); await Task.Delay(100);
                main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Off); await Wait(()=>main.DiagnosticPreview?.FrameGenerationActive==false);
                main.DiagnosticSelectFrameGeneration(mode); await Wait(()=>main.DiagnosticPreview?.FrameGenerationActive==true);
            }
            host = main.DiagnosticPreview!;
            if (multiplier==3)
            {
                // Conservative synthetic refresh cap exercises rejection on any physical screen.
                host.DiagnosticRefreshRate = 60; main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive4x);
                await Wait(()=>!host.FrameGenerationActive && host.FrameGenerationStatus.StartsWith("Needs 80 Hz"));
                host.DiagnosticRefreshRate = 0; main.DiagnosticSelectFrameGeneration(mode); await Wait(()=>host.FrameGenerationActive);
                checks["higherFactorRefreshFallback"] = "pass";
            }
            await main.DiagnosticRecord(folder); var recording = main.DiagnosticRecorder ?? throw new InvalidOperationException("Higher-factor recording did not start.");
            await Task.Delay(1100); await main.DiagnosticRecord(folder);
            Require(recording.VideoSamplesWritten>=60/multiplier-4 && recording.VideoSamplesWritten<=60/multiplier+7,"A higher multiplier changed the recording's source rate.");
            checks[$"sourceRateRecording{multiplier}x"] = recording.VideoSamplesWritten;
            // Change factors while frames are arriving, then stop with fractional deadlines pending.
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Adaptive2x); await Wait(()=>host.FrameGenerationActive && host.FrameGenerationStatus.StartsWith("2×"));
            main.DiagnosticSelectFrameGeneration(mode); await Wait(()=>host.FrameGenerationActive && host.FrameGenerationStatus.StartsWith(multiplier+"×"));
            main.DiagnosticStaleFailure(main.DiagnosticSession); await Wait(()=>!main.DiagnosticConnected && !main.DiagnosticBusy); await main.DiagnosticDisconnect();
            checks[$"settingsSwitchFullscreenDisconnect{multiplier}x"] = "pass"; checks[$"fullscreenRoundTrips{multiplier}x"] = cycles;
        }
        finally { await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5)); }
        return checks;
    }
    internal static async Task<Dictionary<string,object>> RunHighRateUi(string folder, bool test1440p = false)
    {
        int width = test1440p ? 1920 : 640, height = test1440p ? 1080 : 360;
        var checks = new Dictionary<string,object>();
        var source = new FrameGenerationTestSource(60, width: width, height: height);
        var main=new MainWindow(false,false,(_,_)=>new CaptureStream(()=>source,TimeSpan.FromSeconds(2))){ShowActivated=false};main.Show();
        async Task Wait(Func<bool> condition){var t=Stopwatch.StartNew();while(!condition()){if(t.ElapsedMilliseconds>10000)throw new TimeoutException("High-rate check: "+main.DiagnosticPreview?.FrameGenerationStatus);await Task.Delay(10);}}
        try
        {
            main.DiagnosticApplySettingsJson(JsonSerializer.Serialize(new{Folder=folder,Resolution=0,Bitrate=1,Sharpness=.25,Upscaling=1,Interpolation=1}));
            main.DiagnosticPrepareInput();
            if (test1440p)
            {
                var display = System.Windows.Forms.Screen.AllScreens
                    .Where(screen => screen.Bounds.Width == 2560 && screen.Bounds.Height == 1440)
                    .OrderByDescending(screen => DisplayTiming.RefreshRateForDevice(screen.DeviceName))
                    .FirstOrDefault() ?? throw new InvalidOperationException("No 2560×1440 display is connected.");
                await main.DiagnosticConnect();
                await Wait(() => main.DiagnosticHasFrame);
                await main.DiagnosticFullscreenOnDisplay(display.Bounds);
                checks["captureResolution"] = "1920×1080";
                checks["displayResolution"] = "2560×1440";
            }
            else await main.DiagnosticConnectFullscreen(fastestMonitor: true);
            await Wait(()=>main.DiagnosticPreview?.FrameGenerationActive==true);await Task.Delay(350);
            var host=main.DiagnosticPreview!;double refresh=DisplayTiming.RefreshRate(host.Handle);checks["highRateScreenRefreshHz"]=refresh;
            for(int multiplier=2;multiplier<=4;multiplier++)
            {
                if(!FrameGenerationPolicy.CanGenerate(166667,refresh,width,height,multiplier)){checks[$"highRate60x{multiplier}"]="not exercised: display refresh below target";continue;}
                main.DiagnosticSelectFrameGeneration((FrameGenerationMode)(multiplier - 1));
                await Wait(() => host.FrameGenerationActive);
                var samples = new List<(long Time, double Cost, int Factor, PresentationKind Kind)>(1100);
                long started = Clock.Now;
                void Count(PresentedFrame frame)
                {
                    lock (samples)
                        samples.Add((Clock.Now, host.LastSubmissionMs, host.EffectiveFrameGenerationMultiplier, frame.Kind));
                }
                var displayed = new List<(long Time, uint Present, uint Refresh)>(1100);
                void Displayed(uint present, uint vsync)
                {
                    lock (samples)
                        if (displayed.Count == 0 || displayed[^1].Present != present)
                            displayed.Add((Clock.Now, present, vsync));
                }
                long from, until, input, received;
                host.DiagnosticDisplayFrame += Displayed;
                host.FramePresented += Count;
                try
                {
                    await Task.Delay(multiplier == 4 ? 1600 : 700);
                    from = Clock.Now;
                    input = source.Frames;
                    await Task.Delay(2500);
                    until = Clock.Now;
                    received = source.Frames - input;
                }
                finally
                {
                    host.FramePresented -= Count;
                    host.DiagnosticDisplayFrame -= Displayed;
                }
                int effective = host.EffectiveFrameGenerationMultiplier;
                (long Time, double Cost, int Factor, PresentationKind Kind)[] all;
                (long Time, uint Present, uint Refresh)[] visible;
                lock (samples)
                {
                    all = samples.ToArray();
                    visible = displayed.Where(s => s.Time >= from && s.Time < until).ToArray();
                }
                var measured = all.Where(s => s.Time >= from && s.Time < until).ToArray();
                double seconds = (until - from) / 10_000_000.0;
                double output = measured.Length / seconds;
                double synthetic = measured.Count(s => s.Kind == PresentationKind.Interpolated) / seconds;
                var costs = measured.Select(s => s.Cost).Order().ToArray();
                var gaps = measured.Zip(measured.Skip(1), (a, b) => (b.Time - a.Time) / 10000.0).Order().ToArray();
                var changes = all.Where((s, i) => i == 0 || all[i - 1].Factor != s.Factor)
                    .Select(s => new { atMs = (s.Time - started) / 10000.0, s.Factor }).ToArray();
                static double Percentile(double[] sorted, double p) =>
                    sorted.Length == 0 ? 0 : sorted[(int)((sorted.Length - 1) * p)];
                checks[$"highRate60x{multiplier}"] = new
                {
                    effectiveMultiplier = effective,
                    measurementStartMs = (from - started) / 10000.0, changes,
                    observedPresents = visible.Length,
                    observedRefreshGaps = visible.Zip(visible.Skip(1), (a, b) => unchecked(b.Refresh - a.Refresh))
                        .GroupBy(step => step).ToDictionary(group => group.Key, group => group.Count()),
                    framesByFactor = measured.GroupBy(s => s.Factor).ToDictionary(group => group.Key, group => group.Count()),
                    presentationGapP95Ms = Percentile(gaps, .95), presentationGapP99Ms = Percentile(gaps, .99),
                    maxGapMs = Percentile(gaps, 1), drawSubmissionP95Ms = Percentile(costs, .95),
                    captureFps = received / seconds, outputFps = output, generatedFps = synthetic,
                    repeats = measured.Count(s => s.Kind == PresentationKind.Repeated),
                    status = host.FrameGenerationStatus
                };
                File.WriteAllText(Path.Combine(folder,"high-rate-stage.json"),JsonSerializer.Serialize(checks,new JsonSerializerOptions{WriteIndented=true}));
                int expectedFallback = FrameGenerationPolicy.HighRateFallbackMultiplier(166_667, refresh, host.SmoothSourcePacing);
                Require(effective == multiplier || (multiplier == 4 && effective == expectedFallback && host.FrameGenerationStatus.Contains("4× limited by presentation", StringComparison.Ordinal)),
                    "The high-refresh pacing fallback did not report the active multiplier.");
                Require(output>60*effective*.85,"60 FPS input did not reach the active high-rate target: "+output);
                Require(synthetic>60*(effective-1)*.55,"High-rate output mainly repeated captured frames: "+synthetic);
            }
            await main.DiagnosticDisconnect();checks["highRateDisconnect"]="pass";
        }
        finally{await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5));}
        return checks;
    }
    static void CheckPrediction(Dictionary<string, object> checks)
    {
        const long period = 333_333;
        foreach (var (mode, target) in new[] { (FrameGenerationMode.Predictive60, 60), (FrameGenerationMode.Predictive120, 120), (FrameGenerationMode.Predictive180, 180) })
        {
            Require(FrameGenerationPolicy.PredictiveTarget(mode) == target && FrameGenerationPolicy.Multiplier(mode) == 1,
                "Predictive modes must retain their saved targets and use a separate cadence.");
            Require(Math.Abs(FrameGenerationPolicy.PredictionInterval(target, 240, period) * target - 10_000_000) <= target / 2,
                "Prediction did not schedule the requested target.");
        }
        Require(FrameGenerationPolicy.PredictionInterval(180, 120, period) == 83_333
            && FrameGenerationPolicy.PredictionInterval(120, 60, 166_667) == 0,
            "Prediction exceeded the monitor refresh rate or invented slots at native cadence.");

        using var renderer = new D3DPreview(0, 640, 360);
        using var first = Pattern(0);
        using var second = Pattern(16);
        using var expected = Pattern(24);
        first.Time = Clock.Now;
        second.Time = first.Time + period;
        Require(renderer.CachePredictionSource(first, period, false) && !renderer.BeginPrediction(),
            "Prediction used motion before it had two captures.");
        Require(renderer.CachePredictionSource(second, period, false), "The newest capture could not be cached.");
        renderer.RenderCachedFrame(0, PreviewUpscaler.Standard);
        Require(second.Bytes.AsSpan(0, second.Length).SequenceEqual(renderer.Readback()),
            "Prediction changed the newest real image.");

        Require(renderer.BeginPrediction() && MotionReady(renderer), "The motion fixture could not be predicted.");
        var frame = renderer.RenderPrediction(period / 2, period / 2, 0, PreviewUpscaler.Standard);
        var image = renderer.Readback();
        double predictionError = Error(image, expected.Bytes), sourceError = Error(second.Bytes, expected.Bytes);
        Require(frame.Kind == PresentationKind.Predicted && frame.Time == second.Time + period / 2 && predictionError < sourceError * .8,
            $"Prediction did not approach the known future image ({predictionError:F2} vs {sourceError:F2}).");
        for (int y = 30; y < 68; y++)
            Require(image.AsSpan((y * 640 + 40) * 4, 160 * 4).SequenceEqual(second.Bytes.AsSpan((y * 640 + 40) * 4, 160 * 4)),
                "Prediction moved static HUD pixels.");

        using var cut = new Packet(640 * 360 * 4, width: 640, height: 360) { Time = second.Time + period, Duration = period };
        cut.Bytes.AsSpan(0, cut.Length).Fill(255);
        Require(renderer.CachePredictionSource(cut, period, false) && renderer.BeginPrediction() && !MotionReady(renderer),
            "Prediction accepted an abrupt scene cut.");
        Require(renderer.BeginPrediction(searchFastMotion: true) && !MotionReady(renderer),
            "Gap recovery accepted an abrupt scene cut during the wider search.");
        checks["predictivePreview"] = new { predictionError, sourceError, staticHud = "pass", sceneCut = "pass" };
        checks["fastTurnPrediction"] = CheckFastTurnPrediction(renderer);
    }

    static bool MotionReady(D3DPreview renderer)
    {
        var wait = Stopwatch.StartNew();
        bool? ready;
        while ((ready = renderer.PredictionReady(out _)) == null && wait.ElapsedMilliseconds < 2000)
            Thread.Sleep(1);
        Require(ready != null, "Prediction analysis did not complete.");
        return ready == true;
    }

    static object CheckFastTurnPrediction(D3DPreview renderer)
    {
        var results = new List<object>();
        foreach (int shift in new[] { 24, -28, 32 })
        {
            renderer.ResetInterpolation();
            const long period = 166_667;
            using var first = Pattern(0);
            using var newest = Pattern(shift);
            using var expected = Pattern(shift + (int)Math.Round(shift * .95));
            first.Time = Clock.Now;
            newest.Time = first.Time + period;
            Require(renderer.CachePredictionSource(first, period, false)
                && renderer.CachePredictionSource(newest, period, false), "The fast-turn fixture did not cache.");
            Require(renderer.BeginPrediction(), "The baseline fast-turn motion analysis did not start.");
            double originalError = Error(newest.Bytes, expected.Bytes);
            if (MotionReady(renderer))
            {
                renderer.RenderPrediction(period, period, 0, PreviewUpscaler.Standard);
                originalError = Error(renderer.Readback(), expected.Bytes);
            }
            Require(renderer.BeginPrediction(searchFastMotion: true) && MotionReady(renderer),
                $"Gap recovery rejected a fast turn of {shift} pixels.");
            renderer.RenderPrediction(period, period, 0, PreviewUpscaler.Standard);
            var pixels = renderer.Readback();
            double improvedError = Error(pixels, expected.Bytes);
            Require(improvedError < originalError * .8,
                $"The wide search did not improve the known fast turn ({improvedError:F2} vs {originalError:F2}).");
            for (int y = 30; y < 68; y++)
            {
                int offset = (y * 640 + 40) * 4;
                Require(pixels.AsSpan(offset, 160 * 4).SequenceEqual(newest.Bytes.AsSpan(offset, 160 * 4)),
                    "The fast-turn prediction moved HUD pixels.");
            }
            results.Add(new { shift, originalError, improvedError });
        }
        return results;
    }

    static double Error(byte[] image, byte[] expected, int width = 640, int height = 360)
    {
        long sum = 0, count = 0;
        for (int y = 80; y < height - 32; y++) for (int x = 40; x < width - 40; x++)
        for (int channel = 0; channel < 3; channel++) { sum += Math.Abs(image[(y * width + x) * 4 + channel] - expected[(y * width + x) * 4 + channel]); count++; }
        return sum / (double)count;
    }
    static void CheckFrameWarp(string folder)
    {
        using var apartment = new Apartment();
        const long period = 166_667;
        Require(FrameWarpTiming.Interval(period, 60) == 0 && FrameWarpTiming.Interval(period, 180) == 55_556 &&
            FrameWarpTiming.Interval(166_833, 239.76) == 41_708 && FrameWarpTiming.Interval(period, 500) == 41_667,
            "Warp target did not respect the display and source clocks.");
        Require(FrameWarpTiming.ValidPair(0, 160_000, period) && FrameWarpTiming.ValidPair(0, 333_666, 333_666)
            && !FrameWarpTiming.ValidPair(0, 220_000, period) && !FrameWarpTiming.ValidPair(1, 0, period)
            && !FrameWarpTiming.ValidPair(long.MinValue, long.MaxValue, period)
            && !FrameWarpTiming.ValidPair(0, 1, long.MaxValue), "Invalid motion history timing.");
        foreach (double hz in new[] { 120, 144, 180, 239.76, 240 })
        {
            long interval = FrameWarpTiming.Interval(period, hz);
            long due = 6 * interval;
            long submission = FrameWarpTiming.Submission(due, due - interval, interval, period);
            Require(submission < due && submission >= due - interval / 4 && submission >= due - 15_000 &&
                submission == FrameWarpTiming.Submission(due, due - interval, interval, 166_833) &&
                FrameWarpTiming.Submission(due, due - interval / 2, interval, period) == due &&
                FrameWarpTiming.Submission(due, due - interval, interval, interval) == due,
                $"Standalone prediction occupied a source slot at {hz} Hz.");
            GeneratedDisplayTiming timing = default;
            Require(timing.Release(due, interval, hz, due - interval) == due, "Warp used an unverified display clock.");
            for (uint tick = 1; tick <= 5; tick++) timing.Observe(tick, tick * interval, hz);
            long release = timing.Release(due, interval, hz, due - interval);
            Require(release >= due - 9_000 && release < due &&
                timing.Release(due, interval, hz, due - interval / 2) == due &&
                timing.Release(20 * interval, interval, hz, due) == 20 * interval,
                $"Standalone warp crowded the previous slot or used stale sync at {hz} Hz.");
        }
        using var renderer = new D3DPreview(0, 640, 360);
        long time = 0;
        bool Feed(int shift, int vertical = 0, bool cut = false)
        {
            using var frame = Pattern(shift);
            frame.Duration = period;
            frame.Time = time += period;
            if (vertical > 0) Array.Copy(frame.Bytes, 0, frame.Bytes, 640 * vertical * 4, 640 * (360 - vertical) * 4);
            if (cut) Array.Fill(frame.Bytes, (byte)245, 0, frame.Length);
            Require(renderer.CachePredictionSource(frame, period, false, warp: true), renderer.FrameGenerationFailure ?? "Warp cache failure.");
            renderer.RenderCachedFrame(0, PreviewUpscaler.Standard, retainForWarp: true);
            if (!renderer.BeginFrameWarp(frame)) return false;
            renderer.Readback(); // Drain the analysis queue in the pixel test only.
            return renderer.FrameWarpReady() == true;
        }
        Require(!Feed(0) && !Feed(12) && Feed(24), "Warp did not require two matching motion estimates.");
        var source = renderer.Readback();
        using var truth = Pattern(30);
        var shown = renderer.RenderFrameWarp(period / 2, period / 2, FrameRepair.AutoHud);
        Require(shown.Kind == PresentationKind.Predicted && shown.Time == time + period / 2, "Wrong warp time.");
        var image = renderer.Readback();
        double held = Error(source, truth.Bytes), warped = Error(image, truth.Bytes);
        Require(warped < held * .25, $"Pan warp error {warped:F2} vs hold {held:F2}.");
        for (int y = 30; y < 68; y++)
        for (int x = 40; x < 200; x++)
            Require(image[(y * 640 + x) * 4] == source[(y * 640 + x) * 4], "Static HUD moved.");
        renderer.RenderFrameWarp(period * 2, period / 2, FrameRepair.HudCenter);
        var protectedImage = renderer.Readback();
        int center = (180 * 640 + 300) * 4;
        Require(protectedImage.AsSpan(center, 160).SequenceEqual(source.AsSpan(center, 160)), "Protected HUD moved.");
        int edge = (180 * 640 + 359) * 4;
        Require(protectedImage.AsSpan(edge, 32).SequenceEqual(source.AsSpan(edge, 32)), "Protected HUD leaked beyond its edge.");
        renderer.RedrawFullscreenMotion();
        Require(renderer.Readback().AsSpan().SequenceEqual(source), "Prediction contaminated the prepared source.");
        Require(!Feed(12) && !Feed(12) && !Feed(0, cut: true), "Extrapolated a reversal, still or cut.");
        renderer.ResetInterpolation();
        Require(!Feed(0) && !Feed(4, 2) && Feed(8, 4), "No bidirectional motion on diagonal movement.");
        using var diagonal = Pattern(10);
        Array.Copy(diagonal.Bytes, 0, diagonal.Bytes, 640 * 5 * 4, 640 * 355 * 4);
        double diagonalHeld = Error(renderer.Readback(), diagonal.Bytes);
        renderer.RenderFrameWarp(period / 2, period / 2, FrameRepair.None);
        double diagonalError = Error(renderer.Readback(), diagonal.Bytes);
        Require(diagonalError < diagonalHeld * .15, $"Diagonal warp error {diagonalError:F2} vs hold {diagonalHeld:F2}.");
        time += period / 3;
        Require(!Feed(12, 6) && !Feed(16, 8) && Feed(20, 10), "Warp history survived an irregular interval or failed to recover.");
        time += period * 2;
        Require(!Feed(24, 12), "Warp history crossed a missing frame.");
        var combined = CheckCombinedWarp(renderer, period);
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new
            { result = "PASS", held, warped, diagonalHeld, diagonalError, combined }));
    }

    static object CheckCombinedWarp(D3DPreview renderer, long period)
    {
        renderer.ResetInterpolation();
        long time = 0;
        void Pair(int shift, int factor = 3)
        {
            using var input = Pattern(shift);
            input.Duration = period;
            input.Time = time += period;
            Require(renderer.PrepareInterpolation(input, cappedGame: true, checkPan: true, warpMultiplier: factor),
                renderer.FrameGenerationFailure ?? "Combined warp preparation failed.");
        }
        Pair(0);
        Pair(12);
        Require(!renderer.PairWarpActive, "Combined warp used a single motion estimate.");
        Pair(24);
        if (!renderer.HardwareOpticalFlowActive) return new { verifiedPan = "requires hardware flow" };
        Require(renderer.PairWarpActive, "Combined warp missed a steady pan.");
        var errors = new List<double>();
        for (int step = 1; step <= 3; step++)
        {
            if (step < 3)
            {
                var shown = renderer.RenderIntermediate(step, 3, 0, PreviewUpscaler.Standard);
                Require(shown.Warped && !shown.FromVfg && shown.Kind == PresentationKind.Interpolated &&
                    shown.Time == time - period + period * step / 3, "Warp changed the phase schedule.");
            }
            else renderer.RenderCachedFrame(0, PreviewUpscaler.Standard, pairEndpoint: true);
            // 12 pixels per source, four per display slot. An exact translation
            // advances every phase by half a slot, including the real endpoint.
            using var expected = Pattern(12 + step * 4 + 2);
            var actual = renderer.Readback();
            errors.Add(Error(actual, expected.Bytes));
            Require(errors[^1] < .4, $"Incorrect phase {step} warp, error {errors[^1]:F3}.");
            for (int y = 30; y < 68; y++)
                Require(actual.AsSpan((y * 640 + 40) * 4, 160 * 4).SequenceEqual(
                    expected.Bytes.AsSpan((y * 640 + 40) * 4, 160 * 4)), "Combined warp moved HUD pixels.");
        }
        Pair(12);
        Require(!renderer.PairWarpActive, "Combined warp extrapolated a reversal.");
        Pair(0, 0);
        Require(!renderer.PairWarpActive, "Combined warp survived disable.");
        Pair(-12);
        Require(!renderer.PairWarpActive, "Re-enabled warp reused stale history.");
        renderer.ResetInterpolation();
        for (int i = 0; i <= 4; i++)
        {
            using var frame = Pattern(12 * (i / 2));
            frame.Duration = period;
            frame.Time = time += period;
            Require(renderer.PrepareInterpolation(frame, period * 2, cappedGame: true, checkPan: true, warpMultiplier: 2)
                && renderer.FrameWasDuplicate == (i % 2 == 1) && renderer.PairWarpActive == (i == 4),
                $"30-in-60 motion history failed at input {i}.");
        }
        return new { phaseErrors = errors, halfRate = true };
    }

    static void CheckPanPixels(string folder)
    {
        using var apartment = new Apartment();
        const int w = 1280, h = 720;
        using var renderer = new D3DPreview(0, w, h) { DisableFrameBudgetForDiagnostics = true };
        using var first = Pattern(0, w, h);
        using var last = Pattern(18, w, h);
        first.Duration = last.Duration = last.Time = 166667;
        Require(CameraPan.Detect(first, first) == default, "Static image detected as a pan.");
        Require(CameraPan.Detect(last, first) == new CameraPan(-18, 0), "Reverse pan mismatch.");
        Require(renderer.PrepareInterpolation(first, cappedGame: true, checkPan: true) &&
            renderer.PrepareInterpolation(last, cappedGame: true, checkPan: true) &&
            renderer.VerifiedPan == new CameraPan(18, 0), "Translation not detected.");
        var errors = new List<double>();
        for (int step = 1; step <= 2; step++)
        {
            var result = renderer.RenderIntermediate(step, 3, 0, PreviewUpscaler.Standard);
            Require(result.Kind == PresentationKind.Interpolated && result.Time == last.Time * step / 3,
                "Missing or mistimed intermediate.");
            using var expected = Pattern(6 * step, w, h);
            var actual = renderer.Readback();
            long error = 0;
            for (int y = 90; y < h; y++)
            for (int x = 20; x < w - 20; x++)
            for (int c = 0; c < 3; c++)
            {
                int i = (y * w + x) * 4 + c;
                error += Math.Abs(actual[i] - expected.Bytes[i]);
            }
            errors.Add(error / (3.0 * (w - 40) * (h - 90)));
            Require(errors[^1] < .25, "Warp failed to follow known pan.");
        }
        using var a = new Packet(w * h * 3 / 2, false, w, h, PixelLayout.Nv12);
        using var b = new Packet(a.Length, false, w, h, PixelLayout.Nv12);
        var random = new Random(815);
        a.Bytes.AsSpan(w * h, w * h / 2).Fill(128);
        b.Bytes.AsSpan(w * h, w * h / 2).Fill(128);
        random.NextBytes(a.Bytes.AsSpan(0, w * h));
        random.NextBytes(b.Bytes.AsSpan(0, w * h));
        Require(CameraPan.Detect(a, b) == default, "Scene cut detected as translation.");
        a.Bytes.AsSpan(w * 21, w * (h - 21)).CopyTo(b.Bytes);
        Require(CameraPan.Detect(a, b) == new CameraPan(0, -21), "Vertical pan mismatch.");
        b.Bytes.AsSpan(w * h, w * h / 2).Fill(224);
        Require(CameraPan.Detect(a, b) == default, "Luma-only match accepted a color cut.");
        b.Bytes.AsSpan(w * h, w * h / 2).Fill(128);
        for (int i = 0; i < w * h; i++)
        {
            a.Bytes[i] = (byte)(i % 16 * 15);
            b.Bytes[i] = (byte)((i + 8) % 16 * 15);
        }
        Require(CameraPan.Detect(a, b) == default, "Ambiguous repeating pattern accepted.");
        CheckRestoredAreas(renderer, first);
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new
            { result = "PASS", errors, vertical = true, reverse = true, protectedAreas = true }));
    }

    static void CheckRestoredAreas(D3DPreview renderer, Packet frame)
    {
        renderer.ResetInterpolation();
        renderer.Draw(frame, 0);
        var raw = renderer.Readback();
        foreach (bool ai in new[] { false, true })
        {
            renderer.AiVideo = ai ? new(true, 1080, 2) : AiVideoSettings.Off;
            renderer.RestoreAreas = FrameRepair.None;
            renderer.Draw(frame, .75);
            if (ai) Require(renderer.AiVideoActive, "RTX Video did not activate.");
            var processed = renderer.Readback();
            renderer.RestoreAreas = (FrameRepair)(5 << 13);
            renderer.Draw(frame, .75);
            var restored = renderer.Readback();
            foreach (var (x, y) in new[] { (610, 361), (1100, 101), (330, 361) })
            {
                int offset = (y * frame.Width + x) * 4;
                var reference = x == 330 ? processed : raw;
                Require(restored.AsSpan(offset, 200).SequenceEqual(reference.AsSpan(offset, 200)),
                    $"Incorrect area restoration at {x},{y}.");
                if (ai) Require(!processed.AsSpan(offset, 200).SequenceEqual(raw.AsSpan(offset, 200)),
                    "RTX comparison had no contrast.");
            }
        }
    }

    internal static Packet Pattern(int shift, int width = 640, int height = 360)
    {
        var packet = new Packet(width * height * 4, false, width, height) { Duration = 333333 }; var bytes = packet.Bytes;
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int sx = (x - shift % width + width) % width;
            uint hash = unchecked((uint)((sx / 8) * 73856093 ^ (y / 8) * 19349663)); hash ^= hash >> 13; hash *= 1274126177; hash ^= hash >> 16;
            int offset = (y * width + x) * 4; bytes[offset] = (byte)(32 + (hash & 127)); bytes[offset + 1] = (byte)(32 + ((hash >> 8) & 127)); bytes[offset + 2] = (byte)(32 + ((hash >> 16) & 127)); bytes[offset + 3] = 255;
            if (x >= 40 && x < 200 && y >= 30 && y < 68)
            {
                byte hud = (byte)((x % 12 < 3 && y > 36 && y < 60) ? 240 : 16); bytes[offset] = bytes[offset + 1] = bytes[offset + 2] = hud;
            }
        }
        return packet;
    }
}
