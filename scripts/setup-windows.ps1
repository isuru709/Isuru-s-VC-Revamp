# Windows .NET 10 SDK prerequisites for source builds. Published builds do not need the SDK.
$ErrorActionPreference = 'Stop'
function Test-CommandExists($name) {
    return $null -ne (Get-Command $name -ErrorAction SilentlyContinue)
}
$hasDotnet10 = $false
if (Test-CommandExists 'dotnet') {
    $sdks = & dotnet --list-sdks 2>$null
    if ($sdks -match '^10\.') { $hasDotnet10 = $true }
}
if (-not $hasDotnet10) {
    if (-not (Test-CommandExists 'winget')) {
        throw 'Install .NET 10 SDK from https://dotnet.microsoft.com/download/dotnet/10.0 and reopen PowerShell.'
    }
    winget install --exact --id Microsoft.DotNet.SDK.10 --source winget --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0) { throw "WinGet failed ($LASTEXITCODE). Install the SDK manually or resolve the reported error." }
    Write-Host 'Open a new PowerShell window before building to refresh PATH.'
} else {
    Write-Host 'OK: .NET 10 SDK is installed.' -ForegroundColor Green
}
Write-Host 'Follow README.md for restore, build, run and publish commands.'
Write-Host 'First launch: 05 Tools & Plugins -> Dependencies -> Hybrid Automatic -> Check Status.'
Write-Host 'FFmpeg Compatibility -> Detect Best Build / Auto-Search & Test Best / Install Compatible FFmpeg.'
Write-Host 'Dependencies -> Install All Required Tools or Update All Tools (excludes FFmpeg/FFprobe).'
Write-Host 'mpv Plugins -> install and enable uosc for key-free subtitle search.'
Write-Host 'System media tools are optional; verified system tools may be used in Hybrid Automatic.'
