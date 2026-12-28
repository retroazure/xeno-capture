using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

internal static class FormatDiagnostics
{
    internal static void VerifyDefaults()
    {
        var nv = new VideoMode(0, 1920, 1080, 60, 1, Keys.Nv12);
        var jpeg = nv with { Index = 1, Subtype = Keys.Mjpg };
        var packed = nv with { Index = 2, Subtype = Keys.Yuy2 };
        var fractional = packed with { Numerator = 60000, Denominator = 1001 };
        if (VideoMode.Preferred([]) != null ||
            VideoMode.Preferred([nv, jpeg, packed]) != packed ||
            VideoMode.Preferred([jpeg, nv, fractional]) != fractional ||
            VideoMode.Preferred([jpeg, packed with { Numerator = 30 }]) != jpeg ||
            VideoMode.Preferred([nv, packed with { Width = 1280, Height = 720 }]) != nv ||
            VideoMode.Preferred([jpeg]) != jpeg || VideoMode.Preferred([nv]) != nv)
            throw new InvalidOperationException("The default capture mode changed unexpectedly.");
    }

    // Explicit, video-only diagnostic. Never substitute the first webcam.
    // Only format metadata, frame counters and failure codes leave this method.
    internal static async Task<object> Ripsaw()
    {
        var cards = (await Task.Run(() => CaptureDevices.List(false)))
            .Where(d => d.Name.Contains("Ripsaw", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (cards.Length != 1) throw new InvalidOperationException("Expected one Ripsaw video input.");
        var modes = await Task.Run(() => CaptureDevices.Modes(cards[0]));
        var checks = new List<object>();
        bool passed = true;
        foreach (var subtype in new[] { Keys.Mjpg, Keys.Yuy2 })
        {
            var mode = modes.FirstOrDefault(m => m.Subtype == subtype && m.Width == 1920 && m.Height == 1080 && m.Fps <= 61)
                ?? modes.FirstOrDefault(m => m.Subtype == subtype);
            if (mode == null) continue;

            var stream = new CaptureStream(cards[0], mode, nativeVideo: true);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int count = 0;
            long first = 0, last = 0;
            string stage = "start";
            string? error = null;
            stream.Progress += step => stage = step;
            stream.Failed += ex => done.TrySetException(ex);
            stream.Data += frame =>
            {
                if (frame.Audio || frame.Width != mode.Width || frame.Height != mode.Height)
                    done.TrySetException(new InvalidOperationException("Unexpected output dimensions."));
                else
                {
                    if (count++ == 0) first = Clock.Now;
                    last = Clock.Now;
                    if (count >= 120) done.TrySetResult();
                }
            };
            try
            {
                await stream.Start().WaitAsync(TimeSpan.FromSeconds(6));
                await done.Task.WaitAsync(TimeSpan.FromSeconds(6));
            }
            catch (Exception ex) { error = $"{ex.GetType().Name} 0x{ex.HResult:X8}"; }
            finally { await stream.Stop(); }
            double fps = last > first ? (count - 1) * 10_000_000.0 / (last - first) : 0;
            if (error != null || count < 120) passed = false;
            checks.Add(new { input = mode.ToString(), output = stream.Layout.ToString(), count, fps, stage, error });
        }
        return new { preferred = VideoMode.Preferred(modes)?.ToString(), checks, passed = passed && checks.Count == 2 };
    }
}
