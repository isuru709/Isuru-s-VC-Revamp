# Idempotent Windows setup for Isuru's VC (https://isuruhub.us).
# Inspects existing working tools first, avoids blindly overwriting a working FFmpeg installation,
# detects FFmpeg/FFprobe pairing mismatches, and works offline when all required tools are present.
$ErrorActionPreference = 'Stop'

function Test-CommandExists($name) {
    return $null -ne (Get-Command $name -ErrorAction SilentlyContinue)
}

Write-Host '=== Inspecting existing media & build tools ===' -ForegroundColor Cyan

$missing = @()

# Check .NET 10 SDK
$hasDotnet10 = $false
if (Test-CommandExists 'dotnet') {
    $sdks = & dotnet --list-sdks 2>$null
    if ($sdks -match '^10\.') { $hasDotnet10 = $true }
}
if ($hasDotnet10) { Write-Host 'OK: .NET 10 SDK already installed.' -ForegroundColor Green }
else { $missing += 'Microsoft.DotNet.SDK.10' }

# Check paired FFmpeg + FFprobe (never blindly replace an already working pair)
$ffCmd = Get-Command 'ffmpeg' -ErrorAction SilentlyContinue
$fpCmd = Get-Command 'ffprobe' -ErrorAction SilentlyContinue
if ($ffCmd -and $fpCmd) {
    $ffDir = Split-Path -Parent $ffCmd.Source
    $fpDir = Split-Path -Parent $fpCmd.Source
    if ($ffDir -ne $fpDir) {
        Write-Warning "Mismatched FFmpeg ($ffDir) and FFprobe ($fpDir) directories detected! Use Tools & Plugins -> FFmpeg Compatibility to repair or reinstall a paired build."
    } else {
        Write-Host "OK: Existing paired FFmpeg + FFprobe found at $ffDir — preserving working installation." -ForegroundColor Green
    }
} else {
    $missing += 'Gyan.FFmpeg'
}

if (Test-CommandExists 'yt-dlp') { Write-Host 'OK: yt-dlp already installed.' -ForegroundColor Green }
else { $missing += 'yt-dlp.yt-dlp' }

if (Test-CommandExists 'deno') { Write-Host 'OK: Deno already installed.' -ForegroundColor Green }
else { $missing += 'DenoLand.Deno' }

if (Test-CommandExists 'mpv') { Write-Host 'OK: mpv already installed.' -ForegroundColor Green }
else { $missing += 'shinchiro.mpv' }

if ($missing.Count -eq 0) {
    Write-Host 'All core dependencies are already present (offline-ready, no installs needed).' -ForegroundColor Green
} else {
    if (-not (Test-CommandExists 'winget')) {
        throw "Missing tools ($($missing -join ', ')) and WinGet is not available. Install App Installer (WinGet) from Microsoft Store or place trusted builds in tools/."
    }
    foreach ($package in $missing) {
        Write-Host "Installing missing package: $package" -ForegroundColor Cyan
        winget install --exact --id $package --source winget --accept-package-agreements --accept-source-agreements
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "WinGet returned $LASTEXITCODE for $package. Verify it is installed or retry manually."
        }
    }
}

Write-Host ''
Write-Host 'Close and reopen PowerShell if PATH changed. Run scripts/check-tools.ps1, then dotnet restore and dotnet build.'
Write-Host 'Use 05 Tools & Plugins -> FFmpeg Compatibility & Smart Updates inside the app to test and select the best GPU-compatible FFmpeg build.'
Write-Host 'Optional mpv plugins (uosc, thumbfast) can be installed inside the app without admin rights.'
Write-Host 'Optional audio subtitle sync (ffsubsync): pipx install ffsubsync'

