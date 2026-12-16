# Build notify-bot as a native AOT Windows binary, falling back to a
# self-contained single file when the MSVC build tools are missing.
# Usage: .\install.ps1 [-Runtime win-x64]
param(
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$caller = (Get-Location).Path

# Resolve caller-relative locations before changing directory, so a relative
# NOTIFY_BOT_OUT or DOTNET means the directory the caller ran from.
$out = if ($env:NOTIFY_BOT_OUT) { $env:NOTIFY_BOT_OUT } else { Join-Path $env:LOCALAPPDATA "notify-bot" }
if (-not [System.IO.Path]::IsPathRooted($out)) { $out = Join-Path $caller $out }

$dotnet = if ($env:DOTNET) { $env:DOTNET } else { "dotnet" }
if (($dotnet -match '[\\/]') -and (-not [System.IO.Path]::IsPathRooted($dotnet))) {
    $dotnet = Join-Path $caller $dotnet
}

New-Item -ItemType Directory -Force -Path $out | Out-Null

# Publish into a temporary directory on the same volume and move the binary
# into place only after a successful build, so a failed update leaves the
# working binary untouched.
$work = Join-Path $out (".notify-bot-install-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $work | Out-Null

try {
    Push-Location $here
    try {
        # Run from here so the repo's global.json selects the SDK, not the caller's.
        $mode = "native AOT"
        & $dotnet publish notify-bot.cs `
            -c Release `
            -r $Runtime `
            -p:PublishAot=true `
            -p:DebugType=None `
            -o (Join-Path $work "aot")

        if ($LASTEXITCODE -ne 0) {
            $mode = "self-contained single file"
            Write-Host "install.ps1: native AOT failed, falling back to $mode"
            & $dotnet publish notify-bot.cs `
                -c Release `
                -r $Runtime `
                --self-contained true `
                -p:PublishAot=false `
                -p:PublishSingleFile=true `
                -p:DebugType=None `
                -o (Join-Path $work "fallback")
            if ($LASTEXITCODE -ne 0) {
                throw "install.ps1: publish failed; the installed binary is unchanged"
            }
        }

        $built = Join-Path $work "aot\notify-bot.exe"
        if (-not (Test-Path $built)) { $built = Join-Path $work "fallback\notify-bot.exe" }
        if (-not (Test-Path $built)) {
            throw "install.ps1: publish produced no binary; the installed binary is unchanged"
        }

        $dest = Join-Path $out "notify-bot.exe"
        Move-Item -Force -Path $built -Destination $dest
        Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $out "notify-bot.pdb")

        Write-Host "installed $dest ($Runtime, $mode)"
    } finally {
        Pop-Location
    }
} finally {
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $work
}
