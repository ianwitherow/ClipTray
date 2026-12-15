using System.IO;
using System.Text;

namespace ClipTray.Services;

/// <summary>Appends problems to errors.log in the data folder. Never throws: it is called from
/// crash handlers and save paths where a second failure would only make things worse.</summary>
public static class ErrorLog
{
    private static readonly object Gate = new();
    public static string PathName => Path.Combine(AppSettings.DataDir, "errors.log");

    public static void Write(string context, Exception? ex = null)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                var text = ex is null ? context : $"{context}: {ex}";
                File.AppendAllText(PathName,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [pid {Environment.ProcessId}] {text}{Environment.NewLine}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch { }
    }
}
