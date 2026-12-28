using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace XenoCapture.Engine;

// Keep the application bridge separate from NVIDIA's versioned package.
internal static class VfxRuntime
{
    internal static readonly string Bundled = Path.Combine(AppContext.BaseDirectory, "gpu", "vfg");
    internal static string Root { get; private set; } = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Xeno Capture", "VideoEffects");

    internal static void UseIsolatedTestFolder(string folder)
    {
        RequireLocalDirectory(folder);
        Root = Path.Combine(folder, "VideoEffects-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    static readonly string? BridgeHash = typeof(VfxRuntime).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "XenoVfgBridgeSha256")?.Value;

    const string Bridge = "XenoVfgBridge.dll";
    static readonly Dictionary<string, string> Hashes = new()
    {
        ["cudart64_12.dll"] = "663B5FE65AA6C654B8B085A879F49DEB19F2CB033B8F2FF8DFFD06CDEFE0D1DB",
        ["NVCVImage.dll"] = "689A64586C804468127647B7ED24ACC36A9A9780502FFE95AD11AA4FE3286A39",
        ["nvngxruntime.dll"] = "D2DBD1993000A2EED2C7AD8CD417FFC738EA180003DAACF190E737121869D637",
        ["NVVideoEffects.dll"] = "C6B042FC57BDB6BEA88C9C52CB951582377D3F1643ACF52A52D197195A1EA8F4",
        ["nvVFXVideoFrameGeneration.dll"] = "270CF4FFF9329908F9770D306CB51B910EE04323AF5520CD02A98A2E22ABA795",
        ["nvngx_vsr.dll"] = "0CC98643A76C05CA6D73EC81A898D545B18E5C080667D72854A1BFAEBD56E1ED",
        ["nvVFXVideoSuperRes.dll"] = "93601175949D0F5B5C033D6C9E58CA465A45EF1DD961EAEA34D4FFB979F72850"
    };

    // The pinned NVIDIA wheel also ships these libraries beside the effects.
    // The smaller developer bundle intentionally omits them.
    static readonly Dictionary<string, string> CompanionHashes = new()
    {
        ["nppc64_12.dll"] = "BA4056AA390FCC4B4B3017E4009B34951EE291728EA7845FDF9CBB5898775F59",
        ["nppial64_12.dll"] = "175D15E82F9494BC40F1A670603E89709CD6BC222563F4060D2486DA78C43BEF",
        ["nppicc64_12.dll"] = "EB99F5AF2848D6517BD425B26358C2E7D9FABCF2FB1E6B1A5BBC5EB27BE9F2A8",
        ["nppidei64_12.dll"] = "6DF10CF9D731FF99D0931F2D6B346329E49E8856112B38C89F36DA5DCD849663",
        ["nppif64_12.dll"] = "6A595B1B6B1C58DAC642BC646805C0CFBEF65E39DBD02B6A5116B3B5401C1951",
        ["nppig64_12.dll"] = "B81A31E1C983C6C1B249A78DCD378F7F4E3400C096689DF5894E87BD4B9210E8",
        ["nppim64_12.dll"] = "D995B9E3E6FCC646830B79B336B415D4084732BB29E7BEE0524129A568A82F7D",
        ["nppist64_12.dll"] = "F58DC270253059983F716C9FB55654333E758B0B8ED8453FE52E83C761DA2333",
        ["nppitc64_12.dll"] = "4FBF0F6CEC99E8050DA3A30B1773771B3B478CA48737904BCB5A1B03B50428BD",
        ["nvngx_truehdr.dll"] = "90E1D0884276F3E9B5F17756DF46667C7B16AAB0413BB56E27DE7C8A0CF10D75",
        ["nvVFXTrueHDR.dll"] = "BFCCE226A1042B51A02C06EA9E7B09DC9D97966E8E6146185D4A63C26659E59A",
    };

    internal static string Libraries(string package) => Path.Combine(package, "nvvfx", "libs");
    static bool HasBundled
    {
        get
        {
#if XENO_OPEN_RUNTIME
            return false;
#else
            return File.Exists(Path.Combine(Bundled, "nvVFXVideoFrameGeneration.dll"));
#endif
        }
    }

    internal static bool HasPackage => HasBundled ||
        File.Exists(Path.Combine(Libraries(Path.Combine(Root, VfxInstaller.Version)), "nvVFXVideoFrameGeneration.dll"));
    internal static string? Resolve()
    {
        if (HasBundled) return Bundled;
        string package = Path.Combine(Root, VfxInstaller.Version);
        if (!Directory.Exists(package)) return null;
        RequireLocalDirectory(package);
        return Libraries(package);
    }

    internal static void RequireLocalDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 } drive ||
            new DriveInfo(drive).DriveType != DriveType.Fixed)
            throw new IOException("GPU setup requires local storage.");
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.LinkTarget != null || (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new IOException("Linked runtime paths are not supported.");
    }

    static FileStream Open(string directory, string name, string hash)
    {
        string path = Path.Combine(directory, name);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Linked video libraries are not supported.");
        return GpuSdk.OpenVerifiedDll(path, hash, name switch
        {
            "nvVFXVideoFrameGeneration.dll" => 207321712,
            "nppif64_12.dll" => 126658160,
            _ => 64 * 1024 * 1024
        });
    }

    internal static void VerifyBridge()
    {
#if XENO_RUST
        // The VFG implementation is part of the verified Rust library in this build.
        using var file = Open(AppContext.BaseDirectory, "xeno_core.dll", GpuRuntime.EmbeddedHash("XenoCore"));
#else
        using var file = Open(Bundled, Bridge, BridgeHash ?? throw new InvalidDataException("Missing VFG bridge."));
#endif
    }

    internal static void VerifyLibraries(string directory)
    {
        using var verified = new VerifiedLibraries(directory);
    }

    internal static nint LoadBridge()
    {
        using var file = Open(Bundled, Bridge, BridgeHash ?? throw new InvalidDataException("Missing VFG bridge."));
        return NativeLibrary.Load(file.Name, typeof(VfxRuntime).Assembly, DllImportSearchPath.System32);
    }

    // Verify the whole directory before the first vendor call. Hold the read
    // handles as long as the cached API, including during delayed plugin loads.
    internal sealed class VerifiedLibraries : IDisposable
    {
        readonly Dictionary<string, FileStream> files = new(StringComparer.Ordinal);

        internal VerifiedLibraries(string directory)
        {
            try
            {
                if (directory != Bundled)
                {
                    RequireLocalDirectory(directory);
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                    {
                        if ((entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                            (!Hashes.ContainsKey(entry.Name) && !CompanionHashes.ContainsKey(entry.Name)))
                            throw new InvalidDataException("Unexpected file in the Video Effects library folder.");
                    }
                    foreach (var (name, hash) in CompanionHashes)
                        files.Add(name, Open(directory, name, hash));
                }
                foreach (var (name, hash) in Hashes)
                    files.Add(name, Open(directory, name, hash));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal nint Load(string name) =>
            NativeLibrary.Load(files[name].Name, typeof(VfxRuntime).Assembly, DllImportSearchPath.System32);

        public void Dispose()
        {
            foreach (var file in files.Values) file.Dispose();
            files.Clear();
        }
    }
}
