#!/usr/bin/env bash
# Cuts a release: sets <Version> in ClipTray.csproj, commits "Release vX.Y.Z", creates the
# annotated tag vX.Y.Z and pushes main and the tag. The Release workflow then builds, signs and
# publishes the installer. Run it from WSL on a clean main that matches origin/main.
#
#   tools/release.sh 1.2.0
set -euo pipefail

version="${1:-}"
if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "usage: tools/release.sh <major.minor.patch>" >&2
  exit 1
fi
tag="v$version"

cd "$(dirname "$0")/.."

fail() { echo "release: $*" >&2; exit 1; }

[[ "$(git rev-parse --abbrev-ref HEAD)" == main ]] || fail "switch to main first"
[[ -z "$(git status --porcelain)" ]] || fail "commit or stash your changes first"
git fetch --quiet --tags origin main
[[ "$(git rev-parse HEAD)" == "$(git rev-parse origin/main)" ]] || fail "main is not the same as origin/main: pull or push first"
! git rev-parse -q --verify "refs/tags/$tag" >/dev/null || fail "$tag already exists"

current=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' ClipTray.csproj)
[[ -n "$current" ]] || fail "no <Version> in ClipTray.csproj"
printf '%s\n%s\n' "$current" "$version" | sort -V -C || fail "$version is older than the current $current"

# The version may already be set, e.g. when re-tagging after a failed run.
if [[ "$current" != "$version" ]]; then
  sed -i "s:<Version>$current</Version>:<Version>$version</Version>:" ClipTray.csproj
  git commit --quiet -m "Release $tag" -- ClipTray.csproj
fi

git tag -a "$tag" -m "ClipTray $version"
git push --atomic origin main "$tag"

echo "Pushed $tag. Watch it build: https://github.com/ianwitherow/ClipTray/actions/workflows/release.yml"
