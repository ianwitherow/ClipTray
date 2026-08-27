using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipTray.Services;
using ClipTray.Views;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace ClipTray;

public partial class App : Application
{
    public static App Cur => (App)Current;
    public static ImageSource? WindowIcon { get; private set; }

    // Instance names are scoped to the data folder, so a portable copy (CLIPTRAY_DATA) runs
    // happily alongside an installed one instead of handing over to it.
    private static readonly string Scope = ComputeScope();
    private static readonly string MutexName = @"Local\ClipTray.SingleInstance" + Scope;
    private static readonly string ShowSignalName = @"Local\ClipTray.Show" + Scope;
    private static readonly string QuitSignalName = @"Local\ClipTray.Quit" + Scope;

    private static string ComputeScope()
    {
        var custom = Environment.GetEnvironmentVariable("CLIPTRAY_DATA");
        if (string.IsNullOrWhiteSpace(custom)) return string.Empty;
        var hash = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(custom.TrimEnd('\\').ToLowerInvariant()));
        return "." + Convert.ToHexString(hash)[..8];
    }

    private AppSettings _settings = null!;
    private HistoryStore _history = null!;
    private MessageWindow _messages = null!;
    private ClipWindow _window = null!;
    private WinForms.NotifyIcon _tray = null!;
    private WinForms.ToolStripMenuItem _openItem = null!;
    private WinForms.ToolStripMenuItem _pauseItem = null!;
    private WinForms.ToolStripMenuItem _startupItem = null!;

    private Mutex? _mutex;
    private EventWaitHandle? _showSignal;
    private EventWaitHandle? _quitSignal;
    private DispatcherTimer _readDebounce = null!;
    private DispatcherTimer _foregroundPoll = null!;

    private uint _lastSequence;
    private bool _selfCopyPending;
    private bool _paused;
    private IntPtr _lastForeground;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Headless switches, used by the installer and uninstaller.
        if (HandleCommandLine(e.Args)) return;

        _mutex = new Mutex(true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            // Another copy is already running: ask it to come forward and step aside.
            try { EventWaitHandle.OpenExisting(ShowSignalName).Set(); } catch { }
            Shutdown();
            return;
        }
        StartShowSignalListener();

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.Handled = true;
        };

        _settings = AppSettings.Load();
        Theme.ApplyAccent(_settings.Accent);
        WindowIcon = LoadWindowIcon();

        _history = new HistoryStore(_settings);
        _history.Load();

        _messages = new MessageWindow();
        _messages.ClipboardUpdated += OnClipboardUpdated;
        _messages.HotkeyPressed += OnHotkeyPressed;

        _window = new ClipWindow(_settings, _history) { Icon = WindowIcon };

        _readDebounce = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(70) };
        _readDebounce.Tick += (_, _) => { _readDebounce.Stop(); CaptureClipboard(); };

        // Remember what the user was working in, so a paste has somewhere to land even when
        // the window is summoned from the tray (which itself takes focus).
        _foregroundPoll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _foregroundPoll.Tick += (_, _) =>
        {
            var hwnd = PasteService.CaptureForeground();
            if (hwnd != IntPtr.Zero) _lastForeground = hwnd;
        };
        _foregroundPoll.Start();

        SetupTray();
        ApplyHotkey();
        Autostart.RefreshIfNeeded();
        _settings.StartWithWindows = Autostart.IsEnabled();

        if (!_settings.FirstRunDone)
        {
            _settings.FirstRunDone = true;
            _settings.Save();
            var greeting = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            greeting.Tick += (_, _) =>
            {
                greeting.Stop();
                _tray.ShowBalloonTip(7000, "ClipTray is watching your clipboard",
                    $"Press {_settings.HotkeyDisplay} anywhere, or double-click this icon.",
                    WinForms.ToolTipIcon.None);
            };
            greeting.Start();
        }

        if (e.Args.Any(a => a.Equals("--show", StringComparison.OrdinalIgnoreCase)))
            ShowWindow();
    }

    /// <summary>Handles the one-shot command line verbs. Returns true if the app should not
    /// start up (the verb has been carried out).</summary>
    private bool HandleCommandLine(string[] args)
    {
        bool Has(string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

        if (Has("--enable-autostart") || Has("--disable-autostart"))
        {
            bool enable = Has("--enable-autostart");
            Autostart.Set(enable, out _);
            var settings = AppSettings.Load();
            settings.StartWithWindows = Autostart.IsEnabled();
            settings.Save();
            Shutdown();
            return true;
        }

        if (Has("--quit"))
        {
            try { EventWaitHandle.OpenExisting(QuitSignalName).Set(); } catch { }
            Shutdown();
            return true;
        }

        return false;
    }

    // ------------------------------------------------------------------- tray

    private void SetupTray()
    {
        _tray = new WinForms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Visible = true,
            Text = "ClipTray"
        };
        _tray.DoubleClick += (_, _) => ToggleWindow();
        _tray.BalloonTipClicked += (_, _) => ShowWindow();

        var menu = TrayMenu.Create();

        _openItem = TrayMenu.Item("Open clipboard", (_, _) => ShowWindow(), bold: true);
        _pauseItem = TrayMenu.Item("Pause capture", (_, _) => TogglePause());
        _startupItem = TrayMenu.Item("Start with Windows", (_, _) => ToggleStartup());

        menu.Items.Add(_openItem);
        menu.Items.Add(TrayMenu.Item("Settings…", (_, _) => ShowSettings()));
        menu.Items.Add(TrayMenu.Separator());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(TrayMenu.Separator());
        menu.Items.Add(TrayMenu.Item("Clear all history", (_, _) => ClearEverything()));
        menu.Items.Add(TrayMenu.Separator());
        menu.Items.Add(TrayMenu.Item("Exit ClipTray", (_, _) => ExitApp()));

        menu.Opening += (_, _) =>
        {
            _openItem.Text = _window.IsVisible ? "Hide clipboard" : "Open clipboard";
            _openItem.ShortcutKeyDisplayString = _settings.HotkeyDisplay;
            _pauseItem.Checked = _paused;
            _startupItem.Checked = Autostart.IsEnabled();
        };

        _tray.ContextMenuStrip = menu;
    }

    private static Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico");
            using var stream = GetResourceStream(uri)!.Stream;
            var size = WinForms.SystemInformation.SmallIconSize;
            return new Drawing.Icon(stream, size.Width, size.Height);
        }
        catch
        {
            return Drawing.SystemIcons.Application;
        }
    }

    private static ImageSource? LoadWindowIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico");
            var decoder = new IconBitmapDecoder(uri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames
                .OrderBy(f => Math.Abs(f.PixelWidth - 32))
                .FirstOrDefault() ?? decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch { return null; }
    }

    // -------------------------------------------------------------- clipboard

    private void OnClipboardUpdated()
    {
        // The app that copied often still holds the clipboard open for a moment.
        _readDebounce.Stop();
        _readDebounce.Start();
    }

    /// <summary>Called before we put something on the clipboard ourselves, so we do not
    /// record our own writes as brand new clips.</summary>
    public void NoteSelfCopy() => _selfCopyPending = true;

    /// <summary>Called when a write we announced never happened, so the flag does not
    /// swallow the user's next real copy.</summary>
    public void CancelSelfCopy() => _selfCopyPending = false;

    private void CaptureClipboard()
    {
        if (_paused) return;

        uint sequence = Native.GetClipboardSequenceNumber();
        if (sequence == _lastSequence) return;
        _lastSequence = sequence;

        if (_selfCopyPending)
        {
            _selfCopyPending = false;
            return;
        }

        var owner = ResolveSourceApp();
        if (IsIgnored(owner)) return;

        var snapshot = ClipboardIO.Read(_settings.CaptureImages);
        if (snapshot.Sensitive) return;

        if (!string.IsNullOrEmpty(snapshot.Text)) _history.AddText(snapshot.Text, owner);
        else if (snapshot.Image != null) _history.AddImage(snapshot.Image, owner);
    }

    /// <summary>Best guess at the app a copy came from. The foreground window is usually
    /// right, but clipboard-sync tools (VR runtimes, remote desktops) write the clipboard
    /// from hidden windows of headless processes and can briefly hold focus with invisible
    /// ones. When the foreground process and the clipboard owner disagree, credit whichever
    /// of the two the user can actually see.</summary>
    private static string? ResolveSourceApp()
    {
        var fgWindow = Native.GetForegroundWindow();
        var ownerWindow = Native.GetClipboardOwner();
        var fg = Native.GetProcessPath(fgWindow);
        var owner = Native.GetProcessPath(ownerWindow);

        if (owner is null || string.Equals(fg, owner, StringComparison.OrdinalIgnoreCase)) return fg;
        if (fg is null) return owner;

        Native.GetWindowThreadProcessId(fgWindow, out uint fgPid);
        Native.GetWindowThreadProcessId(ownerWindow, out uint ownerPid);
        bool ownerVisible = Native.ProcessHasVisibleWindow(ownerPid);
        bool fgVisible = Native.ProcessHasVisibleWindow(fgPid);

        // Both visible or both headless gives no signal; keep the foreground answer then.
        return ownerVisible && !fgVisible ? owner : fg;
    }

    private bool IsIgnored(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        if (string.Equals(exePath, Autostart.ExePath, StringComparison.OrdinalIgnoreCase)) return true;
        var name = Path.GetFileNameWithoutExtension(exePath);
        return _settings.IgnoredProcesses.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    // ----------------------------------------------------------------- hotkey

    private void OnHotkeyPressed() => ToggleWindow();

    public void ApplyHotkey(Action<string?>? showProblem = null)
    {
        bool ok = _messages.SetHotkey(_settings.HotkeyModifiers, _settings.HotkeyKey);
        _tray.Text = ok
            ? Truncate($"ClipTray · {_settings.HotkeyDisplay}", 62)
            : "ClipTray · shortcut unavailable";

        var problem = ok
            ? null
            : $"Windows would not give us {_settings.HotkeyDisplay} - another app already owns it. Try a different combination.";

        showProblem?.Invoke(problem);
        if (!ok && showProblem is null)
            _tray.ShowBalloonTip(6000, "Shortcut unavailable", problem!, WinForms.ToolTipIcon.Warning);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    // ------------------------------------------------------------ window verbs

    private IntPtr PasteTarget()
    {
        var current = PasteService.CaptureForeground();
        return current != IntPtr.Zero ? current : _lastForeground;
    }

    public void ShowWindow() => _window.ShowWindow(PasteTarget());

    public void ToggleWindow()
    {
        if (_window.IsVisible) _window.HideWindow();
        else _window.ShowWindow(PasteTarget());
    }

    private void ShowSettings()
    {
        _window.ShowWindow(PasteTarget());
        _window.OpenSettingsPanel();
    }

    private void TogglePause()
    {
        _paused = !_paused;
        _window.SetPaused(_paused);
        _tray.Text = _paused ? "ClipTray · paused" : Truncate($"ClipTray · {_settings.HotkeyDisplay}", 62);
    }

    private void ClearEverything()
    {
        var result = WinForms.MessageBox.Show(
            "Delete every text clip and image, except the pinned ones?",
            "ClipTray", WinForms.MessageBoxButtons.OKCancel, WinForms.MessageBoxIcon.Warning);
        if (result != WinForms.DialogResult.OK) return;

        _history.Clear(Models.ClipKind.Text);
        _history.Clear(Models.ClipKind.Image);
        _history.SaveNow();
    }

    private void ToggleStartup()
    {
        bool wanted = !Autostart.IsEnabled();
        Autostart.Set(wanted, out _);
        _settings.StartWithWindows = Autostart.IsEnabled();
        _settings.Save();
        _window.RefreshSettingsPanel();
    }

    private void StartShowSignalListener()
    {
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        _quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, QuitSignalName);

        var thread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _showSignal, _quitSignal };
            while (true)
            {
                int which = WaitHandle.WaitAny(handles);
                if (which == 0) Dispatcher.BeginInvoke(() => ShowWindow());
                else Dispatcher.BeginInvoke(ExitApp);
            }
        })
        { IsBackground = true, Name = "ClipTray.Signals" };
        thread.Start();
    }

    private void ExitApp()
    {
        _history.SaveBlocking();
        _history.PurgeUndoHistory();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ClipboardIO.FlushOnExit();
        try
        {
            _foregroundPoll?.Stop();
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
            }
            _messages?.Dispose();
            _history?.SaveBlocking();
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            File.AppendAllText(Path.Combine(AppSettings.DataDir, "errors.log"),
                $"{DateTime.Now:u} {ex}{Environment.NewLine}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }
}
