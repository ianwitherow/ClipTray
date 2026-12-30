# ClipTray

[![CodeQL](https://github.com/ianwitherow/ClipTray/actions/workflows/github-code-scanning/codeql/badge.svg)](https://github.com/ianwitherow/ClipTray/actions/workflows/github-code-scanning/codeql)
[![Latest release](https://img.shields.io/github/v/release/ianwitherow/ClipTray)](https://github.com/ianwitherow/ClipTray/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)

A tray-resident clipboard manager for Windows 11 / 10, written in C# (WPF, .NET 9).

Double-click the tray icon - or hit the global shortcut - and a small frameless window
appears at your pointer with everything you have copied. Pick a clip, and it goes straight
back into the app you were working in.

<p align="center">
  <img src="docs/media/text-compact.png" width="400" alt="ClipTray's compact list: one line per clip with the app it came from, notes, a pinned clip at the top and a date column">
  <img src="docs/media/text-detailed.png" width="400" alt="ClipTray's detailed list: two lines per clip with the source app, how long ago, and a LINK, COLOR, CODE or PATH chip">
</p>

## Install

Download **ClipTray-Setup.exe** from the
[latest release](https://github.com/ianwitherow/ClipTray/releases/latest) and run it. It works on
Windows 10 (1809 or later) and Windows 11, and carries its own copy of .NET, so there is no
runtime to install.

- Setup asks for administrator rights, because ClipTray runs elevated (see
  [Working with apps that run as administrator](#working-with-apps-that-run-as-administrator)).
- Until releases are code-signed, Windows may say it protected your PC: choose **More info**,
  then **Run anyway**.
- You get a normal wizard, a choice of install folder (default `C:\Program Files\ClipTray`), and
  two tick boxes on the last page - *Start ClipTray when I sign in to Windows* and *Run ClipTray
  now*, both ticked by default.
- The startup task is registered for whoever is signed in to the UAC prompt, so if an
  administrator installs it *for* someone else, that person should flip **Start with Windows**
  in Settings once.
- Uninstalling removes the startup task and closes the running copy; it leaves clipboard
  history alone.
- **Updates install themselves.** Once a day ClipTray checks for a new release and offers it in a
  notification, the tray menu and Settings. One click downloads it, checks it against the
  release's SHA-256 checksum and installs it: a progress window appears for a few seconds, then
  ClipTray starts again with your history. A copy you didn't install with Setup (a build from
  source, say) links to the release page instead.

## What it does

- **Text tab** - every text clip, newest first, with the app it came from, when it happened,
  and a type chip (LINK / COLOR / PATH / EMAIL / CODE / NUM). Hex colours show a real swatch.
- **Images tab** - thumbnails with timestamp, dimensions and file size.
- **Double-click a text clip** - copies it, hides the window, and pastes it into the window that
  had focus when you summoned ClipTray. A setting can keep the window open instead - the paste
  still lands in the previous app, handy for pasting several clips in a row.
- **Double-click an image** - copies it and dismisses; no auto-paste.
- **Right-click** - copy (no paste), pin, delete; images also get *Copy as file* (paste a real
  `.png` into Explorer, Teams, an email), *Open in Greenshot* for markup (shown when Greenshot is
  installed), *Save as…* and *Open*.
- **Del / Backspace** - deletes the selection. Multi-select works (Ctrl+click, Shift+click,
  Ctrl+A), and **Ctrl+Z** brings deletions back.
- **Search** - just start typing; it filters as you go.
- **Notes** - `Ctrl+N` (or right-click) attaches a short label to any clip or image: "github
  token", "staging connection string". Notes show on the row in the accent colour, are limited
  to 100 characters, and the search box matches them too.
- **Pinned clips** stay at the top and survive both trimming and *Clear*.
- **Two densities** - a compact one line per clip with a date column (the default), or the roomy
  view (two lines, source app, type chip). Toggle from the title bar, `Ctrl+D`, or Settings;
  each tab remembers its own density.

<p align="center">
  <img src="docs/media/images.png" width="400" alt="The Images tab: a grid of thumbnails, each with when it was copied, its size in pixels and its file size, and a pinned image with a note">
</p>

## Working with apps that run as administrator

Windows blocks lower-integrity processes from sending input to elevated windows (UIPI). So the
app's manifest requests `highestAvailable`: on an admin account it runs elevated, and the global
hotkey and the synthetic Ctrl+V then reach elevated windows like an admin terminal or Registry
Editor. On a standard account it runs normally and everything except elevated targets works.

That is also why **Start with Windows** registers a *Scheduled Task* (logon trigger, "run with
highest privileges") instead of a Run-key entry: a task can start elevated at sign-in without a
UAC prompt. If task registration is unavailable, it falls back to the Run key and tells you.

Links and files opened from the menus are launched via Explorer, so your browser never inherits
administrator rights from ClipTray.

## Shortcuts

| Key | Action |
| --- | --- |
| `Ctrl+Shift+X` | Show / hide the window (configurable in Settings) |
| `Enter` | Text: copy + paste into the previous app. Images: copy + dismiss |
| `Ctrl+Enter` | Copy only, then dismiss |
| `Ctrl+Shift+C` | Images: copy as a file |
| `Ctrl+G` | Images: open in Greenshot |
| `Ctrl+D` | Switch between the detailed and compact list |
| `Del` / `Backspace` | Delete the selection |
| `Ctrl+Z` | Undo the last delete or clear |
| `Ctrl+P` | Pin / unpin |
| `Ctrl+N` | Add or edit a note on the selected clip |
| `Alt+1` … `Alt+9` | Use the nth clip immediately |
| `Ctrl+Tab`, `Ctrl+1`, `Ctrl+2` | Switch tabs |
| `Ctrl+F` | Jump to search (or just start typing) |
| `Ctrl+,` | Settings |
| `Esc` | Clear the search, else hide the window |

The window is dragged by its title strip and resized from any edge. By default it stays on top
until you dismiss it (Esc, the close button, or picking a clip); turn on *Hide when it loses
focus* in Settings if you would rather it got out of the way on its own. The pin button in the
title bar keeps it up until you unpin it or close it: picking a clip pastes or copies it and
leaves the window open, and it no longer hides when it loses focus. It always opens on the Text tab
with the clip you last pasted from it highlighted - remembered across restarts - so the shortcut
followed by Enter repeats your last paste. Before anything has been used, the newest clip is
selected instead.

## Settings

<p align="center">
  <img src="docs/media/settings.png" width="400" alt="The settings panel: the global shortcut, start with Windows, and switches for the list density, hiding on focus loss, keeping the window open, opening near the pointer, capturing images and trimming whitespace">
</p>

Global hotkey · start with Windows · compact list · hide when it loses focus (off by default) ·
keep the window open after pasting · open near the
pointer (or remember its last position) · capture images · trim whitespace · paste with
Shift+Insert (for terminals) · accent colour · how many text clips (25 - 5,000) and images
(10 - 300) to keep · paste delay · a list of apps whose copies are never recorded · clear
history · open the data folder.

`settings.json` also holds `GreenshotPath`, for pointing at a portable Greenshot the
auto-detection cannot find.

The tray menu adds **Pause capture** for when you would rather nothing was recorded.

## Privacy

What you copy stays on your PC: no telemetry, no sync, no account.

- The only thing ClipTray fetches on its own is the latest release information from GitHub
  (`api.github.com`), once a day, to tell you about updates. The request carries nothing but
  ClipTray's version, and **Check for updates automatically** in Settings turns it off. An update
  itself is downloaded only when you choose to install it.

- History lives in `%LocalAppData%\ClipTray` (`settings.json`, `history.json`, `images\`,
  `thumbs\`).
- Clipboard entries marked by the source app as "do not record" (the formats password managers
  set, e.g. `ExcludeClipboardContentFromMonitorProcessing`) are ignored.
- `keepass`, `keepassxc`, `1password`, `bitwarden`, `dashlane`, `lastpass` and `protonpass` are
  excluded by default; edit the list in Settings.
- The window, its tooltips and its menus are left out of screen sharing, recordings and
  screenshots, so a meeting never sees your history while you still do. Turn off "Hide from
  screen sharing" in Settings to screenshot ClipTray itself.
- Set `CLIPTRAY_DATA` to a folder to run portable, or to keep a test run away from real history.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by
[SignPath Foundation](https://signpath.org).

- Committers and reviewers: [the repository owner](https://github.com/ianwitherow)
- Approvers: [the repository owner](https://github.com/ianwitherow)

Only releases built from this repository by the
[Release workflow](.github/workflows/release.yml) are signed. Signing starts once SignPath
accepts the project; until then, releases are unsigned.

## Storage and speed

One JSON file plus one PNG per image:

```
%LocalAppData%\ClipTray\history.json     all text clips and image metadata
%LocalAppData%\ClipTray\images\*.png     full-size images
%LocalAppData%\ClipTray\thumbs\*.png     320 px thumbnails for the grid
```

Text clips live in memory, so searching never touches the disk. Measured on a 5,000-clip
history (about 1.4 MB of text, the realistic worst case at the maximum setting):

| | |
| --- | --- |
| Filter + re-sort, per keystroke | **0.4 - 1.0 ms** |
| `history.json` | 3.0 MB |
| Save (debounced 2 s, on a worker thread) | 52 ms |
| Load at startup | 47 ms |

So `he` against 5,000 clips is about a millisecond of work, and the list only ever renders the
dozen or so rows you can see. Keystrokes are coalesced over 60 ms, saves never run on the UI
thread, and the row text each clip displays is computed once and cached.

## Building

```
dotnet build -c Release
dotnet run
```

Output: `bin\Release\net9.0-windows\ClipTray.exe`. Requires the .NET 9 SDK to build and the .NET 9
desktop runtime to run.

Because of the manifest, launching the exe directly shows a UAC prompt on an admin account.
For a quick debug run without elevation, build with the alternate manifest:

```
dotnet build -p:ApplicationManifest=app.asinvoker.manifest -o bin\Debug\NoElevation
```

`installer\build-installer.cmd` builds the installer, `dist\ClipTray-Setup.exe`; it needs Inno
Setup 6 (`winget install JRSoftware.InnoSetup`). Cutting releases and code signing are covered in
[docs/RELEASING.md](docs/RELEASING.md).

## Command line

| | |
| --- | --- |
| `--show` | start and open the window straight away |
| `--enable-autostart` / `--disable-autostart` | register or remove the startup task, then exit |
| `--quit` | tell a running copy to exit (used by the uninstaller) |

## Layout

```
App.xaml(.cs)            tray icon, single-instance, clipboard capture, hotkey wiring
Models/ClipItem.cs       one clip: text or image, plus everything the row displays
Services/
  Native.cs              Win32: hotkeys, clipboard listener, SendInput, DWM, monitors
  TrayMenu.cs            the tray menu's dark rendering (WinForms will not do it for us)
  ExternalApps.cs        finds Greenshot
  ShellLauncher.cs       starts other apps without passing on our admin rights
  MessageWindow.cs       message-only window owning the listener and the hotkey
  ClipboardIO.cs         reads/writes text, images and file drops (with retries)
  HistoryStore.cs        the two histories, JSON persistence, image files, undo
  PasteService.cs        focus handoff to the previous window, then the paste chord
  Autostart.cs           scheduled task (elevated) or Run key
  AppSettings.cs         settings model + load/save
  AppIcons.cs            per-app icons and friendly names
  Theme.cs               accent colour swapping
Views/ClipWindow         the window: tabs, lists, menus, keyboard model
Views/SettingsPanel      the settings screen
Themes/Dark.xaml         the whole look: colours, controls, list rows
installer/ClipTray.iss   Inno Setup script
installer/build-installer.cmd
tools/release.sh         bumps the version, tags and pushes a release
.github/workflows/       the Release workflow
.github/signpath/        SignPath artifact configurations
docs/RELEASING.md        releases, going public, code signing setup
docs/media/              README screenshots (sample data)
```

## Notes and limits

- Acrylic backdrop and rounded corners use DWM APIs from Windows 11 22H2; older builds fall
  back to an opaque surface automatically.
- Text is stored as plain text, so pasting never drags along someone else's fonts or colours.
- Repeating a copy floats the existing entry back to the top instead of duplicating it.
- Images are kept as PNG on disk; deleting a clip deletes its files once it drops out of undo.

## License

[MIT](LICENSE)
