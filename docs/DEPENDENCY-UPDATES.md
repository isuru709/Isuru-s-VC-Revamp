# Dependency Setup, Updates & Rollback Guide

Website: [https://isuruhub.us](https://isuruhub.us)

## Shared Safety Guarantees
- **Dependency Operation Lock (`DependencyOperationLock`)**: FFmpeg, mpv, and plugin updates cannot run while a conversion, download, subtitle merge, or active `mpv` session is in progress, and concurrent update operations are blocked.
- **No System File Overwrites**: Application-managed updates live strictly inside your user app-data folder (`IsuruVC/tools/` and `IsuruVC/mpv-config/`). System binaries such as `/usr/bin/ffmpeg` and `/usr/bin/mpv` and personal user configs (`~/.config/mpv`, `%APPDATA%\mpv`) are never modified.
- **Offline Ready**: If all required tools (`ffmpeg`, `ffprobe`, `yt-dlp`, `mpv`, `deno`) are already installed, both the app and the setup scripts work offline without requiring network downloads.

## Linux (Ubuntu / Debian)
Inspect existing tools and install only missing dependencies (never blindly replaces a working FFmpeg pair; skips `sudo` if everything is installed):
```bash
bash scripts/setup-linux.sh
export PATH="$HOME/.dotnet:$HOME/.local/bin:$HOME/.deno/bin:$PATH"
bash scripts/check-tools.sh
```
Updating package-managed tools on Linux:
- **FFmpeg & FFprobe (APT)**: `sudo apt update && sudo apt upgrade ffmpeg` (or use **05 Tools & Plugins → FFmpeg Compatibility & Smart Updates** for isolated app-managed testing/builds).
- **mpv (APT)**: `sudo apt update && sudo apt upgrade mpv` (or Flatpak: `flatpak update io.mpv.Mpv`).
- **yt-dlp (pipx)**: `pipx upgrade yt-dlp`
- **Deno**: `deno upgrade`
- **Optional `ffsubsync`**: `pipx install ffsubsync`

## Windows (PowerShell)
Inspect existing tools and install only missing packages via WinGet (preserves an existing working FFmpeg pair and warns on FFmpeg/FFprobe directory mismatches):
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1
# Reopen PowerShell if PATH changed
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\check-tools.ps1
```
Updating WinGet tools on Windows:
- **FFmpeg**: Use **05 Tools & Plugins → FFmpeg Compatibility & Smart Updates** (recommended for verified GPU compatibility) or `winget upgrade -e --id Gyan.FFmpeg`.
- **yt-dlp**: `winget upgrade -e --id yt-dlp.yt-dlp`
- **Deno**: `deno upgrade` or `winget upgrade -e --id DenoLand.Deno`
- **mpv**: `winget upgrade -e --id shinchiro.mpv` (or portable builds from [https://mpv.io/installation/](https://mpv.io/installation/)).

## Managed `mpv` Plugins (`uosc` & `thumbfast`)
Managed inside **05 Tools & Plugins** with:
- HTTPS-only approved GitHub host verification across redirects.
- Streaming byte ceiling enforced before buffering archives in memory.
- Upstream SHA-256 digest verification when published by GitHub Releases.
- Archive safety checks blocking zip-slip traversal, symlinks, zip bombs, and disallowed script files.
- Atomic backup & rollback on failed updates, while preserving your Enabled/Disabled plugin preference across updates.

## Credential Storage (`SecretStore`)
Optional OpenSubtitles.com and SubDL API keys are stored outside `settings.json` and never logged:
- **Windows**: Encrypted via Windows DPAPI (`CryptProtectData`, current-user scope).
- **Linux**: Uses Freedesktop Secret Service (`secret-tool`) when available, falling back to an owner-only (`0600`) restricted file (explicitly labeled as a restricted plaintext fallback, never misrepresented as encrypted).
