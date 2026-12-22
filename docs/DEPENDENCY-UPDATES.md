# Dependency Setup, Updates & Rollback Guide

Website: [https://isuruhub.us](https://isuruhub.us)

## Shared Safety Guarantees
- **Dependency Operation Lock (`DependencyOperationLock`)**: FFmpeg, mpv, and plugin updates cannot run while a conversion, download, subtitle merge, or active `mpv` session is in progress, and concurrent update operations are blocked.
- **No System File Overwrites**: Application-managed updates live strictly inside your user app-data folder (`IsuruVC/tools/` and `IsuruVC/mpv-config/`). System binaries such as `/usr/bin/ffmpeg` and `/usr/bin/mpv` and personal user configs (`~/.config/mpv`, `%APPDATA%\mpv`) are never modified.
- **Offline Ready**: If all required tools (`ffmpeg`, `ffprobe`, `yt-dlp`, `mpv`, `deno`) are already installed, both the app and the setup scripts work offline without requiring network downloads.

## Strict Private Application-Managed Architecture (`ManagedToolRegistry`)
All media tools live strictly inside `IsuruVC/tools/`:
- `tools/ffmpeg/{installations,staging}` — Exclusively managed by **FFmpeg Compatibility & Smart Updates** (NEVER modified by `Update All Tools`).
- `tools/yt-dlp/{active,previous}` — Official standalone GitHub Releases (`SHA2-256SUMS` verified; no system Python/pipx).
- `tools/deno/{active,previous}` — Official GitHub Releases (explicitly wired to private `yt-dlp`).
- `tools/mpv/{active,previous}` — Official Windows portable builds (`mpv.io/installation/`) or imported private Linux portable bundle (never falls back to `/usr/bin/mpv`).
- `tools/python/{active,previous}` — Official standalone `python-build-standalone` runtime (no system Python/pip/pipx).
- `tools/ffsubsync/{environments,active-environment.json}` — Isolated private Python venv configured with private `FFMPEG_BINARY` / `FFPROBE_BINARY`.
- `mpv-config/` — Managed `uosc` & `thumbfast` plugins with streaming byte ceilings, SHA-256 verification, symlink rejection, disabled-state preservation, and atomic rollback.

System diagnostic utilities (`nvidia-smi`, `lspci`, `vainfo`, `tar`, `notify-send`, `xdg-open`, `pkexec`, `secret-tool`) are resolved separately through `SystemUtilityResolver`, which explicitly rejects all managed media application names. Child processes receive a controlled private-only `PATH` (`ManagedToolRegistry.ConfigureChildProcessEnvironment`) so system-installed media tools are never invoked accidentally.

## Administrator Startup & Permissions
- **Windows**: `src/Isuru.VC.Desktop/app.manifest` requests standard UAC elevation (`requireAdministrator`, never bypassing UAC). Private media tools remain isolated under the user's app-data directory with controlled per-process `PATH`s. Security note: always-elevated startup increases blast radius if untrusted files/plugins were executed, which is mitigated by HTTPS-only approved hosts, SHA-256 verification, zip-slip/symlink/executable rejection, and disabling `mpv` file-delete shortcuts.
- **Linux**: Never launch the Avalonia GUI under `sudo`. Run in your normal desktop user session so config and private tool files remain owned by your user. Use `05 Tools & Plugins → GPU Diagnostics` to check `/dev/dri/renderD*` permissions (`sudo usermod -aG render,video $USER`, never `chmod 777`).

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
