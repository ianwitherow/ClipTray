# Releasing ClipTray

## Cutting a release

From WSL, on a clean `main` that matches `origin/main`:

```
tools/release.sh 1.2.0
```

That sets `<Version>` in `ClipTray.csproj` (the only place the version lives: the installer reads
it back from the built exe), commits "Release v1.2.0", creates the annotated tag `v1.2.0` and
pushes `main` and the tag.

The tag starts the [Release workflow](../.github/workflows/release.yml), which:

1. builds the self-contained app on a GitHub-hosted Windows runner and checks its product name
   and versions;
2. compiles `ClipTray-Setup.exe` with Inno Setup and checks it;
3. publishes a GitHub release with `ClipTray-Setup.exe` and notes listing the commits since the
   previous tag.

Releases are not code-signed, so SmartScreen warns the first time someone runs Setup. The README
and the release notes tell people to choose More info, then Run anyway.

To build and check everything without publishing (do this before the first tag, and after
changing anything about the build), run it by hand: **Actions > Release > Run workflow** on
`main`. The installer is attached to the run as an artifact. Manual runs never publish.

Installed copies pick the release up within a day: the update check reads GitHub's
`releases/latest`, downloads the `ClipTray-Setup.exe` asset, checks it against the SHA-256
digest GitHub lists for the asset and runs it with `/SILENT /SUPPRESSMSGBOXES /NORESTART /UPDATE`
(see `Services/UpdateService.cs` and the `IsUpdate` parts of `installer/ClipTray.iss`). So the
installer must keep that name, and a release meant for everyone must not be marked as a
pre-release, which `releases/latest` skips.

If a tagged run fails, fix the problem on `main`, delete the tag and release again:

```
git push origin :refs/tags/v1.2.0 && git tag -d v1.2.0
tools/release.sh 1.2.0
```

## Building the installer locally

```
installer\build-installer.cmd
```

This publishes the app to `bin\publish` and compiles `dist\ClipTray-Setup.exe` (about 47 MB: it
carries its own copy of .NET). It needs Inno Setup 6: `winget install JRSoftware.InnoSetup`.
`build-installer.cmd publish` and `build-installer.cmd package` run either half on its own.

## Going public

1. Look through the whole history again for anything personal or from work: names, emails,
   machine paths, work data, personal config (`git log --all -p`). Rewriting history after the
   repo is public does not take it back.
2. Make the repo public: `gh api -X PATCH repos/ianwitherow/ClipTray -F private=false`.
3. Turn on CodeQL (default setup, no workflow file; free on public repos):
   `gh api -X PATCH repos/ianwitherow/ClipTray/code-scanning/default-setup -f state=configured`.
   The CodeQL badge in the README starts working once it has run.
4. Check that secret scanning and push protection came on with going public:
   `gh api repos/ianwitherow/ClipTray --jq .security_and_analysis`.
5. Publish a release.
