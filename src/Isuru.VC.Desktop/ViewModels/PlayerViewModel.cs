using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Isuru.VC.Core;
using Isuru.VC.Core.Player;

namespace Isuru.VC.Desktop.ViewModels;

public partial class PlayerViewModel : ObservableObject, IDisposable
{
    private readonly MpvController controller;
    private readonly MpvConfigurationService configService;
    private readonly Func<string> getCookies;
    private readonly Action<string> log;
    private readonly Action<string> setStatus;
    private readonly Action saveSettings;

    public ObservableCollection<MpvSubtitleTrack> SubtitleTracks { get; } = [];
    public string[] StreamingQualities => ["Best available", "1080p", "720p", "480p"];
    public double[] SpeedPresets => [0.5, 0.75, 1.0, 1.25, 1.5, 2.0];

    [ObservableProperty] private string playerInput = "";
    [ObservableProperty] private bool fullscreen = true;
    [ObservableProperty] private bool hardwareDecoding = true;
    [ObservableProperty] private bool resumePosition = true;
    [ObservableProperty] private string preferredSubtitleLanguages = "en,eng,si,sin";
    [ObservableProperty] private string preferredAudioLanguages = "en,eng,ja,jpn";
    [ObservableProperty] private int subtitleFontSize = 44;
    [ObservableProperty] private int subtitlePosition = 96;
    [ObservableProperty] private double playbackSpeed = 1.0;
    [ObservableProperty] private string screenshotDirectory = "";
    [ObservableProperty] private string streamingQuality = "Best available";
    [ObservableProperty] private bool autoLoadExternalSubtitles = true;
    [ObservableProperty] private bool useManagedConfig = true;
    [ObservableProperty] private bool enableUosc = true;
    [ObservableProperty] private bool enableThumbfast;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanControlLive))]
    private bool isPlayerRunning;

    [ObservableProperty] private string playerStatus = "Ready to play.";
    [ObservableProperty] private string liveInfoText = "No active mpv session.";
    [ObservableProperty] private double subtitleDelaySeconds;
    [ObservableProperty] private MpvSubtitleTrack? selectedSubtitleTrack;

    public bool CanControlLive => IsPlayerRunning;
    public MpvController Controller => controller;
    public MpvConfigurationService ConfigService => configService;
    public string UiEngineSummary => configService.IsUoscInstalledAndActive() && EnableUosc && UseManagedConfig
        ? "Modern UI: uosc active (Alt+S searches online subtitles inside mpv)"
        : "UI: standard mpv built-in OSC (install/enable uosc in Tools & Plugins for modern UI)";

    public event Action<string>? RequestSearchSubtitlesForVideo;
    public event Action? RequestOpenSubtitlesWorkspace;
    public event Action? RequestOpenPluginsTab;

    public PlayerViewModel(
        MpvController controller,
        MpvConfigurationService configService,
        Func<string> getCookies,
        Action<string> log,
        Action<string> setStatus,
        Action saveSettings)
    {
        this.controller = controller;
        this.configService = configService;
        this.getCookies = getCookies;
        this.log = log;
        this.setStatus = setStatus;
        this.saveSettings = saveSettings;

        controller.Exited += code => Dispatcher.UIThread.Post(() =>
        {
            IsPlayerRunning = false;
            SubtitleTracks.Clear();
            PlayerStatus = $"mpv closed (exit {code}).";
            LiveInfoText = "No active mpv session.";
        });
    }

    public void ApplySettings(AppSettings s)
    {
        Fullscreen = s.Fullscreen;
        HardwareDecoding = s.PlayerHardwareDecoding;
        ResumePosition = s.PlayerResumePosition;
        PreferredSubtitleLanguages = s.PlayerSubtitleLanguages;
        PreferredAudioLanguages = s.PlayerAudioLanguages;
        SubtitleFontSize = s.PlayerSubtitleFontSize;
        SubtitlePosition = s.PlayerSubtitlePosition;
        PlaybackSpeed = s.PlayerSpeed;
        ScreenshotDirectory = s.PlayerScreenshotFolder;
        StreamingQuality = StreamingQualities.Contains(s.PlayerStreamingQuality) ? s.PlayerStreamingQuality : "Best available";
        AutoLoadExternalSubtitles = s.PlayerAutoLoadSubtitles;
        UseManagedConfig = s.UseManagedMpvConfig;
        EnableUosc = s.EnableUoscUi;
        EnableThumbfast = s.EnableThumbfast;
        OnPropertyChanged(nameof(UiEngineSummary));
    }

    public void CopyToSettings(AppSettings s)
    {
        s.Fullscreen = Fullscreen;
        s.PlayerHardwareDecoding = HardwareDecoding;
        s.PlayerResumePosition = ResumePosition;
        s.PlayerSubtitleLanguages = PreferredSubtitleLanguages;
        s.PlayerAudioLanguages = PreferredAudioLanguages;
        s.PlayerSubtitleFontSize = SubtitleFontSize;
        s.PlayerSubtitlePosition = SubtitlePosition;
        s.PlayerSpeed = PlaybackSpeed;
        s.PlayerScreenshotFolder = ScreenshotDirectory;
        s.PlayerStreamingQuality = StreamingQuality;
        s.PlayerAutoLoadSubtitles = AutoLoadExternalSubtitles;
        s.UseManagedMpvConfig = UseManagedConfig;
        s.EnableUoscUi = EnableUosc;
        s.EnableThumbfast = EnableThumbfast;
    }

    public MpvPlaybackSettings BuildPlaybackSettings() => new(
        Fullscreen, HardwareDecoding, ResumePosition,
        PreferredSubtitleLanguages, PreferredAudioLanguages,
        SubtitleFontSize, SubtitlePosition, PlaybackSpeed,
        ScreenshotDirectory, StreamingQuality, AutoLoadExternalSubtitles,
        UseManagedConfig, EnableUosc, EnableThumbfast);

    public void RefreshUiSummary() => OnPropertyChanged(nameof(UiEngineSummary));

    partial void OnFullscreenChanged(bool value) => saveSettings();
    partial void OnHardwareDecodingChanged(bool value) => saveSettings();
    partial void OnResumePositionChanged(bool value) => saveSettings();
    partial void OnPreferredSubtitleLanguagesChanged(string value) => saveSettings();
    partial void OnPreferredAudioLanguagesChanged(string value) => saveSettings();
    partial void OnSubtitleFontSizeChanged(int value) => saveSettings();
    partial void OnSubtitlePositionChanged(int value) => saveSettings();
    partial void OnPlaybackSpeedChanged(double value) => saveSettings();
    partial void OnScreenshotDirectoryChanged(string value) => saveSettings();
    partial void OnStreamingQualityChanged(string value) => saveSettings();
    partial void OnAutoLoadExternalSubtitlesChanged(bool value) => saveSettings();
    partial void OnUseManagedConfigChanged(bool value) { OnPropertyChanged(nameof(UiEngineSummary)); saveSettings(); }
    partial void OnEnableUoscChanged(bool value) { OnPropertyChanged(nameof(UiEngineSummary)); saveSettings(); }
    partial void OnEnableThumbfastChanged(bool value) => saveSettings();

    [RelayCommand]
    public async Task Play()
    {
        try
        {
            var input = PlayerInput.Trim();
            if (string.IsNullOrWhiteSpace(input))
                throw new ArgumentException("Select a local media file or paste a valid HTTP/HTTPS URL.");

            PlayerStatus = "Launching mpv…";
            await controller.LaunchAsync(input, configService, BuildPlaybackSettings(), getCookies(), Tools.Find("yt-dlp"));
            IsPlayerRunning = controller.IsRunning;
            PlayerStatus = "mpv launched with live JSON IPC.";
            setStatus(PlayerStatus);
            log(PlayerStatus);
            await RefreshLiveStatus();
        }
        catch (Exception ex)
        {
            IsPlayerRunning = false;
            PlayerStatus = ex.Message;
            setStatus(ex.Message);
            log("Player error: " + ex.Message);
        }
    }

    [RelayCommand]
    public void StopPlayer()
    {
        controller.Stop();
        IsPlayerRunning = false;
        SubtitleTracks.Clear();
        PlayerStatus = "Player closed.";
        LiveInfoText = "No active mpv session.";
    }

    [RelayCommand]
    public async Task RefreshLiveStatus()
    {
        if (!controller.IsRunning)
        {
            IsPlayerRunning = false;
            LiveInfoText = "No active mpv session.";
            return;
        }
        try
        {
            var st = await controller.GetStatusAsync();
            IsPlayerRunning = st.IsRunning;
            SubtitleDelaySeconds = Math.Round(st.SubtitleDelaySeconds, 2);
            SubtitleTracks.Clear();
            foreach (var tr in st.SubtitleTracks) SubtitleTracks.Add(tr);
            SelectedSubtitleTrack = SubtitleTracks.FirstOrDefault(t => t.Selected);

            var posStr = TimeSpan.FromSeconds(Math.Max(0, st.PositionSeconds)).ToString(@"hh\:mm\:ss");
            var durStr = TimeSpan.FromSeconds(Math.Max(0, st.DurationSeconds)).ToString(@"hh\:mm\:ss");
            var name = string.IsNullOrWhiteSpace(st.MediaPath) ? "(unknown)" : (Tools.IsWebUrl(st.MediaPath) ? "[URL stream]" : Path.GetFileName(st.MediaPath));
            LiveInfoText = $"{(st.IsPaused ? "Paused" : "Playing")} • {name} • {posStr} / {durStr} • {st.Speed:0.##}x • Sub delay: {st.SubtitleDelaySeconds:+0.00;-0.00;0.00}s";
        }
        catch (Exception ex)
        {
            LiveInfoText = "IPC status unavailable: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task TogglePause()
    {
        if (!controller.IsRunning) return;
        await controller.TogglePauseAsync();
        await RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task SeekBackward()
    {
        if (!controller.IsRunning) return;
        await controller.SeekAsync(-10);
        await RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task SeekForward()
    {
        if (!controller.IsRunning) return;
        await controller.SeekAsync(10);
        await RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task DelaySubEarlier()
    {
        if (!controller.IsRunning) return;
        await controller.AdjustSubtitleDelayAsync(-0.1);
        await RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task DelaySubLater()
    {
        if (!controller.IsRunning) return;
        await controller.AdjustSubtitleDelayAsync(0.1);
        await RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task ResetSubDelay()
    {
        if (!controller.IsRunning) return;
        await controller.SetSubtitleDelayAsync(0);
        await RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task ApplySpeed()
    {
        if (!controller.IsRunning) return;
        await controller.SetSpeedAsync(PlaybackSpeed);
        await RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task ApplySelectedSubtitleTrack()
    {
        if (!controller.IsRunning || SelectedSubtitleTrack == null) return;
        await controller.SelectSubtitleTrackAsync(SelectedSubtitleTrack.Id);
        PlayerStatus = $"Switched subtitle track to #{SelectedSubtitleTrack.Id} ({SelectedSubtitleTrack.Language}).";
        await RefreshLiveStatus();
    }

    public async Task LoadExternalSubtitleAsync(string subtitlePath)
    {
        if (!controller.IsRunning)
        {
            PlayerStatus = "Start mpv first to apply a subtitle live.";
            return;
        }
        var ok = await controller.AddExternalSubtitleAsync(subtitlePath);
        PlayerStatus = ok
            ? $"Loaded '{Path.GetFileName(subtitlePath)}' into active mpv without restarting."
            : "Could not load subtitle via mpv IPC.";
        setStatus(PlayerStatus);
        log(PlayerStatus);
        await RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task SearchOnlineSubtitles()
    {
        var active = controller.IsRunning ? await controller.GetCurrentMediaPathAsync() : PlayerInput.Trim();
        if (!string.IsNullOrWhiteSpace(active))
            RequestSearchSubtitlesForVideo?.Invoke(active);
        else
            RequestOpenSubtitlesWorkspace?.Invoke();
    }

    [RelayCommand]
    private void OpenSubtitlesWorkspace() => RequestOpenSubtitlesWorkspace?.Invoke();

    [RelayCommand]
    private void OpenPluginSettings() => RequestOpenPluginsTab?.Invoke();

    public void Dispose() => controller.Dispose();
}
