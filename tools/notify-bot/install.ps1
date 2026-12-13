# Build notify-bot as a self-contained Windows binary in a stable location.
# Usage: .\install.ps1 [-Runtime win-x64]
param(
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$out = Join-Path $env:LOCALAPPDATA "notify-bot"
New-Item -ItemType Directory -Force -Path $out | Out-Null

dotnet publish (Join-Path $here "notify-bot.cs") `
    -c Release `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -o $out

Write-Host "installed $out\notify-bot.exe ($Runtime)"
