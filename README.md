# Isuru's VC — Media Studio (Next)
A cross-platform migration of the VB.NET/WPF converter to C# / .NET 10 LTS / Avalonia `11.3.24` / CommunityToolkit.Mvvm `8.4.2`. Independent sibling project; does not modify the original `Isuru-s-VC` repository.

## Quick start
The app requires .NET 10 SDK (for building from source), FFmpeg + FFprobe, yt-dlp, Deno (modern YouTube support), and mpv. No binaries are bundled. The app resolves tools next to the executable, in a `tools/` folder, in standard user directories, or on `PATH`.

Windows PowerShell (from `Isurus-VC-Next` root):
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1
# Close and reopen terminal to refresh PATH, cd back to Isurus-VC-Next.
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\check-tools.ps1
dotnet restore Isuru.VC.slnx
dotnet build Isuru.VC.slnx -c Release --no-restore
dotnet run --project src/Isuru.VC.Desktop -c Release
```
If WinGet cannot find mpv, obtain a trusted build via https://mpv.io/installation/ and place the portable distribution under `tools/` or add its directory to `PATH`. WinGet updates: `winget upgrade -e --id yt-dlp.yt-dlp`.

Ubuntu/Debian terminal (from `Isurus-VC-Next` root):
```bash
bash scripts/setup-linux.sh
export PATH="$HOME/.dotnet:$HOME/.local/bin:$HOME/.deno/bin:$PATH"
bash scripts/check-tools.sh
dotnet restore Isuru.VC.slnx
dotnet build Isuru.VC.slnx -c Release --no-restore
dotnet run --project src/Isuru.VC.Desktop -c Release
```
Inspect `scripts/setup-linux.sh` before executing (uses `sudo apt-get` for system packages and user-local installers for .NET/Deno/pipx). For Linux VAAPI GPU encoding on Intel/AMD GPUs, ensure `intel-media-va-driver` or `mesa-va-drivers` is installed. Linux yt-dlp update: `pipx upgrade yt-dlp`. Avalonia 11 targets X11/XWayland on Linux.

## Testing
```bash
dotnet run --project tests/Isuru.VC.Checks -c Release
dotnet run --project tests/Isuru.VC.Checks -c Release -- --media
```
The `--media` suite generates its own fixtures and runs real FFmpeg conversions (CPU encoders, all containers, MP3 extraction, UTF-16 SRT burn-in, odd dimensions, rotated portrait video, verified Linux VAAPI hardware encoding when present), live pause/resume and cancellation, local HTTP `yt-dlp` video/MP3/cookie downloads, and headless `mpv` playback.

## Publish
```bash
dotnet publish src/Isuru.VC.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64
dotnet publish src/Isuru.VC.Desktop -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
```
These are self-contained folder deployments (no .NET runtime required); external media tools (`ffmpeg`, `ffprobe`, `yt-dlp`, `mpv`, `deno`) remain separate or can be placed in a local `tools/` subfolder.

## Key Features
- **Convert**: Multi-file queue with drag/drop, reordering, per-file live status, all 16 original encoders (48 profiles) + verified Linux VAAPI encoders, all 13 resolutions, 7 containers (`mp4`, `avi`, `mkv`, `mov`, `flv`, `mp3`, `webm`), live format/encoder compatibility check, aspect-ratio padding, opt-in 10-bit, UTF-8/UTF-16 `.srt` burn-in, collision-safe output naming, true pause/resume, and safe cancellation.
- **Download**: Authorized URL video+audio (Best/1080p/720p/480p, MKV merge) or 192 kbps MP3, playlists, concurrent fragments (1–16), speed/ETA/playlist progress, pause (keep partial) / resume / stop, optional local cookies (never persisted, masked in logs), and Play URL.
- **Player**: Local file or URL playback via `mpv` (`--sid=1`, optional fullscreen, shared web cookies).
- **Tools, Help & Themes**: Dependency health badges, encoder smoke test, `yt-dlp` updater, activity log, built-in Help guide, cookie-free JSON settings persistence, optional desktop notifications, and high-contrast Dark & Light themes.

## Audit & Validation Status
See [docs/PARITY-AUDIT.md](docs/PARITY-AUDIT.md), [docs/TEST-RESULTS.md](docs/TEST-RESULTS.md), [docs/MIGRATION.md](docs/MIGRATION.md), and [docs/VALIDATION.md](docs/VALIDATION.md) for the full parity audit, executed Linux X11 test results, and Windows/hardware manual test checklist.

