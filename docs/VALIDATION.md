# Validation Summary

See [TEST-RESULTS.md](./TEST-RESULTS.md) for full command outputs, host GPU probe diagnostics, and per-OS/per-feature matrices, [PARITY-AUDIT.md](./PARITY-AUDIT.md) for the legacy parity audit, [FFMPEG-COMPATIBILITY.md](./FFMPEG-COMPATIBILITY.md) for smart FFmpeg updates, [GPU-TROUBLESHOOTING.md](./GPU-TROUBLESHOOTING.md) for GPU diagnostics, and [DEPENDENCY-UPDATES.md](./DEPENDENCY-UPDATES.md) for safe dependency management.

| Check | Result |
|---|---|
| Original `Isuru-s-VC` full audit (`MainWindow.xaml.vb`, `MainWindow.xaml`, `Isuru VC.vbproj`, `README.md`) | PASS — documented in `docs/PARITY-AUDIT.md` (untouched) |
| .NET 10 restore, vulnerability audit, Release build | PASS — Avalonia `11.3.24`, 0 CVEs, 0 warnings, 0 errors |
| `Isuru.VC.Checks` (Hybrid Automatic / PrivateOnly / SystemPreferred fallback, safe OS package-manager adapter, Smart FFmpeg private-vs-system comparison, **`Update All Tools` default `ffsubsync` + FFmpeg/FFprobe invariance**, Confirmed Bug A `LegacyProfileVerified` + Bug B `Tools.Probe` `ProfileMode` fixes, 10-layer GPU probing, Intel QSV render-node binding + Intel/AMD VAAPI minimal-vs-CQP probing, centralized `DependencyStateCoordinator` live encoder reload, explicit 8/10/12-bit + VVC filtering, subtitle/sync/plugin/security suites) | PASS (250+ checks, including all 19 Stage 15 regressions) |
| `Isuru.VC.Checks -- --media` + Stage 14 Real Hardware Conversions (Ubuntu 24.04 X11, `/usr/bin/ffmpeg 6.1.1-3ubuntu5`, Intel UHD 620 `/dev/dri/renderD128` QSV 8/10-bit LegacyOriginal + Intel VAAPI 8/10-bit, AMD Radeon 540X `/dev/dri/renderD129` VAAPI 8-bit, CPU `libx264`/`libx265`/`libsvtav1`/`libvpx-vp9`/`libxvid`, MP3, UTF-16 SRT, multi-track MKV/MP4 muxing, live `SIGSTOP`/`SIGCONT` pause/resume, cancel, local HTTP `yt-dlp`, live headless `mpv` JSON IPC) | PASS — 19/19 real conversions verified via `ffprobe` |
| Linux X11 GUI live validation of published `artifacts/linux-x64/Isuru.VC.Desktop` (`01 Convert` Dark showing 10 verified encoders / 4 hardware, `Dependencies` Light showing `Hybrid Automatic (Default)` + 6 System verified, `GPU Diagnostics` Dark showing Intel `/dev/dri/renderD128` + AMD `/dev/dri/renderD129`) | PASS — verified via X11 screenshots (zero overlap/clipping) |
| Self-contained publish (`linux-x64` & `win-x64`) | PASS — `linux-x64` runtime-verified on X11; `win-x64` cross-published with embedded `app.manifest` (`requireAdministrator`) |
| Git repository hygiene (`.gitignore`, 0 tracked generated `artifacts/`/`bin/`/`obj/` files, CI workflow) | PASS |
| Linux shell script syntax (`setup-linux.sh`, `check-tools.sh`) & `check-tools.sh` runtime | PASS |
| Windows 10/11 GUI, UAC elevation prompt (`app.manifest`), `NtSuspendProcess`, DPAPI `SecretStore`, Named Pipe `mpv` IPC, Win32 dialogs, `setup-windows.ps1` | NOT TESTED (requires Windows host) |
| NVIDIA NVENC, AMD AMF (proprietary runtime), `libvvenc` (not compiled into Ubuntu `6.1.1`), physical AV1 hardware encode (unsupported on Gen 9.5 & Polaris12), live OpenSubtitles/SubDL API, & native Wayland | NOT TESTED (hardware/build/API key/OS required) |

