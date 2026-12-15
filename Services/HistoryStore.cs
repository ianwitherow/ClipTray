using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipTray.Models;

namespace ClipTray.Services;

/// <summary>Owns the two histories, their on-disk representation and the image files.</summary>
public class HistoryStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AppSettings _settings;
    private readonly DispatcherTimer _saveTimer;

    /// <summary>Raised when items changed order in place (a re-copy floating back to the top),
    /// which collection change notifications alone would not surface.</summary>
    public event Action? Resorted;

    public ObservableCollection<ClipItem> TextItems { get; } = new();
    public ObservableCollection<ClipItem> ImageItems { get; } = new();

    public static string ImagesDir { get; } = Path.Combine(AppSettings.DataDir, "images");
    public static string ThumbsDir { get; } = Path.Combine(AppSettings.DataDir, "thumbs");
    private static string HistoryPath => Path.Combine(AppSettings.DataDir, "history.json");

    public HistoryStore(AppSettings settings)
    {
        _settings = settings;
        Directory.CreateDirectory(ImagesDir);
        Directory.CreateDirectory(ThumbsDir);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveNow(); };
    }

    private sealed class Payload
    {
        public List<ClipItem> Text { get; set; } = new();
        public List<ClipItem> Images { get; set; } = new();
    }

    /// <summary>Set when history.json existed but could not be read. The unreadable file has
    /// been copied here so the next save cannot destroy it.</summary>
    public string? LoadFailureBackup { get; private set; }

    public void Load()
    {
        // A stray .tmp means a save was cut off before the rename; the real file is the
        // previous good save, so the leftover is just noise.
        try { File.Delete(HistoryPath + ".tmp"); } catch { }

        try
        {
            if (!File.Exists(HistoryPath)) return;
            var payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(HistoryPath), Json)
                ?? throw new InvalidDataException("history.json deserialised to null");

            foreach (var it in payload.Text) TextItems.Add(it);
            foreach (var it in payload.Images)
            {
                // Drop entries whose backing file vanished (temp cleaners, manual deletes).
                if (it.ImageFile is { Length: > 0 } && File.Exists(it.ImageFile)) ImageItems.Add(it);
            }
        }
        catch (Exception ex)
        {
            // Never carry on as if history were empty: the next save would overwrite the file
            // and the orphan sweep would delete every image. Keep a copy, skip the sweep.
            ErrorLog.Write("Could not load history.json", ex);
            TextItems.Clear();
            ImageItems.Clear();
            try
            {
                var backup = Path.Combine(AppSettings.DataDir,
                    $"history.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.Copy(HistoryPath, backup, false);
                LoadFailureBackup = backup;
            }
            catch (Exception copyEx)
            {
                ErrorLog.Write("Could not back up unreadable history.json", copyEx);
                LoadFailureBackup = HistoryPath;
                _saveBlocked = true;   // no backup exists, so the original must not be replaced
            }
            return;
        }
        PruneOrphanFiles();
    }

    private bool _saveBlocked;

    public void QueueSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private readonly SemaphoreSlim _saveGate = new(1, 1);

    /// <summary>Serialises and writes on a worker thread: with a few thousand clips the JSON is
    /// megabytes, and the UI should never wait for the disk.</summary>
    public void SaveNow()
    {
        var payload = Snapshot();
        _ = Task.Run(() => Write(payload));
    }

    /// <summary>Same thing, but finishes before returning. Used on exit.</summary>
    public void SaveBlocking()
    {
        _saveTimer.Stop();
        Write(Snapshot());
    }

    /// <summary>Copies the two lists (references only) so the writer never enumerates a
    /// collection the UI is still changing.</summary>
    private Payload Snapshot() => new() { Text = TextItems.ToList(), Images = ImageItems.ToList() };

    private void Write(Payload payload)
    {
        if (_saveBlocked) return;
        _saveGate.Wait();
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            var tmp = HistoryPath + ".tmp";
            var json = JsonSerializer.Serialize(payload, Json);

            // Antivirus and sync tools briefly lock freshly written files; retry rather than
            // silently dropping the save.
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(fs))
                    {
                        writer.Write(json);
                        writer.Flush();
                        fs.Flush(flushToDisk: true);   // survive a power cut, not just a crash
                    }
                    File.Move(tmp, HistoryPath, true);
                    break;
                }
                catch (IOException) when (attempt < 5)
                {
                    Thread.Sleep(150 * attempt);
                }
            }
        }
        catch (Exception ex) { ErrorLog.Write("Saving history failed", ex); }
        finally { _saveGate.Release(); }
    }

    // ------------------------------------------------------------------- text

    public ClipItem? AddText(string text, string? exePath)
    {
        if (_settings.TrimWhitespace) text = text.Trim();
        if (string.IsNullOrEmpty(text)) return null;

        var existing = TextItems.FirstOrDefault(i => string.Equals(i.Text, text, StringComparison.Ordinal));
        if (existing != null)
        {
            // Re-copying something is a signal it matters: float it back to the top.
            existing.CreatedUtc = DateTime.UtcNow;
            existing.UseCount++;
            existing.RefreshAll();
            int idx = TextItems.IndexOf(existing);
            if (idx > 0) TextItems.Move(idx, 0);
            Resorted?.Invoke();
            QueueSave();
            return existing;
        }

        var item = new ClipItem
        {
            Kind = ClipKind.Text,
            Text = text,
            SourceExe = exePath,
            SourceApp = AppIcons.FriendlyName(exePath)
        };
        TextItems.Insert(0, item);
        Trim(TextItems, _settings.MaxTextItems);
        QueueSave();
        return item;
    }

    /// <summary>Floats clips that were pasted or copied from the window back to the top, as
    /// copying them again would: they are on the clipboard now, so they belong with the most
    /// recent copies. Each takes the moment it was used as its time. Pinned clips keep their
    /// place in the pinned group.</summary>
    public void Promote(IEnumerable<ClipItem> items)
    {
        bool moved = false;
        // Oldest use first, so the most recent one ends up on top.
        foreach (var item in items.Distinct().Where(i => !i.Pinned).OrderBy(i => i.LastUsedUtc))
        {
            var list = item.Kind == ClipKind.Text ? TextItems : ImageItems;
            int idx = list.IndexOf(item);
            if (idx < 0) continue;   // deleted since
            item.CreatedUtc = item.LastUsedUtc;
            item.RefreshAll();
            if (idx > 0) list.Move(idx, 0);
            moved = true;
        }
        if (!moved) return;
        Resorted?.Invoke();
        QueueSave();
    }

    // ------------------------------------------------------------------ image

    public ClipItem? AddImage(BitmapSource image, string? exePath)
    {
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            var bytes = ms.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes));

            var existing = ImageItems.FirstOrDefault(i => i.Hash == hash);
            if (existing != null)
            {
                existing.CreatedUtc = DateTime.UtcNow;
                existing.UseCount++;
                existing.RefreshAll();
                int idx = ImageItems.IndexOf(existing);
                if (idx > 0) ImageItems.Move(idx, 0);
                Resorted?.Invoke();
                QueueSave();
                return existing;
            }

            var item = new ClipItem
            {
                Kind = ClipKind.Image,
                SourceExe = exePath,
                SourceApp = AppIcons.FriendlyName(exePath),
                PixelWidth = image.PixelWidth,
                PixelHeight = image.PixelHeight,
                ByteSize = bytes.Length,
                Hash = hash
            };
            item.ImageFile = Path.Combine(ImagesDir, item.Id + ".png");
            File.WriteAllBytes(item.ImageFile, bytes);
            item.ThumbFile = WriteThumb(item, image);

            ImageItems.Insert(0, item);
            Trim(ImageItems, _settings.MaxImageItems);
            QueueSave();
            return item;
        }
        catch { return null; }
    }

    private static string? WriteThumb(ClipItem item, BitmapSource image)
    {
        try
        {
            const int max = 320;
            double scale = Math.Min(1.0, (double)max / Math.Max(image.PixelWidth, image.PixelHeight));
            BitmapSource thumb = scale < 1.0
                ? new TransformedBitmap(image, new System.Windows.Media.ScaleTransform(scale, scale))
                : image;

            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(thumb));
            var path = Path.Combine(ThumbsDir, item.Id + ".png");
            using var fs = File.Create(path);
            enc.Save(fs);
            return path;
        }
        catch { return null; }
    }

    /// <summary>Copies an image out to a friendly filename so "Copy as File" pastes something sane.</summary>
    public static string? ExportForFileCopy(ClipItem item)
    {
        if (item.ImageFile is null || !File.Exists(item.ImageFile)) return null;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "ClipTray");
            Directory.CreateDirectory(dir);
            var stamp = item.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HHmmss");
            var target = Path.Combine(dir, $"Clip {stamp}.png");
            File.Copy(item.ImageFile, target, true);
            return target;
        }
        catch { return item.ImageFile; }
    }

    // ----------------------------------------------------------------- delete

    private sealed record Removal(List<(int Index, ClipItem Item)> Entries);

    private readonly List<Removal> _undo = new();
    private const int UndoDepth = 12;

    /// <summary>Deletes the given items. Files stay on disk until the undo entry is evicted, so
    /// Ctrl+Z can always bring them back.</summary>
    public int Remove(IEnumerable<ClipItem> items)
    {
        var entries = new List<(int, ClipItem)>();
        foreach (var item in items.ToList())
        {
            var target = item.Kind == ClipKind.Text ? TextItems : ImageItems;
            int idx = target.IndexOf(item);
            if (idx < 0) continue;
            entries.Add((idx, item));
            target.RemoveAt(idx);
        }
        if (entries.Count > 0) PushUndo(new Removal(entries));
        QueueSave();
        return entries.Count;
    }

    public int Clear(ClipKind kind, bool keepPinned = true)
    {
        var target = kind == ClipKind.Text ? TextItems : ImageItems;
        var doomed = target.Where(i => !keepPinned || !i.Pinned).ToList();
        return Remove(doomed);
    }

    /// <summary>Undoes the most recent delete or clear. Returns how many items came back.</summary>
    public int Undo()
    {
        if (_undo.Count == 0) return 0;
        var last = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);

        foreach (var (idx, item) in last.Entries.OrderBy(e => e.Index))
        {
            var target = item.Kind == ClipKind.Text ? TextItems : ImageItems;
            target.Insert(Math.Clamp(idx, 0, target.Count), item);
        }
        QueueSave();
        return last.Entries.Count;
    }

    public bool CanUndo => _undo.Count > 0;

    private void PushUndo(Removal removal)
    {
        _undo.Add(removal);
        while (_undo.Count > UndoDepth)
        {
            Purge(_undo[0]);
            _undo.RemoveAt(0);
        }
    }

    private static void Purge(Removal removal)
    {
        foreach (var (_, item) in removal.Entries)
            if (item.Kind == ClipKind.Image) DeleteFiles(item);
    }

    /// <summary>Called on exit: nothing is undoable across sessions, so free the disk.</summary>
    public void PurgeUndoHistory()
    {
        foreach (var r in _undo) Purge(r);
        _undo.Clear();
    }

    private static void DeleteFiles(ClipItem item)
    {
        foreach (var f in new[] { item.ImageFile, item.ThumbFile })
        {
            try { if (f is { Length: > 0 } && File.Exists(f)) File.Delete(f); } catch { }
        }
    }

    private static void Trim(ObservableCollection<ClipItem> list, int max)
    {
        if (max < 5) max = 5;
        for (int i = list.Count - 1; i >= 0 && list.Count(x => !x.Pinned) > max; i--)
        {
            if (list[i].Pinned) continue;
            var victim = list[i];
            list.RemoveAt(i);
            if (victim.Kind == ClipKind.Image) DeleteFiles(victim);
        }
    }

    public void EnforceLimits()
    {
        Trim(TextItems, _settings.MaxTextItems);
        Trim(ImageItems, _settings.MaxImageItems);
        QueueSave();
    }

    /// <summary>Deletes image/thumb files no history entry refers to any more.</summary>
    private void PruneOrphanFiles()
    {
        try
        {
            var keep = new HashSet<string>(
                ImageItems.SelectMany(i => new[] { i.ImageFile, i.ThumbFile })
                          .Where(s => s is { Length: > 0 })!,
                StringComparer.OrdinalIgnoreCase);

            foreach (var dir in new[] { ImagesDir, ThumbsDir })
                foreach (var f in Directory.EnumerateFiles(dir, "*.png"))
                    if (!keep.Contains(f)) { try { File.Delete(f); } catch { } }
        }
        catch { }
    }
}
