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
    private readonly bool useRealOutputBitDepthVerification;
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
        this.useRealOutputBitDepthVerification = probeRunner == null;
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

    public void InvalidateCache()
    {
        try
        {
            if (File.Exists(cachePath))
                File.Delete(cachePath);
        }
        catch { }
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
            var notCompiledFix = enc.Family == "amf" && env.OperatingSystemName.Equals("Linux", StringComparison.OrdinalIgnoreCase) && env.HasAmdGpu
                ? "AMD AMF is a proprietary AMF-SDK encoder not compiled into this Linux FFmpeg build. Use the verified AMD VAAPI encoder (/dev/dri/renderD*) on Linux instead."
                : null;
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, vendor, "Not available", null,
                false, EncoderVerificationStatus.NotCompiledIntoFfmpeg, false, false,
                $"Encoder '{enc.Id}' is not compiled into this FFmpeg build.", now, version,
                CorrectiveAction: notCompiledFix);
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
        bool legacyVerified = false;
        bool compatVerified = false;
        var modeResults = new List<ProfileCapabilityResult>();
        string? failReason = null;
        string? corrective = null;
        string? warning = null;
        EncoderVerificationStatus status = EncoderVerificationStatus.Available;

        if (!isVvcOnly10)
        {
            // Verify LegacyOriginal across Compress, Fast, and Quality (not just Compress!) so LegacyProfileVerified is 100% accurate.
            int legPassed = 0;
            var legFailedModes = new List<Mode>();
            foreach (var m in new[] { Mode.Compress, Mode.Fast, Mode.Quality })
            {
                var legArgs = BuildProbeArgs(enc, m, 8, null, null, EncodingProfileMode.LegacyOriginal);
                var legRes = await probeRunner(ffmpegPath, legArgs, perEncoderTimeout, token);
                if (legRes.ExitCode == 0)
                {
                    legPassed++;
                    supports8 = true;
                    modeResults.Add(new ProfileCapabilityResult(m, 8, "cpu", true, EncoderVerificationStatus.Available, null, EncodingProfileMode.LegacyOriginal, string.Join(' ', legArgs)));
                }
                else
                {
                    legFailedModes.Add(m);
                    modeResults.Add(new ProfileCapabilityResult(m, 8, "cpu", false, ClassifyFailure(legRes.Stderr, legRes.TimedOut, enc.Family, true), SummarizeError(legRes.Stderr, legRes.TimedOut), EncodingProfileMode.LegacyOriginal, string.Join(' ', legArgs)));
                }
            }
            legacyVerified = legPassed == 3;
            if (legPassed > 0 && legFailedModes.Count > 0)
                warning = $"Legacy Original failed on {string.Join(", ", legFailedModes)}; verified Legacy Compatible fallback will be used for those mode(s).";

            var args8 = BuildProbeArgs(enc, Mode.Fast, 8, null, null, EncodingProfileMode.LegacyCompatible);
            var res8 = await probeRunner(ffmpegPath, args8, perEncoderTimeout, token);
            if (res8.ExitCode == 0)
            {
                compatVerified = true;
                supports8 = true;
                modeResults.Add(new ProfileCapabilityResult(Mode.Fast, 8, "cpu", true, EncoderVerificationStatus.Available, null, EncodingProfileMode.LegacyCompatible, string.Join(' ', args8)));
            }
            else if (!supports8)
            {
                status = ClassifyFailure(res8.Stderr, res8.TimedOut, enc.Family);
                failReason = SummarizeError(res8.Stderr, res8.TimedOut);
                corrective = SuggestCorrectiveAction(status, enc.Family);
            }
        }

        if (EncodingPlan.Supports10Bit(enc) && (supports8 || isVvcOnly10))
        {
            var args10 = BuildProbeArgs(enc, Mode.Fast, 10, null, null, EncodingProfileMode.LegacyCompatible);
            var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
            if (res10.ExitCode == 0)
            {
                bool verified10 = true;
                if (useRealOutputBitDepthVerification)
                {
                    var outVer10 = await VerifyOutputBitDepthWithFfprobeAsync(ffmpegPath, args10, 10, ContainerForEncoder(enc), perEncoderTimeout, token);
                    verified10 = outVer10.Ok;
                    if (!outVer10.Ok && !string.IsNullOrWhiteSpace(outVer10.Reason))
                        warning = string.IsNullOrWhiteSpace(warning) ? outVer10.Reason : $"{warning} {outVer10.Reason}";
                }

                if (verified10)
                {
                    supports10 = true;
                    compatVerified = true;
                    if (isVvcOnly10)
                    {
                        var legVvc = BuildProbeArgs(enc, Mode.Fast, 10, null, null, EncodingProfileMode.LegacyOriginal);
                        var rLegVvc = await probeRunner(ffmpegPath, legVvc, perEncoderTimeout, token);
                        legacyVerified = rLegVvc.ExitCode == 0;
                    }
                }
                else if (isVvcOnly10)
                {
                    status = EncoderVerificationStatus.UnsupportedBitDepth;
                    failReason = warning ?? "10-bit output verification failed.";
                }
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
            var args12 = BuildProbeArgs(enc, Mode.Fast, 12, null, null, EncodingProfileMode.LegacyCompatible);
            var res12 = await probeRunner(ffmpegPath, args12, perEncoderTimeout, token);
            if (res12.ExitCode == 0)
            {
                if (useRealOutputBitDepthVerification)
                {
                    var outVer12 = await VerifyOutputBitDepthWithFfprobeAsync(ffmpegPath, args12, 12, ContainerForEncoder(enc), perEncoderTimeout, token);
                    supports12 = outVer12.Ok;
                    if (!outVer12.Ok && !string.IsNullOrWhiteSpace(outVer12.Reason))
                        warning = string.IsNullOrWhiteSpace(warning) ? outVer12.Reason : $"{warning} {outVer12.Reason}";
                }
                else
                {
                    supports12 = true;
                }
            }
        }

        if (supports8 || supports10 || supports12)
        {
            status = EncoderVerificationStatus.Available;
            failReason = null;
            corrective = null;
        }

        var preferredProfile = legacyVerified ? EncodingProfileMode.LegacyOriginal : EncodingProfileMode.LegacyCompatible;
        var display = isVvcOnly10 ? $"{enc.Label} (10-bit only)" : enc.Label;
        return new EncoderCapability(
            enc.Id, display, enc.Family, "CPU", "System Processor", "cpu",
            true, status, supports8, supports10, failReason, now, version,
            supports12, [new UsableDeviceOption("cpu", "System Processor", "CPU", supports8, supports10, supports12)], corrective,
            MinimalInitVerified: supports8 || supports10,
            LegacyProfileVerified: legacyVerified,
            CompatibleProfileVerified: compatVerified,
            LastDiagnostic: null,
            ModeResults: modeResults,
            PreferredVerifiedProfile: preferredProfile,
            ProfileCompatibilityWarning: warning);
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

        // Build per-device candidate list:
        // - Multi-GPU NVENC: explicit -gpu 0, -gpu 1, ...
        // - Linux Intel QSV: explicit Intel /dev/dri/renderD* node(s) so AMD render nodes are NEVER selected!
        // - Windows/single-device AMF & QSV without explicit render node: honest Automatic (vendor runtime)
        var targetDevices = new List<(string DeviceId, string DeviceName)>();
        if (enc.Family == "nvenc" && matchingGpus.Count > 1)
        {
            for (int i = 0; i < matchingGpus.Count; i++)
                targetDevices.Add(((matchingGpus[i].VendorDeviceIndex ?? i).ToString(), matchingGpus[i].Name));
        }
        else if (enc.Family == "qsv" && OperatingSystem.IsLinux())
        {
            var intelNodes = matchingGpus.Where(g => !string.IsNullOrWhiteSpace(g.RenderNode)).ToList();
            if (intelNodes.Count > 0)
            {
                foreach (var g in intelNodes)
                    targetDevices.Add((g.RenderNode!, g.Name));
            }
            else
            {
                targetDevices.Add(("auto", $"Automatic ({vendor} runtime)"));
            }
        }
        else
        {
            var singleGpu = matchingGpus.FirstOrDefault();
            bool explicitBinding = enc.Family == "nvenc" && singleGpu?.VendorDeviceIndex is int;
            var devName = explicitBinding ? singleGpu!.Name : $"Automatic ({vendor} runtime)";
            var singleDevId = explicitBinding ? singleGpu!.VendorDeviceIndex!.Value.ToString() : "auto";
            targetDevices.Add((singleDevId, devName));
        }

        var usableDevices = new List<UsableDeviceOption>();
        var allModeResults = new List<ProfileCapabilityResult>();
        bool anyMinimalOk = false;
        bool anyLegacyOk = false;
        bool anyCompatOk = false;
        EncoderVerificationStatus lastStatus = EncoderVerificationStatus.ProbeFailed;
        string? lastError = null;
        string? lastCorrective = null;
        EncoderCommandDiagnostic? lastDiag = null;
        var warnings = new List<string>();

        foreach (var (devId, devName) in targetDevices)
        {
            token.ThrowIfCancellationRequested();

            // Layer 4: Minimal hardware initialization probe (NO preset/rate-control flags).
            // Try documented primary pixel format first, then fallback pixel format if pixel-format rejected.
            var minArgs = EncodingPlan.MinimalInitArgs(enc, vaapiDevice: null, hardwareDeviceId: devId);
            var minRes = await probeRunner(ffmpegPath, minArgs, perEncoderTimeout, token);
            if (minRes.ExitCode != 0 && ClassifyFailure(minRes.Stderr, minRes.TimedOut, enc.Family, false) == EncoderVerificationStatus.UnsupportedPixelFormat)
            {
                var altPix = enc.Family == "qsv" ? "yuv420p" : "nv12";
                var altMinArgs = EncodingPlan.MinimalInitArgs(enc, vaapiDevice: null, hardwareDeviceId: devId, pixelFormatOverride: altPix);
                var altMinRes = await probeRunner(ffmpegPath, altMinArgs, perEncoderTimeout, token);
                if (altMinRes.ExitCode == 0)
                {
                    minArgs = altMinArgs;
                    minRes = altMinRes;
                }
            }

            if (minRes.ExitCode != 0)
            {
                var failStatus = ClassifyFailure(minRes.Stderr, minRes.TimedOut, enc.Family, minimalInitSucceeded: false);
                lastStatus = failStatus;
                lastError = SummarizeError(minRes.Stderr, minRes.TimedOut);
                lastCorrective = SuggestCorrectiveAction(failStatus, enc.Family, minRes.Stderr);
                lastDiag = new EncoderCommandDiagnostic(
                    ffmpegPath, version, devName, enc.Id, EncodingProfileMode.LegacyOriginal,
                    string.Join(' ', EncodingPlan.LegacyOriginalPreset(enc, Mode.Compress, false)),
                    string.Join(' ', BuildProbeArgs(enc, Mode.Compress, 8, null, devId, EncodingProfileMode.LegacyCompatible)),
                    string.Join(' ', minArgs), minRes.ExitCode, minRes.Stderr, failStatus.ToString());
                continue;
            }

            anyMinimalOk = true;

            // Layers 5, 6, 7: ACTUALLY EXECUTE LegacyOriginal for Compress, Fast, and Quality independently!
            // Confirmed Bug A fix: LegacyProfileVerified is ONLY set true when an actual LegacyOriginal command exits 0!
            bool devLegacyAny = false;
            bool devCompatAny = false;
            var failedLegacyModes = new List<Mode>();
            var failedAllModes = new List<Mode>();
            string? firstWorkingCmd = null;
            EncodingProfileMode firstWorkingProfile = EncodingProfileMode.LegacyOriginal;

            foreach (var mode in new[] { Mode.Compress, Mode.Fast, Mode.Quality })
            {
                token.ThrowIfCancellationRequested();
                var legArgs = BuildProbeArgs(enc, mode, 8, vaapiDevice: null, hardwareDeviceId: devId, EncodingProfileMode.LegacyOriginal);
                var legRes = await probeRunner(ffmpegPath, legArgs, perEncoderTimeout, token);
                if (legRes.ExitCode == 0)
                {
                    devLegacyAny = true;
                    anyLegacyOk = true;
                    firstWorkingCmd ??= string.Join(' ', legArgs);
                    allModeResults.Add(new ProfileCapabilityResult(mode, 8, devId, true, EncoderVerificationStatus.Available, null, EncodingProfileMode.LegacyOriginal, string.Join(' ', legArgs)));
                }
                else
                {
                    failedLegacyModes.Add(mode);
                    var legFailStatus = ClassifyFailure(legRes.Stderr, legRes.TimedOut, enc.Family, minimalInitSucceeded: true);
                    allModeResults.Add(new ProfileCapabilityResult(mode, 8, devId, false, legFailStatus, SummarizeError(legRes.Stderr, legRes.TimedOut), EncodingProfileMode.LegacyOriginal, string.Join(' ', legArgs)));

                    // Layer 8: Execute LegacyCompatible fallback for modes where LegacyOriginal failed
                    var compArgs = BuildProbeArgs(enc, mode, 8, vaapiDevice: null, hardwareDeviceId: devId, EncodingProfileMode.LegacyCompatible);
                    var compRes = await probeRunner(ffmpegPath, compArgs, perEncoderTimeout, token);
                    if (compRes.ExitCode == 0)
                    {
                        devCompatAny = true;
                        anyCompatOk = true;
                        if (firstWorkingCmd == null)
                        {
                            firstWorkingCmd = string.Join(' ', compArgs);
                            firstWorkingProfile = EncodingProfileMode.LegacyCompatible;
                        }
                        allModeResults.Add(new ProfileCapabilityResult(mode, 8, devId, true, EncoderVerificationStatus.Available, null, EncodingProfileMode.LegacyCompatible, string.Join(' ', compArgs)));
                    }
                    else
                    {
                        failedAllModes.Add(mode);
                        var compFailStatus = ClassifyFailure(compRes.Stderr, compRes.TimedOut, enc.Family, minimalInitSucceeded: true);
                        lastStatus = compFailStatus;
                        lastError = SummarizeError(compRes.Stderr, compRes.TimedOut);
                        lastCorrective = SuggestCorrectiveAction(compFailStatus, enc.Family, compRes.Stderr);
                        allModeResults.Add(new ProfileCapabilityResult(mode, 8, devId, false, compFailStatus, lastError, EncodingProfileMode.LegacyCompatible, string.Join(' ', compArgs)));
                        lastDiag = new EncoderCommandDiagnostic(
                            ffmpegPath, version, devName, enc.Id, EncodingProfileMode.LegacyCompatible,
                            string.Join(' ', legArgs), string.Join(' ', compArgs), string.Join(' ', compArgs),
                            compRes.ExitCode, compRes.Stderr, compFailStatus.ToString());
                    }
                }
            }

            // If all LegacyOriginal modes passed, also run one quick LegacyCompatible verification on Mode.Fast so CompatibleProfileVerified is measured accurately
            if (devLegacyAny && !devCompatAny)
            {
                var compCheckArgs = BuildProbeArgs(enc, Mode.Fast, 8, null, devId, EncodingProfileMode.LegacyCompatible);
                var compCheckRes = await probeRunner(ffmpegPath, compCheckArgs, perEncoderTimeout, token);
                if (compCheckRes.ExitCode == 0)
                {
                    devCompatAny = true;
                    anyCompatOk = true;
                }
            }

            if (devLegacyAny || devCompatAny)
            {
                // Layer 9: Verify 10-bit separately per device using the verified profile + real ffprobe bit-depth check
                bool supports10 = false;
                if (EncodingPlan.Supports10Bit(enc))
                {
                    var pref10 = devLegacyAny ? EncodingProfileMode.LegacyOriginal : EncodingProfileMode.LegacyCompatible;
                    var args10 = BuildProbeArgs(enc, Mode.Fast, 10, vaapiDevice: null, hardwareDeviceId: devId, pref10);
                    var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
                    if (res10.ExitCode != 0 && pref10 == EncodingProfileMode.LegacyOriginal)
                    {
                        args10 = BuildProbeArgs(enc, Mode.Fast, 10, vaapiDevice: null, hardwareDeviceId: devId, EncodingProfileMode.LegacyCompatible);
                        res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
                    }
                    if (res10.ExitCode == 0)
                    {
                        if (useRealOutputBitDepthVerification)
                        {
                            var outVer = await VerifyOutputBitDepthWithFfprobeAsync(ffmpegPath, args10, 10, ContainerForEncoder(enc), perEncoderTimeout, token);
                            supports10 = outVer.Ok;
                            if (!outVer.Ok && !string.IsNullOrWhiteSpace(outVer.Reason))
                                warnings.Add($"{devName}: {outVer.Reason}");
                        }
                        else
                        {
                            supports10 = true;
                        }
                    }
                }

                usableDevices.Add(new UsableDeviceOption(devId, devName, vendor, true, supports10));

                if (failedAllModes.Count > 0)
                    warnings.Add($"Mode(s) {string.Join(", ", failedAllModes)} failed; other mode(s) verified and available.");
                else if (failedLegacyModes.Count > 0 && devCompatAny)
                    warnings.Add($"Legacy Original failed on {string.Join(", ", failedLegacyModes)}; verified Legacy Compatible fallback available.");

                var legSample = string.Join(' ', EncodingPlan.LegacyOriginalPreset(enc, Mode.Compress, false));
                var compSample = string.Join(' ', BuildProbeArgs(enc, Mode.Compress, 8, null, devId, EncodingProfileMode.LegacyCompatible));
                lastDiag = new EncoderCommandDiagnostic(
                    ffmpegPath, version, devName, enc.Id, firstWorkingProfile,
                    legSample, compSample, firstWorkingCmd ?? legSample, 0, "", "Verified");
            }
        }

        if (usableDevices.Count > 0)
        {
            var primary = usableDevices[0];
            var preferredProfile = anyLegacyOk ? EncodingProfileMode.LegacyOriginal : EncodingProfileMode.LegacyCompatible;
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, vendor, primary.DeviceName, primary.DeviceId,
                true, EncoderVerificationStatus.Available,
                usableDevices.Any(d => d.Supports8Bit),
                usableDevices.Any(d => d.Supports10Bit),
                null, now, version, false, usableDevices, null,
                MinimalInitVerified: anyMinimalOk,
                LegacyProfileVerified: anyLegacyOk,
                CompatibleProfileVerified: anyCompatOk,
                LastDiagnostic: lastDiag,
                ModeResults: allModeResults,
                PreferredVerifiedProfile: preferredProfile,
                ProfileCompatibilityWarning: warnings.Count > 0 ? string.Join(" ", warnings) : null);
        }

        var fallbackTarget = targetDevices[0];
        return new EncoderCapability(
            enc.Id, enc.Label, enc.Family, vendor, fallbackTarget.DeviceName, fallbackTarget.DeviceId,
            true, lastStatus, false, false, lastError, now, version, false, null, lastCorrective,
            MinimalInitVerified: anyMinimalOk,
            LegacyProfileVerified: false,
            CompatibleProfileVerified: false,
            LastDiagnostic: lastDiag,
            ModeResults: allModeResults);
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
                false, null, "Ensure VA-API kernel DRM drivers are loaded and your user has read/write access to /dev/dri/renderD*.");
        }

        EncoderVerificationStatus lastStatus = EncoderVerificationStatus.UnsupportedCodec;
        string? lastError = null;
        string? lastCorrective = null;
        GpuDeviceInfo? lastGpu = renderGpus[0];
        EncoderCommandDiagnostic? lastDiag = null;
        var modeResults = new List<ProfileCapabilityResult>();
        var warnings = new List<string>();
        bool anyMinimalOk = false;

        // Discover and retain ALL usable render nodes independently (never assume renderD128=Intel or renderD129=AMD!)
        var usableNodes = new List<(GpuDeviceInfo Gpu, UsableDeviceOption Option, string VerifiedCmd)>();

        foreach (var gpu in renderGpus)
        {
            token.ThrowIfCancellationRequested();
            lastGpu = gpu;
            var dev = gpu.RenderNode!;

            // Stage 7.3 Step 1: Minimal VAAPI probe FIRST (-vaapi_device DEVICE -vf format=nv12,hwupload -c:v <enc> -f null -)
            // NEVER bundle -rc_mode CQP -qp into the basic hardware availability check!
            var minArgs = EncodingPlan.MinimalInitArgs(enc, vaapiDevice: dev);
            var minRes = await probeRunner(ffmpegPath, minArgs, perEncoderTimeout, token);

            if (minRes.ExitCode != 0)
            {
                lastStatus = ClassifyFailure(minRes.Stderr, minRes.TimedOut, enc.Family, minimalInitSucceeded: false);
                lastError = SummarizeError(minRes.Stderr, minRes.TimedOut);
                lastCorrective = SuggestCorrectiveAction(lastStatus, enc.Family, minRes.Stderr);
                lastDiag = new EncoderCommandDiagnostic(
                    ffmpegPath, version, $"{gpu.Vendor} • {gpu.Name} ({Path.GetFileName(dev)})", enc.Id,
                    EncodingProfileMode.LegacyCompatible, string.Join(' ', minArgs), string.Join(' ', minArgs),
                    string.Join(' ', minArgs), minRes.ExitCode, minRes.Stderr, lastStatus.ToString());
                continue;
            }

            anyMinimalOk = true;

            // Stage 7.3 Step 2: Test CQP rate-control across ALL 3 modes (Compress, Fast, Quality) per render node!
            // If CQP fails on a device/driver, keep the encoder usable with minimal/auto VAAPI RC!
            int cqpPassed = 0;
            string? firstCqpCmd = null;
            foreach (var m in new[] { Mode.Compress, Mode.Fast, Mode.Quality })
            {
                var cqpArgs = BuildProbeArgs(enc, m, 8, vaapiDevice: dev, null, EncodingProfileMode.LegacyCompatible);
                var cqpRes = await probeRunner(ffmpegPath, cqpArgs, perEncoderTimeout, token);
                if (cqpRes.ExitCode == 0)
                {
                    cqpPassed++;
                    firstCqpCmd ??= string.Join(' ', cqpArgs);
                    modeResults.Add(new ProfileCapabilityResult(m, 8, dev, true, EncoderVerificationStatus.Available, null, EncodingProfileMode.LegacyCompatible, string.Join(' ', cqpArgs)));
                }
                else
                {
                    modeResults.Add(new ProfileCapabilityResult(m, 8, dev, false, ClassifyFailure(cqpRes.Stderr, cqpRes.TimedOut, enc.Family, true), SummarizeError(cqpRes.Stderr, cqpRes.TimedOut), EncodingProfileMode.LegacyCompatible, string.Join(' ', cqpArgs)));
                }
            }

            bool cqpOk = cqpPassed == 3;
            if (!cqpOk)
            {
                warnings.Add($"{gpu.Vendor} ({Path.GetFileName(dev)}): CQP rate-control not supported across all modes; using verified default VAAPI rate control.");
                modeResults.Add(new ProfileCapabilityResult(Mode.Compress, 8, dev, true, EncoderVerificationStatus.Available, "CQP unsupported; minimal VAAPI RC verified.", EncodingProfileMode.LegacyCompatible, string.Join(' ', minArgs)));
            }

            // Stage 7.3 Step 3: Probe 10-bit (p010le) independently per render node + real ffprobe bit-depth check!
            bool supports10 = false;
            if (EncodingPlan.Supports10Bit(enc))
            {
                var args10 = cqpOk
                    ? BuildProbeArgs(enc, Mode.Fast, 10, vaapiDevice: dev, null, EncodingProfileMode.LegacyCompatible)
                    : EncodingPlan.MinimalInitArgs(enc, vaapiDevice: dev, pixelFormatOverride: "p010le");
                var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
                if (res10.ExitCode != 0 && cqpOk)
                {
                    args10 = EncodingPlan.MinimalInitArgs(enc, vaapiDevice: dev, pixelFormatOverride: "p010le");
                    res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
                }
                if (res10.ExitCode == 0)
                {
                    if (useRealOutputBitDepthVerification)
                    {
                        var outVer = await VerifyOutputBitDepthWithFfprobeAsync(ffmpegPath, args10, 10, ContainerForEncoder(enc), perEncoderTimeout, token);
                        supports10 = outVer.Ok;
                        if (!outVer.Ok && !string.IsNullOrWhiteSpace(outVer.Reason))
                            warnings.Add($"{gpu.Vendor} ({Path.GetFileName(dev)}): {outVer.Reason}");
                    }
                    else
                    {
                        supports10 = true;
                    }
                }
            }

            var verifiedCmd = cqpOk && firstCqpCmd != null ? firstCqpCmd : string.Join(' ', minArgs);
            usableNodes.Add((gpu, new UsableDeviceOption(dev, gpu.Name, gpu.Vendor, true, supports10, false, SupportsCqp: cqpOk), verifiedCmd));
        }

        if (usableNodes.Count > 0)
        {
            var primary = usableNodes[0];
            var allOpts = usableNodes.Select(x => x.Option).ToList();
            var distinctVendors = usableNodes.Select(x => x.Gpu.Vendor).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var vendorHeader = distinctVendors.Count > 1 ? string.Join(" & ", distinctVendors) : primary.Gpu.Vendor;
            var label = usableNodes.Count == 1
                ? $"{primary.Gpu.Vendor} VAAPI • {CodecLabel(enc.Id)} ({Path.GetFileName(primary.Option.DeviceId)})"
                : $"{vendorHeader} VAAPI • {CodecLabel(enc.Id)} ({usableNodes.Count} GPUs)";

            // Show ALL verified GPUs clearly in DeviceName and combined diagnostic report (never hide AMD behind Intel!)
            var combinedDevices = string.Join("  +  ", usableNodes.Select(x => $"{x.Gpu.Vendor} ({Path.GetFileName(x.Option.DeviceId)}, {(x.Option.Supports10Bit ? "8/10-bit" : "8-bit")})"));
            var combinedCmds = string.Join(Environment.NewLine, usableNodes.Select(x => $"[{x.Gpu.Vendor} {Path.GetFileName(x.Option.DeviceId)}] {x.VerifiedCmd}"));
            lastDiag = new EncoderCommandDiagnostic(
                ffmpegPath, version, combinedDevices, enc.Id,
                EncodingProfileMode.LegacyCompatible,
                "N/A (Linux VAAPI encoder — uses verified VAAPI CQP/auto rate control)",
                combinedCmds,
                primary.VerifiedCmd,
                0, "", "Verified");

            return new EncoderCapability(
                enc.Id, label, enc.Family, vendorHeader, combinedDevices, primary.Option.DeviceId,
                true, EncoderVerificationStatus.Available,
                allOpts.Any(d => d.Supports8Bit),
                allOpts.Any(d => d.Supports10Bit),
                null, now, version, false, allOpts, null,
                MinimalInitVerified: anyMinimalOk,
                LegacyProfileVerified: false,
                CompatibleProfileVerified: true,
                LastDiagnostic: lastDiag,
                ModeResults: modeResults,
                PreferredVerifiedProfile: EncodingProfileMode.LegacyCompatible,
                ProfileCompatibilityWarning: warnings.Count > 0 ? string.Join(" ", warnings) : null);
        }

        return new EncoderCapability(
            enc.Id, enc.Label, enc.Family, lastGpu?.Vendor ?? "VAAPI", lastGpu?.Name ?? "VAAPI device", lastGpu?.RenderNode,
            true, lastStatus, false, false, lastError ?? "No VAAPI render node supports this codec.", now, version,
            false, null, lastCorrective,
            MinimalInitVerified: anyMinimalOk,
            LegacyProfileVerified: false,
            CompatibleProfileVerified: false,
            LastDiagnostic: lastDiag,
            ModeResults: modeResults);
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
        var initArgs = EncodingPlan.BuildHardwareInitArgs(enc, vaapiDevice, hardwareDeviceId);
        if (enc.Family == "vaapi")
        {
            var uploadFmt = EncodingPlan.VaapiUploadFormat(enc, bitDepth >= 10);
            return
            [
                "-hide_banner", "-v", "error",
                ..initArgs,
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
            ..initArgs,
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

    private static string ContainerForEncoder(Encoder enc) => enc.Id switch
    {
        "libvpx-vp9" => "webm",
        "libaom-av1" or "libsvtav1" or "av1_nvenc" or "av1_amf" or "av1_qsv" or "av1_vaapi" => "mkv",
        _ => "mkv"
    };

    /// <summary>
    /// Stage 13: Encodes a tiny real output file and inspects it with ffprobe to confirm the
    /// actual emitted codec, pixel format, bit depth, dimensions, and frame count match expectations.
    /// Prevents silent bit-depth downconversion (e.g. requesting 12-bit yuv420p12le and getting yuv420p10le).
    /// </summary>
    public static async Task<(bool Ok, int ActualBitDepth, string PixelFormat, string CodecName, string? Reason)>
        VerifyOutputBitDepthWithFfprobeAsync(
            string ffmpegPath,
            string[] probeArgs,
            int expectedBitDepth,
            string containerExt,
            TimeSpan timeout,
            CancellationToken token)
    {
        var dir = Path.GetDirectoryName(ffmpegPath) ?? "";
        var ffprobePath = Path.Combine(dir, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(ffprobePath))
            return (true, expectedBitDepth, "unprobed", "", null);

        var tempDir = Path.Combine(Path.GetTempPath(), "isuru-bitdepth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var outFile = Path.Combine(tempDir, "out." + containerExt.TrimStart('.'));
            var argsList = probeArgs.ToList();
            // Replace trailing "-f null -" with real file output
            if (argsList.Count >= 3 && argsList[^3] == "-f" && argsList[^2] == "null" && argsList[^1] == "-")
            {
                argsList.RemoveRange(argsList.Count - 3, 3);
            }
            argsList.Insert(0, "-y");
            argsList.Add(outFile);

            var encRes = await DefaultRunProbeAsync(ffmpegPath, argsList.ToArray(), timeout, token);
            if (encRes.ExitCode != 0 || !File.Exists(outFile) || new FileInfo(outFile).Length == 0)
            {
                return (false, 0, "", "",
                    $"Real {expectedBitDepth}-bit file encode failed: {SummarizeError(encRes.Stderr, encRes.TimedOut)}");
            }

            var fpRes = await DefaultRunProbeAsync(
                ffprobePath,
                [
                    "-v", "error",
                    "-select_streams", "v:0",
                    "-show_entries", "stream=codec_name,pix_fmt,bits_per_raw_sample,width,height,nb_read_frames",
                    "-count_frames",
                    "-show_entries", "format=duration",
                    "-of", "json",
                    outFile
                ],
                TimeSpan.FromSeconds(10),
                token);

            if (fpRes.ExitCode != 0 || string.IsNullOrWhiteSpace(fpRes.Stdout))
                return (false, 0, "", "", $"ffprobe inspection failed on {expectedBitDepth}-bit output file.");

            return ParseFfprobeBitDepthInspection(fpRes.Stdout, expectedBitDepth);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    public static (bool Ok, int ActualBitDepth, string PixelFormat, string CodecName, string? Reason)
        ParseFfprobeBitDepthInspection(string ffprobeJson, int expectedBitDepth)
    {
        try
        {
            using var doc = JsonDocument.Parse(ffprobeJson);
            if (!doc.RootElement.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array || streams.GetArrayLength() == 0)
                return (false, 0, "", "", "ffprobe returned no video streams.");

            var st = streams[0];
            var codec = st.TryGetProperty("codec_name", out var cp) ? (cp.GetString() ?? "") : "";
            var pixFmt = st.TryGetProperty("pix_fmt", out var pf) ? (pf.GetString() ?? "") : "";
            int width = st.TryGetProperty("width", out var wp) && wp.TryGetInt32(out var w) ? w : 0;
            int height = st.TryGetProperty("height", out var hp) && hp.TryGetInt32(out var h) ? h : 0;
            int frames = 0;
            if (st.TryGetProperty("nb_read_frames", out var fp))
            {
                if (fp.ValueKind == JsonValueKind.String) int.TryParse(fp.GetString(), out frames);
                else if (fp.ValueKind == JsonValueKind.Number) fp.TryGetInt32(out frames);
            }
            double duration = 0;
            if (doc.RootElement.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var durProp) &&
                durProp.ValueKind == JsonValueKind.String)
            {
                double.TryParse(durProp.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out duration);
            }

            if (width <= 0 || height <= 0 || (frames <= 0 && duration <= 0))
                return (false, 0, pixFmt, codec, $"ffprobe reported invalid stream geometry/frames ({width}x{height}, frames={frames}, dur={duration:0.###}).");

            int actualBits = InferBitDepthFromFfprobeStream(pixFmt,
                st.TryGetProperty("bits_per_raw_sample", out var bps) ? bps.GetString() : null);

            if (actualBits != expectedBitDepth)
            {
                return (false, actualBits, pixFmt, codec,
                    $"Requested {expectedBitDepth}-bit output was actually encoded as {actualBits}-bit (codec={codec}, pix_fmt={pixFmt}).");
            }

            return (true, actualBits, pixFmt, codec, null);
        }
        catch (Exception ex)
        {
            return (false, 0, "", "", $"Failed to parse ffprobe bit-depth JSON: {ex.Message}");
        }
    }

    public static int InferBitDepthFromFfprobeStream(string? pixFmt, string? bitsPerRawSample)
    {
        var p = (pixFmt ?? "").Trim().ToLowerInvariant();
        if (p.Contains("12le") || p.Contains("12be") || p.Contains("p012") || p.Contains("12p"))
            return 12;
        if (p.Contains("10le") || p.Contains("10be") || p.Contains("p010") || p.Contains("10p"))
            return 10;
        if (int.TryParse(bitsPerRawSample?.Trim(), out var parsed) && parsed is 8 or 10 or 12 or 16)
            return parsed;
        return !string.IsNullOrEmpty(p) ? 8 : 0;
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
            var probeDir = Path.GetDirectoryName(ffmpegPath) ?? "";
            var siblingProbe = Path.Combine(probeDir, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
            using var p = new Process
            {
                StartInfo = Tools.StartInfo(ffmpegPath, args, explicitFfmpegPath: ffmpegPath, explicitFfprobePath: File.Exists(siblingProbe) ? siblingProbe : null)
            };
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
