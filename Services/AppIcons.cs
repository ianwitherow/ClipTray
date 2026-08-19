using System.Diagnostics;
using System.IO;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClipTray.Services;

/// <summary>Small cache of executable icons + friendly names, used for the "copied from" chip.</summary>
public static class AppIcons
{
    private static readonly Dictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> NameCache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Get(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        if (IconCache.TryGetValue(exePath, out var cached)) return cached;

        ImageSource? result = null;
        try
        {
            if (File.Exists(exePath))
            {
                using var ico = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (ico != null)
                {
                    result = Imaging.CreateBitmapSourceFromHIcon(
                        ico.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    result.Freeze();
                }
            }
        }
        catch { }

        IconCache[exePath] = result;
        return result;
    }

    public static string FriendlyName(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return "Unknown";
        if (NameCache.TryGetValue(exePath, out var cached)) return cached;

        var file = Path.GetFileNameWithoutExtension(exePath);

        // Well-known executables first: their file descriptions are long or unhelpful.
        string? name = file.ToLowerInvariant() switch
        {
            "chrome" => "Chrome",
            "msedge" => "Edge",
            "firefox" => "Firefox",
            "code" => "VS Code",
            "devenv" => "Visual Studio",
            "windowsterminal" or "wt" or "openconsole" => "Terminal",
            "explorer" => "Explorer",
            "notepad" => "Notepad",
            "olk" or "outlook" => "Outlook",
            "ms-teams" or "teams" => "Teams",
            "winword" => "Word",
            "excel" => "Excel",
            "powershell" or "pwsh" => "PowerShell",
            "snippingtool" or "screenclippinghost" => "Snipping Tool",
            _ => null
        };

        if (name is null)
        {
            try
            {
                var desc = FileVersionInfo.GetVersionInfo(exePath).FileDescription?.Trim();
                if (desc is { Length: > 0 })
                {
                    if (desc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) desc = desc[..^4];
                    if (desc.Length is > 0 and < 40) name = desc;
                }
            }
            catch { }
        }

        name ??= file;

        NameCache[exePath] = name;
        return name;
    }
}
