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
        if (!TaskExists()) return;
        try
        {
            var xml = RunSchTasks($"/Query /TN \"{TaskName}\" /XML", out _);
            if (xml is null || xml.Contains(ExePath, StringComparison.OrdinalIgnoreCase)) return;
            CreateTask();
        }
        catch { }
    }

    private static bool TaskExists() => RunSchTasks($"/Query /TN \"{TaskName}\"", out int code) is not null && code == 0;

    private static bool CreateTask()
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
        var tmp = Path.Combine(Path.GetTempPath(), "ClipTray.task.xml");
        File.WriteAllText(tmp, xml, new UnicodeEncoding(false, true));
        RunSchTasks($"/Create /TN \"{TaskName}\" /XML \"{tmp}\" /F", out int code);
        try { File.Delete(tmp); } catch { }
        return code == 0;
    }

    private static void RemoveTask() => RunSchTasks($"/Delete /TN \"{TaskName}\" /F", out _);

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
