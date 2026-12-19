# tales: runs the prebuilt Tales release a workspace pins (Windows).
#
# install-tales.ps1 puts this script and tales.cmd, which runs it, in
# ~\.local\bin. The Windows counterpart of tales.sh: each run picks a Tales
# version from $env:TALES_VERSION, else "tales": { "version" } in the tales.json
# of the workspace the command names (the first argument that is an existing
# directory inside one, else an existing file inside one, else the current
# directory's), else the version
# `tales --install-release` installed last, and runs that release's own tales
# from the Tales cache (%LOCALAPPDATA%\rusty-tales\pairs\<version>), fetching
# it from the rusty-tales GitHub Releases the first time.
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

# The nearest tales.json at or above a directory, or "".
function Get-WorkspaceOf([string]$directory) {
    while ($directory) {
        $manifest = Join-Path $directory "tales.json"
        if (Test-Path $manifest -PathType Leaf) { return $manifest }
        $directory = Split-Path $directory -Parent
    }
    return ""
}

# The tales.json whose pin picks the release, as the CLI's ReleasePin decides
# it: the first argument naming an existing directory inside a workspace, else
# the first naming an existing file inside one, else the current directory's.
function Get-Manifest([object[]]$arguments) {
    $here = (Get-Location).Path
    foreach ($kind in @("Container", "Leaf")) {
        foreach ($argument in $arguments) {
            $text = [string]$argument
            if (-not $text -or $text.StartsWith("-")) { continue }
            try { $full = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($here, $text)) } catch { continue }
            if (-not (Test-Path -LiteralPath $full -PathType $kind)) { continue }
            $directory = if ($kind -eq "Container") { $full } else { Split-Path $full -Parent }
            $manifest = Get-WorkspaceOf $directory
            if ($manifest) { return $manifest }
        }
    }
    return Get-WorkspaceOf $here
}

function Get-Pinned([object[]]$arguments) {
    $manifest = Get-Manifest $arguments
    if (-not $manifest) { return "" }
    $parsed = Get-Content $manifest -Raw | ConvertFrom-Json
    if ($parsed.tales -and $parsed.tales.version) { return [string]$parsed.tales.version }
    return ""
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

$version = if ($env:TALES_VERSION) { $env:TALES_VERSION } else { Get-Pinned $args }
if (-not $version -and (Test-Path $defaultFile)) { $version = (Get-Content $defaultFile -Raw).Trim() }
if (-not $version) { Fail "no Tales release is installed; run ``tales --install-release``." }
Install-Release $version
& (Join-Path $cache "pairs\$version\tools\RustyTales.Cli\tales.exe") @args
exit $LASTEXITCODE
