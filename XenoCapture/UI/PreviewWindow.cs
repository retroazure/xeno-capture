using System;
using System.ComponentModel;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace XenoCapture.UI;

// Isolated diagnostics only. Interactive playback stays in MainWindow.
internal sealed class PreviewWindow : Window
{
    readonly Direct3DHost host;
    readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool stopping, mayClose;
    Exception? closeError;

    public PreviewWindow(Direct3DHost host, Func<Rectangle>? displayBounds = null)
    {
        this.host = host;
        Content = host;
        if (displayBounds != null)
            Loaded += (_, _) =>
            {
                var bounds = displayBounds();
                WindowPlacement.Position(new WindowInteropHelper(this).Handle, bounds);
                host.SetFullscreenViewportSize(bounds.Width, bounds.Height);
            };
    }

    public Task CloseAsync()
    {
        if (!stopping && !closed.Task.IsCompleted) Close();
        return closed.Task;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (mayClose) { base.OnClosing(e); return; }
        base.OnClosing(e);
        e.Cancel = true;
        if (stopping) return;
        stopping = true;
        // Keep the message pump alive while DXGI stops.
        await Dispatcher.Yield(DispatcherPriority.Background);
        try { await host.StopAsync(); } catch (Exception ex) { closeError = ex; }
        mayClose = true;
        try { Close(); } catch (Exception ex) { closed.TrySetException(closeError ?? ex); }
    }

    protected override void OnClosed(EventArgs e)
    {
        try { host.Dispose(); } catch (Exception ex) { closeError ??= ex; }
        try { base.OnClosed(e); } catch (Exception ex) { closeError ??= ex; }
        if (closeError == null) closed.TrySetResult(); else closed.TrySetException(closeError);
    }
}
