# Clean-machine Windows build-prerequisite script for Isuru's VC (https://isuruhub.us).
# Isuru's VC downloads, verifies, and runs its own PRIVATE copies of FFmpeg, FFprobe,
# yt-dlp, Deno, mpv, Python, ffsubsync, uosc, and thumbfast inside %APPDATA%\IsuruVC\tools\.
# End users running published artifacts do NOT need to run this script or install system media tools!
$ErrorActionPreference = 'Stop'

function Test-CommandExists($name) {
    return $null -ne (Get-Command $name -ErrorAction SilentlyContinue)
}

Write-Host '=== Inspecting Windows .NET 10 SDK (only required for building from source) ===' -ForegroundColor Cyan

$hasDotnet10 = $false
if (Test-CommandExists 'dotnet') {
    $sdks = & dotnet --list-sdks 2>$null
    if ($sdks -match '^10\.') { $hasDotnet10 = $true }
}

if ($hasDotnet10) {
    Write-Host 'OK: .NET 10 SDK is already installed (ready to build from source).' -ForegroundColor Green
} else {
    if (-not (Test-CommandExists 'winget')) {
        throw 'Install .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 to build from source.'
    }
    Write-Host 'Installing .NET 10 SDK via WinGet...' -ForegroundColor Cyan
    winget install --exact --id Microsoft.DotNet.SDK.10 --source winget --accept-package-agreements --accept-source-agreements
}

Write-Host ''
Write-Host '=== Clean-Machine Private Media Setup ===' -ForegroundColor Cyan
Write-Host 'No system FFmpeg, yt-dlp, Deno, mpv, or Python installation is required.'
Write-Host 'Launch Isuru''s VC (Windows UAC elevation supported via app.manifest), then:'
Write-Host '  1. Open 05 Tools & Plugins -> FFmpeg Compatibility -> Install Compatible FFmpeg'
Write-Host '  2. Click "Update All Tools" in the top-right header to install private yt-dlp, Deno, mpv, and plugins.'


