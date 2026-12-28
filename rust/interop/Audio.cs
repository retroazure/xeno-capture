using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    internal sealed class PcmHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public PcmHandle() : base(true) { }
        protected override bool ReleaseHandle() { xeno_pcm_free(handle); return true; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    internal delegate int NotifyReady();

    [DllImport(Library)] internal static extern PcmHandle xeno_pcm_create(int rate, int channels);
    [DllImport(Library)] internal static extern int xeno_audio(PcmHandle audio, NotifyReady ready);
    [DllImport(Library)] internal static extern int xeno_pcm_submit(PcmHandle audio, byte* bytes, int length);
    [DllImport(Library)] internal static extern long xeno_pcm_written(PcmHandle audio);
    [DllImport(Library)] internal static extern void xeno_pcm_stop(PcmHandle audio);
    [DllImport(Library)] static extern void xeno_pcm_free(nint audio);
}

// The host supplies the STA and task notifications. Rust owns the endpoint,
// WASAPI event, bounded sample queue and stop signal for the entire call.
internal sealed class AudioMonitor : IDisposable
{
    readonly RustCore.PcmHandle audio;
    readonly object gate = new();
    readonly SharedOperation stop = new();
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Exception? failure;
    bool stopping;
    long finalCount;

    public AudioMonitor(int rate, int channels) : this(rate, channels, true) { }
    AudioMonitor(int rate, int channels, bool wait)
    {
        audio = RustCore.xeno_pcm_create(rate, channels);
        if (audio.IsInvalid) throw new InvalidOperationException("Could not initialize the audio queue.");
        try
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "Xeno audio output", Priority = ThreadPriority.AboveNormal };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch { audio.Dispose(); throw; }
        if (wait) ready.Task.GetAwaiter().GetResult();
    }

    public static AudioMonitor BeginStart(int rate, int channels) => new(rate, channels, false);
    public Task Ready => ready.Task;
    public long FramesWritten
    {
        get { lock (gate) return audio.IsClosed ? finalCount : RustCore.xeno_pcm_written(audio); }
    }

    public unsafe void Submit(Packet packet)
    {
        lock (gate)
        {
            if (stopping) return;
            if (failure != null) throw new InvalidOperationException("The Windows audio output stopped.", failure);
            fixed (byte* bytes = packet.Bytes)
                Native.Hr(RustCore.xeno_pcm_submit(audio, bytes, packet.Length));
        }
    }

    int NotifyReady()
    {
        try { ready.TrySetResult(); return 0; }
        catch (Exception ex) { ready.TrySetException(ex); return -1; }
    }

    void Run()
    {
        bool initialized = false;
        try
        {
            using var scheduling = MultimediaScheduling.Enter("Audio");
            Native.Hr(Native.CoInitializeEx(0, 2));
            initialized = true;
            Native.Hr(RustCore.xeno_audio(audio, NotifyReady));
        }
        catch (Exception ex)
        {
            lock (gate) failure = ex;
            ready.TrySetException(ex);
        }
        finally
        {
            lock (gate)
            {
                finalCount = RustCore.xeno_pcm_written(audio);
                audio.Dispose();
            }
            if (initialized) Native.CoUninitialize();
            completed.TrySetResult();
        }
    }

    public Task Stop() => stop.Run(async () =>
    {
        lock (gate)
        {
            stopping = true;
            ready.TrySetCanceled();
            if (!audio.IsClosed) RustCore.xeno_pcm_stop(audio);
        }
        try { await completed.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException) { throw new InvalidOperationException("The audio output driver did not finish shutdown."); }
    });

    public void Dispose() => Stop().GetAwaiter().GetResult();
}
