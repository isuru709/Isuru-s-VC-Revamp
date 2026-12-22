# Validation & Test Results

## 1. Test Environment

- **Operating System**: Ubuntu 24.04.5 LTS (`x86_64`, Linux `7.0.0-44-generic`)
- **Display Server**: X11 (`DISPLAY=:0`, `XDG_SESSION_TYPE=x11`; native Wayland NOT TESTED)
- **.NET SDK**: `10.0.116` (`/usr/bin/dotnet`)
- **FFmpeg / FFprobe**: `6.1.1-3ubuntu5` (`/usr/bin/ffmpeg`, `/usr/bin/ffprobe`)
- **yt-dlp**: `2026.12.12` (`~/.local/bin/yt-dlp`)
- **Deno**: `2.9.9` (`~/.deno/bin/deno`)
- **mpv**: `0.37.0` (`/usr/bin/mpv`)
- **GPUs on Host**: Intel UHD Graphics 620 (`/dev/dri/renderD128`, `0x8086`) and AMD Radeon 540X/550X (`/dev/dri/renderD129`, `0x1002`)
- **Optional Tools**: `lspci` installed; `vainfo`, `nvidia-smi`, `ffsubsync` not installed
- **Windows Host**: NOT AVAILABLE in this session (Windows runtime tests marked `NOT TESTED`)

## 2. Real Host GPU Hardware Probe Results (`EncoderCapabilityService`)

Executed on this Ubuntu 24.04 dual-GPU (Intel UHD 620 + AMD Radeon 540X) host:

- **Detected Hardware Adapters**:
  - `Intel Corporation WhiskeyLake-U GT2 [UHD Graphics 620]` (`Vendor=Intel`, `/dev/dri/renderD128`, `0x8086`)
  - `Advanced Micro Devices, Inc. [AMD/ATI] Lexa [Radeon 540X/550X/630 / RX 640 / E9171 MCM]` (`Vendor=AMD`, `/dev/dri/renderD129`, `0x1002`)
- **Verified Converter Encoders (8 of 19 candidates — strictly verified only)**:
  - **6 CPU**: `libxvid`, `libx264`, `libx265` (8-bit + 10-bit), `libvpx-vp9` (8-bit + 10-bit), `libaom-av1` (8-bit + 10-bit), `libsvtav1` (8-bit + 10-bit)
  - **2 Hardware (Linux VAAPI)**: `h264_vaapi` (verified on Intel `/dev/dri/renderD128`), `hevc_vaapi` (verified on AMD `/dev/dri/renderD129`)
- **Correctly Excluded from Converter Dropdown (11 candidates)**:
  - `h264_nvenc`, `hevc_nvenc`, `av1_nvenc` → `HardwareNotFound` (no NVIDIA GPU)
  - `h264_qsv`, `hevc_qsv`, `av1_qsv` → `DriverOrRuntimeUnavailable` (MFX session `-9`)
  - `h264_amf`, `hevc_amf`, `av1_amf`, `libvvenc` → `NotCompiledIntoFfmpeg`
  - `av1_vaapi` → `UnsupportedCodec` (neither GPU exposes AV1 VA-API encode)

## 3. Exact Commands Executed & Exit Codes

| # | Command | Exit Code | Result |
|---|---|---|---|
| 1 | `bash scripts/check-tools.sh` | `0` | PASS (all 6 core tools found) |
| 2 | `bash -n scripts/setup-linux.sh && bash -n scripts/check-tools.sh` | `0` | PASS |
| 3 | `dotnet restore Isuru.VC.slnx` | `0` | PASS (Avalonia `11.3.24`, CommunityToolkit.Mvvm `8.4.2`) |
| 4 | `dotnet list Isuru.VC.slnx package --vulnerable --include-transitive` | `0` | PASS (**0 vulnerable packages** across all 3 projects) |
| 5 | `dotnet build Isuru.VC.slnx -c Release --no-restore` | `0` | PASS (**0 Warning(s), 0 Error(s)**) |
| 6 | `dotnet run --project tests/Isuru.VC.Checks -c Release --no-build` | `0` | PASS (all unit, GPU scenario matrix, subtitle, sync, ZIP security, mpv config & plugin rollback checks passed) |
| 7 | `dotnet run --project tests/Isuru.VC.Checks -c Release --no-build -- --media` | `0` | PASS (all unit + real FFmpeg, real GPU probe, VAAPI, instant MKV/MP4 muxing, pause/resume, cancel, local HTTP yt-dlp, and live headless mpv JSON IPC checks passed) |
| 8 | X11 GUI launch & visual screenshot capture (Dark & Light themes + stale `h264_nvenc` fallback banner) | `0` | PASS (visually inspected screenshots; 6-tab layout & button contrast verified in both themes) |
| 9 | `dotnet publish src/Isuru.VC.Desktop -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64` | `0` | PASS |
| 10 | `dotnet publish src/Isuru.VC.Desktop -c Release -r win-x64 --self-contained true -o artifacts/win-x64` | `0` | PASS (cross-published only; Windows runtime NOT TESTED) |
| 11 | `XDG_CONFIG_HOME=... timeout -s TERM 5 ./artifacts/linux-x64/Isuru.VC.Desktop` (X11) | `0` | PASS (window opened cleanly, zero stderr errors) |

## 4. Feature Test Matrix (Linux X11 vs Windows)

| Feature / Test Area | Linux (Ubuntu 24.04 X11) | Windows 10/11 | Notes |
|---|---|---|---|
| .NET 10 restore, build, vulnerability scan | **PASS** | NOT TESTED (CI covers build) | 0 warnings, 0 errors, 0 CVEs |
| 16 original encoders × 3 modes (48 presets) | **PASS** (unit) | NOT TESTED | Verified against FFmpeg help & upstream AMF/VVenC source |
| Real GPU hardware probing, 8-bit/10-bit split, dropdown filtering, cache invalidation, stale saved encoder fallback | **PASS** | NOT TESTED | All synthetic GPU matrix cases (CPU-only, NVIDIA, Intel, AMD, hybrid, driver failure) + real dual-GPU Linux host probe passed |
| CPU encoders (`libxvid`, `libx264`, `libx265`, `libvpx-vp9`, `libsvtav1`, `libaom-av1`) | **PASS** | NOT TESTED | Real FFmpeg encode + FFprobe validation |
| `libvvenc` (VVC) | **NOT TESTED** (absent in Ubuntu 24.04 FFmpeg) | NOT TESTED | Excluded cleanly as `NotCompiledIntoFfmpeg` |
| NVIDIA NVENC (`h264/hevc/av1_nvenc`) | **NOT TESTED** (no NVIDIA GPU on host) | NOT TESTED | Excluded cleanly as `HardwareNotFound` |
| AMD AMF (`h264/hevc/av1_amf`) | **NOT TESTED** (AMF not built into Ubuntu FFmpeg) | NOT TESTED | Excluded cleanly as `NotCompiledIntoFfmpeg`; fixed `hevc_amf` `-qp_b` bug |
| Intel QSV (`h264/hevc/av1_qsv`) | **EXCLUDED SAFELY** (`DriverOrRuntimeUnavailable`, MFX `-9`) | NOT TESTED | Correctly hidden from converter dropdown |
| Linux VAAPI (`h264_vaapi`, `hevc_vaapi`) | **PASS** | N/A (Linux-only) | Verified `h264_vaapi` on Intel `renderD128` and `hevc_vaapi` on AMD `renderD129` |
| Linux VAAPI (`av1_vaapi`) | **EXCLUDED SAFELY** (`UnsupportedCodec`) | N/A | Correctly hidden from converter dropdown |
| All containers (`mp4`, `mkv`, `avi`, `mov`, `flv`, `webm`) + MP3 audio-only | **PASS** | NOT TESTED | All 6 video containers + MP3 verified via FFprobe |
| Scaling, aspect-ratio padding, odd dims (`321×241`→`320×240`), 90° rotation, video-only input | **PASS** | NOT TESTED | Verified exact output dimensions with FFprobe |
| Subtitle parsing (movies/series/Unicode/Sinhala), 64-bit OpenSubtitles moviehash, matcher ranking, mocked OpenSubtitles & SubDL HTTP providers, local offline provider | **PASS** | NOT TESTED | Mocked HTTP + local folder tests in `Stage2To12Tests.cs` |
| Safe ZIP extraction (zip-slip, zip-bomb, executable rejection) + UTF-8/UTF-16/Sinhala/ASS preservation | **PASS** | NOT TESTED | Verified in `Stage2To12Tests.cs` |
| Instant MKV merge (`-c copy`, 2 languages English + Sinhala, Default/Forced flags, chapters preserved) | **PASS** | NOT TESTED | Real FFmpeg mux + FFprobe stream/disposition/chapter verification |
| Instant MP4 merge (`-c copy -c:s mov_text`) + Styled burn-in (`BurnInStyle`) | **PASS** | NOT TESTED | Real FFmpeg mux + FFprobe `mov_text` verification |
| Subtitle Sync (ms offset, 23.976→25 FPS conversion, two-point sync, atomic write) | **PASS** | NOT TESTED | Verified exact timestamps in `Stage2To12Tests.cs`; live `ffsubsync` NOT TESTED (not installed) |
| Live OpenSubtitles.com & SubDL internet API queries | **NOT TESTED** (requires user API keys) | NOT TESTED | Mocked HTTP protocol & error handling (401/429/timeout) tested |
| SecretStore (API key protection) | **PASS** (Linux Secret Service `secret-tool` + honest `0600` plaintext fallback) | NOT TESTED (Windows DPAPI) | Never writes secrets to `settings.json` or logs |
| Smart FFmpeg Compatibility Manager (paired resolution, mismatch/corrupt detection, candidate ranking, checksum/zip-slip rejection, dependency lock, atomic rollback, crash recovery, real baseline synthetic-media validation) | **PASS** | NOT TESTED | All unit + real FFmpeg/FFprobe baseline tests passed in `Stage12CompatibilityTests.cs` |
| Multi-GPU device binding, 8/10/12-bit filtering, profile-specific probe, `OldDriver` vs `UnsupportedCodec` classification, binary/driver cache invalidation, `ScanAsync` race fix | **PASS** | NOT TESTED | Verified in `Stage12CompatibilityTests.cs` |
| Hardened SubtitleMuxService (expected stream mapping plan, multi-audio preservation, selective embedded sub retention, ASS lossless MKV, MP4 lossy confirmation gate) | **PASS** | NOT TESTED | Verified with real multi-track FFmpeg + FFprobe tests |
| Managed `mpv-config/`, fallback OSC vs `uosc`, safe `input.conf` (delete disabled), `uosc`/`thumbfast` streaming byte ceiling, SHA-256 check, symlink rejection, disabled-state preservation & rollback | **PASS** | NOT TESTED | Verified isolation from `~/.config/mpv` and rollback on failed update |
| Live `mpv` JSON IPC (`sub-add` without restart, `sub-delay`, same-PID check, stale-media guard, socket cleanup) | **PASS** (headless `--vo=null --ao=null` on Unix socket `0700`) | NOT TESTED (Windows Named Pipe) | Verified against real `mpv 0.37.0` |
| Live FFmpeg Pause & Resume + Cancellation | **PASS** (`SIGSTOP`/`SIGCONT`) | NOT TESTED (`NtSuspendProcess`) | Confirmed `/proc/<pid>/stat` state `'T'` and valid output |
| `yt-dlp` video, 192K MP3, optional cookies + subtitle args + log redaction | **PASS** (local HTTP fixture) | NOT TESTED | Live public site/playlist/authenticated downloads NOT TESTED |
| Strict private-only media tools (`ManagedToolRegistry`, `ManagedDependencyInstaller`, `SystemUtilityResolver`, child-process private `PATH`, `UpdateAllNonFfmpegToolsAsync` FFmpeg/FFprobe invariance regression, broken/wrong-arch detection) | **PASS** | NOT TESTED | Verified clean-machine system-tool ignoring, live official BtbN 9.1 private FFmpeg download + SHA-256 + full validation, and Update All invariance in `Stage12PrivateToolsTests.cs` |
| Legacy 48-profile preservation (`LegacyOriginal` vs `LegacyCompatible` QSV `-b:v 0`, NVENC `vbr_hq`, AVI `aac`) + 8-level GPU probing (minimal init vs preset failure) + honest `Automatic` AMF/QSV labeling + `EncoderCommandDiagnostic` | **PASS** | NOT TESTED | Verified in `Stage12PrivateToolsTests.cs` |
| 5-sub-tab `05 Tools & Plugins` UI & header `Update All Tools` at `1024×768` Dark & `1280×720` Light | **PASS** (X11 screenshots) | NOT TESTED | Visually inspected; zero overlapping text or clipped controls |
| Windows UAC `app.manifest` (`requireAdministrator`) & Linux `PrivilegeDiagnosticsService` | **PASS** (Linux privilege & DRM diagnostics) | NOT TESTED (Windows UAC runtime) | Manifest compiled into `Isuru.VC.Desktop` |
| Native Wayland GUI | **NOT TESTED** | N/A | Avalonia 11 targets X11/XWayland on Linux |
| Published self-contained binary launch | **PASS** (`linux-x64`) | NOT TESTED (`win-x64` built only) | Launched `artifacts/linux-x64/Isuru.VC.Desktop` on X11 |
| Git hygiene (`.gitignore`, 0 tracked `artifacts/`/`bin/`/`obj/` files) | **PASS** | **PASS** | 1,150 generated files removed from Git index via `git rm -r --cached` |

## 5. Remaining Risks & Limitations

1. **Windows Runtime Not Executed**: `win-x64` compiled and published cleanly, but `NtSuspendProcess`/`NtResumeProcess`, Windows DPAPI `SecretStore`, Windows Named Pipe `MpvController`, Win32 file/folder dialogs, `explorer.exe` folder open, and `setup-windows.ps1` must be validated on an actual Windows 10/11 machine.
2. **Vendor GPU Hardware Encoders**: `*_nvenc`, `*_amf`, `*_qsv`, and `libvvenc` were validated by command/option inspection, synthetic GPU matrix tests, and upstream FFmpeg source review, not executed on matching vendor GPU hardware/drivers.
3. **Live Online Providers & Downloads**: Live OpenSubtitles.com / SubDL API calls (require user API keys), live `uosc`/`thumbfast` GitHub archive downloads, live `ffsubsync` audio alignment, and live YouTube/playlist/online-mpv sessions require manual testing with network access and credentials.
4. **Native Wayland**: Tested on Ubuntu X11 (`DISPLAY=:0`); on Wayland sessions, Avalonia 11 runs via XWayland.
5. **Download Pause Semantics**: Pausing a download stops `yt-dlp` and retains `.part` files for `--continue` resume; live streams or in-flight FFmpeg muxing phases may restart from the beginning rather than mid-mux.

## 6. Manual Verification Checklist (Windows & Live Media)

1. **Windows 10/11**:
   - Run `powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1`, reopen PowerShell, run `scripts\check-tools.ps1`.
   - Run `dotnet run --project tests/Isuru.VC.Checks -c Release -- --media` to verify FFmpeg, GPU probing, instant MKV/MP4 muxing, `NtSuspendProcess` pause/resume, Named Pipe `mpv` IPC, and local HTTP `yt-dlp` on Windows.
   - Launch `artifacts\win-x64\Isuru.VC.Desktop.exe`, toggle Dark/Light theme, inspect `05 Tools & Plugins` → **Hardware & Encoder Diagnostics**, and test NVIDIA/AMD/Intel GPU encoders present on the machine.
2. **Live Subtitles & Modern mpv**:
   - In `04 Subtitles & Merge`, configure an OpenSubtitles.com or SubDL API key (stored securely, never in `settings.json`), search for a video file, download a subtitle, test **Instant MKV Merge** / **Instant MP4 Merge**, and click **Send to Player**.
   - In `05 Tools & Plugins`, install `uosc` and `thumbfast`, then play a video in `03 Player` and test live subtitle attachment (`Attach Subtitle`) and delay nudges (`±100ms`/`±500ms`) without restarting playback.
3. **Live Online Download & Playback**:
   - Paste an authorized public URL in `02 Download`, test optional subtitle download, verify progress/speed/ETA, test `Pause (keep partial)` → `Resume download`, test `MP3 audio`, test playlist checkbox, and test `Play URL` in `mpv`.

## 7. Setup, Build, Run, and Publish Instructions

### Ubuntu / Debian Linux
```bash
cd Isuru-s-VC-Revamp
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
cd Isuru-s-VC-Revamp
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
