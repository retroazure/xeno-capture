using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    const string Library = "xeno_core";
    [DllImport(Library)] static extern int xeno_abi(int version, int frame, int tracker, int fullscreen, int quantized, int display, int resolution);

    // Keep a single verified module for the full lifetime of the UI, worker
    // threads and any outstanding callbacks. Never search PATH for the core.
    internal static void Initialize()
    {
        var assembly = typeof(RustCore).Assembly;
        string hash = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "XenoCoreSha256").Value!;
        string path = Path.Combine(AppContext.BaseDirectory, Library + ".dll");
        using var verified = GpuSdk.OpenVerifiedDll(path, hash);
        var module = NativeLibrary.Load(path, assembly, DllImportSearchPath.System32);
        NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name == Library ? module : 0);
        if (sizeof(Vfg) != 96 || sizeof(Timeline) != 40 || sizeof(Arrival) != 64 || sizeof(Draw) != 72 ||
            sizeof(Pose) != 40 || sizeof(Decision) != 16 || sizeof(CameraPan) != 8 || sizeof(Stamp) != 24 ||
            sizeof(UsbPacket) != 20 || sizeof(Playback) != 28 || sizeof(Selection) != 16 ||
            sizeof(D3DPreview.DxgiFrameStatistics) != 32 || sizeof(InputMode) != 36 || sizeof(PlaybackChoices) != 60 ||
            sizeof(Pressure) != 32 || sizeof(Model) != 12 || sizeof(LockedSample) != 24 ||
            sizeof(Surface) != 24 || sizeof(D3DPreview.TextureDesc) != 44 ||
            sizeof(DisplayInfo) != 104 || sizeof(UI.WindowPlacement) != 44 || sizeof(ScaleImage) != 24 ||
            sizeof(InputFormat) != 36 || sizeof(EncoderSettings) != 32 || sizeof(RecordingQueue) != 1064 ||
            sizeof(Slot) != 32 || sizeof(Phase) != 16 || xeno_abi(15, sizeof(Frame), sizeof(Tracker), sizeof(FullscreenSourceCadence),
            sizeof(QuantizedSourceClock), sizeof(GeneratedDisplayTiming), sizeof(SmartResolution)) != 1)
            throw new InvalidDataException("This version of the Rust engine does not match Xeno Capture.");
    }
}
