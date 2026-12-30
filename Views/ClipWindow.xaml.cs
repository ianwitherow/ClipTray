using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipTray.Models;
using ClipTray.Services;

namespace ClipTray.Views;

public partial class ClipWindow : Window
{
    private readonly AppSettings _settings;
    private readonly HistoryStore _history;

    private IntPtr _target;          // window that had focus when we were summoned
    private bool _menuOpen;
    private bool _dialogOpen;
    private bool _sticky;            // pin: stays up after a clip is used, and suspends hide-on-blur
    private bool _settingsOpen;
    private bool _handingOff;        // focus is deliberately handed away: don't auto-hide
    private bool _noteOpen;
    private ClipItem? _noteTarget;
    // Clips used from here, floated to the top once the window hides (not while it is open,
    // so the list does not jump about under a keep-open paste session).
    private readonly List<ClipItem> _usedSinceShown = new();
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _searchDebounce;
    // Show diagnostics, see CheckShow.
    private bool _showing;
    private Native.RECT _placedAt;
    private int _framesSinceShow;
    private DispatcherTimer? _showCheck;

    public ICollectionView TextView { get; }
    public ICollectionView ImageView { get; }
    public HistoryStore Store => _history;

    public ClipWindow(AppSettings settings, HistoryStore history, UpdateService updates)
    {
        _settings = settings;
        _history = history;

        InitializeComponent();
        DataContext = this;

        TextView = BuildView(_history.TextItems, MatchesText);
        ImageView = BuildView(_history.ImageItems, MatchesImage);

        _history.Resorted += () => Dispatcher.BeginInvoke(RefreshViews);

        Settings.Initialize(_settings, _history, updates);
        Settings.BackRequested += CloseSettings;
        Settings.StatusRequested += SetStatus;
        Settings.HotkeyChangeRequested += () => App.Cur.ApplyHotkey(showProblem: Settings.ShowHotkeyProblem);
        Settings.DensityChanged += ApplyDensity;
        Settings.CaptureProtectionChanged += ApplyCaptureProtection;

        // Row tooltips show up to 1,200 characters of the clip, and they (like context menus)
        // are separate top-level windows that the main window's capture exclusion does not
        // cover. Catch each as it opens: it is shown by then, but WPF has not rendered its
        // content yet. Class-wide, which is fine with only the one clip window.
        EventManager.RegisterClassHandler(typeof(ToolTip), System.Windows.Controls.ToolTip.OpenedEvent, new RoutedEventHandler(OnPopupOpened));
        EventManager.RegisterClassHandler(typeof(ContextMenu), System.Windows.Controls.ContextMenu.OpenedEvent, new RoutedEventHandler(OnPopupOpened));

        TitleIcon.Source = App.WindowIcon;
        ApplyDensity();
        UpdateHint();

        // Relative timestamps go stale while the window sits open.
        _clockTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(20) };
        _clockTimer.Tick += (_, _) =>
        {
            if (!IsVisible) return;
            foreach (var i in _history.TextItems) i.RefreshTime();
            foreach (var i in _history.ImageItems) i.RefreshTime();
        };
        _clockTimer.Start();

        // Filtering 5,000 clips takes a few milliseconds; coalescing bursts of keystrokes keeps
        // typing perfectly smooth however long the history gets.
        _searchDebounce = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(60) };
        _searchDebounce.Tick += (_, _) => ApplyFilter();

        Deactivated += OnDeactivated;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewTextInput += OnPreviewTextInput;
    }

    private static ICollectionView BuildView(IEnumerable source, Predicate<object> filter)
    {
        var view = CollectionViewSource.GetDefaultView(source);
        view.Filter = filter;
        if (view is ListCollectionView list) list.CustomSort = new ClipOrder();
        return view;
    }

    /// <summary>Pinned clips ride at the top, newest first within each group.</summary>
    private sealed class ClipOrder : IComparer
    {
        public int Compare(object? a, object? b)
        {
            if (a is not ClipItem x || b is not ClipItem y) return 0;
            if (x.Pinned != y.Pinned) return x.Pinned ? -1 : 1;
            return y.CreatedUtc.CompareTo(x.CreatedUtc);
        }
    }

    // ------------------------------------------------------------ chrome/setup

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;

        Native.HideFromAltTab(hwnd);
        ApplyCaptureProtection();
        HwndSource.FromHwnd(hwnd)?.AddHook(WatchForStrayShow);

        if (!Native.TryEnableAcrylic(hwnd))
        {
            // Pre-22H2 Windows: no system backdrop, so paint an opaque surface instead.
            Root.Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x21));
        }
    }

    private void ApplyCaptureProtection()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.ExcludeFromCapture(hwnd, _settings.HideFromCapture);
    }

    private void OnPopupOpened(object sender, RoutedEventArgs e)
    {
        if (sender is Visual popup && PresentationSource.FromVisual(popup) is HwndSource source)
            Native.ExcludeFromCapture(source.Handle, _settings.HideFromCapture);
    }

    // --------------------------------------------------------------- filtering

    private string Query => SearchText.Text.Trim();

    private bool MatchesText(object o)
    {
        if (o is not ClipItem item) return false;
        if (Query.Length == 0) return true;
        return (item.Text?.Contains(Query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (item.Note?.Contains(Query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (item.SourceApp?.Contains(Query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private bool MatchesImage(object o)
    {
        if (o is not ClipItem item) return false;
        if (Query.Length == 0) return true;
        return (item.Note?.Contains(Query, StringComparison.OrdinalIgnoreCase) ?? false)
            || (item.SourceApp?.Contains(Query, StringComparison.OrdinalIgnoreCase) ?? false)
            || item.ImageTimestamp.Contains(Query, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshViews()
    {
        TextView.Refresh();
        ImageView.Refresh();
    }

    private void SearchText_TextChanged(object sender, TextChangedEventArgs e)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void ApplyFilter()
    {
        _searchDebounce.Stop();
        RefreshViews();
        SelectFirst();
        UpdateHint();
    }

    /// <summary>Makes sure a pending filter has run before we act on the selection.</summary>
    private void FlushFilter()
    {
        if (_searchDebounce.IsEnabled) ApplyFilter();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchText.Clear();
        SearchText.Focus();
    }

    // ------------------------------------------------------------ show / hide

    public void ShowWindow(IntPtr target)
    {
        _target = target;
        if (_settingsOpen) CloseSettings();

        // Always come back to Text, scrolled to the top with the clip currently on the
        // clipboard highlighted, whatever tab was last open.
        Tabs.SelectedIndex = 0;

        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        _showing = true;
        try
        {
            PositionWindow();
            Opacity = 0;
            Show();
            Activate();
        }
        finally { _showing = false; }

        SearchText.Focus();
        ImageList.SelectedIndex = -1;
        SelectCurrentClip();
        UpdateHint();

        // A short rise + fade reads as "this window came to you".
        RootShift.Y = 10;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120));
        var rise = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fade);
        RootShift.BeginAnimation(TranslateTransform.YProperty, rise);
        ScheduleShowCheck();
    }

    // ------------------------------------------------------- show diagnostics
    //
    // A few times, right after ClipTray restarted, the window has come up as an empty grey box
    // at its default size (480x600): on screen, but with nothing drawn in it. It has not been
    // reproduced on demand, so these two checks record what state the window was in when it
    // happens, and put right the case that can be fixed from here.

    /// <summary>Catches the window being made visible by anything other than ShowWindow. WPF
    /// would not know it was showing, so it would never draw into it: a grey box. The stack
    /// trace says who did it when it was us.</summary>
    private IntPtr WatchForStrayShow(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != Native.WM_WINDOWPOSCHANGED || _showing || IsVisible) return IntPtr.Zero;
        uint flags = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(lParam, IntPtr.Size * 2 + 16);
        if ((flags & Native.SWP_SHOWWINDOW) == 0) return IntPtr.Zero;

        Native.GetWindowRect(hwnd, out var r);
        ErrorLog.Write($"Window made visible outside ShowWindow at ({r.Left},{r.Top}) {r.Right - r.Left}x{r.Bottom - r.Top}, " +
                       $"foreground pid {ForegroundPid()}; showing it properly. Stack:{Environment.NewLine}{Environment.StackTrace}");
        // Show it the normal way, so it is placed, sized and drawn.
        Dispatcher.BeginInvoke(() => { if (!IsVisible) App.Cur.ShowWindow(); });
        return IntPtr.Zero;
    }

    private static uint ForegroundPid()
    {
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint pid);
        return pid;
    }

    /// <summary>Shortly after each show, logs the window's state if it is not what ShowWindow
    /// set up: no frames rendered, minimised, a different size, or still faded out.</summary>
    private void ScheduleShowCheck()
    {
        _framesSinceShow = 0;
        CompositionTarget.Rendering -= CountFrame;
        CompositionTarget.Rendering += CountFrame;
        if (_showCheck is null)
        {
            _showCheck = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(800) };
            _showCheck.Tick += (_, _) => CheckShow();
        }
        _showCheck.Stop();
        _showCheck.Start();
    }

    private void CountFrame(object? sender, EventArgs e) => _framesSinceShow++;

    private void CheckShow()
    {
        _showCheck?.Stop();
        CompositionTarget.Rendering -= CountFrame;
        if (!IsVisible) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        Native.GetWindowRect(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        int pw = _placedAt.Right - _placedAt.Left, ph = _placedAt.Bottom - _placedAt.Top;
        bool iconic = Native.IsIconic(hwnd), onScreen = Native.IsWindowVisible(hwnd);
        // A size change is fine if the user is already dragging an edge.
        bool sizeOk = (w == pw && h == ph) || Mouse.LeftButton == MouseButtonState.Pressed;
        if (_framesSinceShow > 0 && !iconic && onScreen && sizeOk && Opacity > 0.99 && WindowState == WindowState.Normal)
            return;

        ErrorLog.Write($"Window show check: {_framesSinceShow} frames in 800 ms, at ({r.Left},{r.Top}) {w}x{h} " +
                       $"(placed at ({_placedAt.Left},{_placedAt.Top}) {pw}x{ph}), iconic {iconic}, on screen {onScreen}, " +
                       $"state {WindowState}, opacity {Opacity:0.00}, active {IsActive}, render tier {RenderCapability.Tier >> 16}");
    }

    /// <summary>Puts the window away. With <paramref name="returnFocus"/>, the app the user
    /// came from gets focus back first; pass false when another app is about to take focus
    /// (opening a link, launching Greenshot).</summary>
    public void HideWindow(bool returnFocus = true)
    {
        if (!IsVisible) return;
        if (_noteOpen) CloseNoteEditor();
        SaveGeometry();

        // Hiding the active window makes Windows choose a successor by z-order, which is often
        // not the app we were summoned from. Hand focus back explicitly, before hiding, while
        // we are still the foreground window and Windows lets us.
        if (returnFocus && IsActive)
        {
            bool outer = _handingOff;   // the paste path calls us mid-handoff
            _handingOff = true;
            try { PasteService.Focus(_target); }
            finally { _handingOff = outer; }
        }

        BeginAnimation(OpacityProperty, null);
        Hide();
        if (_usedSinceShown.Count > 0)
        {
            _history.Promote(_usedSinceShown);
            _usedSinceShown.Clear();
        }
        SearchText.Clear();
        ApplyFilter();
        _sticky = false;
        UpdateStickyVisual();
    }

    public void Toggle(IntPtr target)
    {
        if (IsVisible) HideWindow();
        else ShowWindow(target);
    }

    private void PositionWindow()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        Native.GetCursorPos(out var cursor);
        var monitor = Native.MonitorFromPoint(cursor, Native.MONITOR_DEFAULTTONEAREST);
        double scale = Native.ScaleForMonitor(monitor);
        var work = Native.WorkArea(monitor);

        int w = _settings.WindowWidthPx > 200 ? _settings.WindowWidthPx : (int)(480 * scale);
        int h = _settings.WindowHeightPx > 200 ? _settings.WindowHeightPx : (int)(600 * scale);
        w = Math.Min(w, work.Right - work.Left - 16);
        h = Math.Min(h, work.Bottom - work.Top - 16);

        int x, y;
        if (_settings.ShowAtCursor)
        {
            x = cursor.X - (int)(26 * scale);
            y = cursor.Y - (int)(22 * scale);
        }
        else if (_settings.WindowLeftPx != int.MinValue)
        {
            x = _settings.WindowLeftPx;
            y = _settings.WindowTopPx;
        }
        else
        {
            x = work.Left + (work.Right - work.Left - w) / 2;
            y = work.Top + (work.Bottom - work.Top - h) / 2;
        }

        x = Math.Clamp(x, work.Left + 8, Math.Max(work.Left + 8, work.Right - w - 8));
        y = Math.Clamp(y, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - h - 8));

        _placedAt = new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    private void SaveGeometry()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !Native.GetWindowRect(hwnd, out var r)) return;
            // Never remember a minimised window's placeholder rectangle (-32000, 160x28).
            if (Native.IsIconic(hwnd) || r.Right - r.Left < 200 || r.Bottom - r.Top < 200) return;
            _settings.WindowLeftPx = r.Left;
            _settings.WindowTopPx = r.Top;
            _settings.WindowWidthPx = r.Right - r.Left;
            _settings.WindowHeightPx = r.Bottom - r.Top;
            _settings.Save();
        }
        catch { }
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        // Settings stays up while you look something up elsewhere (or try the hide-on-blur switch).
        if (_menuOpen || _dialogOpen || _sticky || _handingOff || _settingsOpen || !_settings.HideOnFocusLoss) return;
        HideWindow(returnFocus: false);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) return;
        try { DragMove(); } catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => HideWindow();

    private void Density_Click(object sender, RoutedEventArgs e)
    {
        if (IsTextTab) _settings.CompactTextList = !_settings.CompactTextList;
        else _settings.CompactImageList = !_settings.CompactImageList;
        _settings.Save();
        ApplyDensity();
        Settings.ReloadState();
        bool compact = IsTextTab ? _settings.CompactTextList : _settings.CompactImageList;
        SetStatus(compact ? "Compact list" : "Detailed list");
    }

    /// <summary>Swaps the row templates between the roomy view and the one-line view.
    /// Each tab keeps its own density.</summary>
    private void ApplyDensity()
    {
        var keepText = TextList.SelectedItems.Cast<ClipItem>().ToList();
        var keepImages = ImageList.SelectedItems.Cast<ClipItem>().ToList();

        TextList.ItemTemplate = (DataTemplate)FindResource(
            _settings.CompactTextList ? "TextRowCompact" : "TextRowDetailed");
        ImageList.ItemTemplate = (DataTemplate)FindResource(
            _settings.CompactImageList ? "ImageTileCompact" : "ImageTileDetailed");

        UpdateDensityButton();

        // Re-applying a template drops the containers, and with them the selection.
        foreach (var i in keepText) TextList.SelectedItems.Add(i);
        foreach (var i in keepImages) ImageList.SelectedItems.Add(i);
    }

    /// <summary>The title-bar toggle shows and flips the active tab's density.</summary>
    private void UpdateDensityButton()
    {
        bool compact = IsTextTab ? _settings.CompactTextList : _settings.CompactImageList;
        DensityButton.Foreground = compact ? (Brush)FindResource("Accent") : (Brush)FindResource("Text2");
        DensityButton.ToolTip = compact ? "Detailed list (Ctrl+D)" : "Compact list (Ctrl+D)";
    }

    private void Sticky_Click(object sender, RoutedEventArgs e)
    {
        _sticky = !_sticky;
        UpdateStickyVisual();
        SetStatus(_sticky ? "Pinned open" : "Unpinned");
    }

    private void UpdateStickyVisual()
    {
        StickyButton.Foreground = _sticky
            ? (Brush)FindResource("Accent")
            : (Brush)FindResource("Text2");
        StickyButton.ToolTip = _sticky ? "Pinned open - click to unpin" : "Pin open (stays up after you use a clip)";
    }

    // --------------------------------------------------------------- settings

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    public void OpenSettingsPanel() => OpenSettings();

    public void RefreshSettingsPanel() => Settings.ReloadState();

    /// <summary>Reflects the tray's pause toggle in the title bar.</summary>
    public void SetPaused(bool paused)
    {
        PausedChip.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        if (IsVisible) SetStatus(paused ? "Capture paused" : "Capture resumed");
    }

    private void OpenSettings()
    {
        _settingsOpen = true;
        Settings.Visibility = Visibility.Visible;
        Settings.Opacity = 0;
        Settings.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130)));
        Settings.ResetScroll();
        Settings.RefreshUpdate();   // "last checked 2 h ago" goes stale while the window is hidden
        Settings.Focus();
        HintText.Text = "Esc goes back";
    }

    private void CloseSettings()
    {
        _settingsOpen = false;
        Settings.Visibility = Visibility.Collapsed;
        UpdateHint();
        SearchText.Focus();
    }

    // ------------------------------------------------------------ list access

    private bool IsTextTab => Tabs.SelectedIndex == 0;
    private ListBox ActiveList => IsTextTab ? TextList : ImageList;

    private List<ClipItem> Selection() =>
        ActiveList.SelectedItems.Cast<ClipItem>().ToList();

    private void SelectFirst()
    {
        var list = ActiveList;
        if (list.Items.Count == 0) { list.SelectedIndex = -1; return; }
        list.SelectedIndex = 0;
        list.ScrollIntoView(list.Items[0]);
    }

    /// <summary>Highlights whatever most recently went onto the clipboard: a fresh copy (or
    /// re-copy) stamps CreatedUtc, a paste/copy from this window stamps LastUsedUtc. Used
    /// clips float to the top, so this is normally the first unpinned row; a pinned clip
    /// keeps its place, so after using one of those it is that row instead. The list always
    /// opens at the very top, scrolling only if pinned rows push the highlight out of view.</summary>
    private void SelectCurrentClip()
    {
        var list = ActiveList;
        ClipItem? latest = null;
        DateTime latestStamp = DateTime.MinValue;
        foreach (var item in list.Items)
        {
            if (item is not ClipItem clip) continue;
            var stamp = clip.LastUsedUtc > clip.CreatedUtc ? clip.LastUsedUtc : clip.CreatedUtc;
            if (stamp > latestStamp) { latest = clip; latestStamp = stamp; }
        }

        FindDescendant<ScrollViewer>(list)?.ScrollToTop();
        if (latest is null) { SelectFirst(); return; }
        list.SelectedItem = latest;
        list.ScrollIntoView(latest);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            if (FindDescendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || e.OriginalSource != Tabs) return;
        if (ActiveList.SelectedIndex < 0) SelectCurrentClip();
        UpdateDensityButton();
        UpdateHint();
    }

    private void UpdateHint()
    {
        if (_settingsOpen) return;
        if (IsTextTab)
        {
            HintText.Text = "Enter pastes · Ctrl+Enter copies · Ctrl+N notes · Del removes · Ctrl+P pins";
            return;
        }

        HintText.Text = ExternalApps.Greenshot(_settings.GreenshotPath) is null
            ? "Enter copies · Ctrl+Shift+C copies as file · Del removes"
            : "Enter copies · Ctrl+Shift+C as file · Ctrl+G Greenshot · Del removes";
    }

    private void SetStatus(string text)
    {
        StatusText.Text = text;
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1600))));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2100))));
        StatusText.BeginAnimation(OpacityProperty, anim);
    }

    // -------------------------------------------------------------- activation

    private void TextList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!HitItem(e)) return;
        UseSelection(paste: true);
    }

    private void ImageList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!HitItem(e)) return;
        UseSelection(paste: false);
    }

    private static bool HitItem(MouseButtonEventArgs e) =>
        FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) != null;

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T)
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    /// <summary>Copies the selection and, for text, optionally pastes it into the previous window.</summary>
    private async void UseSelection(bool paste)
    {
        FlushFilter();
        var items = Selection();
        if (items.Count == 0) return;

        if (IsTextTab)
        {
            var text = string.Join(Environment.NewLine, items.Select(i => i.Text));
            bool keepOpen = paste && (_settings.KeepOpenAfterPaste || _sticky);

            // Write before hiding: the instant the window hides, the target regains focus,
            // and many apps open the clipboard right then to refresh their paste state -
            // which would leave our own write stuck in a retry cycle. While we still hold
            // focus the clipboard is quiet, and the write is quick.
            App.Cur.NoteSelfCopy();
            if (!await ClipboardIO.SetTextAsync(text))
            {
                App.Cur.CancelSelfCopy();
                SetStatus("The clipboard is locked by another app - nothing was pasted");
                return;
            }
            MarkUsed(items);
            if (!paste) { HideOrConfirm("Copied"); return; }

            // Focus is handed to the target on purpose; the deactivation that causes must not
            // count as "clicked elsewhere" and hide the window.
            _handingOff = true;
            bool pasted;
            try
            {
                await PasteService.SettleInput();
                // Either way the target gets focus before we let go of it (HideWindow does it
                // when hiding), so Windows never gets to pick some other window instead.
                if (keepOpen) PasteService.Focus(_target);
                else HideWindow();
                pasted = await PasteService.PasteInto(_target, _settings.PasteDelayMs, _settings.UseShiftInsert);
            }
            finally { _handingOff = false; }

            if (keepOpen) SetStatus(pasted ? "Pasted" : "Copied - the previous window could not be reached");
        }
        else
        {
            var item = items[0];
            var image = LoadFull(item);
            if (image is null) { SetStatus("That image is missing"); return; }
            App.Cur.NoteSelfCopy();
            ClipboardIO.SetImage(image, item.ImageFile);
            MarkUsed(items);
            HideOrConfirm("Image copied");
        }
    }

    private void CopyAsFiles()
    {
        var items = Selection().Where(i => i.Kind == ClipKind.Image).ToList();
        if (items.Count == 0) return;

        var paths = items.Select(HistoryStore.ExportForFileCopy).Where(p => p != null).Cast<string>().ToList();
        if (paths.Count == 0) { SetStatus("Could not prepare the file"); return; }

        App.Cur.NoteSelfCopy();
        ClipboardIO.SetFiles(paths);
        MarkUsed(items);
        HideOrConfirm(paths.Count == 1 ? "Copied as a file" : $"Copied as {paths.Count} files");
    }

    /// <summary>After a clip is used: hides the window, unless it is pinned open, in which case
    /// it stays where it is and says what happened.</summary>
    private void HideOrConfirm(string status)
    {
        if (_sticky) SetStatus(status);
        else HideWindow();
    }

    private void MarkUsed(IEnumerable<ClipItem> items)
    {
        // Stamp the first selected clip last, so it is the one highlighted next time.
        var now = DateTime.UtcNow;
        var list = items.ToList();
        for (int n = list.Count - 1; n >= 0; n--)
        {
            list[n].LastUsedUtc = now.AddTicks(list.Count - 1 - n);
            list[n].UseCount++;
        }
        _usedSinceShown.AddRange(list);
        _history.QueueSave();
    }

    private static BitmapSource? LoadFull(ClipItem item)
    {
        try
        {
            if (item.ImageFile is null || !File.Exists(item.ImageFile)) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(item.ImageFile);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ delete

    private void DeleteSelected()
    {
        var list = ActiveList;
        var items = Selection();
        if (items.Count == 0) return;

        int index = list.SelectedIndex;
        int n = _history.Remove(items);
        RefreshViews();

        if (list.Items.Count > 0)
        {
            list.SelectedIndex = Math.Clamp(index, 0, list.Items.Count - 1);
            list.ScrollIntoView(list.SelectedItem);
        }
        SetStatus(n == 1 ? "Deleted · Ctrl+Z undoes" : $"Deleted {n} · Ctrl+Z undoes");
    }

    private void Undo()
    {
        int n = _history.Undo();
        RefreshViews();
        SetStatus(n == 0 ? "Nothing to undo" : n == 1 ? "Restored 1 clip" : $"Restored {n} clips");
    }

    private void TogglePin()
    {
        var items = Selection();
        if (items.Count == 0) return;
        bool pin = !items[0].Pinned;
        foreach (var i in items) i.Pinned = pin;
        _history.QueueSave();
        RefreshViews();
        ActiveList.SelectedItems.Clear();
        foreach (var i in items) ActiveList.SelectedItems.Add(i);
        if (items.Count > 0) ActiveList.ScrollIntoView(items[0]);
        SetStatus(pin ? "Pinned" : "Unpinned");
    }

    // ------------------------------------------------------------------- notes

    private void OpenNoteEditor()
    {
        FlushFilter();
        var items = Selection();
        if (items.Count == 0) return;

        _noteTarget = items[0];
        _noteOpen = true;
        NoteTitle.Text = _noteTarget.Note is { Length: > 0 } ? "Edit note" : "Add note";
        NoteBox.Text = _noteTarget.Note ?? "";
        NoteOverlay.Visibility = Visibility.Visible;
        NoteBox.Focus();
        NoteBox.SelectAll();
    }

    private void SaveNote()
    {
        if (_noteTarget is { } item)
        {
            var before = item.Note;
            item.Note = NoteBox.Text;
            if (item.Note != before)
            {
                _history.QueueSave();
                RefreshViews();
                SetStatus(item.Note is null ? "Note removed" : "Note saved");
            }
        }
        CloseNoteEditor();
    }

    private void CloseNoteEditor()
    {
        _noteOpen = false;
        _noteTarget = null;
        NoteOverlay.Visibility = Visibility.Collapsed;
        SearchText.Focus();
    }

    private void NoteSave_Click(object sender, RoutedEventArgs e) => SaveNote();

    private void NoteCancel_Click(object sender, RoutedEventArgs e) => CloseNoteEditor();

    private void NoteOverlay_MouseDown(object sender, MouseButtonEventArgs e) => CloseNoteEditor();

    private void NoteCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void NoteBox_TextChanged(object sender, TextChangedEventArgs e) =>
        NoteCounter.Text = $"{NoteBox.Text.Length}/{ClipItem.NoteMaxLength}";

    // ------------------------------------------------------------ context menu

    private void List_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (row is null) return;
        // Right-clicking outside the current selection moves it; inside, keep the multi-selection.
        if (!row.IsSelected)
        {
            ActiveList.SelectedItems.Clear();
            row.IsSelected = true;
        }
        row.Focus();
    }

    private void List_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var items = Selection();
        if (items.Count == 0) return;
        var menu = IsTextTab ? BuildTextMenu(items) : BuildImageMenu(items);
        menu.PlacementTarget = ActiveList;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            // If focus wandered off while the menu was up, honour the auto-hide now.
            if (!IsActive && _settings.HideOnFocusLoss && !_sticky && !_settingsOpen) HideWindow();
        };
        _menuOpen = true;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private ContextMenu BuildTextMenu(List<ClipItem> items)
    {
        var menu = new ContextMenu();
        string many = items.Count > 1 ? $" {items.Count} clips" : "";

        menu.Items.Add(Item($"Paste{(many.Length > 0 ? many : "")} into last app", "", "Enter",
            () => UseSelection(paste: true)));
        menu.Items.Add(Item($"Copy{many}", "", "Ctrl+Enter", () => UseSelection(paste: false)));

        if (items.Count == 1 && items[0].Tag == "LINK")
            menu.Items.Add(Item("Open link", "", null, () => OpenExternal(items[0].Text)));

        menu.Items.Add(new Separator());
        if (items.Count == 1)
            menu.Items.Add(Item(items[0].Note is { Length: > 0 } ? "Edit note…" : "Add note…", "", "Ctrl+N",
                OpenNoteEditor));
        menu.Items.Add(Item(items[0].Pinned ? "Unpin" : "Pin", "", "Ctrl+P", TogglePin));
        menu.Items.Add(Item(items.Count > 1 ? $"Delete{many}" : "Delete", "", "Del", DeleteSelected));
        return menu;
    }

    private ContextMenu BuildImageMenu(List<ClipItem> items)
    {
        var menu = new ContextMenu();
        string many = items.Count > 1 ? $" {items.Count} images" : "";

        menu.Items.Add(Item("Copy image", "", "Enter", () => UseSelection(paste: false)));
        menu.Items.Add(Item($"Copy as file{many}", "", "Ctrl+Shift+C", CopyAsFiles));

        // Greenshot is the natural next stop for a screenshot, so offer it when it is installed.
        if (ExternalApps.Greenshot(_settings.GreenshotPath) is { } greenshot)
            menu.Items.Add(Item(items.Count > 1 ? $"Open{many} in Greenshot" : "Open in Greenshot",
                "", "Ctrl+G", () => OpenInGreenshot(items, greenshot)));

        if (items.Count == 1)
        {
            menu.Items.Add(Item("Save as…", "", null, () => SaveAs(items[0])));
            menu.Items.Add(Item("Open", "", null, () => OpenExternal(items[0].ImageFile)));
        }
        menu.Items.Add(new Separator());
        if (items.Count == 1)
            menu.Items.Add(Item(items[0].Note is { Length: > 0 } ? "Edit note…" : "Add note…", "", "Ctrl+N",
                OpenNoteEditor));
        menu.Items.Add(Item(items[0].Pinned ? "Unpin" : "Pin", "", "Ctrl+P", TogglePin));
        menu.Items.Add(Item(items.Count > 1 ? $"Delete{many}" : "Delete", "", "Del", DeleteSelected));
        return menu;
    }

    private static MenuItem Item(string header, string glyph, string? gesture, Action action)
    {
        var item = new MenuItem { Header = header, Icon = glyph };
        if (gesture != null) item.InputGestureText = gesture;
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>Hands the image to Greenshot's editor for markup. Greenshot gets a temp copy,
    /// never our history file, so saving over it there cannot corrupt the clip.</summary>
    private void OpenInGreenshot(List<ClipItem> items, string greenshotPath)
    {
        var opened = 0;
        foreach (var item in items.Take(5))
        {
            var path = HistoryStore.ExportForFileCopy(item);
            if (path is null) continue;
            if (ShellLauncher.Start(greenshotPath, $"/openfile \"{path}\"")) opened++;
        }

        if (opened == 0) { SetStatus("Could not start Greenshot"); return; }
        HideWindow(returnFocus: false);
    }

    private void SaveAs(ClipItem item)
    {
        if (item.ImageFile is null || !File.Exists(item.ImageFile)) { SetStatus("That image is missing"); return; }
        _dialogOpen = true;
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "PNG image|*.png",
                FileName = $"Clip {item.CreatedUtc.ToLocalTime():yyyy-MM-dd HHmmss}.png",
                AddExtension = true
            };
            if (dialog.ShowDialog(this) == true)
            {
                File.Copy(item.ImageFile, dialog.FileName, true);
                SetStatus("Saved");
            }
        }
        catch { SetStatus("Could not save"); }
        finally { _dialogOpen = false; }
    }

    /// <summary>Opens a link or file. We hand it to Explorer rather than starting it ourselves:
    /// this process may be elevated, and nobody wants their browser launched as administrator.</summary>
    private void OpenExternal(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
            HideWindow(returnFocus: false);
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                HideWindow(returnFocus: false);
            }
            catch { SetStatus("Could not open that"); }
        }
    }

    // ---------------------------------------------------------------- keyboard

    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_settingsOpen || _noteOpen || SearchText.IsKeyboardFocusWithin) return;
        if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;

        // Typing anywhere in the window starts a search - no need to aim for the box.
        SearchText.Focus();
        SearchText.AppendText(e.Text);
        SearchText.CaretIndex = SearchText.Text.Length;
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (_settingsOpen)
        {
            if (key == Key.Escape) { CloseSettings(); e.Handled = true; }
            return;
        }

        if (_noteOpen)
        {
            if (key == Key.Enter) { SaveNote(); e.Handled = true; }
            else if (key == Key.Escape) { CloseNoteEditor(); e.Handled = true; }
            return;
        }

        // Alt+1..9 grabs the nth clip straight away.
        if (mods == ModifierKeys.Alt && key is >= Key.D1 and <= Key.D9)
        {
            int index = key - Key.D1;
            if (index < ActiveList.Items.Count)
            {
                ActiveList.SelectedIndex = index;
                UseSelection(paste: IsTextTab);
            }
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.Escape:
                if (SearchText.Text.Length > 0) { SearchText.Clear(); SearchText.Focus(); }
                else HideWindow();
                e.Handled = true;
                return;

            case Key.Enter:
                if (mods.HasFlag(ModifierKeys.Control)) UseSelection(paste: false);
                else UseSelection(paste: IsTextTab);
                e.Handled = true;
                return;

            case Key.Delete:
                DeleteSelected();
                e.Handled = true;
                return;

            case Key.Back:
                // Backspace edits the query while typing, otherwise it deletes clips.
                if (SearchText.IsKeyboardFocusWithin && SearchText.Text.Length > 0) return;
                DeleteSelected();
                e.Handled = true;
                return;

            case Key.Down or Key.Up when SearchText.IsKeyboardFocusWithin:
                MoveSelection(key == Key.Down ? 1 : -1);
                e.Handled = true;
                return;

            case Key.Tab when mods.HasFlag(ModifierKeys.Control):
                Tabs.SelectedIndex = 1 - Tabs.SelectedIndex;
                e.Handled = true;
                return;

            case Key.F when mods == ModifierKeys.Control:
                SearchText.Focus();
                SearchText.SelectAll();
                e.Handled = true;
                return;

            case Key.P when mods == ModifierKeys.Control:
                TogglePin();
                e.Handled = true;
                return;

            case Key.N when mods == ModifierKeys.Control:
                OpenNoteEditor();
                e.Handled = true;
                return;

            case Key.Z when mods == ModifierKeys.Control:
                Undo();
                e.Handled = true;
                return;

            case Key.C when mods == (ModifierKeys.Control | ModifierKeys.Shift):
                if (!IsTextTab) CopyAsFiles();
                e.Handled = true;
                return;

            case Key.G when mods == ModifierKeys.Control:
                if (!IsTextTab && ExternalApps.Greenshot(_settings.GreenshotPath) is { } greenshot)
                    OpenInGreenshot(Selection(), greenshot);
                e.Handled = true;
                return;

            case Key.D when mods == ModifierKeys.Control:
                Density_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;

            case Key.OemComma when mods == ModifierKeys.Control:
                OpenSettings();
                e.Handled = true;
                return;

            case Key.D1 when mods == ModifierKeys.Control:
                Tabs.SelectedIndex = 0;
                e.Handled = true;
                return;

            case Key.D2 when mods == ModifierKeys.Control:
                Tabs.SelectedIndex = 1;
                e.Handled = true;
                return;
        }
    }

    private void MoveSelection(int delta)
    {
        var list = ActiveList;
        if (list.Items.Count == 0) return;
        int next = Math.Clamp(list.SelectedIndex + delta, 0, list.Items.Count - 1);
        list.SelectedIndex = next;
        list.ScrollIntoView(list.Items[next]);

        // Hand focus to the list so arrow keys keep working naturally.
        if (list.ItemContainerGenerator.ContainerFromIndex(next) is ListBoxItem row) row.Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The tray owns the lifetime: closing the window just puts it away.
        e.Cancel = true;
        HideWindow();
    }
}
