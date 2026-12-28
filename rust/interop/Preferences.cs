using System.IO;
using System.Runtime.InteropServices;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [DllImport(Library)]
    static extern int xeno_load_settings(char* current, int length, char* legacy, int legacyLength, byte* data, int bytes);
    [DllImport(Library)]
    static extern int xeno_save_settings(char* current, int length, char* temporary, int temporaryLength, byte* data, int bytes);

    internal static Stream LoadSettings(string current, string legacy)
    {
        var bytes = new byte[64 * 1024 + 1];
        fixed (char* a = current, b = legacy)
        fixed (byte* data = bytes)
        {
            int length = xeno_load_settings(a, current.Length, b, legacy.Length, data, bytes.Length);
            if ((uint)length >= bytes.Length) throw new IOException("Unable to read preferences.");
            return new MemoryStream(bytes, 0, length, writable: false);
        }
    }

    internal static void SaveSettings(string current, byte[] bytes)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(current)!, Path.GetRandomFileName());
        fixed (char* a = current, b = temporary)
        fixed (byte* data = bytes)
        {
            if (xeno_save_settings(a, current.Length, b, temporary.Length, data, bytes.Length) == 0)
                throw new IOException("Unable to write preferences.");
        }
    }
}
