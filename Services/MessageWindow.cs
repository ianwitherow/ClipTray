using System.Windows.Input;
using System.Windows.Interop;

namespace ClipTray.Services;

/// <summary>Invisible message-only window that owns the clipboard listener and the global hotkey.
/// Keeping these off the visible window means they survive the UI being hidden or recreated.</summary>
public sealed class MessageWindow : IDisposable
{
    private const int HotkeyId = 0xC11B;
    private readonly HwndSource _source;
    private bool _listening;
    private bool _hotkeyRegistered;

    public IntPtr Handle => _source.Handle;

    public event Action? ClipboardUpdated;
    public event Action? HotkeyPressed;

    public MessageWindow()
    {
        var p = new HwndSourceParameters("ClipTray.MessageWindow")
        {
            Width = 0,
            Height = 0,
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            WindowStyle = 0
        };
        _source = new HwndSource(p);
        _source.AddHook(Hook);

        _listening = Native.AddClipboardFormatListener(Handle);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_CLIPBOARDUPDATE:
                ClipboardUpdated?.Invoke();
                handled = true;
                break;
            case Native.WM_HOTKEY when wParam.ToInt32() == HotkeyId:
                HotkeyPressed?.Invoke();
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>(Re)registers the show/hide hotkey. Returns false if another app owns it.</summary>
    public bool SetHotkey(ModifierKeys mods, Key key)
    {
        if (_hotkeyRegistered)
        {
            Native.UnregisterHotKey(Handle, HotkeyId);
            _hotkeyRegistered = false;
        }
        if (key == Key.None || mods == ModifierKeys.None) return false;

        uint m = Native.MOD_NOREPEAT;
        if (mods.HasFlag(ModifierKeys.Control)) m |= Native.MOD_CONTROL;
        if (mods.HasFlag(ModifierKeys.Shift)) m |= Native.MOD_SHIFT;
        if (mods.HasFlag(ModifierKeys.Alt)) m |= Native.MOD_ALT;
        if (mods.HasFlag(ModifierKeys.Windows)) m |= Native.MOD_WIN;

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        _hotkeyRegistered = Native.RegisterHotKey(Handle, HotkeyId, m, vk);
        return _hotkeyRegistered;
    }

    public void Dispose()
    {
        if (_hotkeyRegistered) Native.UnregisterHotKey(Handle, HotkeyId);
        if (_listening) Native.RemoveClipboardFormatListener(Handle);
        _source.RemoveHook(Hook);
        _source.Dispose();
    }
}
