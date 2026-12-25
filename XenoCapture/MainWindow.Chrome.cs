using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace XenoCapture;

public partial class MainWindow
{
    readonly DispatcherTimer dockTimeout = new() { Interval = TimeSpan.FromMilliseconds(450) };
    bool nativeMaximizeHover;
    bool maximizePressed;
    bool keyboardDock;
    HwndSource? chromeSource;
    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool ClientToScreen(nint window, ref System.Drawing.Point point);

    void InitializeChrome(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeChrome;
        dockTimeout.Tick += CheckWindowDock;
        Deactivated += HideWindowDock;
        StateChanged += HideWindowDock;
        Closed += DetachWindowChrome;
        chromeSource = PresentationSource.FromVisual(this) as HwndSource;
        // Run before WindowChrome's non-client hit test.
        chromeSource?.AddHook(ChromeMessage);
    }

    void DetachWindowChrome(object? sender, EventArgs e)
    {
        HideWindowDock(sender, e);
        dockTimeout.Tick -= CheckWindowDock;
        if (chromeSource is { IsDisposed: false }) chromeSource.RemoveHook(ChromeMessage);
        chromeSource = null;
    }

    void RevealWindowDock(object sender, MouseEventArgs e) => ShowWindowDock();

    void FocusWindowDock(object sender, RoutedEventArgs e)
    {
        ShowWindowDock();
        keyboardDock = true;
        MinimizeButton.Focus();
    }

    void ShowWindowDock()
    {
        if (closing || fullscreen != null || WindowState == WindowState.Minimized || WindowDock.IsVisible) return;
        FeedbackPopup.IsOpen = false;
        WindowDockHandle.Visibility = Visibility.Hidden;
        WindowDock.Visibility = Visibility.Visible;
        if (MotionEnabled)
            WindowDock.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(110))
            {
                FillBehavior = FillBehavior.Stop
            });
        dockTimeout.Start();
    }

    void CheckWindowDock(object? sender, EventArgs e)
    {
        if (!WindowDock.IsVisible || PresentationSource.FromVisual(WindowDock) == null)
        {
            HideWindowDock(sender, e);
            return;
        }
        if ((keyboardDock && WindowDock.IsKeyboardFocusWithin) || WindowDock.IsMouseCaptureWithin) return;
        var cursor = System.Windows.Forms.Cursor.Position;
        var point = WindowDock.PointFromScreen(new Point(cursor.X, cursor.Y));
        if (point.X < -12 || point.X > WindowDock.ActualWidth + 12 || point.Y < -12 || point.Y > WindowDock.ActualHeight + 8)
            HideWindowDock(sender, e);
    }

    void HideWindowDock(object? sender, EventArgs e)
    {
        dockTimeout.Stop();
        keyboardDock = false;
        CancelMaximizePress();
        WindowDock.BeginAnimation(OpacityProperty, null);
        SetMaximizeHover(false);
        WindowDock.Visibility = Visibility.Collapsed;
        WindowDockHandle.Visibility = Visibility.Visible;
    }

    bool DismissWindowDock(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !WindowDock.IsVisible) return false;
        bool returnFocus = WindowDock.IsKeyboardFocusWithin;
        e.Handled = true;
        HideWindowDock(this, e);
        if (returnFocus) WindowDockHandle.Focus();
        return true;
    }

    void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    void CloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    void ToggleWindowSize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    nint ChromeMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int wmNcHitTest = 0x0084, wmNcMouseMove = 0x00A0, htMaxButton = 9;
        const int ncDown = 0xA1, ncUp = 0xA2, ncDoubleClick = 0xA3, mouseUp = 0x202;
        if (fullscreen != null && message is 0x007E or 0x02E0) // WM_DISPLAYCHANGE / WM_DPICHANGED
            RefreshFullscreen(this, EventArgs.Empty);
        if (fullscreen != null && message == wmNcHitTest)
        {
            handled = true;
            return 1; // HTCLIENT: the video owns the title and resize zones too.
        }
        // The normal title bar is still attached. Ignore its move, resize
        // and maximize commands during fullscreen, including via Alt+Space.
        if (fullscreen != null && message == 0x0112 && ((int)wParam & 0xFFF0) is 0xF000 or 0xF010 or 0xF030)
        {
            handled = true;
            return 0;
        }
        if (closing || fullscreen != null || WindowState == WindowState.Minimized) return 0;
        if (message is 0x001F or 0x0215) // WM_CANCELMODE or WM_CAPTURECHANGED
        {
            CancelMaximizePress();
            return 0;
        }
        // Keep native HTMAXBUTTON for Windows 11 Snap Layouts. Capture the
        // press and commit exactly once on release inside our actual button.
        if (WindowDock.IsVisible && message is ncDown or ncDoubleClick && wParam == htMaxButton
            && OverMaximize(ScreenPoint(lParam)))
        {
            maximizePressed = MaximizeButton.CaptureMouse();
            handled = maximizePressed;
            return 0;
        }
        if (maximizePressed && message is mouseUp or ncUp)
        {
            var release = new System.Drawing.Point(unchecked((short)lParam), unchecked((short)(lParam >> 16)));
            bool commit = (message == ncUp || ClientToScreen(hwnd, ref release)) &&
                OverMaximize(new Point(release.X, release.Y));
            CancelMaximizePress();
            handled = true;
            if (commit) ToggleWindowSize(MaximizeButton, new RoutedEventArgs());
            return 0;
        }
        if (message == wmNcMouseMove && !WindowDock.IsVisible)
        {
            // The top edge belongs to the native resize border, above WPF's hover target.
            var point = PointFromScreen(ScreenPoint(lParam));
            if (point.Y <= 20 && Math.Abs(point.X - ActualWidth / 2) <= WindowDockHandle.ActualWidth / 2)
                ShowWindowDock();
        }
        else if (message == wmNcHitTest && WindowDock.IsVisible && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            // Non-client hit testing gives Windows 11 the hover and click for Snap Layouts.
            bool hit = OverMaximize(ScreenPoint(lParam));
            SetMaximizeHover(hit);
            if (hit)
            {
                handled = true;
                return htMaxButton;
            }
        }
        return 0;

        static Point ScreenPoint(nint value) => new(unchecked((short)value), unchecked((short)(value >> 16)));
    }

    bool OverMaximize(Point point) => MaximizeButton.IsVisible && MaximizeButton.IsEnabled &&
        MaximizeButton.ActualWidth > 0 && MaximizeButton.ActualHeight > 0 &&
        new Rect(MaximizeButton.RenderSize).Contains(MaximizeButton.PointFromScreen(point));

    void CancelMaximizePress()
    {
        if (!maximizePressed) return;
        maximizePressed = false;
        if (MaximizeButton.IsMouseCaptured) MaximizeButton.ReleaseMouseCapture();
    }

    void SetMaximizeHover(bool hover)
    {
        if (nativeMaximizeHover == hover) return;
        nativeMaximizeHover = hover;
        if (hover) MaximizeButton.SetResourceReference(Control.BackgroundProperty, "HoverBrush");
        else MaximizeButton.ClearValue(Control.BackgroundProperty);
    }
}
