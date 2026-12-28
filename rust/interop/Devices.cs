using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct InputMode
    {
        internal uint Index;
        internal int Width, Height, Numerator, Denominator;
        internal Guid Subtype;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate int AddDevice(char* name, int nameLength, char* id, int idLength);
    [DllImport(Library)] static extern int xeno_devices(nint attrs, in Guid name, in Guid id, AddDevice add);
    [DllImport(Library)] internal static extern int xeno_source(nint attrs, out nint source);
    [DllImport(Library)] static extern int xeno_modes(nint reader, in Guid size, in Guid rate, in Guid subtype,
        InputMode* modes, int capacity, out int count);
    [DllImport(Library)] static extern void xeno_peaks(byte* data, int length, int channels, double* levels);

    internal static List<CaptureDevice> Devices(Com filter, bool audio)
    {
        var devices = new List<CaptureDevice>();
        Exception? failure = null;
        int Add(char* name, int nameLength, char* id, int idLength)
        {
            try
            {
                devices.Add(new(new string(name, 0, nameLength), new string(id, 0, idLength), audio));
                return 1;
            }
            catch (Exception ex) { failure = ex; return 0; }
        }

        int hr = xeno_devices(filter.P, Keys.Name, audio ? Keys.AudioLink : Keys.VideoLink, Add);
        if (failure != null) throw new InvalidOperationException("Could not read the capture device list.", failure);
        Native.Hr(hr);
        return devices;
    }

    internal static List<VideoMode> Modes(Com reader)
    {
        var modes = new InputMode[1024];
        int count;
        fixed (InputMode* data = modes)
            Native.Hr(xeno_modes(reader.P, Keys.Size, Keys.Rate, Keys.Subtype, data, modes.Length, out count));
        var result = new List<VideoMode>(count);
        foreach (ref readonly var m in modes.AsSpan(0, count))
            result.Add(new(m.Index, m.Width, m.Height, m.Numerator, m.Denominator, m.Subtype));
        return result;
    }

    internal static (double Left, double Right) Peaks(Packet packet, int channels)
    {
        double* levels = stackalloc double[2];
        fixed (byte* data = packet.Bytes)
            xeno_peaks(data, packet.Length, channels, levels);
        return (levels[0], levels[1]);
    }
}
