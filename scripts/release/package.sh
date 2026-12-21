#!/usr/bin/env bash
# Stages one prebuilt Tales release for this machine's platform:
#
#   scripts/release/package.sh <out-dir>
#
# writes <out-dir>/rusty-tales-<version>-<rid>/, which runs where no .NET SDK,
# Node.js, rusty or Tales checkout is installed:
#
#   rusty-tales[.exe]       the desktop player (`rusty build --release`)
#   tales / tales.cmd       the tales CLI (tools/RustyTales.Cli/, on dotnet/)
#   typescript/             TypeScript's native compiler, which `tales module validate` runs
#   bin/rusty               the pinned pair's rusty, which `tales module pack` packs with
#   web/                    the browser page (`rusty build --web`, no live debug), which
#                           `tales workspace export --web` copies beside a workspace's modules
#   product.rpak, bin/, dotnet/, share/ ...   as `rusty build --release` writes them
#
# Run it from a Tales checkout with the pinned pair installed (`rusty install`)
# and .NET's wasm-tools workload (`dotnet workload install wasm-tools`) for the page.
# The release workflow (.github/workflows/release.yml) archives the directory.
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: scripts/release/package.sh <out-dir>" >&2
  exit 2
fi

root=$(cd "$(dirname "$0")/../.." && pwd)
out=$(mkdir -p "$1" && cd "$1" && pwd)
props="$root/Directory.Build.props"
version=$(sed -n 's|.*<TalesVersion>\([^<]*\)</TalesVersion>.*|\1|p' "$props")
pair=$(sed -n 's|.*<RustyEnginePackageVersion>\([^<]*\)</RustyEnginePackageVersion>.*|\1|p' "$props")
typescript=$(sed -n 's|.*TypeScriptVersion = "\([^"]*\)".*|\1|p' "$root/src/RustyTales.Sdk/Scripts/ScriptDeclarations.cs")

case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) rid=linux-x64; npm_platform=linux-x64; exe="" ;;
  MINGW*-x86_64 | MSYS*-x86_64 | CYGWIN*-x86_64) rid=win-x64; npm_platform=win32-x64; exe=".exe" ;;
  Darwin-arm64) rid=osx-arm64; npm_platform=darwin-arm64; exe="" ;;
  *) echo "package.sh: no Tales release for $(uname -s) $(uname -m)" >&2; exit 1 ;;
esac

# The npm registry's integrity of each platform's native compiler package.
# Moving TypeScriptVersion means updating these from `npm view
# @typescript/typescript-<platform>@<version> dist.integrity`.
case "$typescript/$npm_platform" in
  7.0.2/linux-x64) expected="sha512-EYdf2cNg7rgCWJnxCdJ+F3V39O8ihb37eHAu1LK8oAFizgTQbPOK7zHHXbPt8rX24COqODXeI3sIf0fCXG7H/A==" ;;
  7.0.2/win32-x64) expected="sha512-0BQ3HkAHHlKLSp1qRvf3SUhGpGsDuhB/jgFw75guyqbxJqEaS0Cw/VFO8i2nHglJUzQCRtMMR/IBAKE3ETMC4g==" ;;
  7.0.2/darwin-arm64) expected="sha512-gowzar9MwS/aRWp6f3a4KUqzRjAZjOsmGNCM6LcTgXum+dBfgsBVMN+AgvOCCbguXyick6LJhpBszxMebJ8syA==" ;;
  *) echo "package.sh: no recorded integrity for TypeScript $typescript on $npm_platform; add it to this script." >&2; exit 1 ;;
esac

release="$out/rusty-tales-$version-$rid"
echo "Staging Tales $version ($rid, Engine pair $pair, TypeScript $typescript) in $release"

# The player, its runtime and .NET, and the tales CLI as a product tool. A
# player draws in its own window (the pair's desktop pack); `rusty dev` keeps
# the SDK's default, streaming to a browser page, for playtests. macOS ships a
# Chromium-only desktop pack (rusty-engine #11950); Linux and Windows keep the
# SDK default (servo).
if [[ "$rid" == osx-arm64 ]]; then
  RustyEngineProductRenderOutput=window RustyEngineProductWindowUi=chromium \
    rusty build --project "$root/src/RustyTales.Game/RustyTales.Game.csproj" --release "$release" --compress
else
  RustyEngineProductRenderOutput=window \
    rusty build --project "$root/src/RustyTales.Game/RustyTales.Game.csproj" --release "$release" --compress
fi

# The browser page, for `tales workspace export --web`: built without
# --live-debug, so it runs no debug commands and plays only the modules its
# site lists.
rm -rf "$release/web"
rusty build --project "$root/src/RustyTales.Game/RustyTales.Game.csproj" --web "$release/web"

# The pinned pair's own rusty: `tales module pack` runs its pack-content.
cache=${RUSTY_ENGINE_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/rusty-engine}
cp "$cache/pairs/$pair/runtime-pack/bin/rusty$exe" "$release/bin/rusty$exe"

# TypeScript's native compiler, checked against the registry's integrity.
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
tarball="typescript-$npm_platform-$typescript.tgz"
curl -fsSL "https://registry.npmjs.org/@typescript/typescript-$npm_platform/-/$tarball" -o "$work/$tarball"
actual="sha512-$(openssl dgst -sha512 -binary "$work/$tarball" | openssl base64 -A)"
if [[ "$actual" != "$expected" ]]; then
  echo "package.sh: $tarball has integrity $actual, expected $expected" >&2
  exit 1
fi
tar -xzf "$work/$tarball" -C "$work"
rm -rf "$release/typescript"
mkdir -p "$release/typescript" "$release/share/third-party/typescript"
cp -R "$work/package/lib/." "$release/typescript/"
cp "$work/package/LICENSE" "$release/share/third-party/typescript/LICENSE"
[[ -f "$work/package/NOTICE.txt" ]] && cp "$work/package/NOTICE.txt" "$release/share/third-party/typescript/NOTICE.txt"

# `tales` at the top of the release.
if [[ -n "$exe" ]]; then
  printf '@"%%~dp0tools\\RustyTales.Cli\\tales.exe" %%*\r\n' > "$release/tales.cmd"
else
  cat > "$release/tales" <<'SH'
#!/bin/sh
# The tales CLI of this Tales release.
exec "$(dirname "$0")/tools/RustyTales.Cli/tales" "$@"
SH
  chmod +x "$release/tales"
fi

printf '%s\n' "$version" > "$release/TALES_VERSION"
echo "Staged $release"
