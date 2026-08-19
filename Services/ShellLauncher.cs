using System.Diagnostics;

namespace ClipTray.Services;

/// <summary>Starts other programs. When we are elevated we route the launch through Explorer's
/// Shell.Application object, which lives in the (non-elevated) shell process - otherwise every
/// app we open would inherit administrator rights from us.</summary>
public static class ShellLauncher
{
    // Shell.Application - registered as a local server hosted by explorer.exe.
    private static readonly Guid ShellApplication = new("13709620-C279-11CE-A49E-444553540000");

    public static bool Start(string exePath, string arguments, string? workingDirectory = null)
    {
        workingDirectory ??= System.IO.Path.GetDirectoryName(exePath) ?? "";

        if (Native.IsElevated() && StartViaShell(exePath, arguments, workingDirectory)) return true;

        try
        {
            Process.Start(new ProcessStartInfo(exePath, arguments)
            {
                UseShellExecute = true,
                WorkingDirectory = workingDirectory
            });
            return true;
        }
        catch { return false; }
    }

    private static bool StartViaShell(string exePath, string arguments, string workingDirectory)
    {
        try
        {
            var type = Type.GetTypeFromCLSID(ShellApplication, throwOnError: false);
            if (type is null) return false;

            dynamic? shell = Activator.CreateInstance(type);
            if (shell is null) return false;

            const int showNormal = 1;
            shell.ShellExecute(exePath, arguments, workingDirectory, "open", showNormal);
            return true;
        }
        catch { return false; }
    }
}
