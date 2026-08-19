using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipTray.Services;

namespace ClipTray.Controls;

/// <summary>Click, then press the combination you want. Escape cancels, Backspace clears.</summary>
public class HotkeyBox : Button
{
    public static readonly DependencyProperty ModifiersProperty = DependencyProperty.Register(
        nameof(Modifiers), typeof(ModifierKeys), typeof(HotkeyBox),
        new PropertyMetadata(ModifierKeys.None, (d, _) => ((HotkeyBox)d).UpdateText()));

    public static readonly DependencyProperty HotKeyProperty = DependencyProperty.Register(
        nameof(HotKey), typeof(Key), typeof(HotkeyBox),
        new PropertyMetadata(Key.None, (d, _) => ((HotkeyBox)d).UpdateText()));

    public ModifierKeys Modifiers
    {
        get => (ModifierKeys)GetValue(ModifiersProperty);
        set => SetValue(ModifiersProperty, value);
    }

    public Key HotKey
    {
        get => (Key)GetValue(HotKeyProperty);
        set => SetValue(HotKeyProperty, value);
    }

    public event EventHandler? HotkeyChanged;

    private bool _recording;
    private Brush? _restingBrush;

    public HotkeyBox()
    {
        Focusable = true;
        UpdateText();
    }

    protected override void OnClick()
    {
        if (_recording) { Stop(); return; }
        _recording = true;
        _restingBrush = Foreground;
        Foreground = (Brush)FindResource("Accent");
        Content = "Press a combination…";
        Keyboard.Focus(this);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (!_recording) { base.OnPreviewKeyDown(e); return; }
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
                 or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.None)
            return; // still assembling the chord

        if (key == Key.Escape) { Stop(); return; }

        var mods = Keyboard.Modifiers;

        if (key is Key.Back or Key.Delete && mods == ModifierKeys.None)
        {
            Modifiers = ModifierKeys.None;
            HotKey = Key.None;
            Stop();
            HotkeyChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        bool standalone = key is >= Key.F1 and <= Key.F24;
        if (mods == ModifierKeys.None && !standalone)
            return; // a bare letter would swallow that key system-wide

        Modifiers = mods;
        HotKey = key;
        Stop();
        HotkeyChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        if (_recording) Stop();
    }

    private void Stop()
    {
        _recording = false;
        if (_restingBrush != null) Foreground = _restingBrush;
        UpdateText();
    }

    private void UpdateText()
    {
        if (!_recording) Content = HotkeyText.Format(Modifiers, HotKey);
    }
}
