using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ClipTray.Services;

/// <summary>All reads from / writes to the system clipboard. Everything is retried because the
/// clipboard is a shared, frequently-locked resource.</summary>
public static class ClipboardIO
{
    // Formats used by password managers and browsers to opt out of clipboard history.
    private static readonly string[] SecretMarkers =
    {
        "ExcludeClipboardContentFromMonitorProcessing",
        "CanIncludeInClipboardHistory",
        "CanUploadToCloudClipboard",
        "Clipboard Viewer Ignore"
    };

    public sealed record Snapshot(string? Text, BitmapSource? Image, bool Sensitive);

    private static T? Retry<T>(Func<T?> fn, int attempts = 8)
    {
        for (int i = 0; i < attempts; i++)
        {
            try { return fn(); }
            catch (COMException) { Thread.Sleep(20 + i * 15); }
            catch (ExternalException) { Thread.Sleep(20 + i * 15); }
        }
        return default;
    }

    public static Snapshot Read(bool includeImages)
    {
        var data = Retry(() => System.Windows.Clipboard.GetDataObject());
        if (data is null) return new Snapshot(null, null, false);

        foreach (var marker in SecretMarkers)
        {
            try
            {
                if (!data.GetDataPresent(marker)) continue;
                var v = data.GetData(marker);
                // Presence alone means "don't track", except the two boolean-ish markers
                if (marker is "CanIncludeInClipboardHistory" or "CanUploadToCloudClipboard")
                {
                    if (v is int i && i == 0) return new Snapshot(null, null, true);
                    if (v is MemoryStream ms && ms.Length > 0 && ms.ToArray()[0] == 0)
                        return new Snapshot(null, null, true);
                    continue;
                }
                return new Snapshot(null, null, true);
            }
            catch { }
        }

        string? text = null;
        try
        {
            if (data.GetDataPresent(DataFormats.UnicodeText))
                text = data.GetData(DataFormats.UnicodeText) as string;
            else if (data.GetDataPresent(DataFormats.Text))
                text = data.GetData(DataFormats.Text) as string;

            if (string.IsNullOrEmpty(text) && data.GetDataPresent(DataFormats.FileDrop)
                && data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                text = string.Join(Environment.NewLine, files);
        }
        catch { }

        BitmapSource? image = null;
        if (includeImages && string.IsNullOrEmpty(text))
        {
            image = Retry<BitmapSource?>(() =>
            {
                // PNG first: keeps alpha and avoids the black-background DIB problem.
                if (data.GetDataPresent("PNG") && data.GetData("PNG") is MemoryStream png && png.Length > 0)
                {
                    png.Position = 0;
                    var dec = new PngBitmapDecoder(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    if (dec.Frames.Count > 0) { var f = dec.Frames[0]; f.Freeze(); return f; }
                }
                if (System.Windows.Clipboard.ContainsImage())
                {
                    var img = System.Windows.Clipboard.GetImage();
                    img?.Freeze();
                    return img;
                }
                return null;
            });
        }

        return new Snapshot(text, image, false);
    }

    public static void SetText(string text)
    {
        Retry<object?>(() =>
        {
            var obj = new DataObject();
            obj.SetData(DataFormats.UnicodeText, text);
            obj.SetData(DataFormats.Text, text);
            System.Windows.Clipboard.SetDataObject(obj, true);
            return null;
        });
    }

    public static void SetImage(BitmapSource image, string? pngPath)
    {
        Retry<object?>(() =>
        {
            var obj = new DataObject();
            obj.SetImage(image);
            if (pngPath is { Length: > 0 } && File.Exists(pngPath))
            {
                var bytes = File.ReadAllBytes(pngPath);
                obj.SetData("PNG", new MemoryStream(bytes), false);
            }
            System.Windows.Clipboard.SetDataObject(obj, true);
            return null;
        });
    }

    /// <summary>Puts real files on the clipboard so they can be pasted into Explorer, chat apps, etc.</summary>
    public static void SetFiles(IEnumerable<string> paths)
    {
        Retry<object?>(() =>
        {
            var list = new StringCollection();
            foreach (var p in paths) list.Add(p);
            var obj = new DataObject();
            obj.SetFileDropList(list);
            // 5 == DROPEFFECT_COPY | DROPEFFECT_LINK-ish: tells the shell this is a copy, not a move.
            obj.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(5)), false);
            System.Windows.Clipboard.SetDataObject(obj, true);
            return null;
        });
    }

    public static void Clear() => Retry<object?>(() => { System.Windows.Clipboard.Clear(); return null; });
}
