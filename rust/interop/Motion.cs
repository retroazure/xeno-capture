using System.Runtime.InteropServices;
namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    internal enum MotionKind { Ready, Still, Cut, Ambiguous }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Budget { internal int Samples, Overruns; }
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Decision(double Confidence, MotionKind Kind, int Pause);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Preset(FrameGenerationMode Generation, DuplicateMode Duplicates, int Sync, int Steady);

    [DllImport(Library)] internal static extern Decision xeno_motion(void* stats, ref Budget budget, long period, double cost,
        int hardware, int capped, int pan, int unlimited);
    [DllImport(Library)] internal static extern int xeno_unsafe_motion(uint changed, uint generated, int pixels, int multiplier, int hardware);
    [DllImport(Library)] internal static extern Preset xeno_preset(int profile);
}
