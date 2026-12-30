using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace ClipTray.Services;

public class AppSettings
{
    // Global hotkey (WPF ModifierKeys / Key values)
    // Ctrl+Shift+X rather than Ctrl+Shift+V: browsers, VS Code and Office already use
    // Ctrl+Shift+V for "paste without formatting", and we should not steal that.
    public ModifierKeys HotkeyModifiers { get; set; } = ModifierKeys.Control | ModifierKeys.Shift;
    public Key HotkeyKey { get; set; } = Key.X;

    public bool StartWithWindows { get; set; }
    public bool HideOnFocusLoss { get; set; }
    /// <summary>Paste still goes to the previous app, but the window stays open afterwards.</summary>
    public bool KeepOpenAfterPaste { get; set; }
    public bool ShowAtCursor { get; set; } = true;
    public bool CaptureImages { get; set; } = true;
    public bool TrimWhitespace { get; set; }
    public bool ShowInTaskbar { get; set; }
    /// <summary>Leave the window (and its tooltips and menus) out of screen sharing, recordings
    /// and screenshots. On by default: a clipboard history is the last thing to flash up in
    /// a meeting.</summary>
    public bool HideFromCapture { get; set; } = true;
    /// <summary>Ask GitHub once a day whether a newer release is out.</summary>
    public bool CheckForUpdates { get; set; } = true;
    public DateTime? LastUpdateCheckUtc { get; set; }
    /// <summary>Newest version a "new version available" notification was shown for, so each
    /// release is announced once.</summary>
    public string? NotifiedUpdateVersion { get; set; }
    /// <summary>Set just before Setup starts an update; the next start reports how it went.</summary>
    public string? PendingUpdateVersion { get; set; }
    /// <summary>One-line rows with a date column, instead of the roomy two-line rows.
    /// Kept under the old "CompactList" JSON name so existing settings files carry over.</summary>
    [JsonPropertyName("CompactList")]
    public bool CompactTextList { get; set; } = true;
    /// <summary>Smaller tiles on the Images tab.</summary>
    public bool CompactImageList { get; set; } = true;

    public int MaxTextItems { get; set; } = 300;
    public int MaxImageItems { get; set; } = 60;
    public int PasteDelayMs { get; set; } = 90;
    /// <summary>Some terminals and legacy apps only accept Shift+Insert for paste.</summary>
    public bool UseShiftInsert { get; set; }

    public string Accent { get; set; } = "#7C6CF6";

    /// <summary>Optional explicit path to Greenshot.exe. Left empty we find it ourselves;
    /// set it by hand for a portable copy in an unusual place.</summary>
    public string GreenshotPath { get; set; } = "";

    /// <summary>Process names (no extension) whose copies are never recorded.</summary>
    public List<string> IgnoredProcesses { get; set; } = new()
    { "keepass", "keepassxc", "1password", "bitwarden", "dashlane", "lastpass", "protonpass" };

    // Window geometry is stored in physical pixels: unambiguous across mixed-DPI setups.
    public int WindowWidthPx { get; set; }
    public int WindowHeightPx { get; set; }
    public int WindowLeftPx { get; set; } = int.MinValue;
    public int WindowTopPx { get; set; } = int.MinValue;

    public bool FirstRunDone { get; set; }

    [JsonIgnore] public string IgnoredProcessesText
    {
        get => string.Join(", ", IgnoredProcesses);
        set => IgnoredProcesses = (value ?? "")
            .Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().Trim('"').Replace(".exe", "", StringComparison.OrdinalIgnoreCase))
            .Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ------------------------------------------------------------------ store
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Where settings, history and images live. Set CLIPTRAY_DATA to run portable
    /// (handy for testing, or for keeping a copy on a stick).</summary>
    public static string DataDir { get; } =
        Environment.GetEnvironmentVariable("CLIPTRAY_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipTray");

    public static string SettingsPath => Path.Combine(DataDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), Json) ?? new AppSettings();
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, SettingsPath, true);
        }
        catch { }
    }

    public string HotkeyDisplay => HotkeyText.Format(HotkeyModifiers, HotkeyKey);
}

public static class HotkeyText
{
    public static string Format(ModifierKeys mods, Key key)
    {
        if (key == Key.None) return "None";
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(key));
        return string.Join(" + ", parts);
    }

    public static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + ((int)key - (int)Key.NumPad0),
        Key.OemTilde => "`",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemPipe => "\\",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.Space => "Space",
        Key.Prior => "PgUp",
        Key.Next => "PgDn",
        _ => key.ToString()
    };
}
