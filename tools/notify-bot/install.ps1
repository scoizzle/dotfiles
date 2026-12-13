# Build notify-bot as a native AOT Windows binary, falling back to a
# self-contained single file when the MSVC build tools are missing.
# Usage: .\install.ps1 [-Runtime win-x64]
param(
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
# Run from here so another directory's global.json cannot select the SDK.
Set-Location $here

$out = Join-Path $env:LOCALAPPDATA "notify-bot"
New-Item -ItemType Directory -Force -Path $out | Out-Null

$mode = "native AOT"
dotnet publish notify-bot.cs `
    -c Release `
    -r $Runtime `
    -p:PublishAot=true `
    -p:DebugType=None `
    -o $out

if ($LASTEXITCODE -ne 0) {
    $mode = "self-contained single file"
    Write-Host "install.ps1: native AOT failed, falling back to $mode"
    Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $out "notify-bot.exe")
    dotnet publish notify-bot.cs `
        -c Release `
        -r $Runtime `
        --self-contained true `
        -p:PublishAot=false `
        -p:PublishSingleFile=true `
        -p:DebugType=None `
        -o $out
    if ($LASTEXITCODE -ne 0) {
        throw "install.ps1: publish failed"
    }
}

Write-Host "installed $(Join-Path $out 'notify-bot.exe') ($Runtime, $mode)"
