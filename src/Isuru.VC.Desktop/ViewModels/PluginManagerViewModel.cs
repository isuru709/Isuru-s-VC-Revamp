using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Isuru.VC.Core;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Player;

namespace Isuru.VC.Desktop.ViewModels;

public partial class PluginManagerViewModel : ObservableObject
{
    private readonly DependencyUpdateService depService;
    private readonly MpvPluginManager pluginManager;
    private readonly MpvConfigurationService mpvConfig;
    private readonly Func<bool> isPlayerRunning;
    private readonly Func<MpvPlaybackSettings> getPlaybackSettings;
    private readonly Action onPluginStateChanged;
    private readonly Action<string> log;
    private readonly Action<string> setStatus;

    public ObservableCollection<DependencyInfo> Dependencies { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool isBusy;

    [ObservableProperty] private string statusMessage = "Checking dependencies and managed plugins…";
    [ObservableProperty] private string uoscStatus = "Not installed";
    [ObservableProperty] private string thumbfastStatus = "Not installed";
    [ObservableProperty] private bool isUoscInstalled;
    [ObservableProperty] private bool isUoscEnabled;
    [ObservableProperty] private bool isThumbfastInstalled;
    [ObservableProperty] private bool isThumbfastEnabled;

    public bool IsIdle => !IsBusy;

    public PluginManagerViewModel(
        DependencyUpdateService depService,
        MpvPluginManager pluginManager,
        MpvConfigurationService mpvConfig,
        Func<bool> isPlayerRunning,
        Func<MpvPlaybackSettings> getPlaybackSettings,
        Action onPluginStateChanged,
        Action<string> log,
        Action<string> setStatus)
    {
        this.depService = depService;
        this.pluginManager = pluginManager;
        this.mpvConfig = mpvConfig;
        this.isPlayerRunning = isPlayerRunning;
        this.getPlaybackSettings = getPlaybackSettings;
        this.onPluginStateChanged = onPluginStateChanged;
        this.log = log;
        this.setStatus = setStatus;
    }

    [RelayCommand]
    public async Task RefreshDependencies()
    {
        IsBusy = true;
        try
        {
            var items = await depService.InspectAllAsync();
            Dependencies.Clear();
            foreach (var it in items) Dependencies.Add(it);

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

            StatusMessage = $"Checked {items.Count} tool(s) and plugin(s). Managed mpv config: {mpvConfig.ManagedConfigDir}";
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
    private async Task CheckMpvUpdate()
    {
        IsBusy = true;
        try
        {
            var (_, msg) = await depService.CheckMpvUpdateAsync(isPlayerRunning());
            StatusMessage = msg;
            setStatus(msg);
            log("mpv update check: " + msg);
        }
        catch (Exception ex)
        {
            StatusMessage = "mpv update check failed: " + ex.Message;
            log(StatusMessage);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task InstallOrUpdateUosc()
    {
        if (isPlayerRunning())
        {
            StatusMessage = "Close mpv before installing or updating uosc.";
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
            await RefreshDependencies();
        }
        catch (Exception ex)
        {
            StatusMessage = "uosc install/update failed (previous version preserved): " + ex.Message;
            setStatus(StatusMessage);
            log(StatusMessage);
        }
        finally { IsBusy = false; }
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
        if (isPlayerRunning()) { StatusMessage = "Close mpv first."; return; }
        pluginManager.UninstallPlugin(MpvPluginManager.UoscId);
        mpvConfig.WriteManagedConfig(getPlaybackSettings());
        await RefreshDependencies();
        StatusMessage = "uosc uninstalled. mpv automatically falls back to built-in OSC.";
        setStatus(StatusMessage);
    }

    [RelayCommand]
    private async Task InstallOrUpdateThumbfast()
    {
        if (isPlayerRunning()) { StatusMessage = "Close mpv first."; return; }
        IsBusy = true;
        try
        {
            StatusMessage = "Installing optional thumbfast thumbnail plugin…";
            var entry = await pluginManager.InstallOrUpdateThumbfastAsync();
            mpvConfig.WriteManagedConfig(getPlaybackSettings());
            StatusMessage = $"Installed thumbfast ({entry.Version}).";
            setStatus(StatusMessage);
            log(StatusMessage);
            await RefreshDependencies();
        }
        catch (Exception ex)
        {
            StatusMessage = "thumbfast install failed: " + ex.Message;
            log(StatusMessage);
        }
        finally { IsBusy = false; }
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
        if (isPlayerRunning()) { StatusMessage = "Close mpv first."; return; }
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
}
