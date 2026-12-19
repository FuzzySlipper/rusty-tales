#!/bin/sh
# tales: runs the prebuilt Tales release a workspace pins.
#
# install-tales.sh puts this script on PATH as `tales`. It runs the release
# $TALES_VERSION names, else the one `tales --install-release` installed last.
# That release finds the workspace the command acts on, the way the command
# reads its arguments (`tales workspace build ../game`, `tales play --campaign
# ../game/modules/camp`); when its tales.json pins another release
# ("tales": { "version" }, what `tales workspace new` writes), the release
# hands the command back through the file $TALES_HANDOFF names and this script
# runs the pinned release instead.
#
# Releases run from the Tales cache
# (${XDG_CACHE_HOME:-~/.cache}/rusty-tales/pairs/<version>); each is fetched
# from the rusty-tales GitHub Releases the first time it's needed, and after
# that it runs offline.
#
#   tales --install-release [<version>|latest]   install a release and make it the default
#   tales --installed                            list the installed releases
#
# TALES_RELEASES=<url> fetches release archives from a mirror laid out like
# GitHub's release downloads (<url>/tales-v<version>/<archive>).
set -eu

repository=${TALES_REPOSITORY:-FuzzySlipper/rusty-tales}
releases=${TALES_RELEASES:-https://github.com/$repository/releases/download}
cache=${TALES_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/rusty-tales}

fail() {
  echo "tales: $*" >&2
  exit 1
}

platform() {
  case "$(uname -s)-$(uname -m)" in
    Linux-x86_64) echo linux-x64 ;;
    Darwin-arm64) echo osx-arm64 ;;
    *) fail "there is no prebuilt Tales for $(uname -s) $(uname -m); build Tales from source (README)." ;;
  esac
}

latest() {
  curl -fsSL "https://api.github.com/repos/$repository/releases?per_page=50" \
    | grep -o '"tag_name": *"tales-v[^"]*"' \
    | head -n 1 \
    | sed 's/.*"tales-v\([^"]*\)"$/\1/'
}

sha256() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | cut -d ' ' -f 1
  else
    shasum -a 256 "$1" | cut -d ' ' -f 1
  fi
}

install_release() {
  version=$1
  target="$cache/pairs/$version"
  if [ -x "$target/tales" ]; then
    return 0
  fi

  rid=$(platform)
  name="rusty-tales-$version-$rid"
  url="$releases/tales-v$version/$name.tar.gz"
  mkdir -p "$cache/pairs"
  work=$(mktemp -d "$cache/pairs/.download.XXXXXX")
  echo "tales: fetching Tales $version ($rid) from $url" >&2
  if ! curl -fSL --progress-bar "$url" -o "$work/$name.tar.gz" || ! curl -fsSL "$url.sha256" -o "$work/$name.tar.gz.sha256"; then
    rm -r "$work"
    fail "could not download Tales $version for $rid; is tales-v$version published at $releases ?"
  fi

  expected=$(cut -d ' ' -f 1 < "$work/$name.tar.gz.sha256")
  actual=$(sha256 "$work/$name.tar.gz")
  if [ "$expected" != "$actual" ]; then
    rm -r "$work"
    fail "$name.tar.gz has SHA-256 $actual, but the release says $expected."
  fi

  tar -xzf "$work/$name.tar.gz" -C "$work"
  rm -rf "$target"
  mv "$work/$name" "$target"
  rm -r "$work"
  echo "tales: installed Tales $version in $target" >&2
}

case "${1:-}" in
  --install-release)
    version=${2:-latest}
    if [ "$version" = latest ]; then
      version=$(latest)
      [ -n "$version" ] || fail "found no tales-v* release at https://github.com/$repository/releases."
    fi

    install_release "$version"
    printf '%s\n' "$version" > "$cache/default"
    echo "Tales $version is the default; a workspace's tales.json pin takes precedence inside it."
    exit 0
    ;;
  --installed)
    default=$(cat "$cache/default" 2>/dev/null || true)
    for directory in "$cache"/pairs/*/; do
      [ -x "$directory/tales" ] || continue
      version=$(basename "$directory")
      if [ "$version" = "$default" ]; then echo "$version (default)"; else echo "$version"; fi
    done
    exit 0
    ;;
esac

if [ -n "${TALES_VERSION:-}" ]; then
  install_release "$TALES_VERSION"
  exec "$cache/pairs/$TALES_VERSION/tales" "$@"
fi

version=$(cat "$cache/default" 2>/dev/null || true)
[ -n "$version" ] || fail "no Tales release is installed; run \`tales --install-release\`."
install_release "$version"

# The release finds the workspace the command acts on, as the command reads
# its arguments. When that workspace pins another release, it writes that
# version to the hand-off file and stops, and the pinned release runs the
# command instead.
handoff=$(mktemp "${TMPDIR:-/tmp}/tales-handoff.XXXXXX")
status=0
TALES_HANDOFF=$handoff "$cache/pairs/$version/tales" "$@" || status=$?
pinned=$(tr -d ' \r\n' < "$handoff")
rm -f "$handoff"
if [ -n "$pinned" ]; then
  install_release "$pinned"
  exec "$cache/pairs/$pinned/tales" "$@"
fi

exit "$status"
