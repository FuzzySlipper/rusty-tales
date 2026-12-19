#!/bin/sh
# tales: runs the prebuilt Tales release a workspace pins.
#
# install-tales.sh puts this script on PATH as `tales`. Each run picks a Tales
# version:
#
#   1. $TALES_VERSION, when set;
#   2. "tales": { "version" } in the tales.json of the workspace the command
#      names: the first argument that is an existing directory inside one
#      (`tales workspace build ../game`, `tales play --campaign
#      ../game/modules/camp`), else an existing file inside one, else the
#      current directory's (what `tales workspace new` writes);
#   3. the version `tales --install-release` installed last.
#
# and runs that release's own `tales` from the Tales cache
# (${XDG_CACHE_HOME:-~/.cache}/rusty-tales/pairs/<version>), fetching it from
# the rusty-tales GitHub Releases the first time. After that it runs offline.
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

# The nearest tales.json at or above directory $1.
workspace_of() {
  directory=$1
  while :; do
    if [ -f "$directory/tales.json" ]; then
      printf '%s\n' "$directory/tales.json"
      return 0
    fi

    [ "$directory" = "/" ] && return 1
    directory=$(dirname "$directory")
  done
}

# The tales.json whose pin picks the release, as the CLI's ReleasePin decides
# it: the first argument naming an existing directory inside a workspace, else
# the first naming an existing file inside one, else the current directory's.
# Argument order and option names don't matter: `module pack --output x.rpak
# ../game/modules/camp` and `play --campaign ../game/modules/camp` both use
# ../game's pin.
manifest() {
  for kind in directory file; do
    for arg in "$@"; do
      case "$arg" in
        -* | "") continue ;;
        /*) full=$arg ;;
        *) full="$(pwd)/$arg" ;;
      esac

      if [ "$kind" = directory ] && [ -d "$full" ]; then
        directory=$(cd "$full" 2> /dev/null && pwd) || continue
      elif [ "$kind" = file ] && [ -f "$full" ]; then
        directory=$(cd "$(dirname "$full")" 2> /dev/null && pwd) || continue
      else
        continue
      fi

      if workspace_of "$directory"; then
        return 0
      fi
    done
  done

  workspace_of "$(pwd)"
}

pinned() {
  file=$(manifest "$@") || return 0
  tr -d '\n\r' < "$file" \
    | sed -n 's/.*"tales"[[:space:]]*:[[:space:]]*{[^}]*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p'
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

version=${TALES_VERSION:-$(pinned "$@")}
if [ -z "$version" ]; then
  version=$(cat "$cache/default" 2>/dev/null || true)
fi

[ -n "$version" ] || fail "no Tales release is installed; run \`tales --install-release\`."
install_release "$version"
exec "$cache/pairs/$version/tales" "$@"
