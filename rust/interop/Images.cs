using System;
using System.Runtime.InteropServices;
using System.Threading;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [StructLayout(LayoutKind.Sequential, Size = 2776)]
    internal struct Tracker { }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct Frame(byte* bytes, Packet packet)
    {
        readonly byte* data = bytes;
        readonly int length = packet.Length, width = packet.Width, height = packet.Height;
        readonly PixelLayout layout = packet.Layout;
    }
    [DllImport(Library)] internal static extern int xeno_cadence(ref Tracker state, in Frame frame, long time, long duration);
    [DllImport(Library)] internal static extern CameraPan xeno_pan(in Frame a, in Frame b);
    [DllImport(Library)] internal static extern CameraPan xeno_warp_pan(in Frame a, in Frame b);
    [DllImport(Library)] static extern int xeno_same(in Frame a, in Frame b);
    [DllImport(Library)] internal static extern int xeno_cut(in Frame a, in Frame b);
    [DllImport(Library)] internal static extern int xeno_estimate(in Frame frame, int probe);
    [DllImport(Library)] internal static extern void xeno_resolution(ref SmartResolution state, in Frame frame);
    [DllImport(Library)] internal static extern int xeno_bgra(in Frame frame, byte* output, int len, int full, int bt601);

    internal static bool SamePixels(Packet a, Packet b)
    {
        fixed (byte* first = a.Bytes, second = b.Bytes)
            return xeno_same(new(first, a), new(second, b)) != 0;
    }
}

internal enum DuplicateMode { Off, Automatic, HalfRate, OriginalsOnly }

internal sealed class FrameCadenceTracker
{
    RustCore.Tracker state;
    int ratio = 1;
    internal long Period(long capturePeriod) => capturePeriod * Volatile.Read(ref ratio);
    internal void Reset()
    {
        state = default;
        Volatile.Write(ref ratio, 1);
    }
    internal unsafe void Observe(Packet frame)
    {
        fixed (byte* data = frame.Bytes)
            Volatile.Write(ref ratio, RustCore.xeno_cadence(ref state, new(data, frame), frame.Time, frame.Duration));
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct CameraPan(int X, int Y)
{
    internal static unsafe CameraPan Detect(Packet? before, Packet after, bool warp = false)
    {
        if (before == null || before.FullRange != after.FullRange || before.Bt601 != after.Bt601) return default;
        fixed (byte* a = before.Bytes, b = after.Bytes)
            return warp ? RustCore.xeno_warp_pan(new(a, before), new(b, after))
                : RustCore.xeno_pan(new(a, before), new(b, after));
    }
}

[StructLayout(LayoutKind.Explicit, Size = 28)]
internal struct SmartResolution
{
    [FieldOffset(24)] int height;
    internal readonly int Height => height;
    internal unsafe void Observe(Packet frame)
    {
        fixed (byte* data = frame.Bytes) RustCore.xeno_resolution(ref this, new(data, frame));
    }
    internal static unsafe int Estimate(Packet frame, int probe)
    {
        fixed (byte* data = frame.Bytes) return RustCore.xeno_estimate(new(data, frame), probe);
    }
}

internal static class PixelConversion
{
    public static unsafe Packet ToBgra(Packet input)
    {
        input.ValidateVideoBuffer();
        if (input.Layout == PixelLayout.Bgr32) return input.Retain();
        var output = new Packet(checked(input.Width * input.Height * 4), false, input.Width, input.Height)
            { Time = input.Time, Duration = input.Duration, VideoRate = input.VideoRate };
        try
        {
            fixed (byte* src = input.Bytes, dst = output.Bytes)
                if (RustCore.xeno_bgra(new(src, input), dst, output.Length, input.FullRange ? 1 : 0, input.Bt601 ? 1 : 0) != 1)
                    throw new ArgumentException("Invalid input to BGRA conversion.");
            return output;
        }
        catch { output.Dispose(); throw; }
    }
}
