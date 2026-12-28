using System;
using System.Runtime.InteropServices;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [DllImport(Library)] internal static extern int xeno_mmcss_count(int failures);
    [DllImport(Library, CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint xeno_mmcss_enter(string task, out uint owner);
    [DllImport(Library)] internal static extern int xeno_mmcss_exit(nint handle, uint owner);
}

// No finalizer. MMCSS can only be reverted by the registered worker.
internal sealed class MultimediaScheduling : IDisposable
{
    readonly uint owner;
    nint handle;
    internal static int ActiveRegistrations => RustCore.xeno_mmcss_count(0);
    internal static int FailedReverts => RustCore.xeno_mmcss_count(1);
    internal bool Registered => handle != 0;
    MultimediaScheduling(string task) => handle = RustCore.xeno_mmcss_enter(task, out owner);
    internal static MultimediaScheduling Enter(string task) => new(task);

    public void Dispose()
    {
        if (handle == 0) return;
        if (RustCore.xeno_mmcss_exit(handle, owner) == 0)
            throw new InvalidOperationException("Multimedia scheduling must be released by its worker thread.");
        handle = 0;
    }
}
