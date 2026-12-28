using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace XenoCapture.Engine;

// Both sources produce an unpublished directory. Review the supplied licenses
// before calling Activate. No shell, external unpacker or downloaded app runs.
internal sealed class GpuInstaller : IDisposable
{
    internal const string Release = "https://github.com/retroazure/xeno-capture/releases/download/v0.10.26-r8/Xeno-Capture-0.10.26-r8-Windows-x64.zip";
    const string ArchiveDigest = "F19346F0E8AF47CE67E933F5374164DBC2621C9BA2EDFEAACD3DEE303F5A9EAF";
    const long ArchiveBytes = 188750617;
    readonly string staging;
    bool activated;

    internal GpuInstaller()
    {
        VfxRuntime.RequireLocalDirectory(GpuRuntime.Root);
        Directory.CreateDirectory(GpuRuntime.Root);
        VfxRuntime.RequireLocalDirectory(GpuRuntime.Root);
        if (Directory.Exists(GpuRuntime.Destination))
            throw new IOException("An installation already exists.");
        staging = Path.Combine(GpuRuntime.Root, ".pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        VfxRuntime.RequireLocalDirectory(staging);
        Directory.CreateDirectory(Path.Combine(staging, "rife"));
    }

    internal static bool IsReleaseAsset(Uri? uri) => uri is
    {
        IsAbsoluteUri: true, Scheme: "https", Host: "release-assets.githubusercontent.com",
        Port: 443, UserInfo.Length: 0, Fragment.Length: 0
    };

    internal async Task DownloadAsync(IProgress<int> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
        });
        using var redirect = await client.GetAsync(Release, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (redirect.StatusCode != HttpStatusCode.Found || !IsReleaseAsset(redirect.Headers.Location))
            throw new InvalidDataException("Unexpected release address.");
        using var response = await client.GetAsync(redirect.Headers.Location, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != ArchiveBytes)
            throw new InvalidDataException("Unexpected release size.");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var archive = new FileStream(Path.Combine(staging, "download.tmp"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await CopyAsync(input, archive, ArchiveBytes, progress, timeout.Token);
        await ExtractAsync(archive, timeout.Token);
    }

    static async Task CopyAsync(Stream source, Stream output, long size, IProgress<int>? progress, CancellationToken token)
    {
        byte[] buffer = new byte[131072];
        int previous = -1;
        long remaining = size;
        while (remaining > 0)
        {
            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token);
            if (read == 0) throw new InvalidDataException("Incomplete GPU file.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            remaining -= read;
            int percent = (int)(100 * (size - remaining) / size);
            if (previous != percent) progress?.Report(previous = percent);
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), token) != 0)
            throw new InvalidDataException("Oversized GPU file.");
    }

    internal async Task ExtractAsync(Stream archive, CancellationToken token)
    {
        archive.Position = 0;
        if (archive.Length != ArchiveBytes ||
            Convert.ToHexString(await SHA256.HashDataAsync(archive, token)) != ArchiveDigest)
            throw new InvalidDataException("Release verification failed.");
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var file in GpuRuntime.Files)
        {
            token.ThrowIfCancellationRequested();
            var entry = zip.GetEntry("gpu/" + file.Name);
            if (entry?.Length != file.Size) throw new InvalidDataException("Unexpected release contents.");
            await using var source = entry.Open();
            await StageAsync(file, source, token);
        }
    }

    internal async Task ImportAsync(string folder, CancellationToken token)
    {
        VfxRuntime.RequireLocalDirectory(folder);
        foreach (var file in GpuRuntime.Files)
        {
            token.ThrowIfCancellationRequested();
            using var source = VerifiedFile(folder, file);
            source.Position = 0;
            await StageAsync(file, source, token);
        }
    }

    async Task StageAsync(GpuRuntime.Component file, Stream source, CancellationToken token)
    {
        // Only names compiled into the manifest can become filesystem paths.
        string path = Path.Combine(staging, file.Name);
        VfxRuntime.RequireLocalDirectory(Path.GetDirectoryName(path)!);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            131072, FileOptions.Asynchronous);
        await CopyAsync(source, output, file.Size, null, token);
    }

    static FileStream VerifiedFile(string folder, GpuRuntime.Component file)
    {
        string path = Path.Combine(folder, file.Name);
        VfxRuntime.RequireLocalDirectory(Path.GetDirectoryName(path)!);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked runtime files are unsupported.");
        return GpuSdk.OpenVerifiedDll(path, file.Digest, file.Size);
    }

    internal FileStream OpenLicense(string name)
    {
        var file = GpuRuntime.Files.Single(f => f.Name == name && (name.EndsWith(".txt") || name.EndsWith(".pdf")));
        return VerifiedFile(staging, file);
    }

    internal static void Verify(string folder, CancellationToken token = default)
    {
        VfxRuntime.RequireLocalDirectory(folder);
        foreach (var file in GpuRuntime.Files)
        {
            token.ThrowIfCancellationRequested();
            using var verified = VerifiedFile(folder, file);
        }
        VerifyLayout(folder);
    }

    internal static void VerifyLayout(string folder)
    {
        // Reject unlisted files, including side-loaded dependencies, without
        // traversing anything other than our two known directories.
        foreach (var dir in new[] { folder, Path.Combine(folder, "rife") })
        {
            VfxRuntime.RequireLocalDirectory(dir);
            foreach (var path in Directory.EnumerateFileSystemEntries(dir))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked runtime files are unsupported.");
                string relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
                bool directory = (attributes & FileAttributes.Directory) != 0;
                if (directory ? relative != "rife" : !GpuRuntime.Files.Any(f => f.Name == relative))
                    throw new InvalidDataException("Unexpected runtime file.");
            }
        }
    }

    internal void VerifyStaging(CancellationToken token) => Verify(staging, token);

    internal void Activate(CancellationToken token)
    {
        VerifyStaging(token);
        token.ThrowIfCancellationRequested();
        Directory.Move(staging, GpuRuntime.Destination);
        activated = true;
    }

    public void Dispose()
    {
        if (activated) return;
        try
        {
            VfxRuntime.RequireLocalDirectory(Path.Combine(staging, "rife"));
            foreach (var file in GpuRuntime.Files) File.Delete(Path.Combine(staging, file.Name));
            Directory.Delete(Path.Combine(staging, "rife"));
            Directory.Delete(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked file can leave an inactive .pending directory. Never
            // recurse through an unexpected file or remove the active version.
        }
    }
}
