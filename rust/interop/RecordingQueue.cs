using System;
using System.Runtime.InteropServices;

namespace XenoCapture.Engine;

internal static unsafe partial class RustCore
{
    // One long array guarantees native alignment. The first 131 words
    // and two lane cursors are opaque to the managed packet owner.
    [StructLayout(LayoutKind.Sequential)]
    internal struct RecordingQueue { fixed long state[133]; }
    [DllImport(Library)] internal static extern int xeno_enqueue(ref RecordingQueue queue, int audio, long time, long duration, long origin);
    [DllImport(Library)] internal static extern int xeno_dequeue(ref RecordingQueue queue);
}

internal sealed class RecordingLeases : IDisposable
{
    readonly Packet?[] leases = new Packet?[3 + 128];
    RustCore.RecordingQueue queue;

    internal RustCore.QueueAction Enqueue(Packet packet, long origin)
    {
        var retained = packet.Retain();
        int slot = RustCore.xeno_enqueue(ref queue, packet.Audio ? 1 : 0, packet.Time, packet.Duration, origin);
        if (slot < 0)
        {
            retained.Dispose();
            return (RustCore.QueueAction)(-slot);
        }
        leases[slot] = retained;
        return RustCore.QueueAction.Accept;
    }

    internal Packet? Take()
    {
        int slot = RustCore.xeno_dequeue(ref queue);
        if (slot < 0) return null;
        var packet = leases[slot];
        leases[slot] = null;
        return packet ?? throw new InvalidOperationException("The recording queue lost a packet.");
    }

    public void Dispose()
    {
        foreach (var packet in leases) packet?.Dispose();
        Array.Clear(leases);
        queue = default;
    }
}
