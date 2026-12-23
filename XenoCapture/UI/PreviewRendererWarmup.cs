using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using XenoCapture.Engine;

namespace XenoCapture.UI;

// Prepare a device while opening the input. The video host owns it until disconnect.
internal sealed class PreviewRendererWarmup
{
    readonly object gate = new();
    Task<D3DPreview?>? warming;

    internal void Warm()
    {
        lock (gate)
        {
            warming ??= Task.Run(CreateRenderer);
        }
    }

    static D3DPreview? CreateRenderer()
    {
        try
        {
            using var apartment = new Apartment();
            return new D3DPreview(0, 1, 1, deferTarget: true);
        }
        catch (COMException)
        {
            // The display host will retry on demand and report a persistent failure.
            return null;
        }
    }

    Task<D3DPreview?>? Claim()
    {
        lock (gate)
        {
            var result = warming;
            warming = null;
            return result;
        }
    }

    internal D3DPreview? Take() => Claim()?.GetAwaiter().GetResult();

    internal Task ReleaseAsync()
    {
        var warmup = Claim();
        if (warmup == null) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            var owned = await warmup.ConfigureAwait(false);
            if (owned == null) return;
            using var apartment = new Apartment();
            owned.Dispose();
        });
    }
}
