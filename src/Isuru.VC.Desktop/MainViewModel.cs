using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Isuru.VC.Core;
using Isuru.VC.Core.Capabilities;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Ffmpeg;
using Isuru.VC.Core.Player;
using Isuru.VC.Desktop.ViewModels;

namespace Isuru.VC.Desktop;

public partial class QueueItem : ObservableObject
{
    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public string FolderName => Path.GetDirectoryName(FilePath) ?? "";

    [ObservableProperty] private string status = "Pending";
    [ObservableProperty] private string detail = "";

    public QueueItem(string filePath) => FilePath = filePath;
    public override string ToString() => FilePath;
}

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly SecretStore secrets = new();
    private readonly DependencyOperationLock operationLock = new();
    private readonly DependencyStateCoordinator stateCoordinator = new();
    private readonly FfmpegInstallationService ffmpegInstallService = new();
    private readonly FfmpegCandidateDiscoveryService ffmpegDiscoveryService = new();
    private readonly FfmpegValidationService ffmpegValidationService = new();
    private readonly FfmpegUpdateService ffmpegUpdateService;
    private readonly FfmpegRollbackService ffmpegRollbackService;
    private readonly MpvConfigurationService mpvConfig = new();
    private readonly MpvPluginManager mpvPluginManager;
    private readonly ManagedDependencyInstaller managedInstaller;
    private readonly MpvController mpvController = new();
    private readonly EncoderCapabilityService capabilityService = new();
    private readonly DependencyUpdateService dependencyService;

    public FfmpegCompatibilityViewModel FfmpegCompatibility { get; }
    public HardwareDiagnosticsViewModel Hardware { get; }
    public PlayerViewModel Player { get; }
    public SubtitleWorkspaceViewModel Subtitles { get; }
    public PluginManagerViewModel Plugins { get; }

    public ObservableCollection<QueueItem> Files { get; } = [];
    // Starts EMPTY until real hardware/software probe completes — never displays unverified GPU encoders.
    public ObservableCollection<Encoder> Encoders { get; } = [];
    public ObservableCollection<UsableDeviceOption> AvailableGpuDevices { get; } = [];

    [ObservableProperty] private UsableDeviceOption? selectedGpuDevice;
    public bool HasMultipleGpuDevices => AvailableGpuDevices.Count > 1;
    public bool ShowGpuDeviceSelector => AvailableGpuDevices.Count > 0;
    [ObservableProperty] private int toolsSubTabIndex;

    public string[] Formats => EncodingPlan.Formats;
    public Resolution[] Resolutions => EncodingPlan.Resolutions;
    public Mode[] Modes => [Isuru.VC.Core.Mode.Compress, Isuru.VC.Core.Mode.Quality, Isuru.VC.Core.Mode.Fast];
    public int[] BitDepthOptions => [8, 10, 12];
    public EncodingProfileMode[] ProfileModeOptions => [EncodingProfileMode.LegacyOriginal, EncodingProfileMode.LegacyCompatible, EncodingProfileMode.ModernOptimized];
    public string[] DownloadTypes => ["Video + audio", "MP3 audio"];
    public string[] Qualities => ["Best available", "1080p", "720p", "480p"];
    public string PlatformBadge => OperatingSystem.IsWindows() ? "LOCAL • WINDOWS" : OperatingSystem.IsLinux() ? "LOCAL • LINUX" : "LOCAL • DESKTOP";

    [ObservableProperty] private int selectedTabIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedFile), nameof(CanMoveUp), nameof(CanMoveDown))]
    private QueueItem? selectedFile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideo), nameof(CompatibilityWarning), nameof(HasCompatibilityWarning), nameof(CanStartConversion), nameof(ModeSummary))]
    private string format = "mp4";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompatibilityWarning), nameof(HasCompatibilityWarning), nameof(CanStartConversion), nameof(CanToggle10Bit), nameof(TenBitHint))]
    private Encoder? encoder;

    [ObservableProperty] private Resolution resolution = EncodingPlan.Resolutions[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeSummary))]
    private Mode mode = Isuru.VC.Core.Mode.Compress;

    [ObservableProperty] private bool preserveAspect = true;
    [ObservableProperty] private bool highBitDepth;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TenBitHint), nameof(ProfileCompatibilityWarning), nameof(HasProfileCompatibilityWarning))]
    private int selectedBitDepth = 8;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProfileCompatibilityWarning), nameof(HasProfileCompatibilityWarning))]
    private EncodingProfileMode selectedProfileMode = EncodingProfileMode.LegacyOriginal;

    [ObservableProperty] private string subtitle = "";
    [ObservableProperty] private string outputFolder = "";
    [ObservableProperty] private string customName = "";
    [ObservableProperty] private string encoderDetectionNotice = "Detecting graphics hardware and verifying encoders…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConversionIdle), nameof(HasWork), nameof(CanStartConversion), nameof(CanUseCustomName), nameof(CanMoveUp), nameof(CanMoveDown), nameof(HasSelectedFile), nameof(HasFiles), nameof(CanClearQueue))]
    private bool isConverting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConversionPercentText))]
    private double conversionProgress;

    [ObservableProperty] private string conversionStatus = "Ready to convert.";
    [ObservableProperty] private string pauseLabel = "Pause";

    // Download tab properties
    [ObservableProperty] private string url = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoDownload))]
    private string downloadType = "Video + audio";

    [ObservableProperty] private string quality = "Best available";
    [ObservableProperty] private bool playlist;
    [ObservableProperty] private bool downloadSubtitles;
    [ObservableProperty] private string downloadSubtitleLanguages = "en,si";
    [ObservableProperty] private string downloadFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    [ObservableProperty] private decimal? fragments = 16;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompletedDownload))]
    private string lastCompletedDownloadPath = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CookiesActive), nameof(CookiesBadgeText))]
    private string cookies = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadIdle), nameof(DownloadEditable), nameof(CanStopDownload), nameof(HasWork))]
    private bool isDownloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadEditable), nameof(CanStopDownload), nameof(DownloadLabel))]
    private bool downloadPaused;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadIdle), nameof(DownloadEditable), nameof(HasWork))]
    private bool isUpdating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadPercentText))]
    private double downloadProgress;

    [ObservableProperty] private string downloadStatus = "Ready to download.";

    [ObservableProperty] private string status = "Ready";
    [ObservableProperty] private string log = "";
    [ObservableProperty] private bool desktopNotifications = true;
    [ObservableProperty] private string themeToggleLabel = "☀ Light";

    public bool IsVideo => Format != "mp3";
    public bool ConversionIdle => !IsConverting;
    public bool HasFiles => Files.Count > 0;
    public bool CanClearQueue => ConversionIdle && HasFiles;
    public bool IsQueueEmpty => Files.Count == 0;
    public bool HasSelectedFile => ConversionIdle && SelectedFile != null;
    public bool CanUseCustomName => ConversionIdle && Files.Count <= 1;
    public string QueueSummary => Files.Count == 0 ? "No files queued" : Files.Count == 1 ? "1 file queued" : $"{Files.Count} files queued";
    public bool CanMoveUp => ConversionIdle && SelectedFile != null && Files.IndexOf(SelectedFile) > 0;
    public bool CanMoveDown => ConversionIdle && SelectedFile != null && Files.IndexOf(SelectedFile) is var idx && idx >= 0 && idx < Files.Count - 1;
    public string? CompatibilityWarning => Format == "mp3"
        ? null
        : Encoder == null
            ? (Hardware.IsScanning ? null : "No verified encoder available for this format/bit-depth. Check Tools & Plugins.")
            : EncodingPlan.CompatibilityHint(Format, Encoder);
    public bool HasCompatibilityWarning => CompatibilityWarning != null;
    public bool CanStartConversion => ConversionIdle && !HasCompatibilityWarning && (Format == "mp3" || Encoder != null);

    public bool CanToggle10Bit
    {
        get
        {
            if (!IsVideo || Encoder == null || Encoder.Id == "libvvenc") return false;
            if (SelectedGpuDevice != null && Encoder.Family != "cpu")
                return SelectedGpuDevice.Supports10Bit;
            var cap = verifiedCapabilities.FirstOrDefault(c => c.EncoderId == Encoder.Id);
            return cap != null && cap.Supports10Bit;
        }
    }

    public string TenBitHint
    {
        get
        {
            if (Encoder?.Id == "libvvenc") return "VVC (libvvenc) always encodes in 10-bit.";
            if (Encoder == null) return "Waiting for encoder verification…";
            var cap = verifiedCapabilities.FirstOrDefault(c => c.EncoderId == Encoder.Id);
            if (cap == null) return "10-bit capability not verified yet.";
            if (SelectedGpuDevice != null && Encoder.Family != "cpu")
            {
                if (SelectedGpuDevice.Supports10Bit)
                    return $"Enable 10-bit encoding (verified on {SelectedGpuDevice.Vendor} {Path.GetFileName(SelectedGpuDevice.DeviceId)})";
                var alt10 = cap.UsableDevices?.FirstOrDefault(d => d.Supports10Bit);
                return alt10 != null
                    ? $"10-bit not supported on {SelectedGpuDevice.Vendor} ({Path.GetFileName(SelectedGpuDevice.DeviceId)}) — 8-bit only (switch GPU device to {alt10.Vendor} for 10-bit)"
                    : $"10-bit encoding is not supported on {SelectedGpuDevice.Vendor} (8-bit only)";
            }
            return cap.Supports10Bit
                ? "Enable 10-bit encoding (verified supported on this encoder)"
                : "10-bit encoding is not supported by this verified encoder (8-bit only)";
        }
    }

    public string ModeSummary => Mode switch
    {
        Isuru.VC.Core.Mode.Compress => $"Compress • smaller files • audio {EncodingPlan.AudioBitrate(Mode)}",
        Isuru.VC.Core.Mode.Quality => $"Quality • higher detail • audio {EncodingPlan.AudioBitrate(Mode)}",
        _ => $"Fast • quicker processing • audio {EncodingPlan.AudioBitrate(Mode)}"
    };

    public string ConversionPercentText => $"{ConversionProgress:0}%";
    public string DownloadPercentText => $"{DownloadProgress:0}%";
    public bool VideoDownload => DownloadType != "MP3 audio";
    public bool DownloadIdle => !IsDownloading && !IsUpdating;
    public bool DownloadEditable => DownloadIdle && !DownloadPaused;
    public bool CanStopDownload => IsDownloading || DownloadPaused;
    public string DownloadLabel => DownloadPaused ? "Resume download" : "Start download";
    public bool HasCompletedDownload => !string.IsNullOrWhiteSpace(LastCompletedDownloadPath) && File.Exists(LastCompletedDownloadPath);
    public bool HasWork => IsDownloading || IsConverting || IsUpdating || Subtitles.IsBusy || Plugins.IsBusy || FfmpegCompatibility.IsBusy;
    public bool CookiesActive => !string.IsNullOrWhiteSpace(Cookies);
    public string CookiesBadgeText => CookiesActive
        ? $"Using local cookies file: {Path.GetFileName(Cookies)} (never persisted)"
        : "No cookies selected (public media only)";

    public string? ProfileCompatibilityWarning => Encoder == null
        ? null
        : verifiedCapabilities.FirstOrDefault(c => c.EncoderId == Encoder.Id)?.ProfileCompatibilityWarning;
    public bool HasProfileCompatibilityWarning => !string.IsNullOrWhiteSpace(ProfileCompatibilityWarning);

    private CancellationTokenSource? conversionCts, downloadCts;
    private RunningJob? converter;
    private bool pauseRequested;
    private string? pausedExe;
    private string[]? pausedArgs;
    private readonly Queue<string> activity = new();
    private bool loadingSettings;
    private string currentTheme = "Dark";
    private string savedPreferredEncoderId = "libx264";
    private string? savedPreferredDeviceId;
    private IReadOnlyList<EncoderCapability> verifiedCapabilities = [];
    private HardwareProbeReport? pendingReportWhileConverting;

    public MainViewModel()
    {
        mpvPluginManager = new MpvPluginManager(mpvConfig);
        managedInstaller = new ManagedDependencyInstaller(ManagedToolRegistry.Default, mpvConfig, mpvPluginManager, operationLock);
        dependencyService = new DependencyUpdateService(mpvConfig, mpvPluginManager, null, operationLock, ManagedToolRegistry.Default);
        ffmpegUpdateService = new FfmpegUpdateService(ffmpegInstallService, ffmpegValidationService, operationLock);
        ffmpegRollbackService = new FfmpegRollbackService(ffmpegInstallService, operationLock);

        Hardware = new HardwareDiagnosticsViewModel(capabilityService, AddLog, s => Status = s);
        Player = new PlayerViewModel(mpvController, mpvConfig, () => Cookies.Trim(), AddLog, s => Status = s, SaveSettings);
        Subtitles = new SubtitleWorkspaceViewModel(secrets, () => Player, () => LastCompletedDownloadPath, () => Options(), AddLog, s => Status = s, SaveSettings);
        Plugins = new PluginManagerViewModel(dependencyService, managedInstaller, mpvPluginManager, mpvConfig, stateCoordinator, () => Player.IsPlayerRunning || operationLock.HasActiveMediaJobs, () => Player.BuildPlaybackSettings(), () => Player.RefreshUiSummary(), SaveSettings, AddLog, s => Status = s);
        Plugins.RequestOpenFfmpegCompatibility += () =>
        {
            SelectedTabIndex = 4; // 05 Tools & Plugins
            ToolsSubTabIndex = 1; // FFmpeg Compatibility sub-tab
        };
        FfmpegCompatibility = new FfmpegCompatibilityViewModel(
            ffmpegInstallService, ffmpegDiscoveryService, ffmpegValidationService, ffmpegUpdateService, ffmpegRollbackService,
            async () =>
            {
                stateCoordinator.NotifyChanged("FFmpeg installation updated", requiresHardwareReload: true, "ffmpeg", "ffprobe");
                await ReloadMediaEngineAsync(stateCoordinator.CurrentSequence, forceHardwareRescan: true);
            },
            AddLog, s => Status = s);

        stateCoordinator.DependencyChanged += OnDependencyStateChanged;
        Hardware.ReportUpdated += OnHardwareReportUpdated;
        AvailableGpuDevices.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasMultipleGpuDevices));
            OnPropertyChanged(nameof(ShowGpuDeviceSelector));
        };

        // Cross-tab workflow bindings (Stage 9)
        Player.RequestSearchSubtitlesForVideo += video =>
        {
            SelectedTabIndex = 3; // 04 Subtitles & Merge
            if (File.Exists(video))
            {
                Subtitles.AddVideos([video]);
                _ = Subtitles.SearchSubtitles();
            }
            else
            {
                Subtitles.SelectedMediaItem = null;
                Subtitles.SearchTitle = Path.GetFileNameWithoutExtension(video);
                _ = Subtitles.SearchViaMpv();
            }
        };
        Player.RequestOpenSubtitlesWorkspace += () => SelectedTabIndex = 3;
        Player.RequestOpenPluginsTab += () => SelectedTabIndex = 4;

        Subtitles.RequestOpenInConverter += (video, sub) =>
        {
            if (File.Exists(video)) AddFiles([video]);
            if (File.Exists(sub)) Subtitle = sub;
            SelectedTabIndex = 0; // 01 Convert
            Status = "Loaded video & subtitle into Converter.";
        };
        Subtitles.RequestOpenInPlayer += video =>
        {
            if (!string.IsNullOrWhiteSpace(video)) Player.PlayerInput = video;
            SelectedTabIndex = 2; // 03 Player
        };
        Subtitles.RequestInstallFfsubsync += () =>
        {
            SelectedTabIndex = 4; // 05 Tools & Plugins
            ToolsSubTabIndex = 0; // Dependencies sub-tab
            _ = Plugins.InstallOrUpdateFfsubsync();
        };

        Files.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasFiles));
            OnPropertyChanged(nameof(CanClearQueue));
            OnPropertyChanged(nameof(IsQueueEmpty));
            OnPropertyChanged(nameof(QueueSummary));
            OnPropertyChanged(nameof(CanUseCustomName));
            OnPropertyChanged(nameof(CanMoveUp));
            OnPropertyChanged(nameof(CanMoveDown));
        };

        LoadSettings();
    }

    public string CurrentTheme => currentTheme;

    public void SetThemeState(string themeName)
    {
        currentTheme = themeName is "Light" ? "Light" : "Dark";
        ThemeToggleLabel = currentTheme == "Dark" ? "☀ Light" : "☾ Dark";
        SaveSettings();
    }

    private void LoadSettings()
    {
        loadingSettings = true;
        try
        {
            var s = AppSettings.Load();
            currentTheme = s.Theme;
            ThemeToggleLabel = currentTheme == "Dark" ? "☀ Light" : "☾ Dark";
            if (EncodingPlan.Formats.Contains(s.Format)) Format = s.Format;
            // Remember preferred encoder ID, but NEVER force unverified encoders into the dropdown before probing.
            savedPreferredEncoderId = s.EncoderId;
            savedPreferredDeviceId = s.PreferredHardwareDeviceId;
            if (EncodingPlan.Resolutions.FirstOrDefault(r => r.Label == s.ResolutionLabel) is { } res) Resolution = res;
            Mode = s.Mode;
            PreserveAspect = s.PreserveAspect;
            SelectedBitDepth = s.BitDepth is 8 or 10 or 12 ? s.BitDepth : (s.HighBitDepth ? 10 : 8);
            HighBitDepth = SelectedBitDepth >= 10;
            SelectedProfileMode = s.ProfileMode;
            OutputFolder = s.OutputFolder;
            if (DownloadTypes.Contains(s.DownloadType)) DownloadType = s.DownloadType;
            if (Qualities.Contains(s.Quality)) Quality = s.Quality;
            Playlist = s.Playlist;
            DownloadSubtitles = s.DownloadSubtitles;
            DownloadSubtitleLanguages = string.IsNullOrWhiteSpace(s.DownloadSubtitleLanguages) ? "en,si" : s.DownloadSubtitleLanguages;
            if (!string.IsNullOrWhiteSpace(s.DownloadFolder)) DownloadFolder = s.DownloadFolder;
            Fragments = Math.Clamp(s.Fragments, 1, 16);
            DesktopNotifications = s.DesktopNotifications;

            Plugins.ApplySettings(s);
            Player.ApplySettings(s);
            Subtitles.ApplySettings(s);
        }
        finally
        {
            loadingSettings = false;
        }
    }

    public void SaveSettings()
    {
        if (loadingSettings) return;
        var s = new AppSettings
        {
            Theme = currentTheme,
            Format = Format,
            EncoderId = Encoder?.Id ?? savedPreferredEncoderId,
            ResolutionLabel = Resolution?.Label ?? EncodingPlan.Resolutions[0].Label,
            Mode = Mode,
            PreserveAspect = PreserveAspect,
            HighBitDepth = SelectedBitDepth >= 10,
            BitDepth = SelectedBitDepth,
            ProfileMode = SelectedProfileMode,
            PreferredHardwareDeviceId = SelectedGpuDevice?.DeviceId ?? savedPreferredDeviceId,
            DependencyMode = ManagedToolRegistry.Default.ResolutionMode,
            IncludeFfsubsyncInUpdateAll = Plugins.IncludeFfsubsyncInUpdateAll,
            OutputFolder = OutputFolder,
            DownloadType = DownloadType,
            Quality = Quality,
            Playlist = Playlist,
            DownloadSubtitles = DownloadSubtitles,
            DownloadSubtitleLanguages = DownloadSubtitleLanguages,
            DownloadFolder = DownloadFolder,
            Fragments = Math.Clamp((int)(Fragments ?? 16), 1, 16),
            DesktopNotifications = DesktopNotifications
        };
        Player.CopyToSettings(s);
        Subtitles.CopyToSettings(s);
        AppSettings.Save(s);
    }

    partial void OnFormatChanged(string value)
    {
        if (!IsConverting && verifiedCapabilities.Count > 0)
            RebuildVerifiedEncoderDropdown(notifyIfFallback: false);
        SaveSettings();
    }

    partial void OnEncoderChanged(Encoder? value)
    {
        if (value != null)
        {
            savedPreferredEncoderId = value.Id;
            if (value.Id == "libvvenc" && SelectedBitDepth != 10)
            {
                SelectedBitDepth = 10;
            }
            else if (SelectedBitDepth >= 10 && !CanToggle10Bit && value.Id != "libvvenc")
            {
                SelectedBitDepth = 8;
            }
            RefreshAvailableGpuDevicesForEncoder(value);
        }
        else
        {
            AvailableGpuDevices.Clear();
            SelectedGpuDevice = null;
        }
        OnPropertyChanged(nameof(ProfileCompatibilityWarning));
        OnPropertyChanged(nameof(HasProfileCompatibilityWarning));
        SaveSettings();
    }

    partial void OnSelectedGpuDeviceChanged(UsableDeviceOption? value)
    {
        if (value != null && !string.IsNullOrWhiteSpace(value.DeviceId))
            savedPreferredDeviceId = value.DeviceId;
        OnPropertyChanged(nameof(CanToggle10Bit));
        OnPropertyChanged(nameof(TenBitHint));
        SaveSettings();
    }

    private void RefreshAvailableGpuDevicesForEncoder(Encoder enc)
    {
        var prevId = SelectedGpuDevice?.DeviceId ?? savedPreferredDeviceId;
        AvailableGpuDevices.Clear();
        var cap = verifiedCapabilities.FirstOrDefault(c => c.EncoderId == enc.Id && c.IsUsable);
        if (cap?.UsableDevices is { Count: > 0 } devices && enc.Family != "cpu")
        {
            // Stage 8: Filter devices strictly by requested bit depth so a GPU that only supports 8-bit
            // (e.g., AMD Polaris12 HEVC VAAPI) is never selected when 10-bit is requested!
            var eligible = devices.Where(d =>
                SelectedBitDepth == 12 ? d.Supports12Bit
                : SelectedBitDepth == 10 ? d.Supports10Bit
                : d.Supports8Bit).ToList();

            foreach (var d in eligible) AvailableGpuDevices.Add(d);
            SelectedGpuDevice = AvailableGpuDevices.FirstOrDefault(d => d.DeviceId == prevId) ?? AvailableGpuDevices.FirstOrDefault();
        }
        else
        {
            SelectedGpuDevice = null;
        }
        OnPropertyChanged(nameof(HasMultipleGpuDevices));
        OnPropertyChanged(nameof(ShowGpuDeviceSelector));
    }

    partial void OnHighBitDepthChanged(bool value)
    {
        var desired = value ? (SelectedBitDepth >= 10 ? SelectedBitDepth : 10) : 8;
        if (SelectedBitDepth != desired)
            SelectedBitDepth = desired;
        else if (!IsConverting && verifiedCapabilities.Count > 0)
            RebuildVerifiedEncoderDropdown(notifyIfFallback: false);
        SaveSettings();
    }

    partial void OnSelectedBitDepthChanged(int value)
    {
        bool wantHigh = value >= 10;
        if (HighBitDepth != wantHigh) HighBitDepth = wantHigh;
        if (!IsConverting && verifiedCapabilities.Count > 0)
        {
            RebuildVerifiedEncoderDropdown(notifyIfFallback: false);
            if (Encoder != null) RefreshAvailableGpuDevicesForEncoder(Encoder);
        }
        SaveSettings();
    }

    partial void OnSelectedProfileModeChanged(EncodingProfileMode value)
    {
        // Stage 15: Refresh compatibility warnings, bit-depth hints, and preflight state
        // without dropping verified hardware capabilities or disturbing any running job!
        OnPropertyChanged(nameof(CompatibilityWarning));
        OnPropertyChanged(nameof(HasCompatibilityWarning));
        OnPropertyChanged(nameof(ProfileCompatibilityWarning));
        OnPropertyChanged(nameof(HasProfileCompatibilityWarning));
        OnPropertyChanged(nameof(CanStartConversion));
        OnPropertyChanged(nameof(CanToggle10Bit));
        OnPropertyChanged(nameof(TenBitHint));
        OnPropertyChanged(nameof(ModeSummary));
        if (!IsConverting && Encoder != null)
            RefreshAvailableGpuDevicesForEncoder(Encoder);
        SaveSettings();
    }

    private void OnDependencyStateChanged(DependencyChangedEvent evt)
    {
        _ = ReloadMediaEngineAsync(evt.Sequence, evt.RequiresHardwareReload);
    }

    private async Task ReloadMediaEngineAsync(long observedSequence, bool forceHardwareRescan)
    {
        try
        {
            ffmpegInstallService.InvalidateCache();
            if (forceHardwareRescan) capabilityService.InvalidateCache();

            await FfmpegCompatibility.InitializeAsync();
            if (!stateCoordinator.IsCurrent(observedSequence)) return;

            if (forceHardwareRescan)
            {
                await Hardware.ScanAsync(forceRefresh: true);
                if (!stateCoordinator.IsCurrent(observedSequence)) return;
            }

            await Plugins.RefreshDependenciesAsync(preserveStatusMessage: true);
            await Subtitles.RefreshProviderStatusesAsync();
        }
        catch (Exception ex)
        {
            AddLog("Media engine reload error: " + ex.Message);
        }
    }

    partial void OnResolutionChanged(Resolution value) => SaveSettings();
    partial void OnModeChanged(Mode value) => SaveSettings();
    partial void OnPreserveAspectChanged(bool value) => SaveSettings();
    partial void OnOutputFolderChanged(string value) => SaveSettings();
    partial void OnDownloadTypeChanged(string value) => SaveSettings();
    partial void OnQualityChanged(string value) => SaveSettings();
    partial void OnPlaylistChanged(bool value) => SaveSettings();
    partial void OnDownloadSubtitlesChanged(bool value) => SaveSettings();
    partial void OnDownloadSubtitleLanguagesChanged(string value) => SaveSettings();
    partial void OnDownloadFolderChanged(string value) => SaveSettings();
    partial void OnFragmentsChanged(decimal? value) => SaveSettings();
    partial void OnDesktopNotificationsChanged(bool value) => SaveSettings();

    private void OnHardwareReportUpdated(HardwareProbeReport report)
    {
        if (IsConverting)
        {
            // Never change the encoder list mid-conversion; apply once finished.
            pendingReportWhileConverting = report;
            return;
        }
        ApplyHardwareReport(report);
    }

    private void ApplyHardwareReport(HardwareProbeReport report)
    {
        verifiedCapabilities = report.Capabilities;
        FfmpegCompatibility.UpdateFromHardwareReport(report);
        RebuildVerifiedEncoderDropdown(notifyIfFallback: true);
    }

    private void RebuildVerifiedEncoderDropdown(bool notifyIfFallback)
    {
        var previousId = Encoder?.Id ?? savedPreferredEncoderId;
        // Stage 8: Use explicit SelectedBitDepth (8/10/12) and keep mandatory-10-bit VVC selectable in 8-bit MP4 mode
        // (selecting libvvenc switches SelectedBitDepth to 10 automatically).
        var usable = EncoderCapabilityService.FilterUsableEncoders(
            verifiedCapabilities, Format,
            requiredBitDepth: SelectedBitDepth,
            includeMandatory10BitIn8BitMode: true);

        // If 10-bit or 12-bit filter eliminated everything, fall back cleanly to 8-bit verified encoders.
        if (usable.Count == 0 && SelectedBitDepth > 8)
        {
            SelectedBitDepth = 8;
            usable = EncoderCapabilityService.FilterUsableEncoders(
                verifiedCapabilities, Format,
                requiredBitDepth: 8,
                includeMandatory10BitIn8BitMode: true);
        }

        Encoders.Clear();
        foreach (var e in usable) Encoders.Add(e);

        if (usable.Count == 0)
        {
            Encoder = null;
            EncoderDetectionNotice = verifiedCapabilities.Count == 0
                ? "FFmpeg not found or hardware probe failed. No encoders available."
                : $"No verified encoders support {Format.ToUpperInvariant()} on this machine.";
            OnPropertyChanged(nameof(CanStartConversion));
            OnPropertyChanged(nameof(CompatibilityWarning));
            OnPropertyChanged(nameof(HasCompatibilityWarning));
            return;
        }

        var exact = usable.FirstOrDefault(e => e.Id == previousId);
        if (exact != null)
        {
            Encoder = exact;
            var hwCount = usable.Count(e => e.Family != "cpu");
            EncoderDetectionNotice = $"Showing {usable.Count} verified encoder(s) ({hwCount} hardware) compatible with {Format.ToUpperInvariant()}.";
        }
        else
        {
            var fallback = usable.FirstOrDefault(e => e.Id == "libx264")
                ?? usable.FirstOrDefault(e => e.Family == "cpu")
                ?? usable[0];
            Encoder = fallback;

            if (notifyIfFallback && !string.IsNullOrWhiteSpace(previousId) && previousId != fallback.Id)
            {
                var failedCap = verifiedCapabilities.FirstOrDefault(c => c.EncoderId == previousId);
                var why = failedCap != null ? failedCap.StatusDisplay : "unavailable";
                EncoderDetectionNotice = $"Saved encoder '{previousId}' is {why}. Switched to verified '{fallback.Label}'.";
                Status = EncoderDetectionNotice;
                AddLog(EncoderDetectionNotice);
            }
            else
            {
                EncoderDetectionNotice = $"Showing {usable.Count} verified encoder(s) compatible with {Format.ToUpperInvariant()}.";
            }
        }

        OnPropertyChanged(nameof(CanToggle10Bit));
        OnPropertyChanged(nameof(TenBitHint));
        OnPropertyChanged(nameof(CanStartConversion));
        OnPropertyChanged(nameof(CompatibilityWarning));
        OnPropertyChanged(nameof(HasCompatibilityWarning));
    }

    private void AddLog(string line)
    {
        var clean = Tools.SanitizeLogLine(line, Cookies);
        activity.Enqueue($"{DateTime.Now:HH:mm:ss}  {clean}");
        while (activity.Count > 250) activity.Dequeue();
        Log = string.Join(Environment.NewLine, activity);
    }

    private void Error(string message)
    {
        Status = message;
        AddLog(message);
    }

    public void AddFiles(IEnumerable<string> files)
    {
        if (!ConversionIdle) return;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        int added = 0;
        foreach (var raw in files)
        {
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw)) continue;
            var full = Path.GetFullPath(raw);
            if (!Files.Any(item => string.Equals(item.FilePath, full, cmp)))
            {
                Files.Add(new QueueItem(full));
                added++;
            }
        }
        if (Files.Count > 0 && (SelectedFile == null || added > 0))
            SelectedFile = Files.Last();
        Status = added > 0 ? $"Added {added} file(s) • {QueueSummary}" : QueueSummary;
    }

    [RelayCommand]
    private void MoveUp()
    {
        if (SelectedFile == null) return;
        var i = Files.IndexOf(SelectedFile);
        if (i > 0)
        {
            Files.Move(i, i - 1);
            OnPropertyChanged(nameof(CanMoveUp));
            OnPropertyChanged(nameof(CanMoveDown));
        }
    }

    [RelayCommand]
    private void MoveDown()
    {
        if (SelectedFile == null) return;
        var i = Files.IndexOf(SelectedFile);
        if (i >= 0 && i < Files.Count - 1)
        {
            Files.Move(i, i + 1);
            OnPropertyChanged(nameof(CanMoveUp));
            OnPropertyChanged(nameof(CanMoveDown));
        }
    }

    [RelayCommand]
    private void Remove()
    {
        if (SelectedFile == null) return;
        var idx = Files.IndexOf(SelectedFile);
        Files.Remove(SelectedFile);
        SelectedFile = Files.Count > 0 ? Files[Math.Min(idx, Files.Count - 1)] : null;
        Status = QueueSummary;
    }

    [RelayCommand]
    private void Clear()
    {
        Files.Clear();
        SelectedFile = null;
        Status = "Queue cleared.";
    }

    [RelayCommand] private void ClearSubtitle() => Subtitle = "";
    [RelayCommand] private void ClearCookies() => Cookies = "";

    [RelayCommand]
    private void ClearLog()
    {
        activity.Clear();
        Log = "";
    }

    // Cross-tab actions from Converter (Stage 9)
    [RelayCommand]
    private void FindSubtitleForConverterFile()
    {
        var target = SelectedFile?.FilePath ?? Files.FirstOrDefault()?.FilePath;
        SelectedTabIndex = 3; // 04 Subtitles & Merge
        if (!string.IsNullOrWhiteSpace(target) && File.Exists(target))
        {
            Subtitles.AddVideos([target]);
            _ = Subtitles.SearchSubtitles();
        }
    }

    [RelayCommand]
    private void UseDownloadedSubtitleInConverter()
    {
        var sub = !string.IsNullOrWhiteSpace(Subtitles.LastDownloadedSubtitlePath)
            ? Subtitles.LastDownloadedSubtitlePath
            : Subtitles.MergeSubtitlePath;
        if (string.IsNullOrWhiteSpace(sub) || !File.Exists(sub))
        {
            Status = "No downloaded subtitle found yet. Search or download one in Subtitles & Merge first.";
            return;
        }
        Subtitle = sub;
        Status = $"Attached subtitle: {Path.GetFileName(sub)}";
    }

    [RelayCommand]
    private void OpenSubtitlesWorkspaceFromConverter()
    {
        var target = SelectedFile?.FilePath ?? Files.FirstOrDefault()?.FilePath;
        if (!string.IsNullOrWhiteSpace(target) && File.Exists(target))
            Subtitles.AddVideos([target]);
        SelectedTabIndex = 3;
    }

    // Cross-tab actions from Downloader (Stage 9)
    [RelayCommand]
    private async Task OpenDownloadedInPlayer()
    {
        if (!HasCompletedDownload) return;
        Player.PlayerInput = LastCompletedDownloadPath;
        SelectedTabIndex = 2;
        await Player.Play();
    }

    [RelayCommand]
    private void OpenDownloadedInSubtitles()
    {
        if (!HasCompletedDownload) return;
        Subtitles.AddVideos([LastCompletedDownloadPath]);
        SelectedTabIndex = 3;
    }

    [RelayCommand]
    private void FixCompatibility()
    {
        if (Format == "mp3") return;
        Format = "mp4";
        RebuildVerifiedEncoderDropdown(notifyIfFallback: false);
        Status = "Switched output format to MP4 for verified encoder compatibility.";
    }

    [RelayCommand]
    private void OpenConversionFolder()
    {
        try
        {
            var folder = ResolveOutputFolder();
            if (folder == null)
            {
                Status = "Choose an output folder or add a source file first.";
                return;
            }
            Directory.CreateDirectory(folder);
            Tools.OpenFolder(folder);
        }
        catch (Exception e) { Error(e.Message); }
    }

    [RelayCommand]
    private void OpenDownloadFolder()
    {
        try
        {
            var folder = Path.GetFullPath(DownloadFolder);
            Directory.CreateDirectory(folder);
            Tools.OpenFolder(folder);
        }
        catch (Exception e) { Error(e.Message); }
    }

    private string? ResolveOutputFolder()
    {
        if (!string.IsNullOrWhiteSpace(OutputFolder)) return Path.GetFullPath(OutputFolder);
        if (Files.Count == 0) return null;
        var parent = Path.GetDirectoryName(Files[0].FilePath) ?? Environment.CurrentDirectory;
        return Path.Combine(parent, "converted");
    }

    [RelayCommand]
    public async Task RefreshTools()
    {
        // 1. Resolve & validate paired FFmpeg + FFprobe first so all downstream probes use the pinned pair
        await FfmpegCompatibility.InitializeAsync();
        await Task.WhenAll(
            Hardware.ScanAsync(forceRefresh: false),
            Plugins.RefreshDependencies(),
            Subtitles.RefreshProviderStatusesAsync());
    }

    private ConversionOptions Options(string? vaapiDev = null)
    {
        var enc = Encoder ?? Encoders.FirstOrDefault() ?? EncodingPlan.Encoders[1];
        string? hwDeviceId = null;
        if (enc.Family == "vaapi")
        {
            vaapiDev ??= SelectedGpuDevice?.DeviceId
                ?? verifiedCapabilities.FirstOrDefault(c => c.EncoderId == enc.Id && c.IsUsable)?.DeviceIdentifier;
        }
        else if (enc.Family != "cpu" && SelectedGpuDevice != null && SelectedGpuDevice.DeviceId != "auto")
        {
            hwDeviceId = SelectedGpuDevice.DeviceId;
        }

        return new ConversionOptions(
            Format,
            enc,
            Mode,
            Resolution ?? EncodingPlan.Resolutions[0],
            string.IsNullOrWhiteSpace(Subtitle) ? null : Path.GetFullPath(Subtitle.Trim()),
            PreserveAspect,
            SelectedBitDepth >= 10,
            vaapiDev,
            null,
            enc.Id == "libvvenc" ? 10 : SelectedBitDepth,
            hwDeviceId,
            SelectedProfileMode,
            VaapiUseCqp: SelectedGpuDevice?.SupportsCqp ?? true);
    }

    [RelayCommand]
    private async Task Convert()
    {
        if (IsConverting) return;
        IDisposable? mediaLease = null;
        try { mediaLease = operationLock.AcquireMediaJobLease("Video conversion"); }
        catch (Exception ex) { Error(ex.Message); return; }

        IsConverting = true;
        ConversionProgress = 0;
        PauseLabel = "Pause";
        using var cts = new CancellationTokenSource();
        conversionCts = cts;
        var token = cts.Token;
        int done = 0, failed = 0;
        var items = Files.ToArray();

        try
        {
            if (items.Length == 0) throw new InvalidOperationException("Add at least one source file.");
            if (!string.IsNullOrWhiteSpace(CustomName) && items.Length > 1)
                throw new InvalidOperationException("Custom filename applies to one file only.");

            // Pin the validated paired FFmpeg + FFprobe installation for the entire batch job
            var pinned = await ffmpegInstallService.ResolveActiveAsync(forceRefresh: false, token);
            if (pinned == null || !pinned.IsValidPair)
                throw new InvalidOperationException(pinned?.ValidationError ?? "No valid paired FFmpeg and FFprobe installation found. Check Tools & Plugins.");
            var exe = pinned.FfmpegPath;
            if (Format != "mp3" && Encoder == null)
                throw new InvalidOperationException("No verified encoder is selected. Run hardware detection in Tools & Plugins.");

            var o = Options();
            if (!EncodingPlan.Compatible(o.Format, o.Encoder))
                throw new InvalidOperationException(EncodingPlan.CompatibilityHint(o.Format, o.Encoder) ?? "Choose a compatible format and encoder.");

            if (o.Format != "mp3" && o.Subtitle != null && (!File.Exists(o.Subtitle) || !o.Subtitle.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Choose a valid .srt subtitle file.");

            string? custom = string.IsNullOrWhiteSpace(CustomName) ? null : CustomName.Trim();
            var folder = ResolveOutputFolder() ?? throw new InvalidOperationException("Cannot determine output folder.");
            Directory.CreateDirectory(folder);

            foreach (var item in items)
            {
                item.Status = "Queued";
                item.Detail = "";
            }

            // Stage 5: Preflight tests exact selected profile (LegacyOriginal preferred) and returns the exact verified options used for conversion!
            ConversionStatus = "Verifying selected encoder & profile settings…";
            var verifiedPlan = await Tools.ProbeAndResolveOptionsAsync(o, token, pinned);
            o = verifiedPlan.ResolvedOptions;
            if (!string.IsNullOrWhiteSpace(verifiedPlan.FallbackNote))
            {
                AddLog(verifiedPlan.FallbackNote);
                Status = verifiedPlan.FallbackNote;
            }

            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                var input = item.FilePath;
                var index = done + failed;
                string? temp = null;
                string? work = null;
                try
                {
                    if (!File.Exists(input)) throw new FileNotFoundException("Input file missing", input);
                    item.Status = "Converting…";
                    var dest = EncodingPlan.SafeOutput(input, folder, o.Format, custom);
                    temp = Path.Combine(folder, $".isuru-vc-{Guid.NewGuid():N}.{o.Format}");
                    work = Path.Combine(Path.GetTempPath(), "isuru-vc-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(work);

                    var burn = o.Format != "mp3" && o.Subtitle != null;
                    if (burn) EncodingPlan.PrepareSubtitleFile(o.Subtitle!, Path.Combine(work, "subtitle.srt"));

                    var duration = await Tools.Duration(input, token, pinned);
                    ConversionStatus = $"{index + 1}/{items.Length} • {item.FileName}";
                    AddLog($"Converting {ConversionStatus}");

                    converter = new RunningJob();
                    await converter.Run(exe, EncodingPlan.Build(input, temp, o, burn), work, (line, err) =>
                    {
                        if (err)
                        {
                            Dispatcher.UIThread.Post(() => AddLog(line));
                            return;
                        }
                        if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && duration > 0 &&
                            long.TryParse(line[12..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                        {
                            var p = Math.Clamp(us / 1_000_000d / duration, 0, 0.999);
                            Dispatcher.UIThread.Post(() => ConversionProgress = Math.Max(ConversionProgress, 100 * (index + p) / items.Length));
                        }
                    }, token);

                    token.ThrowIfCancellationRequested();
                    if (!File.Exists(temp) || new FileInfo(temp).Length == 0)
                        throw new IOException("Encoder produced an empty or missing output file.");

                    if (File.Exists(dest))
                        dest = EncodingPlan.SafeOutput(input, folder, o.Format, custom);

                    File.Move(temp, dest, false);
                    temp = null;
                    done++;
                    item.Status = "Done";
                    item.Detail = Path.GetFileName(dest);
                    AddLog("Saved " + dest);
                }
                catch (OperationCanceledException)
                {
                    item.Status = "Stopped";
                    throw;
                }
                catch (Exception e)
                {
                    failed++;
                    item.Status = "Failed";
                    item.Detail = e.Message;
                    AddLog($"Failed: {item.FileName} • {e.Message}");
                }
                finally
                {
                    converter = null;
                    PauseLabel = "Pause";
                    if (temp != null) try { File.Delete(temp); } catch (Exception ex) { AddLog("Temporary cleanup: " + ex.Message); }
                    if (work != null) try { Directory.Delete(work, true); } catch (Exception ex) { AddLog("Temporary cleanup: " + ex.Message); }
                }

                ConversionProgress = 100d * (done + failed) / items.Length;
            }

            ConversionStatus = failed == 0
                ? $"Finished: {done} file(s) converted successfully."
                : $"Finished: {done} successful, {failed} failed. Check activity log.";
            Status = ConversionStatus;
            if (DesktopNotifications) Tools.TryNotify("Conversion complete", ConversionStatus);
        }
        catch (OperationCanceledException)
        {
            ConversionStatus = $"Stopped. {done} completed output(s) kept.";
            Status = ConversionStatus;
        }
        catch (Exception e)
        {
            ConversionStatus = e.Message;
            Error(e.Message);
        }
        finally
        {
            mediaLease?.Dispose();
            conversionCts = null;
            IsConverting = false;
            PauseLabel = "Pause";
            if (pendingReportWhileConverting != null)
            {
                var rep = pendingReportWhileConverting;
                pendingReportWhileConverting = null;
                ApplyHardwareReport(rep);
            }
        }
    }

    [RelayCommand]
    private void Pause()
    {
        try
        {
            if (converter == null)
            {
                Status = "Encoding has not started yet.";
                return;
            }
            converter.TogglePause();
            PauseLabel = converter.Paused ? "Resume" : "Pause";
            Status = converter.Paused ? "Conversion paused." : "Conversion resumed.";
            ConversionStatus = Status;
        }
        catch (Exception e) { Error(e.Message); }
    }

    [RelayCommand]
    private void StopConversion() => conversionCts?.Cancel();

    [RelayCommand]
    private async Task Download()
    {
        if (!DownloadIdle) return;
        IDisposable? mediaLease = null;
        try { mediaLease = operationLock.AcquireMediaJobLease("Media download"); }
        catch (Exception ex) { Error(ex.Message); return; }

        IsDownloading = true;
        pauseRequested = false;
        using var cts = new CancellationTokenSource();
        downloadCts = cts;
        var beforeSnapshot = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            string exe;
            string[] args;
            var targetDir = Path.GetFullPath(DownloadFolder);
            Directory.CreateDirectory(targetDir);
            foreach (var f in Directory.EnumerateFiles(targetDir)) beforeSnapshot.Add(f);

            if (DownloadPaused && pausedExe != null && pausedArgs != null)
            {
                exe = pausedExe;
                args = pausedArgs;
            }
            else
            {
                var pinned = await ffmpegInstallService.ResolveActiveAsync(forceRefresh: false, cts.Token);
                exe = Tools.Require("yt-dlp");
                args = Tools.DownloadArgs(
                    Url.Trim(), targetDir, Cookies.Trim(), Playlist, !VideoDownload, Quality,
                    (int)(Fragments ?? 16), DownloadSubtitles, DownloadSubtitleLanguages, pinned);
                DownloadProgress = 0;
            }

            pausedExe = exe;
            pausedArgs = args;
            DownloadPaused = false;
            DownloadStatus = "Starting download…";
            AddLog("Download started");

            await new RunningJob().Run(exe, args, null, (line, err) => Dispatcher.UIThread.Post(() =>
            {
                if (line.StartsWith("VC_PROGRESS:", StringComparison.Ordinal))
                {
                    var parts = line[12..].Split('|');
                    var pctMatch = Regex.Match(parts[0], @"(\d+(?:\.\d+)?)%");
                    if (pctMatch.Success && double.TryParse(pctMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                        DownloadProgress = Math.Clamp(v, 0, 100);

                    var speed = parts.Length > 1 ? parts[1].Trim() : "";
                    var eta = parts.Length > 2 ? parts[2].Trim() : "";
                    var pIdx = parts.Length > 3 ? parts[3].Trim() : "";
                    var pTotal = parts.Length > 4 ? parts[4].Trim() : "";
                    var itemInfo = !string.IsNullOrEmpty(pIdx) && pIdx != "NA" && !string.IsNullOrEmpty(pTotal) && pTotal != "NA"
                        ? $"Item {pIdx}/{pTotal} • "
                        : "";
                    var metrics = new[] { speed, eta is "" or "NA" or "Unknown" ? "" : "ETA " + eta }
                        .Where(x => !string.IsNullOrWhiteSpace(x) && x != "NA" && x != "Unknown");
                    var detail = string.Join(" • ", metrics);
                    DownloadStatus = string.IsNullOrEmpty(detail)
                        ? $"{itemInfo}Downloading ({DownloadProgress:0.0}%)…"
                        : $"{itemInfo}Downloading ({DownloadProgress:0.0}%) • {detail}";
                }
                else
                {
                    if (line.Contains("[Merger]", StringComparison.OrdinalIgnoreCase) || line.Contains("[ExtractAudio]", StringComparison.OrdinalIgnoreCase))
                        DownloadStatus = "Post-processing / merging with FFmpeg…";
                    AddLog(line);
                }
            }), cts.Token);

            // Detect newly created media file so user can immediately open in Player or Subtitles & Merge
            var newest = Directory.EnumerateFiles(targetDir)
                .Where(f => !beforeSnapshot.Contains(f) && !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(newest)) LastCompletedDownloadPath = newest;

            DownloadProgress = 100;
            DownloadStatus = $"Download completed in {targetDir}.";
            pausedArgs = null;
            pausedExe = null;
            if (DesktopNotifications) Tools.TryNotify("Download complete", DownloadStatus);
        }
        catch (OperationCanceledException)
        {
            DownloadPaused = pauseRequested;
            DownloadStatus = DownloadPaused
                ? "Paused. Resume will reuse partial files where supported."
                : "Stopped. Partial download files are retained.";
            if (!DownloadPaused)
            {
                pausedArgs = null;
                pausedExe = null;
            }
        }
        catch (Exception e)
        {
            DownloadStatus = e.Message;
            Error(e.Message);
            DownloadPaused = false;
            pausedArgs = null;
            pausedExe = null;
        }
        finally
        {
            mediaLease?.Dispose();
            downloadCts = null;
            IsDownloading = false;
            Status = DownloadStatus;
        }
    }

    [RelayCommand]
    private void PauseDownload()
    {
        if (IsDownloading)
        {
            pauseRequested = true;
            downloadCts?.Cancel();
        }
    }

    [RelayCommand]
    private void StopDownload()
    {
        pauseRequested = false;
        downloadCts?.Cancel();
        DownloadPaused = false;
        pausedArgs = null;
        pausedExe = null;
        if (!IsDownloading)
        {
            DownloadStatus = "Stopped. Partial files retained.";
            Status = DownloadStatus;
        }
    }

    [RelayCommand]
    private async Task PlayUrl()
    {
        var u = Url.Trim();
        if (string.IsNullOrWhiteSpace(u))
        {
            Error("Enter a URL first to play online.");
            return;
        }
        Player.PlayerInput = u;
        SelectedTabIndex = 2;
        await Player.Play();
    }

    [RelayCommand]
    private async Task Update()
    {
        // Stage 3: Installs yt-dlp even when completely missing — NEVER calls Tools.Require("yt-dlp") first!
        if (!DownloadEditable) return;
        IsUpdating = true;
        try
        {
            await Plugins.InstallOrUpdateYtDlp();
        }
        finally
        {
            IsUpdating = false;
        }
    }

    public void StopPlayer() => Player.StopPlayer();
    public void Dispose()
    {
        try { conversionCts?.Cancel(); conversionCts?.Dispose(); } catch { }
        try { downloadCts?.Cancel(); downloadCts?.Dispose(); } catch { }
        Subtitles.Dispose();
        Hardware.Dispose();
        FfmpegCompatibility.Dispose();
        Plugins.Dispose();
        Player.Dispose();
    }
}
