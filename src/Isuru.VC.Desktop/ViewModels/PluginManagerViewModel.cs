using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Isuru.VC.Core;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Player;

namespace Isuru.VC.Desktop.ViewModels;

public sealed record DependencyModeOption(DependencyResolutionMode Mode, string Label, string Description)
{
    public override string ToString() => Label;
}

public partial class PluginManagerViewModel : ObservableObject, IDisposable
{
    private readonly DependencyUpdateService depService;
    private readonly ManagedDependencyInstaller installer;
    private readonly MpvPluginManager pluginManager;
    private readonly MpvConfigurationService mpvConfig;
    private readonly DependencyStateCoordinator stateCoordinator;
    private readonly Func<bool> isMediaBusy;
    private readonly Func<MpvPlaybackSettings> getPlaybackSettings;
    private readonly Action onPluginStateChanged;
    private readonly Action saveSettings;
    private readonly Action<string> log;
    private readonly Action<string> setStatus;
    private CancellationTokenSource? opCts;

    public IReadOnlyList<DependencyModeOption> DependencyModeOptions { get; } =
    [
        new(DependencyResolutionMode.HybridAutomatic, "Hybrid Automatic (Default)", "Prefer verified private app-managed tools; seamlessly use verified system tools when private is missing, broken, or lacks GPU support."),
        new(DependencyResolutionMode.PrivateOnly, "Private Only", "Strictly use application-managed tools inside IsuruVC/tools/ without system fallback."),
        new(DependencyResolutionMode.SystemPreferred, "System Preferred", "Prefer verified system-installed tools; fall back to private app-managed tools when missing.")
    ];

    public ObservableCollection<DependencyInfo> Dependencies { get; } = [];
    public ObservableCollection<ManagedToolOperationResult> LastUpdateAllResults { get; } = [];

    [ObservableProperty] private DependencyModeOption selectedDependencyMode;
    [ObservableProperty] private bool includeFfsubsyncInUpdateAll = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool isBusy;

    [ObservableProperty] private string statusMessage = "Inspecting managed & system dependencies…";
    [ObservableProperty] private double operationProgress;
    [ObservableProperty] private string currentOperationLabel = "";
    [ObservableProperty] private bool hasMissingRequiredTools;
    [ObservableProperty] private bool isFfmpegMissing;
    [ObservableProperty] private string firstRunBannerText = "";

    [ObservableProperty] private string uoscStatus = "Not installed";
    [ObservableProperty] private string thumbfastStatus = "Not installed";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UoscActionLabel))]
    private bool isUoscInstalled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UoscToggleLabel))]
    private bool isUoscEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThumbfastActionLabel))]
    private bool isThumbfastInstalled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThumbfastToggleLabel))]
    private bool isThumbfastEnabled;

    public string UoscActionLabel => IsUoscInstalled ? "Update uosc" : "Install uosc";
    public string UoscToggleLabel => IsUoscEnabled ? "Disable" : "Enable";
    public string ThumbfastActionLabel => IsThumbfastInstalled ? "Update thumbfast" : "Install thumbfast";
    public string ThumbfastToggleLabel => IsThumbfastEnabled ? "Disable" : "Enable";

    public bool IsIdle => !IsBusy;

    public event Action? RequestOpenFfmpegCompatibility;

    public PluginManagerViewModel(
        DependencyUpdateService depService,
        ManagedDependencyInstaller installer,
        MpvPluginManager pluginManager,
        MpvConfigurationService mpvConfig,
        DependencyStateCoordinator stateCoordinator,
        Func<bool> isMediaBusy,
        Func<MpvPlaybackSettings> getPlaybackSettings,
        Action onPluginStateChanged,
        Action saveSettings,
        Action<string> log,
        Action<string> setStatus)
    {
        this.depService = depService;
        this.installer = installer;
        this.pluginManager = pluginManager;
        this.mpvConfig = mpvConfig;
        this.stateCoordinator = stateCoordinator;
        this.isMediaBusy = isMediaBusy;
        this.getPlaybackSettings = getPlaybackSettings;
        this.onPluginStateChanged = onPluginStateChanged;
        this.saveSettings = saveSettings;
        this.log = log;
        this.setStatus = setStatus;

        selectedDependencyMode = DependencyModeOptions.FirstOrDefault(o => o.Mode == ManagedToolRegistry.Default.ResolutionMode)
            ?? DependencyModeOptions[0];
    }

    public void ApplySettings(AppSettings s)
    {
        IncludeFfsubsyncInUpdateAll = s.IncludeFfsubsyncInUpdateAll;
        ManagedToolRegistry.Default.ResolutionMode = s.DependencyMode;
        SelectedDependencyMode = DependencyModeOptions.FirstOrDefault(o => o.Mode == s.DependencyMode) ?? DependencyModeOptions[0];
    }

    partial void OnIncludeFfsubsyncInUpdateAllChanged(bool value) => saveSettings();

    partial void OnSelectedDependencyModeChanged(DependencyModeOption value)
    {
        if (value == null) return;
        if (ManagedToolRegistry.Default.ResolutionMode == value.Mode) return;
        ManagedToolRegistry.Default.ResolutionMode = value.Mode;
        saveSettings();
        StatusMessage = $"Dependency mode switched to {value.Label}. Re-resolving tools & reloading hardware encoders…";
        setStatus(StatusMessage);
        log(StatusMessage);
        stateCoordinator.NotifyChanged($"Dependency mode changed to {value.Mode}", requiresHardwareReload: true, "ffmpeg", "ffprobe", "yt-dlp", "deno", "mpv", "python", "ffsubsync");
    }

    [RelayCommand]
    public Task RefreshDependencies() => RefreshDependenciesAsync(preserveStatusMessage: false);

    public async Task RefreshDependenciesAsync(bool preserveStatusMessage)
    {
        if (IsBusy) return;
        IsBusy = true;
        var priorStatus = StatusMessage;
        try
        {
            var items = await depService.InspectAllAsync();
            Dependencies.Clear();
            foreach (var it in items) Dependencies.Add(it);

            var missingCore = items.Where(i => i.Id is "yt-dlp" or "deno" or "mpv" && !i.Installed).Select(i => i.Name).ToList();
            IsFfmpegMissing = items.Any(i => i.Id is "ffmpeg" or "ffprobe" && !i.Installed);
            HasMissingRequiredTools = missingCore.Count > 0 || IsFfmpegMissing;

            if (HasMissingRequiredTools)
            {
                var parts = new List<string>();
                if (IsFfmpegMissing) parts.Add("FFmpeg + FFprobe (Step 1: FFmpeg Compatibility)");
                if (missingCore.Count > 0) parts.Add($"Missing tools: {string.Join(", ", missingCore)} (Step 2: Install / Update All)");
                FirstRunBannerText = "Tool setup needed — " + string.Join(" • ", parts);
            }
            else
            {
                FirstRunBannerText = "";
            }

            var manifest = pluginManager.GetManifest();
            var uosc = manifest.Find(MpvPluginManager.UoscId);
            IsUoscInstalled = uosc != null;
            IsUoscEnabled = uosc?.Enabled == true;
            UoscStatus = uosc == null
                ? "Not installed (mpv uses standard built-in OSC)"
                : $"v{uosc.Version} • {(uosc.Enabled ? "Enabled" : "Disabled")}";

            var tf = manifest.Find(MpvPluginManager.ThumbfastId);
            IsThumbfastInstalled = tf != null;
            IsThumbfastEnabled = tf?.Enabled == true;
            ThumbfastStatus = tf == null
                ? "Not installed (optional timeline thumbnails)"
                : $"{tf.Version} • {(tf.Enabled ? "Enabled" : "Disabled")}";

            if (!preserveStatusMessage)
            {
                var privCount = items.Count(i => i.ActiveSource == ToolInstallSource.Private);
                var sysCount = items.Count(i => i.ActiveSource == ToolInstallSource.System);
                StatusMessage = $"Mode: {SelectedDependencyMode.Label} • {privCount} Private, {sysCount} System verified.";
            }
            else
            {
                StatusMessage = priorStatus;
            }
            onPluginStateChanged();
        }
        catch (Exception ex)
        {
            StatusMessage = "Dependency check error: " + ex.Message;
            log(StatusMessage);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void OpenFfmpegCompatibility() => RequestOpenFfmpegCompatibility?.Invoke();

    [RelayCommand]
    public Task UpdateAllTools() => RunUpdateAllAsync(IncludeFfsubsyncInUpdateAll);

    [RelayCommand]
    public Task InstallAllRequiredTools() => RunUpdateAllAsync(IncludeFfsubsyncInUpdateAll);

    private async Task RunUpdateAllAsync(bool includeOptionalFfsubsync)
    {
        if (IsBusy) return;
        if (isMediaBusy())
        {
            StatusMessage = "Stop active conversions, downloads, subtitle jobs, or mpv playback before updating tools.";
            setStatus(StatusMessage);
            return;
        }

        IsBusy = true;
        OperationProgress = 0;
        LastUpdateAllResults.Clear();
        ReplaceCts();
        try
        {
            CurrentOperationLabel = "Updating tools (FFmpeg & FFprobe strictly excluded)…";
            var summary = await installer.UpdateAllNonFfmpegToolsAsync(
                includeOptionalFfsubsync,
                p =>
                {
                    OperationProgress = p.TotalCount > 0 ? Math.Clamp((p.CompletedCount + p.CurrentToolPercent / 100d) / p.TotalCount * 100d, 0, 100) : 0;
                    CurrentOperationLabel = $"{p.CurrentToolName} ({p.CompletedCount}/{p.TotalCount})";
                    StatusMessage = p.StatusMessage;
                },
                opCts!.Token);

            foreach (var r in summary.Results) LastUpdateAllResults.Add(r);

            var okCount = summary.Results.Count(r => r.Success && r.Outcome is not ("Excluded" or "Skipped"));
            var failCount = summary.Results.Count(r => !r.Success && r.Outcome != "Cancelled");
            StatusMessage = summary.Cancelled
                ? "Update All cancelled. FFmpeg & FFprobe were excluded and untouched."
                : failCount == 0
                    ? $"Update All completed ({okCount} tool(s) verified). FFmpeg & FFprobe excluded."
                    : $"Update All finished with {failCount} issue(s) ({okCount} succeeded). FFmpeg & FFprobe excluded. See details below.";
            setStatus(StatusMessage);
            log("Update All summary:\n" + summary.SummaryText);
        }
        catch (Exception ex)
        {
            StatusMessage = "Update All failed: " + ex.Message;
            setStatus(StatusMessage);
            log(StatusMessage);
        }
        finally
        {
            IsBusy = false;
            CurrentOperationLabel = "";
            await RefreshDependenciesAsync(preserveStatusMessage: true);
            // Stage 9 & 10: Always trigger centralized reload of dependencies & hardware capabilities after Update All!
            stateCoordinator.NotifyChanged("Update All Tools completed", requiresHardwareReload: true, "yt-dlp", "deno", "mpv", "python", "ffsubsync", "uosc", "thumbfast");
        }
    }

    [RelayCommand] public Task InstallOrUpdateYtDlp() => RunSingleToolAsync(ManagedMediaTool.YtDlp, false);
    [RelayCommand] public Task InstallOrUpdateDeno() => RunSingleToolAsync(ManagedMediaTool.Deno, false);
    [RelayCommand] public Task InstallOrUpdateMpv() => RunSingleToolAsync(ManagedMediaTool.Mpv, false);
    [RelayCommand] public Task InstallOrUpdatePython() => RunSingleToolAsync(ManagedMediaTool.Python, false);
    [RelayCommand] public Task InstallOrUpdateFfsubsync() => RunSingleToolAsync(ManagedMediaTool.Ffsubsync, false);

    [RelayCommand]
    public async Task ExecuteToolAction(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return;
        if (toolId is "ffmpeg" or "ffprobe") { RequestOpenFfmpegCompatibility?.Invoke(); return; }
        if (toolId == MpvPluginManager.UoscId) { await InstallOrUpdateUosc(); return; }
        if (toolId == MpvPluginManager.ThumbfastId) { await InstallOrUpdateThumbfast(); return; }
        if (ManagedToolRegistry.TryParseManagedTool(toolId, out var tool))
            await RunSingleToolAsync(tool, forceReinstall: false);
    }

    [RelayCommand]
    public async Task RepairTool(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return;
        if (toolId is "ffmpeg" or "ffprobe") { RequestOpenFfmpegCompatibility?.Invoke(); return; }
        if (ManagedToolRegistry.TryParseManagedTool(toolId, out var tool))
            await RunSingleToolAsync(tool, forceReinstall: true);
    }

    [RelayCommand]
    public async Task RollbackToolCommandAction(string? toolId)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(toolId)) return;
        if (toolId is "ffmpeg" or "ffprobe") { RequestOpenFfmpegCompatibility?.Invoke(); return; }
        if (!ManagedToolRegistry.TryParseManagedTool(toolId, out var tool)) return;
        try
        {
            var res = installer.RollbackTool(tool);
            StatusMessage = $"{res.DisplayName}: {res.Outcome} — {res.Message}";
            setStatus(StatusMessage);
            log(StatusMessage);
            await RefreshDependenciesAsync(preserveStatusMessage: true);
            stateCoordinator.NotifyChanged($"{res.DisplayName} rolled back", requiresHardwareReload: true, res.ToolId);
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    private async Task RunSingleToolAsync(ManagedMediaTool tool, bool forceReinstall)
    {
        if (IsBusy) return;
        if (isMediaBusy())
        {
            StatusMessage = $"Stop active media jobs before installing/updating {ManagedToolRegistry.DisplayName(tool)}.";
            setStatus(StatusMessage);
            return;
        }
        IsBusy = true;
        OperationProgress = 0;
        ReplaceCts();
        try
        {
            CurrentOperationLabel = $"{(forceReinstall ? "Repairing" : "Installing / updating")} {ManagedToolRegistry.DisplayName(tool)}…";
            var res = await installer.InstallOrUpdateAsync(tool, forceReinstall, (p, m) =>
            {
                OperationProgress = p;
                StatusMessage = m;
            }, opCts!.Token);

            StatusMessage = $"{res.DisplayName} — {res.Outcome}: {res.Message}";
            setStatus(StatusMessage);
            log(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = $"{ManagedToolRegistry.DisplayName(tool)} error: {ex.Message}";
            setStatus(StatusMessage);
            log(StatusMessage);
        }
        finally
        {
            IsBusy = false;
            CurrentOperationLabel = "";
            await RefreshDependenciesAsync(preserveStatusMessage: true);
            // Stage 9: Always refresh active paths & hardware capabilities after any install/update/repair!
            stateCoordinator.NotifyChanged($"{ManagedToolRegistry.DisplayName(tool)} installed/updated", requiresHardwareReload: true, ManagedToolRegistry.ToolId(tool));
        }
    }

    [RelayCommand]
    public void CancelOperation()
    {
        try { opCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private async Task InstallOrUpdateUosc()
    {
        if (isMediaBusy())
        {
            StatusMessage = "Close mpv and active jobs before installing or updating uosc.";
            return;
        }
        IsBusy = true;
        try
        {
            StatusMessage = "Fetching latest official uosc release from GitHub…";
            var entry = await pluginManager.InstallOrUpdateUoscAsync();
            mpvConfig.WriteManagedConfig(getPlaybackSettings());
            StatusMessage = $"Installed uosc {entry.Version} into managed mpv-config.";
            setStatus(StatusMessage);
            log(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = "uosc install/update failed (previous version preserved): " + ex.Message;
            setStatus(StatusMessage);
            log(StatusMessage);
        }
        finally
        {
            IsBusy = false;
            await RefreshDependencies();
        }
    }

    [RelayCommand]
    private async Task ToggleUoscEnabled()
    {
        if (!IsUoscInstalled) return;
        try
        {
            pluginManager.SetPluginEnabled(MpvPluginManager.UoscId, !IsUoscEnabled);
            mpvConfig.WriteManagedConfig(getPlaybackSettings());
            await RefreshDependencies();
            StatusMessage = IsUoscEnabled ? "uosc enabled." : "uosc disabled (fallback to standard mpv OSC).";
            setStatus(StatusMessage);
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private async Task UninstallUosc()
    {
        if (isMediaBusy()) { StatusMessage = "Close mpv first."; return; }
        pluginManager.UninstallPlugin(MpvPluginManager.UoscId);
        mpvConfig.WriteManagedConfig(getPlaybackSettings());
        await RefreshDependencies();
        StatusMessage = "uosc uninstalled. mpv automatically falls back to built-in OSC.";
        setStatus(StatusMessage);
    }

    [RelayCommand]
    private async Task InstallOrUpdateThumbfast()
    {
        if (isMediaBusy()) { StatusMessage = "Close mpv first."; return; }
        IsBusy = true;
        try
        {
            StatusMessage = "Installing optional thumbfast thumbnail plugin…";
            var entry = await pluginManager.InstallOrUpdateThumbfastAsync();
            mpvConfig.WriteManagedConfig(getPlaybackSettings());
            StatusMessage = $"Installed thumbfast ({entry.Version}).";
            setStatus(StatusMessage);
            log(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = "thumbfast install failed: " + ex.Message;
            log(StatusMessage);
        }
        finally
        {
            IsBusy = false;
            await RefreshDependencies();
        }
    }

    [RelayCommand]
    private async Task ToggleThumbfastEnabled()
    {
        if (!IsThumbfastInstalled) return;
        try
        {
            pluginManager.SetPluginEnabled(MpvPluginManager.ThumbfastId, !IsThumbfastEnabled);
            mpvConfig.WriteManagedConfig(getPlaybackSettings());
            await RefreshDependencies();
            StatusMessage = IsThumbfastEnabled ? "thumbfast enabled." : "thumbfast disabled.";
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private async Task UninstallThumbfast()
    {
        if (isMediaBusy()) { StatusMessage = "Close mpv first."; return; }
        pluginManager.UninstallPlugin(MpvPluginManager.ThumbfastId);
        mpvConfig.WriteManagedConfig(getPlaybackSettings());
        await RefreshDependencies();
        StatusMessage = "thumbfast uninstalled.";
    }

    [RelayCommand]
    private void OpenConfigFolder()
    {
        try
        {
            mpvConfig.EnsureDirectoryLayout();
            Tools.OpenFolder(mpvConfig.ManagedConfigDir);
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private void OpenPrivateToolsFolder()
    {
        try
        {
            ManagedToolRegistry.Default.EnsureDirectoryStructure();
            Tools.OpenFolder(ManagedToolRegistry.Default.ToolsRoot);
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
    }

    [RelayCommand]
    private void RestoreDefaultMpvConfig()
    {
        try
        {
            mpvConfig.RestoreDefaultConfig(getPlaybackSettings());
            StatusMessage = "Restored default managed mpv.conf and input.conf.";
            setStatus(StatusMessage);
        }
        catch (Exception ex) { StatusMessage = ex.Message; }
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
