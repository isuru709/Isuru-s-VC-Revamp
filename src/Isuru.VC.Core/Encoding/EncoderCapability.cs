namespace Isuru.VC.Core.Capabilities;

public enum EncoderVerificationStatus
{
    Checking,
    Available,
    NotCompiledIntoFfmpeg,
    HardwareNotFound,
    OldDriver,
    DriverOrRuntimeUnavailable,
    MissingSharedLibrary,
    PermissionDenied,
    UnsupportedCodec,
    UnsupportedProfile,
    UnsupportedBitDepth,
    WrongGpuDevice,
    InvalidEncoderArgument,
    ResourceExhausted,
    ProbeFailed,
    TimedOut
}

public sealed record GpuDeviceInfo(
    string Vendor,
    string Name,
    string? PciId,
    string? RenderNode,
    string? DriverHint,
    int? VendorDeviceIndex = null);

public sealed record UsableDeviceOption(
    string DeviceId,
    string DeviceName,
    string Vendor,
    bool Supports8Bit,
    bool Supports10Bit,
    bool Supports12Bit = false)
{
    public override string ToString() => $"{Vendor} • {DeviceName} ({DeviceId})";
}

public sealed record ProfileCapabilityResult(
    Mode Mode,
    int BitDepth,
    string? DeviceId,
    bool Supported,
    EncoderVerificationStatus Status,
    string? FailureReason);

public sealed record HardwareEnvironment(
    string OperatingSystemName,
    IReadOnlyList<GpuDeviceInfo> Gpus,
    bool HasNvidiaGpu,
    bool HasAmdGpu,
    bool HasIntelGpu,
    bool HasNvidiaSmi,
    bool HasVainfo,
    bool HasIntelMediaRuntime,
    bool HasAmdRuntime,
    string Signature);

public sealed record EncoderCapability(
    string EncoderId,
    string DisplayName,
    string Family,
    string HardwareVendor,
    string DeviceName,
    string? DeviceIdentifier,
    bool CompiledInFfmpeg,
    EncoderVerificationStatus Status,
    bool Supports8Bit,
    bool Supports10Bit,
    string? FailureReason,
    DateTimeOffset LastChecked,
    string FfmpegVersion,
    bool Supports12Bit = false,
    IReadOnlyList<UsableDeviceOption>? UsableDevices = null,
    string? CorrectiveAction = null)
{
    public bool IsUsable => Status == EncoderVerificationStatus.Available && (Supports8Bit || Supports10Bit || Supports12Bit);

    public string BitDepthSummary
    {
        get
        {
            var parts = new List<string>();
            if (Supports8Bit) parts.Add("8-bit");
            if (Supports10Bit) parts.Add("10-bit");
            if (Supports12Bit) parts.Add("12-bit");
            return parts.Count switch
            {
                0 => "None",
                1 => parts[0] + " only",
                _ => string.Join(", ", parts)
            };
        }
    }

    public string StatusDisplay => Status switch
    {
        EncoderVerificationStatus.Available => string.IsNullOrWhiteSpace(DeviceIdentifier)
            ? "Available"
            : $"Available ({Path.GetFileName(DeviceIdentifier)})",
        EncoderVerificationStatus.Checking => "Checking…",
        EncoderVerificationStatus.NotCompiledIntoFfmpeg => "Not compiled into FFmpeg",
        EncoderVerificationStatus.HardwareNotFound => "Hardware not found",
        EncoderVerificationStatus.OldDriver => "Driver update required",
        EncoderVerificationStatus.DriverOrRuntimeUnavailable => "Driver / runtime unavailable",
        EncoderVerificationStatus.MissingSharedLibrary => "Missing shared library",
        EncoderVerificationStatus.PermissionDenied => "Permission denied",
        EncoderVerificationStatus.UnsupportedCodec => "Unsupported codec on device",
        EncoderVerificationStatus.UnsupportedProfile => "Unsupported encoding profile",
        EncoderVerificationStatus.UnsupportedBitDepth => "Unsupported bit depth",
        EncoderVerificationStatus.WrongGpuDevice => "Wrong GPU device selected",
        EncoderVerificationStatus.InvalidEncoderArgument => "Invalid encoder argument",
        EncoderVerificationStatus.ResourceExhausted => "GPU session/memory exhausted",
        EncoderVerificationStatus.TimedOut => "Probe timed out",
        _ => "Probe failed"
    };
}

public sealed record HardwareProbeReport(
    HardwareEnvironment Environment,
    string? FfmpegPath,
    string FfmpegVersion,
    IReadOnlyList<EncoderCapability> Capabilities,
    string? RecommendedEncoderId,
    DateTimeOffset CheckedAt,
    bool FromCache,
    string? BinaryFingerprint = null,
    int SchemaVersion = AppConstants.EncoderPresetSchemaVersion);
