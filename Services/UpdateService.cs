using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;

namespace ClipTray.Services;

/// <summary>A release on GitHub newer than the running copy.</summary>
public sealed record UpdateInfo(Version Version, string PageUrl, string? InstallerUrl, long InstallerSize, byte[]? Sha256)
{
    public string Display => Version.ToString(3);
}

/// <summary>Checks GitHub once a day for a newer release and installs it on request: downloads
/// ClipTray-Setup.exe, checks it against the SHA-256 GitHub publishes for the asset, and runs
/// it silently with /UPDATE. Setup shows only its progress window, replaces the files and starts
/// ClipTray again, so all the user does is click Install.</summary>
public sealed class UpdateService
{
    private const string Repo = "ianwitherow/ClipTray";
    private const string LatestReleaseApi = $"https://api.github.com/repos/{Repo}/releases/latest";
    public const string ReleasesPage = $"https://github.com/{Repo}/releases/latest";
    private const string InstallerAsset = "ClipTray-Setup.exe";
    private static readonly TimeSpan CheckEvery = TimeSpan.FromDays(1);
    private const int ErrorCancelled = 1223;   // the UAC prompt was declined

    // Before Http, which puts the version in its User-Agent: statics initialise in order.
    public static Version Current { get; } = ReadCurrentVersion();
    public static string CurrentDisplay => Current.ToString(3);

    private static readonly HttpClient Http = CreateClient();
    private static string DownloadDir => Path.Combine(Path.GetTempPath(), "ClipTray", "update");

    private readonly AppSettings _settings;
    private readonly DispatcherTimer _timer;
    private bool _checkedThisRun;
    private string? _activity;   // "Checking...", "Downloading... 40%": shown while busy
    private string? _problem;    // what went wrong with the last check or install

    public UpdateInfo? Available { get; private set; }
    public bool Busy => _activity != null;

    /// <summary>Status, Available or Busy changed.</summary>
    public event Action? Changed;
    /// <summary>The automatic check found a version the user has not been told about yet.</summary>
    public event Action<UpdateInfo>? NewVersionFound;
    /// <summary>Setup is running and will close us shortly: exit now so it can replace the files.</summary>
    public event Action<UpdateInfo>? InstallerStarted;

    public UpdateService(AppSettings settings)
    {
        _settings = settings;
        // Hourly ticks against a stored timestamp rather than a single 24-hour timer, which a
        // sleeping laptop would stretch indefinitely. The first tick, shortly after startup,
        // always checks: an update found before a restart would otherwise go unmentioned.
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(2) };
        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = TimeSpan.FromHours(1);
            if (!_settings.CheckForUpdates) return;
            bool due = !_checkedThisRun
                || _settings.LastUpdateCheckUtc is not { } last
                || DateTime.UtcNow - last >= CheckEvery;
            if (due) await CheckAsync(userAsked: false);
        };
    }

    public void Start() => _timer.Start();

    // ------------------------------------------------------------------ version

    private static Version ReadCurrentVersion()
    {
#if DEBUG
        // Debug builds only: a version in pretend-version.txt in the data folder stands in for
        // the real one, so the check and download can be tried against a real release.
        try
        {
            var file = Path.Combine(AppSettings.DataDir, "pretend-version.txt");
            if (File.Exists(file) && Version.TryParse(File.ReadAllText(file).Trim(), out var pretend))
                return Normalize(pretend);
        }
        catch { }
#endif
        return Normalize(typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0));
    }

    /// <summary>x.y.z only: "1.3.0" parses with no revision, the assembly says 1.3.0.0, and
    /// Version considers those different.</summary>
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    /// <summary>Only a copy the installer put in place can update itself in place. A dev build
    /// or a hand-copied folder is pointed at the release page instead.</summary>
    public static bool IsInstalledCopy
    {
        get
        {
            try
            {
                var dir = Path.GetDirectoryName(Environment.ProcessPath);
                return dir != null && Directory.EnumerateFiles(dir, "unins*.exe").Any();
            }
            catch { return false; }
        }
    }

    public static bool CanInstall(UpdateInfo update) =>
        update.InstallerUrl != null && update.Sha256 != null && (IsInstalledCopy || IsTestMode);

#if DEBUG
    private static bool IsTestMode => File.Exists(Path.Combine(AppSettings.DataDir, "pretend-version.txt"));
#else
    private static bool IsTestMode => false;
#endif

    // ------------------------------------------------------------------- status

    public string Status
    {
        get
        {
            if (_activity != null) return _activity;
            if (Available is { } u) return $"ClipTray {u.Display} is available. You have {CurrentDisplay}.";
            if (_problem != null) return _problem;
            var checkedText = _settings.LastUpdateCheckUtc is { } t ? $" Last checked {Ago(t)}." : "";
            return _checkedThisRun
                ? $"ClipTray {CurrentDisplay} is up to date.{checkedText}"
                : $"ClipTray {CurrentDisplay}.{checkedText}";
        }
    }

    private static string Ago(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes} min ago";
        if (span < TimeSpan.FromDays(1)) return $"{(int)span.TotalHours} h ago";
        return "on " + utc.ToLocalTime().ToString("d MMM");
    }

    private void SetActivity(string? text)
    {
        _activity = text;
        Changed?.Invoke();
    }

    // -------------------------------------------------------------------- check

    public async Task CheckAsync(bool userAsked)
    {
        if (Busy) return;
        SetActivity("Checking for updates…");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var found = await FetchLatestAsync(timeout.Token);
            _checkedThisRun = true;
            _problem = null;
            _settings.LastUpdateCheckUtc = DateTime.UtcNow;
            Available = found;

            bool news = found != null && _settings.NotifiedUpdateVersion != found.Display;
            if (news) ErrorLog.Write($"Update check: ClipTray {found!.Display} is available (running {CurrentDisplay})");
            if (news) _settings.NotifiedUpdateVersion = found!.Display;
            _settings.Save();
            if (news && !userAsked) NewVersionFound?.Invoke(found!);
        }
        catch (Exception ex)
        {
            // Offline is normal for a laptop; keep any update found earlier and say nothing
            // unless the user asked.
            ErrorLog.Write("Update check failed", ex);
            if (userAsked) _problem = "Couldn't reach GitHub to check for updates.";
        }
        finally { SetActivity(null); }
    }

    private static async Task<UpdateInfo?> FetchLatestAsync(CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await Http.SendAsync(request, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;   // no releases yet
        response.EnsureSuccessStatusCode();

        await using var body = await response.Content.ReadAsStreamAsync(cancel);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancel);
        var release = json.RootElement;

        // releases/latest already skips drafts and pre-releases.
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var parsed)) return null;
        var version = Normalize(parsed);
        if (version <= Current) return null;

        var page = release.TryGetProperty("html_url", out var html) ? html.GetString() : null;
        string? url = null;
        long size = 0;
        byte[]? sha256 = null;
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != InstallerAsset) continue;
            url = asset.GetProperty("browser_download_url").GetString();
            size = asset.GetProperty("size").GetInt64();
            // "sha256:<hex>". Without it there is nothing to check the download against, so the
            // update is offered through the release page only.
            if (asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } d
                && d.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                try { sha256 = Convert.FromHexString(d["sha256:".Length..]); } catch (FormatException) { }
            }
        }
        return new UpdateInfo(version, page ?? ReleasesPage, url, size, sha256);
    }

    // ------------------------------------------------------------------ install

    /// <summary>Downloads, verifies and starts Setup, then raises <see cref="InstallerStarted"/>.
    /// A copy that cannot update itself opens the release page instead.</summary>
    public async Task InstallAsync()
    {
        if (Busy || Available is not { } update) return;
        if (!CanInstall(update))
        {
            ShellLauncher.Start("explorer.exe", $"\"{update.PageUrl}\"");
            return;
        }

        SetActivity($"Downloading ClipTray {update.Display}…");
        FileStream? installer = null;
        try
        {
            installer = await DownloadAsync(update, percent =>
                SetActivity($"Downloading ClipTray {update.Display}… {percent}%"));
            _problem = null;
            ErrorLog.Write($"Downloaded ClipTray {update.Display} Setup, SHA-256 matches the release: {installer.Name}");

            if (IsTestMode)
            {
                _problem = $"Test mode: ClipTray {update.Display} downloaded and its checksum matched. Not installing.";
                Available = null;
                return;
            }

            SetActivity($"Installing ClipTray {update.Display}…");
            _settings.PendingUpdateVersion = update.Display;
            _settings.Save();

            // Elevated like us (Setup needs admin), so no UAC prompt when we run elevated.
            // /SILENT shows only Setup's progress window, which closes when it is done; /UPDATE
            // tells it to leave autostart as it is and start ClipTray again afterwards.
            Process.Start(new ProcessStartInfo(installer.Name, "/SILENT /SUPPRESSMSGBOXES /NORESTART /UPDATE")
            {
                UseShellExecute = true
            });
            InstallerStarted?.Invoke(update);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            _settings.PendingUpdateVersion = null;
            _settings.Save();
            _problem = "Update cancelled.";
        }
        catch (Exception ex)
        {
            ErrorLog.Write($"Installing ClipTray {update.Display} failed", ex);
            _settings.PendingUpdateVersion = null;
            _settings.Save();
            _problem = "The update could not be downloaded. Try again later, or use the release page.";
        }
        finally
        {
            installer?.Dispose();
            SetActivity(null);
        }
    }

    /// <summary>Returns the verified installer, still open and shared for reading only, so
    /// nothing can swap the file between the checksum and Setup starting from it.</summary>
    private static async Task<FileStream> DownloadAsync(UpdateInfo update, Action<int> progress)
    {
        Directory.CreateDirectory(DownloadDir);
        var path = Path.Combine(DownloadDir, $"ClipTray-Setup-{update.Display}.exe");

        using (var response = await Http.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync();
            await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[128 * 1024];
            long total = 0;
            int lastPercent = -1, read;
            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read));
                total += read;
                int percent = update.InstallerSize > 0 ? (int)Math.Min(100, total * 100 / update.InstallerSize) : 0;
                if (percent != lastPercent) { lastPercent = percent; progress(percent); }
            }
        }

        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var actual = await SHA256.HashDataAsync(file);
            if (!CryptographicOperations.FixedTimeEquals(actual, update.Sha256))
                throw new InvalidDataException(
                    $"Downloaded installer's SHA-256 {Convert.ToHexString(actual)} does not match the release's {Convert.ToHexString(update.Sha256!)}");
            return file;
        }
        catch
        {
            file.Dispose();
            try { File.Delete(path); } catch { }
            throw;
        }
    }

    /// <summary>Removes installers left over from earlier updates. Called at startup, by which
    /// time any Setup we started has long finished with its file.</summary>
    public static void CleanUpDownloads()
    {
        try { if (Directory.Exists(DownloadDir)) Directory.Delete(DownloadDir, recursive: true); }
        catch (Exception ex) { ErrorLog.Write("Could not clear old update downloads", ex); }
    }

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        // GitHub's API refuses requests without a User-Agent.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClipTray", CurrentDisplay));
        return http;
    }
}
