# Isuru's VC — Media Studio (Revamp)
A cross-platform C# / .NET 10 LTS / Avalonia `11.3.24` / CommunityToolkit.Mvvm `8.4.2` desktop media studio evolved from the original VB.NET/WPF `Isuru-s-VC` application. Independent sibling project; does not modify the original `Isuru-s-VC` repository.

## Quick start (Clean-Machine Private Dependencies)
Isuru's VC downloads, verifies, and executes its own **private application-managed copies** of `FFmpeg`, `FFprobe`, `yt-dlp`, `Deno`, `mpv`, private `Python`, `ffsubsync`, `uosc`, and `thumbfast` inside your user app-data folder (`IsuruVC/tools/`). It **never** silently falls back to system `PATH`, `/usr/bin`, `~/.local/bin`, `~/.deno/bin`, `Program Files`, `WinGet`, `pipx`, `Snap`, or `Flatpak`.

End users running published self-contained artifacts do **not** need to manually install FFmpeg, yt-dlp, Deno, mpv, or Python:
1. Launch **Isuru's VC**.
2. Open **`05 Tools & Plugins` → `FFmpeg Compatibility`** and click **`Install Compatible FFmpeg`** (or import a local paired FFmpeg+FFprobe folder into the private store).
3. Click **`Update All Tools`** in the top-right header to install/update private `yt-dlp`, `Deno`, `mpv`, optional `Python`/`ffsubsync`, and `mpv` plugins (**FFmpeg and FFprobe are strictly excluded from Update All** and remain exclusively under the Smart FFmpeg Compatibility Manager).

Building from source requires **.NET 10 SDK**:
Windows PowerShell (from `Isuru-s-VC-Revamp` root):
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1
dotnet restore Isuru.VC.slnx
dotnet build Isuru.VC.slnx -c Release --no-restore
dotnet run --project src/Isuru.VC.Desktop -c Release
```

Ubuntu/Debian terminal (from `Isuru-s-VC-Revamp` root):
```bash
bash scripts/setup-linux.sh
dotnet restore Isuru.VC.slnx
dotnet build Isuru.VC.slnx -c Release --no-restore
dotnet run --project src/Isuru.VC.Desktop -c Release
```
On Windows, `app.manifest` configures standard UAC elevation (`requireAdministrator`, never bypassing UAC). On Linux, always launch the Avalonia GUI in your normal user desktop session (never via `sudo`); GPU render-node permission diagnostics appear under `05 Tools & Plugins → GPU Diagnostics`.

## Testing
```bash
dotnet run --project tests/Isuru.VC.Checks -c Release
dotnet run --project tests/Isuru.VC.Checks -c Release -- --media
```
The `--media` suite generates its own fixtures and runs real FFmpeg conversions (CPU encoders, all containers, MP3 extraction, UTF-16 SRT burn-in, odd dimensions, rotated portrait video, real GPU hardware probe + verified Linux VAAPI encoding), real instant MKV multi-track (English + Sinhala + chapters) and MP4 (`mov_text`) subtitle muxing, subtitle sync & ZIP extraction security tests, live pause/resume and cancellation, local HTTP `yt-dlp` video/MP3/cookie downloads, and live headless `mpv` JSON IPC (`sub-add` without restart, `sub-delay`, stale-media guard).

## Publish
```bash
dotnet publish src/Isuru.VC.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64
dotnet publish src/Isuru.VC.Desktop -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
```
These are self-contained folder deployments (no .NET runtime required) and are excluded from Git via `.gitignore` (CI publishes release artifacts rather than committing binaries). External media tools (`ffmpeg`, `ffprobe`, `yt-dlp`, `mpv`, `deno`) remain separate or can be placed in a local `tools/` subfolder.

## Key Features (6-Tab Workspace)
- **01 Convert**: Multi-file queue with drag/drop, reordering, per-file live status, **verified-only hardware & CPU encoders** (real FFmpeg 8-bit/10-bit GPU probing for NVENC, AMF, QSV, and Linux VAAPI per `/dev/dri/renderD*` node—broken/unsupported GPU encoders are never shown in the dropdown), all 16 original encoders (48 profiles) + verified VAAPI, all 13 resolutions, 7 containers (`mp4`, `avi`, `mkv`, `mov`, `flv`, `mp3`, `webm`), live format/encoder compatibility check, aspect-ratio padding, opt-in 10-bit, UTF-8/UTF-16 `.srt` burn-in, collision-safe output naming, true pause/resume, safe cancellation, and one-click send to **Subtitles & Merge** or **Player**.
- **02 Download**: Authorized URL video+audio (Best/1080p/720p/480p, MKV merge) or 192 kbps MP3, optional subtitle sidecar download (`--write-subs --write-auto-subs --sub-langs`), playlists, concurrent fragments (1–16), speed/ETA/playlist progress, pause (keep partial) / resume / stop, optional local cookies (never persisted, masked in logs), and Play URL.
- **03 Player**: Modern `mpv` playback with private managed `mpv-config/` directory (never overwrites user's `~/.config/mpv` or `%APPDATA%\mpv`), optional `uosc` + `thumbfast` modern OSD/thumbnails (automatic fallback to built-in OSC if missing), safe `input.conf` (file-delete shortcuts disabled), and live JSON IPC control (load subtitles without restarting, adjust subtitle delay `±100ms`/`±500ms`, play/pause, fullscreen, subtitle track selector, hardware decoding toggle).
- **04 Subtitles & Merge**:
  - Automatic filename/metadata parsing (title, year, season, episode, release tags, Unicode/Sinhala-safe) and 64-bit OpenSubtitles moviehash computation.
  - Multi-provider search across **OpenSubtitles.com REST API v1**, **SubDL API v1**, and **Local/Offline folders**, with confidence ranking (hash, S/E, release group, language, HI/FPS) and secure API key storage (Windows DPAPI / Linux `0600` private file).
  - Safe subtitle download & ZIP extraction (zip-slip, zip-bomb, executable rejection, UTF-8/Sinhala/ASS preservation).
  - **Instant MKV Merge** (`-c copy`, multi-language tracks, Default/Forced flags, preserves chapters/audio/attachments), **Instant MP4 Merge** (`-c copy -c:s mov_text`), **Hard Burn-in** (font, size, outline, position), and **Subtitle Sync** (ms offset, FPS conversion, two-point stretch, optional `ffsubsync` audio alignment).
- **05 Tools & Plugins**: **FFmpeg Compatibility & Smart Updates** dashboard (unified paired FFmpeg + FFprobe resolution, official BtbN/Gyan/distro candidate ranking, staged synthetic-media validation, atomic activation/rollback, 6 update modes), dependency health & update manager (`yt-dlp`, `ffmpeg`, `ffprobe`, `mpv`, `deno`, `ffsubsync`), staged `uosc` & `thumbfast` installer with streaming byte limits, SHA-256 checks, backup/rollback, and full **Hardware & Encoder Diagnostics** table (multi-GPU device binding, 8/10/12-bit verification, exact failure classification & corrective actions).
- **06 Help**: Built-in encoder/profile/subtitle/mpv/shortcut guide, `Website` ([https://isuruhub.us](https://isuruhub.us)), `Open README.md`, and high-contrast Dark & Light themes.

## Audit, Compatibility & Validation Documentation
- [docs/FFMPEG-COMPATIBILITY.md](docs/FFMPEG-COMPATIBILITY.md) — Smart FFmpeg selection algorithm, trusted sources, staged testing & atomic rollback
- [docs/GPU-TROUBLESHOOTING.md](docs/GPU-TROUBLESHOOTING.md) — Real multi-GPU probing, 8/10/12-bit filtering & failure troubleshooting
- [docs/DEPENDENCY-UPDATES.md](docs/DEPENDENCY-UPDATES.md) — Safe Linux/Windows setup, updates, plugins & credential storage
- [docs/PARITY-AUDIT.md](docs/PARITY-AUDIT.md) — Complete legacy feature parity & 48 encoder-profile audit
- [docs/TEST-RESULTS.md](docs/TEST-RESULTS.md) & [docs/VALIDATION.md](docs/VALIDATION.md) — Executed Linux X11 test results & Windows/hardware manual checklist
- [docs/MIGRATION.md](docs/MIGRATION.md) — Migration history & design notes

