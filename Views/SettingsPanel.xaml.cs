using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipTray.Models;
using ClipTray.Services;

namespace ClipTray.Views;

public partial class SettingsPanel : UserControl
{
    private AppSettings _settings = null!;
    private HistoryStore _history = null!;
    private UpdateService _updates = null!;
    private bool _loading;
    private readonly List<Border> _swatches = new();

    public event Action? BackRequested;
    public event Action<string>? StatusRequested;
    /// <summary>Raised when the user picks a new combination; the host re-registers it and
    /// reports back through <see cref="ShowHotkeyProblem"/>.</summary>
    public event Action? HotkeyChangeRequested;
    /// <summary>Raised when the compact/detailed switch flips, so the window can swap templates.</summary>
    public event Action? DensityChanged;
    /// <summary>Raised when "hide from screen sharing" flips, so the window can apply it.</summary>
    public event Action? CaptureProtectionChanged;

    public SettingsPanel()
    {
        InitializeComponent();
    }

    public void Initialize(AppSettings settings, HistoryStore history, UpdateService updates)
    {
        _settings = settings;
        _history = history;
        _updates = updates;
        _updates.Changed += RefreshUpdate;

        HotkeyPicker.HotkeyChanged += (_, _) =>
        {
            _settings.HotkeyModifiers = HotkeyPicker.Modifiers;
            _settings.HotkeyKey = HotkeyPicker.HotKey;
            _settings.Save();
            HotkeyChangeRequested?.Invoke();
        };

        ReloadState();
    }

    /// <summary>Pulls every control back in line with the stored settings.</summary>
    public void ReloadState()
    {
        var settings = _settings;
        _loading = true;

        HotkeyPicker.Modifiers = settings.HotkeyModifiers;
        HotkeyPicker.HotKey = settings.HotkeyKey;

        StartupSwitch.IsChecked = Autostart.IsEnabled();
        StartupNote.Text = Autostart.UsesScheduledTask
            ? "Registered as a scheduled task so it can start with admin rights and no UAC prompt."
            : "Added to the startup list for your account.";

        CompactSwitch.IsChecked = settings.CompactTextList;
        CompactImagesSwitch.IsChecked = settings.CompactImageList;
        HideOnBlurSwitch.IsChecked = settings.HideOnFocusLoss;
        KeepOpenSwitch.IsChecked = settings.KeepOpenAfterPaste;
        AtCursorSwitch.IsChecked = settings.ShowAtCursor;
        CaptureImagesSwitch.IsChecked = settings.CaptureImages;
        TrimSwitch.IsChecked = settings.TrimWhitespace;
        ShiftInsertSwitch.IsChecked = settings.UseShiftInsert;
        HideFromCaptureSwitch.IsChecked = settings.HideFromCapture;
        CheckUpdatesSwitch.IsChecked = settings.CheckForUpdates;
        RefreshUpdate();

        TextLimitSlider.Value = settings.MaxTextItems;
        ImageLimitSlider.Value = settings.MaxImageItems;
        DelaySlider.Value = settings.PasteDelayMs;
        UpdateLimitLabels();

        IgnoreBox.Text = settings.IgnoredProcessesText;

        BuildAccentSwatches();

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        FooterInfo.Text = $"ClipTray {version?.ToString(3)} · " +
                          (Native.IsElevated()
                              ? "running as administrator"
                              : "not elevated - the hotkey will not reach admin windows");
        DataFolderPath.Text = AppSettings.DataDir;

        _loading = false;
    }

    private void BuildAccentSwatches()
    {
        AccentPanel.Children.Clear();
        _swatches.Clear();

        foreach (var hex in Theme.AccentChoices)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex)!;
            var swatch = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(color),
                Margin = new Thickness(0, 0, 9, 0),
                BorderThickness = new Thickness(2.5),
                BorderBrush = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Tag = hex,
                ToolTip = hex
            };
            swatch.MouseLeftButtonUp += (s, _) =>
            {
                var picked = (string)((Border)s).Tag;
                _settings.Accent = picked;
                _settings.Save();
                Theme.ApplyAccent(picked);
                MarkSelectedSwatch();
                StatusRequested?.Invoke("Accent updated");
            };
            _swatches.Add(swatch);
            AccentPanel.Children.Add(swatch);
        }
        MarkSelectedSwatch();
    }

    private void MarkSelectedSwatch()
    {
        foreach (var s in _swatches)
        {
            bool selected = string.Equals((string)s.Tag, _settings.Accent, StringComparison.OrdinalIgnoreCase);
            s.BorderBrush = selected ? new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF7)) : Brushes.Transparent;
            s.Opacity = selected ? 1.0 : 0.75;
        }
    }

    public void ResetScroll()
    {
        foreach (var page in new[] { GeneralScroll, WindowScroll, ClipboardScroll, PrivacyScroll })
            page.ScrollToTop();
        (Pages.SelectedContent as ScrollViewer)?.Focus();
    }

    public void ShowHotkeyProblem(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            HotkeyWarning.Visibility = Visibility.Collapsed;
            return;
        }
        HotkeyWarningText.Text = message;
        HotkeyWarning.Visibility = Visibility.Visible;
    }

    private void UpdateLimitLabels()
    {
        TextLimitLabel.Text = $"Keep the last {(int)TextLimitSlider.Value} text clips";
        ImageLimitLabel.Text = $"Keep the last {(int)ImageLimitSlider.Value} images";
        DelayLabel.Text = $"Paste delay: {(int)DelaySlider.Value} ms";
    }

    // ------------------------------------------------------------- handlers

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) return;
        try { Window.GetWindow(this)?.DragMove(); } catch (InvalidOperationException) { }
    }

    private void Startup_Click(object sender, RoutedEventArgs e)
    {
        bool wanted = StartupSwitch.IsChecked == true;
        if (!Autostart.Set(wanted, out var error))
        {
            StartupSwitch.IsChecked = !wanted;
            StatusRequested?.Invoke("Could not change startup");
            if (error != null) ShowHotkeyProblem(error);
            return;
        }

        _settings.StartWithWindows = wanted;
        _settings.Save();
        StatusRequested?.Invoke(wanted ? "Will start with Windows" : "Startup entry removed");
        if (error != null) ShowHotkeyProblem(error);
    }

    private void Switch_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        bool compactChanged = _settings.CompactTextList != (CompactSwitch.IsChecked == true)
                           || _settings.CompactImageList != (CompactImagesSwitch.IsChecked == true);
        _settings.CompactTextList = CompactSwitch.IsChecked == true;
        _settings.CompactImageList = CompactImagesSwitch.IsChecked == true;
        _settings.HideOnFocusLoss = HideOnBlurSwitch.IsChecked == true;
        _settings.KeepOpenAfterPaste = KeepOpenSwitch.IsChecked == true;
        _settings.ShowAtCursor = AtCursorSwitch.IsChecked == true;
        _settings.CaptureImages = CaptureImagesSwitch.IsChecked == true;
        _settings.TrimWhitespace = TrimSwitch.IsChecked == true;
        _settings.UseShiftInsert = ShiftInsertSwitch.IsChecked == true;
        bool captureChanged = _settings.HideFromCapture != (HideFromCaptureSwitch.IsChecked == true);
        _settings.HideFromCapture = HideFromCaptureSwitch.IsChecked == true;
        _settings.CheckForUpdates = CheckUpdatesSwitch.IsChecked == true;
        _settings.Save();
        if (compactChanged) DensityChanged?.Invoke();
        if (captureChanged) CaptureProtectionChanged?.Invoke();
    }

    /// <summary>The status line and its one button: check, install, or (for a copy the
    /// installer did not put there, such as a dev build) open the release page.</summary>
    public void RefreshUpdate()
    {
        UpdateStatus.Text = _updates.Status;
        UpdateButton.IsEnabled = !_updates.Busy;
        UpdateButton.Content = _updates.Available is { } update
            ? UpdateService.CanInstall(update) ? $"Install {update.Display}" : "Release page"
            : "Check now";
    }

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updates.Available != null) _ = _updates.InstallAsync();
        else _ = _updates.CheckAsync(userAsked: true);
    }

    private void TextLimit_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _settings is null) return;
        _settings.MaxTextItems = (int)TextLimitSlider.Value;
        UpdateLimitLabels();
        _settings.Save();
        _history.EnforceLimits();
    }

    private void ImageLimit_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _settings is null) return;
        _settings.MaxImageItems = (int)ImageLimitSlider.Value;
        UpdateLimitLabels();
        _settings.Save();
        _history.EnforceLimits();
    }

    private void Delay_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _settings is null) return;
        _settings.PasteDelayMs = (int)DelaySlider.Value;
        UpdateLimitLabels();
        _settings.Save();
    }

    private void Ignore_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.IgnoredProcessesText = IgnoreBox.Text;
        _settings.Save();
        IgnoreBox.Text = _settings.IgnoredProcessesText;
    }

    private void ClearText_Click(object sender, RoutedEventArgs e)
    {
        int n = _history.TextItems.Count(i => !i.Pinned);
        _history.Clear(ClipKind.Text);
        StatusRequested?.Invoke(n == 0 ? "Nothing to clear" : $"Cleared {n} text clips (Ctrl+Z undoes)");
    }

    private void ClearImages_Click(object sender, RoutedEventArgs e)
    {
        int n = _history.ImageItems.Count(i => !i.Pinned);
        _history.Clear(ClipKind.Image);
        StatusRequested?.Invoke(n == 0 ? "Nothing to clear" : $"Cleared {n} images (Ctrl+Z undoes)");
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppSettings.DataDir}\"") { UseShellExecute = true });
        }
        catch { StatusRequested?.Invoke("Could not open the folder"); }
    }
}
