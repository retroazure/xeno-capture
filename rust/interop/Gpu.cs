using System;
using System.Runtime.InteropServices;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [DllImport(Library)] internal static extern int xeno_graphics(nint device, nint context, nint vertex, nint pixel,
        int bytes, out nint sampler, out nint constants);
    [DllImport(Library)] internal static extern int xeno_shader(nint device, int slot, byte* data, nuint bytes, out nint shader);
    [DllImport(Library)] internal static extern int xeno_upload_frame(nint context, nint image, nint chroma, byte* data,
        int length, PixelLayout layout, int width, int height);
    [DllImport(Library)] internal static extern void xeno_draw(nint context, nint clearTarget, void* viewport, nint shader, nint restore, int raw);
    [DllImport(Library)] internal static extern int xeno_output(nint device, nint hwnd, int width, int height, out nint output, out nint view);
    [DllImport(Library)] internal static extern int xeno_resize(nint output, nint device, int width, int height, out nint view);
    [DllImport(Library)] internal static extern void xeno_output_close(nint output);
    [DllImport(Library)] internal static extern int xeno_copy_output(nint output, nint context, nint destination);
    [DllImport(Library)] internal static extern int xeno_ready(nint output, nint signal, uint timeout, int endpoint, out int error);
    [DllImport(Library)] internal static extern int xeno_present(nint output, int blocking, uint sync);
    [DllImport(Library)] internal static extern int xeno_stats(nint output, out D3DPreview.DxgiFrameStatistics stats);
    [DllImport(Library)] internal static extern int xeno_present_count(nint output, out uint count);
    [DllImport(Library)] internal static extern int xeno_compute(nint context, nint shader, nint constants, nint sampler,
        void* parameters, nint* sources, nint* targets, int groupsX, int groupsY);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Vfg
    {
        internal nint Context, Session, A, B, SourceA, SourceB, Output;
        internal long RevisionA, RevisionB, Pair;
        internal int Previous, Model, Step, Multiplier;
    }
    [DllImport(Library)] internal static extern int xeno_vfg_open(nint device, nint cuda, nint cv, nint effects,
        int width, int height, int mask, out nint session, out int status);
    [DllImport(Library)] internal static extern int xeno_vfg(in Vfg request, out int status);
    [DllImport(Library)] internal static extern int xeno_sr_open(nint device, nint cuda, nint cv, nint effects,
        nint source, nint output, uint quality, out nint session, out int status);
    [DllImport(Library)] internal static extern int xeno_sr_run(nint session, out int status);
    [DllImport(Library)] internal static extern void xeno_effect_close(nint session);
}
