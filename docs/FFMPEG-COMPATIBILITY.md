# FFmpeg Compatibility & Smart Updates

Website: [https://isuruhub.us](https://isuruhub.us)

## Why Latest FFmpeg Is Not Always Most Compatible
Newer FFmpeg releases compile against newer NVIDIA `nv-codec-headers` (requiring newer NVIDIA drivers, e.g. driver `570+` for Video Codec SDK 13.0 / FFmpeg 9.x, `550.54+` for 8.x, `530.41+` for 7.x), newer Intel oneVPL runtimes, or newer glibc / Mesa VA-API shared libraries on Linux. Blindly installing the newest release can break working GPU encoding on stable machines.

## Unified Private Paired Resolution (`FfmpegInstallationService`)
Isuru's VC **strictly** resolves and validates a paired private `FfmpegInstallation` exclusively inside `IsuruVC/tools/ffmpeg/installations/`. It never searches system `PATH`, `/usr/bin`, WinGet, or APT, and never falls back to system-installed FFmpeg or FFprobe. User-selected custom folders are validated and imported (copied) into the private managed store.

Both executables must exist in the same private directory, have execute permissions, match the host OS/architecture, return exit code `0` for `-version`, and report matching version tokens. Each active conversion, download, subtitle merge, or `ffsubsync` job pins its validated `FfmpegInstallation` under `DependencyOperationLock`.

## Trusted Official Private Build Sources (`https://ffmpeg.org/download.html`)
- **Windows**: Official **Gyan.dev** (`www.gyan.dev/ffmpeg/builds/`, published `.sha256`) and **BtbN FFmpeg-Builds** (`github.com/BtbN/FFmpeg-Builds/releases`, `win64`/`winarm64`, `checksums.sha256`).
- **Linux**: Official **BtbN FFmpeg-Builds** (`linux64`/`linuxarm64`, `checksums.sha256`) and user-imported private validated builds. Note: BtbN static Linux builds do not dynamically load distro Mesa/Intel VA-API `.so` drivers on Ubuntu 24.04 (`0` VAAPI encoders verified on BtbN 9.1 static Linux; CPU encoders, MP3, libass burn-in, and MKV/MP4 muxing all pass). On Linux systems where VAAPI is required, import a VAAPI-enabled private FFmpeg build into the private store.

**Exclusion from Update All**: `ManagedDependencyInstaller.UpdateAllNonFfmpegToolsAsync` hard-blocks any FFmpeg or FFprobe modification in core code and verifies active FFmpeg/FFprobe identity invariance before and after execution.

## Multi-Factor Ranking Algorithm (`FfmpegCompatibilityService.RankCandidates`)
Candidates are never ranked solely by version number:
1. **Trusted Source & Integrity**: Untrusted hosts rejected; published SHA-256 checksums weighted highest.
2. **OS & CPU Architecture Match**: Strict match across Windows/Linux and `x64`/`arm64`.
3. **Security / Support Status**: End-of-life branches are rejected unless the user explicitly chooses *Legacy Compatibility* mode (with security warnings).
4. **Hardware & Driver Compatibility**: Compares installed NVIDIA driver versions against known `nv-codec-headers` requirements; prefers distro-managed Linux builds where system VA-API libraries match.
5. **Baseline Capability Preservation**: Compares staged validation results against the existing working installation baseline (`CompareAgainstBaseline`). Any candidate that loses a previously working GPU or CPU encoder is rejected unless explicitly overridden.
6. **Update Mode Weighting**:
   - `Smart Compatible` (default)
   - `Latest Stable` (still requires full runtime validation)
   - `Maximum Hardware Support`
   - `System Managed`
   - `Custom Installation`
   - `Legacy Compatibility` (advanced, security warning shown)

## Staged Testing, Atomic Activation & Rollback
1. Downloads stream with strict byte ceilings into `IsuruVC/tools/ffmpeg/staging/`.
2. Verifies published SHA-256 checksum and extracts safely (blocks zip-slip, tar traversal, symlinks, and zip bombs).
3. Runs real synthetic media tests directly against the staged `ffmpeg` and `ffprobe` binaries (never global `PATH`): version pair check, required muxers/encoders/filters (`libass`), H.264, H.265, MP3 extraction, UTF-8/Sinhala subtitle burn-in, instant MKV & MP4 subtitle muxing, progress parsing, FFprobe JSON inspection, and GPU encoder probing.
4. Atomically switches `active-installation.json` and records `installation-history.json`, keeping the previous working managed installation for instant one-click rollback (`Restore Previous Version`).
5. Startup crash recovery (`RecoverInterruptedInstallations`) automatically removes leftover staging folders and restores the previous working installation if an update was interrupted.
6. System files (`/usr/bin/ffmpeg`, package-manager files) are **never** modified.
