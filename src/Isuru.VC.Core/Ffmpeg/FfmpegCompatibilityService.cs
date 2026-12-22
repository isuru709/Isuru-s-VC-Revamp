using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Isuru.VC.Core.Capabilities;

namespace Isuru.VC.Core.Ffmpeg;

public sealed record NvidiaDiagnosticDetail(
    string Category,
    string Summary,
    string? RequiredNvencApi,
    string? InstalledNvencApi,
    Version? MinimumRequiredDriver,
    string CorrectiveAction);

/// <summary>
/// Builds a full machine compatibility profile, discovers trusted FFmpeg candidates
/// (official Gyan, BtbN, and Linux distribution packages), analyzes NVIDIA/Intel/AMD
/// compatibility, and ranks builds by verified compatibility rather than raw version number.
/// </summary>
public sealed class FfmpegCompatibilityService
{
    public static readonly IReadOnlySet<string> ApprovedDownloadHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "www.gyan.dev",
        "gyan.dev",
        "ffmpeg.org"
    };

    // Known FFmpeg major release -> official nv-codec-headers minimum NVIDIA driver guidance.
    // Source: https://code.ffmpeg.org/FFmpeg/nv-codec-headers/
    public static Version? KnownMinimumNvidiaDriverForFfmpeg(string ffmpegVersion)
    {
        var major = ParseFfmpegMajorVersion(ffmpegVersion);
        return major switch
        {
            >= 9 => new Version(570, 0),
            8 => new Version(550, 54),
            7 => new Version(530, 41),
            6 => new Version(520, 56),
            5 => new Version(470, 57),
            _ => null
        };
    }

    public static async Task<MachineCompatibilityProfile> CollectMachineProfileAsync(
        FfmpegInstallation? existingInstallation,
        IReadOnlyList<string>? existingWorkingEncoders = null,
        CancellationToken token = default)
    {
        var hw = await HardwareDetector.DetectAsync(token);
        var osName = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : hw.OperatingSystemName;
        var osVer = Environment.OSVersion.VersionString;
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var (distroName, distroRelease) = ReadLinuxOsRelease();
        var kernel = ReadKernelVersion();
        var cpuHints = DetectCpuInstructionHints();

        var renderNodes = hw.Gpus.Select(g => g.RenderNode).Where(n => !string.IsNullOrWhiteSpace(n)).Cast<string>()
            .Concat(Tools.VaapiRenderNodes())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        var renderPerms = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var node in renderNodes)
            renderPerms[node] = CanAccessRenderNode(node);

        var libs = DiscoverGpuRuntimeLibraries();
        bool hasCuda = libs.Any(l => l.Contains("cuda", StringComparison.OrdinalIgnoreCase) || l.Contains("nvencode", StringComparison.OrdinalIgnoreCase)) || hw.HasNvidiaSmi;
        bool hasAmf = libs.Any(l => l.Contains("amfrt", StringComparison.OrdinalIgnoreCase)) || (OperatingSystem.IsWindows() && hw.HasAmdGpu);
        bool hasMsdk = libs.Any(l => l.Contains("libmfx", StringComparison.OrdinalIgnoreCase));
        bool hasOneVpl = libs.Any(l => l.Contains("libvpl", StringComparison.OrdinalIgnoreCase));
        bool hasVaapi = libs.Any(l => l.Contains("_drv_video.so", StringComparison.OrdinalIgnoreCase) || l.Contains("libva", StringComparison.OrdinalIgnoreCase)) || hw.HasVainfo;

        var nvDriverRaw = hw.Gpus.FirstOrDefault(g => g.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(g.DriverHint))?.DriverHint;
        var nvParsed = ParseDriverVersion(nvDriverRaw);

        var working = existingWorkingEncoders ?? existingInstallation?.VerifiedWorkingEncoders ?? [];
        var rawFp = string.Join('|',
            osName, osVer, distroName, distroRelease, kernel, arch, cpuHints,
            hw.Signature, nvDriverRaw ?? "",
            string.Join(',', renderPerms.Select(kv => $"{kv.Key}:{kv.Value}")),
            string.Join(',', libs.OrderBy(x => x, StringComparer.Ordinal)),
            existingInstallation?.IdentityFingerprint ?? "none",
            $"schema:{AppConstants.EncoderPresetSchemaVersion}");
        var fp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawFp))).ToLowerInvariant()[..24];

        return new MachineCompatibilityProfile(
            osName, osVer, distroName, distroRelease, kernel, arch, cpuHints,
            hw.Gpus, nvDriverRaw, nvParsed,
            hasCuda, hasAmf, hasMsdk, hasOneVpl, hasVaapi,
            renderNodes, renderPerms, libs,
            existingInstallation, working, fp);
    }

    public static NvidiaDiagnosticDetail? ParseNvidiaError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return null;
        var lower = stderr.ToLowerInvariant();

        string? reqApi = null;
        string? instApi = null;
        Version? minDrv = null;

        var apiMatch = Regex.Match(stderr, @"required nvenc api version\s*([0-9\.]+)", RegexOptions.IgnoreCase);
        if (apiMatch.Success) reqApi = apiMatch.Groups[1].Value;
        var instMatch = Regex.Match(stderr, @"supported nvenc api version\s*([0-9\.]+)|maximum supported nvenc api version\s*([0-9\.]+)", RegexOptions.IgnoreCase);
        if (instMatch.Success) instApi = !string.IsNullOrWhiteSpace(instMatch.Groups[1].Value) ? instMatch.Groups[1].Value : instMatch.Groups[2].Value;
        var drvMatch = Regex.Match(stderr, @"minimum required nvidia driver[^\d]*(\d+\.\d+)", RegexOptions.IgnoreCase);
        if (drvMatch.Success) minDrv = ParseDriverVersion(drvMatch.Groups[1].Value);

        if (lower.Contains("driver does not support the required nvenc api version") ||
            lower.Contains("minimum required nvidia driver") ||
            minDrv != null || reqApi != null)
        {
            return new NvidiaDiagnosticDetail(
                "OldDriverOrSdkMismatch",
                $"Installed NVIDIA driver is older than required by this FFmpeg build's NVENC SDK{(minDrv != null ? $" (requires driver {minDrv}+)" : "")}.",
                reqApi, instApi, minDrv,
                "Update your NVIDIA graphics driver, or choose an older supported compatible FFmpeg build.");
        }

        if (lower.Contains("cannot load libcuda") || lower.Contains("cannot load nvcuda") ||
            lower.Contains("cannot load libnvidia-encode") || lower.Contains("cannot load nvencodeapi"))
        {
            return new NvidiaDiagnosticDetail(
                "MissingRuntimeLibrary",
                "Required NVIDIA CUDA/NVENC runtime library could not be loaded.",
                null, null, null,
                "Install or repair the official NVIDIA graphics driver and video codec runtime.");
        }

        if (lower.Contains("no capable devices"))
        {
            return new NvidiaDiagnosticDetail(
                "NoCapableDevice",
                "No NVIDIA GPU capable of this codec was found.",
                null, null, null,
                "Your GPU hardware may not support this codec (for example AV1 NVENC requires RTX 40-series or newer).");
        }

        if (lower.Contains("does not support") && (lower.Contains("av1") || lower.Contains("hevc") || lower.Contains("codec")))
        {
            return new NvidiaDiagnosticDetail(
                "UnsupportedHardwareCodec",
                "Physical NVIDIA GPU does not support this codec.",
                null, null, null,
                "An older FFmpeg build cannot enable a codec the GPU hardware does not support.");
        }

        if (lower.Contains("unsupported pixel format") || lower.Contains("10 bit encode not supported") || lower.Contains("10-bit"))
        {
            return new NvidiaDiagnosticDetail(
                "UnsupportedBitDepthOrPixelFormat",
                "Selected NVIDIA GPU or profile does not support this pixel format / bit depth.",
                null, null, null,
                "Disable 10-bit encoding or use an 8-bit profile.");
        }

        if (lower.Contains("openencodesessionex failed") || lower.Contains("incompatible client key") || lower.Contains("out of memory"))
        {
            return new NvidiaDiagnosticDetail(
                "SessionInitializationFailed",
                "NVIDIA NVENC encoding session failed to initialize (session limit, wrong device, or driver state).",
                null, null, null,
                "Close other GPU-encoding apps or check the selected GPU device.");
        }

        return null;
    }

    public static IReadOnlyList<FfmpegCandidate> RankCandidates(
        IEnumerable<FfmpegCandidate> candidates,
        MachineCompatibilityProfile profile,
        FfmpegUpdateMode mode)
    {
        var ranked = new List<FfmpegCandidate>();

        foreach (var c in candidates)
        {
            double score = 0;
            var notes = new List<string>();
            var confidence = c.Confidence;

            // 1. Trusted source & integrity
            if (!c.IsTrustedSource)
            {
                ranked.Add(c with { RankScore = -1000, Confidence = FfmpegCompatibilityConfidence.Incompatible, RecommendationNote = "Rejected: untrusted source." });
                continue;
            }
            score += 200;
            if (!string.IsNullOrWhiteSpace(c.ExpectedSha256)) score += 45;
            else if (!string.IsNullOrWhiteSpace(c.ChecksumSourceUrl)) score += 30;
            else notes.Add("No published checksum metadata upstream.");

            // 2. OS & Architecture strict match
            bool osMatch = c.OperatingSystemName.Equals(profile.OperatingSystemName, StringComparison.OrdinalIgnoreCase);
            bool archMatch = NormalizeArch(c.Architecture) == NormalizeArch(profile.CpuArchitecture);
            if (!osMatch || !archMatch)
            {
                ranked.Add(c with
                {
                    RankScore = -500,
                    Confidence = FfmpegCompatibilityConfidence.Incompatible,
                    RecommendationNote = $"Incompatible target ({c.OperatingSystemName}/{c.Architecture} vs host {profile.OperatingSystemName}/{profile.CpuArchitecture})."
                });
                continue;
            }
            score += 180;

            // 3. Security / support status (mode-aware!)
            if (c.SecurityStatus == FfmpegSecurityStatus.EndOfLife)
            {
                if (mode != FfmpegUpdateMode.LegacyCompatibility)
                {
                    ranked.Add(c with
                    {
                        RankScore = -300,
                        Confidence = FfmpegCompatibilityConfidence.Incompatible,
                        RecommendationNote = "Rejected: End-of-life release (enable Legacy Compatibility mode only with caution)."
                    });
                    continue;
                }
                score += 60;
                notes.Add("Legacy Compatibility mode: older EOL branch allowed with security caution.");
            }
            else if (c.SecurityStatus == FfmpegSecurityStatus.LegacySecurityWarning)
            {
                if (mode == FfmpegUpdateMode.LegacyCompatibility)
                {
                    score += 140;
                    notes.Add("Preferred in Legacy Compatibility mode (older driver/flag compatibility; review security notice).");
                }
                else
                {
                    score -= 90;
                    notes.Add("Legacy compatibility branch — older security maintenance window.");
                }
            }
            else if (c.SecurityStatus == FfmpegSecurityStatus.Supported)
            {
                score += mode == FfmpegUpdateMode.LegacyCompatibility ? 40 : 120;
            }
            else if (c.SecurityStatus == FfmpegSecurityStatus.Maintenance)
            {
                score += mode == FfmpegUpdateMode.LegacyCompatibility ? 140 : 80;
            }

            // 4. Machine hardware & driver compatibility
            if (profile.HasNvidiaGpu && c.MinimumNvidiaDriver != null && profile.NvidiaDriverParsed != null)
            {
                if (profile.NvidiaDriverParsed < c.MinimumNvidiaDriver)
                {
                    score -= mode == FfmpegUpdateMode.LatestStable ? 60 : 180;
                    confidence = FfmpegCompatibilityConfidence.Low;
                    notes.Add($"Requires NVIDIA driver {c.MinimumNvidiaDriver}+ (installed {profile.NvidiaDriverVersion}); NVENC may fail.");
                }
                else
                {
                    score += 80;
                    if (confidence == FfmpegCompatibilityConfidence.Unknown) confidence = FfmpegCompatibilityConfidence.High;
                }
            }

            // Hybrid Automatic vs PrivateOnly Linux system package handling
            bool privateOnly = Isuru.VC.Core.Dependencies.ManagedToolRegistry.Default.ResolutionMode ==
                               Isuru.VC.Core.Dependencies.DependencyResolutionMode.PrivateOnly;
            bool isCustomCandidate = c.Channel.Equals("Custom", StringComparison.OrdinalIgnoreCase) ||
                                     c.BuildId.StartsWith("private-import-", StringComparison.OrdinalIgnoreCase);

            if (c.IsPackageManaged && privateOnly)
            {
                ranked.Add(c with
                {
                    RankScore = -400,
                    Confidence = FfmpegCompatibilityConfidence.Incompatible,
                    RecommendationNote = "Excluded while Private Only dependency mode is active (switch to Hybrid Automatic to allow system FFmpeg)."
                });
                continue;
            }

            if (profile.OperatingSystemName.Equals("Linux", StringComparison.OrdinalIgnoreCase))
            {
                bool linuxHasHw = profile.HasVaapiDrivers || profile.HasIntelGpu || profile.HasAmdGpu;
                if (c.IsPackageManaged && linuxHasHw)
                {
                    // System distro FFmpeg dynamically links host libva/libvpl/Mesa/Intel drivers
                    if (mode == FfmpegUpdateMode.MaximumHardwareSupport)
                    {
                        score += 240;
                        confidence = FfmpegCompatibilityConfidence.High;
                        notes.Add("System FFmpeg dynamically links host Intel/AMD VA-API & QSV drivers (maximum Linux GPU support).");
                    }
                    else if (mode == FfmpegUpdateMode.SmartCompatible)
                    {
                        score += 150;
                        confidence = FfmpegCompatibilityConfidence.High;
                        notes.Add("System FFmpeg dynamically links host Intel/AMD VA-API & QSV drivers.");
                    }
                    else if (mode == FfmpegUpdateMode.LegacyCompatibility)
                    {
                        score += 110;
                        confidence = FfmpegCompatibilityConfidence.High;
                        notes.Add("System FFmpeg preserves older compatible ABI & hardware acceleration.");
                    }
                    else if (mode == FfmpegUpdateMode.LatestStable)
                    {
                        score -= 80;
                        notes.Add("Older distro package — Latest Stable mode prefers newest official upstream release.");
                    }
                }
                else if (!c.IsPackageManaged && !isCustomCandidate)
                {
                    if (c.SupportedHardwareApis.Any(a => a.Equals("vaapi", StringComparison.OrdinalIgnoreCase)))
                    {
                        // Static BtbN Linux builds compile vaapi flag but omit dynamic host Mesa/iHD driver loading
                        if (linuxHasHw && c.Provider.Contains("BtbN", StringComparison.OrdinalIgnoreCase))
                        {
                            score -= mode == FfmpegUpdateMode.MaximumHardwareSupport ? 120 : 35;
                            notes.Add("Static Linux build may lack dynamic host VA-API/QSV driver loading.");
                        }
                        else
                        {
                            score += 40;
                        }
                    }
                    else if (profile.HasVaapiDrivers)
                    {
                        score -= 40;
                        notes.Add("Static Linux build may not support host VA-API drivers — verified during staged testing.");
                    }
                }
            }

            // 5. Preservation of existing working capabilities (if validation already ran)
            if (c.ValidationResult is { } vr)
            {
                if (!vr.Passed)
                {
                    score -= 400;
                    confidence = FfmpegCompatibilityConfidence.Incompatible;
                    notes.Add("Failed staged runtime validation.");
                }
                else
                {
                    score += 100;
                    var existingHw = profile.ExistingWorkingEncoders.Where(IsHardwareEncoderId).ToHashSet(StringComparer.Ordinal);
                    var candidateHw = vr.VerifiedGpuEncoders.ToHashSet(StringComparer.Ordinal);
                    var lost = existingHw.Except(candidateHw).ToList();
                    var gained = candidateHw.Except(existingHw).ToList();
                    if (lost.Count > 0)
                    {
                        score -= 220 * lost.Count;
                        confidence = FfmpegCompatibilityConfidence.Low;
                        notes.Add($"Regresses working GPU encoder(s): {string.Join(", ", lost)}.");
                    }
                    if (gained.Count > 0)
                    {
                        score += (mode == FfmpegUpdateMode.MaximumHardwareSupport ? 110 : 45) * gained.Count;
                        notes.Add($"Enables additional GPU encoder(s): {string.Join(", ", gained)}.");
                    }
                    if (lost.Count == 0) confidence = FfmpegCompatibilityConfidence.High;
                }
            }

            // 6. Distinct mode-specific weighting so every FfmpegUpdateMode chooses the right build!
            bool isMaster = c.Channel.Contains("Master", StringComparison.OrdinalIgnoreCase) || c.Version.Contains("master", StringComparison.OrdinalIgnoreCase);
            bool isStable = !isMaster && (c.Channel.Contains("Stable", StringComparison.OrdinalIgnoreCase) || c.Channel.Contains("Release", StringComparison.OrdinalIgnoreCase) || c.IsPackageManaged);
            var (major, minor) = ParseFfmpegVersionPair(c.Version);

            switch (mode)
            {
                case FfmpegUpdateMode.LatestStable:
                    if (isMaster)
                    {
                        score -= 120;
                        notes.Add("Git Master development build deprioritized in Latest Stable mode.");
                    }
                    else if (isStable && !c.IsPackageManaged)
                    {
                        score += 130 + major * 45 + minor * 5;
                        confidence = FfmpegCompatibilityConfidence.High;
                        notes.Add($"Latest Stable mode: prioritizes newest official stable release ({c.Version}).");
                    }
                    else
                    {
                        score += major * 20 + minor * 2;
                    }
                    break;

                case FfmpegUpdateMode.MaximumHardwareSupport:
                    score += c.SupportedHardwareApis.Count * 35;
                    score += isStable ? 40 : 20;
                    score += major * 4;
                    if (!c.IsPackageManaged && profile.OperatingSystemName.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                        score += 60;
                    notes.Add($"Maximum Hardware Support mode: ranked by verified GPU APIs ({string.Join(", ", c.SupportedHardwareApis)}).");
                    break;

                case FfmpegUpdateMode.CustomPrivateImport:
                    if (isCustomCandidate)
                    {
                        score += 500;
                        confidence = FfmpegCompatibilityConfidence.High;
                        notes.Add("Custom Private Import mode: active user-imported FFmpeg build prioritized.");
                    }
                    else
                    {
                        score -= 150;
                        notes.Add("Custom Private Import mode active — click 'Import Custom FFmpeg Folder' to use your own build.");
                    }
                    break;

                case FfmpegUpdateMode.LegacyCompatibility:
                    if (isMaster || major >= 9)
                    {
                        score -= 140;
                        notes.Add("Newer bleeding-edge branch deprioritized in Legacy Compatibility mode.");
                    }
                    else if (major is >= 5 and <= 7)
                    {
                        score += 180 - (major - 5) * 15;
                        confidence = FfmpegCompatibilityConfidence.High;
                        notes.Add($"Legacy Compatibility mode: older branch ({c.Version}) preferred for aging drivers & legacy flags.");
                    }
                    else
                    {
                        score += 60;
                    }
                    break;

                case FfmpegUpdateMode.SmartCompatible:
                default:
                    score += isStable ? 70 : 15;
                    score += major * 8 + minor;
                    break;
            }

            if (confidence == FfmpegCompatibilityConfidence.Unknown)
                confidence = FfmpegCompatibilityConfidence.Medium;

            var note = notes.Count > 0 ? string.Join(" ", notes) : "Compatible trusted build.";
            ranked.Add(c with { RankScore = score, Confidence = confidence, RecommendationNote = note });
        }

        return ranked.OrderByDescending(x => x.RankScore).ToList();
    }

    public static FfmpegCompatibilityComparison CompareAgainstBaseline(
        FfmpegValidationReport? baseline,
        FfmpegValidationReport candidate)
    {
        var baseEncs = baseline != null
            ? baseline.VerifiedCpuEncoders.Concat(baseline.VerifiedGpuEncoders).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var candEncs = candidate.VerifiedCpuEncoders.Concat(candidate.VerifiedGpuEncoders).ToHashSet(StringComparer.Ordinal);

        var preserved = baseEncs.Intersect(candEncs).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var newlyEnabled = candEncs.Except(baseEncs).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var lost = baseEncs.Except(candEncs).OrderBy(x => x, StringComparer.Ordinal).ToList();

        var warnings = new List<string>(candidate.Warnings);
        if (lost.Count > 0)
            warnings.Add($"Candidate would lose previously working encoder(s): {string.Join(", ", lost)}.");

        bool preserves = lost.Count == 0 && candidate.Passed;
        bool improvesHw = newlyEnabled.Any(IsHardwareEncoderId);
        var summary = !candidate.Passed
            ? $"Candidate failed validation ({string.Join("; ", candidate.FailedChecks.Take(3))})."
            : lost.Count > 0
                ? $"Candidate loses {lost.Count} working encoder(s) ({string.Join(", ", lost)}) — blocked unless explicitly approved."
                : newlyEnabled.Count > 0
                    ? $"Candidate preserves all {preserved.Count} baseline encoder(s) and adds {newlyEnabled.Count} new encoder(s) ({string.Join(", ", newlyEnabled)})."
                    : $"Candidate verified and preserves all {preserved.Count} working encoder(s).";

        return new FfmpegCompatibilityComparison(preserves, improvesHw, preserved, newlyEnabled, lost, warnings, summary);
    }

    public static bool IsHardwareEncoderId(string encoderId)
        => encoderId.EndsWith("_nvenc", StringComparison.Ordinal) ||
           encoderId.EndsWith("_amf", StringComparison.Ordinal) ||
           encoderId.EndsWith("_qsv", StringComparison.Ordinal) ||
           encoderId.EndsWith("_vaapi", StringComparison.Ordinal);

    public static int ParseFfmpegMajorVersion(string version)
        => ParseFfmpegVersionPair(version).Major;

    public static (int Major, int Minor) ParseFfmpegVersionPair(string version)
    {
        var m = Regex.Match(version ?? "", @"(?:^|[^\d])(\d+)\.(\d+)");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var major) && int.TryParse(m.Groups[2].Value, out var minor))
            return (major, minor);
        return (0, 0);
    }

    public static Version? ParseDriverVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = Regex.Match(raw, @"(\d+)\.(\d+)(?:\.(\d+))?");
        if (!m.Success) return null;
        int maj = int.Parse(m.Groups[1].Value);
        int min = int.Parse(m.Groups[2].Value);
        return m.Groups[3].Success ? new Version(maj, min, int.Parse(m.Groups[3].Value)) : new Version(maj, min);
    }

    public static string NormalizeArch(string arch) => (arch ?? "").Trim().ToLowerInvariant() switch
    {
        "x64" or "amd64" or "x86_64" or "win64" or "linux64" => "x64",
        "arm64" or "aarch64" or "linuxarm64" or "winarm64" => "arm64",
        "x86" or "i686" => "x86",
        var other => other
    };

    public static bool IsApprovedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        return ApprovedDownloadHosts.Contains(uri.Host);
    }

    public static IReadOnlyList<string> DiscoverGpuRuntimeLibraries()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (OperatingSystem.IsLinux())
        {
            var multiArch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "aarch64-linux-gnu",
                Architecture.X64 => "x86_64-linux-gnu",
                _ => ""
            };
            var searchRoots = new List<string>
            {
                "/usr/lib64",
                "/usr/lib",
                "/lib64",
                "/lib"
            };
            if (!string.IsNullOrEmpty(multiArch))
            {
                searchRoots.Insert(0, $"/usr/lib/{multiArch}");
                searchRoots.Insert(1, $"/lib/{multiArch}");
            }

            string[] libTargets =
            [
                "dri/iHD_drv_video.so",
                "dri/i965_drv_video.so",
                "dri/radeonsi_drv_video.so",
                "dri/nouveau_drv_video.so",
                "libva.so.2",
                "libva-drm.so.2",
                "libmfxhw64.so.1",
                "libvpl.so.2",
                "libamfrt64.so.1",
                "libcuda.so.1",
                "libnvidia-encode.so.1"
            ];

            foreach (var root in searchRoots.Distinct(StringComparer.Ordinal))
            {
                if (!Directory.Exists(root)) continue;
                foreach (var rel in libTargets)
                {
                    var p = Path.Combine(root, rel);
                    if (File.Exists(p)) found.Add(p);
                }
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            var sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
            if (!string.IsNullOrWhiteSpace(sys32) && Directory.Exists(sys32))
            {
                foreach (var dll in new[] { "nvcuda.dll", "nvEncodeAPI64.dll", "nvEncodeAPI.dll", "amfrt64.dll", "libmfx64-1.dll", "libvpl.dll" })
                {
                    var p = Path.Combine(sys32, dll);
                    if (File.Exists(p)) found.Add(p);
                }
            }
        }

        return found.OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    private static (string Name, string Release) ReadLinuxOsRelease()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/etc/os-release"))
            return (OperatingSystem.IsWindows() ? "Windows" : "Unknown", Environment.OSVersion.Version.ToString());
        try
        {
            string name = "Linux", release = "";
            foreach (var line in File.ReadAllLines("/etc/os-release"))
            {
                if (line.StartsWith("NAME=", StringComparison.Ordinal)) name = line[5..].Trim().Trim('"');
                else if (line.StartsWith("VERSION_ID=", StringComparison.Ordinal)) release = line[11..].Trim().Trim('"');
            }
            return (name, release);
        }
        catch { return ("Linux", ""); }
    }

    private static string ReadKernelVersion()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/sys/kernel/osrelease"))
        {
            try { return File.ReadAllText("/proc/sys/kernel/osrelease").Trim(); }
            catch { }
        }
        return Environment.OSVersion.Version.ToString();
    }

    private static string DetectCpuInstructionHints()
    {
        var hints = new List<string>();
        if (Avx2.IsSupported) hints.Add("AVX2");
        else if (Avx.IsSupported) hints.Add("AVX");
        if (Sse42.IsSupported) hints.Add("SSE4.2");
        if (AdvSimd.IsSupported) hints.Add("NEON");
        return hints.Count > 0 ? string.Join(", ", hints) : RuntimeInformation.ProcessArchitecture.ToString();
    }

    private static bool CanAccessRenderNode(string path)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(path)) return false;
        try
        {
            using var fs = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Discovers trusted FFmpeg builds from approved sources listed on https://ffmpeg.org/download.html
/// (BtbN GitHub Releases with published checksums.sha256, Gyan official Windows releases, and Linux distro packages).
/// </summary>
public sealed class FfmpegCandidateDiscoveryService
{
    private readonly HttpClient http;

    public FfmpegCandidateDiscoveryService(HttpMessageHandler? handler = null)
    {
        http = handler != null ? new HttpClient(handler) : new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(25);
        http.DefaultRequestHeaders.Add("User-Agent", AppConstants.UserAgent);
    }

    public async Task<IReadOnlyList<FfmpegCandidate>> DiscoverTrustedCandidatesAsync(
        MachineCompatibilityProfile profile,
        CancellationToken token = default,
        string? appDataDir = null)
    {
        var list = new List<FfmpegCandidate>();
        var arch = FfmpegCompatibilityService.NormalizeArch(profile.CpuArchitecture);

        // 0. Include verified System FFmpeg + FFprobe pair when HybridAutomatic / SystemPreferred mode allows it
        if (Isuru.VC.Core.Dependencies.ManagedToolRegistry.Default.ResolutionMode !=
            Isuru.VC.Core.Dependencies.DependencyResolutionMode.PrivateOnly)
        {
            try
            {
                var installSvc = new FfmpegInstallationService(appDataDir);
                var sysPair = await installSvc.ResolveSystemPairAsync(token);
                if (sysPair is { IsValidPair: true })
                {
                    var sysMajor = FfmpegCompatibilityService.ParseFfmpegMajorVersion(sysPair.ShortVersion);
                    var hwApis = new List<string> { "cpu" };
                    if (profile.HasIntelGpu || profile.HasAmdGpu || profile.HasVaapiDrivers) hwApis.Add("vaapi");
                    if (profile.HasIntelGpu && (profile.HasIntelMediaSdkRuntime || profile.HasIntelOneVplRuntime)) hwApis.Add("qsv");
                    if (profile.HasNvidiaGpu) hwApis.Add("nvenc");

                    list.Add(new FfmpegCandidate(
                        BuildId: sysPair.BuildId,
                        Version: sysPair.ShortVersion,
                        Provider: $"System Package ({profile.LinuxDistroName} / OS)",
                        Channel: "System Verified",
                        ReleaseDate: sysPair.VerifiedAt,
                        OperatingSystemName: profile.OperatingSystemName,
                        Architecture: arch,
                        DownloadUrl: "",
                        ExpectedSha256: sysPair.FfmpegSha256,
                        ChecksumSourceUrl: null,
                        BuildConfiguration: sysPair.BuildConfiguration,
                        AvailableEncoders: sysPair.VerifiedWorkingEncoders ?? [],
                        AvailableDecoders: [],
                        AvailableFilters: [],
                        SupportedHardwareApis: hwApis,
                        KnownDriverRequirements: "Dynamically linked with host OS graphics & VA-API/QSV drivers",
                        MinimumNvidiaDriver: FfmpegCompatibilityService.KnownMinimumNvidiaDriverForFfmpeg(sysPair.ShortVersion),
                        SharedLibraryRequirements: "Managed by OS package manager",
                        SecurityStatus: sysMajor >= 6 ? FfmpegSecurityStatus.Supported : FfmpegSecurityStatus.Maintenance,
                        Confidence: FfmpegCompatibilityConfidence.High,
                        LicenseSummary: "Distribution package (GPL/LGPL)",
                        IsTrustedSource: true,
                        IsPackageManaged: true));
                }
            }
            catch { }
        }

        // 0b. Include any existing user-imported Custom Private FFmpeg build so CustomPrivateImport mode can select it
        try
        {
            var manifest = FfmpegInstallationManifest.Load(appDataDir);
            foreach (var cust in manifest.ManagedInstallations.Where(m => m.IsCustom && File.Exists(m.FfmpegPath) && File.Exists(m.FfprobePath)))
            {
                list.Add(new FfmpegCandidate(
                    BuildId: cust.BuildId,
                    Version: cust.ShortVersion,
                    Provider: "Custom Private Import",
                    Channel: "Custom",
                    ReleaseDate: cust.VerifiedAt,
                    OperatingSystemName: profile.OperatingSystemName,
                    Architecture: arch,
                    DownloadUrl: "",
                    ExpectedSha256: cust.FfmpegSha256,
                    ChecksumSourceUrl: null,
                    BuildConfiguration: cust.BuildConfiguration,
                    AvailableEncoders: cust.VerifiedWorkingEncoders ?? [],
                    AvailableDecoders: [],
                    AvailableFilters: [],
                    SupportedHardwareApis: ["cpu", "vaapi", "qsv", "nvenc", "amf"],
                    KnownDriverRequirements: "User-imported custom FFmpeg build",
                    MinimumNvidiaDriver: null,
                    SharedLibraryRequirements: "Local private import",
                    SecurityStatus: FfmpegSecurityStatus.Supported,
                    Confidence: FfmpegCompatibilityConfidence.High,
                    LicenseSummary: "User-supplied build",
                    IsTrustedSource: true,
                    IsPackageManaged: false));
            }
        }
        catch { }

        // 1. Discover BtbN official GitHub Release builds (https://github.com/BtbN/FFmpeg-Builds/releases)
        try
        {
            var btbn = await FetchBtbnCandidatesAsync(profile.OperatingSystemName, arch, token);
            list.AddRange(btbn);
        }
        catch { }

        // 2. On Windows x64, also include official Gyan release build metadata (https://www.gyan.dev/ffmpeg/builds/)
        if (profile.OperatingSystemName.Equals("Windows", StringComparison.OrdinalIgnoreCase) && arch == "x64")
        {
            try
            {
                var gyan = await FetchGyanReleaseCandidateAsync(token);
                if (gyan != null) list.Add(gyan);
            }
            catch { }
        }

        return list;
    }

    private async Task<List<FfmpegCandidate>> FetchBtbnCandidatesAsync(string osName, string arch, CancellationToken token)
    {
        var result = new List<FfmpegCandidate>();
        using var resp = await http.GetAsync("https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/latest", token);
        if (!resp.IsSuccessStatusCode) return result;

        var json = await resp.Content.ReadAsStringAsync(token);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return result;

        DateTimeOffset? publishedAt = doc.RootElement.TryGetProperty("published_at", out var pubProp) &&
                                      DateTimeOffset.TryParse(pubProp.GetString(), out var parsedDate)
            ? parsedDate
            : null;

        // Parse checksums.sha256 if published alongside assets
        var checksums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? checksumUrl = null;
        foreach (var a in assets.EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            if (name.Equals("checksums.sha256", StringComparison.OrdinalIgnoreCase))
            {
                checksumUrl = a.GetProperty("browser_download_url").GetString();
                if (!string.IsNullOrWhiteSpace(checksumUrl) && FfmpegCompatibilityService.IsApprovedDownloadUrl(checksumUrl))
                {
                    try
                    {
                        var csText = await http.GetStringAsync(checksumUrl, token);
                        foreach (var line in csText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var parts = Regex.Split(line.Trim(), @"\s+");
                            if (parts.Length >= 2 && parts[0].Length == 64)
                                checksums[parts[1].TrimStart('*')] = parts[0].ToLowerInvariant();
                        }
                    }
                    catch { }
                }
            }
        }

        var osToken = osName.Equals("Windows", StringComparison.OrdinalIgnoreCase)
            ? (arch == "arm64" ? "winarm64" : "win64")
            : (arch == "arm64" ? "linuxarm64" : "linux64");

        foreach (var a in assets.EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            var url = a.GetProperty("browser_download_url").GetString() ?? "";
            if (!name.Contains(osToken, StringComparison.OrdinalIgnoreCase)) continue;
            if (!name.Contains("-gpl", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Contains("-shared", StringComparison.OrdinalIgnoreCase)) continue; // keep self-contained bin/ffmpeg + bin/ffprobe
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase)) continue;
            if (!FfmpegCompatibilityService.IsApprovedDownloadUrl(url)) continue;

            // Match versioned stable branches like ffmpeg-n7.1-latest-win64-gpl-7.1.zip or master
            var verMatch = Regex.Match(name, @"ffmpeg-n(\d+\.\d+)", RegexOptions.IgnoreCase);
            var isMaster = name.Contains("master", StringComparison.OrdinalIgnoreCase);
            var version = verMatch.Success ? verMatch.Groups[1].Value : (isMaster ? "master-git" : "latest");
            var channel = verMatch.Success ? $"Stable {version}" : "Git Master";

            checksums.TryGetValue(name, out var expectedSha);
            if (string.IsNullOrWhiteSpace(expectedSha) && a.TryGetProperty("digest", out var digProp))
            {
                var dig = digProp.GetString();
                if (!string.IsNullOrWhiteSpace(dig) && dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    expectedSha = dig["sha256:".Length..].ToLowerInvariant();
            }

            var minNv = FfmpegCompatibilityService.KnownMinimumNvidiaDriverForFfmpeg(version);
            string[] hwApis = osName.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                ? (arch == "x64" ? ["nvenc", "qsv", "amf", "cpu"] : ["cpu"])
                : ["nvenc", "vaapi", "qsv", "cpu"];

            result.Add(new FfmpegCandidate(
                BuildId: $"btbn-{version}-{osToken}",
                Version: version,
                Provider: "BtbN FFmpeg-Builds (Official)",
                Channel: channel,
                ReleaseDate: publishedAt,
                OperatingSystemName: osName,
                Architecture: arch,
                DownloadUrl: url,
                ExpectedSha256: expectedSha,
                ChecksumSourceUrl: checksumUrl,
                BuildConfiguration: null,
                AvailableEncoders: [],
                AvailableDecoders: [],
                AvailableFilters: [],
                SupportedHardwareApis: hwApis,
                KnownDriverRequirements: minNv != null ? $"NVENC may require NVIDIA driver {minNv}+" : "Verify via staged runtime test",
                MinimumNvidiaDriver: minNv,
                SharedLibraryRequirements: osName.Equals("Linux", StringComparison.OrdinalIgnoreCase) ? "glibc 2.28+ static build (verify VA-API on host)" : "Windows 10/11",
                SecurityStatus: isMaster ? FfmpegSecurityStatus.Supported : (FfmpegCompatibilityService.ParseFfmpegMajorVersion(version) >= 7 ? FfmpegSecurityStatus.Supported : FfmpegSecurityStatus.Maintenance),
                Confidence: FfmpegCompatibilityConfidence.Medium,
                LicenseSummary: "GPLv3 (BtbN official build listed on ffmpeg.org)",
                IsTrustedSource: true));
        }

        return result;
    }

    private async Task<FfmpegCandidate?> FetchGyanReleaseCandidateAsync(CancellationToken token)
    {
        var ver = (await http.GetStringAsync("https://www.gyan.dev/ffmpeg/builds/release-version", token)).Trim();
        if (string.IsNullOrWhiteSpace(ver) || ver.Length > 32) return null;

        string? sha = null;
        const string shaUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256";
        try
        {
            var raw = (await http.GetStringAsync(shaUrl, token)).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (raw is { Length: 64 }) sha = raw.ToLowerInvariant();
        }
        catch { }

        var minNv = FfmpegCompatibilityService.KnownMinimumNvidiaDriverForFfmpeg(ver);
        return new FfmpegCandidate(
            BuildId: $"gyan-release-{ver}-win64",
            Version: ver,
            Provider: "Gyan.dev (Official Windows)",
            Channel: "Stable Release",
            ReleaseDate: null,
            OperatingSystemName: "Windows",
            Architecture: "x64",
            DownloadUrl: "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
            ExpectedSha256: sha,
            ChecksumSourceUrl: shaUrl,
            BuildConfiguration: null,
            AvailableEncoders: [],
            AvailableDecoders: [],
            AvailableFilters: [],
            SupportedHardwareApis: ["nvenc", "qsv", "amf", "cpu"],
            KnownDriverRequirements: minNv != null ? $"NVENC may require NVIDIA driver {minNv}+" : "Verify via staged runtime test",
            MinimumNvidiaDriver: minNv,
            SharedLibraryRequirements: "Windows 10/11 x64 self-contained static build",
            SecurityStatus: FfmpegSecurityStatus.Supported,
            Confidence: FfmpegCompatibilityConfidence.High,
            LicenseSummary: "GPLv3 (gyan.dev official build listed on ffmpeg.org)",
            IsTrustedSource: true);
    }
}
