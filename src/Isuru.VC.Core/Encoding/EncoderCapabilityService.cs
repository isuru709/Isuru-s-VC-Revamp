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

        if (!forceRefresh && TryLoadCache(ffmpegPath, version, env.Signature) is { } cached)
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
        var report = new HardwareProbeReport(env, ffmpegPath, version, results, recommended, DateTimeOffset.UtcNow, false);
        SaveCache(report);
        return report;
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
        bool isVvcOnly10 = enc.Id == "libvvenc";
        bool supports8 = false;
        bool supports10 = false;
        string? failReason = null;
        EncoderVerificationStatus status = EncoderVerificationStatus.Available;

        if (!isVvcOnly10)
        {
            var args8 = BuildProbeArgs(enc, Mode.Fast, highBit: false, vaapiDevice: null);
            var res8 = await probeRunner(ffmpegPath, args8, perEncoderTimeout, token);
            if (res8.ExitCode == 0)
            {
                supports8 = true;
            }
            else
            {
                status = ClassifyFailure(res8.Stderr, res8.TimedOut, enc.Family);
                failReason = SummarizeError(res8.Stderr, res8.TimedOut);
            }
        }

        if (EncodingPlan.Supports10Bit(enc) && (supports8 || isVvcOnly10))
        {
            var args10 = BuildProbeArgs(enc, Mode.Fast, highBit: true, vaapiDevice: null);
            var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
            if (res10.ExitCode == 0)
            {
                supports10 = true;
            }
            else if (isVvcOnly10)
            {
                status = ClassifyFailure(res10.Stderr, res10.TimedOut, enc.Family);
                failReason = SummarizeError(res10.Stderr, res10.TimedOut);
            }
        }

        if (supports8 || supports10)
        {
            status = EncoderVerificationStatus.Available;
            failReason = null;
        }

        return new EncoderCapability(
            enc.Id, enc.Label, enc.Family, "CPU", "System Processor", "cpu",
            true, status, supports8, supports10, failReason, now, version);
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
        var gpu = env.Gpus.FirstOrDefault(g => string.Equals(g.Vendor, vendor, StringComparison.OrdinalIgnoreCase));
        var devName = gpu?.Name ?? $"{vendor} GPU";

        var args8 = BuildProbeArgs(enc, Mode.Fast, highBit: false, vaapiDevice: null);
        var res8 = await probeRunner(ffmpegPath, args8, perEncoderTimeout, token);

        if (res8.ExitCode != 0)
        {
            var failStatus = ClassifyFailure(res8.Stderr, res8.TimedOut, enc.Family);
            return new EncoderCapability(
                enc.Id, enc.Label, enc.Family, vendor, devName, gpu?.PciId,
                true, failStatus, false, false, SummarizeError(res8.Stderr, res8.TimedOut), now, version);
        }

        bool supports10 = false;
        if (EncodingPlan.Supports10Bit(enc))
        {
            var args10 = BuildProbeArgs(enc, Mode.Fast, highBit: true, vaapiDevice: null);
            var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
            supports10 = res10.ExitCode == 0;
        }

        return new EncoderCapability(
            enc.Id, enc.Label, enc.Family, vendor, devName, gpu?.PciId,
            true, EncoderVerificationStatus.Available, true, supports10, null, now, version);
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
                "No Linux DRM render node (/dev/dri/renderD*) found.", now, version);
        }

        EncoderVerificationStatus lastStatus = EncoderVerificationStatus.UnsupportedCodec;
        string? lastError = null;
        GpuDeviceInfo? lastGpu = renderGpus[0];

        foreach (var gpu in renderGpus)
        {
            token.ThrowIfCancellationRequested();
            lastGpu = gpu;
            var dev = gpu.RenderNode!;
            var args8 = BuildProbeArgs(enc, Mode.Fast, highBit: false, vaapiDevice: dev);
            var res8 = await probeRunner(ffmpegPath, args8, perEncoderTimeout, token);

            if (res8.ExitCode == 0)
            {
                bool supports10 = false;
                if (EncodingPlan.Supports10Bit(enc))
                {
                    var args10 = BuildProbeArgs(enc, Mode.Fast, highBit: true, vaapiDevice: dev);
                    var res10 = await probeRunner(ffmpegPath, args10, perEncoderTimeout, token);
                    supports10 = res10.ExitCode == 0;
                }

                var label = $"{gpu.Vendor} VAAPI • {CodecLabel(enc.Id)} ({Path.GetFileName(dev)})";
                return new EncoderCapability(
                    enc.Id, label, enc.Family, gpu.Vendor, gpu.Name, dev,
                    true, EncoderVerificationStatus.Available, true, supports10, null, now, version);
            }

            lastStatus = ClassifyFailure(res8.Stderr, res8.TimedOut, enc.Family);
            lastError = SummarizeError(res8.Stderr, res8.TimedOut);
        }

        return new EncoderCapability(
            enc.Id, enc.Label, enc.Family, lastGpu?.Vendor ?? "VAAPI", lastGpu?.Name ?? "VAAPI device", lastGpu?.RenderNode,
            true, lastStatus, false, false, lastError ?? "No VAAPI render node supports this codec.", now, version);
    }

    public static string[] BuildProbeArgs(Encoder enc, Mode mode, bool highBit, string? vaapiDevice)
    {
        var preset = EncodingPlan.Preset(enc, mode, highBit);
        if (enc.Family == "vaapi")
        {
            var uploadFmt = EncodingPlan.VaapiUploadFormat(enc, highBit);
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

        return
        [
            "-hide_banner", "-v", "error",
            "-f", "lavfi", "-i", "color=size=320x240:rate=25",
            "-frames:v", "3",
            ..preset,
            "-f", "null", "-"
        ];
    }

    public static EncoderVerificationStatus ClassifyFailure(string stderr, bool timedOut, string family)
    {
        if (timedOut) return EncoderVerificationStatus.TimedOut;
        var lower = (stderr ?? "").ToLowerInvariant();
        if (lower.Contains("permission denied") || lower.Contains("operation not permitted"))
            return EncoderVerificationStatus.PermissionDenied;
        if (lower.Contains("no usable encoding") || lower.Contains("no usable encoding profile") || lower.Contains("unsupported") || lower.Contains("not supported"))
            return EncoderVerificationStatus.UnsupportedCodec;
        if (lower.Contains("cannot load libcuda") || lower.Contains("nvcuda") || lower.Contains("mfx") || lower.Contains("amf") ||
            lower.Contains("driver does not support") || lower.Contains("failed to initialise vaapi") || lower.Contains("no capable devices") ||
            lower.Contains("device creation failed") || lower.Contains("cannot open display"))
            return family == "nvenc" && lower.Contains("no capable devices")
                ? EncoderVerificationStatus.HardwareNotFound
                : EncoderVerificationStatus.DriverOrRuntimeUnavailable;
        if (lower.Contains("unknown encoder"))
            return EncoderVerificationStatus.NotCompiledIntoFfmpeg;
        return EncoderVerificationStatus.ProbeFailed;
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
        bool require10Bit = false)
    {
        var list = new List<Encoder>();
        foreach (var cap in caps)
        {
            if (!cap.IsUsable) continue;
            if (require10Bit && !cap.Supports10Bit) continue;
            var baseEnc = EncodingPlan.AllEncoders.FirstOrDefault(e => e.Id == cap.EncoderId);
            if (baseEnc == null) continue;
            if (format != "mp3" && !EncodingPlan.Compatible(format, baseEnc)) continue;
            list.Add(baseEnc with { Label = cap.DisplayName });
        }
        return list;
    }

    public static string FormatDiagnosticReport(HardwareProbeReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== Isuru's VC — Hardware & Encoder Diagnostics ===");
        sb.AppendLine($"Checked At : {report.CheckedAt:u} {(report.FromCache ? "(cached)" : "(fresh probe)")}");
        sb.AppendLine($"OS         : {report.Environment.OperatingSystemName}");
        sb.AppendLine($"FFmpeg     : {report.FfmpegPath ?? "MISSING"}");
        sb.AppendLine($"Version    : {report.FfmpegVersion}");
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
            sb.AppendLine($"  • {c.EncoderId,-12} | {c.StatusDisplay,-28} | {c.BitDepthSummary,-14} | {c.DeviceName}{reason}");
        }
        return sb.ToString();
    }

    private HardwareProbeReport? TryLoadCache(string ffmpegPath, string version, string envSignature)
    {
        try
        {
            if (!File.Exists(cachePath)) return null;
            var json = File.ReadAllText(cachePath);
            var cached = JsonSerializer.Deserialize<HardwareProbeReport>(json, JsonOptions);
            if (cached == null) return null;
            if (!string.Equals(cached.FfmpegPath, ffmpegPath, StringComparison.Ordinal)) return null;
            if (!string.Equals(cached.FfmpegVersion, version, StringComparison.Ordinal)) return null;
            if (!string.Equals(cached.Environment.Signature, envSignature, StringComparison.Ordinal)) return null;
            if (DateTimeOffset.UtcNow - cached.CheckedAt > TimeSpan.FromDays(7)) return null;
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
            var tmp = cachePath + ".tmp";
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
