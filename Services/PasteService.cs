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

    /// <summary>Gives the foreground to <paramref name="target"/>. Call it while our window is
    /// still the active one: Windows only reliably lets the foreground app give focus away,
    /// and hiding first would let Windows pick a successor on its own.</summary>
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

    /// <summary>Lets the click or keystroke that chose the clip finish while our window still
    /// has focus. Otherwise the second mouse-up of a double-click lands in whatever window is
    /// under the cursor once we hide (which counts as that app's input and can veto our focus
    /// handoff), and a still-held hotkey modifier would mangle the synthetic paste chord.</summary>
    public static async Task SettleInput()
    {
        for (int waited = 0; waited < 1000 && Native.MouseButtonHeld(); waited += 10)
            await Task.Delay(10);
        Native.ReleaseHeldModifiers();
    }

    /// <summary>Sends the paste chord once <paramref name="target"/> holds the foreground.
    /// The caller hands focus over first. Returns false, having sent nothing, if the target
    /// never got there: a paste must never land in some other window.</summary>
    public static async Task<bool> PasteInto(IntPtr target, int delayMs, bool shiftInsert)
    {
        if (!Native.IsWindow(target)) return false;

        // The handoff is usually a few milliseconds but can straggle. If it still has not
        // happened after a while, try once more (with the thread-input fallback).
        if (!await WaitForForeground(target, 300))
        {
            Focus(target);
            if (!await WaitForForeground(target, 700)) return false;
        }

        // A short settle on top, for apps that need a beat after activation before they
        // accept input. Check again afterwards in case the user clicked away meanwhile.
        await Task.Delay(Math.Clamp(delayMs, 20, 1000));
        if (!HoldsForeground(target)) return false;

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
        return true;
    }

    private static async Task<bool> WaitForForeground(IntPtr target, int timeoutMs)
    {
        for (int waited = 0; ; waited += 10)
        {
            if (HoldsForeground(target)) return true;
            if (waited >= timeoutMs) return false;
            await Task.Delay(10);
        }
    }

    /// <summary>The target, or another window of the same window family (apps often hand
    /// activation to an owned popup or dialog), is in the foreground.</summary>
    private static bool HoldsForeground(IntPtr target)
    {
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || !Native.IsWindow(target)) return false;
        if (fg == target) return true;
        return Native.GetAncestor(fg, Native.GA_ROOTOWNER) == Native.GetAncestor(target, Native.GA_ROOTOWNER);
    }
}
