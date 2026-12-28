using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using XenoCapture.Engine;

namespace XenoCapture.UI;

public partial class GpuSetupDialog : Window
{
    GpuInstaller? pending;
    CancellationTokenSource? active;
    internal bool Installed { get; private set; }

    internal GpuSetupDialog(bool light)
    {
        InitializeComponent();
        if (light) Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/UI/Themes/Light.xaml", UriKind.Absolute)
        });
    }

    async void CheckInstallation(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(GpuRuntime.Destination))
        {
            Status.Text = "Optional · Choose where to get the files.";
            Offer.Visibility = Visibility.Visible;
            return;
        }
        try
        {
            await Task.Run(() => GpuInstaller.Verify(GpuRuntime.Destination));
            Status.Text = "Verified · Installed for this Windows account.";
        }
        catch (Exception ex) when (IsFileError(ex)) { ShowRepair(); }
    }

    void ShowRepair() => Status.Text = "Verification failed. Close Xeno, move the following folder aside and run GPU setup again.\n" + GpuRuntime.Destination;

    static bool IsFileError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException;

    async void DownloadFiles(object sender, RoutedEventArgs e) => await PrepareAsync(null);

    async void Import(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose the gpu folder from Xeno Capture 0.10.26-r8 or a matching build" };
        if (picker.ShowDialog(this) == true) await PrepareAsync(picker.FolderName);
    }

    internal async Task PrepareAsync(string? source)
    {
        if (active != null || pending != null || !Offer.IsVisible) return;
        using var operation = new CancellationTokenSource();
        active = operation;
        Offer.Visibility = Visibility.Collapsed;
        CloseAction.Content = "Cancel";
        Transfer.Value = 0;
        Transfer.Visibility = source == null ? Visibility.Visible : Visibility.Collapsed;
        Status.Text = source == null ? "Connecting to GitHub…" : "Verifying the selected files…";
        var progress = new Progress<int>(value =>
        {
            if (active != operation || operation.IsCancellationRequested) return;
            Transfer.Value = value;
            Status.Text = value == 100 ? "Verifying GPU files…" : $"Downloading from GitHub · {value}%";
        });
        try
        {
            pending = new GpuInstaller();
            var package = pending;
            await Task.Run(async () =>
            {
                if (source == null) await package.DownloadAsync(progress, operation.Token);
                else await package.ImportAsync(source, operation.Token);
                package.VerifyStaging(operation.Token);
            });
            operation.Token.ThrowIfCancellationRequested();
            Status.Text = "Verified · Review the terms to finish setup.";
            Review.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is HttpRequestException or OperationCanceledException)
        {
            pending?.Dispose();
            pending = null;
            if (Directory.Exists(GpuRuntime.Destination)) ShowRepair();
            else
            {
                Offer.Visibility = Visibility.Visible;
                Status.Text = operation.IsCancellationRequested ? "Canceled. No changes were made."
                    : source == null ? "Download or verification failed. Check the connection and free space, or import a matching folder."
                    : "Choose the original gpu folder on a local drive. All required files must match the r8 release.";
            }
        }
        finally
        {
            active = null;
            CloseAction.Content = "Close";
            Transfer.Visibility = Visibility.Collapsed;
        }
    }

    async void ActivateFiles(object sender, RoutedEventArgs e)
    {
        if (active != null || pending is not { } package || Consent.IsChecked != true || !Review.IsVisible) return;
        using var operation = new CancellationTokenSource();
        active = operation;
        Review.Visibility = Visibility.Collapsed;
        CloseAction.Content = "Cancel";
        Status.Text = "Verifying and installing…";
        try
        {
            await Task.Run(() => package.Activate(operation.Token));
            Installed = true;
            Status.Text = "Installed · Close this window to use the new features.";
        }
        catch (Exception ex) when (IsFileError(ex) || ex is OperationCanceledException)
        {
            if (Directory.Exists(GpuRuntime.Destination)) ShowRepair();
            else
            {
                Consent.IsChecked = false;
                Offer.Visibility = Visibility.Visible;
                Status.Text = "Setup stopped. Close any open license documents and try again.";
            }
        }
        finally
        {
            package.Dispose();
            pending = null;
            active = null;
            CloseAction.Content = "Close";
        }
    }

    void OpenTerms(object sender, RoutedEventArgs e)
    {
        if (pending == null || sender is not Button { Tag: string name }) return;
        try
        {
            using var file = pending.OpenLicense(name);
            Process.Start(new ProcessStartInfo(file.Name) { UseShellExecute = true });
        }
        catch (Exception ex) when (IsFileError(ex) || ex is Win32Exception or InvalidOperationException)
        {
            Status.Text = "Could not open the license. Check your default text or PDF reader.";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (active != null)
        {
            active.Cancel();
            e.Cancel = true;
        }
        else pending?.Dispose();
        base.OnClosing(e);
    }
}
