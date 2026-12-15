using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace ClipTray.Services;

/// <summary>Run-at-logon support.
/// When we are elevated we register a Scheduled Task with "highest privileges" - that is the only
/// way an admin-level app can start at logon without a UAC prompt, and running elevated is what
/// lets the hotkey and the synthetic paste work against elevated windows.
/// Without elevation we fall back to the classic Run key.</summary>
public static class Autostart
{
    private const string TaskName = "ClipTray Autostart";
    private const string WatchdogTaskName = "ClipTray Watchdog";
    private const string WatchdogInterval = "PT3M";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "ClipTray";

    public static string ExePath =>
        Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName;

    public static bool UsesScheduledTask => Native.IsElevated();

    public static bool IsEnabled()
    {
        if (TaskExists()) return true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValue) is string s && s.Contains("ClipTray", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static bool Set(bool enabled, out string? error)
    {
        error = null;
        try
        {
            if (!enabled)
            {
                RemoveTask();
                RemoveRunKey();
                return true;
            }

            if (UsesScheduledTask && CreateTask())
            {
                RemoveRunKey();
                return true;
            }

            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
            key!.SetValue(RunValue, $"\"{ExePath}\" --tray");
            if (UsesScheduledTask)
                error = "Registered via the Run key. Windows may show a UAC prompt at sign-in.";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Keeps an existing task pointing at the current exe (after a move or update).</summary>
    public static void RefreshIfNeeded()
    {
        // A portable or test copy (own data folder) must never steal the main copy's
        // sign-in task: that would start the wrong exe, against the real data, at logon.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLIPTRAY_DATA"))) return;
        if (!TaskExists()) return;
        try
        {
            // Rebuild both tasks if either is missing or points at a different exe. This is
            // also how installs from before the watchdog existed get one.
            bool PointsHere(string name) =>
                RunSchTasks($"/Query /TN \"{name}\" /XML", out int code) is { } xml && code == 0
                && xml.Contains(ExePath, StringComparison.OrdinalIgnoreCase);

            if (PointsHere(TaskName) && PointsHere(WatchdogTaskName)) return;
            if (!CreateTask()) ErrorLog.Write("Could not refresh the autostart/watchdog tasks");
        }
        catch (Exception ex) { ErrorLog.Write("Refreshing autostart tasks failed", ex); }
    }

    private static bool TaskExists() => RunSchTasks($"/Query /TN \"{TaskName}\"", out int code) is not null && code == 0;

    private static bool CreateTask() => CreateLogonTask() && CreateWatchdogTask();

    /// <summary>A second task that starts ClipTray with --watchdog every few minutes while the
    /// user is signed in. If ClipTray is already running, that copy exits at once; if it is
    /// not (killed, closed by an installer, a relaunch that failed), it takes over. It does not
    /// override the user choosing Exit: see the --watchdog handling in App.</summary>
    private static bool CreateWatchdogTask()
    {
        var user = Environment.UserDomainName + "\\" + Environment.UserName;
        var start = DateTime.Now.AddMinutes(3).ToString("yyyy-MM-ddTHH:mm:ss");
        var xml = $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Restarts ClipTray if it stopped without you choosing Exit, so the clipboard is never left unrecorded.</Description>
    <URI>\{WatchdogTaskName}</URI>
  </RegistrationInfo>
  <Triggers>
    <TimeTrigger>
      <StartBoundary>{start}</StartBoundary>
      <Enabled>true</Enabled>
      <Repetition>
        <Interval>{WatchdogInterval}</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </TimeTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{Escape(user)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>6</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{Escape(ExePath)}</Command>
      <Arguments>--watchdog</Arguments>
      <WorkingDirectory>{Escape(Path.GetDirectoryName(ExePath) ?? "")}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
        return RegisterTaskXml(WatchdogTaskName, xml);
    }

    private static bool RegisterTaskXml(string name, string xml)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"ClipTray.{Guid.NewGuid():N}.task.xml");
        try
        {
            File.WriteAllText(tmp, xml, new UnicodeEncoding(false, true));
            RunSchTasks($"/Create /TN \"{name}\" /XML \"{tmp}\" /F", out int code);
            return code == 0;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    private static bool CreateLogonTask()
    {
        var user = Environment.UserDomainName + "\\" + Environment.UserName;
        var xml = $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>Starts ClipTray, the clipboard manager, at sign-in.</Description>
    <URI>\{TaskName}</URI>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{Escape(user)}</UserId>
      <Delay>PT4S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{Escape(user)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>6</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{Escape(ExePath)}</Command>
      <Arguments>--tray</Arguments>
      <WorkingDirectory>{Escape(Path.GetDirectoryName(ExePath) ?? "")}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
""";
        return RegisterTaskXml(TaskName, xml);
    }

    private static void RemoveTask()
    {
        RunSchTasks($"/Delete /TN \"{TaskName}\" /F", out _);
        RunSchTasks($"/Delete /TN \"{WatchdogTaskName}\" /F", out _);
    }

    private static void RemoveRunKey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key?.GetValue(RunValue) != null) key.DeleteValue(RunValue, false);
        }
        catch { }
    }

    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string? RunSchTasks(string args, out int exitCode)
    {
        exitCode = -1;
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(8000);
            exitCode = p.ExitCode;
            return stdout;
        }
        catch { return null; }
    }
}
