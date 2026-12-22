# GPU Hardware Acceleration & Troubleshooting Guide

Website: [https://isuruhub.us](https://isuruhub.us)

## How Isuru's VC Detects & Verifies GPU Encoders
Isuru's VC **never** populates the Converter dropdown from GPU vendor names or `ffmpeg -encoders` listings alone. Every encoder is verified using an **8-level probe pipeline** that cleanly separates **minimal hardware encoder initialization** from **preset flag validation**:
1. **Binary & Encoder Inventory**: Verifies the paired private `FFmpeg` + `FFprobe` binaries and checks compiled encoder support.
2. **Minimal Hardware Init (8-bit)**: Tests whether the GPU encoder initializes at all with minimal flags (`MinimalInitArgs`), distinguishing hardware/driver failures from preset argument incompatibilities.
3. **Legacy Compatible Preset (8-bit)**: Validates the active `LegacyCompatible` (default) preset flags (e.g., QSV `-b:v 0`, NVENC `-rc vbr -b:v 0`, AMF compatible options).
4. **Legacy Original Preset (8-bit)**: Checks verbatim `LegacyOriginal` VB.NET flags (e.g., NVENC `vbr_hq`, legacy AMF flags) so users can inspect exact compatibility in **Encoder Command Diagnostics**.
5. **10-bit Hardware/Software Verification**: Independently verifies 10-bit pixel formats (`p010le` / `yuv420p10le`); `libvvenc` (10-bit only) is excluded from ordinary 8-bit mode.
6. **12-bit Optional Verification**: Verified strictly for `libx265` and `libaom-av1` (`libsvtav1` never offers invalid 12-bit).
7. **Multi-GPU Device Binding**: All usable Linux VA-API `/dev/dri/renderD*` nodes and multiple NVIDIA GPUs (`-gpu 0`, `-gpu 1`, ...) are probed individually and retained; a **GPU device** selector appears automatically in `01 Convert` when more than one verified device is available. For encoders whose FFmpeg CLI does not expose deterministic GPU index binding (such as AMF and QSV without explicit QSV device paths), the selector honestly displays **`Automatic (driver default)`** instead of fabricating fake device binding.
8. **Cache Fingerprinting**: Cached probe results include the private FFmpeg & FFprobe SHA-256 hashes, build configuration, OS/kernel version, GPU driver versions, render-node permissions, and encoder preset schema version. Any binary, driver, hardware, or permission change automatically invalidates the cache. Transient failures (`TimedOut`, `ResourceExhausted`) expire after 5 minutes.

### Encoder Command Diagnostics (`05 Tools & Plugins -> GPU Diagnostics`)
Expand **Encoder Command Diagnostics** to inspect the exact FFmpeg command-line arguments, hardware initialization flags, and profile mode (`LegacyCompatible` vs `LegacyOriginal`) generated for any encoder/profile combination before starting an encode.

### Private Static Linux FFmpeg & VA-API Note
Official static Linux FFmpeg builds (such as BtbN `linux64-gpl`) bundle `libva` statically without dynamic Mesa/Intel VA-API driver discovery, which causes VA-API probes to fail on Ubuntu even when `/dev/dri/renderD*` is readable/writable. If you require Linux VA-API hardware encoding with private FFmpeg, use **Import Custom FFmpeg Folder** in `05 Tools & Plugins -> FFmpeg Compatibility` to import a VA-API-enabled FFmpeg+FFprobe bundle into the private store.

## Failure Classifications & Corrective Actions (`05 Tools & Plugins`)

| Diagnostic Status | Meaning | How to Fix |
|---|---|---|
| **Driver update required** (`OldDriver`) | Installed NVIDIA driver is older than required by FFmpeg's compiled NVENC SDK (`nv-codec-headers`). | Update your NVIDIA driver (recommended) or select a compatible FFmpeg build in **FFmpeg Compatibility & Smart Updates**. |
| **Hardware not found** (`HardwareNotFound`) | Matching vendor GPU is not present on this machine. | Use a verified GPU encoder for your installed GPU or a software (CPU) encoder. |
| **Unsupported codec on device** (`UnsupportedCodec`) | Physical GPU does not contain a hardware encoder block for this codec (e.g. AV1 NVENC requires RTX 40-series+; older Intel/AMD GPUs lack AV1 VA-API). | Choose H.264 or HEVC hardware encoding, or CPU encoding. An older FFmpeg build cannot add a codec missing from GPU silicon. |
| **Driver / runtime unavailable** (`DriverOrRuntimeUnavailable`) | Required media runtime (e.g., Intel oneVPL / Media SDK `MFX -9`, AMD AMF runtime, or VA-API driver) is not installed or failed to initialize. | On Linux Intel/AMD: install `intel-media-va-driver` or `mesa-va-drivers` and use verified **VAAPI** encoders. On Windows: install official Intel/AMD graphics drivers. |
| **Missing shared library** (`MissingSharedLibrary`) | `libcuda`, `nvcuda`, `nvEncodeAPI`, or VA-API shared libraries could not be loaded. | Reinstall official GPU drivers and codec runtime libraries. |
| **Permission denied** (`PermissionDenied`) | Current Linux user lacks read/write access to `/dev/dri/renderD*`. | Run `sudo usermod -aG render,video $USER` and log out/in. |
| **Unsupported bit depth** (`UnsupportedBitDepth`) | Encoder/GPU supports 8-bit only, not 10-bit (`p010le`). | Uncheck 10-bit encoding in `01 Convert`. |
| **GPU session/memory exhausted** (`ResourceExhausted`) | Concurrent NVENC session limit or VRAM limit reached. | Close other video encoders/recorders using the GPU and retry. |

## Linux Dual-GPU & Multi-Architecture Notes
- Runtime libraries are discovered dynamically across `x86_64-linux-gnu`, `aarch64-linux-gnu`, `/usr/lib64`, `/usr/lib`, `/lib64`, and `/lib` — no hardcoded `x86_64-linux-gnu` paths remain.
- On hybrid Intel + AMD Linux laptops (such as Intel UHD 620 `/dev/dri/renderD128` + AMD Radeon 540X `/dev/dri/renderD129`), Isuru's VC probes both render nodes independently and maps each VAAPI codec (`h264_vaapi`, `hevc_vaapi`) to every verified node.
- Intel QSV failures (e.g., MFX `-9` on systems without oneVPL/Media SDK) never prevent working Intel VAAPI or CPU encoders from being used.
