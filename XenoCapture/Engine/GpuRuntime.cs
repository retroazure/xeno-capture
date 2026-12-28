using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace XenoCapture.Engine;

// Only this manifest can select files for setup. Never load from an import source.
internal static class GpuRuntime
{
    internal const string Version = "0.10.26-r8";
    internal readonly record struct Component(string Name, long Size, string Digest);
    internal static readonly Component[] Files =
    [
        new("NVIDIA_DLSS_LICENSE.txt", 26620, "D4216E39EBEF5F9B50A6712EBB37BEEB5379862A67733A9999C651F21592AAF0"),
        new("NVIDIA_RTX_Video_SDK_License.pdf", 136535, "5ADDFCF7C78891A12F1DCD6B5F86C2512351AB71B3872F446BA10E1B6DA54464"),
        new("nvngx_dlss.dll", 58956912, "D00B5B0AB29C3CA101B70C3A5ECB3A01B7EF33766A3383A28A18623083E6123E"),
        new("nvngx_dlssg.dll", 7506544, "8D59D49B36410DD6B62FEF2503A5871D347415BD85D943FA0848563A95DD50C7"),
        new("nvngx_vsr.dll", 19140144, "C3D88EEA5FF7A548EDEFA66414CF6E77464D0947277C904F324DD23ABF58A1ED"),
        new("XenoDlssBridge.dll", 281088, "DD86174668611FBDB9B4B2D8EA0FF1C567DA6B9F6F68BF32352B0FBA61DE5FD5"),
        new("XenoGpuBridge.dll", 252416, "8CEE64BD3C9A6C5B4D3F0BFCC90C9972E78FED9C208F6CFDF2D3A01D2C5E6E54"),
        new("rife/DirectML-LICENSE.txt", 10439, "A05138E3A085FF60A44881EEDFA58DCCB03ECC1D7B1F6AE888418E8C2FEC4B8D"),
        new("rife/DirectML-NOTICES.txt", 4577, "2C95795C13FF48A58B6ED916F37901C23D964B5D9D601AF422F17AD2172E7950"),
        new("rife/DirectML.dll", 18527776, "9C9E6D822561C6C41B90E6994B3E8857CF1D66DBFB1E0C4C799C7C89B4E92DA1"),
        new("rife/ONNX-Runtime-LICENSE.txt", 1094, "C250D6278F0B47A6439FB7592B08B58A55EB9F535AA49A1DB63211C3F982B674"),
        new("rife/ONNX-Runtime-NOTICES.txt", 331175, "FB0AF774B4D7CFFC5B9D046F2AAEADE2F37DF2F80ABF8033C95DFFFCC77A8866"),
        new("rife/onnxruntime_providers_shared.dll", 22040, "265C8DAF29637CB259CAC8BE9F08F2CD45F3883F0F0E4949CBFDDD5B4CBEC3B6"),
        new("rife/onnxruntime.dll", 17328152, "E7EEDEC6A6F26DC39DC948276A75EF6D2BEE3FFF944D874CEED0BBD3B97BFF40"),
        new("rife/rife_v4.22_lite.onnx", 19539632, "2A1ECA144923E6F5D9B10C07F8355883361AE378D67539E50BBA1616EFFAA0CC"),
        new("rife/rife_v4.26.onnx", 22748049, "AF25762DFEC02A4BBB949DECEA63988B01FA56C46C0FF9DC66AC8E2F12CBB661"),
        new("rife/RIFE-LICENSE.txt", 1062, "7932FB49341512B959B1744A6D9CBB39E5A1EC89DA438A34D0454D5D8DF9FECD"),
        new("rife/XenoRifeBridge.dll", 138240, "78641C1D33648E6587AA407F265FEEC5600C888CFF09807FFBB43E28FA325C04"),
    ];

    internal static string Root { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Xeno Capture", "GpuRuntimes");
    internal static string Destination => Path.Combine(Root, Version);

    internal static void UseTestRoot(string root)
    {
        VfxRuntime.RequireLocalDirectory(root);
        Root = root;
    }

    internal static string Folder
    {
        get
        {
#if XENO_OPEN_RUNTIME
            VfxRuntime.RequireLocalDirectory(Destination);
            if (!Directory.Exists(Destination))
                throw new DirectoryNotFoundException("Open GPU setup to install the optional GPU files.");
            // NGX also searches this directory. Reject unlisted DLLs before
            // model initialization, independent of the setup UI.
            GpuInstaller.VerifyLayout(Destination);
            return Destination;
#else
            return Path.Combine(AppContext.BaseDirectory, "gpu");
#endif
        }
    }

    internal static string BridgeHash(string name)
    {
#if XENO_OPEN_RUNTIME
        return Files.Single(file => file.Name == name).Digest;
#else
        return EmbeddedHash(Path.GetFileNameWithoutExtension(name));
#endif
    }

    internal static string EmbeddedHash(string name) =>
        typeof(GpuRuntime).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == name + "Sha256")?.Value
            ?? throw new InvalidDataException("This build is missing the checksum for " + name + ".");
}
