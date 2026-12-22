# Validation Summary

See [TEST-RESULTS.md](./TEST-RESULTS.md) for full command outputs, host GPU probe diagnostics, and per-OS/per-feature matrices, [PARITY-AUDIT.md](./PARITY-AUDIT.md) for the legacy parity audit, [FFMPEG-COMPATIBILITY.md](./FFMPEG-COMPATIBILITY.md) for smart FFmpeg updates, [GPU-TROUBLESHOOTING.md](./GPU-TROUBLESHOOTING.md) for GPU diagnostics, and [DEPENDENCY-UPDATES.md](./DEPENDENCY-UPDATES.md) for safe dependency management.

| Check | Result |
|---|---|
| Original `Isuru-s-VC` full audit (`MainWindow.xaml.vb`, `MainWindow.xaml`, `Isuru VC.vbproj`, `README.md`) | PASS — documented in `docs/PARITY-AUDIT.md` (untouched) |
| .NET 10 restore, vulnerability audit, Release build | PASS — Avalonia `11.3.24`, 0 CVEs, 0 warnings, 0 errors |
| `Isuru.VC.Checks` (strict private-only tool resolution, zero system `PATH` fallback, **`Update All Tools` FFmpeg/FFprobe invariance**, FFmpeg Compatibility Manager, custom private import, rollback/lock/crash-recovery, 48 verbatim `LegacyOriginal` + `LegacyCompatible` presets, 8-level GPU probing, honest `Automatic` AMF/QSV labeling, multi-GPU binding, 8/10/12-bit filtering, cache invalidation, Windows UAC manifest & Linux DRM diagnostics, subtitle parser/hash/matcher/ZIP/sync, streaming plugin limits & disabled-state preservation) | PASS (220+ checks) |
| `Isuru.VC.Checks -- --media` (clean-machine live download & SHA-256 verification of official BtbN FFmpeg `9.1` into isolated private store with no host `/usr/bin/ffmpeg`, CPU encoders, synthetic FFmpeg validation, dual-GPU probe, all containers, MP3, UTF-16 SRT, multi-audio/multi-subtitle MKV + ASS + chapters, MP4 `mov_text` + confirmation gate, live pause/resume, cancel, local HTTP `yt-dlp`, live headless `mpv` JSON IPC) | PASS on Ubuntu 24.04 X11 |
| Linux X11 6-tab GUI launch, header `Update All Tools`, 5-sub-tab `05 Tools & Plugins` layout (`Dependencies`, `FFmpeg Compatibility`, `GPU Diagnostics`, `mpv Plugins`, `Activity & Logs`), `isuruhub.us` branding, & Dark/Light multi-resolution (`1024×768` & `1280×720`) visual verification | PASS — verified via X11 screenshots (zero overlap/clipping) |
| Self-contained publish (`linux-x64` & `win-x64`) | PASS — `linux-x64` runtime-verified on X11; `win-x64` cross-published with embedded `app.manifest` (`requireAdministrator`) |
| Git repository hygiene (`.gitignore`, 0 tracked generated `artifacts/`/`bin/`/`obj/` files, CI workflow) | PASS |
| Linux shell script syntax (`setup-linux.sh`, `check-tools.sh`) & `check-tools.sh` runtime | PASS |
| Windows 10/11 GUI, UAC elevation prompt (`app.manifest`), `NtSuspendProcess`, DPAPI `SecretStore`, Named Pipe `mpv` IPC, Win32 dialogs, `setup-windows.ps1` | NOT TESTED (requires Windows host) |
| Vendor GPU encoders (`*_nvenc`, `*_amf`, `*_qsv`, `libvvenc`), VAAPI on a dynamically linked Mesa/Intel FFmpeg build (static BtbN Linux FFmpeg omits dynamic VA-API loader), live OpenSubtitles/SubDL API, `ffsubsync`, & native Wayland | NOT TESTED (hardware/runtime/API key/OS required) |

