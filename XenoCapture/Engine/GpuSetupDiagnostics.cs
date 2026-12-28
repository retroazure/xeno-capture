using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using XenoCapture.UI;

namespace XenoCapture.Engine;

internal static class GpuSetupDiagnostics
{
    static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    static async Task WaitUntil(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(30)) throw new TimeoutException("GPU setup timed out.");
            await Task.Delay(20);
        }
    }

    internal static async Task<object> Run(string folder, string? archive, bool download)
    {
        string root = Path.Combine(folder, "GpuRuntimes");
        Require(!Directory.Exists(root), "Use an empty diagnostic folder.");
        GpuRuntime.UseTestRoot(root);
        _ = GpuSdk.FlowLibrary;
        try
        {
            _ = GpuSdk.Library;
            throw new InvalidOperationException("RTX Video should require setup.");
        }
        catch (DirectoryNotFoundException) { }
        Require(!Directory.Exists(root), "Missing runtimes must not trigger installation.");
        CheckVideoEffectsLayout(folder);
        Require(GpuInstaller.IsReleaseAsset(new Uri("https://release-assets.githubusercontent.com/file")) &&
            !GpuInstaller.IsReleaseAsset(new Uri("https://release-assets.githubusercontent.com.invalid/file")) &&
            !GpuInstaller.IsReleaseAsset(new Uri("http://release-assets.githubusercontent.com/file")) &&
            !GpuInstaller.IsReleaseAsset(new Uri("https://example.org@release-assets.githubusercontent.com/file")) &&
            !GpuInstaller.IsReleaseAsset(new Uri("https://release-assets.githubusercontent.com:8443/file")) &&
            !GpuInstaller.IsReleaseAsset(new Uri("file", UriKind.Relative)), "Unexpected redirect policy.");

        using (var setup = new GpuInstaller())
        {
            using var invalid = new MemoryStream(new byte[64]);
            try
            {
                await setup.ExtractAsync(invalid, default);
                throw new InvalidOperationException("Invalid archive accepted.");
            }
            catch (InvalidDataException) { }
            try
            {
                await setup.ImportAsync(root, new CancellationToken(true));
                throw new InvalidOperationException("Import ignored cancellation.");
            }
            catch (OperationCanceledException) { }
        }
        Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Staging leaked.");
        string invalidSource = Directory.CreateDirectory(Path.Combine(folder, "invalid-" + Guid.NewGuid().ToString("N"))).FullName;
        using (var bad = File.Open(Path.Combine(invalidSource, GpuRuntime.Files[0].Name), FileMode.CreateNew))
            bad.SetLength(GpuRuntime.Files[0].Size);
        using (var setup = new GpuInstaller())
        {
            try
            {
                await setup.ImportAsync(invalidSource, default);
                throw new InvalidOperationException("Tampered import accepted.");
            }
            catch (InvalidDataException) { }
        }
        var dark = new GpuSetupDialog(false) { ShowActivated = false };
        dark.Show();
        try
        {
            await dark.PrepareAsync(root);
            Require(dark.Download.IsVisible && !dark.Install.IsEnabled && !dark.Installed, "Incomplete import accepted.");
        }
        finally { dark.Close(); }
        if (archive == null && !download)
            return new { result = "PASS", checks = "empty installation, redirects, malformed files, cancellation, dialog" };

        // This is the only mode that stages a runtime. It never writes to the
        // user's installation and accepts only the exact pinned Xeno release.
        using (var setup = new GpuInstaller())
        {
            if (download) await setup.DownloadAsync(new Progress<int>(), default);
            else
            {
                using var input = File.OpenRead(archive!);
                await setup.ExtractAsync(input, default);
            }
            setup.Activate(default);
        }
        string source = GpuRuntime.Destination;
        GpuInstaller.Verify(source);
        using (new FileStream(Path.Combine(source, "unexpected.dll"), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Read, 4096, FileOptions.DeleteOnClose))
        {
            try
            {
                _ = GpuRuntime.Folder;
                throw new InvalidOperationException("Extra DLL accepted.");
            }
            catch (InvalidDataException) { }
        }
        Require(Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length == GpuRuntime.Files.Length,
            "Unexpected extracted files.");
        try
        {
            using var duplicate = new GpuInstaller();
            throw new InvalidOperationException("Existing installation would be overwritten.");
        }
        catch (IOException) { }

        GpuRuntime.UseTestRoot(Path.Combine(folder, "Import"));
        var light = new GpuSetupDialog(true) { ShowActivated = false };
        light.Show();
        try
        {
            await light.PrepareAsync(source);
            light.UpdateLayout();
            Require(light.Install.IsVisible && !light.Install.IsEnabled && !Directory.Exists(GpuRuntime.Destination),
                "Import activated before consent. " + light.Status.Text);
            light.Consent.IsChecked = true;
            Require(light.Install.IsEnabled, "Acceptance did not enable installation.");
            light.Install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUntil(() => light.Installed);
        }
        finally { light.Close(); }
        GpuInstaller.Verify(GpuRuntime.Destination);
        var installed = new GpuSetupDialog(false) { ShowActivated = false };
        installed.Show();
        try
        {
            await WaitUntil(() => !installed.Status.Text.StartsWith("Checking", StringComparison.Ordinal));
            Require(installed.Status.Text.StartsWith("Verified", StringComparison.Ordinal) &&
                !installed.Download.IsVisible, "Installed status incorrect.");
        }
        finally { installed.Close(); }

        // Exercise the same process after its initial failed library lookup.
        _ = GpuSdk.Library;
        using var model = GpuSdk.OpenVerifiedModel(GpuRuntime.Folder);
        return new { result = "PASS", verifiedFiles = GpuRuntime.Files.Length, download,
            extracted = true, imported = true, retryAfterInstall = true, consent = true };
    }

    static void CheckVideoEffectsLayout(string folder)
    {
        var test = Directory.CreateDirectory(Path.Combine(folder, "Vfx-" + Guid.NewGuid().ToString("N")));
        try
        {
            foreach (string name in new[] { "unexpected.dll", "nppc64_12.dll" })
            {
                string path = Path.Combine(test.FullName, name);
                using (var bad = File.Open(path, FileMode.CreateNew, FileAccess.Write)) bad.WriteByte(0);
                try
                {
                    VfxRuntime.VerifyLibraries(test.FullName);
                    throw new InvalidOperationException("Unverified Video Effects library accepted.");
                }
                catch (InvalidDataException) { }
                finally { File.Delete(path); }
            }
        }
        finally { test.Delete(); }
    }
}
