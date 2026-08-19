using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace ClipTray.Services;

/// <summary>Finds optional companion apps we can hand a clip off to.</summary>
public static class ExternalApps
{
    private static string? _greenshot;
    private static bool _greenshotSearched;

    /// <summary>Path to Greenshot.exe, or null if it is not installed.
    /// <paramref name="configured"/> is the optional GreenshotPath override from settings.</summary>
    public static string? Greenshot(string? configured = null)
    {
        if (configured is { Length: > 0 } && File.Exists(configured)) return configured;
        if (_greenshotSearched) return _greenshot;

        _greenshotSearched = true;
        _greenshot = FindGreenshot();
        return _greenshot;
    }

    private static string? FindGreenshot()
    {
        // App Paths is the app's own declaration of where it lives.
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            var value = ReadString(root, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\Greenshot.exe", null);
            if (Exe(value) is { } fromAppPaths) return fromAppPaths;
        }

        // Installer records (Greenshot ships as an Inno Setup package: "Greenshot_is1").
        string[] uninstallKeys =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Greenshot_is1",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Greenshot_is1"
        };
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            foreach (var key in uninstallKeys)
            {
                if (Exe(ReadString(root, key, "DisplayIcon")) is { } icon) return icon;
                var location = ReadString(root, key, "InstallLocation");
                if (location is { Length: > 0 } && Exe(Path.Combine(location, "Greenshot.exe")) is { } installed)
                    return installed;
            }

        // Usual folders, including a per-user install.
        foreach (var folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
                 })
        {
            if (folder is { Length: > 0 } && Exe(Path.Combine(folder, "Greenshot", "Greenshot.exe")) is { } found)
                return found;
        }

        // Last resort: ask the copy that is already running (covers portable installs).
        try
        {
            foreach (var process in Process.GetProcessesByName("Greenshot"))
            {
                using (process)
                {
                    try
                    {
                        if (Exe(process.MainModule?.FileName) is { } running) return running;
                    }
                    catch { }
                }
            }
        }
        catch { }

        return null;
    }

    private static string? ReadString(RegistryKey root, string subKey, string? valueName)
    {
        try
        {
            using var key = root.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch { return null; }
    }

    private static string? Exe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = path.Trim().Trim('"');
        // DisplayIcon values sometimes carry an icon index: "C:\...\Greenshot.exe,0"
        int comma = path.LastIndexOf(',');
        if (comma > 3 && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) path = path[..comma];
        return File.Exists(path) ? path : null;
    }
}
