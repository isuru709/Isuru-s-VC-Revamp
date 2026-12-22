# Validation Summary

See [TEST-RESULTS.md](./TEST-RESULTS.md) for full command outputs, host GPU probe diagnostics, and per-OS/per-feature matrices, [PARITY-AUDIT.md](./PARITY-AUDIT.md) for the legacy parity audit, [FFMPEG-COMPATIBILITY.md](./FFMPEG-COMPATIBILITY.md) for smart FFmpeg updates, [GPU-TROUBLESHOOTING.md](./GPU-TROUBLESHOOTING.md) for GPU diagnostics, and [DEPENDENCY-UPDATES.md](./DEPENDENCY-UPDATES.md) for safe dependency management.

| Check | Result |
|---|---|
| Original `Isuru-s-VC` full audit (`MainWindow.xaml.vb`, `MainWindow.xaml`, `Isuru VC.vbproj`, `README.md`) | PASS — documented in `docs/PARITY-AUDIT.md` (untouched) |
| .NET 10 restore, vulnerability audit, Release build | PASS — Avalonia `11.3.24`, 0 CVEs, 0 warnings, 0 errors |
| `Isuru.VC.Checks` (unit, FFmpeg compatibility manager, rollback/lock/crash-recovery, GPU matrix, multi-GPU binding, 8/10/12-bit filtering, cache invalidation, subtitle parser/hash/matcher/ZIP/sync, streaming plugin limits & disabled-state preservation) | PASS |
| `Isuru.VC.Checks -- --media` (CPU encoders, real FFmpeg baseline validation, real dual-GPU probe, verified VAAPI, all containers, MP3, UTF-16 SRT, multi-audio/multi-subtitle MKV + ASS + chapters, MP4 `mov_text` + confirmation gate, live pause/resume, cancel, local HTTP `yt-dlp`, live headless `mpv` JSON IPC) | PASS on Ubuntu 24.04 X11 |
| Linux X11 6-tab GUI launch, FFmpeg Compatibility dashboard, `isuruhub.us` branding, & Dark/Light theme visual verification | PASS — verified via X11 screenshots |
| Self-contained publish (`linux-x64` & `win-x64`) | PASS — `linux-x64` runtime-verified on X11; `win-x64` cross-published only |
| Git repository hygiene (`.gitignore`, untracked 1,150 generated `artifacts/`/`bin/`/`obj/` files, CI workflow) | PASS |
| Linux shell script syntax (`setup-linux.sh`, `check-tools.sh`) & `check-tools.sh` runtime | PASS |
| Windows 10/11 GUI, `NtSuspendProcess`, DPAPI `SecretStore`, Named Pipe `mpv` IPC, Win32 dialogs, `setup-windows.ps1` | NOT TESTED (requires Windows host) |
| Vendor GPU encoders (`*_nvenc`, `*_amf`, `*_qsv`, `libvvenc`), live OpenSubtitles/SubDL API, `ffsubsync`, & native Wayland | NOT TESTED (hardware/API key/OS required) |

