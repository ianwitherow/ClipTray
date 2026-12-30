using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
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
    private WinForms.ToolStripMenuItem _updateItem = null!;
    private WinForms.ToolStripItem _updateSeparator = null!;
    private UpdateService _updates = null!;
    private Action? _balloonClick;   // what clicking the balloon on screen does; null opens the window

    private Mutex? _mutex;
    private EventWaitHandle? _showSignal;
    private EventWaitHandle? _quitSignal;
    private DispatcherTimer _readDebounce = null!;
    private DispatcherTimer _foregroundPoll = null!;

    private uint _lastSequence;
    private bool _selfCopyPending;
    private bool _paused;
    private IntPtr _lastForeground;

    private const string AfterCrashFlag = "--after-crash";
    private const string RestartedByWindowsFlag = "--restarted-by-windows";
    private const string WatchdogFlag = "--watchdog";
    private const long WatchdogGraceMs = 3 * 60 * 1000;

    private DispatcherTimer? _heartbeat;
    private string? _endSessionReason;

    /// <summary>True once this process is the running instance, i.e. one worth restarting.</summary>
    private volatile bool _isPrimary;

    protected override void OnStartup(StartupEventArgs e)
    {
        InstallCrashHandlers();
        base.OnStartup(e);

        // Headless switches, used by the installer and uninstaller.
        if (HandleCommandLine(e.Args)) return;

        bool HasArg(string flag) => e.Args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        bool afterCrash = HasArg(AfterCrashFlag);
        bool watchdog = HasArg(WatchdogFlag);
        bool quietLaunch = watchdog || HasArg("--tray");

        if (watchdog)
        {
            // Right after a reboot the sign-in task is about to start us; let it. And never
            // override the user's own Exit: that stands until they start ClipTray again.
            if (Environment.TickCount64 < WatchdogGraceMs || Lifecycle.UserAskedToStayClosed())
            {
                Shutdown();
                return;
            }
        }

        bool isFirst;
        if (afterCrash)
        {
            // We were launched by a dying instance. Windows Error Reporting can keep it alive
            // for a while writing a dump, so wait for its mutex rather than bowing out to it.
            _mutex = new Mutex(false, MutexName);
            try { isFirst = _mutex.WaitOne(TimeSpan.FromSeconds(60)); }
            catch (AbandonedMutexException) { isFirst = true; }
        }
        else
        {
            _mutex = new Mutex(true, MutexName, out isFirst);
        }

        if (!isFirst)
        {
            // Another copy is already running. A user launching us means "show me"; the
            // sign-in task or the watchdog finding it running means all is well: stay silent.
            if (!quietLaunch)
                try { EventWaitHandle.OpenExisting(ShowSignalName).Set(); } catch { }
            _mutex.Dispose();
            _mutex = null;
            Shutdown();
            return;
        }
        _isPrimary = true;
        string? previousEnd = Lifecycle.Begin(e.Args);
        StartShowSignalListener();

        // If Windows closes us to install an update (Restart Manager), have it start us again.
        // Crashes are handled by our own restart, and reboots by the logon task.
        try { Native.RegisterApplicationRestart($"--tray {RestartedByWindowsFlag}", Native.RESTART_NO_CRASH | Native.RESTART_NO_REBOOT); }
        catch (Exception ex) { ErrorLog.Write("RegisterApplicationRestart failed", ex); }

        _settings = AppSettings.Load();
        Theme.ApplyAccent(_settings.Accent);
        WindowIcon = LoadWindowIcon();

        _history = new HistoryStore(_settings);
        _history.Load();
        if (_history.LoadFailureBackup is { } backup)
        {
            WinForms.MessageBox.Show(
                "ClipTray could not read its saved clipboard history, so it is starting empty.\n\n" +
                $"The unreadable file has been kept here, untouched:\n{backup}\n\n" +
                $"Details are in {ErrorLog.PathName}",
                "ClipTray", WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
        }

        _messages = new MessageWindow();
        _messages.ClipboardUpdated += OnClipboardUpdated;
        _messages.HotkeyPressed += OnHotkeyPressed;

        _updates = new UpdateService(_settings);
        _window = new ClipWindow(_settings, _history, _updates) { Icon = WindowIcon };
        HookSessionEnd();

        _heartbeat = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        _heartbeat.Tick += (_, _) => Lifecycle.Heartbeat();
        _heartbeat.Start();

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
        SetupUpdates();
        ApplyHotkey();
        Autostart.RefreshIfNeeded();
        _settings.StartWithWindows = Autostart.IsEnabled();

        if (afterCrash)
        {
            ShowBalloon(10000, "ClipTray restarted after a crash",
                $"Your history was kept. Details are in {ErrorLog.PathName}",
                WinForms.ToolTipIcon.Warning);
        }
        else if (e.Args.Any(a => a.Equals(RestartedByWindowsFlag, StringComparison.OrdinalIgnoreCase)))
        {
            ShowBalloon(10000, "ClipTray is back",
                "Windows closed it to install an update, then restarted it.",
                WinForms.ToolTipIcon.Info);
        }
        else if (_settings.PendingUpdateVersion is { } updatedTo)
        {
            // We exited for Setup, which started us again (or the watchdog did, if Setup failed).
            _settings.PendingUpdateVersion = null;
            _settings.Save();
            bool done = updatedTo == UpdateService.CurrentDisplay;
            if (!done) ErrorLog.Write($"Update to {updatedTo} did not finish; still running {UpdateService.CurrentDisplay}");
            ShowBalloon(8000,
                done ? $"ClipTray updated to {updatedTo}" : "The update didn't finish",
                done ? "Your history and settings came along." : $"ClipTray {UpdateService.CurrentDisplay} is still installed. Try again from Settings.",
                done ? WinForms.ToolTipIcon.Info : WinForms.ToolTipIcon.Warning);
        }
        else if (previousEnd != null || watchdog)
        {
            ShowBalloon(15000,
                watchdog ? "ClipTray was restarted" : "ClipTray wasn't running",
                $"{previousEnd ?? "It was not running."} Nothing was recorded while it was closed.",
                WinForms.ToolTipIcon.Warning);
        }
        else if (!_settings.FirstRunDone)
        {
            _settings.FirstRunDone = true;
            _settings.Save();
            var greeting = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            greeting.Tick += (_, _) =>
            {
                greeting.Stop();
                ShowBalloon(7000, "ClipTray is watching your clipboard",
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
            // The running copy only sees an anonymous signal; this is where we know who asked.
            ErrorLog.Write($"--quit requested by {Lifecycle.DescribeParent()}");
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
        _tray.BalloonTipClicked += (_, _) =>
        {
            var action = _balloonClick ?? ShowWindow;
            _balloonClick = null;
            action();
        };

        var menu = TrayMenu.Create();

        _openItem = TrayMenu.Item("Open clipboard", (_, _) => ShowWindow(), bold: true);
        _pauseItem = TrayMenu.Item("Pause capture", (_, _) => TogglePause());
        _startupItem = TrayMenu.Item("Start with Windows", (_, _) => ToggleStartup());

        // Hidden until an update turns up; see SetupUpdates.
        _updateItem = TrayMenu.Item("Install update", (_, _) => _ = _updates.InstallAsync(), bold: true);
        _updateSeparator = TrayMenu.Separator();
        _updateItem.Visible = _updateSeparator.Visible = false;
        menu.Items.Add(_updateItem);
        menu.Items.Add(_updateSeparator);

        menu.Items.Add(_openItem);
        menu.Items.Add(TrayMenu.Item("Settings…", (_, _) => ShowSettings()));
        menu.Items.Add(TrayMenu.Separator());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(TrayMenu.Separator());
        menu.Items.Add(TrayMenu.Item("Clear all history", (_, _) => ClearEverything()));
        menu.Items.Add(TrayMenu.Separator());
        menu.Items.Add(TrayMenu.Item("Exit ClipTray", (_, _) => ExitApp("Exit chosen from the tray menu", userChose: true, stayClosed: true)));

        menu.Opening += (_, _) =>
        {
            _openItem.Text = _window.IsVisible ? "Hide clipboard" : "Open clipboard";
            _openItem.ShortcutKeyDisplayString = _settings.HotkeyDisplay;
            _pauseItem.Checked = _paused;
            _startupItem.Checked = Autostart.IsEnabled();
            RefreshUpdateItem();
        };

        _tray.ContextMenuStrip = menu;
    }

    /// <summary>Shows a tray notification. <paramref name="onClick"/> replaces the usual
    /// "open the window" when the user clicks it.</summary>
    private void ShowBalloon(int timeoutMs, string title, string text, WinForms.ToolTipIcon icon, Action? onClick = null)
    {
        _balloonClick = onClick;
        _tray.ShowBalloonTip(timeoutMs, title, text, icon);
    }

    // ---------------------------------------------------------------- updates

    private void SetupUpdates()
    {
        UpdateService.CleanUpDownloads();

        _updates.Changed += RefreshUpdateItem;
        _updates.NewVersionFound += update =>
        {
            bool installs = UpdateService.CanInstall(update);
            ShowBalloon(15000, $"ClipTray {update.Display} is available",
                installs
                    ? "Click to install it. ClipTray restarts by itself and keeps your history."
                    : "Click to open the release page.",
                WinForms.ToolTipIcon.Info,
                onClick: () => _ = _updates.InstallAsync());
        };
        // Setup's own --quit would close us anyway; leaving first, as a deliberate exit, means
        // the restarted copy does not report "ClipTray wasn't running".
        _updates.InstallerStarted += update =>
            ExitApp($"installing the update to ClipTray {update.Display}", userChose: true);

        _updates.Start();
    }

    private void RefreshUpdateItem()
    {
        var update = _updates.Available;
        _updateItem.Visible = _updateSeparator.Visible = update != null;
        if (update is null) return;
        _updateItem.Enabled = !_updates.Busy;
        _updateItem.Text = _updates.Busy
            ? _updates.Status
            : UpdateService.CanInstall(update) ? $"Install ClipTray {update.Display}" : $"Get ClipTray {update.Display}…";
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
            ShowBalloon(6000, "Shortcut unavailable", problem!, WinForms.ToolTipIcon.Warning);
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
        _showSignal = CreateSignal(ShowSignalName);
        _quitSignal = CreateSignal(QuitSignalName);

        var thread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _showSignal, _quitSignal };
            while (true)
            {
                int which = WaitHandle.WaitAny(handles);
                if (which == 0) Dispatcher.BeginInvoke(() => ShowWindow());
                else Dispatcher.BeginInvoke(() => ExitApp(
                    "a --quit request (the ClipTray installer/uninstaller or a script; see errors.log for which)"));
            }
        })
        { IsBackground = true, Name = "ClipTray.Signals" };
        thread.Start();
    }

    /// <summary>Creates a named signal that any process of the same user can set. When we run
    /// elevated, the default security only admits elevated callers, so a second launch from
    /// Explorer could not bring us forward and `--quit` from a normal shell did nothing.</summary>
    private static EventWaitHandle CreateSignal(string name)
    {
        try
        {
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            var security = new System.Security.AccessControl.EventWaitHandleSecurity();
            security.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(user,
                System.Security.AccessControl.EventWaitHandleRights.Synchronize |
                System.Security.AccessControl.EventWaitHandleRights.Modify,
                System.Security.AccessControl.AccessControlType.Allow));
            return System.Threading.EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, security);
        }
        catch (Exception ex)
        {
            ErrorLog.Write($"Could not secure signal {name}; using default security", ex);
            return new EventWaitHandle(false, EventResetMode.AutoReset, name);
        }
    }

    /// <summary>Watches for Windows ending the session or closing us via Restart Manager, so
    /// the reason is recorded and history saved before WPF shuts the app down.</summary>
    private void HookSessionEnd()
    {
        var hwnd = new WindowInteropHelper(_window).EnsureHandle();
        HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr _, int msg, IntPtr wParam, IntPtr lParam, ref bool _) =>
        {
            if (msg == Native.WM_QUERYENDSESSION)
            {
                long flags = lParam.ToInt64();
                _endSessionReason =
                    (flags & Native.ENDSESSION_CLOSEAPP) != 0 ? "Windows Restart Manager (an installer or updater needed ClipTray closed)"
                    : (flags & Native.ENDSESSION_LOGOFF) != 0 ? "Windows signing you out"
                    : "Windows shutting down or restarting";
            }
            else if (msg == Native.WM_ENDSESSION && wParam != IntPtr.Zero)
            {
                bool expected = _endSessionReason is null || !_endSessionReason.StartsWith("Windows Restart Manager");
                // A sign-out or shutdown is not news; a Restart Manager closure is.
                Lifecycle.End(_endSessionReason ?? "Windows ending the session", userChose: expected);
                try { _history.SaveBlocking(); } catch (Exception ex) { ErrorLog.Write("Save at session end failed", ex); }
            }
            return IntPtr.Zero;
        });
    }

    private void ExitApp(string reason, bool userChose = false, bool stayClosed = false)
    {
        Lifecycle.End(reason, userChose, stayClosed);
        _history.SaveBlocking();
        _history.PurgeUndoHistory();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Only reached without a recorded reason if something shut WPF down that we did not
        // anticipate; record it anyway so the next run can say so.
        if (_isPrimary) Lifecycle.End($"an unexpected application shutdown (exit code {e.ApplicationExitCode})");
        _heartbeat?.Stop();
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

    // ----------------------------------------------------------- crash safety

    private const int CrashLoopLimit = 3;
    private static readonly TimeSpan CrashLoopWindow = TimeSpan.FromMinutes(10);
    private static string CrashStampsPath => Path.Combine(AppSettings.DataDir, "crashes.txt");
    private int _dying;

    private void InstallCrashHandlers()
    {
        // UI thread: log and keep going. The app stays usable and nothing is lost.
        DispatcherUnhandledException += (_, args) =>
        {
            ErrorLog.Write("Unhandled UI exception (recovered)", args.Exception);
            args.Handled = true;
        };

        // WinForms (tray icon and menu) would otherwise show its own "unhandled exception"
        // dialog, or end the process, depending on how it is configured.
        try
        {
            WinForms.Application.SetUnhandledExceptionMode(WinForms.UnhandledExceptionMode.CatchException);
            WinForms.Application.ThreadException += (_, args) =>
                ErrorLog.Write("Unhandled tray exception (recovered)", args.Exception);
        }
        catch (Exception ex) { ErrorLog.Write("Could not hook WinForms exceptions", ex); }

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            ErrorLog.Write("Unobserved task exception (recovered)", args.Exception);
            args.SetObserved();
        };

        // Any other thread: .NET will end the process once this returns, and nothing can stop
        // that. Use the time to save, then start a fresh copy so capture carries on.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            OnFatalException(args.ExceptionObject as Exception);
    }

    private void OnFatalException(Exception? ex)
    {
        if (Interlocked.Exchange(ref _dying, 1) != 0) return;
        ErrorLog.Write("FATAL: unhandled exception, process is ending", ex);
        if (!_isPrimary) return;

        SaveAndCleanUpBeforeDeath();

        int recent = RecordCrashAndCountRecent();
        // In a crash loop, stay down (the watchdog included) until the user starts it again.
        Lifecycle.End($"a crash ({ex?.GetType().Name ?? "unknown error"})", stayClosed: recent >= CrashLoopLimit);
        if (recent >= CrashLoopLimit)
        {
            ErrorLog.Write($"Not restarting: {recent} crashes in {CrashLoopWindow.TotalMinutes:0} minutes");
            // A visible message is the point: a silently dead clipboard manager is the one
            // failure that loses data unnoticed.
            try
            {
                WinForms.MessageBox.Show(
                    $"ClipTray has crashed {recent} times in the last {CrashLoopWindow.TotalMinutes:0} minutes, " +
                    "so it has stopped restarting itself. Your clipboard is not being recorded.\n\n" +
                    $"Details are in {ErrorLog.PathName}",
                    "ClipTray stopped", WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Error);
            }
            catch { }
            return;
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) throw new InvalidOperationException("Process path unknown");
            Process.Start(new ProcessStartInfo(exe, AfterCrashFlag) { UseShellExecute = false });
            ErrorLog.Write("Restarted a fresh instance");
        }
        catch (Exception startEx) { ErrorLog.Write("Could not restart after crash", startEx); }
    }

    /// <summary>Flushes history and removes the tray icon (so no ghost is left behind). Runs on
    /// the UI thread, which is still alive when another thread is the one crashing.</summary>
    private void SaveAndCleanUpBeforeDeath()
    {
        void Work()
        {
            try { _history?.SaveBlocking(); }
            catch (Exception ex) { ErrorLog.Write("Emergency save failed", ex); }
            try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); } } catch { }
        }

        try
        {
            if (Dispatcher.CheckAccess()) Work();
            else Dispatcher.Invoke(Work, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) { ErrorLog.Write("Emergency save could not run", ex); }
    }

    private static int RecordCrashAndCountRecent()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            var cutoff = DateTime.UtcNow - CrashLoopWindow;
            var stamps = File.Exists(CrashStampsPath)
                ? File.ReadAllLines(CrashStampsPath)
                    .Select(l => DateTime.TryParse(l, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : (DateTime?)null)
                    .Where(t => t > cutoff).Select(t => t!.Value).ToList()
                : new List<DateTime>();
            stamps.Add(DateTime.UtcNow);
            File.WriteAllLines(CrashStampsPath, stamps.Select(t => t.ToString("O")));
            return stamps.Count;
        }
        catch { return 1; }
    }
}
