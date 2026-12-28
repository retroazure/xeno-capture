using System;
using System.IO;
using System.Runtime.InteropServices;

namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    [StructLayout(LayoutKind.Sequential)]
    readonly record struct EncoderSettings(int Width, int Height, int Numerator, int Denominator,
        int Bitrate, int AudioRate, int Channels, int Nv12);

    [DllImport(Library)] static extern int xeno_encoder(char* path, int length, in EncoderSettings settings, long origin, out nint encoder);
    [DllImport(Library)] static extern int xeno_write(nint encoder, int audio, byte* data, int length, long time, long duration);
    [DllImport(Library)] static extern int xeno_encoder_close(nint encoder, int finish);

    // One long-running recording worker owns this instance. Never release a
    // sink from a finalizer or caller timing out while waiting for that worker.
    internal sealed class Encoder : IDisposable
    {
        nint handle;

        internal Encoder(RecordingOptions o, long origin)
        {
            bool native = o.Layout == PixelLayout.Nv12 && o.Width == o.SourceWidth && o.Height == o.SourceHeight;
            var settings = new EncoderSettings(o.Width, o.Height, o.RateNumerator, o.RateDenominator,
                o.Bitrate, o.AudioRate, o.AudioChannels, native ? 1 : 0);
            fixed (char* path = o.Path)
            {
                int hr = xeno_encoder(path, o.Path.Length, settings, origin, out handle);
                if (hr is unchecked((int)0x80070050) or unchecked((int)0x800700B7))
                    throw new IOException("A recording already exists at the destination.");
                Native.Hr(hr);
            }
        }

        internal void Write(Packet packet, ReadOnlySpan<byte> data)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            fixed (byte* bytes = data)
                Native.Hr(xeno_write(handle, packet.Audio ? 1 : 0, bytes, data.Length, packet.Time, packet.Duration));
        }

        internal void Finish() => Close(true);
        public void Dispose() => Close(false);

        void Close(bool finish)
        {
            nint owner = handle;
            handle = 0;
            if (owner != 0) Native.Hr(xeno_encoder_close(owner, finish ? 1 : 0));
        }
    }
}
