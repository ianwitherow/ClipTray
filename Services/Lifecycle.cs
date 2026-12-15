using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ClipTray.Services;

/// <summary>Records when ClipTray starts, that it is still alive, and why it stopped, so a
/// copy that quietly stops recording the clipboard is always explained (in errors.log) and
/// announced the next time it runs.</summary>
public static class Lifecycle
{
    private sealed class Session
    {
        public int Pid { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime LastAliveUtc { get; set; }
        public string? ExitReason { get; set; }
        /// <summary>The ending is not news (the user chose Exit, or signed out / shut down).</summary>
        public bool UserChoseExit { get; set; }
        /// <summary>The user explicitly closed ClipTray: the watchdog must not bring it back.</summary>
        public bool StayClosed { get; set; }
        public DateTime? ExitUtc { get; set; }
    }

    /// <summary>True if the last run ended with the user choosing Exit.</summary>
    public static bool UserAskedToStayClosed() => Read()?.StayClosed == true;

    private static readonly object Gate = new();
    private static Session? _current;
    private static string SessionPath => Path.Combine(AppSettings.DataDir, "session.json");

    /// <summary>Starts a new session record. Returns a sentence describing how the previous
    /// run ended if the user ought to hear about it, otherwise null.</summary>
    public static string? Begin(string[] args)
    {
        var previous = Read();
        _current = new Session
        {
            Pid = Environment.ProcessId,
            StartedUtc = DateTime.UtcNow,
            LastAliveUtc = DateTime.UtcNow
        };
        Write();

        ErrorLog.Write($"Started v{typeof(Lifecycle).Assembly.GetName().Version} from {Environment.ProcessPath}" +
                       (args.Length > 0 ? $" with {string.Join(' ', args)}" : ""));
        var notice = Describe(previous);
        if (notice != null) ErrorLog.Write($"Previous run did not end normally: {notice}");
        return notice;
    }

    private static string? Describe(Session? previous)
    {
        if (previous is null || previous.UserChoseExit) return null;

        if (previous.ExitReason is { } reason)
        {
            // Back within a minute (a redeploy, an update that restarts us): nothing much was
            // missed, so errors.log is enough and a popup would just be noise.
            if (previous.ExitUtc is { } exitUtc && DateTime.UtcNow - exitUtc < TimeSpan.FromMinutes(1))
            {
                ErrorLog.Write($"Back {(DateTime.UtcNow - exitUtc).TotalSeconds:0}s after being closed by {reason}");
                return null;
            }
            var at = previous.ExitUtc?.ToLocalTime() ?? previous.LastAliveUtc.ToLocalTime();
            return $"It was closed {When(at)} by {reason}.";
        }

        // No exit was recorded: the process was ended from outside (Task Manager, taskkill)
        // or died with the machine. The latter is not news: Windows went down too.
        DateTime bootUtc;
        try { bootUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64); }
        catch { bootUtc = DateTime.MinValue; }
        if (previous.LastAliveUtc < bootUtc) return null;

        return $"It stopped unexpectedly {When(previous.LastAliveUtc.ToLocalTime())} " +
               "without closing normally (it may have been ended from Task Manager).";
    }

    private static string When(DateTime local) =>
        local.Date == DateTime.Today ? $"at {local:h:mm tt}" : $"on {local:ddd d MMM} at {local:h:mm tt}";

    /// <summary>Called periodically so an exit that left no record can be dated.</summary>
    public static void Heartbeat()
    {
        if (_current is null || _current.ExitReason != null) return;
        _current.LastAliveUtc = DateTime.UtcNow;
        Write();
    }

    /// <summary>Records why this run is ending. The first reason recorded wins, so the
    /// generic "shutting down" from OnExit never overwrites the specific cause.</summary>
    public static void End(string reason, bool userChose = false, bool stayClosed = false)
    {
        if (_current is null || _current.ExitReason != null) return;
        _current.ExitReason = reason;
        _current.UserChoseExit = userChose;
        _current.StayClosed = stayClosed;
        _current.ExitUtc = DateTime.UtcNow;
        _current.LastAliveUtc = DateTime.UtcNow;
        Write();
        ErrorLog.Write($"Exiting: {reason}");
    }

    /// <summary>Best effort: names the process that launched us, for logging who sent --quit.</summary>
    public static string DescribeParent()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            var info = new Native.PROCESS_BASIC_INFORMATION();
            if (Native.NtQueryInformationProcess(self.Handle, 0, ref info,
                    System.Runtime.InteropServices.Marshal.SizeOf(info), out _) != 0)
                return "an unknown process";
            int parentPid = (int)info.InheritedFromUniqueProcessId;
            using var parent = Process.GetProcessById(parentPid);
            string path;
            try { path = parent.MainModule?.FileName ?? parent.ProcessName; }
            catch { path = parent.ProcessName; }
            return $"{path} (pid {parentPid})";
        }
        catch { return "an unknown process"; }
    }

    private static Session? Read()
    {
        try
        {
            return File.Exists(SessionPath)
                ? JsonSerializer.Deserialize<Session>(File.ReadAllText(SessionPath))
                : null;
        }
        catch { return null; }
    }

    private static void Write()
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                var tmp = SessionPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_current));
                File.Move(tmp, SessionPath, true);
            }
        }
        catch { }
    }
}
