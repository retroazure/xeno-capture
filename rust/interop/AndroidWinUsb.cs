using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    internal sealed class UsbDevice : SafeHandleZeroOrMinusOneIsInvalid
    {
        public UsbDevice() : base(true) { }
        protected override bool ReleaseHandle() { xeno_android_free(handle); return true; }
    }

    [DllImport(Library)] internal static extern int xeno_android_open(out UsbDevice device);
    [DllImport(Library)] internal static extern int xeno_android_read(UsbDevice device, byte* bytes, int length, out int transferred);
    [DllImport(Library)] internal static extern int xeno_android_write(UsbDevice device, byte* bytes, int length);
    [DllImport(Library)] internal static extern void xeno_android_abort(UsbDevice device);
    [DllImport(Library)] static extern void xeno_android_free(nint device);
}

// The USB connection owns the SafeHandle until its reader and writer exit.
// Each P/Invoke independently borrows it for the duration of a transfer.
internal sealed unsafe class AndroidWinUsb : IAndroidUsb
{
    readonly RustCore.UsbDevice device;
    AndroidWinUsb(RustCore.UsbDevice device) => this.device = device;

    internal static AndroidWinUsb? Find()
    {
        int result = RustCore.xeno_android_open(out var device);
        if (result == 1 && !device.IsInvalid) return new(device);
        device.Dispose();
        if (result < 0) throw new InvalidOperationException("Disconnect other Android USB devices and try again.");
        return null;
    }

    public void ReadExactly(Span<byte> destination, CancellationToken token)
    {
        while (!destination.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            fixed (byte* bytes = destination)
            {
                int error = RustCore.xeno_android_read(device, bytes, destination.Length, out int received);
                if (error != 0) throw new IOException("The Android USB read failed.", new Win32Exception(error));
                // A zero length transfer or timeout is a cancellation point.
                destination = destination[received..];
            }
        }
    }

    public void Write(ReadOnlySpan<byte> data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        fixed (byte* bytes = data)
            if (RustCore.xeno_android_write(device, bytes, data.Length) == 0)
                throw new IOException("The Android USB write failed.");
    }

    public void Abort() => RustCore.xeno_android_abort(device);
    public void Dispose() => device.Dispose();
}
