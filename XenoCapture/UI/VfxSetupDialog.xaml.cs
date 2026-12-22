using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using XenoCapture.Engine;

namespace XenoCapture.UI;

public partial class VfxSetupDialog : Window
{
    CancellationTokenSource? transfer;
    internal bool Verified { get; private set; }

    internal VfxSetupDialog(bool light)
    {
        InitializeComponent();
        if (light) Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/UI/Themes/Light.xaml", UriKind.Absolute)
        });
    }

    async void CheckInstallation(object sender, RoutedEventArgs e)
    {
        try
        {
            await Task.Run(VfxRuntime.VerifyBridge);
            string? path = VfxRuntime.Resolve();
            if (path == null)
            {
                Status.Text = "Optional download · 436 MB";
                Offer.Visibility = Visibility.Visible;
                return;
            }
            await Task.Run(() => VfxRuntime.VerifyLibraries(path));
            Verified = true;
            Status.Text = path == VfxRuntime.Bundled
                ? "Verified · Included with this local build."
                : "Verified · Installed for this Windows account. Choose a VFG mode under Frame generation.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Status.Text = "Verification failed. Restore the original app files or check the Video Effects installation before retrying.";
        }
    }

    async void StartInstall(object sender, RoutedEventArgs e)
    {
        if (transfer != null || Consent.IsChecked != true || !Offer.IsVisible) return;
        using var operation = new CancellationTokenSource();
        transfer = operation;
        Offer.Visibility = Visibility.Collapsed;
        Transfer.Visibility = Visibility.Visible;
        CloseAction.Content = "Cancel";
        Status.Text = "Connecting to NVIDIA…";
        var progress = new Progress<int>(percent =>
        {
            if (transfer != operation || operation.IsCancellationRequested) return;
            Transfer.Value = percent;
            Status.Text = percent == 100 ? "Verifying and installing…" : $"Downloading from NVIDIA · {percent}%";
        });
        bool installed = false;
        try
        {
            await Task.Run(() => VfxInstaller.InstallAsync(VfxRuntime.Root, progress, operation.Token));
            installed = true;
            Verified = true;
            Status.Text = "Installed and verified. Close setup to use VFG. Your current frame generation choice is preserved.";
        }
        catch (OperationCanceledException)
        {
            Status.Text = operation.IsCancellationRequested ? "Download canceled." : "Download timed out. Please try again.";
        }
        catch (HttpRequestException)
        {
            Status.Text = "Could not download the expected package from NVIDIA. Check your connection or try again later.";
        }
        catch (InvalidDataException)
        {
            Status.Text = "Verification failed. No runtime was installed. Check for an updated Xeno Capture build.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Status.Text = "Setup failed. Check free space and write access to your local app data folder, then reopen setup.";
        }
        finally
        {
            transfer = null;
            CloseAction.Content = "Close";
            Transfer.Visibility = Visibility.Collapsed;
            Transfer.Value = 0;
            if (!installed) Offer.Visibility = Visibility.Visible;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (transfer != null)
        {
            e.Cancel = true;
            Status.Text = "Canceling…";
            transfer.Cancel();
        }
        base.OnClosing(e);
    }

    void OpenSoftwareTerms(object sender, RoutedEventArgs e) => OpenTerms("nvidia-software-license-agreement");
    void OpenProductTerms(object sender, RoutedEventArgs e) => OpenTerms("product-specific-terms-for-ai-products");
    void OpenModelTerms(object sender, RoutedEventArgs e) => OpenTerms("nvidia-open-model-license");

    void OpenTerms(string page)
    {
        try
        {
            Process.Start(new ProcessStartInfo($"https://www.nvidia.com/en-us/agreements/enterprise-software/{page}/")
                { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Status.Text = "Could not open the terms in your browser. Check the default browser in Windows Settings.";
        }
    }
}
