using System.Runtime.InteropServices;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Surface
    {
        internal nint Texture, View, Attachment;
    }
    [DllImport(Library)] internal static extern int xeno_device(out nint device, out nint context);
    [DllImport(Library)] internal static extern int xeno_surface(nint device, in D3DPreview.TextureDesc desc, int views, out Surface resource);
    [DllImport(Library)] internal static extern int xeno_view(nint device, nint texture, out nint view);
    [DllImport(Library)] static extern int xeno_readback(nint context, nint staging, byte* pixels, int length);

    internal static void CopyStaging(Com context, Com staging, byte[] output)
    {
        fixed (byte* bytes = output)
            Native.Hr(xeno_readback(context.P, staging.P, bytes, output.Length));
    }
}
