using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Cursor = System.Windows.Forms.Cursor;

namespace XenoCapture.UI;

// The native video HWND sits above WPF content. Open the overlay only while it is needed.
internal sealed class FullscreenExitControl : IDisposable
{
    const double IconSize = 36, ExitWidth = 138, Inset = 14;
    const double DockWidth = ExitWidth + 2 * IconSize + 10, DockHeight = IconSize + 10;

    readonly PreviewWindow window;
    readonly Direct3DHost host;
    readonly Popup popup;
    readonly Button button;
    readonly DispatcherTimer pointerCheck;
    bool disposed;

    internal FullscreenExitControl(PreviewWindow window, Direct3DHost host, Action requestExit)
    {
        this.window = window;
        this.host = host;

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(CreateAction("\uE921", "Minimize", () =>
        {
            if (window.Owner is Window owner) SystemCommands.MinimizeWindow(owner);
        }));
        button = CreateAction("\uE73F", "Exit fullscreen", requestExit, showLabel: true);
        actions.Children.Add(button);
        actions.Children.Add(CreateAction("\uE8BB", "Close Xeno Capture", () =>
        {
            if (window.Owner is Window owner) SystemCommands.CloseWindow(owner);
        }));
        var dock = new Border
        {
            Child = actions, Padding = new Thickness(4), CornerRadius = new CornerRadius(DockHeight / 2),
            BorderThickness = new Thickness(1),
            Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : new SolidColorBrush(Color.FromRgb(30, 31, 37)),
            BorderBrush = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : new SolidColorBrush(Color.FromRgb(104, 109, 124))
        };

        popup = new Popup
        {
            Child = dock, PlacementTarget = host, Placement = PlacementMode.Relative,
            VerticalOffset = Inset, AllowsTransparency = true
        };
        pointerCheck = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        pointerCheck.Tick += CheckPointer;
        host.MessageHook += OnVideoMessage;
        window.Deactivated += OnDeactivated;
        window.IsVisibleChanged += VisibilityChanged;
    }

    internal Button? VisibleButton => popup.IsOpen ? button : null;

    Button CreateAction(string glyph, string label, Action invoke, bool showLabel = false)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (showLabel)
            content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        var action = new Button
        {
            Content = content, ToolTip = label, Width = showLabel ? ExitWidth : IconSize, Height = IconSize,
            Padding = new Thickness(0), BorderBrush = Brushes.Transparent,
            Foreground = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : Brushes.White,
            Background = SystemParameters.HighContrast ? SystemColors.WindowBrush : Brushes.Transparent,
            Focusable = false
        };
        AutomationProperties.SetName(action, label);
        action.Click += (_, _) =>
        {
            if (disposed || !popup.IsOpen) return;
            Hide();
            invoke();
        };
        return action;
    }

    nint OnVideoMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int mouseMove = 0x0200;
        if (message != mouseMove || disposed || !window.IsVisible || window.EntryRegionActive ||
            window.Owner?.WindowState == WindowState.Minimized || window.WindowState == WindowState.Minimized) return 0;

        var dpi = VisualTreeHelper.GetDpi(host);
        int position = unchecked((int)lParam);
        var point = new Point(unchecked((short)position) / dpi.DpiScaleX,
            unchecked((short)(position >> 16)) / dpi.DpiScaleY);
        if (!TryDockOffset(point, out double offset)) Hide();
        else
        {
            popup.HorizontalOffset = offset;
            if (popup.IsOpen) return 0;
            popup.PopupAnimation = window.MotionEnabled ? PopupAnimation.Fade : PopupAnimation.None;
            popup.IsOpen = true;
            pointerCheck.Start();
        }
        return 0;
    }

    bool TryDockOffset(Point point, out double offset)
    {
        offset = host.ActualWidth - DockWidth - Inset;
        if (offset < Inset || host.ActualHeight < DockHeight + 2 * Inset ||
            point.Y < 0 || point.Y >= DockHeight + 2 * Inset) return false;
        if (point.X >= offset - Inset && point.X < host.ActualWidth) return true;

        // A narrow top-center trigger keeps the overlay out of normal gameplay.
        offset = (host.ActualWidth - DockWidth) / 2;
        return (point.Y <= Inset || (popup.IsOpen && popup.HorizontalOffset == offset)) &&
            point.X >= offset - Inset && point.X <= offset + DockWidth + Inset;
    }

    void CheckPointer(object? sender, EventArgs e)
    {
        if (disposed || !popup.IsOpen || !window.IsVisible || window.Owner?.WindowState == WindowState.Minimized
            || PresentationSource.FromVisual(host) == null)
        {
            Hide();
            return;
        }
        if (popup.Child?.IsMouseCaptureWithin == true) return;
        // Crossing onto another monitor can bypass the hosted window's mouse messages.
        var cursor = Cursor.Position;
        // WindowFromPoint can return the parent of a native static control.
        nint hovered = WindowFromPoint(cursor);
        if (hovered != 0 && PresentationSource.FromVisual(button) is HwndSource overlay && hovered == overlay.Handle) return;
        if (hovered != 0 && PresentationSource.FromVisual(host) is HwndSource source
            && (hovered == host.Handle || hovered == source.Handle)
            && TryDockOffset(host.PointFromScreen(new Point(cursor.X, cursor.Y)), out _)) return;
        Hide();
    }

    void OnDeactivated(object? sender, EventArgs e) => Hide();
    void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => Hide();

    internal void Hide()
    {
        pointerCheck.Stop();
        popup.IsOpen = false;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        host.MessageHook -= OnVideoMessage;
        window.Deactivated -= OnDeactivated;
        window.IsVisibleChanged -= VisibilityChanged;
        pointerCheck.Tick -= CheckPointer;
        Hide();
        popup.PlacementTarget = null;
        popup.Child = null;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", ExactSpelling = true)]
    static extern nint WindowFromPoint(System.Drawing.Point point);
}
