using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace XenoCapture;

public partial class MainWindow
{
    async Task CheckWindowChrome(Action<string> capture)
    {
        const int wmNcHitTest = 0x0084, wmNcMouseMove = 0x00A0;
        const int client = 1, caption = 2, maximize = 9;
        var hwnd = new WindowInteropHelper(this).Handle;
        nint Position(FrameworkElement element, double? y = null)
        {
            var point = element.PointToScreen(new Point(element.ActualWidth / 2, y ?? element.ActualHeight / 2));
            return (nint)(((int)point.Y << 16) | ((int)point.X & 0xFFFF));
        }

        nint Hit(FrameworkElement element) => SendDiagnosticWindowMessage(hwnd, wmNcHitTest, 0, Position(element));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        HideWindowDock(this, EventArgs.Empty);
        UpdateLayout();
        if (Hit(BrandMark) != caption || Hit(ThemeButton) != client || Hit(WindowDockHandle) != client)
            throw new InvalidOperationException("The draggable header intercepted a control or lost its caption area.");
        SendDiagnosticWindowMessage(hwnd, wmNcMouseMove, caption, Position(this, 2));
        UpdateLayout();
        if (!WindowDock.IsVisible || WindowDockHandle.IsVisible || Hit(MinimizeButton) != client)
            throw new InvalidOperationException("Top-edge hover did not expose working window controls.");
        var escape = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, chromeSource!,
            Environment.TickCount, System.Windows.Input.Key.Escape)
            { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
        RaiseEvent(escape);
        if (!escape.Handled || WindowDock.IsVisible || !WindowDockHandle.IsVisible || dockTimeout.IsEnabled)
            throw new InvalidOperationException("Escape did not dismiss the hover controls.");
        ShowWindowDock();
        UpdateLayout();
        int maximizeTarget = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? maximize : client;
        if (Hit(MaximizeButton) != maximizeTarget || AutomationProperties.GetName(MaximizeButton) != "Maximize")
            throw new InvalidOperationException("The maximize button did not expose the expected native target or accessible name.");
        capture("window-controls");

        if (maximizeTarget == maximize)
        {
            void Press() => SendDiagnosticWindowMessage(hwnd, 0xA1, maximize, Position(MaximizeButton));
            Press();
            SendDiagnosticWindowMessage(hwnd, 0xA2, maximize, Position(MinimizeButton));
            if (WindowState != WindowState.Normal || maximizePressed)
                throw new InvalidOperationException("Releasing outside the maximize button did not cancel.");
            Press();
            var origin = PointToScreen(new Point());
            var center = MaximizeButton.PointToScreen(new Point(MaximizeButton.ActualWidth / 2, MaximizeButton.ActualHeight / 2));
            nint clientPosition = (nint)(((int)(center.Y - origin.Y) << 16) | ((int)(center.X - origin.X) & 0xFFFF));
            SendDiagnosticWindowMessage(hwnd, 0x202, 0, clientPosition);
        }
        else Click(MaximizeButton);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (WindowState != WindowState.Maximized || AutomationProperties.GetName(MaximizeButton) != "Restore")
            throw new InvalidOperationException("Maximize did not switch to Restore.");
        ShowWindowDock();
        UpdateLayout();
        Click(MaximizeButton);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (WindowState != WindowState.Normal)
            throw new InvalidOperationException("Restore did not return to the windowed layout.");
        HideWindowDock(this, EventArgs.Empty);
        Click(WindowDockHandle);
        if (!WindowDock.IsVisible)
            throw new InvalidOperationException("The window controls could not be opened without hover.");
        Click(MinimizeButton);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (WindowState != WindowState.Minimized)
            throw new InvalidOperationException("Minimize did not minimize the capture window.");
        if (WindowDock.Visibility != Visibility.Collapsed || dockTimeout.IsEnabled)
            throw new InvalidOperationException("Minimize retained the window control overlay.");
        SystemCommands.RestoreWindow(this);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        HideWindowDock(this, EventArgs.Empty);
    }
}
