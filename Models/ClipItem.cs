using System.ComponentModel;
using System.IO;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClipTray.Models;

public enum ClipKind { Text, Image }

public class ClipItem : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public ClipKind Kind { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Full text for Text clips.</summary>
    public string? Text { get; set; }

    /// <summary>Friendly source app name, e.g. "Visual Studio Code".</summary>
    public string? SourceApp { get; set; }
    public string? SourceExe { get; set; }

    // Image clips
    public string? ImageFile { get; set; }
    public string? ThumbFile { get; set; }
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public long ByteSize { get; set; }
    /// <summary>Content hash, used to collapse repeated copies of the same image.</summary>
    public string? Hash { get; set; }

    public const int NoteMaxLength = 100;

    private string? _note;
    /// <summary>Short user-written label ("github token"), shown on the row and searchable.</summary>
    public string? Note
    {
        get => _note;
        set
        {
            var v = value?.Trim();
            if (string.IsNullOrEmpty(v)) v = null;
            else if (v.Length > NoteMaxLength) v = v[..NoteMaxLength];
            if (_note == v) return;
            _note = v;
            Raise(nameof(Note));
            Raise(nameof(Tooltip));
        }
    }

    private bool _pinned;
    public bool Pinned
    {
        get => _pinned;
        set { if (_pinned != value) { _pinned = value; Raise(nameof(Pinned)); } }
    }

    private DateTime _lastUsedUtc;
    public DateTime LastUsedUtc
    {
        get => _lastUsedUtc == default ? CreatedUtc : _lastUsedUtc;
        set { _lastUsedUtc = value; Raise(nameof(LastUsedUtc)); }
    }

    public int UseCount { get; set; }

    // ---------------------------------------------------------------- derived

    private string? _preview;
    private string? _oneLine;
    private string? _tag;
    private bool _tagComputed;

    /// <summary>Up to two lines, keeping real line breaks. Used by the detailed row.</summary>
    [JsonIgnore]
    public string Preview
    {
        get
        {
            if (_preview != null) return _preview;
            _preview = BuildPreview();
            return _preview;
        }
    }

    private string BuildPreview()
    {
        {
            if (Kind == ClipKind.Image) return $"{PixelWidth} x {PixelHeight}";
            var t = (Text ?? string.Empty).Trim();
            if (t.Length == 0) return "(whitespace)";
            // Keep line breaks - the row wraps to two lines and trims the rest - but squeeze
            // blank runs and tab-indentation so a code snippet still reads at this size.
            t = t.Replace("\r\n", "\n").Replace('\r', '\n');
            t = Regex.Replace(t, @"\n{2,}", "\n");
            t = Regex.Replace(t, @"[ \t]{2,}", " ");
            t = Regex.Replace(t, @"\n[ \t]+", "\n");
            return t.Length > 400 ? t[..400] + "…" : t;
        }
    }

    /// <summary>Everything squeezed onto one line, for the compact row.</summary>
    [JsonIgnore]
    public string OneLine
    {
        get
        {
            if (_oneLine != null) return _oneLine;
            if (Kind == ClipKind.Image) return _oneLine = $"{PixelWidth} x {PixelHeight}";
            var t = (Text ?? string.Empty).Trim();
            if (t.Length == 0) return _oneLine = "(whitespace)";
            if (t.Length > 300) t = t[..300];
            _oneLine = Regex.Replace(t, @"\s+", " ");
            return _oneLine;
        }
    }

    [JsonIgnore] public int LineCount => Kind == ClipKind.Image ? 0
        : (Text ?? string.Empty).Count(c => c == '\n') + 1;

    [JsonIgnore] public int CharCount => Text?.Length ?? 0;

    [JsonIgnore]
    public string Meta
    {
        get
        {
            if (Kind == ClipKind.Image)
                return $"{PixelWidth}×{PixelHeight} · {FormatBytes(ByteSize)}";
            var parts = new List<string>();
            if (LineCount > 1) parts.Add($"{LineCount} lines");
            parts.Add(CharCount == 1 ? "1 char" : $"{CharCount:N0} chars");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Short type chip shown on the row: URL, HEX, PATH, EMAIL, NUM, CODE.</summary>
    [JsonIgnore]
    public string? Tag
    {
        get
        {
            if (_tagComputed) return _tag;
            _tagComputed = true;
            _tag = BuildTag();
            return _tag;
        }
    }

    private string? BuildTag()
    {
        {
            if (Kind == ClipKind.Image) return null;
            var t = (Text ?? string.Empty).Trim();
            if (t.Length == 0 || t.Length > 4096) return null;
            if (Regex.IsMatch(t, @"^(https?|ftp)://\S+$", RegexOptions.IgnoreCase)) return "LINK";
            if (Regex.IsMatch(t, @"^#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$")
                || Regex.IsMatch(t, @"^rgba?\(\s*\d+\s*,\s*\d+\s*,\s*\d+\s*(,\s*[\d.]+\s*)?\)$", RegexOptions.IgnoreCase))
                return "COLOR";
            if (Regex.IsMatch(t, @"^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}$")) return "EMAIL";
            if (Regex.IsMatch(t, @"^([a-zA-Z]:\\|\\\\)[^\r\n]+$") || Regex.IsMatch(t, @"^/(?:[\w.-]+/)*[\w.-]+$")) return "PATH";
            if (Regex.IsMatch(t, @"^-?[\d,]+(\.\d+)?$")) return "NUM";
            if (LineCount > 2 && Regex.IsMatch(t, @"[{};=>]\s*$|^\s*(def|class|function|public|private|const|let|var|import|using|if|for)\b", RegexOptions.Multiline))
                return "CODE";
            return null;
        }
    }

    private Brush? _swatch;
    private bool _swatchComputed;

    /// <summary>Brush for the COLOR chip so hex codes show their actual colour.</summary>
    [JsonIgnore]
    public Brush? Swatch
    {
        get
        {
            if (_swatchComputed) return _swatch;
            _swatchComputed = true;
            if (Tag != "COLOR") return null;
            try
            {
                var conv = ColorConverter.ConvertFromString((Text ?? "").Trim());
                if (conv is Color c)
                {
                    var brush = new SolidColorBrush(c);
                    brush.Freeze();
                    return _swatch = brush;
                }
            }
            catch { }
            return null;
        }
    }

    [JsonIgnore]
    public string TimeAgo
    {
        get
        {
            var span = DateTime.UtcNow - CreatedUtc;
            if (span.TotalSeconds < 45) return "just now";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
            if (span.TotalDays < 7) return $"{(int)span.TotalDays}d ago";
            return CreatedUtc.ToLocalTime().ToString("d MMM");
        }
    }

    /// <summary>Narrow stamp for the compact row's date column: a relative time while it is
    /// still today, a plain date after that.</summary>
    [JsonIgnore]
    public string ShortStamp
    {
        get
        {
            var local = CreatedUtc.ToLocalTime();
            var span = DateTime.UtcNow - CreatedUtc;
            if (span.TotalSeconds < 45) return "now";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m";
            if (local.Date == DateTime.Today) return $"{(int)span.TotalHours}h";
            if (local.Year == DateTime.Now.Year) return local.ToString("d MMM");
            return local.ToString("d MMM yy");
        }
    }

    [JsonIgnore] public string FullTimestamp => CreatedUtc.ToLocalTime().ToString("dddd d MMM yyyy, h:mm:ss tt");

    [JsonIgnore] public string ImageTimestamp => CreatedUtc.ToLocalTime().ToString("d MMM · h:mm tt");

    [JsonIgnore]
    public string Tooltip
    {
        get
        {
            var note = Note is { Length: > 0 } ? $"Note: {Note}\n\n" : "";
            return Kind == ClipKind.Image
                ? note + $"{PixelWidth}×{PixelHeight} · {FormatBytes(ByteSize)}\n{FullTimestamp}"
                : note + (Text is { Length: > 0 }
                    ? (Text.Length > 1200 ? Text[..1200] + "\n…" : Text) + $"\n\n{Meta} · {FullTimestamp}"
                    : FullTimestamp);
        }
    }

    private BitmapSource? _thumb;
    [JsonIgnore]
    public BitmapSource? Thumb
    {
        get
        {
            if (_thumb != null || Kind != ClipKind.Image) return _thumb;
            var path = ThumbFile is { Length: > 0 } && File.Exists(ThumbFile) ? ThumbFile : ImageFile;
            if (path is null || !File.Exists(path)) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.DecodePixelWidth = 320;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                _thumb = bmp;
            }
            catch { }
            return _thumb;
        }
    }

    [JsonIgnore] public ImageSource? SourceIcon => Services.AppIcons.Get(SourceExe);

    public static string FormatBytes(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:0.#} KB",
        _ => $"{b / (1024.0 * 1024):0.#} MB"
    };

    public void RefreshTime()
    {
        Raise(nameof(TimeAgo));
        Raise(nameof(ShortStamp));
    }

    public void RefreshAll()
    {
        _thumb = null;
        _preview = null;
        _oneLine = null;
        _tag = null;
        _tagComputed = false;
        _swatch = null;
        _swatchComputed = false;
        Raise(string.Empty);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
