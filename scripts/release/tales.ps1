# tales: runs the prebuilt Tales release a workspace pins (Windows).
#
# install-tales.ps1 puts this script and tales.cmd, which runs it, in
# ~\.local\bin. The Windows counterpart of tales.sh: it runs the release
# $env:TALES_VERSION names, else the one `tales --install-release` installed
# last, from the Tales cache (%LOCALAPPDATA%\rusty-tales\pairs\<version>),
# fetching it from the rusty-tales GitHub Releases the first time. When the
# workspace the command acts on pins another release, that release's CLI
# names it in the file $env:TALES_HANDOFF names, and this script runs the
# pinned release instead.
#
#   tales --install-release [<version>|latest]   install a release and make it the default
#   tales --installed                            list the installed releases

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$repository = if ($env:TALES_REPOSITORY) { $env:TALES_REPOSITORY } else { "FuzzySlipper/rusty-tales" }
$releases = if ($env:TALES_RELEASES) { $env:TALES_RELEASES.TrimEnd("/") } else { "https://github.com/$repository/releases/download" }
$cache = if ($env:TALES_CACHE) { $env:TALES_CACHE } else { Join-Path $env:LOCALAPPDATA "rusty-tales" }
$rid = "win-x64"

function Fail([string]$message) {
    [Console]::Error.WriteLine("tales: $message")
    exit 1
}

function Get-Latest {
    $listed = Invoke-RestMethod "https://api.github.com/repos/$repository/releases?per_page=50"
    $tag = $listed | Where-Object { $_.tag_name -like "tales-v*" } | Select-Object -First 1
    if ($tag) { return $tag.tag_name.Substring("tales-v".Length) }
    return ""
}

function Install-Release([string]$version) {
    $target = Join-Path $cache "pairs\$version"
    if (Test-Path (Join-Path $target "tales.cmd")) { return }

    $name = "rusty-tales-$version-$rid"
    $url = "$releases/tales-v$version/$name.tar.gz"
    New-Item -ItemType Directory -Force (Join-Path $cache "pairs") | Out-Null
    $work = Join-Path $cache "pairs\.download.$PID"
    New-Item -ItemType Directory -Force $work | Out-Null
    [Console]::Error.WriteLine("tales: fetching Tales $version ($rid) from $url")
    try {
        Invoke-WebRequest $url -OutFile (Join-Path $work "$name.tar.gz")
        Invoke-WebRequest "$url.sha256" -OutFile (Join-Path $work "$name.tar.gz.sha256")
    }
    catch {
        Remove-Item -Recurse -Force $work
        Fail "could not download Tales $version for ${rid}; is tales-v$version published at $releases ?"
    }

    $expected = ((Get-Content (Join-Path $work "$name.tar.gz.sha256") -Raw).Trim() -split "\s+")[0].ToLowerInvariant()
    $actual = (Get-FileHash -Algorithm SHA256 (Join-Path $work "$name.tar.gz")).Hash.ToLowerInvariant()
    if ($expected -ne $actual) {
        Remove-Item -Recurse -Force $work
        Fail "$name.tar.gz has SHA-256 $actual, but the release says $expected."
    }

    # Windows' own tar: a Git Bash GNU tar earlier on PATH reads C:\... as a remote host.
    $tar = Join-Path $env:SystemRoot "System32\tar.exe"
    if (-not (Test-Path $tar)) { $tar = "tar" }
    & $tar -xzf (Join-Path $work "$name.tar.gz") -C $work
    if ($LASTEXITCODE -ne 0) { Fail "could not unpack $name.tar.gz." }
    if (Test-Path $target) { Remove-Item -Recurse -Force $target }
    Move-Item (Join-Path $work $name) $target
    Remove-Item -Recurse -Force $work
    [Console]::Error.WriteLine("tales: installed Tales $version in $target")
}

$defaultFile = Join-Path $cache "default"
if ($args.Count -ge 1 -and $args[0] -eq "--install-release") {
    $version = if ($args.Count -ge 2) { [string]$args[1] } else { "latest" }
    if ($version -eq "latest") {
        $version = Get-Latest
        if (-not $version) { Fail "found no tales-v* release at https://github.com/$repository/releases." }
    }
    Install-Release $version
    Set-Content -Path $defaultFile -Value $version
    Write-Output "Tales $version is the default; a workspace's tales.json pin takes precedence inside it."
    exit 0
}

if ($args.Count -ge 1 -and $args[0] -eq "--installed") {
    $default = if (Test-Path $defaultFile) { (Get-Content $defaultFile -Raw).Trim() } else { "" }
    Get-ChildItem (Join-Path $cache "pairs") -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName "tales.cmd") } |
        ForEach-Object { if ($_.Name -eq $default) { "$($_.Name) (default)" } else { $_.Name } }
    exit 0
}

function Get-Cli([string]$version) { return Join-Path $cache "pairs\$version\tools\RustyTales.Cli\tales.exe" }

if ($env:TALES_VERSION) {
    Install-Release $env:TALES_VERSION
    & (Get-Cli $env:TALES_VERSION) @args
    exit $LASTEXITCODE
}

$version = if (Test-Path $defaultFile) { (Get-Content $defaultFile -Raw).Trim() } else { "" }
if (-not $version) { Fail "no Tales release is installed; run ``tales --install-release``." }
Install-Release $version

# The release finds the workspace the command acts on, as the command reads
# its arguments. When that workspace pins another release, it writes that
# version to the hand-off file and stops, and the pinned release runs the
# command instead.
$handoff = [System.IO.Path]::GetTempFileName()
$env:TALES_HANDOFF = $handoff
& (Get-Cli $version) @args
$code = $LASTEXITCODE
Remove-Item Env:TALES_HANDOFF
$pinned = (Get-Content $handoff -Raw)
Remove-Item -Force $handoff
if ($pinned) { $pinned = $pinned.Trim() }
if ($pinned) {
    Install-Release $pinned
    & (Get-Cli $pinned) @args
    exit $LASTEXITCODE
}
exit $code
