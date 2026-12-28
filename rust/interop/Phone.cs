using System;
using System.IO;
using System.Runtime.InteropServices;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct UsbPacket(uint Command, uint A, uint B, uint Size, uint Checksum);

    [DllImport(Library)] static extern int xeno_usb_header(byte* header, int limit, out UsbPacket packet);
    [DllImport(Library)] static extern int xeno_usb_payload(in UsbPacket packet, uint version, byte* data, int length);
    [DllImport(Library)] static extern int xeno_usb_encode(uint command, uint a, uint b, uint version, byte* data,
        int length, byte* header);

    internal static UsbPacket ReadHeader(ReadOnlySpan<byte> header, int limit)
    {
        fixed (byte* bytes = header)
            if (header.Length == 24 && limit >= 0 && xeno_usb_header(bytes, limit, out var packet) != 0)
                return packet;
        throw new InvalidDataException("Invalid Android USB packet header.");
    }
    internal static void VerifyPayload(UsbPacket packet, uint version, ReadOnlySpan<byte> data)
    {
        fixed (byte* bytes = data)
            if (xeno_usb_payload(packet, version, bytes, data.Length) == 0)
                throw new InvalidDataException("Invalid Android USB packet checksum.");
    }
    internal static void WriteHeader(uint command, uint a, uint b, uint version, ReadOnlySpan<byte> data, Span<byte> header)
    {
        fixed (byte* bytes = data, target = header)
            if (header.Length != 24 || xeno_usb_encode(command, a, b, version, bytes, data.Length, target) == 0)
                throw new InvalidDataException("Invalid Android USB packet size.");
    }
}
