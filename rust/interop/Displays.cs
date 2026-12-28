using System;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using XenoCapture.Engine;
using XenoCapture.UI;
using Screen = System.Windows.Forms.Screen;

namespace XenoCapture.Engine
{
    internal static unsafe partial class RustCore
    {
        [DllImport(Library)] internal static extern int xeno_save_window(nint hwnd, out WindowPlacement saved);
        [DllImport(Library)] internal static extern int xeno_restore_window(nint hwnd, WindowPlacement saved, int minimized);
        [DllImport(Library)] internal static extern int xeno_position(nint hwnd, int x, int y, int width, int height);
        [DllImport(Library)] internal static extern int xeno_displays(DisplayInfo* displays, int capacity);
        [DllImport(Library)] internal static extern int xeno_app_display(nint hwnd, out DisplayInfo display);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct DisplayInfo
    {
        uint size;
        int left, top, right, bottom;
        fixed int work[4];
        uint flags;
        fixed ushort name[32];

        internal Display AsDisplay()
        {
            fixed (ushort* id = name)
                return new(new string((char*)id), Rectangle.FromLTRB(left, top, right, bottom), (flags & 1) != 0);
        }
    }

    internal sealed record Display(string DeviceName, Rectangle Bounds, bool Primary)
    {
        static Display FromScreen(Screen screen) => new(screen.DeviceName, screen.Bounds, screen.Primary);
        internal static Display FromHandle(nint hwnd) =>
            RustCore.xeno_app_display(hwnd, out var item) != 0 ? item.AsDisplay() : FromScreen(Screen.FromHandle(hwnd));

        internal static unsafe Display[] AllScreens
        {
            get
            {
                // A monitor can vanish during enumeration. Never expose a partial list.
                int capacity = 8;
                while (capacity <= 256)
                {
                    var displays = new DisplayInfo[capacity];
                    int count;
                    fixed (DisplayInfo* first = displays) count = RustCore.xeno_displays(first, capacity);
                    if (count < 1) break;
                    if (count <= capacity)
                        return displays.Take(count).Select(info => info.AsDisplay()).ToArray();
                    capacity = count;
                }
                return Screen.AllScreens.Select(FromScreen).ToArray();
            }
        }
    }
}

namespace XenoCapture.UI
{
    [StructLayout(LayoutKind.Sequential, Size = 44)]
    internal struct WindowPlacement
    {
        static void Check(int error)
        {
            if (error != 0) throw new Win32Exception(error);
        }
        internal static WindowPlacement Capture(nint hwnd)
        {
            Check(RustCore.xeno_save_window(hwnd, out var saved));
            return saved;
        }
        internal readonly void Restore(nint hwnd, bool minimized) =>
            Check(RustCore.xeno_restore_window(hwnd, this, minimized ? 1 : 0));
        internal static void Position(nint hwnd, Rectangle bounds) =>
            Check(Move(hwnd, bounds));
        internal static bool TryPosition(nint hwnd, Rectangle bounds) =>
            Move(hwnd, bounds) == 0;
        static int Move(nint hwnd, Rectangle bounds) =>
            RustCore.xeno_position(hwnd, bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }
}
