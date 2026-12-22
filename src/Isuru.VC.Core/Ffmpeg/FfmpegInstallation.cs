using System.Text.Json;
using System.Text.Json.Serialization;
using Isuru.VC.Core.Capabilities;

namespace Isuru.VC.Core.Ffmpeg;

public enum FfmpegUpdateMode
{
    SmartCompatible,
    LatestStable,
    MaximumHardwareSupport,
    SystemManaged,
    CustomInstallation,
    LegacyCompatibility
}

public enum FfmpegOperationStage
{
    Idle,
    DiscoveringCandidates,
    Downloading,
    VerifyingIntegrity,
    TestingExecutable,
    TestingCpuEncoders,
    TestingGpuEncoders,
    TestingAppFunctionality,
    Activating,
    RollingBack,
    Completed,
    Failed
}

public enum FfmpegSecurityStatus
{
    Supported,
    Maintenance,
    LegacySecurityWarning,
    EndOfLife,
    Unknown
}

public enum FfmpegCompatibilityConfidence
{
    High,
    Medium,
    Low,
    Incompatible,
    Unknown
}

/// <summary>
/// Strongly typed, paired FFmpeg + FFprobe installation pinned for the duration of media jobs.
/// </summary>
public sealed record FfmpegInstallation(
    string BuildId,
    string FfmpegPath,
    string FfprobePath,
    string FfmpegVersion,
    string FfprobeVersion,
    string BuildConfiguration,
    string InstallSource,
    string Channel,
    string OperatingSystemName,
    string Architecture,
    string FfmpegSha256,
    string FfprobeSha256,
    bool IsPackageManaged,
    bool IsApplicationManaged,
    bool IsCustom,
    bool IsValidPair,
    string? ValidationError,
    DateTimeOffset VerifiedAt,
    IReadOnlyList<string>? VerifiedWorkingEncoders = null)
{
    [JsonIgnore]
    public string DirectoryPath => Path.GetDirectoryName(FfmpegPath) ?? "";

    [JsonIgnore]
    public string ShortVersion
    {
        get
        {
            var m = System.Text.RegularExpressions.Regex.Match(FfmpegVersion ?? "", @"ffmpeg version\s+(\S+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : (string.IsNullOrWhiteSpace(FfmpegVersion) ? "unknown" : FfmpegVersion);
        }
    }

    [JsonIgnore]
    public string IdentityFingerprint => $"{FfmpegPath}|{FfmpegSha256}|{FfprobePath}|{FfprobeSha256}|{BuildConfiguration}";
}

public sealed record MachineCompatibilityProfile(
    string OperatingSystemName,
    string OperatingSystemVersion,
    string LinuxDistroName,
    string LinuxDistroRelease,
    string KernelVersion,
    string CpuArchitecture,
    string CpuInstructionHints,
    IReadOnlyList<GpuDeviceInfo> Gpus,
    string? NvidiaDriverVersion,
    Version? NvidiaDriverParsed,
    bool HasNvidiaCudaRuntime,
    bool HasAmdAmfRuntime,
    bool HasIntelMediaSdkRuntime,
    bool HasIntelOneVplRuntime,
    bool HasVaapiDrivers,
    IReadOnlyList<string> RenderNodes,
    IReadOnlyDictionary<string, bool> RenderNodePermissions,
    IReadOnlyList<string> DetectedSharedLibraries,
    FfmpegInstallation? ExistingInstallation,
    IReadOnlyList<string> ExistingWorkingEncoders,
    string Fingerprint)
{
    public bool HasNvidiaGpu => Gpus.Any(g => g.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase));
    public bool HasAmdGpu => Gpus.Any(g => g.Vendor.Equals("AMD", StringComparison.OrdinalIgnoreCase));
    public bool HasIntelGpu => Gpus.Any(g => g.Vendor.Equals("Intel", StringComparison.OrdinalIgnoreCase));
}

public sealed record FfmpegCandidate(
    string BuildId,
    string Version,
    string Provider,
    string Channel,
    DateTimeOffset? ReleaseDate,
    string OperatingSystemName,
    string Architecture,
    string DownloadUrl,
    string? ExpectedSha256,
    string? ChecksumSourceUrl,
    string? BuildConfiguration,
    IReadOnlyList<string> AvailableEncoders,
    IReadOnlyList<string> AvailableDecoders,
    IReadOnlyList<string> AvailableFilters,
    IReadOnlyList<string> SupportedHardwareApis,
    string? KnownDriverRequirements,
    Version? MinimumNvidiaDriver,
    string? SharedLibraryRequirements,
    FfmpegSecurityStatus SecurityStatus,
    FfmpegCompatibilityConfidence Confidence,
    string LicenseSummary,
    bool IsTrustedSource,
    bool IsPackageManaged = false,
    double RankScore = 0,
    string? RecommendationNote = null,
    FfmpegValidationReport? ValidationResult = null)
{
    [JsonIgnore]
    public string IntegrityLabel => !string.IsNullOrWhiteSpace(ExpectedSha256)
        ? "Published SHA-256"
        : !string.IsNullOrWhiteSpace(ChecksumSourceUrl)
            ? "Upstream checksum file"
            : "Checksum unavailable upstream";
}

public sealed record FfmpegValidationReport(
    bool Passed,
    FfmpegInstallation? Installation,
    bool FfmpegVersionOk,
    bool FfprobeVersionOk,
    bool PairConsistent,
    bool RequiredMuxersOk,
    bool RequiredAudioEncodersOk,
    bool RequiredFiltersAndLibassOk,
    bool SoftwareH264Ok,
    bool SoftwareH265Ok,
    bool Mp3ExtractionOk,
    bool SubtitleBurnInOk,
    bool MkvSubtitleMuxOk,
    bool Mp4SubtitleMuxOk,
    bool ProgressParsingOk,
    bool FfprobeInspectionOk,
    IReadOnlyList<string> VerifiedCpuEncoders,
    IReadOnlyList<string> VerifiedGpuEncoders,
    IReadOnlyList<string> FailedChecks,
    IReadOnlyList<string> Warnings,
    DateTimeOffset TestedAt);

public sealed record FfmpegCompatibilityComparison(
    bool CandidatePreservesExistingCapabilities,
    bool CandidateImprovesHardwareSupport,
    IReadOnlyList<string> PreservedEncoders,
    IReadOnlyList<string> NewlyEnabledEncoders,
    IReadOnlyList<string> LostEncoders,
    IReadOnlyList<string> Warnings,
    string Summary);

public sealed class FfmpegInstallationManifest
{
    public string? ActiveBuildId { get; set; }
    public string? PreviousBuildId { get; set; }
    public FfmpegUpdateMode UpdateMode { get; set; } = FfmpegUpdateMode.SmartCompatible;
    public string? CustomFfmpegDirectory { get; set; }
    public bool PreferSystemFfmpeg { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public List<FfmpegInstallation> ManagedInstallations { get; set; } = [];
    public List<FfmpegHistoryEntry> History { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string ManagedRootDirectory(string? appDataDir = null)
        => Path.Combine(appDataDir ?? AppConstants.DefaultAppDataDirectory(), "tools", "ffmpeg");

    public static string ActiveManifestPath(string? appDataDir = null)
        => Path.Combine(ManagedRootDirectory(appDataDir), "active-installation.json");

    public static string HistoryPath(string? appDataDir = null)
        => Path.Combine(ManagedRootDirectory(appDataDir), "installation-history.json");

    public static string InstallationsDirectory(string? appDataDir = null)
        => Path.Combine(ManagedRootDirectory(appDataDir), "installations");

    public static string StagingDirectory(string? appDataDir = null)
        => Path.Combine(ManagedRootDirectory(appDataDir), "staging");

    public static FfmpegInstallationManifest Load(string? appDataDir = null)
    {
        var activePath = ActiveManifestPath(appDataDir);
        var histPath = HistoryPath(appDataDir);
        FfmpegInstallationManifest manifest;
        try
        {
            manifest = File.Exists(activePath)
                ? JsonSerializer.Deserialize<FfmpegInstallationManifest>(File.ReadAllText(activePath), JsonOptions) ?? new()
                : new();
        }
        catch
        {
            manifest = new();
        }

        try
        {
            if (File.Exists(histPath))
            {
                var hist = JsonSerializer.Deserialize<List<FfmpegHistoryEntry>>(File.ReadAllText(histPath), JsonOptions);
                if (hist is { Count: > 0 }) manifest.History = hist;
            }
        }
        catch { }

        return manifest;
    }

    public void Save(string? appDataDir = null)
    {
        var root = ManagedRootDirectory(appDataDir);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(InstallationsDirectory(appDataDir));
        Directory.CreateDirectory(StagingDirectory(appDataDir));

        var activePath = ActiveManifestPath(appDataDir);
        var activeTmp = $"{activePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(activeTmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(activeTmp, activePath, overwrite: true);

        var histPath = HistoryPath(appDataDir);
        var histTmp = $"{histPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(histTmp, JsonSerializer.Serialize(History.TakeLast(50).ToList(), JsonOptions));
        File.Move(histTmp, histPath, overwrite: true);
    }
}

public sealed record FfmpegHistoryEntry(
    DateTimeOffset Timestamp,
    string Action,
    string BuildId,
    string Version,
    string Source,
    bool Success,
    string Summary);
