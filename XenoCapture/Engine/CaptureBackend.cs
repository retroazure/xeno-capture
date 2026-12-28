using System;
using System.Runtime.InteropServices;
using System.Threading;


namespace XenoCapture.Engine;
internal interface ICaptureBackend : IDisposable
{
    PixelLayout Layout { get; }
    int AudioRate { get; }
    int AudioChannels { get; }
    void Open(CancellationToken cancellation);
    Packet? Read();
    bool RequiresExternalShutdown => true;
    void Shutdown();
}

// Shared with xeno_open_reader. The RGB modes differ only in whether
// Media Foundation may insert hardware transforms into the reader.
internal enum ReaderProcessing { Native = 0, HardwareRgb = 1, CompatibleRgb = 2 }

// The capture worker owns all native reader and source operations.
// Cancellation wakes its managed wait even when the device has no HDMI signal.
internal sealed class MediaCaptureBackend(CaptureDevice device, VideoMode? mode, bool nativeVideo, Action<string> progress) : ICaptureBackend
{
    sealed class NativeVideoBufferException() : InvalidOperationException("The capture driver returned an incompatible YUV buffer.");
    const uint ReadError = 0x1, EndOfStream = 0x2, MediaTypeChanged = 0x30;
    Com? source, reader;
    SourceReaderCallback? callback;
    int disposed, width, height, stride;
    bool fullRange, bt601;
    VideoFrameRate videoRate;
    long? firstTimestamp;
    long origin;
    CancellationToken captureCancellation;
    uint Stream => device.Audio ? Keys.AudioStream : Keys.VideoStream;
    public PixelLayout Layout { get; private set; }
    public int AudioRate { get; private set; }
    public int AudioChannels { get; private set; }
    public void Open(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested(); progress("opening device");
        var opened = CaptureDevices.Open(device);
        source = opened;
        captureCancellation = cancellation;
        bool useNative = nativeVideo && !device.Audio && (mode?.Subtype == Keys.Nv12 || mode?.Subtype == Keys.Yuy2);
        try { ConfigureReader(opened, useNative); }
        catch (Exception error) when (useNative && !cancellation.IsCancellationRequested
            && error is COMException or ArgumentException or InvalidOperationException)
        {
            UseRgbReader(opened);
        }
        progress("capture ready");
    }
    void UseRgbReader(Com opened)
    {
        captureCancellation.ThrowIfCancellationRequested();
        CloseReader();
        ConfigureReader(opened, false);
    }
    void ConfigureReader(Com opened, bool useNative)
    {
        captureCancellation.ThrowIfCancellationRequested();
        // Some UVC devices accept hardware MJPG-to-RGB negotiation, then
        // fail the first read. Keep MJPG as the input and let Windows
        // decode to RGB without requesting a hardware transform.
        var processing = device.Audio || useNative ? ReaderProcessing.Native
            : mode?.Subtype == Keys.Mjpg ? ReaderProcessing.CompatibleRgb : ReaderProcessing.HardwareRgb;
        callback = new SourceReaderCallback(captureCancellation);
        Layout = !useNative ? PixelLayout.Bgr32 : mode!.Subtype == Keys.Yuy2 ? PixelLayout.Yuy2 : PixelLayout.Nv12;
#if XENO_RUST
        progress("creating source reader");
        reader = callback.Open(opened, processing);
        captureCancellation.ThrowIfCancellationRequested();
        int index = !device.Audio && mode != null ? checked((int)mode.Index) : -1;
        if (index >= 0) progress("selecting native format");
        int selected = RustCore.xeno_select_stream(reader.P, Stream, index);
        if (selected == 1) throw new InvalidOperationException("This capture format is no longer available.");
        Native.Hr(selected);
        if (!useNative)
        {
            progress("setting output format");
            Native.Hr(RustCore.xeno_convert(reader.P, Stream));
        }
#else
        using var attrs = Native.Attributes(); attrs.U32(Keys.LowLatency, 1); attrs.U32(Keys.ReaderDoesNotShutdownSource, 1);
        callback.Attach(attrs);
        if (processing != ReaderProcessing.Native) attrs.U32(Keys.AdvancedProcessing, 1);
        if (processing == ReaderProcessing.HardwareRgb) attrs.U32(Keys.Hardware, 1);
        progress("creating source reader"); reader = Native.Reader(opened, attrs);
        captureCancellation.ThrowIfCancellationRequested();
        Native.Select(reader, Keys.AllStreams, false); Native.Select(reader, Stream, true);
        if (!device.Audio && mode != null)
        {
            using var selected = Native.MediaType(reader, Stream, mode.Index) ?? throw new InvalidOperationException("This capture format is no longer available.");
            progress("selecting native format"); Native.SetType(reader, Stream, selected);
        }
        if (!useNative)
        {
            using var requested = Native.Type();
            requested.Guid(Keys.Major, device.Audio ? Keys.Audio : Keys.Video);
            requested.Guid(Keys.Subtype, device.Audio ? Keys.Pcm : Keys.Rgb32);
            if (device.Audio) requested.U32(Keys.Bits, 16);
            progress("setting output format");
            Native.SetType(reader, Stream, requested);
        }
#endif
        UpdateMediaFormat(reader, false);
        captureCancellation.ThrowIfCancellationRequested();
    }
    void UpdateMediaFormat(Com input, bool refresh)
    {
#if XENO_RUST
        int status = RustCore.xeno_format(input.P, Stream, Layout, out var actual);
        Native.Hr(status);
        if (status == 1) throw new InvalidOperationException("Select a 44.1 or 48 kHz mono/stereo input in Windows sound settings.");
        if (status == 2) throw new InvalidOperationException("Invalid negotiated frame dimensions.");
        if (device.Audio)
        {
            if (refresh && (actual.SampleRate != AudioRate || actual.Channels != AudioChannels))
                throw new InvalidOperationException("The audio input changed format. Reconnect to apply its new format.");
            AudioRate = actual.SampleRate;
            AudioChannels = actual.Channels;
            return;
        }
        if (refresh && (status == 3 || actual.Width != width || actual.Height != height) && status != 4)
            throw new InvalidOperationException("The HDMI input changed resolution or pixel format. Reconnect to select its new format.");
        if (status != 0 && Layout != PixelLayout.Bgr32) throw new NativeVideoBufferException();
        if (status != 0) throw new InvalidOperationException("The capture device returned an unsupported output format.");
        width = actual.Width;
        height = actual.Height;
        stride = actual.Stride;
        videoRate = new(actual.Numerator, actual.Denominator);
        if (!videoRate.IsValid && mode != null) videoRate = new(mode.Numerator, mode.Denominator);
        fullRange = actual.FullRange != 0;
        bt601 = actual.Bt601 != 0;
#else
        using var actual = Native.MediaType(input, Stream, 0, true) ?? throw new InvalidOperationException("No media format was negotiated.");
        var subtype = actual.Guid(Keys.Subtype);
        if (device.Audio)
        {
            int rate = (int)actual.U32(Keys.SampleRate), channels = (int)actual.U32(Keys.Channels);
            if (subtype != Keys.Pcm || actual.U32(Keys.Bits) != 16 || channels is < 1 or > 2 || rate is not (44100 or 48000))
                throw new InvalidOperationException("Select a 44.1 or 48 kHz mono/stereo input in Windows sound settings.");
            if (refresh && (rate != AudioRate || channels != AudioChannels))
                throw new InvalidOperationException("The audio input changed format. Reconnect to apply its new format.");
            AudioRate = rate;
            AudioChannels = channels;
        }
        else
        {
            var (w, h) = Keys.Unpair(actual.U64(Keys.Size));
            if (w < 1 || h < 1 || w > 7680 || h > 4320 || !Layout.ValidSize(w, h))
                throw new InvalidOperationException("Invalid negotiated frame dimensions.");
            var expected = Layout == PixelLayout.Bgr32 ? Keys.Rgb32 : mode!.Subtype;
            if (refresh && (w != width || h != height || subtype != expected))
                throw new InvalidOperationException("The HDMI input changed resolution or pixel format. Reconnect to select its new format.");
            int rowBytes = w * Layout.PixelStride();
            int pitch = unchecked((int)actual.Get32(Keys.Stride, (uint)rowBytes));
            if (Layout != PixelLayout.Bgr32 && (subtype != expected || pitch < rowBytes)) throw new NativeVideoBufferException();
            if (subtype != expected) throw new InvalidOperationException("The capture device returned an unsupported output format.");
            width = w;
            height = h;
            stride = pitch;
            var (n, d) = Keys.Unpair(actual.Get64(Keys.Rate));
            videoRate = new(n, d);
            if (!videoRate.IsValid && mode != null) videoRate = new(mode.Numerator, mode.Denominator);
            fullRange = actual.U32(Keys.NominalRange) == 1;
            bt601 = actual.Get32(Keys.YuvMatrix, width < 1280 ? 2u : 1u) == 2;
        }
#endif
    }
    public Packet? Read()
    {
        try { return ReadPacket(); }
        catch (NativeVideoBufferException) when (firstTimestamp == null && Layout != PixelLayout.Bgr32)
        {
            // Confirm the driver's first actual buffer before committing its
            // layout to the preview or a source-format recording.
            UseRgbReader(source ?? throw new ObjectDisposedException(nameof(MediaCaptureBackend)));
            return ReadPacket();
        }
    }
    unsafe Packet? ReadPacket()
    {
        var input = reader ?? throw new ObjectDisposedException(nameof(MediaCaptureBackend));
        using var sample = callback!.Read(input, Stream, out var flags, out var timestamp);
        if ((flags & (ReadError | EndOfStream)) != 0) throw new InvalidOperationException("The capture device disconnected or stopped sending data.");
        if ((flags & MediaTypeChanged) != 0) UpdateMediaFormat(input, true);
        if (sample == null) return null;
#if XENO_RUST
        Native.Hr(RustCore.xeno_lock_sample(sample.P, out var view));
        nint data = view.Data;
        uint length = view.Length;
#else
        nint bp; Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint*, int>)sample.Slot(41))(sample.P, &bp)); using var buffer = new Com(bp);
        nint data; uint max, length; Native.Hr(((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, int>)buffer.Slot(3))(bp, &data, &max, &length));
#endif
        Packet? packet = null;
        try
        {
#if !XENO_RUST
            if (length > max || (length != 0 && data == 0)) throw new InvalidOperationException("The capture driver returned an invalid buffer length.");
#endif
            if (device.Audio)
            {
                if (length == 0 || length > 4 * 1024 * 1024 || length % (AudioChannels * 2) != 0) return null;
                packet = new((int)length, true); Marshal.Copy(data, packet.Bytes, 0, (int)length);
                packet.Duration = (long)length * 10_000_000 / (AudioRate * AudioChannels * 2);
            }
            else
            {
                if (!VideoCopyLayout.TryCreate(Layout, width, height, stride, length, out var copy))
                {
                    if (Layout != PixelLayout.Bgr32) throw new NativeVideoBufferException();
                    throw new InvalidOperationException("Invalid video buffer from the capture driver.");
                }
                packet = new(copy.Length, false, width, height, Layout) { FullRange = fullRange, Bt601 = bt601 };
#if XENO_RUST
                fixed (byte* destination = packet.Bytes)
                    if (RustCore.xeno_copy(copy, data, length, destination, packet.Length) == 0)
                        throw new InvalidOperationException("The capture plane is incomplete.");
#else
                if (copy.Pitch == copy.RowBytes) Marshal.Copy(data, packet.Bytes, 0, copy.Length);
                else
                    for (int row = 0; row < copy.Rows; row++)
                        Marshal.Copy(checked(data + (nint)copy.RowOffset(row)), packet.Bytes, row * copy.RowBytes, copy.RowBytes);
#endif
                packet.Duration = videoRate.IsValid ? videoRate.Duration : 333_333;
                packet.VideoRate = videoRate;
            }
            if (firstTimestamp == null) { firstTimestamp = timestamp; origin = Clock.Now - packet.Duration; }
            try
            {
                packet.Time = checked(origin + (timestamp - firstTimestamp.Value));
                _ = checked(packet.Time + packet.Duration);
            }
            catch (OverflowException ex)
            {
                throw new InvalidOperationException("The capture driver returned a timestamp outside the supported range.", ex);
            }
            return packet;
        }
        catch { packet?.Dispose(); throw; }
#if XENO_RUST
        finally { RustCore.xeno_unlock_sample(ref view); }
#else
        finally { buffer.Call(4); }
#endif
    }
    internal readonly record struct VideoCopyLayout(int RowBytes, int Rows, int Pitch)
    {
        internal int Length => RowBytes * Rows;

        internal long RowOffset(int row)
        {
            int physicalRow = Pitch < 0 ? Rows - 1 - row : row;
            return physicalRow * Math.Abs((long)Pitch);
        }

        internal static bool TryCreate(PixelLayout layout, int width, int height, int stride, uint length, out VideoCopyLayout copy)
        {
#if XENO_RUST
            return RustCore.xeno_plane(layout, width, height, stride, length, out copy) != 0;
#else
            copy = default;
            bool nv12 = layout == PixelLayout.Nv12;
            if (width is < 1 or > 7680 || height is < 1 or > 4320 || !layout.ValidSize(width, height))
                return false;

            int rowBytes = width * layout.PixelStride(), rows = nv12 ? height * 3 / 2 : height;
            // Lock can provide a tightly packed YUV view despite a padded native stride.
            if (layout != PixelLayout.Bgr32 && stride < rowBytes) return false;
            int pitch = layout != PixelLayout.Bgr32 && length == rowBytes * rows ? rowBytes : stride;
            long spacing = Math.Abs((long)pitch);
            if (spacing < rowBytes || spacing * (rows - 1) + rowBytes > length)
                return false;

            copy = new(rowBytes, rows, pitch);
            return true;
#endif
        }
    }

    // Cancellation wakes Read. The worker flushes and releases the reader,
    // then shuts down the source without a second COM thread.
    public bool RequiresExternalShutdown => false;
    public void Shutdown() { }

    void CloseReader()
    {
        try
        {
            if (reader != null) callback?.FlushPending(reader, Stream);
        }
        finally
        {
            try { reader?.Dispose(); }
            finally { reader = null; callback?.Dispose(); callback = null; }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { CloseReader(); }
        finally
        {
            var owned = source;
            source = null;
            if (owned != null)
            {
                using (owned)
                {
                    int hr = owned.Call(12);
                    if (hr != unchecked((int)0xC00D3E85)) Native.Hr(hr); // MF_E_SHUTDOWN
                }
            }
        }
    }
}
