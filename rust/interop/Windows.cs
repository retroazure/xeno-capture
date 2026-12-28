using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [DllImport(Library)] internal static extern SafeWaitHandle xeno_timer(out int error);
    [DllImport(Library)] internal static extern int xeno_wait(SafeWaitHandle signal, SafeWaitHandle timer, long deadline, double tickScale, int precise);
    [DllImport(Library)] internal static extern SafeFileHandle xeno_power_start(out int error);
    [DllImport(Library)] internal static extern void xeno_power_clear(SafeFileHandle request);
    [DllImport(Library, CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern double xeno_refresh_rate(nint window, string? name);
    [DllImport(Library)] internal static extern float xeno_scale(long elapsed);
    [DllImport(Library)] internal static extern long xeno_next_pose(long now, long interval, long previous, ref long paused);
    [DllImport(Library)] internal static extern void xeno_viewport(Rectangle area, int width, int height, void* output);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Pose(Rectangle Window, Rectangle Clip, int Diameter, int Complete);
    [DllImport(Library)] internal static extern Pose xeno_dock(Rectangle window, Rectangle start, Rectangle target, int diameter, int stationary, long elapsed);
}

internal sealed class FrameDeadlineWaiter : IDisposable
{
    readonly SafeWaitHandle timer;
    readonly AutoResetEvent signal;
    internal FrameDeadlineWaiter(AutoResetEvent signal)
    {
        this.signal = signal;
        timer = RustCore.xeno_timer(out int error);
        if (!timer.IsInvalid) return;
        timer.Dispose();
        throw new Win32Exception(error);
    }
    internal void WaitUntil(long deadline, bool precise = false)
    {
        int error = RustCore.xeno_wait(signal.SafeWaitHandle, timer, deadline, 10_000_000.0 / Stopwatch.Frequency, precise ? 1 : 0);
        if (error != 0) throw new Win32Exception(error);
    }
    public void Dispose() => timer.Dispose();
}

internal static class DisplayTiming
{
    internal static double RefreshRateForDevice(string device) => RustCore.xeno_refresh_rate(0, device);
    internal static double RefreshRate(nint window) => RustCore.xeno_refresh_rate(window, null);
}

internal sealed class CapturePowerRequest : IDisposable
{
    SafeFileHandle? handle;
    static int activeRequests;
    internal static int ActiveRequests => Volatile.Read(ref activeRequests);
    internal bool Active => handle is { IsClosed: false, IsInvalid: false };
    internal CapturePowerRequest()
    {
        handle = RustCore.xeno_power_start(out int error);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new Win32Exception(error, "Windows could not keep the capture display awake.");
        }
        Interlocked.Increment(ref activeRequests);
    }
    public void Dispose()
    {
        var request = Interlocked.Exchange(ref handle, null);
        if (request == null) return;
        using (request) RustCore.xeno_power_clear(request);
        Interlocked.Decrement(ref activeRequests);
    }
}
