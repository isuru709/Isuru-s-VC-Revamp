$ErrorActionPreference = 'Continue'
$missing = @()
foreach ($name in @('dotnet','ffmpeg','ffprobe','yt-dlp','deno','mpv')) {
    $command = Get-Command $name -ErrorAction SilentlyContinue
    if (-not $command) { $local = Join-Path (Split-Path $PSScriptRoot -Parent) "tools\$name.exe"; if (Test-Path $local) { $command = Get-Command $local } }
    if ($command) { Write-Host "FOUND $name : $($command.Source)"; if ($name -in @('ffmpeg','ffprobe')) { & $command.Source -version | Select-Object -First 1 } else { & $command.Source --version | Select-Object -First 1 } } else { Write-Warning "MISSING $name"; $missing += $name }
}
if ($missing.Count) { exit 1 }
