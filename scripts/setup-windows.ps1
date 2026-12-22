# Run in PowerShell from the project root. Installs tools through WinGet.
$ErrorActionPreference = 'Stop'
if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { throw 'Install App Installer (WinGet) from Microsoft Store first.' }
$packages = @('Microsoft.DotNet.SDK.10','Gyan.FFmpeg','yt-dlp.yt-dlp','DenoLand.Deno','shinchiro.mpv')
foreach ($package in $packages) {
    Write-Host "Installing/checking $package" -ForegroundColor Cyan
    winget install --exact --id $package --source winget --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0) { Write-Warning "WinGet returned $LASTEXITCODE for $package. Verify it is installed or retry manually." }
}
Write-Host 'Close and reopen PowerShell (refresh PATH). Run scripts/check-tools.ps1, then dotnet restore and dotnet build.'
Write-Host 'If mpv is not on PATH, add its installation directory or put the complete portable mpv distribution in tools/.'
Write-Host 'Optional mpv plugins (uosc, thumbfast) can be installed inside the app under 05 Tools & Plugins without admin rights.'
Write-Host 'Optional audio subtitle sync (ffsubsync): pipx install ffsubsync'
