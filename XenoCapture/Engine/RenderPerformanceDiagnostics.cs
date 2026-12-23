using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;

namespace XenoCapture.Engine;
internal static class RenderPerformanceDiagnostics
{
    public static Dictionary<string, object> Run()
    {
        using var apartment = new Apartment();
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--compare-frames") >= 0)
            return new() { ["comparisons"] = CompareFrames(), ["result"] = "PASS" };
        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--ai-fit-benchmark") >= 0)
            return new() { ["cases"] = CompareAiReduction(), ["result"] = "PASS" };

        if (Array.IndexOf(Environment.GetCommandLineArgs(), "--fullscreen-enlargement") >= 0)
            return new() { ["cases"] = MeasureFullscreenEnlargement(), ["result"] = "PASS" };

        var construction = new List<double>();
        for (int i = 0; i < 8; i++)
        {
            var clock = Stopwatch.StartNew(); using var renderer = new D3DPreview(0, 640, 360);
            construction.Add(clock.Elapsed.TotalMilliseconds);
        }
        var cases = new List<Dictionary<string, object>>();
        foreach (var layout in new[] { PixelLayout.Bgr32, PixelLayout.Nv12, PixelLayout.Yuy2 })
        foreach (int outputHeight in new[] { 1080, 2160 })
        {
            int outputWidth = outputHeight * 16 / 9;
            using var frame = Pattern(1920, 1080, layout);
            using var renderer = new D3DPreview(0, outputWidth, outputHeight);
            for (int i = 0; i < 60; i++) renderer.Draw(frame, .35); renderer.Readback();
            var batches = new List<double>(); var submissions = new List<double>();
            for (int batch = 0; batch < 7; batch++)
            {
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < 120; i++) { renderer.Draw(frame, .35); submissions.Add(renderer.LastUploadDrawMs); }
                renderer.Readback(); batches.Add(clock.Elapsed.TotalMilliseconds / 120);
            }
            submissions.Sort(); batches.Sort();
            cases.Add(new() { ["layout"] = layout.ToString(), ["output"] = $"{outputWidth}x{outputHeight}",
                ["medianBatchMsPerFrame"] = batches[batches.Count / 2], ["meanBatchMsPerFrame"] = batches.Average(),
                ["cpuSubmissionP95Ms"] = submissions[(int)((submissions.Count - 1) * .95)],
                ["cpuSubmissionP99Ms"] = submissions[(int)((submissions.Count - 1) * .99)],
                ["constantUploads"] = renderer.ConstantUploads, ["targetClears"] = renderer.TargetClears, ["pixelSha256"] = Convert.ToHexString(SHA256.HashData(renderer.Readback())) });
        }
        // The same renderer must update its constants when any setting changes,
        // and clear letterbox bars after different source/output dimensions.
        var states = new List<string>();
        using (var renderer = new D3DPreview(0, 640, 480))
        {
            foreach (var layout in new[] { PixelLayout.Nv12, PixelLayout.Bgr32, PixelLayout.Nv12 })
            using (var frame = Pattern(320, 180, layout))
            foreach (bool full in new[] { false, true })
            foreach (bool bt601 in new[] { false, true })
            foreach (double sharpness in new[] { 0.0, .35, 1.0 })
            {
                frame.FullRange = full; frame.Bt601 = bt601;
                renderer.Draw(frame, sharpness); states.Add(Convert.ToHexString(SHA256.HashData(renderer.Readback())));
            }
            renderer.Resize(640, 360);
            using var fullFrame = Pattern(320, 180, PixelLayout.Nv12); renderer.Draw(fullFrame, .35);
            states.Add(Convert.ToHexString(SHA256.HashData(renderer.Readback())));
            renderer.Resize(800, 450); renderer.Draw(fullFrame, .35);
            states.Add(Convert.ToHexString(SHA256.HashData(renderer.Readback())));
        }
        return new() { ["previewShadersPrecompiled"] = true, ["rendererConstructionMs"] = construction, ["warmConstructionMeanMs"] = construction.Skip(1).Average(),
            ["cases"] = cases, ["performancePreview"] = ComparePreviewFilters(),
            ["settingTransitionPixelHashes"] = states, ["framesPerWorkload"] = 840,
            ["batchTimingIncludesFinalGpuReadback"] = true, ["measuresMonitorPresentation"] = false,
            ["captureHardware"] = "not exercised", ["result"] = "PASS" };
    }
    static object CompareFrames()
    {
        var samples = new List<object>();
        foreach (var layout in new[] { PixelLayout.Nv12, PixelLayout.Bgr32 })
        foreach (int height in new[] { 1080, 2160 })
        {
            int width = height * 16 / 9;
            using var a = Pattern(width, height, layout);
            using var b = Pattern(width, height, layout);
            a.Bytes.AsSpan(0, a.Length).CopyTo(b.Bytes);
            int stride = width * (layout == PixelLayout.Nv12 ? 1 : 4);
            foreach (var scene in new[] { "pan", "letterbox", "last byte", "identical" })
            {
                int start = scene switch
                {
                    "pan" => 0,
                    "letterbox" => height / 5 * stride,
                    "last byte" => a.Length - 1,
                    _ => a.Length
                };
                for (int i = start; i < a.Length; i += 29) b.Bytes[i] ^= 1;
                bool equal = start == a.Length;
                double Time(bool probe)
                {
                    int count = 0;
                    var clock = Stopwatch.StartNew();
                    do
                    {
                        bool same = probe ? a.IsExactVideoRepeatOf(b)
                            : a.Bytes.AsSpan(0, a.Length).SequenceEqual(b.Bytes.AsSpan(0, b.Length));
                        if (same != equal) throw new InvalidOperationException("Incorrect frame comparison.");
                        count++;
                    } while (clock.ElapsedMilliseconds < 40);
                    return clock.Elapsed.TotalMicroseconds / count;
                }
                double[] linear = new double[5], checkedFrames = new double[5];
                for (int i = 0; i < linear.Length; i++)
                {
                    if (i % 2 == 0) linear[i] = Time(false);
                    checkedFrames[i] = Time(true);
                    if (i % 2 != 0) linear[i] = Time(false);
                }
                Array.Sort(linear);
                Array.Sort(checkedFrames);
                samples.Add(new { format = layout.ToString(), height, scene, linearUs = linear[2], packetUs = checkedFrames[2] });
                a.Bytes.AsSpan(0, a.Length).CopyTo(b.Bytes);
            }
        }
        return samples;
    }

    static object MeasureFullscreenEnlargement()
    {
        using var source = Pattern(1920, 1080, PixelLayout.Nv12);
        var cases = new List<object>();
        foreach (int height in new[] { 1440, 2160 })
        {
            using var renderer = new D3DPreview(0, height * 16 / 9, height)
                { RetainFullscreenOutput = true, EdgeSmoothing = true };
            renderer.Draw(source, .25);
            for (int i = 0; i < 40; i++) renderer.RedrawFullscreenMotion();
            renderer.Readback();

            var times = new List<double>();
            const int frames = 120;
            for (int batch = 0; batch < 7; batch++)
            {
                var timer = Stopwatch.StartNew();
                for (int i = 0; i < frames; i++) renderer.RedrawFullscreenMotion();
                renderer.Readback();
                times.Add(timer.Elapsed.TotalMilliseconds / frames);
            }
            cases.Add(new { height, medianMs = times.Order().ElementAt(times.Count / 2) });
        }
        return cases;
    }

    static object CompareAiReduction()
    {
        using var source = Pattern(3840, 2160, PixelLayout.Bgr32);
        var cases = new List<object>();
        foreach (int height in new[] { 1080, 1440 })
        {
            int width = height * 16 / 9;
            using var renderer = new D3DPreview(0, width, height)
                { RetainFullscreenOutput = true, DiagnosticAiResampling = true, EdgeSmoothing = true };
            // Time the final fullscreen pass on an existing 4K surface.
            // Alternating order reduces GPU clock and temperature bias.
            var genericTimes = new List<double>();
            var alignedTimes = new List<double>();
            byte[] generic = Paint(disableFastPath: true);
            byte[] aligned = Paint(disableFastPath: false);
            int maximumDelta = 0;
            long totalDelta = 0;
            for (int i = 0; i < generic.Length; i++)
            {
                int delta = Math.Abs(generic[i] - aligned[i]);
                maximumDelta = Math.Max(maximumDelta, delta);
                totalDelta += delta;
            }
            if (maximumDelta > 1)
                throw new InvalidOperationException($"Aligned {height}p reduction differs by up to {maximumDelta} channel levels.");

            for (int batch = 0; batch < 8; batch++)
            {
                bool genericFirst = batch % 2 == 0;
                Measure(genericFirst);
                Measure(!genericFirst);
            }
            cases.Add(new
            {
                width, height, maximumDelta, meanDelta = totalDelta / (double)generic.Length,
                genericMedianMs = genericTimes.Order().ElementAt(4),
                alignedMedianMs = alignedTimes.Order().ElementAt(4)
            });

            byte[] Paint(bool disableFastPath)
            {
                renderer.DiagnosticDisableFastAiReduction = disableFastPath;
                renderer.Draw(source, .35);
                return renderer.Readback();
            }

            void Measure(bool disableFastPath)
            {
                renderer.DiagnosticDisableFastAiReduction = disableFastPath;
                var timer = Stopwatch.StartNew();
                const int frames = 120;
                for (int i = 0; i < frames; i++) renderer.RedrawFullscreenMotion();
                renderer.Readback();
                (disableFastPath ? genericTimes : alignedTimes).Add(timer.Elapsed.TotalMilliseconds / frames);
            }
        }
        return cases;
    }

    static object ComparePreviewFilters()
    {
        var results = new List<object>();
        foreach (int height in new[] { 1080, 2160 })
        {
            using var frame = Pattern(1920, 1080, PixelLayout.Nv12);
            using var renderer = new D3DPreview(0, height * 16 / 9, height);
            renderer.Draw(frame, 0);
            var unfiltered = renderer.Readback();
            renderer.EdgeSmoothing = true;
            renderer.Draw(frame, .25, PreviewUpscaler.Performance);
            if (!unfiltered.AsSpan().SequenceEqual(renderer.Readback()))
                throw new InvalidOperationException("Performance preview did not preserve plain scaling and NV12 color.");

            var filtered = new List<double>();
            var performance = new List<double>();
            const int frames = 90;
            for (int batch = 0; batch < 5; batch++)
            {
                filtered.Add(Measure(PreviewUpscaler.Standard));
                performance.Add(Measure(PreviewUpscaler.Performance));
            }
            results.Add(new { outputHeight = height, filteredMedianMs = filtered.Order().ElementAt(2),
                performanceMedianMs = performance.Order().ElementAt(2), plainScalingPixelMatch = true });

            double Measure(PreviewUpscaler upscaler)
            {
                renderer.Draw(frame, .25, upscaler);
                renderer.Readback();
                var clock = Stopwatch.StartNew();
                for (int i = 0; i < frames; i++) renderer.Draw(frame, .25, upscaler);
                renderer.Readback();
                return clock.Elapsed.TotalMilliseconds / frames;
            }
        }
        return results;
    }

    static Packet Pattern(int width, int height, PixelLayout layout)
    {
        int bytes = layout == PixelLayout.Nv12 ? width * height * 3 / 2 : width * height * layout.PixelStride();
        var frame = new Packet(bytes, false, width, height, layout);
        if (layout == PixelLayout.Yuy2)
        {
            for (int i = 0; i < frame.Length; i += 2)
            {
                frame.Bytes[i] = (byte)(16 + (i / 2 % width * 31 + i / 2 / width * 17) % 220);
                frame.Bytes[i + 1] = (byte)(90 + i % 57);
            }
            return frame;
        }
        if (layout == PixelLayout.Nv12)
        {
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) frame.Bytes[y * width + x] = (byte)(16 + (x * 31 + y * 17) % 220);
            for (int i = width * height; i < frame.Length; i += 2) { frame.Bytes[i] = (byte)(90 + i % 57); frame.Bytes[i + 1] = (byte)(90 + i % 71); }
        }
        else for (int i = 0; i < frame.Length; i += 4) { frame.Bytes[i] = (byte)(i % 251); frame.Bytes[i + 1] = (byte)(i / 7 % 251); frame.Bytes[i + 2] = (byte)(i / 13 % 251); frame.Bytes[i + 3] = 255; }
        return frame;
    }
}
