# Install the `tales` command on Windows x64, which runs prebuilt Tales
# releases: no .NET SDK, Node.js, rusty or Tales checkout needed.
#
#   irm https://raw.githubusercontent.com/FuzzySlipper/rusty-tales/main/scripts/install-tales.ps1 | iex
#   & ([scriptblock]::Create((irm .../install-tales.ps1))) -Version 0.1.0
#
# The Windows counterpart of install-tales.sh. Puts scripts/release/tales.ps1
# and a tales.cmd that runs it in ~\.local\bin (or -BinDir), which it adds to
# the user PATH, and installs the newest Tales release (or -Version) into the
# Tales cache as the default.
param(
    [string]$Version = "latest",
    [string]$BinDir = (Join-Path $HOME ".local\bin")
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

if ($env:PROCESSOR_ARCHITECTURE -ne "AMD64") {
    throw "install-tales: Tales releases target Windows x64; this machine is $env:PROCESSOR_ARCHITECTURE."
}
if (-not (Get-Command tar -ErrorAction SilentlyContinue)) {
    throw "install-tales: tar is required (Windows 10 1803 and later include it)."
}

$launcher = if ($env:TALES_LAUNCHER_URL) { $env:TALES_LAUNCHER_URL } else { "https://raw.githubusercontent.com/FuzzySlipper/rusty-tales/main/scripts/release/tales.ps1" }
New-Item -ItemType Directory -Force $BinDir | Out-Null
Invoke-WebRequest $launcher -OutFile (Join-Path $BinDir "tales.ps1")
Set-Content -Path (Join-Path $BinDir "tales.cmd") -Value "@powershell -NoProfile -ExecutionPolicy Bypass -File `"%~dp0tales.ps1`" %*`r`n@exit /b %ERRORLEVEL%" -NoNewline

$userPath = [Environment]::GetEnvironmentVariable("Path", "User")
if (-not (($userPath -split ";") -contains $BinDir)) {
    [Environment]::SetEnvironmentVariable("Path", "$BinDir;$userPath", "User")
    $env:Path = "$BinDir;$env:Path"
    Write-Output "Added $BinDir to your user PATH; open a new terminal to use ``tales`` there."
}

& (Join-Path $BinDir "tales.cmd") --install-release $Version
exit $LASTEXITCODE
