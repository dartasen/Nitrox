#if NITROX_EOS
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Epic.OnlineServices;
using Nitrox.Model.Helper;
using Nitrox.Model.Networking.P2P;

namespace Nitrox.Eos;

internal static class EosNativeLibrary
{
    /// <summary>
    ///     Loads the SDK library that matches this process and connects the C# SDK to it.
    /// </summary>
    /// <exception cref="P2PException">The library is missing or can't be loaded.</exception>
    public static void Load()
    {
        string fileName = GetFileName();
        string[] candidates = GetDirectories().Select(directory => Path.GetFullPath(Path.Combine(directory, fileName))).Distinct().ToArray();
        string path = candidates.FirstOrDefault(File.Exists) ?? throw new P2PException(P2PError.UNAVAILABLE, $"Epic Online Services library not found at: {string.Join(", ", candidates)}");
        try
        {
            Bindings.Hook(NativeLoader.Load(path), NativeLoader.GetExport);
        }
        catch (Exception ex) when (ex is not P2PException)
        {
            throw new P2PException(P2PError.UNAVAILABLE, $"Epic Online Services library could not be loaded from '{path}': {ex.Message}", ex);
        }
    }

    private static string GetFileName()
    {
        bool isArm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return isArm ? "EOSSDK-Win64-Shippingarm64.dll" : "EOSSDK-Win64-Shipping.dll";
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "libEOSSDK-Mac-Shipping.dylib";
        }
        return isArm ? "libEOSSDK-LinuxArm64-Shipping.so" : "libEOSSDK-Linux-Shipping.so";
    }

    private static IEnumerable<string> GetDirectories()
    {
        yield return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lib", "eos");
        if (NitroxUser.LauncherPath is { Length: > 0 } launcherPath)
        {
            yield return Path.Combine(launcherPath, "lib", "eos");
        }
    }

#if NET
    private static class NativeLoader
    {
        public static IntPtr Load(string path) => NativeLibrary.Load(path);

        public static IntPtr GetExport(IntPtr library, string name) => NativeLibrary.TryGetExport(library, name, out IntPtr address) ? address : IntPtr.Zero;
    }
#else
    /// <remarks>The game only runs on Windows and macOS.</remarks>
    private static class NativeLoader
    {
        private const int RTLD_NOW = 2;
        private static readonly bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public static IntPtr Load(string path)
        {
            IntPtr library = isWindows ? LoadLibrary(path) : DlOpen(path, RTLD_NOW);
            if (library == IntPtr.Zero)
            {
                throw new DllNotFoundException(isWindows ? $"Error code {Marshal.GetLastWin32Error()}" : Marshal.PtrToStringAnsi(DlError()));
            }
            return library;
        }

        public static IntPtr GetExport(IntPtr library, string name) => isWindows ? GetProcAddress(library, name) : DlSym(library, name);

        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string path);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr library, string name);

        [DllImport("libSystem.dylib", EntryPoint = "dlopen")]
        private static extern IntPtr DlOpen(string path, int mode);

        [DllImport("libSystem.dylib", EntryPoint = "dlsym")]
        private static extern IntPtr DlSym(IntPtr library, string name);

        [DllImport("libSystem.dylib", EntryPoint = "dlerror")]
        private static extern IntPtr DlError();
    }
#endif
}
#endif
