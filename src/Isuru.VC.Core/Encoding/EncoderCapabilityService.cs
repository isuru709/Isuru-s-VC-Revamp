using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Isuru.VC.Core.Capabilities;

public delegate Task<(int ExitCode, string Stdout, string Stderr, bool TimedOut)> FfmpegProbeRunner(
    string ffmpegPath,
    string[] args,
    TimeSpan timeout,
    CancellationToken token);

public sealed class EncoderCapabilityService
{
    private readonly Func<string?> findFfmpeg;
    private readonly Func<CancellationToken, Task<HardwareEnvironment>> detectHardware;
    private readonly Func<string, CancellationToken, Task<string>> getFfmpegVersion;
    private readonly Func<string, CancellationToken, Task<HashSet<string>>> listFfmpegEncoders;
    private readonly FfmpegProbeRunner probeRunner;
    private readonly string cachePath;
    private readonly TimeSpan perEncoderTimeout;
    private readonly int maxParallelProbes;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public EncoderCapabilityService(
        Func<string?>? findFfmpeg = null,
        Func<CancellationToken, Task<HardwareEnvironment>>? detectHardware = null,
        Func<string, CancellationToken, Task<string>>? getFfmpegVersion = null,
        Func<string, CancellationToken, Task<HashSet<string>>>? listFfmpegEncoders = null,
        FfmpegProbeRunner? probeRunner = null,
        string? cachePath = null,
        TimeSpan? perEncoderTimeout = null,
        int maxParallelProbes = 2)
    {
        this.findFfmpeg = findFfmpeg ?? (() => Tools.Find("ffmpeg"));
        this.detectHardware = detectHardware ?? HardwareDetector.DetectAsync;
        this.getFfmpegVersion = getFfmpegVersion ?? DefaultGetVersionAsync;
        this.listFfmpegEncoders = listFfmpegEncoders ?? DefaultListEncodersAsync;
        this.probeRunner = probeRunner ?? DefaultRunProbeAsync;
        this.cachePath = cachePath ?? DefaultCachePath();
        this.perEncoderTimeout = perEncoderTimeout ?? TimeSpan.FromSeconds(12);
        this.maxParallelProbes = Math.Clamp(maxParallelProbes, 1, 4);
    }

    public static string DefaultCachePath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "IsuruVC", "encoder-capabilities-cache.json");
    }

    public async Task<HardwareProbeReport> DetectAllAsync(
        bool forceRefresh = false,
        Action<EncoderCapability>? onProgress = null,
        CancellationToken token = default)
    {
        var env = await detectHardware(token);
        var ffmpegPath = findFfmpeg();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            var missingList = EncodingPlan.AllEncoders
                .Where(e => e.Family != "vaapi" || env.OperatingSystemName.Equals("Linux", StringComparison.OrdinalIgnoreCase))
                .Select(e => new EncoderCapability(
                    e.Id, e.Label, e.Family, VendorForFamily(e.Family), "Unavailable", null,
                    false, EncoderVerificationStatus.NotCompiledIntoFfmpeg, false, false,
                    "FFmpeg executable not found.", DateTimeOffset.UtcNow, "missing"))
                .ToArray();
            return new HardwareProbeReport(env, null, "missing", missingList, null, DateTimeOffset.UtcNow, false);
        }

        var version = await getFfmpegVersion(ffmpegPath, token);
        var binFingerprint = ComputeBinaryFingerprint(ffmpegPath, version);

        if (!forceRefresh && TryLoadCache(ffmpegPath, version, env.Signature, binFingerprint) is { } cached)
        {
            if (onProgress != null)
            {
                foreach (var cap in cached.Capabilities) onProgress(cap);
            }
            return cached;
        }

        var compiled = await listFfmpegEncoders(ffmpegPath, token);
        var targetEncoders = EncodingPlan.AllEncoders
            .Where(e => e.Family != "vaapi" || env.OperatingSystemName.Equals("Linux", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var results = new EncoderCapability[targetEncoders.Length];
        using var gate = new SemaphoreSlim(maxParallelProbes, maxParallelProbes);

        var tasks = targetEncoders.Select(async (enc, idx) =>
        {
            await gate.WaitAsync(token);
            try
            {
                var cap = await ProbeSingleEncoderInternalAsync(enc, ffmpegPath, version, compiled, env, token);
                results[idx] = cap;
                onProgress?.Invoke(cap);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);

        var recommended = ChooseRecommendedEncoder(results);
        var report = new HardwareProbeReport(
            env, ffmpegPath, version, results, recommended, DateTimeOffset.UtcNow, false,
            binFingerprint, AppConstants.EncoderPresetSchemaVersion);
        SaveCache(report);
        return report;
    }

    public async Task<ProfileCapabilityResult> ProbeProfileAsync(
        Encoder enc,
        Mode mode,
        int bitDepth,
        string? deviceId = null,
        CancellationToken token = default,
        EncodingProfileMode profileMode = EncodingProfileMode.LegacyCompatible)
    {
        var ffmpegPath = findFfmpeg();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
            return new ProfileCapabilityResult(mode, bitDepth, deviceId, false, EncoderVerificationStatus.NotCompiledIntoFfmpeg, "Private FFmpeg executable not found.");

        var vaapiDev = enc.Family == "vaapi" ? deviceId : null;
        var hwDev = enc.Family != "vaapi" ? deviceId : null;
        var args = BuildProbeArgs(enc, mode, bitDepth, vaapiDev, hwDev, profileMode);
        var res = await probeRunner(ffmpegPath, args, perEncoderTimeout, token);
        if (res.ExitCode == 0)
            return new ProfileCapabilityResult(mode, bitDepth, deviceId, true, EncoderVerificationStatus.Available, null);

        var st = ClassifyFailure(res.Stderr, res.TimedOut, enc.Family, minimalInitSucceeded: true);
        return new ProfileCapabilityResult(mode, bitDepth, deviceId, false, st, SummarizeError(res.Stderr, res.TimedOut));
    }

    public async Task<EncoderCapability> ProbeSingleAsync(Encoder enc, CancellationToken token = default)
    {
        var env = await detectHardware(token);
        var ffmpegPath = findFfmpeg();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, VendorForFamily(enc.Family), "Unavailable", null,
                false, EncoderVerificationStatus.NotCompiledIntoFfmpeg, false, false,
                "FFmpeg executable not found.", DateTimeOffset.UtcNow, "missing");
        }

        var version = await getFfmpegVersion(ffmpegPath, token);
        var compiled = await listFfmpegEncoders(ffmpegPath, token);
        return await ProbeSingleEncoderInternalAsync(enc, ffmpegPath, version, compiled, env, token);
    }

    private async Task<EncoderCapability> ProbeSingleEncoderInternalAsync(
        Encoder enc,
        string ffmpegPath,
        string version,
        HashSet<string> compiled,
        HardwareEnvironment env,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var vendor = VendorForFamily(enc.Family);
        var now = DateTimeOffset.UtcNow;

        if (!compiled.Contains(enc.Id))
        {
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, vendor, "Not available", null,
                false, EncoderVerificationStatus.NotCompiledIntoFfmpeg, false, false,
                $"Encoder '{enc.Id}' is not compiled into this FFmpeg build.", now, version);
        }

        // Software encoders: fast verification that FFmpeg accepts the encoder; 10-bit tested separately for applicable codecs.
        if (enc.Family == "cpu")
        {
            return await ProbeCpuEncoderAsync(enc, ffmpegPath, version, token);
        }

        // Hardware vendor pre-check: fast-fail when matching GPU hardware is demonstrably absent, avoiding wasted probes.
        if (enc.Family == "nvenc" && !env.HasNvidiaGpu)
        {
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, "NVIDIA", "No NVIDIA GPU detected", null,
                true, EncoderVerificationStatus.HardwareNotFound, false, false,
                "No NVIDIA GPU or nvidia-smi driver detected on this machine.", now, version);
        }
        if (enc.Family == "amf" && !env.HasAmdGpu)
        {
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, "AMD", "No AMD GPU detected", null,
                true, EncoderVerificationStatus.HardwareNotFound, false, false,
                "No AMD Radeon GPU detected on this machine.", now, version);
        }
        if (enc.Family == "qsv" && !env.HasIntelGpu)
        {
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, "Intel", "No Intel GPU detected", null,
                true, EncoderVerificationStatus.HardwareNotFound, false, false,
                "No Intel GPU detected on this machine.", now, version);
        }

        if (enc.Family == "vaapi")
        {
            return await ProbeVaapiEncoderAsync(enc, ffmpegPath, version, env, token);
        }

        return await ProbeVendorHardwareEncoderAsync(enc, ffmpegPath, version, env, token);
    }

    private async Task<EncoderCapability> ProbeCpuEncoderAsync(Encoder enc, string ffmpegPath, string version, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        bool isVvcOnly10 = EncodingPlan.IsMandatory10Bit(enc);
        bool supports8 = false;
        bool supports10 = false;
        bool supports12 = false;
        string? failReason = null;
        string? corrective = null;
        EncoderVerificationStatus status = EncoderVerificationStatus.Available;

        if (!isVvcOnly10)
        {
            var args8 = BuildProbeArgs(enc, Mode.Fast, 8, vaapiDevice: null);
            var res8 = await probeRunner(ffmpegPath, args8, perEncoderTimeout, token);
            if (res8.ExitCode == 0)
            {
                supports8 = true;
            }
            else
            {
                status = ClassifyFailure(res8.Stderr, res8.TimedOut, enc.Family);
                failReason = SummarizeError(res8.Stderr, res8.TimedOut);
                corrective = SuggestCorrectiveAction(status, enc.Family);
            }
        }

        if (EncodingPlan.Supports10Bit(enc) && (supports8 || isVvcOnly10))
        {
            var args10 = BuildProbeArgs(enc, Mode.Fast, 10, vaapiDevice: null);
            var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
            if (res10.ExitCode == 0)
            {
                supports10 = true;
            }
            else if (isVvcOnly10)
            {
                status = ClassifyFailure(res10.Stderr, res10.TimedOut, enc.Family);
                failReason = SummarizeError(res10.Stderr, res10.TimedOut);
                corrective = SuggestCorrectiveAction(status, enc.Family);
            }
        }

        if (EncodingPlan.Supports12Bit(enc) && (supports8 || supports10))
        {
            var args12 = BuildProbeArgs(enc, Mode.Fast, 12, vaapiDevice: null);
            var res12 = await probeRunner(ffmpegPath, args12, perEncoderTimeout, token);
            supports12 = res12.ExitCode == 0;
        }

        if (supports8 || supports10 || supports12)
        {
            status = EncoderVerificationStatus.Available;
            failReason = null;
            corrective = null;
        }

        var display = isVvcOnly10 ? $"{enc.Label} (10-bit only)" : enc.Label;
        return new EncoderCapability(
            enc.Id, display, enc.Family, "CPU", "System Processor", "cpu",
            true, status, supports8, supports10, failReason, now, version,
            supports12, [new UsableDeviceOption("cpu", "System Processor", "CPU", supports8, supports10, supports12)], corrective);
    }

    private async Task<EncoderCapability> ProbeVendorHardwareEncoderAsync(
        Encoder enc,
        string ffmpegPath,
        string version,
        HardwareEnvironment env,
        CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var vendor = VendorForFamily(enc.Family);
        var matchingGpus = env.Gpus.Where(g => string.Equals(g.Vendor, vendor, StringComparison.OrdinalIgnoreCase)).ToList();

        // Enumerate per-GPU devices for multi-GPU NVENC; for AMF/QSV or single GPU, probe cleanly without unsupported flags.
        var usableDevices = new List<UsableDeviceOption>();
        EncoderVerificationStatus lastStatus = EncoderVerificationStatus.ProbeFailed;
        string? lastError = null;
        string? lastCorrective = null;

        if (enc.Family == "nvenc" && matchingGpus.Count > 1)
        {
            for (int i = 0; i < matchingGpus.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var gpu = matchingGpus[i];
                var idxStr = (gpu.VendorDeviceIndex ?? i).ToString();
                var args8 = BuildProbeArgs(enc, Mode.Fast, 8, vaapiDevice: null, hardwareDeviceId: idxStr);
                var res8 = await probeRunner(ffmpegPath, args8, perEncoderTimeout, token);
                if (res8.ExitCode == 0)
                {
                    bool s10 = false;
                    if (EncodingPlan.Supports10Bit(enc))
                    {
                        var r10 = await probeRunner(ffmpegPath, BuildProbeArgs(enc, Mode.Fast, 10, vaapiDevice: null, hardwareDeviceId: idxStr), perEncoderTimeout, token);
                        s10 = r10.ExitCode == 0;
                    }
                    usableDevices.Add(new UsableDeviceOption(idxStr, gpu.Name, vendor, true, s10));
                }
                else
                {
                    lastStatus = ClassifyFailure(res8.Stderr, res8.TimedOut, enc.Family);
                    lastError = SummarizeError(res8.Stderr, res8.TimedOut);
                    lastCorrective = SuggestCorrectiveAction(lastStatus, enc.Family, res8.Stderr);
                }
            }

            if (usableDevices.Count > 0)
            {
                var primary = usableDevices[0];
                return new EncoderCapability(
                    enc.Id, enc.Label, enc.Family, vendor, primary.DeviceName, primary.DeviceId,
                    true, EncoderVerificationStatus.Available,
                    usableDevices.Any(d => d.Supports8Bit),
                    usableDevices.Any(d => d.Supports10Bit),
                    null, now, version, false, usableDevices, null);
            }

            var fallbackGpu = matchingGpus[0];
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, vendor, fallbackGpu.Name, fallbackGpu.PciId,
                true, lastStatus, false, false, lastError, now, version, false, null, lastCorrective);
        }

        var singleGpu = matchingGpus.FirstOrDefault();
        // Stage 7.1: Do NOT falsely claim a specific GPU was tested when AMF/QSV rely on automatic selection!
        bool explicitBinding = enc.Family == "nvenc" && singleGpu?.VendorDeviceIndex is int;
        var devName = explicitBinding ? singleGpu!.Name : $"Automatic ({vendor} runtime)";
        var singleDevId = explicitBinding ? singleGpu!.VendorDeviceIndex!.Value.ToString() : "auto";

        var legacyArgsStr = string.Join(' ', EncodingPlan.LegacyOriginalPreset(enc, Mode.Fast, false));
        var compatArgsArr = BuildProbeArgs(enc, Mode.Fast, 8, vaapiDevice: null, hardwareDeviceId: singleDevId, EncodingProfileMode.LegacyCompatible);
        var compatArgsStr = string.Join(' ', compatArgsArr);

        // Stage 7 Level 2/3: First run minimal hardware initialization probe (NO preset flags)
        var minArgs = EncodingPlan.MinimalInitArgs(enc, vaapiDevice: null, hardwareDeviceId: singleDevId);
        var minRes = await probeRunner(ffmpegPath, minArgs, perEncoderTimeout, token);
        if (minRes.ExitCode != 0)
        {
            var failStatus = ClassifyFailure(minRes.Stderr, minRes.TimedOut, enc.Family, minimalInitSucceeded: false);
            var diag = new EncoderCommandDiagnostic(ffmpegPath, version, devName, enc.Id, EncodingProfileMode.LegacyCompatible,
                legacyArgsStr, compatArgsStr, string.Join(' ', minArgs), minRes.ExitCode, minRes.Stderr, failStatus.ToString());
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, vendor, devName, singleDevId,
                true, failStatus, false, false, SummarizeError(minRes.Stderr, minRes.TimedOut), now, version,
                false, null, SuggestCorrectiveAction(failStatus, enc.Family, minRes.Stderr),
                MinimalInitVerified: false, LegacyProfileVerified: false, CompatibleProfileVerified: false, LastDiagnostic: diag);
        }

        // Stage 7 Level 4/5: Minimal hardware init SUCCEEDED — now test compatible preset independently!
        var resSingle8 = await probeRunner(ffmpegPath, compatArgsArr, perEncoderTimeout, token);
        if (resSingle8.ExitCode != 0)
        {
            var presetFailStatus = ClassifyFailure(resSingle8.Stderr, resSingle8.TimedOut, enc.Family, minimalInitSucceeded: true);
            var diag = new EncoderCommandDiagnostic(ffmpegPath, version, devName, enc.Id, EncodingProfileMode.LegacyCompatible,
                legacyArgsStr, compatArgsStr, compatArgsStr, resSingle8.ExitCode, resSingle8.Stderr, presetFailStatus.ToString());
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, vendor, devName, singleDevId,
                true, presetFailStatus, false, false, SummarizeError(resSingle8.Stderr, resSingle8.TimedOut), now, version,
                false, null, SuggestCorrectiveAction(presetFailStatus, enc.Family, resSingle8.Stderr),
                MinimalInitVerified: true, LegacyProfileVerified: false, CompatibleProfileVerified: false, LastDiagnostic: diag);
        }

        bool supports10 = false;
        if (EncodingPlan.Supports10Bit(enc))
        {
            var args10 = BuildProbeArgs(enc, Mode.Fast, 10, vaapiDevice: null, hardwareDeviceId: singleDevId);
            var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
            supports10 = res10.ExitCode == 0;
        }

        var okDiag = new EncoderCommandDiagnostic(ffmpegPath, version, devName, enc.Id, EncodingProfileMode.LegacyCompatible,
            legacyArgsStr, compatArgsStr, compatArgsStr, 0, "", "Verified");
        usableDevices.Add(new UsableDeviceOption(singleDevId, devName, vendor, true, supports10));
        return new EncoderCapability(
            enc.Id, enc.Label, enc.Family, vendor, devName, singleDevId,
            true, EncoderVerificationStatus.Available, true, supports10, null, now, version, false, usableDevices, null,
            MinimalInitVerified: true, LegacyProfileVerified: true, CompatibleProfileVerified: true, LastDiagnostic: okDiag);
    }

    private async Task<EncoderCapability> ProbeVaapiEncoderAsync(
        Encoder enc,
        string ffmpegPath,
        string version,
        HardwareEnvironment env,
        CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        var renderGpus = env.Gpus.Where(g => !string.IsNullOrWhiteSpace(g.RenderNode)).ToList();
        if (renderGpus.Count == 0)
        {
            foreach (var node in Tools.VaapiRenderNodes())
                renderGpus.Add(new GpuDeviceInfo("VAAPI", Path.GetFileName(node), null, node, null));
        }

        if (renderGpus.Count == 0)
        {
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, "VAAPI", "No /dev/dri/renderD* device", null,
                true, EncoderVerificationStatus.HardwareNotFound, false, false,
                "No Linux DRM render node (/dev/dri/renderD*) found.", now, version,
                false, null, "Ensure VA-API kernel DRM drivers are loaded and your user belongs to the 'render' or 'video' group.");
        }

        EncoderVerificationStatus lastStatus = EncoderVerificationStatus.UnsupportedCodec;
        string? lastError = null;
        string? lastCorrective = null;
        GpuDeviceInfo? lastGpu = renderGpus[0];

        // Discover and retain ALL usable render nodes (not just the first!)
        var usableNodes = new List<(GpuDeviceInfo Gpu, UsableDeviceOption Option)>();

        foreach (var gpu in renderGpus)
        {
            token.ThrowIfCancellationRequested();
            lastGpu = gpu;
            var dev = gpu.RenderNode!;
            var args8 = BuildProbeArgs(enc, Mode.Fast, 8, vaapiDevice: dev);
            var res8 = await probeRunner(ffmpegPath, args8, perEncoderTimeout, token);

            if (res8.ExitCode == 0)
            {
                bool supports10 = false;
                if (EncodingPlan.Supports10Bit(enc))
                {
                    var args10 = BuildProbeArgs(enc, Mode.Fast, 10, vaapiDevice: dev);
                    var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
                    supports10 = res10.ExitCode == 0;
                }
                usableNodes.Add((gpu, new UsableDeviceOption(dev, gpu.Name, gpu.Vendor, true, supports10)));
            }
            else
            {
                lastStatus = ClassifyFailure(res8.Stderr, res8.TimedOut, enc.Family);
                lastError = SummarizeError(res8.Stderr, res8.TimedOut);
                lastCorrective = SuggestCorrectiveAction(lastStatus, enc.Family, res8.Stderr);
            }
        }

        if (usableNodes.Count > 0)
        {
            var primary = usableNodes[0];
            var allOpts = usableNodes.Select(x => x.Option).ToList();
            var label = usableNodes.Count == 1
                ? $"{primary.Gpu.Vendor} VAAPI • {CodecLabel(enc.Id)} ({Path.GetFileName(primary.Option.DeviceId)})"
                : $"{primary.Gpu.Vendor} VAAPI • {CodecLabel(enc.Id)} ({Path.GetFileName(primary.Option.DeviceId)} +{usableNodes.Count - 1})";

            return new EncoderCapability(
                enc.Id, label, enc.Family, primary.Gpu.Vendor, primary.Gpu.Name, primary.Option.DeviceId,
                true, EncoderVerificationStatus.Available,
                allOpts.Any(d => d.Supports8Bit),
                allOpts.Any(d => d.Supports10Bit),
                null, now, version, false, allOpts, null);
        }

        return new EncoderCapability(
            enc.Id, enc.Label, enc.Family, lastGpu?.Vendor ?? "VAAPI", lastGpu?.Name ?? "VAAPI device", lastGpu?.RenderNode,
            true, lastStatus, false, false, lastError ?? "No VAAPI render node supports this codec.", now, version,
            false, null, lastCorrective);
    }

    public static string[] BuildProbeArgs(Encoder enc, Mode mode, bool highBit, string? vaapiDevice)
        => BuildProbeArgs(enc, mode, highBit ? 10 : 8, vaapiDevice, null, EncodingProfileMode.LegacyCompatible);

    public static string[] BuildProbeArgs(
        Encoder enc,
        Mode mode,
        int bitDepth,
        string? vaapiDevice,
        string? hardwareDeviceId = null,
        EncodingProfileMode profileMode = EncodingProfileMode.LegacyCompatible)
    {
        var preset = EncodingPlan.Preset(enc, mode, bitDepth, profileMode);
        if (enc.Family == "vaapi")
        {
            var uploadFmt = EncodingPlan.VaapiUploadFormat(enc, bitDepth >= 10);
            return
            [
                "-hide_banner", "-v", "error",
                "-vaapi_device", vaapiDevice ?? "",
                "-f", "lavfi", "-i", "color=size=320x240:rate=25",
                "-frames:v", "3",
                "-vf", $"format={uploadFmt},hwupload",
                ..preset,
                "-f", "null", "-"
            ];
        }

        var extraDev = EncodingPlan.BuildHardwareDeviceProbeArgs(enc, hardwareDeviceId);
        return
        [
            "-hide_banner", "-v", "error",
            "-f", "lavfi", "-i", "color=size=320x240:rate=25",
            "-frames:v", "3",
            ..preset,
            ..extraDev,
            "-f", "null", "-"
        ];
    }

    public static EncoderVerificationStatus ClassifyFailure(string stderr, bool timedOut, string family, bool minimalInitSucceeded = false)
    {
        if (timedOut) return EncoderVerificationStatus.TimedOut;
        var lower = (stderr ?? "").ToLowerInvariant();

        if (lower.Contains("permission denied") || lower.Contains("operation not permitted"))
            return EncoderVerificationStatus.PermissionDenied;

        if (lower.Contains("unknown encoder"))
            return EncoderVerificationStatus.NotCompiledIntoFfmpeg;

        // Check NVIDIA driver / SDK version mismatch BEFORE generic "not supported"!
        if (lower.Contains("driver does not support the required nvenc api version") ||
            lower.Contains("minimum required nvidia driver") ||
            lower.Contains("required nvenc api version"))
            return EncoderVerificationStatus.OldDriver;

        if (lower.Contains("cannot load libcuda") || lower.Contains("cannot load nvcuda") ||
            lower.Contains("cannot load nvencodeapi") || lower.Contains("cannot load libnvidia-encode") ||
            lower.Contains("cannot open shared object file") || lower.Contains("error while loading shared libraries"))
            return EncoderVerificationStatus.MissingSharedLibrary;

        if (lower.Contains("rate control") || lower.Contains("vbr_hq") && (lower.Contains("not found") || lower.Contains("invalid") || lower.Contains("deprecated") || lower.Contains("unable to parse")))
            return EncoderVerificationStatus.UnsupportedRateControlMode;

        if (lower.Contains("unrecognized option") || lower.Contains("option not found") || lower.Contains("invalid argument"))
            return EncoderVerificationStatus.InvalidEncoderArgument;

        if (lower.Contains("invalid preset") || lower.Contains("unknown preset") || lower.Contains("preset") && lower.Contains("not supported"))
            return EncoderVerificationStatus.UnsupportedPreset;

        if (lower.Contains("out of memory") || lower.Contains("incompatible client key") || lower.Contains("maximum number of concurrent sessions"))
            return EncoderVerificationStatus.ResourceExhausted;

        if (lower.Contains("10 bit encode not supported") ||
            lower.Contains("10-bit") && lower.Contains("not supported") || lower.Contains("12-bit") && lower.Contains("not supported"))
            return EncoderVerificationStatus.UnsupportedBitDepth;

        if (lower.Contains("unsupported pixel format") || lower.Contains("incompatible pixel format") || lower.Contains("not supported by") && lower.Contains("pix_fmt"))
            return EncoderVerificationStatus.UnsupportedPixelFormat;

        if (lower.Contains("resolution") && (lower.Contains("not supported") || lower.Contains("exceeds")))
            return EncoderVerificationStatus.UnsupportedResolution;

        // If minimal hardware init already succeeded, NEVER misclassify preset failure as HardwareNotFound!
        if (minimalInitSucceeded)
        {
            if (lower.Contains("unsupported profile") || lower.Contains("profile not supported"))
                return EncoderVerificationStatus.UnsupportedProfile;
            return EncoderVerificationStatus.HardwareAvailablePresetIncompatible;
        }

        if (lower.Contains("no capable devices") || lower.Contains("requested gpu") && lower.Contains("not found"))
            return family == "nvenc" ? EncoderVerificationStatus.HardwareNotFound : EncoderVerificationStatus.WrongGpuDevice;

        if (lower.Contains("invalid gpu") || lower.Contains("cannot select device"))
            return EncoderVerificationStatus.WrongGpuDevice;

        if (lower.Contains("mfx") || lower.Contains("onevpl") || lower.Contains("amf") ||
            lower.Contains("failed to initialise vaapi") || lower.Contains("device creation failed") ||
            lower.Contains("cannot open display") || lower.Contains("openencodesessionex failed"))
            return EncoderVerificationStatus.DriverOrRuntimeUnavailable;

        if (lower.Contains("unsupported profile") || lower.Contains("profile not supported"))
            return EncoderVerificationStatus.UnsupportedProfile;

        if (lower.Contains("no usable encoding") || lower.Contains("does not support") ||
            lower.Contains("unsupported") || lower.Contains("not supported"))
            return EncoderVerificationStatus.UnsupportedCodec;

        return EncoderVerificationStatus.HardwareInitializationFailed;
    }

    public static string? SuggestCorrectiveAction(EncoderVerificationStatus status, string family, string? stderr = null)
    {
        if (family == "nvenc" && !string.IsNullOrWhiteSpace(stderr))
        {
            var nv = Isuru.VC.Core.Ffmpeg.FfmpegCompatibilityService.ParseNvidiaError(stderr);
            if (nv != null) return nv.CorrectiveAction;
        }
        return status switch
        {
            EncoderVerificationStatus.OldDriver => "Update your GPU graphics driver, or select a compatible FFmpeg build in Tools & Plugins.",
            EncoderVerificationStatus.MissingSharedLibrary => "Install the required GPU runtime/driver shared library (e.g., NVIDIA driver, Mesa VA-API, or Intel media driver).",
            EncoderVerificationStatus.DriverOrRuntimeUnavailable => family == "qsv"
                ? "Install Intel Media Driver / oneVPL runtime, or use verified VAAPI / CPU encoders instead."
                : "Install or update the GPU media runtime driver for this vendor.",
            EncoderVerificationStatus.PermissionDenied => "Add your Linux user to the 'render' and 'video' groups (e.g. sudo usermod -aG render,video $USER) and re-login.",
            EncoderVerificationStatus.UnsupportedCodec => "This GPU hardware does not support this codec (an older FFmpeg build cannot add missing hardware codecs).",
            EncoderVerificationStatus.UnsupportedBitDepth => "Disable 10-bit/12-bit encoding or use an 8-bit profile.",
            EncoderVerificationStatus.ResourceExhausted => "Close other video encoders/streams using the GPU and retry.",
            EncoderVerificationStatus.TimedOut => "Encoder probe timed out; retry or choose a verified software encoder.",
            _ => null
        };
    }

    public static string SummarizeError(string stderr, bool timedOut)
    {
        if (timedOut) return "Hardware probe timed out.";
        var lines = (stderr ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("Conversion failed", StringComparison.OrdinalIgnoreCase))
            .Take(2);
        var joined = string.Join(" | ", lines);
        return string.IsNullOrWhiteSpace(joined) ? "Encoder initialization failed." : (joined.Length > 260 ? joined[..260] + "…" : joined);
    }

    public static string? ChooseRecommendedEncoder(IReadOnlyList<EncoderCapability> caps)
    {
        string[] preference =
        [
            "hevc_nvenc", "h264_nvenc",
            "hevc_qsv", "h264_qsv",
            "hevc_amf", "h264_amf",
            "hevc_vaapi", "h264_vaapi",
            "libx264", "libx265"
        ];
        foreach (var id in preference)
        {
            if (caps.Any(c => c.EncoderId == id && c.IsUsable))
                return id;
        }
        return caps.FirstOrDefault(c => c.IsUsable)?.EncoderId;
    }

    public static IReadOnlyList<Encoder> FilterUsableEncoders(
        IReadOnlyList<EncoderCapability> caps,
        string format,
        bool require10Bit = false,
        int? requiredBitDepth = null,
        bool includeMandatory10BitIn8BitMode = false)
    {
        int targetBitDepth = requiredBitDepth ?? (require10Bit ? 10 : 8);
        var list = new List<Encoder>();
        foreach (var cap in caps)
        {
            if (!cap.IsUsable) continue;
            var baseEnc = EncodingPlan.AllEncoders.FirstOrDefault(e => e.Id == cap.EncoderId);
            if (baseEnc == null) continue;

            if (targetBitDepth == 12)
            {
                if (!cap.Supports12Bit) continue;
            }
            else if (targetBitDepth == 10)
            {
                if (!cap.Supports10Bit) continue;
            }
            else
            {
                // Ordinary 8-bit mode strictly requires verified 8-bit support;
                // mandatory 10-bit encoders (libvvenc) are excluded unless explicitly requested.
                if (!cap.Supports8Bit && !(includeMandatory10BitIn8BitMode && EncodingPlan.IsMandatory10Bit(baseEnc) && cap.Supports10Bit))
                    continue;
            }

            if (format != "mp3" && !EncodingPlan.Compatible(format, baseEnc)) continue;
            list.Add(baseEnc with { Label = cap.DisplayName });
        }
        return list;
    }

    public static string FormatDiagnosticReport(HardwareProbeReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== {AppConstants.AppName} — Hardware & Encoder Diagnostics ===");
        sb.AppendLine($"Checked At : {report.CheckedAt:u} {(report.FromCache ? "(cached)" : "(fresh probe)")}");
        sb.AppendLine($"OS         : {report.Environment.OperatingSystemName}");
        sb.AppendLine($"FFmpeg     : {report.FfmpegPath ?? "MISSING"}");
        sb.AppendLine($"Version    : {report.FfmpegVersion}");
        sb.AppendLine($"Binary FP  : {report.BinaryFingerprint ?? "N/A"}");
        sb.AppendLine($"Recommended: {report.RecommendedEncoderId ?? "None"}");
        sb.AppendLine();
        sb.AppendLine("--- Detected Graphics Adapters ---");
        if (report.Environment.Gpus.Count == 0)
            sb.AppendLine("  (None detected)");
        else
            foreach (var g in report.Environment.Gpus)
                sb.AppendLine($"  • [{g.Vendor}] {g.Name} | Node: {g.RenderNode ?? "N/A"} | PCI: {g.PciId ?? "N/A"} | Driver: {g.DriverHint ?? "N/A"}");

        sb.AppendLine();
        sb.AppendLine("--- Encoder Probe Matrix ---");
        foreach (var c in report.Capabilities)
        {
            var reason = string.IsNullOrWhiteSpace(c.FailureReason) ? "" : $" — {c.FailureReason}";
            var fix = string.IsNullOrWhiteSpace(c.CorrectiveAction) ? "" : $" [Fix: {c.CorrectiveAction}]";
            var devs = c.UsableDevices is { Count: > 1 } ? $" [{c.UsableDevices.Count} devices]" : "";
            sb.AppendLine($"  • {c.EncoderId,-12} | {c.StatusDisplay,-28} | {c.BitDepthSummary,-18} | {c.DeviceName}{devs}{reason}{fix}");
        }
        return sb.ToString();
    }

    private static string ComputeBinaryFingerprint(string ffmpegPath, string version)
    {
        var active = Tools.GetActiveFfmpegInstallation();
        if (active != null && string.Equals(active.FfmpegPath, ffmpegPath, StringComparison.OrdinalIgnoreCase))
            return active.IdentityFingerprint;

        var ffSha = Isuru.VC.Core.Ffmpeg.FfmpegInstallationService.ComputeFileSha256(ffmpegPath);
        var dir = Path.GetDirectoryName(ffmpegPath) ?? "";
        var probeExe = Path.Combine(dir, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        var fpSha = File.Exists(probeExe) ? Isuru.VC.Core.Ffmpeg.FfmpegInstallationService.ComputeFileSha256(probeExe) : "";
        return $"{ffmpegPath}|{ffSha}|{fpSha}|{version}|schema:{AppConstants.EncoderPresetSchemaVersion}";
    }

    private HardwareProbeReport? TryLoadCache(string ffmpegPath, string version, string envSignature, string binFingerprint)
    {
        try
        {
            if (!File.Exists(cachePath)) return null;
            var json = File.ReadAllText(cachePath);
            var cached = JsonSerializer.Deserialize<HardwareProbeReport>(json, JsonOptions);
            if (cached == null) return null;
            if (cached.SchemaVersion != AppConstants.EncoderPresetSchemaVersion) return null;
            if (!string.Equals(cached.FfmpegPath, ffmpegPath, StringComparison.Ordinal)) return null;
            if (!string.Equals(cached.FfmpegVersion, version, StringComparison.Ordinal)) return null;
            if (!string.Equals(cached.BinaryFingerprint, binFingerprint, StringComparison.Ordinal)) return null;
            if (!string.Equals(cached.Environment.Signature, envSignature, StringComparison.Ordinal)) return null;

            // Do not persist transient failures (timeout / resource exhaustion) for 7 days!
            bool hasTransientFailure = cached.Capabilities.Any(c =>
                c.Status is EncoderVerificationStatus.TimedOut or EncoderVerificationStatus.ResourceExhausted);
            var maxAge = hasTransientFailure ? TimeSpan.FromMinutes(5) : TimeSpan.FromDays(7);
            if (DateTimeOffset.UtcNow - cached.CheckedAt > maxAge) return null;

            return cached with { FromCache = true };
        }
        catch
        {
            return null;
        }
    }

    private void SaveCache(HardwareProbeReport report)
    {
        try
        {
            var dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var tmp = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(report, JsonOptions));
            File.Move(tmp, cachePath, overwrite: true);
        }
        catch { }
    }

    private static string VendorForFamily(string family) => family switch
    {
        "nvenc" => "NVIDIA",
        "amf" => "AMD",
        "qsv" => "Intel",
        "vaapi" => "VAAPI",
        _ => "CPU"
    };

    private static string CodecLabel(string encoderId) => encoderId switch
    {
        var s when s.StartsWith("h264_", StringComparison.Ordinal) => "H.264",
        var s when s.StartsWith("hevc_", StringComparison.Ordinal) => "HEVC",
        var s when s.StartsWith("av1_", StringComparison.Ordinal) => "AV1",
        _ => encoderId
    };

    private static async Task<string> DefaultGetVersionAsync(string ffmpegPath, CancellationToken token)
    {
        var res = await DefaultRunProbeAsync(ffmpegPath, ["-version"], TimeSpan.FromSeconds(5), token);
        var first = res.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(first) ? "unknown" : first;
    }

    private static async Task<HashSet<string>> DefaultListEncodersAsync(string ffmpegPath, CancellationToken token)
    {
        var res = await DefaultRunProbeAsync(ffmpegPath, ["-hide_banner", "-encoders"], TimeSpan.FromSeconds(10), token);
        if (res.ExitCode != 0) return new HashSet<string>(StringComparer.Ordinal);
        return System.Text.RegularExpressions.Regex.Matches(res.Stdout, @"(?m)^\s*V\S{5}\s+(\S+)")
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr, bool TimedOut)> DefaultRunProbeAsync(
        string ffmpegPath,
        string[] args,
        TimeSpan timeout,
        CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            using var p = new Process { StartInfo = Tools.StartInfo(ffmpegPath, args) };
            p.Start();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var reg = cts.Token.Register(() => Tools.Kill(p));
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await stdout, await stderr, false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (-1, "", "Probe timed out.", true);
        }
    }
}
