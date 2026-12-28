using System.Runtime.InteropServices;
namespace XenoCapture.Engine;

internal static partial class RustCore
{
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    internal struct Pressure { }
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Model(int Index, int Mask, int Flow);
    [DllImport(Library)] internal static extern Model xeno_model(MotionQuality quality, int step, int multiplier, int flow);
    internal enum PhaseAction { Draw, Wait, Restart }
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Phase(long Release, int Step, PhaseAction Action);
    [DllImport(Library)] internal static extern Phase xeno_resolve_phase(ref Timeline timeline, in Slot slot,
        ref int debt, long now, long vfgArrival, int step, int steps, int factor);
    [DllImport(Library)] internal static extern int xeno_limit(ref Pressure state, int current, long period, double hz, int dlss, int sync, int sustained);
    [DllImport(Library)] internal static extern int xeno_capture_pressure(ref Pressure state, int active, int replaced, int debt);
    internal enum Recovery { None, MediumVfg, LighterSr }
    [DllImport(Library)] internal static extern Recovery xeno_recover_delivery(ref uint misses, int delivered, int losingInput, int highVfg, int heavySr);
    [DllImport(Library)] internal static extern void xeno_delivery(ref Pressure state, long now, long period, int multiplier, int missed);
    [DllImport(Library)] internal static extern int xeno_retry(ref Pressure state);
    [DllImport(Library)] internal static extern long xeno_vfg_pause(long now, long previousEnd, ref uint level);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Timeline
    {
        internal long Epoch, Due, Period, Lead;
        internal int Phase;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Arrival(long Time, long Deadline, long Previous, long Period, long Measured,
        double Hz, int Multiplier, int Reserve, int SyncedVfgPan);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Draw(long Due, long Previous, long Interval, long Cost, long First, double Hz,
        int Step, int Multiplier, int Sync, int Vfg, int Verified, int WaitSource);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Slot(long Release, long Prepare, long EndpointDeadline, int LockedPan);

    [DllImport(Library)] internal static extern void xeno_start(ref Timeline state, long epoch, long period, int multiplier);
    [DllImport(Library)] internal static extern void xeno_advance(ref Timeline state, long period, int multiplier, int steps);
    [DllImport(Library)] internal static extern void xeno_align(ref Timeline state, in Arrival arrival);
    [DllImport(Library)] internal static extern Slot xeno_slot(in GeneratedDisplayTiming display, in Draw draw);
    [DllImport(Library)] internal static extern int xeno_consistent(CameraPan previous, CameraPan next);
    [DllImport(Library)] internal static extern float xeno_warp_lead(ref CameraPan old, CameraPan current, ref int flow,
        long period, long delta, double confidence, int multiplier, int canGenerate);
}
