# GPU Hardware Acceleration & Troubleshooting Guide

Website: [https://isuruhub.us](https://isuruhub.us)

## How Isuru's VC Detects & Verifies GPU Encoders
Isuru's VC **never** populates the Converter dropdown from GPU vendor names or `ffmpeg -encoders` listings alone. Every encoder is tested against actual bounded FFmpeg probe jobs:
- **8-bit, 10-bit, and optional 12-bit** are verified separately (`libvvenc` mandatory 10-bit is excluded from ordinary 8-bit mode; `libsvtav1` never offers invalid 12-bit).
- **Multi-GPU systems**: All usable Linux VA-API `/dev/dri/renderD*` nodes and multiple NVIDIA GPUs (`-gpu 0`, `-gpu 1`, ...) are probed individually and retained; a **GPU device** selector appears automatically in `01 Convert` when more than one verified device is available for the selected encoder.
- **Cache Fingerprinting**: Cached probe results include the FFmpeg & FFprobe SHA-256 hashes, build configuration, OS/kernel version, GPU driver versions, render-node permissions, and encoder preset schema version. Any binary, driver, hardware, or permission change automatically invalidates the cache. Transient failures (`TimedOut`, `ResourceExhausted`) expire after 5 minutes.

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
