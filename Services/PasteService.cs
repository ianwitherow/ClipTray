using System.Windows.Input;

namespace ClipTray.Services;

/// <summary>Hands focus back to whatever window the user was in and fires a paste at it.</summary>
public static class PasteService
{
    private const int VK_INSERT = 0x2D;

    private static readonly string[] ShellClasses =
    { "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW", "NotifyIconOverflowWindow",
      "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow" };

    /// <summary>Remembers the foreground window, skipping our own windows and the shell itself
    /// (the taskbar takes focus when you click the tray icon, and pasting into it is useless).</summary>
    public static IntPtr CaptureForeground()
    {
        var hwnd = Native.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;

        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == (uint)Environment.ProcessId) return IntPtr.Zero;

        var cls = new System.Text.StringBuilder(160);
        Native.GetClassName(hwnd, cls, cls.Capacity);
        var name = cls.ToString();
        if (ShellClasses.Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase)))
            return IntPtr.Zero;

        return hwnd;
    }

    public static bool Focus(IntPtr target)
    {
        if (target == IntPtr.Zero || !Native.IsWindow(target)) return false;

        if (Native.IsIconic(target)) Native.ShowWindow(target, Native.SW_RESTORE);
        Native.AllowSetForegroundWindow(Native.ASFW_ANY);

        if (Native.SetForegroundWindow(target)) return true;

        // Fallback: borrow the input queue of the current foreground thread.
        var fg = Native.GetForegroundWindow();
        uint fgThread = Native.GetWindowThreadProcessId(fg, out _);
        uint us = Native.GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != us && Native.AttachThreadInput(us, fgThread, true);
        try
        {
            Native.BringWindowToTop(target);
            return Native.SetForegroundWindow(target);
        }
        finally
        {
            if (attached) Native.AttachThreadInput(us, fgThread, false);
        }
    }

    /// <summary>Focus <paramref name="target"/> and send the paste chord as soon as it
    /// actually holds the foreground, rather than guessing with a fixed delay.</summary>
    public static async Task PasteInto(IntPtr target, int delayMs, bool shiftInsert)
    {
        Native.ReleaseHeldModifiers();
        Focus(target);

        // The handoff is usually a few milliseconds but can straggle. Poll for the target
        // (or anything in its window tree - apps often give focus to a child or popup) to
        // reach the foreground; delayMs then serves as a short settle time on top, for
        // apps that need a beat after activation before they accept input.
        if (Native.IsWindow(target))
        {
            var root = Native.GetAncestor(target, Native.GA_ROOT);
            for (int waited = 0; waited < 500; waited += 10)
            {
                var fg = Native.GetForegroundWindow();
                if (fg == target || (fg != IntPtr.Zero && Native.GetAncestor(fg, Native.GA_ROOT) == root))
                    break;
                await Task.Delay(10);
            }
        }
        await Task.Delay(Math.Clamp(delayMs, 20, 1000));

        if (shiftInsert)
        {
            Native.SendKeyChord(
                ((ushort)Native.VK_SHIFT, false),
                ((ushort)VK_INSERT, false),
                ((ushort)VK_INSERT, true),
                ((ushort)Native.VK_SHIFT, true));
        }
        else
        {
            Native.SendKeyChord(
                ((ushort)Native.VK_CONTROL, false),
                ((ushort)Native.VK_V, false),
                ((ushort)Native.VK_V, true),
                ((ushort)Native.VK_CONTROL, true));
        }
    }
}
