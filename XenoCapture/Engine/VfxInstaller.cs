using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

// NVIDIA's original Windows package. Never run pip, a setup script, or package code.
internal static class VfxInstaller
{
    internal const string Version = "1.3.0.0";
    internal const string Package = "nvidia_vfx-0.2.0.0-cp312-abi3-win_amd64.whl";
    internal const string Licenses = "nvidia_vfx-0.2.0.0.dist-info/licenses/packaging";
    const string Download = "https://pypi.nvidia.com/nvidia-vfx/" + Package;
    const string Digest = "CEBAA12411F7E22B39293205C5C4D07B8073D14CA1E0E7727EE4375207A36445";
    const long Size = 435807359;

    internal static async Task InstallAsync(string root, IProgress<int> progress, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        VfxRuntime.RequireLocalDirectory(root);
        Directory.CreateDirectory(root);
        VfxRuntime.RequireLocalDirectory(root);
        if (Directory.Exists(Path.Combine(root, Version)))
            throw new IOException("The runtime folder already exists.");
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < 1100L * 1024 * 1024)
            throw new IOException("Insufficient free space.");

        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        using var response = await client.GetAsync(Download, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentLength is long length && length != Size)
            throw new HttpRequestException("NVIDIA did not return the expected package.");

        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var archive = new FileStream(Path.Combine(root, Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await DownloadAsync(input, archive, progress, timeout.Token);
        await InstallVerifiedAsync(archive, root, cancel);
    }

    static async Task DownloadAsync(Stream input, Stream output, IProgress<int> progress, CancellationToken cancel)
    {
        byte[] buffer = new byte[131072];
        long received = 0;
        int previous = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, cancel)) > 0)
        {
            received += count;
            if (received > Size) throw new InvalidDataException("Unexpected download size.");
            await output.WriteAsync(buffer.AsMemory(0, count), cancel);
            int percent = (int)(received * 100 / Size);
            if (percent != previous) progress.Report(previous = percent);
        }
        if (received != Size) throw new InvalidDataException("Incomplete download.");
    }

    // Only the pinned wheel is ever parsed. Preserve all original files and notices.
    // Publish the completed directory in one rename, never merge two installations.
    internal static async Task InstallVerifiedAsync(Stream archive, string root, CancellationToken cancel)
    {
        archive.Position = 0;
        if (archive.Length != Size || Convert.ToHexString(await SHA256.HashDataAsync(archive, cancel)) != Digest)
            throw new InvalidDataException("NVIDIA package verification failed.");

        VfxRuntime.RequireLocalDirectory(root);
        string staging = Path.Combine(root, Guid.NewGuid().ToString("N"));
        string destination = Path.Combine(root, Version);
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var entry in zip.Entries)
            {
                cancel.ThrowIfCancellationRequested();
                string path = Path.GetFullPath(entry.FullName, staging);
                if (!path.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidDataException("Unexpected package path.");
                string parent = Path.GetDirectoryName(path)!;
                VfxRuntime.RequireLocalDirectory(parent);
                Directory.CreateDirectory(parent);
                await using var source = entry.Open();
                await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    131072, FileOptions.Asynchronous);
                await source.CopyToAsync(target, cancel);
            }
            VfxRuntime.VerifyLibraries(VfxRuntime.Libraries(staging));
            cancel.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                VfxRuntime.RequireLocalDirectory(staging);
                Directory.Delete(staging, recursive: true);
            }
        }
    }
}
