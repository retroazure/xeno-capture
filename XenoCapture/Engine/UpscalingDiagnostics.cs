using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace XenoCapture.Engine;
internal static class UpscalingDiagnostics
{
    static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    public static async Task Run(string folder)
    {
        Directory.CreateDirectory(folder);
        if (Environment.GetCommandLineArgs().Contains("--hud-text-only"))
        {
            var data = await Task.Run(CheckHudText);
            await File.WriteAllTextAsync(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(data));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--nv12-detail"))
        {
            var detail = await Task.Run(() =>
            {
                using var apartment = new Apartment();
                return new { color = CheckNv12Detail(folder), coverage = CheckFullscreenPixelCoverage(), result = "PASS" };
            });
            await File.WriteAllTextAsync(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(detail));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--smart-tests"))
        {
            await Task.Run(() => CheckSmartPreview(folder));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--double-sr"))
        {
            await Task.Run(() => CheckDoubleSr(folder));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--dlss-timing"))
        {
            await Task.Run(() => CheckDlssTiming(folder));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--sizes-only"))
        {
            await Task.Run(() => CheckEffectSizes(folder));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--effects-only"))
        {
            await Task.Run(() => CheckEffects(folder));
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--temporal-only"))
        {
            var data = await Task.Run(CheckTemporalStability);
            await File.WriteAllTextAsync(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(data));
            return;
        }
        var checks = await Task.Run(() => RunGpu(folder));
        foreach (var check in await RunUi(folder)) checks[check.Key] = check.Value;
        checks["result"] = "PASS";
        await File.WriteAllTextAsync(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
    }
    internal static Dictionary<string, object> RunGpu(string folder)
    {
        Directory.CreateDirectory(folder); using var apartment = new Apartment();
        var checks = new Dictionary<string, object>();
        void Mark(string text) => File.WriteAllText(Path.Combine(folder, "stage.txt"), text);
        using var scene = Scene();
        using (var probe = new D3DPreview(0, 64, 64))
        {
            void Reject(int bytes, int width, int height, PixelLayout layout)
            {
                using var invalid = new Packet(bytes, false, width, height, layout);
                try { probe.Draw(invalid, 0); }
                catch (ArgumentException) { return; }
                throw new InvalidOperationException("GPU accepted an invalid video buffer.");
            }
            Reject(63, 4, 4, PixelLayout.Bgr32);
            Reject(23, 4, 4, PixelLayout.Nv12);
            Reject(24, 3, 4, PixelLayout.Nv12);
            Reject(31, 4, 4, PixelLayout.Yuy2);
            Reject(32, 3, 4, PixelLayout.Yuy2);
            Reject(64, 4, 4, (PixelLayout)255);
            using var valid = new Packet(24, false, 4, 4, PixelLayout.Nv12);
            valid.Bytes.AsSpan(0, valid.Length).Fill(128);
            probe.Draw(valid, 0);
            checks["invalidFrameRejection"] = "pass";
        }
        Mark("DLSS evaluation, temporal inputs, DLAA and fallback");
        checks["dlss"] = CheckDlss(folder);
        foreach (int height in new[] { 1440, 2160 })
        {
            Mark("1080p to " + height); int width = height * 16 / 9;
            using var renderer = new D3DPreview(0, width, height);
            renderer.Draw(scene, .25); byte[] standard = renderer.Readback();
            renderer.Draw(scene, .25, PreviewUpscaler.Enhanced); byte[] enhanced = renderer.Readback();
            Require(renderer.UsedEnhancedUpscaling, renderer.UpscalingFallbackReason ?? "Enhanced upscaling did not activate.");
            Require(renderer.UpscalingPasses == 1, "1080p to 1440p/4K should use one NIS stage.");
            Require(!standard.AsSpan().SequenceEqual(enhanced), "The enhanced filter did not change detailed pixels.");
            SavePng(Path.Combine(folder, $"standard-{height}.png"), standard, width, height);
            SavePng(Path.Combine(folder, $"enhanced-{height}.png"), enhanced, width, height);
            renderer.Draw(scene, .25); Require(standard.AsSpan().SequenceEqual(renderer.Readback()), "Turning enhanced upscaling off changed Standard preview pixels.");
            for (int i = 0; i < 8; i++) renderer.Draw(scene, .25, PreviewUpscaler.Enhanced); Require(enhanced.AsSpan().SequenceEqual(renderer.Readback()), "Repeated identical input produced unstable enhanced pixels.");
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 120; i++) renderer.Draw(scene, .25, PreviewUpscaler.Enhanced);
            byte[] steady = renderer.Readback(); Require(enhanced.AsSpan().SequenceEqual(steady), "Enhanced pixels changed during the rendering batch."); checks[$"rgb1080To{height}GpuBatchMeanMs"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds / 120;
            checks[$"enhanced{height}Sha256"] = Convert.ToHexString(SHA256.HashData(enhanced));
            if (height == 2160)
            {
                SaveCrop(Path.Combine(folder, "standard-detail.png"), standard, width, 120, 120, 1320, 420);
                SaveCrop(Path.Combine(folder, "enhanced-detail.png"), enhanced, width, 120, 120, 1320, 420);
                renderer.Draw(scene, 0, PreviewUpscaler.Enhanced); byte[] soft = renderer.Readback();
                renderer.Draw(scene, 1, PreviewUpscaler.Enhanced); Require(!soft.AsSpan().SequenceEqual(renderer.Readback()), "NIS sharpening did not respond to its slider.");
            }
        }
        Mark("repeated 1080p captures with Normal upscaling");
        checks["normal4kRepeatedCapture"] = CheckRepeatedCapture(scene);
        Mark("fullscreen edge smoothing");
        using (var edge = new Packet(64 * 64 * 4, false, 64, 64))
        {
            for (int y = 0; y < 64; y++)
                for (int x = 0; x < 64; x++)
                {
                    int i = (y * 64 + x) * 4;
                    byte value = x + .5 > 14.2 + .47 * (y + .5) ? (byte)255 : (byte)0;
                    edge.Bytes[i] = edge.Bytes[i + 1] = edge.Bytes[i + 2] = value;
                    edge.Bytes[i + 3] = 255;
                }

            foreach (int size in new[] { 64, 128 })
            {
                using var renderer = new D3DPreview(0, size, size);
                renderer.Draw(edge, 0);
                byte[] standard = renderer.Readback();
                renderer.EdgeSmoothing = true;
                renderer.Draw(edge, 0);
                byte[] smoothed = renderer.Readback();
                double standardError = EdgeError(standard, size), smoothedError = EdgeError(smoothed, size);
                Require(smoothedError < standardError * .95, "Fullscreen smoothing did not improve the diagonal against a supersampled reference.");
                int black = (size / 2 * size + 2) * 4, white = (size / 2 * size + size - 3) * 4;
                Require(smoothed[black] == 0 && smoothed[white] == 255, "Fullscreen smoothing changed a flat region.");
                checks[$"edgeSmoothing{size}ErrorRatio"] = smoothedError / standardError;
                if (size > edge.Width)
                {
                    renderer.RetainFullscreenOutput = true;
                    renderer.EdgeSmoothing = false;
                    renderer.Draw(edge, 0);
                    double fullscreenError = EdgeError(renderer.Readback(), size);
                    renderer.EdgeSmoothing = true;
                    renderer.Draw(edge, 0);
                    double fullscreenSmoothedError = EdgeError(renderer.Readback(), size);
                    Require(fullscreenSmoothedError < fullscreenError,
                        "Edge smoothing no longer reduces jagged diagonals with the fullscreen sampling weights.");
                    checks["fullscreenDiagonalErrorRatio"] = fullscreenSmoothedError / fullscreenError;
                    renderer.RetainFullscreenOutput = false;
                }
                if (size > edge.Width)
                {
                    renderer.Draw(edge, 0, PreviewUpscaler.Enhanced);
                    byte[] enhancedSmoothed = renderer.Readback();
                    renderer.EdgeSmoothing = false;
                    renderer.Draw(edge, 0, PreviewUpscaler.Enhanced);
                    byte[] enhanced = renderer.Readback();
                    Require(renderer.UsedEnhancedUpscaling && !enhancedSmoothed.AsSpan().SequenceEqual(enhanced),
                        "Fullscreen smoothing did not apply to the NIS output.");
                    Require(enhancedSmoothed[black] == enhanced[black] && enhancedSmoothed[white] == enhanced[white],
                        "Fullscreen smoothing changed a flat region of the NIS output.");
                    checks["edgeSmoothingWithNis"] = "pass";
                }
            }
        }
        checks["standardFullscreenDetail"] = CheckFullscreenDetail();
        checks["fullscreenPixelCoverage"] = CheckFullscreenPixelCoverage();
        checks["nv12ColorDetail"] = CheckNv12Detail(folder);
        checks["yuy2ColorDetail"] = CheckPackedColor();
        Mark("NV12 color and range");
        using (var renderer = new D3DPreview(0, 640, 480))
        using (var frame = new Packet(320 * 240 * 3 / 2, false, 320, 240, PixelLayout.Nv12))
        {
            Array.Fill(frame.Bytes, (byte)100, 0, 320 * 240);
            for (int i = 320 * 240; i < frame.Length; i += 2) { frame.Bytes[i] = 90; frame.Bytes[i + 1] = 155; }
            foreach (bool full in new[] { false, true }) foreach (bool bt601 in new[] { false, true })
            {
                frame.FullRange = full; frame.Bt601 = bt601;
                renderer.Draw(frame, .25, PreviewUpscaler.Enhanced); Require(renderer.UsedEnhancedUpscaling, "NV12 NIS did not activate.");
                byte[] image = renderer.Readback(); using var expected = PixelConversion.ToBgra(frame);
                renderer.RestoreAreas = FrameRepair.HudCenter;
                renderer.Draw(frame, .25, PreviewUpscaler.Enhanced);
                var restored = renderer.Readback();
                renderer.RestoreAreas = FrameRepair.None;
                for (int c = 0; c < 3; c++)
                    Require(Math.Abs(restored[(240 * 640 + 320) * 4 + c] - expected.Bytes[c]) <= 2,
                        "NV12 HUD restoration changed the source range or color matrix.");
                foreach (int offset in new[] { (240 * 640 + 320) * 4, (10 * 640 + 10) * 4, (470 * 640 + 630) * 4 })
                    for (int c = 0; c < 3; c++) Require(Math.Abs(image[offset + c] - expected.Bytes[c]) <= 2, "NIS altered NV12 color/range or channel order.");
            }
        }
        checks["nv12FullLimitedRangeAndMatrices"] = "pass";
        Mark("odd sizes, scaling chains and borders");
        using (var frame = new Packet(64 * 36 * 4, false, 64, 36))
        using (var renderer = new D3DPreview(0, 641, 361))
        {
            for (int i = 0; i < frame.Length; i += 4) { frame.Bytes[i] = 22; frame.Bytes[i + 1] = 44; frame.Bytes[i + 2] = 175; frame.Bytes[i + 3] = 255; }
            renderer.Draw(frame, .25, PreviewUpscaler.Enhanced); byte[] image = renderer.Readback();
            Require(renderer.UsedEnhancedUpscaling && renderer.UpscalingPasses == 4, "Large-ratio upscaling did not chain bounded NIS stages.");
            foreach (int offset in new[] { (1 * 641 + 1) * 4, (180 * 641 + 320) * 4, (359 * 641 + 639) * 4 })
                for (int c = 0; c < 3; c++) Require(Math.Abs(image[offset + c] - frame.Bytes[c]) <= 2, "Odd-size NIS output has incomplete borders or altered flat colors.");
            renderer.Resize(640, 480); renderer.Draw(frame, .25, PreviewUpscaler.Enhanced); image = renderer.Readback();
            Require(image[0] == 0 && image[1] == 0 && image[2] == 0, "Enhanced upscaling did not preserve letterboxing.");
            renderer.Resize(64, 36); renderer.Draw(frame, .25, PreviewUpscaler.Enhanced); Require(!renderer.UsedEnhancedUpscaling, "NIS should not resample an input already at display size.");
        }
        checks["oddDimensionsBoundedStagesAndLetterbox"] = "pass";
        using (var renderer = new D3DPreview(0, 640, 360) { ForceUpscalingUnavailable = true })
        using (var small = TestSignal.Frame(0, 320, 180))
        {
            renderer.Draw(small, .25); byte[] standard = renderer.Readback();
            renderer.Draw(small, .25, PreviewUpscaler.Enhanced);
            Require(!renderer.UsedEnhancedUpscaling && renderer.UpscalingFallbackReason != null && standard.AsSpan().SequenceEqual(renderer.Readback()), "Unavailable upscaling failed to preserve Standard preview.");
        }
        foreach (int error in new[] { unchecked((int)0x80070057), unchecked((int)0x8007000E), unchecked((int)0x887A0004) }) Require(D3DPreview.CanFallbackFromUpscaling(Marshal.GetExceptionForHR(error)!), "A native unsupported/resource error would bypass the safe preview fallback.");
        Require(!D3DPreview.CanFallbackFromUpscaling(new COMException("Device removed", unchecked((int)0x887A0005))), "A device-loss error would be hidden by the upscaling fallback.");
        checks["unsupportedDeviceFallback"] = "pass"; checks["deviceLossStillPropagates"] = "pass";
        checks["standardPixelsAfterToggle"] = "identical"; checks["staticInputTemporalStability"] = "pass"; checks["enhancedSharpnessControl"] = "pass";
        checks["captureHardware"] = "not exercised"; checks["measuresMonitorPresentation"] = false;
        Mark("GPU checks complete"); return checks;
    }
    static void CheckSmartPreview(string folder)
    {
        using var apartment = new Apartment();
        CheckGameSr(folder);
        using var renderer = new D3DPreview(0, 1280, 720) { DisableFrameBudgetForDiagnostics = true };
        var sizes = new List<object>();
        foreach (var (source, output) in new[] { (540,720), (720,1080), (900,1080), (1080,1440),
            (1080,2160), (1440,2160), (1800,2160), (1080,1080) })
        {
            File.WriteAllText(Path.Combine(folder, "stage.txt"), $"{source} → {output}");
            using var frame = EnlargedNoise(source, output);
            int detected = SmartResolution.Estimate(frame, 0);
            sizes.Add(new { source, output, detected });
            File.WriteAllText(Path.Combine(folder, "sizes.json"), JsonSerializer.Serialize(sizes));
            Require(detected == (source == output ? 0 : source), $"Wrong estimate for {source} → {output}: {detected}");
            if (source != 720) continue;
            var detector = new SmartResolution();
            for (int i = 0; i < 9; i++) detector.Observe(frame);
            Require(detector.Height == 720, "Detector did not settle on enlarged video.");
            using var native = EnlargedNoise(1080, 1080);
            for (int i = 0; i < 22; i++) detector.Observe(native);
            Require(detector.Height == 0, "Detector retained a stale resolution after switching to native video.");
            renderer.AiVideo = new(true, 1440, 2, Smart: true);
            for (int i = 0; i < 9; i++)
            {
                renderer.Draw(frame, 0);
                Require(renderer.SmartHeight == (i == 8 ? 720 : 0), "Smart resolution confirmation failed.");
            }
            Require(renderer.AiVideoActive && renderer.AiVideoOutputHeight == 1440 &&
                renderer.RtxVideoSurfaceBytes == (1280L * 720 + 2560L * 1440) * 4,
                renderer.AiVideoFallbackReason ?? "Smart SR did not use the detected input.");
            var smart = renderer.Readback();
            var smartInput = renderer.ReadbackVsrInput();
            renderer.AiVideo = AiVideoSettings.Off;
            // Compare the same sequence of model inputs including the
            // full-resolution frames shown before detection settles.
            renderer.AiVideo = new(true, 1440, 2);
            for (int i = 0; i < 8; i++) renderer.Draw(frame, 0);
            renderer.AiVideo = new(true, 1440, 2, Prescale: 1);
            renderer.Draw(frame, 0);
            var manual = renderer.Readback();
            Require(smartInput.AsSpan().SequenceEqual(renderer.ReadbackVsrInput()),
                "Automatic and manual prescaling sent different input pixels to RTX Video.");
            long delta = 0;
            for (int i = 0; i < manual.Length; i++) delta += Math.Abs(manual[i] - smart[i]);
            sizes.Add(new { renderer.SmartHeight, renderer.RtxVideoSurfaceBytes, sameInput = true, difference = delta / (double)manual.Length });
            File.WriteAllText(Path.Combine(folder, "sizes.json"), JsonSerializer.Serialize(sizes));
            Require(delta <= manual.Length, "Mean channel difference exceeded 1/255 after RTX Video.");
            Require(renderer.SmartHeight == 0 && renderer.RtxVideoSurfaceBytes == (1280L * 720 + 2560L * 1440) * 4,
                "Manual and automatic sizing used different input resolutions.");
            renderer.AiVideo = AiVideoSettings.Off;
        }
        using var first = FrameGenerationDiagnostics.Pattern(0, 1280, 720);
        using var last = FrameGenerationDiagnostics.Pattern(12, 1280, 720);
        last.Time = first.Time + first.Duration;
        Require(SmartResolution.Estimate(first, 0) == 0, "Native RGB block pattern misclassified.");
        for (int y = 124; y < 162; y++)
        for (int x = 340; x < 484; x++)
        {
            int pos = (y * 1280 + x) * 4;
            bool ink = x % 8 < 2;
            first.Bytes.AsSpan(pos, 3).Fill(ink ? (byte)240 : (byte)12);
            last.Bytes.AsSpan(pos, 3).Fill(ink ? (byte)228 : (byte)12);
        }
        Require(renderer.PrepareInterpolation(first) && renderer.PrepareInterpolation(last), "Missing HUD pair.");
        renderer.Repair = FrameRepair.None;
        renderer.RenderIntermediate(2, 3, 0, PreviewUpscaler.Standard);
        var plain = renderer.Readback();
        renderer.Repair = FrameRepair.AutoHud;
        Require(renderer.RenderIntermediate(2, 3, 0, PreviewUpscaler.Standard).Kind == PresentationKind.Interpolated,
            "Auto HUD disabled frame generation.");
        var locked = renderer.Readback();
        int improved = 0;
        for (int y = 126; y < 160; y++)
        for (int x = 344; x < 480; x += 8)
        {
            int pos = (y * 1280 + x) * 4;
            Require(locked[pos] == 240, "Text edge was displaced.");
            if (plain[pos] != locked[pos]) improved++;
        }
        Require(improved > 0 && !locked.AsSpan().SequenceEqual(first.Bytes.AsSpan(0, first.Length)),
            "HUD detection did not isolate text from the moving picture.");
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new { result = "PASS", sizes, improved }));
    }

    static void CheckGameSr(string folder)
    {
        var game = new AiVideoSettings(true, Model: VideoModel.Game);
        Require(game.Target(1280, 720, 1280, 720) == (2560, 1440) &&
            (game with { OutputHeight = 1080 }).Target(1280, 720, 2560, 1440) == (1920, 1080),
            "Game SR ignored Auto sizing or the manual resolution.");
        using var frame = new Packet(640 * 360 * 4, false, 640, 360);
        for (int y = 0; y < 360; y++)
        for (int x = 0; x < 640; x++)
        {
            // Low-contrast texture on the left, stair-stepped silhouette on the right.
            byte luma = x < 320 ? (byte)(128 + 16 * Math.Sin(x * .82)) : y > x / 2 - 60 ? (byte)210 : (byte)38;
            int i = (y * 640 + x) * 4;
            frame.Bytes.AsSpan(i, 3).Fill(luma);
            frame.Bytes[i + 3] = 255;
        }
        using var gpu = new D3DPreview(0, 1280, 720) { AiVideo = game with { Model = VideoModel.Standard } };
        gpu.Draw(frame, .25);
        Require(gpu.AiVideoActive, gpu.AiVideoFallbackReason ?? "RTX Video unavailable.");
        var standard = gpu.Readback();
        gpu.AiVideo = game;
        gpu.Draw(frame, .25);
        Require(gpu.AiVideoActive && gpu.AiVideoOutputHeight == 720 && gpu.VsrEvaluations > 0 &&
            gpu.AiVideoStatus.Contains("Game SR"), "Game SR failed to activate.");
        var result = gpu.Readback();
        int before = 0, after = 0, stepsBefore = 0, stepsAfter = 0;
        for (int x = 64; x < 560; x++)
        {
            int i = (300 * 1280 + x) * 4;
            before += Math.Abs(standard[i] - standard[i - 4]);
            after += Math.Abs(result[i] - result[i - 4]);
            int column = x + 640;
            for (int y = column / 2 - 124; y <= column / 2 - 114; y++)
            {
                int j = (y * 1280 + column) * 4;
                // A clean 1:2 diagonal is invariant two pixels across and one down.
                int along = j + (1280 + 2) * 4;
                stepsBefore += Math.Abs(standard[j] - standard[along]);
                stepsAfter += Math.Abs(result[j] - result[along]);
            }
        }
        File.WriteAllText(Path.Combine(folder, "game-sr.json"), JsonSerializer.Serialize(new
            { before, after, stepsBefore, stepsAfter, gpu.AiVideoStatus, gpu.VsrEvaluations }));
        Require(after > before && stepsAfter < stepsBefore,
            "Game SR did not lift texture contrast and smooth the staircase.");
    }

    static Packet EnlargedNoise(int height, int target)
    {
        int width = height * 16 / 9, w = target * 16 / 9;
        byte[] texture = new byte[width * height];
        new Random(412).NextBytes(texture);
        var packet = new Packet(w * target * 3 / 2, false, w, target, PixelLayout.Nv12);
        var pixels = packet.Bytes;
        pixels.AsSpan(w * target, w * target / 2).Fill(128);
        for (int y = 0; y < target; y++)
        {
            double v = Math.Clamp((y + .5) * height / target - .5, 0, height - 1);
            int row = (int)v * width, next = Math.Min(row + width, texture.Length - width);
            double dy = v - (int)v;
            for (int x = 0; x < w; x++)
            {
                double u = Math.Clamp((x + .5) * width / w - .5, 0, width - 1);
                int a = (int)u, b = Math.Min(width - 1, a + 1);
                double dx = u - a;
                double top = texture[row + a] * (1 - dx) + texture[row + b] * dx;
                double bottom = texture[next + a] * (1 - dx) + texture[next + b] * dx;
                pixels[y * w + x] = (byte)Math.Round(top * (1 - dy) + bottom * dy);
            }
        }
        return packet;
    }

    internal static void CheckDoubleSr(string folder)
    {
        using var apartment = new Apartment();
        using var renderer = new D3DPreview(0, 1280, 720) { DisableFrameBudgetForDiagnostics = true };
        using var first = FrameGenerationDiagnostics.Pattern(0, 1280, 720);
        using var repeat = FrameGenerationDiagnostics.Pattern(0, 1280, 720);
        using var last = FrameGenerationDiagnostics.Pattern(12, 1280, 720);
        last.Time = first.Time + first.Duration;
        var checks = new List<string>();
        void Stage(string name) => File.WriteAllText(Path.Combine(folder, "stage.txt"), name);
        Stage("HUD");
        Require(renderer.PrepareInterpolation(first) && renderer.PrepareInterpolation(last), "HUD pair unavailable.");
        renderer.RenderMidpoint(0, PreviewUpscaler.Standard);
        var plain = renderer.Readback();
        foreach (var (region, x, y) in new[] { (FrameRepair.HudCenter, 640, 360), (FrameRepair.HudTopLeft, 94, 122),
            (FrameRepair.HudTopRight, 1160, 122), (FrameRepair.HudBottomLeft, 94, 630),
            (FrameRepair.HudBottomRight, 1160, 630), (FrameRepair.Subtitles, 640, 630) })
        {
            renderer.Repair = region;
            Require(renderer.RenderMidpoint(0, PreviewUpscaler.Standard).Kind == PresentationKind.Interpolated,
                "HUD protection disabled generation.");
            var pixels = renderer.Readback();
            int offset = (y * 1280 + x) * 4;
            Require(pixels.AsSpan(offset, 128).SequenceEqual(first.Bytes.AsSpan(offset, 128)) &&
                !plain.AsSpan(offset, 128).SequenceEqual(pixels.AsSpan(offset, 128)) &&
                plain.AsSpan(330 * 1280 * 4 + 1280, 128).SequenceEqual(pixels.AsSpan(330 * 1280 * 4 + 1280, 128)),
                $"Unexpected protected or exterior pixels in {region}.");
            checks.Add(region.ToString());
        }
        renderer.ResetInterpolation();
        foreach (var model in new[] { VideoModel.Standard, VideoModel.HighBitrate, VideoModel.Streaming })
        {
            Stage(model.ToString());
            renderer.AiVideo = new(true, 1080, 2, model, SecondHeight: 1440, SecondQuality: 2,
                SecondStreaming: model == VideoModel.HighBitrate);
            renderer.Draw(first, 0);
            Require(renderer.AiVideoOutputHeight == 1440 && renderer.AiVideoStatus.StartsWith("Double SR"),
                renderer.AiVideoStatus);
            var pixels = renderer.ReadbackAiVideo();
            long evaluations = renderer.SecondPassEvaluations;
            renderer.Draw(repeat, 0);
            Require(renderer.SecondPassEvaluations == evaluations, "Repeated second pass.");
            renderer.Draw(last, 0);
            Require(renderer.SecondPassEvaluations == evaluations + 1 && !pixels.AsSpan().SequenceEqual(renderer.ReadbackAiVideo()),
                "Second pass output stalled.");
            renderer.AiVideo = renderer.AiVideo with { OutputHeight = 1440 };
            renderer.Draw(first, 0);
            Require(renderer.AiVideoOutputHeight == 1440 && renderer.AiVideoStatus.StartsWith("Single pass"),
                "Redundant second pass was not skipped.");
            checks.Add(model.ToString());
        }
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new { result = "PASS", checks }));
    }

    static void CheckDlssTiming(string folder)
    {
        using var apartment = new Apartment();
        using var renderer = new D3DPreview(0, 2560, 1440) { DisableFrameBudgetForDiagnostics = true };
        renderer.DisablePhaseQueueForDiagnostics = Environment.GetCommandLineArgs().Contains("--serial-phases");
        var hashes = new List<string>();
        bool pixels = Environment.GetCommandLineArgs().Contains("--check-pixels");
        var samples = new List<object>();
        var timer = new Stopwatch();
        var stages = new Dictionary<string, double>();
        renderer.DiagnosticTiming = stage =>
        {
            stages[stage] = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
        };
        void Submit(int height, int pair, int step)
        {
            stages = new();
            timer.Restart();
            if (step == 0) renderer.RenderCachedFrame(0, PreviewUpscaler.Dlss);
            else Require(renderer.RenderIntermediate(step, 4, 0, PreviewUpscaler.Dlss).Kind == PresentationKind.Interpolated,
                "DLSS timing sample did not interpolate.");
            Require(renderer.DlssActive, renderer.DlssFallbackReason ?? "DLSS failed.");
            samples.Add(new { height, pair, step, ms = renderer.LastUploadDrawMs, stages });
            if (pixels && pair <= 2) hashes.Add(Convert.ToHexString(SHA256.HashData(renderer.Readback())));
        }
        foreach (int height in new[] { 1440, 2160, 1440 })
        {
            File.WriteAllText(Path.Combine(folder, "stage.txt"), $"DLSS {height}p");
            renderer.Resize(height * 16 / 9, height);
            renderer.ResetInterpolation();
            for (int pair = 0; pair <= 8; pair++)
            {
                using var packet = FrameGenerationDiagnostics.Pattern(pair * 12, 1920, 1080);
                packet.Time = 10000000 + pair * packet.Duration;
                Require(renderer.PrepareInterpolation(packet), renderer.FrameGenerationFailure ?? "Pair unavailable.");
                if (pair > 0) for (int step = 1; step <= 3; step++) Submit(height, pair, step);
                Submit(height, pair, 0);
                if (pair == 0) renderer.Readback();
            }
        }
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new
            { result = "PASS", renderer.PreparedPhaseHits, samples, hashes }));
    }

    static void CheckEffectSizes(string folder)
    {
        using var apartment = new Apartment();
        using var renderer = new D3DPreview(0, 1920, 1080);
        using var scene = FrameGenerationDiagnostics.Pattern(0, 1920, 1080);
        Require(AiVideoSettings.InputSize(1920, 1080, 75) == (1440, 810)
            && AiVideoSettings.InputSize(1080, 1920, 1) == (720, 1280)
            && AiVideoSettings.InputSize(1280, 720, 4) == (1280, 720), "Unexpected RTX input dimensions.");
        var sizes = new Dictionary<string, string>();
        foreach (var model in new[] { VideoModel.Standard, VideoModel.HighBitrate })
        foreach (int height in new[] { 1440, 2880, 3456, 4032, 4320 })
        {
            string key = $"{model}-{height}";
            File.WriteAllText(Path.Combine(folder, "stage.txt"), key);
            renderer.AiVideo = new(true, height, 2, model, height == 1440 ? 75 : 0);
            renderer.Draw(scene, 0);
            renderer.Readback();
            Require(renderer.AiVideoActive && renderer.AiVideoOutputHeight == height,
                renderer.AiVideoFallbackReason ?? $"Wrong output size for {key}.");
            sizes[key] = renderer.AiVideoStatus;
        }
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new { result = "PASS", sizes }));
    }

    internal static void CheckEffects(string folder)
    {
        using var apartment = new Apartment();
        using var renderer = new D3DPreview(0, 1920, 1080);
        using var first = FrameGenerationDiagnostics.Pattern(0, 1280, 720);
        // A retained packet can share mutable diagnostic storage. Simulate a
        // new capture callback with identical pixels in an independent packet.
        using var repeat = FrameGenerationDiagnostics.Pattern(0, 1280, 720);
        using var second = FrameGenerationDiagnostics.Pattern(8, 1280, 720);
        var results = new Dictionary<string, object>();
        foreach (var model in new[] { VideoModel.HighBitrate, VideoModel.Streaming, VideoModel.Deblur,
                                     VideoModel.Denoise, VideoModel.Standard, VideoModel.HighBitrate })
        foreach (int quality in new[] { 2, 4, 1, 3 })
        {
            if (model == VideoModel.Streaming && quality is 1 or 3) continue;
            renderer.AiVideo = new(true, 1080, quality, model);
            string key = $"{model}-{quality}";
            File.WriteAllText(Path.Combine(folder, "stage.txt"), key);
            renderer.Draw(first, 0);
            if (!renderer.AiVideoActive)
                results[key] = renderer.AiVideoFallbackReason ?? "Unavailable";
            else
            {
                var pixels = renderer.ReadbackAiVideo();
                var enhanced = renderer.Readback();
                long evaluations = renderer.VsrEvaluations;
                renderer.EffectStrength = .5f;
                renderer.Draw(repeat, 0);
                Require(renderer.VsrEvaluations == evaluations, $"Repeated inference for {key}.");
                Require(!enhanced.AsSpan().SequenceEqual(renderer.Readback()), $"Strength did not blend pixels for {key}.");
                renderer.EffectStrength = 1;
                renderer.Draw(second, 0);
                var next = renderer.ReadbackAiVideo();
                Require(!pixels.AsSpan().SequenceEqual(next), $"Frozen output on {key}");
                results[key] = new { renderer.AiVideoStatus, hash = Convert.ToHexString(SHA256.HashData(pixels)) };
            }
            File.WriteAllText(Path.Combine(folder, "effects.json"), JsonSerializer.Serialize(results));
        }
        Require(results.Values.All(value => value is not string), "A Video Effects model was unavailable.");
        results["result"] = "PASS";
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(results));
    }

    static object CheckTemporalStability()
    {
        using var apartment = new Apartment();
        var report = new Dictionary<string, object>();
        foreach (bool native in new[] { false, true })
        {
            int w = native ? 1280 : 1920, h = native ? 720 : 1080;
            using var renderer = new D3DPreview(0, w, h);
            byte[]? prior = null;
            long hud = 0, pan = 0, contrast = 0, samples = 0, drift = 0;
            int scale = native ? 2 : 3;
            for (int i = 0; i < 32; i++)
            {
                using var packet = FrameGenerationDiagnostics.Pattern(4 * i, 1280, 720);
                packet.Time = Clock.Now;
                renderer.Draw(packet, 0, native ? PreviewUpscaler.Dlaa : PreviewUpscaler.Dlss);
                Require(renderer.DlssActive, renderer.DlssFallbackReason ?? "DLSS inactive.");
                var pixels = renderer.Readback();
                if (i >= 12)
                {
                    for (int y = 19 * scale; y < 30 * scale; y++)
                    for (int x = 23 * scale; x < 97 * scale; x++)
                    {
                        int fixedPixel = (y * w + x) * 4 + 1;
                        int moving = ((y + h / 2) * w + x + w / 3) * 4 + 1;
                        hud += Math.Abs(pixels[fixedPixel] - prior![fixedPixel]);
                        contrast += Math.Abs(pixels[fixedPixel] - pixels[fixedPixel - 4]);
                        pan += Math.Abs(pixels[moving] - prior[moving - 8 * scale]);
                        drift += Math.Abs(pixels[moving] - packet.Bytes[((2 * (y + h / 2) / scale) * 1280 + 2 * (x + w / 3) / scale) * 4 + 1]);
                        samples++;
                    }
                }
                prior = pixels;
            }
            report[native ? "dlaa" : "dlss"] = new { staticChange = (double)hud / samples,
                motionChange = (double)pan / samples, detail = (double)contrast / samples,
                sourceError = (double)drift / samples, renderer.DlssEvaluations };
        }
        report["result"] = "PASS";
        return report;
    }

    static object CheckHudText()
    {
        using var apartment = new Apartment();
        using var first = FrameGenerationDiagnostics.Pattern(0, 1280, 720);
        using var next = FrameGenerationDiagnostics.Pattern(18, 1280, 720);
        first.Time = Clock.Now;
        next.Time = first.Time + first.Duration;
        var checks = new Dictionary<string, object>();
        // Add one-pixel strokes to the fixed, three-pixel lettering on the pan.
        foreach (var frame in new[] { first, next })
            for (int y = 37; y < 60; y++)
                for (int x = 54; x < 198; x += 12)
                    Array.Fill(frame.Bytes, (byte)240, (y * 1280 + x) * 4, 3);
        // One extra glyph vanishes between the two captures.
        for (int y = 37; y < 60; y++)
            Array.Fill(first.Bytes, (byte)240, (y * 1280 + 42) * 4, 3);

        static int StrokeError(byte[] pixels)
        {
            int error = 0;
            for (int y = 80; y < 110; y++)
                for (int x = 54; x < 198; x += 12)
                    for (int i = 0; i < 2; i++)
                        error = Math.Max(error, Math.Abs(240 - pixels[(y * 2560 + x * 2 + i) * 4 + 1]));
            return error;
        }

        using var repeat = FrameGenerationDiagnostics.Pattern(0, 1280, 720);
        first.Bytes.AsSpan(0, first.Length).CopyTo(repeat.Bytes);
        using var renderer = new D3DPreview(0, 2560, 1440)
        {
            RetainFullscreenOutput = true, EdgeSmoothing = true, DisableFrameBudgetForDiagnostics = true,
            Dlss = new(Target: 1, Prescale: 75)
        };
        var modes = Enum.GetValues<PreviewUpscaler>().Select(mode => (mode, video: false));
        foreach (var (mode, video) in modes.Append((PreviewUpscaler.Standard, true)))
        {
            string key = video ? "AI Video" : mode.ToString();
            renderer.AiVideo = video ? new(true, 1440, 3) : AiVideoSettings.Off;
            renderer.RestoreAreas = FrameRepair.None;
            renderer.Draw(first, .35, mode);
            int before = StrokeError(renderer.Readback());
            renderer.RestoreAreas = FrameRepair.Text;
            renderer.Draw(repeat, .35, mode);
            var pixels = renderer.Readback();
            int after = StrokeError(pixels);
            Require(after <= 1, $"{key} text error {after}");
            if (mode == PreviewUpscaler.Dlaa && renderer.DlssActive)
            {
                Require(renderer.DlssStatus.Contains("1280×720 · native"), renderer.DlssStatus);
                renderer.EdgeSmoothing = false;
                renderer.RedrawFullscreenMotion();
                Require(pixels.AsSpan().SequenceEqual(renderer.Readback()), "Native DLAA was filtered twice.");
                renderer.EdgeSmoothing = true;
            }
            checks[key] = new { before, after, renderer.DlssStatus, renderer.UsedEnhancedUpscaling,
                renderer.AiVideoActive, renderer.RtxVideoRequested, renderer.UpscalingFallbackReason };
        }
        renderer.AiVideo = AiVideoSettings.Off;
        Require(renderer.PrepareInterpolation(first) && renderer.PrepareInterpolation(next) && renderer.CanGenerateMidpoint,
            "Missing HUD test pair.");
        const int vanished = (80 * 2560 + 42 * 2) * 4;
        renderer.RestoreAreas = FrameRepair.None;
        renderer.RenderIntermediate(1, 2, 0, PreviewUpscaler.Performance);
        var unprotected = renderer.Readback();
        Require(StrokeError(unprotected) > 10, "The HUD test did not exercise a blurred stroke.");
        renderer.RestoreAreas = FrameRepair.Text;
        renderer.RenderIntermediate(1, 2, 0, PreviewUpscaler.Performance);
        var restored = renderer.Readback();
        Require(StrokeError(restored) <= 1 && restored[vanished] == unprotected[vanished],
            "The text filter failed to distinguish static and disappearing glyphs.");
        for (int n = 2; n <= 4; n++)
            for (int step = 1; step < n; step++)
            {
                var mode = n switch { 2 => PreviewUpscaler.Dlaa, 3 => PreviewUpscaler.Dlss, _ => PreviewUpscaler.Standard };
                var phase = renderer.RenderIntermediate(step, n, .35, mode);
                Require(phase.Kind == PresentationKind.Interpolated && StrokeError(renderer.Readback()) <= 1,
                    $"Text failed in phase {step}/{n}.");
            }
        checks["disappearingGlyph"] = "PASS";
        checks["generatedPhases"] = 6;
        // Verify the raw-plane path and the packed RGB conversion independently.
        foreach (var layout in new[] { PixelLayout.Nv12, PixelLayout.Yuy2 })
        {
            const int count = 1280 * 720;
            bool packed = layout == PixelLayout.Yuy2;
            using var input = new Packet(packed ? count * 2 : count * 3 / 2, false, 1280, 720, layout) { FullRange = true };
            Array.Fill(input.Bytes, (byte)128, 0, input.Length);
            for (int i = 0; i < count; i++) input.Bytes[packed ? 2 * i : i] = first.Bytes[4 * i];
            renderer.Draw(input, 0, PreviewUpscaler.Performance);
            int error = StrokeError(renderer.Readback());
            Require(error <= 1, $"{layout} text error {error}.");
            checks[layout.ToString()] = error;
        }
        return checks;
    }

    static object CheckDlss(string folder)
    {
        using var first = TestSignal.Frame(0, 1280, 720);
        using var repeat = TestSignal.Frame(0, 1280, 720);
        using var second = TestSignal.Frame(1, 1280, 720);
        using var third = TestSignal.Frame(2, 1280, 720);
        using var renderer = new D3DPreview(0, 1920, 1080) { ForceRtxVideoUnavailable = true };
        renderer.Draw(first, 0, PreviewUpscaler.Enhanced);
        var fallback = renderer.Readback();
        renderer.Draw(first, 0, PreviewUpscaler.Dlss);
        Require(!renderer.DlssActive && renderer.DlssFallbackReason != null
            && fallback.AsSpan().SequenceEqual(renderer.Readback()), "DLSS fallback altered Normal preview.");
        renderer.ForceRtxVideoUnavailable = false;
        renderer.Draw(first, 0);
        var standard = renderer.Readback();
        renderer.Draw(first, 0, PreviewUpscaler.Dlss);
        if (!renderer.DlssActive)
        {
            Require(renderer.DlssFallbackReason != null && fallback.AsSpan().SequenceEqual(renderer.Readback()),
                "DLSS reported neither valid output nor a working fallback.");
            return new { Active = false, renderer.DlssFallbackReason, Fallback = "pass" };
        }

        var initial = renderer.Readback();
        Require(!initial.AsSpan().SequenceEqual(standard) && !initial.AsSpan().SequenceEqual(fallback),
            "Reported DLSS output matches the unprocessed or fallback image.");
        renderer.Draw(repeat, 0, PreviewUpscaler.Dlss);
        Require(renderer.DlssEvaluations == 1 && initial.AsSpan().SequenceEqual(renderer.Readback()),
            "A repeated DLSS frame advanced temporal history.");
        renderer.EffectStrength = .5f;
        renderer.Draw(repeat, 0, PreviewUpscaler.Dlss);
        Require(renderer.DlssEvaluations == 1 && !initial.AsSpan().SequenceEqual(renderer.Readback()),
            "Strength did not blend the cached DLSS frame.");
        renderer.EffectStrength = 1;
        renderer.Draw(second, 0, PreviewUpscaler.Dlss);
        renderer.Draw(third, 0, PreviewUpscaler.Dlss);
        var moving = renderer.Readback();
        Require(renderer.DlssActive && renderer.DlssEvaluations == 3 && renderer.DlssFlowEvaluations > 0
            && !moving.AsSpan().SequenceEqual(initial), renderer.DlssFallbackReason ?? "DLSS motion history failed.");
        SavePng(Path.Combine(folder, "dlss-1080.png"), moving, 1920, 1080);
        var status = renderer.DlssStatus;
        long flowCount = renderer.DlssFlowEvaluations;
        renderer.Dlss = new(ScalingMotion: DlssMotion.Zero);
        renderer.Draw(first, 0, PreviewUpscaler.Dlss);
        renderer.Draw(second, 0, PreviewUpscaler.Dlss);
        Require(renderer.DlssActive && renderer.DlssFlowEvaluations == flowCount &&
            renderer.DlssEvaluations == 5, "Zero-vector DLSS did not bypass flow.");
        renderer.Dlss = new(ScalingMotion: DlssMotion.Auto);
        using (var flash = new Packet(first.Length, false, first.Width, first.Height, first.Layout))
        {
            Array.Clear(flash.Bytes, 0, flash.Length);
            renderer.Draw(flash, 0, PreviewUpscaler.Dlss);
            long beforeFlash = renderer.DlssFlowEvaluations;
            using var white = new Packet(first.Length, false, first.Width, first.Height, first.Layout);
            Array.Fill(white.Bytes, (byte)255, 0, white.Length);
            renderer.Draw(white, 0, PreviewUpscaler.Dlss);
            Require(renderer.DlssActive && renderer.DlssFlowEvaluations == beforeFlash, "DLSS reused flow across a flash.");
            renderer.Draw(second, 0, PreviewUpscaler.Dlss);
            renderer.Draw(third, 0, PreviewUpscaler.Dlss);
            Require(renderer.DlssFlowEvaluations > beforeFlash, "DLSS flow did not resume after the cut.");
        }
        var presets = new List<string>();
        for (int model = 0; model < 3; model++)
        {
            renderer.Dlss = new(model, 1, model + 1);
            renderer.Draw(second, 0, PreviewUpscaler.Dlaa);
            Require(renderer.DlssActive && renderer.DlssStatus.Contains("1280×720"), renderer.DlssFallbackReason ?? "Forced DLAA changed dimensions.");
            presets.Add(renderer.DlssStatus);
            renderer.Draw(first, 0, PreviewUpscaler.Dlss);
            Require(renderer.DlssActive && renderer.DlssStatus.Contains("2560×1440"), renderer.DlssFallbackReason ?? "DLSS target was ignored.");
            presets.Add(renderer.DlssStatus);
        }
        var dlaaSizes = new List<string>();
        foreach (var (index, height) in new[] { (3, 1440), (4, 2160), (2, 1080), (0, 720) })
        {
            File.WriteAllText(Path.Combine(folder, "stage.txt"), $"DLAA at {height}p");
            renderer.Dlss = new(Target: 2, DlaaTarget: index);
            renderer.Draw(first, 0, PreviewUpscaler.Dlaa);
            var sample = renderer.Readback();
            renderer.Draw(second, 0, PreviewUpscaler.Dlaa);
            Require(renderer.DlssActive && renderer.DlssStatus.StartsWith($"DLAA · K · {height * 16 / 9}×{height}")
                && !sample.AsSpan().SequenceEqual(renderer.Readback()), renderer.DlssFallbackReason ?? "DLAA size or motion failed.");
            dlaaSizes.Add(renderer.DlssStatus);
        }
        Require(new DlssSettings(DlaaTarget: 1).Output(1080, 1920, 640, 360, true) == (720, 1280)
            && new DlssSettings(DlaaTarget: 3).Output(640, 480, 640, 360, true) == (1920, 1440)
            && DlssSettings.Validate(0, 0, 0, dlaaTarget: 99).DlaaTarget == 0, "DLAA aspect ratio or preference validation failed.");
        renderer.Dlss = DlssSettings.Default;
        renderer.Draw(first, 0);
        Require(!renderer.DlssActive && standard.AsSpan().SequenceEqual(renderer.Readback()),
            "Leaving DLSS changed Standard preview pixels.");
        renderer.Resize(1280, 720);
        renderer.Draw(first, 0, PreviewUpscaler.Dlss);
        Require(renderer.DlssActive && renderer.DlssStatus.StartsWith("DLAA", StringComparison.Ordinal),
            renderer.DlssFallbackReason ?? "Native resolution failed to select DLAA.");
        Require(new DlssSettings(Prescale: 2).Input(3840, 2160) == (1600, 900)
            && new DlssSettings(Prescale: 1).Input(1080, 1920) == (720, 1280)
            && new DlssSettings(Prescale: 4).Input(1280, 720) == (1280, 720)
            && DlssSettings.Validate(0, 0, 0, prescale: 49).Prescale == 0, "Invalid DLSS pre-scale.");
        renderer.Dlss = new(Prescale: 75);
        renderer.Draw(first, 0, PreviewUpscaler.Dlss);
        renderer.Draw(second, 0, PreviewUpscaler.Dlss);
        Require(renderer.DlssActive && renderer.DlssStatus.Contains("960×540 → 1280×720"),
            renderer.DlssFallbackReason ?? "Pre-scaling a native-sized preview failed.");
        renderer.Draw(second, 0, PreviewUpscaler.Dlaa);
        Require(renderer.DlssActive && renderer.DlssStatus.StartsWith("DLAA · K · 1280×720"),
            "DLSS pre-scale leaked into DLAA.");
        renderer.Dlss = DlssSettings.Default;
        renderer.AiVideo = new(true, 1440, 3);
        renderer.Draw(second, 0, PreviewUpscaler.Dlss);
        Require(renderer.AiVideoActive && !renderer.DlssActive && renderer.AiVideoOutputHeight == 1440,
            renderer.AiVideoFallbackReason ?? "AI Video failed to take over from DLSS.");
        renderer.AiVideo = AiVideoSettings.Off;
        renderer.Draw(third, 0, PreviewUpscaler.Dlss);
        Require(renderer.DlssActive && !renderer.AiVideoActive,
            renderer.DlssFallbackReason ?? "DLSS failed to resume after AI Video.");

        using var a = FrameGenerationDiagnostics.Pattern(0, 1920, 1080);
        using var b = FrameGenerationDiagnostics.Pattern(12, 1920, 1080);
        a.Time = Clock.Now;
        b.Time = a.Time + a.Duration;
        var motion = new List<object>();
        foreach (int height in new[] { 1440, 2160 })
        {
            File.WriteAllText(Path.Combine(folder, "stage.txt"), $"DLSS + NVOF at {height}p");
            renderer.Resize(height * 16 / 9, height);
            renderer.ResetInterpolation();
            Require(renderer.PrepareInterpolation(a), renderer.FrameGenerationFailure ?? "DLSS pair setup failed.");
            renderer.RenderCachedFrame(0, PreviewUpscaler.Dlss);
            Require(renderer.DlssActive && renderer.DlssStatus.Contains($"×{height}", StringComparison.Ordinal),
                renderer.DlssFallbackReason ?? "DLSS target did not follow the viewport.");
            byte[] before = renderer.Readback();
            Require(renderer.PrepareInterpolation(b) && renderer.CanGenerateMidpoint && renderer.HardwareOpticalFlowActive,
                renderer.OpticalFlowFallbackReason ?? renderer.FrameGenerationFailure ?? renderer.FrameGenerationDetail);
            long evaluations = renderer.DlssEvaluations, flows = renderer.DlssFlowEvaluations;
            double[] phaseMs = new double[3];
            for (int step = 1; step <= 3; step++)
            {
                var frame = renderer.RenderIntermediate(step, 4, 0, PreviewUpscaler.Dlss);
                phaseMs[step - 1] = renderer.LastUploadDrawMs;
                Require(frame.Kind == PresentationKind.Interpolated && renderer.DlssActive,
                    renderer.DlssFallbackReason ?? $"Generated phase {step} failed at {height}p.");
            }
            renderer.RenderCachedFrame(0, PreviewUpscaler.Dlss);
            byte[] after = renderer.Readback();
            Require(renderer.DlssEvaluations == evaluations + 4 && renderer.DlssFlowEvaluations > flows
                && !before.AsSpan().SequenceEqual(after), "DLSS output stalled during motion.");
            motion.Add(new { Height = height, PhaseSubmissionMs = phaseMs, MotionPairs = renderer.DlssFlowEvaluations - flows,
                SourceSubmissionMs = renderer.LastUploadDrawMs });
        }
        renderer.SuspendEnhancements();
        Require(!renderer.DlssActive, "Suspension kept the DLSS session active.");
        return new { Active = true, Status = status, renderer.DlssEvaluations, renderer.DlssFlowEvaluations,
            NativeDlaa = "pass", DlaaSizes = dlaaSizes, Fallback = "pass", Toggle = "pass", Repeat = "pass",
            AiVideoOverride = "pass", Presets = presets, Interpolation = motion };
    }

    static object CheckRepeatedCapture(Packet scene)
    {
        using var other = Copy(scene);
        other.Bytes.AsSpan(0, 4096).Fill(72);
        using var repeatedScene = Copy(scene);
        using var repeatedOther = Copy(other);
        Packet[] input = [scene, repeatedScene, other, repeatedOther];
        using var renderer = new D3DPreview(0, 3840, 2160);
        const int frames = 48;
        (double Ms, long Evaluations, byte[] Pixels) Run(bool disableCache)
        {
            renderer.DiagnosticDisableProcessedCache = disableCache;
            for (int i = 0; i < 8; i++) renderer.Draw(input[i % 4], .25, PreviewUpscaler.Enhanced);
            renderer.Readback();
            long initialEvaluations = renderer.NisEvaluations;
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < frames; i++) renderer.Draw(input[i % 4], .25, PreviewUpscaler.Enhanced);
            byte[] pixels = renderer.Readback();
            return (Stopwatch.GetElapsedTime(started).TotalMilliseconds / frames, renderer.NisEvaluations - initialEvaluations, pixels);
        }

        var baseline = Run(disableCache: true);
        var cached = Run(disableCache: false);
        Require(baseline.Evaluations == frames && cached.Evaluations == frames / 2
            && baseline.Pixels.AsSpan().SequenceEqual(cached.Pixels), "NIS repeat caching did not halve GPU work with identical output.");
        return new { frames, baseline.Ms, CachedMs = cached.Ms, baseline.Evaluations, CachedEvaluations = cached.Evaluations };

        static Packet Copy(Packet source)
        {
            var copy = new Packet(source.Length, false, source.Width, source.Height, source.Layout)
                { FullRange = source.FullRange, Bt601 = source.Bt601 };
            source.Bytes.AsSpan(0, source.Length).CopyTo(copy.Bytes);
            return copy;
        }
    }

    static object CheckPackedColor()
    {
        const int w = 192, h = 108;
        using var renderer = new D3DPreview(0, w, h);
        using var input = new Packet(w * h * 2, false, w, h, PixelLayout.Yuy2);
        int worst = 0;
        for (int step = 0; step < 8; step++)
        {
            input.FullRange = (step & 1) != 0;
            input.Bt601 = (step & 2) != 0;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x += 2)
            {
                int i = 2 * (y * w + x);
                bool edge = x < w / 2 + step * 2;
                input.Bytes[i] = (byte)(edge ? 16 : 200);
                input.Bytes[i + 1] = (byte)((y & 1) == 0 ? 80 : 160);
                input.Bytes[i + 2] = (byte)(edge ? 235 : 92);
                input.Bytes[i + 3] = (byte)(edge ? 152 : 96);
            }
            using var reference = PixelConversion.ToBgra(input);
            renderer.Draw(input, 0);
            var actual = renderer.Readback();
            for (int i = 0; i < reference.Length; i++)
                worst = Math.Max(worst, Math.Abs(actual[i] - reference.Bytes[i]));
            renderer.Draw(reference, 0); // Switch layouts on the same renderer.
        }
        if (worst > 1) throw new InvalidOperationException($"YUY2 preview and snapshot differ by {worst}.");
        return new { maxChannelError = worst, cases = 8 };
    }

    static object CheckNv12Detail(string folder)
    {
        // Start with one chroma pair per row (4:2:2), as in YUY2. Average
        // adjacent rows to make NV12. The right half offsets edges by one row.
        const int w = 192, h = 108;
        using var source = new Packet(w * h * 3 / 2, false, w, h, PixelLayout.Nv12) { FullRange = true };
        using var reference = new Packet(w * h * 4, false, w, h);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = y * w + x;
            int sign = Band(x, y);
            int luma = 128 + sign * 44;
            int u = -sign * 36, v = sign * 18;
            source.Bytes[i] = (byte)luma;
            if (((y | x) & 1) == 0)
            {
                int uv = w * h + (y / 2) * w + x;
                int sum = sign + Band(x, y + 1);
                source.Bytes[uv] = (byte)(128 - sum * 18);
                source.Bytes[uv + 1] = (byte)(128 + sum * 9);
            }
            reference.Bytes[4 * i] = (byte)Math.Round(luma + 1.8556 * u);
            reference.Bytes[4 * i + 1] = (byte)Math.Round(luma - .187324 * u - .468124 * v);
            reference.Bytes[4 * i + 2] = (byte)Math.Round(luma + 1.5748 * v);
            reference.Bytes[4 * i + 3] = 255;
        }
        static int Band(int x, int y) => ((y + (x < w / 2 ? 0 : 1)) / 4 & 1) == 0 ? 1 : -1;

        var samples = new List<object>();
        foreach (int height in new[] { h, 144, 216 })
        {
            int width = height * 16 / 9;
            using var gpu = new D3DPreview(0, width, height) { RetainFullscreenOutput = true };
            gpu.Draw(reference, 0);
            var target = gpu.Readback();
            gpu.Draw(source, 0);
            var actual = gpu.Readback();
            if (height == 216)
            {
                SavePng(Path.Combine(folder, "nv12-detail.png"), actual, width, height);
                SavePng(Path.Combine(folder, "422-reference.png"), target, width, height);
            }
            double Error(int x)
            {
                long sum = 0;
                for (int y = 0; y < height; y++)
                for (int channel = 0; channel < 3; channel++)
                {
                    int i = 4 * (y * width + x) + channel;
                    sum += Math.Abs(target[i] - actual[i]);
                }
                return sum / (height * 3.0);
            }
            double aligned = Error(width / 4), offset = Error(3 * width / 4);
            Require(aligned < 2 && offset < 3,
                $"NV12 color edges softened at {height} rows (aligned {aligned:F2}, offset {offset:F2}).");
            samples.Add(new { scale = height / (double)h, aligned, offset });
        }
        return samples;
    }

    static object CheckFullscreenDetail()
    {
        const int size = 96, output = 128;
        var contrast = new Dictionary<string, int>();
        foreach (var layout in new[] { PixelLayout.Bgr32, PixelLayout.Nv12 })
        {
            int pixels = size * size;
            using var frame = new Packet(layout == PixelLayout.Nv12 ? pixels * 3 / 2 : pixels * 4,
                false, size, size, layout) { FullRange = true };
            if (layout == PixelLayout.Nv12) Array.Fill(frame.Bytes, (byte)128, pixels, pixels / 2);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    Paint(x, y, x % 4 == 0 ? (byte)220 : (byte)32);

            using var fullscreen = new D3DPreview(0, output, output);
            int sample = (64 * output + 43) * 4;
            fullscreen.Draw(frame, 0);
            int linear = fullscreen.Readback()[sample];
            fullscreen.RetainFullscreenOutput = true;
            fullscreen.Draw(frame, 0);
            int sharper = fullscreen.Readback()[sample];
            Require(sharper >= linear + 5 && sharper <= 220, "Standard fullscreen enlargement lost fine detail.");
            contrast[layout.ToString()] = sharper - linear;

            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                    Paint(x, y, 32);
            Paint(48, 48, 204);
            Paint(47, 48, 10);
            Paint(48, 47, 10);
            Paint(49, 48, 110);
            Paint(48, 49, 110);
            fullscreen.Resize(size, size);
            fullscreen.EdgeSmoothing = true;
            fullscreen.Draw(frame, 0);
            int thinDetail = fullscreen.Readback()[(48 * size + 48) * 4];
            Require(Math.Abs(thinDetail - 204) <= 1, "Fullscreen edge smoothing faded a thin highlight.");

            void Paint(int x, int y, byte value)
            {
                int index = y * size + x;
                if (layout == PixelLayout.Nv12)
                {
                    frame.Bytes[index] = value;
                    return;
                }
                index *= 4;
                frame.Bytes[index] = frame.Bytes[index + 1] = frame.Bytes[index + 2] = value;
                frame.Bytes[index + 3] = 255;
            }
        }
        return contrast;
    }

    static object CheckFullscreenPixelCoverage()
    {
        const int sourceWidth = 1920, sourceHeight = 1080, count = sourceWidth * sourceHeight;
        var results = new List<object>();
        foreach (var layout in new[] { PixelLayout.Bgr32, PixelLayout.Nv12 })
        {
            bool nv12 = layout == PixelLayout.Nv12;
            using var frame = new Packet(nv12 ? count * 3 / 2 : count * 4, false, sourceWidth, sourceHeight, layout)
                { FullRange = true };
            if (nv12) Array.Fill(frame.Bytes, (byte)128, count, count / 2);
            for (int y = 0; y < sourceHeight; y++)
                for (int x = 0; x < sourceWidth; x++)
                {
                    // Separate vertical and horizontal one-pixel lines into two fields.
                    byte shade = Line(y < sourceHeight / 2 ? x : y);
                    int index = y * sourceWidth + x;
                    if (nv12) frame.Bytes[index] = shade;
                    else
                    {
                        index *= 4;
                        frame.Bytes[index] = frame.Bytes[index + 1] = frame.Bytes[index + 2] = shade;
                        frame.Bytes[index + 3] = 255;
                    }
                }
            foreach (int height in new[] { 1440, 2160 })
            {
                int width = height * 16 / 9;
                using var renderer = new D3DPreview(0, width, height)
                    { RetainFullscreenOutput = true, EdgeSmoothing = true };
                Sample(renderer, width, height, aiOutput: false);
                if (!nv12) Sample(renderer, width, height, aiOutput: true);
            }

            void Sample(D3DPreview renderer, int width, int height, bool aiOutput)
            {
                renderer.DiagnosticAiResampling = aiOutput;
                renderer.Draw(frame, 0);
                byte[] pixels = renderer.Readback();
                double error = 0, scale = height / (double)sourceHeight;
                for (int i = 0; i < 48; i++)
                {
                    int x = width / 4 + i, y = height * 3 / 4 + i;
                    error = Math.Max(error, Math.Abs(pixels[(height / 4 * width + x) * 4] - Expected(x, scale)));
                    error = Math.Max(error, Math.Abs(pixels[(y * width + width / 4) * 4] - Expected(y, scale)));
                }
                Require(error <= 1.5, $"Fullscreen {height}p softened or bled one-pixel lines ({layout}, AI output {aiOutput}).");
                results.Add(new { layout = layout.ToString(), height, aiOutput, maximumChannelError = error });
            }
        }
        return results;

        static byte Line(int pixel) => pixel % 4 == 0 ? (byte)220 : (byte)32;

        static double Expected(int destinationPixel, double scale)
        {
            double start = destinationPixel / scale, end = (destinationPixel + 1) / scale, sum = 0;
            for (int source = (int)start; source < end; source++)
                sum += Line(source) * (Math.Min(source + 1, end) - Math.Max(source, start));
            return sum * scale;
        }
    }

    static double EdgeError(byte[] pixels, int size)
    {
        const int samples = 8;
        double scale = 64.0 / size, error = 0;
        for (int y = size / 6; y < size * 5 / 6; y++)
            for (int x = 2; x < size - 2; x++)
            {
                if (Math.Abs((x + .5) * scale - 14.2 - .47 * (y + .5) * scale) > 2) continue;
                int coverage = 0;
                for (int sy = 0; sy < samples; sy++)
                    for (int sx = 0; sx < samples; sx++)
                        if ((x + (sx + .5) / samples) * scale > 14.2 + .47 * (y + (sy + .5) / samples) * scale)
                            coverage++;
                double delta = pixels[(y * size + x) * 4] / 255.0 - coverage / (double)(samples * samples);
                error += delta * delta;
            }
        return error;
    }

    internal static async Task<Dictionary<string, object>> RunUi(string folder)
    {
        var main = new MainWindow(false, false, (_, _) => new CaptureStream(() => new TestCaptureBackend { Produce = true }, TimeSpan.FromSeconds(2))) { ShowActivated = false };
        async Task Wait(Func<bool> condition)
        {
            var timer = Stopwatch.StartNew();
            while (!condition()) { if (timer.ElapsedMilliseconds > 5000) throw new TimeoutException("Upscaling UI check did not become ready."); await Task.Delay(10); }
        }
        main.Show();
        try
        {
            string legacy = JsonSerializer.Serialize(new { Folder = folder, Resolution = 0, Bitrate = 1, Sharpness = .25 });
            main.DiagnosticApplySettingsJson(legacy);
            Require(main.DiagnosticUpscaler == PreviewUpscaler.Standard && main.DiagnosticEmbedded.Upscaler == PreviewUpscaler.Standard, "Older settings did not retain Standard preview.");
            main.HudArea.SelectedIndex = 6;
            Require(main.DiagnosticEmbedded.ProtectHudText, "Legacy settings lost automatic text protection.");
            main.ProtectHudText.IsChecked = false;
            main.HudCenter.IsChecked = main.HudLowerRight.IsChecked = main.RestoreHud.IsChecked = true;
            string multiple = main.DiagnosticSettingsJson;
            main.DiagnosticApplySettingsJson(legacy);
            Require(main.DiagnosticEmbedded.ProtectHudText && !main.DiagnosticEmbedded.RestoreHud && (main.DiagnosticEmbedded.Repair & FrameRepair.FixedAreas) == 0,
                "Older settings enabled area restoration.");
            main.DiagnosticApplySettingsJson(multiple);
            Require(!main.DiagnosticEmbedded.ProtectHudText && main.DiagnosticEmbedded.RestoreHud && main.HudRegions.Visibility == Visibility.Visible &&
                (main.DiagnosticEmbedded.Repair & FrameRepair.HudRegions) == (FrameRepair)(17 << 13),
                "Multiple protected areas were not restored.");
            main.DiagnosticApplySettingsJson(legacy);
            main.AiModel.SelectedIndex = (int)VideoModel.Streaming;
            main.AiVideoToggle.IsChecked = true;
            main.RtxGroup.IsExpanded = true;
            main.UpdateLayout();
            Require(main.RtxGroup.IsVisible && main.AiPrescale.IsVisible && main.SecondResolution.IsVisible,
                "RTX tuning is inaccessible for the streaming model.");
            main.AiVideoToggle.IsChecked = false;
            main.SecondResolution.SelectedIndex = 2;
            main.SecondModel.SelectedIndex = 5;
            main.HudArea.SelectedIndex = 4;
            main.VfgFlowChoice.SelectedIndex = 2;
            main.HoldSubtitles.IsChecked = true;
            main.AutoHud.IsChecked = true;
            main.SmartSr.IsChecked = true;
            main.EffectStrength.Value = .75;
            main.AiVideoResolution.SelectedIndex = 8;
            main.AiPrescale.SelectedValue = 75;
            main.StreamingQuality.SelectedIndex = 1;
            var streamSettings = main.DiagnosticSettingsJson;
            main.DiagnosticApplySettingsJson(legacy);
            main.DiagnosticApplySettingsJson(streamSettings);
            Require(main.DiagnosticEmbedded.Repair.HasFlag(FrameRepair.AutoHud) && main.DiagnosticAiVideo.Smart &&
                !main.DiagnosticAiVideo.SmartActive && main.SmartSr.Visibility == Visibility.Collapsed,
                "HUD detection or Smart SR mode selection did not round-trip.");
            Require(main.DiagnosticAiVideo is { SecondHeight: 2160, SecondLevel: 23 } &&
                main.DiagnosticEmbedded.MediumFlowHeight == 864 &&
                main.DiagnosticEmbedded.Repair.HasFlag(FrameRepair.Subtitles) &&
                (main.DiagnosticEmbedded.Repair & FrameRepair.HudMask) == FrameRepair.HudBottomLeft,
                "HUD and second pass settings did not round-trip.");
            Require(main.DiagnosticEmbedded.EffectStrength == .75f &&
                main.DiagnosticAiVideo is { Model: VideoModel.Streaming, Level: 23, Prescale: 75, OutputHeight: 4320 } &&
                main.AiVideoQuality.Visibility == Visibility.Collapsed, "Streaming quality did not round-trip.");
            main.AiModel.SelectedIndex = (int)VideoModel.Deblur;
            Require(main.AiVideoResolution.Visibility == Visibility.Collapsed && main.AiInputOptions.Visibility == Visibility.Collapsed &&
                main.DiagnosticAiVideo.Target(1280,720,2560,1440) == (1280,720), "Deblur did not preserve native dimensions.");
            main.DiagnosticApplySettingsJson(legacy);
            main.DiagnosticSelectUpscaler(PreviewUpscaler.Dlaa);
            Require(main.DlaaResolutionControls.IsVisible && !main.DlssResolutionControls.IsVisible &&
                main.DlaaTarget.SelectedIndex == 0, "DLAA resolution did not default to Native.");
            main.DlaaTarget.SelectedIndex = 3;
            main.DiagnosticSelectUpscaler(PreviewUpscaler.Dlss);
            main.ModelGroup.IsExpanded = true;
            main.UpdateLayout();
            Require(main.DlssTarget.IsVisible && main.DlssModel.IsVisible && main.DlssPrescale.IsVisible,
                "DLSS target or model options are inaccessible.");
            main.DlssTarget.SelectedIndex = 2;
            main.DlssPrescale.SelectedValue = 73;
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Vfg2x);
            main.MotionGroup.IsExpanded = true;
            main.UpdateLayout();
            main.ReduceFlicker.IsChecked = true;
            main.RepairBorders.IsChecked = true;
            var targets = main.DiagnosticSettingsJson;
            main.DiagnosticApplySettingsJson(legacy);
            main.DiagnosticApplySettingsJson(targets);
            Require(main.DlssResolutionControls.IsVisible && !main.DlaaResolutionControls.IsVisible &&
                main.DiagnosticEmbedded.Dlss is { Target: 2, DlaaTarget: 3, Prescale: 73 }, "DLSS and DLAA targets failed to round-trip.");
            Require(main.FrameRepairOptions.IsVisible && main.DiagnosticEmbedded.Repair ==
                (FrameRepair.Refine | FrameRepair.Borders | FrameRepair.Flicker), "Neural repair choices failed to round-trip.");
            main.DiagnosticSelectFrameGeneration(FrameGenerationMode.Off);
            Require(!main.FrameRepairOptions.IsVisible, "Neural options remained visible in standard mode.");
            main.DiagnosticSelectUpscaler(PreviewUpscaler.Enhanced); string saved = main.DiagnosticSettingsJson;
            using (var json = JsonDocument.Parse(saved)) Require(json.RootElement.GetProperty("Upscaling").GetInt32() == 1, "Enhanced preference was not serialized.");
            main.DiagnosticSelectUpscaler(PreviewUpscaler.Standard); main.DiagnosticApplySettingsJson(saved);
            Require(main.DiagnosticUpscaler == PreviewUpscaler.Enhanced && main.DiagnosticEmbedded.Upscaler == PreviewUpscaler.Enhanced, "Saved enhanced preference did not restore to the preview host.");
            main.DiagnosticPrepareInput(); await main.DiagnosticConnectFullscreen();
            await Wait(() => main.DiagnosticPreview?.EnhancedUpscalingActive == true);
            Require(main.DiagnosticPreview!.Upscaler == PreviewUpscaler.Enhanced, "New fullscreen host ignored the upscaling preference.");
            main.DlaaTarget.SelectedIndex = 4;
            Require(main.DiagnosticPreview.Dlss.DlaaTarget == 4 && main.DiagnosticEmbedded.Dlss.DlaaTarget == 4,
                "Changing DLAA size did not reach both preview hosts.");
            main.DiagnosticSelectUpscaler(PreviewUpscaler.Standard);
            await Wait(() => main.DiagnosticPreview?.EnhancedUpscalingActive == false);
            Require(main.DiagnosticEmbedded.Upscaler == PreviewUpscaler.Standard, "Changing fullscreen upscaling did not update the retained windowed host.");
            await main.DiagnosticWindowed(); main.DiagnosticSelectUpscaler(PreviewUpscaler.Enhanced);
            await Wait(() => main.DiagnosticPreview?.EnhancedUpscalingActive == true);
            for (int cycle = 0; cycle < 3; cycle++)
            {
                await main.DiagnosticFullscreen(); await Wait(() => main.DiagnosticPreview?.EnhancedUpscalingActive == true);
                await main.DiagnosticWindowed(); await Wait(() => main.DiagnosticPreview?.EnhancedUpscalingActive == true);
            }
            await Dispatcher.Yield(DispatcherPriority.Render); main.UpdateLayout();
            var screenshot = new RenderTargetBitmap((int)Math.Ceiling(main.ActualWidth), (int)Math.Ceiling(main.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            screenshot.Render(main);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(screenshot));
            using (var stream = File.Create(Path.Combine(folder, "interface.png"))) encoder.Save(stream);
            await main.DiagnosticDisconnect(); Require(!main.DiagnosticConnected && !main.DiagnosticBusy, "Disconnect failed while enhanced upscaling was active.");
            return new() { ["legacySettingsDefaultToStandard"] = "pass", ["enhancedSettingsRoundTrip"] = "pass", ["liveUpscalingModeSwitch"] = "pass", ["fullscreenUpscalingRoundTrips"] = 3, ["disconnectWhileUpscaling"] = "pass" };
        }
        finally { await main.DiagnosticClose().WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    internal static void SavePng(string path, byte[] pixels, int width, int height)
    {
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image)); using var stream = File.Create(path); encoder.Save(stream);
    }
    static void SaveCrop(string path, byte[] pixels, int strideWidth, int x, int y, int width, int height)
    {
        var crop = new byte[width * height * 4];
        for (int row = 0; row < height; row++) Array.Copy(pixels, ((y + row) * strideWidth + x) * 4, crop, row * width * 4, width * 4);
        SavePng(path, crop, width, height);
    }
    internal static unsafe Packet Scene(int height = 1080)
    {
        int width = height * 16 / 9;
        var frame = new Packet(width * height * 4, false, width, height);
        fixed (byte* data = frame.Bytes)
        {
            using var bitmap = new Drawing.Bitmap(width, height, width * 4, Drawing.Imaging.PixelFormat.Format32bppArgb, (nint)data);
            using var graphics = Drawing.Graphics.FromImage(bitmap); graphics.Clear(Drawing.Color.FromArgb(20, 29, 44));
            if (height != 1080) graphics.ScaleTransform(height / 1080f, height / 1080f);
            graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var green = new Drawing.SolidBrush(Drawing.Color.FromArgb(186, 242, 121));
            using var white = new Drawing.SolidBrush(Drawing.Color.FromArgb(230, 237, 245));
            using var font = new Drawing.Font("Segoe UI", 28, Drawing.FontStyle.Bold);
            using var small = new Drawing.Font("Segoe UI", 15);
            graphics.DrawString("XENO / IMAGE UPSCALING", font, white, 72, 72);
            graphics.DrawString("1080p input  |  Edges, text and fine detail", small, green, 74, 128);
            using var grid = new Drawing.Pen(Drawing.Color.FromArgb(60, 86, 108), 1);
            using var contour = new Drawing.Pen(Drawing.Color.FromArgb(186, 242, 121), 2);
            for (int x = 0; x < 1920; x += 28) graphics.DrawLine(grid, 960, 340, x, 1080);
            for (int y = 420; y < 1080; y += 33) graphics.DrawLine(grid, 0, y, 1920, y);
            for (int i = 0; i < 8; i++) graphics.DrawEllipse(contour, 220 + i * 21, 280 + i * 13, 380 - i * 22, 380 - i * 22);
            graphics.DrawLines(contour, new[] { new Drawing.Point(920, 740), new Drawing.Point(1250, 280), new Drawing.Point(1460, 700), new Drawing.Point(1740, 370) });
            graphics.DrawString("1440p / 4K preview", font, white, 1030, 790);
        }
        return frame;
    }
}
