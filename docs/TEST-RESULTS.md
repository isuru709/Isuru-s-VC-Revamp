# Validation & Test Results

## 1. Test Environment

- **Operating System**: Ubuntu 24.04.5 LTS (`x86_64`, Linux `7.0.0-44-generic`)
- **Display Server**: X11 (`DISPLAY=:0`, `XDG_SESSION_TYPE=x11`; native Wayland NOT TESTED)
- **.NET SDK**: `10.0.116` (`/usr/bin/dotnet`)
- **FFmpeg / FFprobe**: `6.1.1-3ubuntu5` (`/usr/bin/ffmpeg`, `/usr/bin/ffprobe`)
- **yt-dlp**: `2026.12.12` (`~/.local/bin/yt-dlp`)
- **Deno**: `2.9.9` (`~/.deno/bin/deno`)
- **mpv**: `0.37.0` (`/usr/bin/mpv`)
- **GPUs on Host**: Intel UHD Graphics 620 (`/dev/dri/renderD128`) and AMD Radeon 540X/550X (`/dev/dri/renderD129`)
- **Windows Host**: NOT AVAILABLE in this session (Windows runtime tests marked `NOT TESTED`)

## 2. Exact Commands Executed & Exit Codes

| # | Command | Exit Code | Result |
|---|---|---|---|
| 1 | `bash scripts/check-tools.sh` | `0` | PASS (all 6 tools found) |
| 2 | `bash -n scripts/setup-linux.sh && bash -n scripts/check-tools.sh` | `0` | PASS |
| 3 | `dotnet restore Isuru.VC.slnx` | `0` | PASS (Avalonia `11.3.24`, CommunityToolkit.Mvvm `8.4.2`) |
| 4 | `dotnet list Isuru.VC.slnx package --vulnerable --include-transitive` | `0` | PASS (**0 vulnerable packages** across all 3 projects) |
| 5 | `dotnet build Isuru.VC.slnx -c Release --no-restore` | `0` | PASS (**0 Warning(s), 0 Error(s)**) |
| 6 | `dotnet run --project tests/Isuru.VC.Checks -c Release --no-build` | `0` | PASS (all unit & regression checks passed) |
| 7 | `dotnet run --project tests/Isuru.VC.Checks -c Release --no-build -- --media` | `0` | PASS (all unit + real FFmpeg, VAAPI, pause/resume, cancel, local HTTP yt-dlp, and mpv checks passed) |
| 8 | X11 GUI launch & visual screenshot capture (`dark.png`, `light.png`, `light_warn.png`) | `0` | PASS (visually inspected all 3 screenshots; all buttons/labels high-contrast in both themes) |
| 9 | `dotnet publish src/Isuru.VC.Desktop -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64` | `0` | PASS |
| 10 | `dotnet publish src/Isuru.VC.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64` | `0` | PASS (cross-published only; Windows runtime NOT TESTED) |
| 11 | `XDG_CONFIG_HOME=... timeout -s TERM 5 ./artifacts/linux-x64/Isuru.VC.Desktop` (X11) | `0` | PASS (window `0x580000f` opened cleanly, zero stderr errors) |

## 3. Feature Test Matrix (Linux X11 vs Windows)

| Feature / Test Area | Linux (Ubuntu 24.04 X11) | Windows 10/11 | Notes |
|---|---|---|---|
| .NET 10 restore, build, vulnerability scan | **PASS** | NOT TESTED (CI covers build) | 0 warnings, 0 errors, 0 CVEs |
| 16 original encoders × 3 modes (48 presets) | **PASS** (unit) | NOT TESTED | Verified against FFmpeg help & upstream AMF/VVenC source |
| CPU encoders (`libxvid`, `libx264`, `libx265`, `libvpx-vp9`, `libsvtav1`, `libaom-av1`) | **PASS** | NOT TESTED | Real FFmpeg encode + FFprobe validation |
| `libvvenc` (VVC) | **NOT TESTED** (absent in Ubuntu 24.04 FFmpeg) | NOT TESTED | Preset verified against upstream `libvvenc.c` |
| NVIDIA NVENC (`h264/hevc/av1_nvenc`) | **NOT TESTED** (no NVIDIA GPU on host) | NOT TESTED | Options verified via `ffmpeg -h encoder=*_nvenc` |
| AMD AMF (`h264/hevc/av1_amf`) | **NOT TESTED** (AMF not built into Ubuntu FFmpeg) | NOT TESTED | Fixed `hevc_amf` `-qp_b` bug via upstream `amfenc_hevc.c` |
| Intel QSV (`h264/hevc/av1_qsv`) | **FAIL/UNAVAILABLE** (MFX session `-9`; no Intel MFX runtime) | NOT TESTED | App safely probes & reports failure without silent fallback |
| Linux VAAPI (`h264_vaapi`, `hevc_vaapi`) | **PASS** | N/A (Linux-only) | Verified `h264_vaapi` on Intel `renderD128` and `hevc_vaapi` on AMD `renderD129` |
| Linux VAAPI (`av1_vaapi`) | **NOT AVAILABLE** (host GPUs lack AV1 encode) | N/A | Correctly excluded by runtime hardware probe |
| All containers (`mp4`, `mkv`, `avi`, `mov`, `flv`, `webm`) + MP3 audio-only | **PASS** | NOT TESTED | All 6 video containers + MP3 verified via FFprobe |
| Scaling, aspect-ratio padding, odd dims (`321×241`→`320×240`), 90° rotation | **PASS** | NOT TESTED | Verified exact output dimensions with FFprobe |
| Video-only input (no audio stream) | **PASS** | NOT TESTED | `-map 0:a:0?` succeeds cleanly |
| Subtitles (UTF-16 BOM SRT, spaces, apostrophes, Unicode path) | **PASS** | NOT TESTED | Normalized to UTF-8 without BOM in private per-job dir |
| Safe output naming (collisions, same-stem folders, dotted names, traversal guard) | **PASS** | NOT TESTED | Never overwrites inputs or existing files |
| Live FFmpeg Pause & Resume | **PASS** (`SIGSTOP`/`SIGCONT`) | NOT TESTED (`NtSuspendProcess`) | Confirmed `/proc/<pid>/stat` state `'T'` and valid output |
| Live FFmpeg Cancellation & temp cleanup | **PASS** | NOT TESTED | Clean `OperationCanceledException`, no orphan processes |
| `yt-dlp` video download + progress template (local HTTP fixture) | **PASS** | NOT TESTED | Tested with `Tools.DownloadArgs` + `RunningJob` |
| `yt-dlp` 192K MP3 download + FFmpeg extraction (local HTTP fixture) | **PASS** | NOT TESTED | Verified MP3 output duration via FFprobe |
| `yt-dlp` optional local Netscape cookies + log redaction | **PASS** | NOT TESTED | Confirmed cookie sent to local server & masked in logs |
| `yt-dlp` live public internet site / playlist / authenticated account / `-U` self-update | **NOT TESTED** | NOT TESTED | Manual test steps provided below |
| `mpv` local playback (`--sid=1`, `--script-opts-append`, `--`) | **PASS** (headless `--vo=null --ao=null`) | NOT TESTED | Exited `0` cleanly on converted MP4 |
| `mpv` online URL playback + GUI window | **NOT TESTED** | NOT TESTED | Manual test steps provided below |
| Avalonia GUI launch & Dark/Light theme visual verification | **PASS** (X11 screenshots) | NOT TESTED | Verified Dark, Light, and Light+warning states visually |
| Native Wayland GUI | **NOT TESTED** | N/A | Avalonia 11 targets X11/XWayland on Linux |
| Published self-contained binary launch | **PASS** (`linux-x64`) | NOT TESTED (`win-x64` built only) | Launched `artifacts/linux-x64/Isuru.VC.Desktop` on X11 |
| Setup scripts (`setup-linux.sh`, `setup-windows.ps1`) | `setup-linux.sh` syntax + package check **PASS** (did not run `sudo`) | `setup-windows.ps1` **NOT TESTED** | Audit verified WinGet IDs and Ubuntu 24.04 package names |

## 4. Remaining Risks & Limitations

1. **Windows Runtime Not Executed**: `win-x64` compiled and published cleanly, but `NtSuspendProcess`/`NtResumeProcess`, Win32 file/folder dialogs, `explorer.exe` folder open, and `setup-windows.ps1` must be validated on an actual Windows 10/11 machine.
2. **Vendor GPU Hardware Encoders**: `*_nvenc`, `*_amf`, `*_qsv`, and `libvvenc` were validated by command/option inspection and upstream FFmpeg source review, not executed on matching vendor GPU hardware/drivers.
3. **Live Site Downloads & Playlists**: Because third-party video sites frequently change extractors and require authorized accounts/network access, live YouTube/playlist/pause-resume/online-mpv tests require manual execution with your own authorized URLs.
4. **Native Wayland**: Tested on Ubuntu X11 (`DISPLAY=:0`); on Wayland sessions, Avalonia 11 runs via XWayland.
5. **Download Pause Semantics**: Pausing a download stops `yt-dlp` and retains `.part` files for `--continue` resume; live streams or in-flight FFmpeg muxing phases may restart from the beginning rather than mid-mux.

## 5. Manual Verification Checklist (Windows & Live Media)

1. **Windows 10/11**:
   - Run `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1`, reopen PowerShell, run `scripts\check-tools.ps1`.
   - Run `dotnet run --project tests/Isuru.VC.Checks -c Release -- --media` to verify FFmpeg, pause/resume (`NtSuspendProcess`), local HTTP `yt-dlp`, and `mpv` on Windows.
   - Launch `artifacts\win-x64\Isuru.VC.Desktop.exe`, toggle Dark/Light theme, test drag/drop, file/folder pickers, and test NVIDIA/AMD/Intel GPU encoders present on the machine.
2. **Live Online Download & Playback**:
   - Paste an authorized public URL in `02 Download`, verify progress/speed/ETA, test `Pause (keep partial)` → `Resume download`, test `MP3 audio`, test playlist checkbox, and test `Play URL` in `mpv`.
   - Verify `04 Tools & activity` → `Update yt-dlp` displays appropriate status or package-manager upgrade command.

## 6. Setup, Build, Run, and Publish Instructions

### Ubuntu / Debian Linux
```bash
cd Isurus-VC-Next
bash scripts/setup-linux.sh
export PATH="$HOME/.dotnet:$HOME/.local/bin:$HOME/.deno/bin:$PATH"
bash scripts/check-tools.sh
dotnet restore Isuru.VC.slnx
dotnet build Isuru.VC.slnx -c Release --no-restore
dotnet run --project tests/Isuru.VC.Checks -c Release --no-build -- --media
dotnet run --project src/Isuru.VC.Desktop -c Release
```

### Windows (PowerShell)
```powershell
cd Isurus-VC-Next
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1
# Close and reopen PowerShell to refresh PATH
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\check-tools.ps1
dotnet restore Isuru.VC.slnx
dotnet build Isuru.VC.slnx -c Release --no-restore
dotnet run --project tests/Isuru.VC.Checks -c Release --no-build -- --media
dotnet run --project src/Isuru.VC.Desktop -c Release
```

### Self-Contained Folder Publish
```bash
dotnet publish src/Isuru.VC.Desktop -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
dotnet publish src/Isuru.VC.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64
```
