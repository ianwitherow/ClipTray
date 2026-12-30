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
2. once SignPath is set up (below), sends `ClipTray.exe` and `ClipTray.dll` to SignPath, waits
   for the request to be approved and puts the signed files back into the build;
3. compiles `ClipTray-Setup.exe` with Inno Setup from those files and checks it;
4. once SignPath is set up, sends the installer to SignPath and waits for that approval too;
5. publishes a GitHub release with `ClipTray-Setup.exe` and notes listing the commits since the
   previous tag.

So a signed release asks for two approvals in SignPath: the app first, then the installer.

To build and check everything without publishing (do this before the first tag, and after
changing anything about the build), run it by hand: **Actions > Release > Run workflow** on
`main`. The installer is attached to the run as an artifact. Manual runs never sign or publish.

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
`build-installer.cmd publish` and `build-installer.cmd package` run either half on its own; the
workflow uses them to sign `ClipTray.exe` in between.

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
5. Publish a release, unsigned. SignPath wants a project that is already released and documented.
6. Apply to SignPath (next section).

## Code signing with SignPath (one-time setup)

Not set up yet. Until it is, the workflow skips both signing steps and releases are unsigned.

[SignPath Foundation](https://signpath.org) signs open-source projects for free, with its own
certificate. What it asks for:

- a public repo under an OSI license with no commercial dual licensing (ClipTray is MIT);
- a project that is already released and documented;
- multi-factor sign-in on GitHub and on SignPath for everyone involved;
- the "Code signing policy" section in the README (already there), linked from the releases
  (the workflow's release notes do that);
- a privacy statement only if the app sends data somewhere the user did not ask for. The only
  request ClipTray makes on its own is the daily update check to GitHub, and the README's
  Privacy section says exactly that.

Acceptance is a manual, discretionary decision, and small projects can be turned down.

1. Turn on two-factor authentication on GitHub.
2. Apply at https://signpath.org/apply.
3. Once accepted, in SignPath:
   - add the predefined trusted build system "GitHub.com" and link it to the project;
   - set up the project with the slug `cliptray` and the repository URL
     https://github.com/ianwitherow/ClipTray;
   - add two artifact configurations: slug `app` from
     [.github/signpath/app.xml](../.github/signpath/app.xml), and slug `installer` from
     [.github/signpath/installer.xml](../.github/signpath/installer.xml);
   - create the signing policy `release-signing` with origin verification and trusted build
     system verification on, and yourself as approver ("Allow self-approval" exists for a single
     maintainer);
   - create an API token for a submitter.
4. In GitHub, under **Settings > Secrets and variables > Actions**, add:
   - the secret `SIGNPATH_API_TOKEN`;
   - the variable `SIGNPATH_ORGANIZATION_ID` (signing is skipped while it is empty);
   - optionally the variables `SIGNPATH_PROJECT_SLUG` (default `cliptray`) and
     `SIGNPATH_SIGNING_POLICY_SLUG` (default `release-signing`).

Things to know:

- The artifact configurations were written from SignPath's documentation and have not been
  through SignPath yet. The workflow checks the same product names and versions before it
  submits anything, so a mismatch shows up in the run before it reaches SignPath.
- Inno Setup pads Setup's version strings with trailing spaces, so `installer.xml` has no
  product-name or version restrictions. If SignPath insists on them, they have to match the
  padded values.
- What stays unsigned: Inno Setup's uninstaller, which Setup writes out at install time, so
  removing ClipTray shows an unknown publisher in its UAC prompt. The .NET runtime files in the
  install folder are already signed by Microsoft.
