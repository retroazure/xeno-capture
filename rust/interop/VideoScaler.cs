using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    internal sealed class Scaler : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Scaler() : base(true) { }
        protected override bool ReleaseHandle() { xeno_scaler_free(handle); return true; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct ScaleImage(nint Data, int Length, int Width, int Height);
    [DllImport(Library)] internal static extern Scaler xeno_scaler();
    [DllImport(Library)] static extern void xeno_scaler_free(nint scaler);
    [DllImport(Library)] internal static extern int xeno_cpu_resize(Scaler scaler, ScaleImage source, ScaleImage target);
}

internal sealed class VideoScaler : IDisposable
{
    readonly RustCore.Scaler scaler;
    readonly byte[] result;
    readonly int width, height;

    internal VideoScaler(RecordingOptions options)
    {
        width = options.Width;
        height = options.Height;
        result = new byte[checked(width * height * 4)];
        scaler = RustCore.xeno_scaler();
        if (scaler.IsInvalid) throw new InvalidOperationException("The Windows recording scaler could not start.");
    }

    internal unsafe ReadOnlySpan<byte> Resize(Packet packet)
    {
        if (packet.Layout != PixelLayout.Bgr32)
            throw new ArgumentException("Expected 32-bit BGR pixels.", nameof(packet));
        fixed (byte* source = packet.Bytes, target = result)
        {
            Native.Hr(RustCore.xeno_cpu_resize(scaler,
                new((nint)source, packet.Length, packet.Width, packet.Height),
                new((nint)target, result.Length, width, height)));
        }
        return result;
    }
    public void Dispose() => scaler.Dispose();
}
