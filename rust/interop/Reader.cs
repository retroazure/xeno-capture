using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace XenoCapture.Engine;

internal static partial class RustCore
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct InputFormat
    {
        internal int Width, Height, Stride, Numerator, Denominator, FullRange, Bt601, SampleRate, Channels;
    }
    [DllImport(Library)] internal static extern int xeno_open_reader(nint source, nint callback, ReaderProcessing processing, out nint reader);
    [DllImport(Library)] internal static extern int xeno_select_stream(nint reader, uint stream, int nativeIndex);
    [DllImport(Library)] internal static extern int xeno_convert(nint reader, uint stream);
    [DllImport(Library)] internal static extern int xeno_format(nint reader, uint stream, PixelLayout layout, out InputFormat format);

    [StructLayout(LayoutKind.Sequential)]
    internal struct LockedSample
    {
        internal nint Buffer, Data;
        internal uint Length;
    }
    [DllImport(Library)] internal static extern int xeno_lock_sample(nint sample, out LockedSample view);
    [DllImport(Library)] internal static extern void xeno_unlock_sample(ref LockedSample view);
    [DllImport(Library)] internal static extern int xeno_callback(out nint callback);
    [DllImport(Library)] internal static extern int xeno_read(nint callback, nint reader, uint stream,
        SafeWaitHandle cancel, out uint flags, out long time, out nint sample);
    [DllImport(Library)] internal static extern void xeno_flush(nint callback, nint reader, uint stream);
}

// One owned reference on the capture MTA. Media Foundation owns independent
// references through the reader attributes and any outstanding callbacks.
internal sealed class SourceReaderCallback : IDisposable
{
    static readonly Guid AsyncCallback = new("1e3dbeac-bb43-4c35-b507-cd644464c965");
    readonly Com owner;
    readonly CancellationToken cancellation;
    readonly SafeWaitHandle cancel;

    internal SourceReaderCallback(CancellationToken cancellation)
    {
        this.cancellation = cancellation;
        cancel = cancellation.WaitHandle.SafeWaitHandle;
        Native.Hr(RustCore.xeno_callback(out var pointer));
        owner = new(pointer);
    }

    internal void Attach(Com attributes) => attributes.SetUnknown(AsyncCallback, owner.P);
    internal Com Open(Com source, ReaderProcessing processing)
    {
        Native.Hr(RustCore.xeno_open_reader(source.P, owner.P, processing, out var reader));
        return new(reader);
    }
    internal Com? Read(Com reader, uint stream, out uint flags, out long time)
    {
        cancellation.ThrowIfCancellationRequested();
        int status = RustCore.xeno_read(owner.P, reader.P, stream, cancel, out flags, out time, out var sample);
        if (cancellation.IsCancellationRequested)
        {
            if (sample != 0) Marshal.Release(sample);
            cancellation.ThrowIfCancellationRequested();
        }
        Native.Hr(status);
        return sample == 0 ? null : new Com(sample);
    }
    internal void FlushPending(Com reader, uint stream) => RustCore.xeno_flush(owner.P, reader.P, stream);
    public void Dispose() => owner.Dispose();
}
