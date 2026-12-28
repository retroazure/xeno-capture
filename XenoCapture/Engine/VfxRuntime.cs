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
        return GpuSdk.OpenVerifiedDll(path, hash, name == "nvVFXVideoFrameGeneration.dll" ? 207321712 : 64 * 1024 * 1024);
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
        if (directory != Bundled) RequireLocalDirectory(directory);
        foreach (var (name, hash) in Hashes)
        {
            using var file = Open(directory, name, hash);
        }
    }

    internal static nint LoadBridge() => Load(Bundled, Bridge);
    internal static nint Load(string directory, string name)
    {
        if (directory != Bundled) RequireLocalDirectory(directory);
        string? hash = name == Bridge ? BridgeHash : Hashes[name];
        using var file = Open(directory, name, hash ?? throw new InvalidDataException("Missing VFG bridge."));
        return NativeLibrary.Load(file.Name, typeof(VfxRuntime).Assembly, DllImportSearchPath.System32);
    }
}
