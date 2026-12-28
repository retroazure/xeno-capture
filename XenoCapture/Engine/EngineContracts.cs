using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using XenoCapture.UI;

namespace XenoCapture.Engine;

// Run unchanged against both implementations. Report only hashes of synthetic
// values, independent of GPU, display, current preferences and wall clock.
internal static class EngineContracts
{
    // Enumerate metadata only. Never activate a camera or microphone, write a
    // name, record a symbolic link or include either in a failure message.
    internal static object Inputs()
    {
        int Count(bool audio)
        {
            var devices = CaptureDevices.List(audio);
            using var usage = MediaFoundationUsage.Enter();
            using var apartment = new Apartment();
            using var attrs = Native.Attributes();
            attrs.Guid(Keys.SourceType, audio ? Keys.AudioSource : Keys.VideoSource);
            if (!devices.SequenceEqual(CaptureDevices.ManagedDevices(attrs, audio)))
                throw new InvalidOperationException("Input enumeration changed between scans.");
            return devices.Count;
        }
        return new { video = Count(false), audio = Count(true), result = "PASS" };
    }

    internal static object Run()
    {
        FormatDiagnostics.VerifyDefaults();
        AndroidUsbDiagnostics.VerifyHelperPolicy();
        var results = new Dictionary<string, string>();
        void Fixture(string name, Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true)) write(writer);
            results.Add(name, Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length))));
        }
        Fixture("choices", w =>
        {
            for (int i = -10; i < 100; ++i)
            {
                w.Write(FrameGenerationPolicy.SelectionIndex((FrameGenerationMode)i));
                w.Write((int)FrameGenerationPolicy.FromSelection(i));
                w.Write(FrameGenerationPolicy.Multiplier((FrameGenerationMode)i));
                var dlss = DlssSettings.Validate(i, i, i, i, i, i, i);
                w.Write(dlss.ToString());
                foreach (var size in new[] { (1920,1080), (1080,1920), (1280,720), (512,515) })
                {
                    w.Write(dlss.Input(size.Item1, size.Item2).ToString());
                    foreach (var dlaa in new[] { true, false })
                        w.Write(dlss.Output(size.Item1, size.Item2, 2560, 1440, dlaa).ToString());
                    foreach (int height in AiVideoSettings.Heights)
                    {
                        w.Write(AiVideoSettings.Fit(size.Item1, size.Item2, height, 1365, 800).ToString());
                        w.Write(AiVideoSettings.Validate(new(true, height, i, (VideoModel)i, i, height, i, true)).ToString());
                    }
                }
            }
        });
        Fixture("clock", w =>
        {
            var random = new Random(700);
            foreach (double hz in new[] { 59.94, 60, 120, 144, 180, 240 })
            foreach (long period in new long[] { 83333, 166666, 166833, 333333 })
            {
                FullscreenSourceCadence steady = default;
                QuantizedSourceClock device = default;
                GeneratedDisplayTiming grid = default;
                SourceFramePacing source = default;
                long last = 0, time = 0;
                for (int n = 0; n < 1800; n++)
                {
                    time += n < 900 ? period : n % 24 == 0 ? 320000 : 160000;
                    long at = time + 700000 + (n < 900 ? random.Next(-20000, 20000) : 0);
                    long due = steady.Deadline(time, period, at, hz, n % 3 != 0);
                    w.Write(due);
                    w.Write(device.Deadline(time, period, at));
                    w.Write(source.Deadline(time, period, at, hz, true));
                    w.Write(source.DisplayDeadline(time, period, at, hz, last, true) ?? -1);
                    uint tick = (uint)(at * hz / 10000000);
                    grid.Observe(tick, (long)(tick * 10000000.0 / hz), hz);
                    w.Write(grid.Release(due, period / 2, hz, last));
                    w.Write(grid.ReleaseSource(due, period, hz, last, due - at));
                    w.Write(FrameGenerationPolicy.FitDisplay(period, hz));
                    w.Write(FrameGenerationPolicy.MissedPhases(at + n * 100, at, period, n % 7 + 2));
                    last = due;
                    source = new(time, period, at);
                }
            }
        });
        Fixture("pixels", w =>
        {
            var random = new Random(321);
            foreach (var layout in Enum.GetValues<PixelLayout>())
            {
                const int width = 320, height = 180, pixels = width * height;
                int stride = layout.PixelStride(), len = layout == PixelLayout.Nv12 ? pixels * 3 / 2 : pixels * stride;
                using var a = new Packet(len, false, width, height, layout);
                using var b = new Packet(len, false, width, height, layout);
                random.NextBytes(a.Bytes.AsSpan(0, len));
                for (int flags = 0; flags < 4; flags++)
                {
                    a.Bt601 = b.Bt601 = (flags & 1) != 0;
                    a.FullRange = b.FullRange = flags >= 2;
                    using var output = PixelConversion.ToBgra(a);
                    w.Write(output.Bytes, 0, output.Length);
                    a.Bytes.AsSpan(0, len).CopyTo(b.Bytes);
                    w.Write(a.IsExactVideoRepeatOf(b));
                    int shift = 6 * stride;
                    a.Bytes.AsSpan(0, len - shift).CopyTo(b.Bytes.AsSpan(shift));
                    w.Write(a.IsExactVideoRepeatOf(b));
                    var pan = CameraPan.Detect(a, b);
                    w.Write(pan.X);
                    w.Write(pan.Y);
                }
                var tracker = new FrameCadenceTracker();
                for (int i = 0; i < 170; i++)
                {
                    a.Time = i * 166667L;
                    a.Duration = 166667;
                    a.Bytes.AsSpan(0, len).Fill((byte)(i / (i / 45 + 1) * 47));
                    tracker.Observe(a);
                    w.Write(tracker.Period(a.Duration));
                }
                foreach (int pitch in new[] { int.MinValue, -1280, 0, 320, 640, 1280, 1536 })
                foreach (uint length in new[] { 0u, (uint)len - 1, (uint)len, 300000u })
                {
                    w.Write(MediaCaptureBackend.VideoCopyLayout.TryCreate(layout, width, height, pitch, length, out var copy));
                    w.Write(copy.ToString());
                }
            }
        });
        Fixture("controls", w =>
        {
            foreach (var mode in Enum.GetValues<FrameGenerationMode>())
            foreach (var quality in Enum.GetValues<MotionQuality>())
            foreach (var motion in Enum.GetValues<DlssMotion>())
            for (int mask = 0; mask < 8; mask++)
                w.Write((uint)PlaybackChoices.Controls(mode, quality, (mask & 1) != 0,
                    (mask & 2) != 0 ? 6 : 1, (mask & 4) != 0, motion));
            foreach (int i in Enumerable.Range(-4, 42).Concat(AiVideoSettings.Heights).Append(864).Append(int.MaxValue))
            foreach (bool capped in new[] { false, true })
            {
                var options = new PlaybackChoices(i, i, i, i, i, i, i, i, i, i, i, i, i, i, i);
                w.Write(options.Rows(capped).ToString());
            }
        });
        Fixture("motion", w =>
        {
            var window = new Rectangle(0, 0, 2560, 1440);
            foreach (int x in new[] { -1821, 202 })
            {
                var dock = new FullscreenDockMotion(window, window, new(x, 118, 925, 514), 20);
                dock.Presented(1);
                for (long t = 0; t <= FullscreenMotion.Duration + 10000; t += 5511)
                {
                    w.Write(FullscreenMotion.Scale(t));
                    w.Write(dock.Sample(t + 1).ToString());
                }
            }
        });
        return results;
    }
}
