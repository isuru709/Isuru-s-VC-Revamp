using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Isuru.VC.Core;
using Isuru.VC.Core.Capabilities;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Ffmpeg;

namespace Isuru.VC.Desktop.ViewModels;

public sealed record FfmpegUpdateModeOption(FfmpegUpdateMode Mode, string Label, string Description)
{
    public override string ToString() => Label;
}

public partial class FfmpegCompatibilityViewModel : ObservableObject, IDisposable
{
    private readonly FfmpegInstallationService installService;
    private readonly FfmpegCandidateDiscoveryService discoveryService;
    private readonly FfmpegValidationService validationService;
    private readonly FfmpegUpdateService updateService;
    private readonly FfmpegRollbackService rollbackService;
    private readonly Func<Task> onFfmpegChangedAsync;
    private readonly Action<string> log;
    private readonly Action<string> setStatus;
    private CancellationTokenSource? opCts;
    private FfmpegValidationReport? latestBaseline;

    public IReadOnlyList<FfmpegUpdateModeOption> UpdateModes { get; } =
    [
        new(FfmpegUpdateMode.SmartCompatible, "Smart Compatible (Default)", "Selects the newest verified build that preserves your hardware encoders."),
        new(FfmpegUpdateMode.LatestStable, "Latest Stable (Validated)", "Prefers the latest official stable release after full runtime verification."),
        new(FfmpegUpdateMode.MaximumHardwareSupport, "Maximum Hardware Support", "Prioritizes builds enabling the most verified GPU encoders."),
        new(FfmpegUpdateMode.SystemManaged, "System Managed", "Uses your OS package-managed FFmpeg (e.g., APT/WinGet) without managed overrides."),
        new(FfmpegUpdateMode.CustomInstallation, "Custom Installation", "Uses a user-selected local directory containing paired FFmpeg + FFprobe."),
        new(FfmpegUpdateMode.LegacyCompatibility, "Legacy Compatibility (Advanced — Security Warning)", "Allows older compatibility branches for aging GPU drivers with explicit security warnings.")
    ];

    public ObservableCollection<FfmpegCandidate> Candidates { get; } = [];
    public ObservableCollection<FfmpegHistoryEntry> History { get; } = [];
    public ObservableCollection<string> Badges { get; } = [];

    [ObservableProperty] private FfmpegUpdateModeOption selectedUpdateMode;
    [ObservableProperty] private FfmpegCandidate? selectedCandidate;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool isBusy;
    [ObservableProperty] private FfmpegOperationStage currentStage = FfmpegOperationStage.Idle;
    [ObservableProperty] private string stageLabel = "Idle";
    [ObservableProperty] private string statusMessage = "Inspecting active FFmpeg + FFprobe installation…";
    [ObservableProperty] private double operationProgress;

    [ObservableProperty] private string activeFfmpegVersion = "Detecting…";
    [ObservableProperty] private string activeFfprobeVersion = "Detecting…";
    [ObservableProperty] private string activeLocation = "Detecting…";
    [ObservableProperty] private string activeSource = "Detecting…";
    [ObservableProperty] private string cpuArchitecture = "";
    [ObservableProperty] private string detectedGpusSummary = "Detecting…";
    [ObservableProperty] private string driverVersionsSummary = "Detecting…";
    [ObservableProperty] private string compatibleEncoderSummary = "0 verified";
    [ObservableProperty] private string recommendedCandidateSummary = "Run 'Detect Best Compatible Build' or 'Check for Updates'";
    [ObservableProperty] private string lastVerifiedText = "Not yet verified";
    [ObservableProperty] private bool canRestorePrevious;

    public bool IsIdle => !IsBusy;
    public MachineCompatibilityProfile? LatestProfile { get; private set; }
    public FfmpegInstallation? ActiveInstallation { get; private set; }

    public FfmpegCompatibilityViewModel(
        FfmpegInstallationService installService,
        FfmpegCandidateDiscoveryService discoveryService,
        FfmpegValidationService validationService,
        FfmpegUpdateService updateService,
        FfmpegRollbackService rollbackService,
        Func<Task> onFfmpegChangedAsync,
        Action<string> log,
        Action<string> setStatus)
    {
        this.installService = installService;
        this.discoveryService = discoveryService;
        this.validationService = validationService;
        this.updateService = updateService;
        this.rollbackService = rollbackService;
        this.onFfmpegChangedAsync = onFfmpegChangedAsync;
        this.log = log;
        this.setStatus = setStatus;

        var manifest = installService.LoadManifest();
        selectedUpdateMode = UpdateModes.FirstOrDefault(m => m.Mode == manifest.UpdateMode) ?? UpdateModes[0];
    }

    partial void OnSelectedUpdateModeChanged(FfmpegUpdateModeOption value)
    {
        if (value == null) return;
        try
        {
            var m = installService.LoadManifest();
            m.UpdateMode = value.Mode;
            m.PreferSystemFfmpeg = value.Mode == FfmpegUpdateMode.SystemManaged;
            m.Save(installService.AppDataDir);
        }
        catch { }
    }

    public async Task InitializeAsync(HardwareProbeReport? hardwareReport = null)
    {
        try
        {
            var recovery = installService.RecoverInterruptedInstallations();
            foreach (var note in recovery) log("FFmpeg recovery: " + note);

            ActiveInstallation = await installService.ResolveActiveAsync(forceRefresh: true);
            var working = hardwareReport?.Capabilities.Where(c => c.IsUsable).Select(c => c.EncoderId).ToArray()
                          ?? ActiveInstallation?.VerifiedWorkingEncoders
                          ?? [];
            LatestProfile = await FfmpegCompatibilityService.CollectMachineProfileAsync(ActiveInstallation, working);
            RefreshSummaryFields(hardwareReport);
        }
        catch (Exception ex)
        {
            StatusMessage = "FFmpeg inspection error: " + ex.Message;
            log(StatusMessage);
        }
    }

    public void UpdateFromHardwareReport(HardwareProbeReport report)
    {
        var working = report.Capabilities.Where(c => c.IsUsable).Select(c => c.EncoderId).ToArray();
        if (LatestProfile != null)
            LatestProfile = LatestProfile with { ExistingWorkingEncoders = working };
        RefreshSummaryFields(report);
    }

    private void RefreshSummaryFields(HardwareProbeReport? hwReport = null)
    {
        var inst = ActiveInstallation;
        var manifest = installService.LoadManifest();

        ActiveFfmpegVersion = inst?.ShortVersion ?? "Not found";
        ActiveFfprobeVersion = inst != null ? FfmpegInstallationService.ExtractVersionToken(inst.FfprobeVersion) : "Not found";
        ActiveLocation = inst?.FfmpegPath ?? "Not found";
        ActiveSource = inst?.InstallSource ?? "Missing";
        LastVerifiedText = inst != null ? inst.VerifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "Not verified";
        CanRestorePrevious = !string.IsNullOrWhiteSpace(manifest.PreviousBuildId);

        if (LatestProfile is { } p)
        {
            CpuArchitecture = $"{p.OperatingSystemName} • {p.CpuArchitecture} ({p.CpuInstructionHints})";
            DetectedGpusSummary = p.Gpus.Count == 0
                ? "CPU only (no discrete/integrated GPU detected)"
                : string.Join(" | ", p.Gpus.Select(g => $"[{g.Vendor}] {g.Name}"));
            var drivers = p.Gpus.Where(g => !string.IsNullOrWhiteSpace(g.DriverHint))
                .Select(g => $"{g.Vendor}: {g.DriverHint}")
                .Distinct()
                .ToArray();
            DriverVersionsSummary = drivers.Length > 0 ? string.Join(" • ", drivers) : "System default / none reported";
        }

        var working = hwReport?.Capabilities.Where(c => c.IsUsable).ToList() ?? [];
        var hwCount = working.Count(c => c.Family != "cpu");
        CompatibleEncoderSummary = working.Count > 0
            ? $"{working.Count} verified ({hwCount} GPU): {string.Join(", ", working.Select(c => c.EncoderId))}"
            : (LatestProfile?.ExistingWorkingEncoders.Count > 0
                ? $"{LatestProfile.ExistingWorkingEncoders.Count} verified: {string.Join(", ", LatestProfile.ExistingWorkingEncoders)}"
                : "Pending hardware verification");

        Badges.Clear();
        if (inst is { IsValidPair: true }) Badges.Add("Verified");
        if (inst is { IsPackageManaged: true }) Badges.Add("Package managed");
        if (hwCount > 0) Badges.Add("GPU compatible");
        else if (working.Count > 0) Badges.Add("CPU only");
        if (hwReport?.Capabilities.Any(c => c.Status == EncoderVerificationStatus.OldDriver) == true)
            Badges.Add("Driver update required");
        if (CanRestorePrevious) Badges.Add("Previous working version");

        History.Clear();
        foreach (var h in manifest.History.TakeLast(15).Reverse())
            History.Add(h);
    }

    private void SetStage(FfmpegOperationStage stage, string message)
    {
        CurrentStage = stage;
        StageLabel = stage switch
        {
            FfmpegOperationStage.DiscoveringCandidates => "Discovering candidates",
            FfmpegOperationStage.Downloading => "Downloading",
            FfmpegOperationStage.VerifyingIntegrity => "Verifying integrity",
            FfmpegOperationStage.TestingExecutable => "Testing executable",
            FfmpegOperationStage.TestingCpuEncoders => "Testing CPU encoders",
            FfmpegOperationStage.TestingGpuEncoders => "Testing GPU encoders",
            FfmpegOperationStage.TestingAppFunctionality => "Testing application functionality",
            FfmpegOperationStage.Activating => "Activating",
            FfmpegOperationStage.RollingBack => "Rolling back",
            FfmpegOperationStage.Completed => "Completed",
            FfmpegOperationStage.Failed => "Failed",
            _ => "Idle"
        };
        StatusMessage = message;
    }

    [RelayCommand]
    public async Task DetectBestCompatibleBuild() => await CheckForUpdatesAsync();

    [RelayCommand]
    public async Task CheckForUpdatesAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        OperationProgress = 0;
        ReplaceCts();
        try
        {
            SetStage(FfmpegOperationStage.DiscoveringCandidates, "Querying official trusted FFmpeg sources (ffmpeg.org / BtbN / Gyan / distro)…");
            ActiveInstallation = await installService.ResolveActiveAsync(forceRefresh: true, opCts!.Token);
            LatestProfile = await FfmpegCompatibilityService.CollectMachineProfileAsync(ActiveInstallation, LatestProfile?.ExistingWorkingEncoders, opCts.Token);

            var raw = await discoveryService.DiscoverTrustedCandidatesAsync(LatestProfile, opCts.Token);
            var ranked = FfmpegCompatibilityService.RankCandidates(raw, LatestProfile, SelectedUpdateMode.Mode);

            Candidates.Clear();
            foreach (var c in ranked) Candidates.Add(c);
            SelectedCandidate = Candidates.FirstOrDefault(c => c.Confidence != FfmpegCompatibilityConfidence.Incompatible) ?? Candidates.FirstOrDefault();

            if (SelectedCandidate != null)
            {
                RecommendedCandidateSummary = $"{SelectedCandidate.Provider} • {SelectedCandidate.Version} ({SelectedCandidate.Channel}) — {SelectedCandidate.Confidence} confidence • {SelectedCandidate.RecommendationNote}";
                if (!Badges.Contains("Recommended")) Badges.Add("Recommended");
                if (!SelectedCandidate.IsPackageManaged && !string.Equals(SelectedCandidate.Version, ActiveFfmpegVersion, StringComparison.OrdinalIgnoreCase) && !Badges.Contains("Update available"))
                    Badges.Add("Update available");
                SetStage(FfmpegOperationStage.Completed, $"Found {Candidates.Count} trusted candidate(s). Recommended: {SelectedCandidate.Provider} {SelectedCandidate.Version}.");
            }
            else
            {
                RecommendedCandidateSummary = "No compatible trusted candidate found; current working installation retained.";
                SetStage(FfmpegOperationStage.Completed, RecommendedCandidateSummary);
            }
            log(StatusMessage);
            setStatus(StatusMessage);
        }
        catch (Exception ex)
        {
            SetStage(FfmpegOperationStage.Failed, "Candidate discovery failed: " + ex.Message);
            log(StatusMessage);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task TestCurrentInstallation()
    {
        if (IsBusy) return;
        IsBusy = true;
        OperationProgress = 0;
        ReplaceCts();
        try
        {
            var active = await installService.ResolveActiveAsync(forceRefresh: true, opCts!.Token);
            if (active == null || !active.IsValidPair)
            {
                SetStage(FfmpegOperationStage.Failed, active?.ValidationError ?? "No paired FFmpeg + FFprobe installation found.");
                return;
            }
            latestBaseline = await validationService.ValidateInstallationAsync(
                active.FfmpegPath, active.FfprobePath, active.InstallSource, active.IsApplicationManaged, active.IsCustom,
                SetStage, opCts.Token);
            ActiveInstallation = latestBaseline.Installation ?? active;
            LatestProfile = await FfmpegCompatibilityService.CollectMachineProfileAsync(ActiveInstallation, ActiveInstallation.VerifiedWorkingEncoders, opCts.Token);
            RefreshSummaryFields();

            if (latestBaseline.Passed)
                SetStage(FfmpegOperationStage.Completed, $"Current FFmpeg {ActiveInstallation.ShortVersion} passed full baseline validation ({latestBaseline.VerifiedCpuEncoders.Count} CPU, {latestBaseline.VerifiedGpuEncoders.Count} GPU encoders).");
            else
                SetStage(FfmpegOperationStage.Failed, "Baseline validation failed: " + string.Join("; ", latestBaseline.FailedChecks));

            log(StatusMessage);
            setStatus(StatusMessage);
        }
        catch (Exception ex)
        {
            SetStage(FfmpegOperationStage.Failed, "Validation error: " + ex.Message);
            log(StatusMessage);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public Task DownloadAndTestSelected() => RunCandidateOperationAsync(testOnly: true);

    [RelayCommand]
    public Task UpdateToRecommended() => RunCandidateOperationAsync(testOnly: false);

    private async Task RunCandidateOperationAsync(bool testOnly)
    {
        if (IsBusy) return;
        if (SelectedCandidate == null)
        {
            StatusMessage = "Click 'Check for Updates' first to discover trusted FFmpeg candidates.";
            return;
        }

        IsBusy = true;
        OperationProgress = 0;
        ReplaceCts();
        try
        {
            // Capture baseline of existing installation if not yet captured
            if (latestBaseline == null && ActiveInstallation is { IsValidPair: true } cur)
            {
                latestBaseline = await validationService.ValidateInstallationAsync(
                    cur.FfmpegPath, cur.FfprobePath, cur.InstallSource, cur.IsApplicationManaged, cur.IsCustom,
                    SetStage, opCts!.Token);
            }

            var res = await updateService.DownloadTestAndActivateAsync(
                SelectedCandidate,
                latestBaseline,
                testOnly: testOnly,
                allowCapabilityRegression: false,
                onStage: SetStage,
                onDownloadProgress: p => OperationProgress = p,
                token: opCts!.Token);

            SetStage(res.FinalStage, res.Message);
            setStatus(res.Message);
            log("FFmpeg manager: " + res.Message);

            if (!res.Success && !Badges.Contains("Update rejected"))
                Badges.Add("Update rejected");

            if (res.Success && !testOnly)
            {
                ActiveInstallation = res.ActiveInstallation;
                latestBaseline = res.CandidateValidation;
                await onFfmpegChangedAsync();
                RefreshSummaryFields();
            }
        }
        catch (Exception ex)
        {
            SetStage(FfmpegOperationStage.Failed, ex.Message);
            setStatus(ex.Message);
            log("FFmpeg manager error: " + ex.Message);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task RestorePreviousVersion()
    {
        if (IsBusy) return;
        IsBusy = true;
        ReplaceCts();
        try
        {
            var res = await rollbackService.RollbackToPreviousAsync(SetStage, opCts!.Token);
            SetStage(res.FinalStage, res.Message);
            setStatus(res.Message);
            log(res.Message);
            if (res.Success)
            {
                ActiveInstallation = res.ActiveInstallation;
                await onFfmpegChangedAsync();
                RefreshSummaryFields();
            }
        }
        catch (Exception ex) { SetStage(FfmpegOperationStage.Failed, ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task UseSystemFfmpeg()
    {
        if (IsBusy) return;
        IsBusy = true;
        ReplaceCts();
        try
        {
            var res = await rollbackService.SwitchToSystemFfmpegAsync(opCts!.Token);
            SetStage(res.FinalStage, res.Message);
            setStatus(res.Message);
            log(res.Message);
            if (res.Success)
            {
                ActiveInstallation = res.ActiveInstallation;
                SelectedUpdateMode = UpdateModes.First(m => m.Mode == FfmpegUpdateMode.SystemManaged);
                await onFfmpegChangedAsync();
                RefreshSummaryFields();
            }
        }
        catch (Exception ex) { SetStage(FfmpegOperationStage.Failed, ex.Message); }
        finally { IsBusy = false; }
    }

    public async Task SelectCustomFolderAsync(string folder)
    {
        if (IsBusy) return;
        IsBusy = true;
        ReplaceCts();
        try
        {
            var res = await rollbackService.SelectCustomDirectoryAsync(folder, opCts!.Token);
            SetStage(res.FinalStage, res.Message);
            setStatus(res.Message);
            log(res.Message);
            if (res.Success)
            {
                ActiveInstallation = res.ActiveInstallation;
                SelectedUpdateMode = UpdateModes.First(m => m.Mode == FfmpegUpdateMode.CustomInstallation);
                await onFfmpegChangedAsync();
                RefreshSummaryFields();
            }
        }
        catch (Exception ex) { SetStage(FfmpegOperationStage.Failed, ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public void CancelOperation()
    {
        try { opCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    public void OpenInstallationFolder()
    {
        try
        {
            var dir = ActiveInstallation?.DirectoryPath;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                dir = FfmpegInstallationManifest.ManagedRootDirectory(installService.AppDataDir);
                Directory.CreateDirectory(dir);
            }
            Tools.OpenFolder(dir);
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    public string BuildCompatibilityReportText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== {AppConstants.AppFullTitle} v{AppConstants.AppVersion} — FFmpeg Compatibility Report ===");
        sb.AppendLine($"Website           : {AppConstants.WebsiteUrl}");
        sb.AppendLine($"Update Mode       : {SelectedUpdateMode.Label}");
        sb.AppendLine($"Active FFmpeg     : {ActiveFfmpegVersion} ({ActiveLocation})");
        sb.AppendLine($"Active FFprobe    : {ActiveFfprobeVersion}");
        sb.AppendLine($"Install Source    : {ActiveSource}");
        sb.AppendLine($"Last Verified     : {LastVerifiedText}");
        sb.AppendLine($"Architecture      : {CpuArchitecture}");
        sb.AppendLine($"Detected GPUs     : {DetectedGpusSummary}");
        sb.AppendLine($"Driver Versions   : {DriverVersionsSummary}");
        sb.AppendLine($"Working Encoders  : {CompatibleEncoderSummary}");
        sb.AppendLine($"Recommended Build : {RecommendedCandidateSummary}");
        sb.AppendLine();
        sb.AppendLine("--- Discovered Trusted Candidates ---");
        if (Candidates.Count == 0) sb.AppendLine("  (None queried yet)");
        else
        {
            foreach (var c in Candidates)
                sb.AppendLine($"  • {c.Provider} | {c.Version} ({c.Channel}) | {c.OperatingSystemName}/{c.Architecture} | {c.Confidence} | {c.IntegrityLabel} | {c.RecommendationNote}");
        }
        return sb.ToString();
    }

    private void ReplaceCts()
    {
        try { opCts?.Cancel(); opCts?.Dispose(); } catch { }
        opCts = new CancellationTokenSource();
    }

    public void Dispose()
    {
        try { opCts?.Cancel(); opCts?.Dispose(); } catch { }
        opCts = null;
    }
}
