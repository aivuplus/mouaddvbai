using Microsoft.Win32;
using NOVA.Logging;
using VlcCore = LibVLCSharp.Shared.Core;

namespace NOVA.Media;

/// <summary>
/// Loads LibVLC from the libvlc folder beside the program. The folder is given explicitly because in a
/// single-file build the assembly location that LibVLCSharp would look at is empty. When no LibVLC is bundled
/// (a slim build), an installed VideoLAN VLC of the same bitness is used instead, so playback still works.
/// </summary>
internal static class VlcInit
{
    private static readonly object Gate = new();
    private static bool _done;

    public static void Run()
    {
        lock (Gate)
        {
            if (_done) return;
            var dir = Path.Combine(AppContext.BaseDirectory, "libvlc", Environment.Is64BitProcess ? "win-x64" : "win-x86");
            if (!File.Exists(Path.Combine(dir, "libvlc.dll")))
            {
                var vlc = InstalledVlcDir();                       // fall back to a VLC the user installed
                if (vlc != null) { Log.Info($"LibVLC: using installed VLC at {vlc}"); dir = vlc; }
            }
            if (File.Exists(Path.Combine(dir, "libvlc.dll"))) VlcCore.Initialize(dir);
            else
            {
                Log.Warn($"LibVLC not found in {dir}; letting LibVLCSharp search");
                VlcCore.Initialize();
            }
            _done = true;
        }
    }

    /// <summary>The install folder of a VideoLAN VLC matching this process's bitness, if one has libvlc.dll.</summary>
    private static string? InstalledVlcDir()
    {
        var view = Environment.Is64BitProcess ? RegistryView.Registry64 : RegistryView.Registry32;
        foreach (var root in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(root, view);
                using var key = baseKey.OpenSubKey(@"SOFTWARE\VideoLAN\VLC");
                if (key?.GetValue("InstallDir") is string d && File.Exists(Path.Combine(d, "libvlc.dll"))) return d;
            }
            catch (Exception ex) { Log.Warn($"VLC registry lookup failed: {ex.Message}"); }
        }
        // ProgramFiles resolves to the folder matching this process's bitness, so the VLC found here has the right one.
        var guess = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC");
        if (File.Exists(Path.Combine(guess, "libvlc.dll"))) return guess;
        return null;
    }
}
