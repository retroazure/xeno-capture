using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

namespace XenoCapture.UI;

// WINDOWPLACEMENT preserves the restore rectangle of a maximized window and
// keeps workspace coordinates separate from physical monitor coordinates.
[StructLayout(LayoutKind.Sequential)]
internal struct WindowPlacement
{
    uint length, flags, showCmd;
    int minX, minY, maxX, maxY;
    int left, top, right, bottom;

    internal static WindowPlacement Capture(nint hwnd)
    {
        var saved = new WindowPlacement { length = (uint)Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(hwnd, ref saved)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return saved;
    }

    internal readonly void Restore(nint hwnd, bool minimized)
    {
        var saved = this;
        if (minimized)
        {
            if (saved.showCmd == 3) saved.flags |= 2; // WPF_RESTORETOMAXIMIZED
            saved.showCmd = 7; // SW_SHOWMINNOACTIVE
        }
        else if (saved.showCmd == 1) saved.showCmd = 4; // SW_SHOWNOACTIVATE
        if (!SetWindowPlacement(hwnd, ref saved)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static void Position(nint hwnd, Rectangle bounds)
    {
        if (!TryPosition(hwnd, bounds)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static bool TryPosition(nint hwnd, Rectangle bounds)
    {
        const uint keepOrderAndFocus = 0x0214; // NOOWNERZORDER | NOACTIVATE | NOZORDER
        return SetWindowPos(hwnd, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, keepOrderAndFocus);
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement saved);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWindowPlacement(nint hwnd, ref WindowPlacement saved);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
