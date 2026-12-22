using System.Text;

namespace Isuru.VC.Core;

public enum Mode { Compress, Quality, Fast }

public enum EncodingProfileMode
{
    LegacyOriginal,
    LegacyCompatible,
    ModernOptimized,
    CustomAdvanced
}

public sealed record EncoderCommandDiagnostic(
    string FfmpegPath,
    string FfmpegVersion,
    string SelectedGpu,
    string EncoderId,
    EncodingProfileMode ProfileMode,
    string LegacyOriginalArgs,
    string ResolvedCompatibleArgs,
    string ActualArgsUsed,
    int ExitCode,
    string Stderr,
    string Classification)
{
    public string FormatCopyableCommand()
        => $"\"{FfmpegPath}\" {Tools.SanitizeLogLine(ActualArgsUsed)}";

    public string FormatDiagnosticReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== {AppConstants.AppName} — Encoder Command Diagnostics ===");
        sb.AppendLine($"FFmpeg Path     : {FfmpegPath}");
        sb.AppendLine($"FFmpeg Version  : {FfmpegVersion}");
        sb.AppendLine($"Selected GPU    : {SelectedGpu}");
        sb.AppendLine($"Encoder         : {EncoderId} ({ProfileMode})");
        sb.AppendLine($"Classification  : {Classification} (exit {ExitCode})");
        sb.AppendLine($"Legacy Original : {Tools.SanitizeLogLine(LegacyOriginalArgs)}");
        sb.AppendLine($"Resolved Compat : {Tools.SanitizeLogLine(ResolvedCompatibleArgs)}");
        sb.AppendLine($"Actual Command  : {FormatCopyableCommand()}");
        if (!string.IsNullOrWhiteSpace(Stderr))
            sb.AppendLine($"FFmpeg Stderr   : {Tools.SanitizeLogLine(Stderr)}");
        return sb.ToString();
    }
}

public sealed record Encoder(string Label, string Id, string Family)
{
    public override string ToString() => Label;
}

public sealed record Resolution(string Label, int Width, int Height)
{
    public override string ToString() => Label;
}

public sealed record BurnInStyle(
    string FontName = "Arial",
    int FontSize = 20,
    string PrimaryColor = "&H00FFFF00",
    string OutlineColor = "&H00000000",
    string BackColor = "&H80000000",
    int Outline = 1,
    int Shadow = 0,
    int Alignment = 2,
    bool OpaqueBox = false)
{
    public static readonly BurnInStyle Default = new();

    public string ToAssForceStyle()
    {
        var borderStyle = OpaqueBox ? 3 : 1;
        var safeFont = string.IsNullOrWhiteSpace(FontName) ? "Arial" : FontName.Replace("'", "").Replace(",", "").Replace(":", "");
        var size = Math.Clamp(FontSize, 8, 72);
        var outline = Math.Clamp(Outline, 0, 8);
        var shadow = Math.Clamp(Shadow, 0, 8);
        var align = Math.Clamp(Alignment, 1, 9);
        return $"FontName={safeFont},FontSize={size},PrimaryColour={PrimaryColor},OutlineColour={OutlineColor},BackColour={BackColor},BorderStyle={borderStyle},Outline={outline},Shadow={shadow},Alignment={align}";
    }
}

public sealed record ConversionOptions(
    string Format,
    Encoder Encoder,
    Mode Mode,
    Resolution Resolution,
    string? Subtitle,
    bool PreserveAspect = true,
    bool HighBitDepth = false,
    string? VaapiDevice = null,
    BurnInStyle? SubtitleStyle = null,
    int? BitDepth = null,
    string? HardwareDeviceId = null,
    EncodingProfileMode ProfileMode = EncodingProfileMode.LegacyCompatible,
    bool VaapiUseCqp = true)
{
    public int ResolvedBitDepth => BitDepth ?? (HighBitDepth ? 10 : 8);
}

public static class EncodingPlan
{
    // All 16 original encoders from Isuru-s-VC MainWindow.xaml.vb lines 238-255.
    public static readonly Encoder[] Encoders =
    [
        new("Software • Xvid/MPEG-4", "libxvid", "cpu"),
        new("Software • H.264", "libx264", "cpu"),
        new("Software • HEVC", "libx265", "cpu"),
        new("Software • VP9", "libvpx-vp9", "cpu"),
        new("Software • AV1 (AOM)", "libaom-av1", "cpu"),
        new("Software • AV1 (SVT)", "libsvtav1", "cpu"),
        new("Software • VVC", "libvvenc", "cpu"),
        new("NVIDIA • H.264", "h264_nvenc", "nvenc"),
        new("NVIDIA • HEVC", "hevc_nvenc", "nvenc"),
        new("NVIDIA • AV1", "av1_nvenc", "nvenc"),
        new("AMD • H.264", "h264_amf", "amf"),
        new("AMD • HEVC", "hevc_amf", "amf"),
        new("AMD • AV1", "av1_amf", "amf"),
        new("Intel • H.264", "h264_qsv", "qsv"),
        new("Intel • HEVC", "hevc_qsv", "qsv"),
        new("Intel • AV1", "av1_qsv", "qsv")
    ];

    // Optional Linux VAAPI encoders; only surfaced when verified on an actual /dev/dri/renderD* node.
    public static readonly Encoder[] VaapiEncoders =
    [
        new("Linux VAAPI • H.264", "h264_vaapi", "vaapi"),
        new("Linux VAAPI • HEVC", "hevc_vaapi", "vaapi"),
        new("Linux VAAPI • AV1", "av1_vaapi", "vaapi")
    ];

    public static readonly Encoder[] AllEncoders = [..Encoders, ..VaapiEncoders];

    // All 13 original resolution presets from Isuru-s-VC MainWindow.xaml.vb lines 277-291.
    public static readonly Resolution[] Resolutions =
    [
        new("Same as input", 0, 0),
        new("4K UHD • 2160p", 3840, 2160),
        new("QHD • 1440p", 2560, 1440),
        new("Full HD • 1080p", 1920, 1080),
        new("HD+ • 900p", 1600, 900),
        new("WXGA+ • 768p", 1366, 768),
        new("HD • 720p", 1280, 720),
        new("WSVGA • 576p", 1024, 576),
        new("Wide SD • 480p", 854, 480),
        new("NTSC SD • 480p", 720, 480),
        new("360p", 640, 360),
        new("240p", 426, 240),
        new("144p", 256, 144)
    ];

    public static readonly string[] Formats = ["mp4", "avi", "mkv", "mov", "flv", "mp3", "webm"];

    public static string AudioBitrate(Mode mode) => mode == Mode.Quality ? "256k" : mode == Mode.Fast ? "128k" : "96k";

    public static bool Supports10Bit(Encoder e) =>
        e.Id is "libvvenc" or "libx265" or "libsvtav1" or "libaom-av1" or "libvpx-vp9"
            or "hevc_nvenc" or "av1_nvenc" or "hevc_qsv" or "av1_qsv"
            or "hevc_amf" or "av1_amf" or "hevc_vaapi" or "av1_vaapi";

    // Optional advanced 12-bit support: ONLY libx265 and libaom-av1 (never libsvtav1, which rejects yuv420p12le).
    public static bool Supports12Bit(Encoder e) =>
        e.Id is "libx265" or "libaom-av1";

    public static bool IsMandatory10Bit(Encoder e) => e.Id == "libvvenc";

    public static string[] BuildHardwareDeviceProbeArgs(Encoder e, string? hardwareDeviceId)
    {
        if (string.IsNullOrWhiteSpace(hardwareDeviceId) || hardwareDeviceId.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return [];
        // NVENC supports explicit -gpu <index> output option in FFmpeg.
        // Linux QSV uses pre-input -init_hw_device (see BuildHardwareInitArgs); AMF relies on automatic runtime selection.
        if (e.Family == "nvenc" && int.TryParse(hardwareDeviceId, out var gpuIdx) && gpuIdx >= 0)
            return ["-gpu", gpuIdx.ToString()];
        return [];
    }

    /// <summary>
    /// Pre-input hardware device initialization arguments emitted BEFORE -i.
    /// - Linux VAAPI: -vaapi_device /dev/dri/renderD*
    /// - Linux Intel QSV: -init_hw_device qsv=hw:/dev/dri/renderD* -filter_hw_device hw
    ///   (ensures QSV explicitly binds to the verified Intel DRM render node and never touches AMD render nodes).
    /// </summary>
    public static string[] BuildHardwareInitArgs(Encoder e, string? vaapiDevice = null, string? hardwareDeviceId = null)
    {
        if (e.Family == "vaapi")
        {
            var dev = !string.IsNullOrWhiteSpace(vaapiDevice) ? vaapiDevice : hardwareDeviceId;
            return !string.IsNullOrWhiteSpace(dev) ? ["-vaapi_device", dev] : [];
        }

        if (e.Family == "qsv" && OperatingSystem.IsLinux())
        {
            var dev = !string.IsNullOrWhiteSpace(hardwareDeviceId) && hardwareDeviceId.StartsWith("/dev/dri/", StringComparison.Ordinal)
                ? hardwareDeviceId
                : !string.IsNullOrWhiteSpace(vaapiDevice) && vaapiDevice.StartsWith("/dev/dri/", StringComparison.Ordinal)
                    ? vaapiDevice
                    : null;
            if (!string.IsNullOrWhiteSpace(dev))
                return ["-init_hw_device", $"qsv=hw:{dev}", "-filter_hw_device", "hw"];
        }

        return [];
    }

    /// <summary>
    /// Minimal encoder initialization arguments with NO preset or rate-control flags.
    /// Separates Layer 4 (minimal hardware init) from Layers 5-8 (legacy/compatible preset testing).
    /// </summary>
    public static string[] MinimalInitArgs(
        Encoder e,
        string? vaapiDevice = null,
        string? hardwareDeviceId = null,
        string? pixelFormatOverride = null)
    {
        var initArgs = BuildHardwareInitArgs(e, vaapiDevice, hardwareDeviceId);

        if (e.Family == "vaapi")
        {
            var upFmt = string.IsNullOrWhiteSpace(pixelFormatOverride) ? "nv12" : pixelFormatOverride;
            return
            [
                "-hide_banner", "-v", "error",
                ..initArgs,
                "-f", "lavfi", "-i", "color=size=320x240:rate=25",
                "-frames:v", "3",
                "-vf", $"format={upFmt},hwupload",
                "-c:v", e.Id,
                "-f", "null", "-"
            ];
        }

        var extraDev = BuildHardwareDeviceProbeArgs(e, hardwareDeviceId);
        var safePix = !string.IsNullOrWhiteSpace(pixelFormatOverride)
            ? pixelFormatOverride
            : e.Family == "qsv" ? "nv12" : e.Id == "libvvenc" ? "yuv420p10le" : "yuv420p";
        return
        [
            "-hide_banner", "-v", "error",
            ..initArgs,
            "-f", "lavfi", "-i", "color=size=320x240:rate=25",
            "-frames:v", "3",
            "-c:v", e.Id,
            "-pix_fmt", safePix,
            ..extraDev,
            "-f", "null", "-"
        ];
    }

    public static string[] VaapiPresetWithRateControl(Encoder e, Mode m, bool useCqp = true)
    {
        if (!useCqp)
            return ["-c:v", e.Id];

        var i = m == Mode.Compress ? 0 : m == Mode.Fast ? 1 : 2;
        string Pick(params string[] x) => x[i];
        var av1 = e.Id.StartsWith("av1_", StringComparison.Ordinal);
        var h264 = e.Id.StartsWith("h264_", StringComparison.Ordinal);
        // FFmpeg vaapi_encode_av1 does NOT have a -qp AVOption; it uses -global_quality (0..255 base_q_idx).
        // h264_vaapi and hevc_vaapi use -rc_mode CQP -qp <0..52>.
        if (av1)
            return ["-c:v", e.Id, "-rc_mode", "CQP", "-global_quality", Pick("128", "120", "85")];
        var qp = h264 ? Pick("26", "27", "21") : Pick("27", "27", "22");
        return ["-c:v", e.Id, "-rc_mode", "CQP", "-qp", qp];
    }

    /// <summary>
    /// Immutable verbatim parameter definitions from legacy Isuru-s-VC MainWindow.xaml.vb lines 623-782.
    /// Preserved intact for exact comparison, LegacyOriginal mode, and command diagnostics.
    /// </summary>
    public static string[] LegacyOriginalPreset(Encoder e, Mode m, bool gpu10Bit = false)
    {
        var i = m == Mode.Compress ? 0 : m == Mode.Fast ? 1 : 2;
        string Pick(params string[] x) => x[i];
        var id = e.Id;
        var gpuPix = m == Mode.Compress ? "yuv420p" : (gpu10Bit ? "p010le" : "yuv420p");

        if (e.Family == "vaapi")
            return Preset(e, m, gpu10Bit ? 10 : 8, EncodingProfileMode.LegacyCompatible);

        string s = id switch
        {
            "hevc_qsv" => Pick($"-preset veryslow -global_quality 27 -b:v 0 -pix_fmt yuv420p", $"-preset veryfast -global_quality 27 -b:v 0 -pix_fmt {gpuPix}", $"-preset slower -global_quality 22 -b:v 0 -pix_fmt {gpuPix}"),
            "av1_qsv" => Pick($"-preset veryslow -global_quality 30 -b:v 0 -pix_fmt yuv420p", $"-preset veryfast -global_quality 27 -b:v 0 -pix_fmt {gpuPix}", $"-preset slower -global_quality 23 -b:v 0 -pix_fmt {gpuPix}"),
            "h264_qsv" => Pick("-preset veryslow -global_quality 27 -b:v 0 -pix_fmt yuv420p", "-preset veryfast -global_quality 27 -b:v 0 -pix_fmt nv12", "-preset slower -global_quality 22 -b:v 0 -pix_fmt nv12"),
            "hevc_nvenc" => Pick("-preset p7 -rc:v vbr_hq -cq 27 -pix_fmt yuv420p", $"-preset p3 -rc:v vbr -cq 26 -pix_fmt {gpuPix}", $"-preset p7 -rc:v vbr_hq -cq 22 -pix_fmt {gpuPix}"),
            "h264_nvenc" => Pick("-preset p7 -rc:v vbr_hq -cq 27 -pix_fmt yuv420p", "-preset p3 -rc:v vbr -cq 26 -pix_fmt yuv420p", "-preset p7 -rc:v vbr_hq -cq 21 -pix_fmt yuv420p"),
            "av1_nvenc" => Pick("-preset p7 -rc:v vbr_hq -cq 30 -pix_fmt yuv420p", $"-preset p3 -rc:v vbr -cq 27 -pix_fmt {gpuPix}", $"-preset p7 -rc:v vbr_hq -cq 23 -pix_fmt {gpuPix}"),
            "hevc_amf" => Pick("-quality quality -qp_i 27 -qp_p 28 -qp_b 30 -pix_fmt yuv420p", $"-quality speed -qp_i 27 -qp_p 28 -qp_b 29 -pix_fmt {gpuPix}", $"-quality quality -qp_i 22 -qp_p 24 -qp_b 25 -pix_fmt {gpuPix}"),
            "h264_amf" => Pick("-quality quality -qp_i 26 -qp_p 26 -qp_b 28 -pix_fmt yuv420p", "-quality speed -qp_i 27 -qp_p 28 -qp_b 29 -pix_fmt yuv420p", "-quality quality -qp_i 22 -qp_p 22 -qp_b 23 -pix_fmt yuv420p"),
            "av1_amf" => Pick("-quality quality -qp_i 28 -qp_p 29 -qp_b 30 -pix_fmt yuv420p", $"-quality speed -qp_i 28 -qp_p 29 -qp_b 30 -pix_fmt {gpuPix}", $"-quality quality -qp_i 25 -qp_p 26 -qp_b 27 -pix_fmt {gpuPix}"),
            "libsvtav1" => Pick("-crf 27 -preset 4 -pix_fmt yuv420p10le", "-crf 26 -preset 9 -pix_fmt yuv420p12le", "-crf 22 -preset 3 -pix_fmt yuv420p12le"),
            "libaom-av1" => Pick("-crf 28 -b:v 0 -cpu-used 4 -row-mt 1 -pix_fmt yuv420p10le", "-crf 27 -b:v 0 -cpu-used 8 -row-mt 1 -pix_fmt yuv420p12le", "-crf 23 -b:v 0 -cpu-used 3 -row-mt 1 -pix_fmt yuv420p12le"),
            "libvpx-vp9" => Pick("-crf 27 -b:v 0 -pix_fmt yuv420p", "-crf 25 -b:v 0 -pix_fmt yuv420p10le -speed 8", "-crf 21 -b:v 0 -pix_fmt yuv420p10le -speed 1"),
            "libx265" => Pick("-preset slow -crf 25 -pix_fmt yuv420p", "-preset fast -crf 25 -pix_fmt yuv420p12le", "-preset slower -crf 23 -pix_fmt yuv420p12le"),
            "libx264" => Pick("-preset slow -crf 24 -pix_fmt yuv420p", "-preset veryfast -crf 24 -pix_fmt yuv420p", "-preset slower -crf 22 -pix_fmt yuv420p"),
            "libvvenc" => Pick("-qp 27 -preset fast -pix_fmt yuv420p10le", "-qp 25 -preset faster -pix_fmt yuv420p10le", "-qp 25 -preset medium -pix_fmt yuv420p10le"),
            "libxvid" => Pick("-q:v 3 -bf 1 -g 250 -pix_fmt yuv420p", "-q:v 5 -bf 0 -g 240 -pix_fmt yuv420p", "-q:v 2 -bf 2 -g 250 -pix_fmt yuv420p"),
            _ => throw new ArgumentException($"Unknown encoder: {id}")
        };
        return ["-c:v", id, ..s.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
    }

    public static string[] Preset(Encoder e, Mode m, bool highBit = false)
        => Preset(e, m, highBit ? 10 : 8, EncodingProfileMode.LegacyCompatible);

    public static string[] Preset(Encoder e, Mode m, int bitDepth, EncodingProfileMode profileMode = EncodingProfileMode.LegacyCompatible)
    {
        if (profileMode == EncodingProfileMode.LegacyOriginal)
            return LegacyOriginalPreset(e, m, bitDepth >= 10);

        bool highBit = bitDepth >= 10;
        bool is12Bit = bitDepth >= 12 && Supports12Bit(e);
        var i = m == Mode.Compress ? 0 : m == Mode.Fast ? 1 : 2;
        string Pick(params string[] x) => x[i];
        var id = e.Id;
        var av1 = id.StartsWith("av1_", StringComparison.Ordinal);
        var h264 = id.StartsWith("h264_", StringComparison.Ordinal);

        if (e.Family == "vaapi")
            return VaapiPresetWithRateControl(e, m, useCqp: true);

        // LegacyCompatible preserves all legacy CRF/CQ/QP/preset/QSV -b:v 0 quality intent while resolving
        // documented FFmpeg incompatibilities (av1_nvenc vbr_hq, hevc_amf/av1_amf -qp_b, vp9 -speed, svtav1 12-bit).
        string s = id switch
        {
            "libx264" => Pick("-preset slow -crf 24", "-preset veryfast -crf 24", "-preset slower -crf 22"),
            "libx265" => Pick("-preset slow -crf 25", "-preset fast -crf 25", "-preset slower -crf 23"),
            "libsvtav1" => Pick("-crf 27 -preset 4", "-crf 26 -preset 9", "-crf 22 -preset 3"),
            "libaom-av1" => Pick("-crf 28 -b:v 0 -cpu-used 4 -row-mt 1", "-crf 27 -b:v 0 -cpu-used 8 -row-mt 1", "-crf 23 -b:v 0 -cpu-used 3 -row-mt 1"),
            "libvpx-vp9" => Pick("-crf 27 -b:v 0", "-crf 25 -b:v 0 -cpu-used 8", "-crf 21 -b:v 0 -cpu-used 1"),
            "libvvenc" => Pick("-qp 27 -preset fast", "-qp 25 -preset faster", "-qp 25 -preset medium"),
            "libxvid" => Pick("-q:v 3 -bf 1 -g 250", "-q:v 5 -bf 0 -g 240", "-q:v 2 -bf 2 -g 250"),
            // Preserves legacy QSV -b:v 0 (consistent with original MainWindow.xaml.vb lines 623-782)
            _ when e.Family == "qsv" =>
                $"-preset {Pick("veryslow", "veryfast", "slower")} -global_quality {(av1 ? Pick("30", "27", "23") : Pick("27", "27", "22"))} -b:v 0",
            _ when e.Family == "nvenc" =>
                $"-preset {Pick("p7", "p3", "p7")} -rc vbr -cq {(av1 ? Pick("30", "27", "23") : h264 ? Pick("27", "26", "21") : Pick("27", "26", "22"))} -b:v 0",
            // FFmpeg hevc_amf & av1_amf omit unsupported -qp_b; h264_amf preserves -qp_b
            _ when e.Family == "amf" =>
                $"-quality {Pick("quality", "speed", "quality")} -rc cqp -qp_i {(av1 ? Pick("28", "28", "25") : h264 ? Pick("26", "27", "22") : Pick("27", "27", "22"))} -qp_p {(av1 ? Pick("29", "29", "26") : h264 ? Pick("26", "28", "22") : Pick("28", "28", "24"))}"
                + (h264 ? $" -qp_b {Pick("28", "29", "23")}" : ""),
            _ => throw new ArgumentException($"Unknown encoder: {id}")
        };

        // Never infer 10-bit or 12-bit support from decoder APIs; opt in, and probe actual encoder.
        var pix = e.Family == "qsv"
            ? (highBit && !h264 ? "p010le" : "nv12")
            : e.Family != "cpu"
                ? (highBit && !h264 ? "p010le" : "yuv420p")
                : is12Bit
                    ? "yuv420p12le"
                    : id == "libvvenc" || (highBit && id is "libx265" or "libsvtav1" or "libaom-av1" or "libvpx-vp9")
                        ? "yuv420p10le"
                        : "yuv420p";

        return ["-c:v", id, ..s.Split(' ', StringSplitOptions.RemoveEmptyEntries), "-pix_fmt", pix];
    }

    public static bool Compatible(string format, Encoder e) => format switch
    {
        "mp3" => true,
        "webm" => e.Id is "libvpx-vp9" or "libaom-av1" or "libsvtav1" or "av1_nvenc" or "av1_qsv" or "av1_amf" or "av1_vaapi",
        "avi" => e.Id == "libxvid" || e.Id.Contains("264", StringComparison.Ordinal),
        "flv" => e.Id.Contains("264", StringComparison.Ordinal),
        "mov" => e.Id.Contains("264", StringComparison.Ordinal) || e.Id.Contains("265", StringComparison.Ordinal) || e.Id.Contains("hevc", StringComparison.Ordinal) || e.Id == "libxvid",
        "mp4" => true,
        "mkv" => e.Id != "libvvenc",
        _ => false
    };

    public static string? CompatibilityHint(string format, Encoder? e)
    {
        if (e == null || format == "mp3" || Compatible(format, e)) return null;
        return format switch
        {
            "webm" => "WebM requires VP9 or AV1. Switch format to MP4/MKV or pick VP9/AV1.",
            "avi" => "AVI supports Xvid/MPEG-4 or H.264. Switch format to MP4/MKV or pick H.264/Xvid.",
            "flv" => "FLV requires H.264. Switch format to MP4/MKV or pick an H.264 encoder.",
            "mov" => "MOV supports H.264, HEVC, or Xvid. Switch format to MP4/MKV or pick H.264/HEVC.",
            "mkv" => "VVC (libvvenc) is not supported in MKV here. Use MP4 format.",
            _ => "Selected encoder and container are not compatible. Try MP4/MKV or H.264."
        };
    }

    public static string VaapiUploadFormat(Encoder e, bool highBit) =>
        highBit && !e.Id.StartsWith("h264_", StringComparison.Ordinal) ? "p010le" : "nv12";

    public static string[] Build(string input, string output, ConversionOptions o, bool hasSubtitle = false)
    {
        if (!Formats.Contains(o.Format) || !Compatible(o.Format, o.Encoder))
            throw new ArgumentException(CompatibilityHint(o.Format, o.Encoder) ?? "Encoder and container are not compatible. Try MKV or H.264.");

        List<string> a = ["-hide_banner", "-nostdin", "-n"];

        if (o.Format != "mp3")
        {
            if (o.Encoder.Family == "vaapi" && string.IsNullOrWhiteSpace(o.VaapiDevice))
                throw new InvalidOperationException("No tested VAAPI device path was supplied for Linux VAAPI encoding.");
            a.AddRange(BuildHardwareInitArgs(o.Encoder, o.VaapiDevice, o.HardwareDeviceId));
        }

        a.AddRange(["-i", input]);

        if (o.Format == "mp3")
        {
            a.AddRange(["-map", "0:a:0", "-vn", "-c:a", "libmp3lame", "-b:a", AudioBitrate(o.Mode)]);
        }
        else
        {
            a.AddRange(["-map", "0:v:0", "-map", "0:a:0?"]);
            List<string> filters = [];
            if (o.Resolution.Width > 0)
            {
                var w = o.Resolution.Width;
                var h = o.Resolution.Height;
                filters.Add(o.PreserveAspect
                    ? $"scale={w}:{h}:force_original_aspect_ratio=decrease:force_divisible_by=2,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2"
                    : $"scale={w}:{h}");
            }
            else
            {
                filters.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
            }

            // Subtitle is copied and normalized to UTF-8 in the private per-job working directory.
            if (hasSubtitle)
            {
                var forceStyle = o.SubtitleStyle == null
                    ? "FontName=Arial,FontSize=20,PrimaryColour=&H00FFFF00,OutlineColour=&H00000000,BorderStyle=1,Outline=1,Shadow=0"
                    : o.SubtitleStyle.ToAssForceStyle();
                filters.Add($"subtitles=subtitle.srt:charenc=UTF-8:force_style='{forceStyle}'");
            }

            if (o.Encoder.Family == "vaapi")
                filters.Add($"format={VaapiUploadFormat(o.Encoder, o.ResolvedBitDepth >= 10)},hwupload");

            a.AddRange(["-vf", string.Join(',', filters)]);
            if (o.Encoder.Family == "vaapi" && !o.VaapiUseCqp)
                a.AddRange(VaapiPresetWithRateControl(o.Encoder, o.Mode, useCqp: false));
            else
                a.AddRange(Preset(o.Encoder, o.Mode, o.ResolvedBitDepth, o.ProfileMode));
            a.AddRange(BuildHardwareDeviceProbeArgs(o.Encoder, o.HardwareDeviceId));
            // Legacy original AVI used AAC; LegacyCompatible/ModernOptimized retains AAC for MP4/MKV/MOV/FLV and libmp3lame for broad AVI compatibility unless LegacyOriginal requested.
            var audioCodec = o.Format == "webm"
                ? "libopus"
                : o.Format == "avi" && o.ProfileMode != EncodingProfileMode.LegacyOriginal
                    ? "libmp3lame"
                    : "aac";
            a.AddRange([
                "-c:a", audioCodec,
                "-b:a", AudioBitrate(o.Mode)
            ]);
            if (o.Format is "mp4" or "mov")
                a.AddRange(["-movflags", "+faststart"]);
        }

        a.AddRange(["-progress", "pipe:1", "-nostats", output]);
        return a.ToArray();
    }

    // Normalize SRT to UTF-8 without BOM so libass charenc=UTF-8 handles UTF-8+BOM and UTF-16 SRT files cleanly.
    public static void PrepareSubtitleFile(string sourceSrt, string destinationSrt)
    {
        var bytes = File.ReadAllBytes(sourceSrt);
        string text;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        else
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(bytes);

        File.WriteAllText(destinationSrt, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string SafeOutput(string input, string folder, string format, string? customName = null)
    {
        if (!Formats.Contains(format)) throw new ArgumentException("Invalid format");
        string stem;
        if (string.IsNullOrWhiteSpace(customName))
        {
            stem = Path.GetFileNameWithoutExtension(input) + " converted";
        }
        else
        {
            var trimmed = customName.Trim();
            if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed is "." or "..")
                throw new ArgumentException("Invalid output name: path separators are not allowed.");
            var ext = Path.GetExtension(trimmed).TrimStart('.').ToLowerInvariant();
            stem = Formats.Contains(ext) ? Path.GetFileNameWithoutExtension(trimmed) : trimmed;
        }

        if (string.IsNullOrWhiteSpace(stem) || stem is "." or ".." || stem.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Invalid output name");

        var fullFolder = Path.GetFullPath(folder);
        var fullInput = Path.GetFullPath(input);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var p = Path.Combine(fullFolder, stem + "." + format);
        int n = 2;
        while (File.Exists(p) || Directory.Exists(p) || string.Equals(fullInput, p, cmp))
            p = Path.Combine(fullFolder, $"{stem} ({n++}).{format}");
        return Path.GetFullPath(p);
    }
}
