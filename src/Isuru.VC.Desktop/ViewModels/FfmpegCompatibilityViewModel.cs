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
    private IReadOnlyList<FfmpegCandidate> lastRawCandidates = [];

    public IReadOnlyList<FfmpegUpdateModeOption> UpdateModes { get; } =
    [
        new(FfmpegUpdateMode.SmartCompatible, "Smart Compatible (Default)", "Selects the best verified FFmpeg build (System or Private) that preserves per-device GPU encoders and drivers."),
        new(FfmpegUpdateMode.LatestStable, "Latest Stable (Validated)", "Prioritizes the highest semantic stable FFmpeg release (e.g. BtbN / Gyan latest stable) after runtime validation."),
        new(FfmpegUpdateMode.MaximumHardwareSupport, "Maximum Hardware Support", "Prioritizes whichever build unlocks the most verified per-device GPU capabilities (Intel/AMD/NVIDIA)."),
        new(FfmpegUpdateMode.CustomPrivateImport, "Custom Private Import", "Strictly prioritizes your user-imported custom FFmpeg + FFprobe build(s) inside the private store."),
        new(FfmpegUpdateMode.LegacyCompatibility, "Legacy Compatibility (Advanced — Security Warning)", "Prioritizes older compatibility branches (6.x/7.x) and verified unchanged legacy 48-preset execution with explicit security warnings.")
    ];

    public ObservableCollection<FfmpegCandidate> Candidates { get; } = [];
    public ObservableCollection<FfmpegProviderDiagnostic> ProviderDiagnostics { get; } = [];
    public ObservableCollection<FfmpegHistoryEntry> History { get; } = [];
    public ObservableCollection<string> Badges { get; } = [];

    [ObservableProperty] private FfmpegUpdateModeOption selectedUpdateMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstallSelected), nameof(CanTestSelected))]
    private FfmpegCandidate? selectedCandidate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpdateToRecommended))]
    private FfmpegCandidate? recommendedCandidate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(CanUpdateToRecommended), nameof(CanInstallSelected), nameof(CanTestSelected))]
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
    [ObservableProperty] private string recommendedCandidateSummary = "Run 'Detect Best Build' or 'Auto-Search & Test Best'";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProviderDiagnostics))]
    private string providerDiagnosticsSummary = "";
    [ObservableProperty] private string autoSearchPlanSummary = "";
    [ObservableProperty] private string lastVerifiedText = "Not yet verified";
    [ObservableProperty] private bool canRestorePrevious;
    [ObservableProperty] private bool isFfmpegMissing;

    public bool IsIdle => !IsBusy;
    public bool HasProviderDiagnostics => !string.IsNullOrWhiteSpace(ProviderDiagnosticsSummary);
    public bool CanUpdateToRecommended => IsIdle && RecommendedCandidate is { IsEligible: true };
    public bool CanInstallSelected => IsIdle && SelectedCandidate is { IsEligible: true };
    public bool CanTestSelected => IsIdle && SelectedCandidate != null;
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
            m.Save(installService.AppDataDir);
        }
        catch { }

        // Immediately re-rank already-discovered candidates when the user changes Update Mode!
        if (lastRawCandidates.Count > 0 && LatestProfile != null && !IsBusy)
            ApplyModeRanking(lastRawCandidates, LatestProfile, value);
    }

    private void ApplyModeRanking(
        IReadOnlyList<FfmpegCandidate> rawCandidates,
        MachineCompatibilityProfile profile,
        FfmpegUpdateModeOption modeOption)
    {
        // Always merge persisted validation results before ranking!
        var valCache = new FfmpegCandidateValidationCache(installService.AppDataDir);
        var hydrated = valCache.MergeIntoCandidates(rawCandidates, profile);
        lastRawCandidates = hydrated;

        var ranked = FfmpegCompatibilityService.RankCandidates(hydrated, profile, modeOption.Mode);

        var prevSelectedId = SelectedCandidate?.BuildId;
        Candidates.Clear();
        foreach (var c in ranked) Candidates.Add(c);

        // Stage 6: STRICTLY separate RecommendedCandidate (always eligible or null — NEVER incompatible!) from SelectedCandidate
        RecommendedCandidate = FfmpegCompatibilityService.GetRecommendedCandidate(ranked);
        SelectedCandidate = (prevSelectedId != null ? Candidates.FirstOrDefault(c => c.BuildId == prevSelectedId) : null)
                            ?? RecommendedCandidate;

        var plan = FfmpegUpdateService.PlanBoundedAutoSearch(hydrated, profile, modeOption.Mode);
        AutoSearchPlanSummary = plan.Shortlist.Count > 0 ? plan.Summary : "All top eligible candidates are already validated.";

        RecommendedCandidateSummary = FfmpegCompatibilityService.ExplainModeSelection(modeOption.Mode, RecommendedCandidate, ranked, profile);

        if (RecommendedCandidate != null)
        {
            if (!Badges.Contains("Recommended")) Badges.Add("Recommended");
            if (!RecommendedCandidate.IsPackageManaged &&
                !RecommendedCandidate.IsInstalledLocally &&
                !string.Equals(RecommendedCandidate.Version, ActiveFfmpegVersion, StringComparison.OrdinalIgnoreCase) &&
                !Badges.Contains("Update available"))
                Badges.Add("Update available");
            SetStage(FfmpegOperationStage.Completed,
                $"Best for {modeOption.Label}: {RecommendedCandidate.Provider} {RecommendedCandidate.Version} ({RecommendedCandidate.VerificationStatusLabel}; {Candidates.Count} candidate(s) evaluated).");
        }
        else
        {
            SetStage(FfmpegOperationStage.Completed, RecommendedCandidateSummary);
        }
    }

    private void PersistValidationIntoCandidates(FfmpegCandidate target, FfmpegValidationReport report)
    {
        if (LatestProfile != null)
            new FfmpegCandidateValidationCache(installService.AppDataDir).Save(target, LatestProfile, report);

        if (lastRawCandidates.Count == 0) return;
        var list = lastRawCandidates.ToList();
        int idx = list.FindIndex(c => string.Equals(c.BuildId, target.BuildId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            var verStatus = !report.Passed
                ? FfmpegVerificationStatus.FailedRuntimeValidation
                : report.VerifiedGpuEncoders.Count > 0
                    ? FfmpegVerificationStatus.VerifiedHardwareCompatible
                    : FfmpegVerificationStatus.VerifiedCompatible;
            list[idx] = list[idx] with
            {
                ValidationResult = report,
                VerificationStatus = verStatus,
                AvailableEncoders = report.VerifiedCpuEncoders.Concat(report.VerifiedGpuEncoders).Distinct(StringComparer.Ordinal).ToArray()
            };
            lastRawCandidates = list;
            if (LatestProfile != null)
                ApplyModeRanking(lastRawCandidates, LatestProfile, SelectedUpdateMode);
        }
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

        ActiveFfmpegVersion = inst?.ShortVersion ?? "Missing (FFmpeg not installed)";
        ActiveFfprobeVersion = inst != null ? FfmpegInstallationService.ExtractVersionToken(inst.FfprobeVersion) : "Missing";
        ActiveLocation = inst?.FfmpegPath ?? FfmpegInstallationManifest.InstallationsDirectory(installService.AppDataDir);
        ActiveSource = inst != null
            ? (inst.IsApplicationManaged ? (inst.IsCustom ? "Custom private import" : "Private (app-managed)") : $"System ({inst.InstallSource})")
            : $"Not installed ({ManagedToolRegistry.Default.ResolutionMode})";
        LastVerifiedText = inst != null ? inst.VerifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "Not verified";
        CanRestorePrevious = !string.IsNullOrWhiteSpace(manifest.PreviousBuildId);
        IsFfmpegMissing = inst == null || !inst.IsValidPair;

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
            SetStage(FfmpegOperationStage.DiscoveringCandidates, "Querying system, private, custom, and ffmpeg.org-listed build providers (BtbN / Gyan)…");
            ActiveInstallation = await installService.ResolveActiveAsync(forceRefresh: true, opCts!.Token);
            LatestProfile = await FfmpegCompatibilityService.CollectMachineProfileAsync(ActiveInstallation, LatestProfile?.ExistingWorkingEncoders, opCts.Token);

            var detailed = await discoveryService.DiscoverTrustedCandidatesDetailedAsync(LatestProfile, opCts.Token, installService.AppDataDir, forceRefresh: false);
            ProviderDiagnostics.Clear();
            foreach (var d in detailed.ProviderDiagnostics) ProviderDiagnostics.Add(d);

            var notices = detailed.ProviderDiagnostics
                .Where(d => !d.Success || d.ErrorKind == FfmpegDiscoveryErrorKind.OfflineFallback || d.FromCache)
                .Select(d => $"{d.Provider}: {d.Message}")
                .ToList();
            ProviderDiagnosticsSummary = notices.Count > 0 ? string.Join(" | ", notices) : "";

            lastRawCandidates = detailed.Candidates;
            ApplyModeRanking(lastRawCandidates, LatestProfile, SelectedUpdateMode);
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
    public async Task AutoSearchBestBuild()
    {
        if (IsBusy) return;
        if (lastRawCandidates.Count == 0 || LatestProfile == null)
            await CheckForUpdatesAsync();
        if (LatestProfile == null) return;

        IsBusy = true;
        OperationProgress = 0;
        ReplaceCts();
        try
        {
            var result = await updateService.AutoSearchBestCandidateAsync(
                lastRawCandidates,
                LatestProfile,
                SelectedUpdateMode.Mode,
                latestBaseline,
                maxRemoteDownloads: 2,
                includeRemoteDownloads: true,
                onPlanReady: plan => AutoSearchPlanSummary = plan.Summary,
                onStage: SetStage,
                onDownloadProgress: p => OperationProgress = p,
                token: opCts!.Token);

            lastRawCandidates = result.RankedCandidates;
            ApplyModeRanking(lastRawCandidates, LatestProfile, SelectedUpdateMode);
            SetStage(result.Cancelled ? FfmpegOperationStage.Failed : FfmpegOperationStage.Completed, result.Summary);
            setStatus(result.Summary);
            log("FFmpeg auto-search: " + result.Summary);
        }
        catch (Exception ex)
        {
            SetStage(FfmpegOperationStage.Failed, "Auto-search error: " + ex.Message);
            log(StatusMessage);
        }
        finally { IsBusy = false; }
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

            // Persist validation into matching candidate if present in raw list!
            var matchingCand = lastRawCandidates.FirstOrDefault(c => string.Equals(c.BuildId, active.BuildId, StringComparison.OrdinalIgnoreCase));
            if (matchingCand != null)
                PersistValidationIntoCandidates(matchingCand, latestBaseline);

            if (latestBaseline.Passed)
                SetStage(FfmpegOperationStage.Completed, $"Current FFmpeg {ActiveInstallation.ShortVersion} passed full baseline validation ({latestBaseline.VerifiedCpuEncoders.Count} CPU, {latestBaseline.VerifiedGpuEncoders.Count} GPU encoders; {latestBaseline.BitDepthVerificationSummary ?? "8-bit verified"}).");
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
    public async Task InstallCompatibleFfmpeg()
    {
        if (IsBusy) return;
        if (Candidates.Count == 0)
            await CheckForUpdatesAsync();
        if (RecommendedCandidate != null)
            await RunCandidateOperationAsync(RecommendedCandidate, testOnly: false);
        else
            StatusMessage = "No eligible FFmpeg candidate available for the selected mode.";
    }

    [RelayCommand]
    public Task DownloadAndTestSelected() => RunCandidateOperationAsync(SelectedCandidate, testOnly: true);

    [RelayCommand]
    public Task InstallSelectedBuild() => RunCandidateOperationAsync(SelectedCandidate, testOnly: false);

    [RelayCommand]
    public async Task UpdateToRecommended()
    {
        if (RecommendedCandidate == null)
            await CheckForUpdatesAsync();
        if (RecommendedCandidate != null)
            await RunCandidateOperationAsync(RecommendedCandidate, testOnly: false);
        else
            StatusMessage = "No eligible recommended FFmpeg candidate available for the selected update mode.";
    }

    private async Task RunCandidateOperationAsync(FfmpegCandidate? target, bool testOnly)
    {
        if (IsBusy) return;
        if (target == null)
        {
            StatusMessage = "Click 'Detect Best Build' first to discover FFmpeg candidates.";
            return;
        }

        if (!testOnly && !target.IsEligible)
        {
            SetStage(FfmpegOperationStage.Failed, $"Cannot install/activate ineligible build '{target.BuildId}': {target.EligibilityReason}");
            return;
        }

        // Stage 7 & 9 fix: Local / System / Custom candidates test THEIR OWN binaries and activate by EXACT BuildId!
        if (target.IsPackageManaged || target.IsInstalledLocally || string.IsNullOrWhiteSpace(target.DownloadUrl))
        {
            IsBusy = true;
            OperationProgress = 0;
            ReplaceCts();
            try
            {
                if (testOnly)
                {
                    SetStage(FfmpegOperationStage.TestingExecutable, $"Validating exact candidate '{target.BuildId}' ({target.Provider} {target.Version})…");
                    var rep = await updateService.ValidateLocalCandidateAsync(target, LatestProfile, SetStage, opCts!.Token);
                    PersistValidationIntoCandidates(target, rep);
                    if (rep.Passed)
                        SetStage(FfmpegOperationStage.Completed, $"Candidate '{target.BuildId}' passed validation ({rep.VerifiedCpuEncoders.Count} CPU, {rep.VerifiedGpuEncoders.Count} GPU encoders; {rep.BitDepthVerificationSummary ?? "verified"}).");
                    else
                        SetStage(FfmpegOperationStage.Failed, $"Candidate '{target.BuildId}' failed validation: {string.Join("; ", rep.FailedChecks)}");
                    setStatus(StatusMessage);
                    log("FFmpeg candidate test: " + StatusMessage);
                }
                else
                {
                    var res = target.IsPackageManaged
                        ? await rollbackService.SwitchToSystemFfmpegAsync(SetStage, opCts!.Token)
                        : await rollbackService.ActivateInstallationByIdAsync(target.BuildId, SetStage, opCts!.Token);
                    SetStage(res.FinalStage, res.Message);
                    setStatus(res.Message);
                    log("FFmpeg activation: " + res.Message);
                    if (res.Success)
                    {
                        ActiveInstallation = res.ActiveInstallation;
                        latestBaseline = null;
                        await onFfmpegChangedAsync();
                        RefreshSummaryFields();
                    }
                }
            }
            catch (Exception ex)
            {
                SetStage(FfmpegOperationStage.Failed, ex.Message);
                log("FFmpeg operation error: " + ex.Message);
            }
            finally { IsBusy = false; }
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
                target,
                latestBaseline,
                testOnly: testOnly,
                allowCapabilityRegression: false,
                onStage: SetStage,
                onDownloadProgress: p => OperationProgress = p,
                token: opCts!.Token,
                profileForCache: LatestProfile);

            // Stage 7: Persist candidate validation results back into raw candidates + cache and re-rank immediately!
            if (res.CandidateValidation != null)
            {
                PersistValidationIntoCandidates(target, res.CandidateValidation);
            }
            else if (!res.Success)
            {
                var syntheticFail = new FfmpegValidationReport(
                    false, null, false, false, false, false, false, false, false, false, false, false, false, false, false, false,
                    [], [], [res.Message], [], DateTimeOffset.UtcNow);
                PersistValidationIntoCandidates(target, syntheticFail);
            }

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
            log("FFmpeg rollback: " + res.Message);
            if (res.Success)
            {
                ActiveInstallation = res.ActiveInstallation;
                latestBaseline = null;
                await onFfmpegChangedAsync();
                RefreshSummaryFields();
            }
        }
        catch (Exception ex) { SetStage(FfmpegOperationStage.Failed, ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task ComparePrivateAndSystem()
    {
        if (IsBusy) return;
        IsBusy = true;
        ReplaceCts();
        try
        {
            SetStage(FfmpegOperationStage.TestingGpuEncoders, "Comparing Private vs System FFmpeg by real verified GPU encoder support…");
            var (rec, _, _, explanation) = await installService.ComparePrivateAndSystemByHardwareAsync(
                applyRecommendationInHybridMode: true,
                token: opCts!.Token);
            ActiveInstallation = rec ?? await installService.ResolveActiveAsync(forceRefresh: true, opCts.Token);
            RecommendedCandidateSummary = explanation;
            SetStage(FfmpegOperationStage.Completed, explanation);
            setStatus(explanation);
            log("FFmpeg comparison: " + explanation);
            await onFfmpegChangedAsync();
            RefreshSummaryFields();
        }
        catch (Exception ex)
        {
            SetStage(FfmpegOperationStage.Failed, "Comparison failed: " + ex.Message);
            log(StatusMessage);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task SwitchToSystemFfmpeg()
    {
        if (IsBusy) return;
        IsBusy = true;
        ReplaceCts();
        try
        {
            var res = await rollbackService.SwitchToSystemFfmpegAsync(SetStage, opCts!.Token);
            SetStage(res.FinalStage, res.Message);
            setStatus(res.Message);
            log("FFmpeg switch: " + res.Message);
            if (res.Success)
            {
                ActiveInstallation = res.ActiveInstallation;
                latestBaseline = null;
                await onFfmpegChangedAsync();
                RefreshSummaryFields();
            }
        }
        catch (Exception ex) { SetStage(FfmpegOperationStage.Failed, ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task SwitchToPrivateFfmpeg()
    {
        if (IsBusy) return;
        IsBusy = true;
        ReplaceCts();
        try
        {
            var res = await rollbackService.SwitchToPrivateFfmpegAsync(SetStage, opCts!.Token);
            SetStage(res.FinalStage, res.Message);
            setStatus(res.Message);
            log("FFmpeg switch: " + res.Message);
            if (res.Success)
            {
                ActiveInstallation = res.ActiveInstallation;
                latestBaseline = null;
                await onFfmpegChangedAsync();
                RefreshSummaryFields();
            }
        }
        catch (Exception ex) { SetStage(FfmpegOperationStage.Failed, ex.Message); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task InstallOrUpdateSystemFfmpeg()
    {
        if (IsBusy) return;
        IsBusy = true;
        ReplaceCts();
        try
        {
            var res = await rollbackService.InstallOrUpdateSystemFfmpegAsync(SetStage, opCts!.Token);
            SetStage(res.FinalStage, res.Message);
            setStatus(res.Message);
            log("System FFmpeg: " + res.Message);
            if (res.Success)
            {
                ActiveInstallation = res.ActiveInstallation;
                latestBaseline = null;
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
            var res = await rollbackService.ImportCustomDirectoryAsync(folder, runFullSyntheticValidation: false, SetStage, opCts!.Token);
            SetStage(res.FinalStage, res.Message);
            setStatus(res.Message);
            log(res.Message);
            if (res.Success)
            {
                ActiveInstallation = res.ActiveInstallation;
                SelectedUpdateMode = UpdateModes.First(m => m.Mode == FfmpegUpdateMode.CustomPrivateImport);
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
        if (HasProviderDiagnostics)
            sb.AppendLine($"Provider Notices  : {ProviderDiagnosticsSummary}");
        sb.AppendLine();
        sb.AppendLine("--- Discovered FFmpeg Candidates ---");
        if (Candidates.Count == 0) sb.AppendLine("  (None queried yet)");
        else
        {
            foreach (var c in Candidates)
                sb.AppendLine($"  • [{c.BuildId}] {c.Provider} | {c.Version} ({c.Channel}, {c.PackagingKind}) | {c.VerificationStatusLabel} | {c.EligibilityDisplay} | {c.DownloadSizeDisplay} | {c.IntegrityLabel} | {c.RecommendationNote}");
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
