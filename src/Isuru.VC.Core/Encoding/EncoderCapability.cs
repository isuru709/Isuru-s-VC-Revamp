namespace Isuru.VC.Core.Capabilities;

public enum EncoderVerificationStatus
{
    Checking,
    Available,
    NotCompiledIntoFfmpeg,
    HardwareNotFound,
    DriverOrRuntimeUnavailable,
    PermissionDenied,
    UnsupportedCodec,
    ProbeFailed,
    TimedOut
}

public sealed record GpuDeviceInfo(
    string Vendor,
    string Name,
    string? PciId,
    string? RenderNode,
    string? DriverHint);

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
    string FfmpegVersion)
{
    public bool IsUsable => Status == EncoderVerificationStatus.Available && (Supports8Bit || Supports10Bit);

    public string BitDepthSummary => (Supports8Bit, Supports10Bit) switch
    {
        (true, true) => "8-bit, 10-bit",
        (true, false) => "8-bit only",
        (false, true) => "10-bit only",
        _ => "None"
    };

    public string StatusDisplay => Status switch
    {
        EncoderVerificationStatus.Available => string.IsNullOrWhiteSpace(DeviceIdentifier)
            ? "Available"
            : $"Available ({Path.GetFileName(DeviceIdentifier)})",
        EncoderVerificationStatus.Checking => "Checking…",
        EncoderVerificationStatus.NotCompiledIntoFfmpeg => "Not compiled into FFmpeg",
        EncoderVerificationStatus.HardwareNotFound => "Hardware not found",
        EncoderVerificationStatus.DriverOrRuntimeUnavailable => "Driver / runtime unavailable",
        EncoderVerificationStatus.PermissionDenied => "Permission denied",
        EncoderVerificationStatus.UnsupportedCodec => "Unsupported codec on device",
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
    bool FromCache);
