using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Isuru.VC.Core;
using Isuru.VC.Core.Capabilities;

namespace Isuru.VC.Desktop.ViewModels;

public partial class HardwareDiagnosticsViewModel : ObservableObject, IDisposable
{
    private readonly EncoderCapabilityService service;
    private readonly Action<string> log;
    private readonly Action<string> setStatus;
    private readonly object scanLock = new();
    private CancellationTokenSource? scanCts;
    private long scanGeneration;
    private bool disposed;

    public ObservableCollection<GpuDeviceInfo> DetectedGpus { get; } = [];
    public ObservableCollection<EncoderCapability> Capabilities { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedDiagnosticReport), nameof(SelectedFfmpegCommand))]
    private EncoderCapability? selectedCapability;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScan))]
    private bool isScanning;
    [ObservableProperty] private string summaryText = "Detecting graphics hardware and probing encoders…";
    [ObservableProperty] private string recommendedText = "Detecting…";
    [ObservableProperty] private string ffmpegInfo = "";
    [ObservableProperty] private string privilegeStatusText = "";
    [ObservableProperty] private string drmPermissionText = "";

    public bool CanScan => !IsScanning;
    public HardwareProbeReport? LatestReport { get; private set; }
    public long ActiveScanGeneration => Interlocked.Read(ref scanGeneration);

    public string SelectedFfmpegCommand => SelectedCapability?.LastDiagnostic?.FormatCopyableCommand()
        ?? "Select an encoder in the table above to inspect its exact FFmpeg probe command.";

    public string SelectedDiagnosticReport => SelectedCapability?.LastDiagnostic?.FormatDiagnosticReport()
        ?? (SelectedCapability == null
            ? "Select an encoder above to view legacy vs compatible arguments, exit code, and failure classification."
            : $"Encoder: {SelectedCapability.EncoderId} | Status: {SelectedCapability.StatusDisplay} | Device: {SelectedCapability.DeviceName} | Bit depths: {SelectedCapability.BitDepthSummary}\nReason: {SelectedCapability.FailureReason ?? "Verified and ready"}\nCorrective Action: {SelectedCapability.CorrectiveAction ?? "None required"}");

    public event Action<HardwareProbeReport>? ReportUpdated;

    public HardwareDiagnosticsViewModel(EncoderCapabilityService service, Action<string> log, Action<string> setStatus)
    {
        this.service = service;
        this.log = log;
        this.setStatus = setStatus;
        RefreshPrivilegeDiagnostics();
    }

    public void RefreshPrivilegeDiagnostics()
    {
        var priv = Isuru.VC.Core.Dependencies.PrivilegeDiagnosticsService.Inspect();
        PrivilegeStatusText = priv.PrivilegeSummary;
        DrmPermissionText = string.IsNullOrWhiteSpace(priv.SafeRepairCommand)
            ? priv.DrmPermissionSummary
            : $"{priv.DrmPermissionSummary} — Repair: {priv.SafeRepairCommand}";
    }

    public async Task ScanAsync(bool forceRefresh)
    {
        if (disposed) return;

        long myGeneration = Interlocked.Increment(ref scanGeneration);
        CancellationTokenSource cts;
        CancellationTokenSource? oldCts;
        lock (scanLock)
        {
            oldCts = scanCts;
            cts = new CancellationTokenSource();
            scanCts = cts;
        }

        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
        }

        IsScanning = true;
        SummaryText = forceRefresh
            ? "Running fresh FFmpeg hardware encoder probes…"
            : "Checking graphics hardware and verifying FFmpeg encoders…";

        try
        {
            var report = await Task.Run(() => service.DetectAllAsync(forceRefresh, null, cts.Token), cts.Token);

            // Guard against race condition: ignore stale results from superseded scans
            if (disposed || Interlocked.Read(ref scanGeneration) != myGeneration)
                return;

            LatestReport = report;

            DetectedGpus.Clear();
            foreach (var gpu in report.Environment.Gpus) DetectedGpus.Add(gpu);

            Capabilities.Clear();
            foreach (var cap in report.Capabilities) Capabilities.Add(cap);
            SelectedCapability ??= Capabilities.FirstOrDefault(c => c.IsUsable) ?? Capabilities.FirstOrDefault();

            var usableCount = report.Capabilities.Count(c => c.IsUsable);
            var hwUsable = report.Capabilities.Count(c => c.IsUsable && c.Family != "cpu");
            FfmpegInfo = report.FfmpegPath == null
                ? "FFmpeg: NOT FOUND"
                : $"FFmpeg: {report.FfmpegVersion} ({report.FfmpegPath})";
            RecommendedText = report.RecommendedEncoderId is { } rec
                ? $"Recommended encoder: {rec}"
                : "No usable encoder verified";
            SummaryText = $"{usableCount} verified encoder(s) ({hwUsable} hardware) • {(report.FromCache ? "cached" : "fresh probe")} at {report.CheckedAt.ToLocalTime():HH:mm:ss}";

            log($"Hardware probe complete: {SummaryText}");
            ReportUpdated?.Invoke(report);
        }
        catch (OperationCanceledException)
        {
            // Only update status if NO newer scan superseded us
            if (!disposed && Interlocked.Read(ref scanGeneration) == myGeneration)
                SummaryText = "Hardware scan cancelled.";
        }
        catch (Exception ex)
        {
            if (!disposed && Interlocked.Read(ref scanGeneration) == myGeneration)
            {
                SummaryText = "Hardware detection error: " + ex.Message;
                log(SummaryText);
                setStatus(SummaryText);
            }
        }
        finally
        {
            // Critical race fix: ONLY the currently active scan generation may clear IsScanning!
            if (!disposed && Interlocked.Read(ref scanGeneration) == myGeneration)
                IsScanning = false;

            lock (scanLock)
            {
                if (ReferenceEquals(scanCts, cts))
                    scanCts = null;
            }
            try { cts.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Interlocked.Increment(ref scanGeneration);
        CancellationTokenSource? cts;
        lock (scanLock)
        {
            cts = scanCts;
            scanCts = null;
        }
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    [RelayCommand]
    private Task RefreshHardware() => ScanAsync(forceRefresh: true);

    [RelayCommand]
    private Task TestAllEncoders() => ScanAsync(forceRefresh: true);

    [RelayCommand]
    private async Task TestSelectedEncoder()
    {
        if (IsScanning || SelectedCapability == null) return;
        var enc = EncodingPlan.AllEncoders.FirstOrDefault(e => e.Id == SelectedCapability.EncoderId);
        if (enc == null) return;

        IsScanning = true;
        try
        {
            setStatus($"Probing {enc.Label}…");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var updated = await Task.Run(() => service.ProbeSingleAsync(enc, cts.Token), cts.Token);
            var idx = Capabilities.ToList().FindIndex(c => c.EncoderId == updated.EncoderId);
            if (idx >= 0) Capabilities[idx] = updated;
            SelectedCapability = updated;

            if (LatestReport != null)
            {
                var all = Capabilities.ToList();
                LatestReport = LatestReport with
                {
                    Capabilities = all,
                    RecommendedEncoderId = EncoderCapabilityService.ChooseRecommendedEncoder(all),
                    CheckedAt = DateTimeOffset.UtcNow,
                    FromCache = false
                };
                ReportUpdated?.Invoke(LatestReport);
            }

            var msg = updated.IsUsable
                ? $"{updated.DisplayName}: VERIFIED ({updated.BitDepthSummary})"
                : $"{updated.DisplayName}: {updated.StatusDisplay} — {updated.FailureReason}";
            setStatus(msg);
            log(msg);
        }
        catch (Exception ex)
        {
            setStatus("Probe error: " + ex.Message);
            log("Probe error: " + ex.Message);
        }
        finally
        {
            IsScanning = false;
        }
    }

    public string BuildDiagnosticReportText()
        => LatestReport != null
            ? EncoderCapabilityService.FormatDiagnosticReport(LatestReport)
            : "No hardware probe report available yet. Click 'Refresh hardware' first.";
}
