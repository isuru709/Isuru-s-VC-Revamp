using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Isuru.VC.Core;
using Isuru.VC.Core.Player;
using Isuru.VC.Core.Subtitles;

namespace Isuru.VC.Desktop.ViewModels;

public partial class BatchSubtitleItem : ObservableObject
{
    public string VideoPath { get; }
    public string VideoFileName => Path.GetFileName(VideoPath);

    [ObservableProperty] private string matchedSubtitle = "(none)";
    [ObservableProperty] private string? matchedSubtitlePath;
    [ObservableProperty] private string language = "en";
    [ObservableProperty] private string confidence = "—";
    [ObservableProperty] private bool approved;
    [ObservableProperty] private SubtitleMuxMode mergeMode = SubtitleMuxMode.InstantMkvSoft;
    [ObservableProperty] private string outputFileName = "";
    [ObservableProperty] private double progress;
    [ObservableProperty] private string status = "Pending";

    public BatchSubtitleItem(string videoPath) => VideoPath = videoPath;
}

public partial class SubtitleWorkspaceViewModel : ObservableObject, IDisposable
{
    private readonly SecretStore secrets;
    private readonly OpenSubtitlesProvider openSubtitles;
    private readonly SubDlProvider subDl;
    private readonly LocalSubtitleProvider localProvider;
    private readonly SubtitleSearchService searchService;
    private readonly SubtitleDownloadService downloadService = new();
    private readonly SubtitleMuxService muxService = new();
    private readonly Func<PlayerViewModel> getPlayer;
    private readonly Func<string?> getLastCompletedDownload;
    private readonly Func<ConversionOptions> getConversionOptions;
    private readonly Action<string> log;
    private readonly Action<string> setStatus;
    private readonly Action saveSettings;
    private CancellationTokenSource? workCts;
    private long inspectionGeneration;
    private Task inspectionTask = Task.CompletedTask;

    public ObservableCollection<BatchSubtitleItem> MediaQueue { get; } = [];
    public ObservableCollection<SubtitleCandidate> SearchResults { get; } = [];
    public ObservableCollection<MediaStreamInfo> ExistingSubtitles { get; } = [];
    public ObservableCollection<ProviderStatus> ProviderStatuses { get; } = [];

    public SubtitleLanguage[] AvailableLanguages => SubtitleLanguage.All;
    public SubtitleMuxMode[] MuxModes => [SubtitleMuxMode.InstantMkvSoft, SubtitleMuxMode.InstantMp4Soft, SubtitleMuxMode.PermanentBurnIn];
    public string[] FpsSyncPresets => ["23.976 → 25.000", "25.000 → 23.976", "23.976 → 24.000", "24.000 → 23.976", "29.970 → 23.976", "23.976 → 29.970"];

    [ObservableProperty] private BatchSubtitleItem? selectedMediaItem;
    [ObservableProperty] private string mediaSummary = "Select a local video or enter a movie/series title below to search.";
    [ObservableProperty] private MediaInspectionResult? currentInspection;

    // Search form fields
    [ObservableProperty] private string searchTitle = "";
    [ObservableProperty] private string searchImdbId = "";
    [ObservableProperty] private string searchTmdbId = "";
    [ObservableProperty] private string searchYear = "";
    [ObservableProperty] private string searchSeason = "";
    [ObservableProperty] private string searchEpisode = "";
    [ObservableProperty] private string searchReleaseName = "";
    [ObservableProperty] private string movieHash = "";
    [ObservableProperty] private SubtitleLanguage primaryLanguage = SubtitleLanguage.All[0]; // English default
    [ObservableProperty] private SubtitleLanguage? secondaryLanguage = SubtitleLanguage.All[1]; // Sinhala
    [ObservableProperty] private bool hearingImpairedOnly;
    [ObservableProperty] private bool forcedOnly;
    [ObservableProperty] private bool exactMatchOnly;

    // Provider toggles & credentials (keys stored ONLY in SecretStore, never in settings.json)
    [ObservableProperty] private bool enableOpenSubtitles = true;
    [ObservableProperty] private bool enableSubDl = true;
    [ObservableProperty] private bool enableLocalProvider = true;
    [ObservableProperty] private string openSubtitlesApiKey = "";
    [ObservableProperty] private string openSubtitlesUsername = "";
    [ObservableProperty] private string openSubtitlesPassword = "";
    [ObservableProperty] private string subDlApiKey = "";

    // Results & preview
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedResult))]
    private SubtitleCandidate? selectedResult;
    [ObservableProperty] private string previewText = "Select a subtitle result and click Preview, or load a local subtitle file for sync/merge.";
    [ObservableProperty] private string resultFilterText = "";
    [ObservableProperty] private bool saveNextToVideo = true;
    [ObservableProperty] private string subtitleSaveFolder = "";
    [ObservableProperty] private string lastDownloadedSubtitlePath = "";

    // Merge settings
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBurnInMode), nameof(MuxModeExplanation))]
    private SubtitleMuxMode selectedMuxMode = SubtitleMuxMode.InstantMkvSoft;
    [ObservableProperty] private string mergeSubtitlePath = "";
    [ObservableProperty] private string mergeTrackTitle = "English";
    [ObservableProperty] private bool mergeMarkDefault = true;
    [ObservableProperty] private bool mergeMarkForced;
    [ObservableProperty] private string mergeOutputFolder = "";
    [ObservableProperty] private string burnInFontName = "Arial";
    [ObservableProperty] private int burnInFontSize = 20;
    [ObservableProperty] private string burnInPrimaryColor = "&H00FFFF00";
    [ObservableProperty] private int burnInOutline = 1;
    [ObservableProperty] private bool burnInOpaqueBox;

    // Sync settings
    [ObservableProperty] private string syncSubtitlePath = "";
    [ObservableProperty] private double syncOffsetMs;
    [ObservableProperty] private string selectedFpsPreset = "23.976 → 25.000";
    [ObservableProperty] private string twoPointOrig1 = "00:01:00";
    [ObservableProperty] private string twoPointTarget1 = "00:01:00";
    [ObservableProperty] private string twoPointOrig2 = "00:50:00";
    [ObservableProperty] private string twoPointTarget2 = "00:50:02";
    [ObservableProperty] private string syncPreviewText = "";
    public bool IsAutoSyncAvailable => SubtitleSyncService.IsAutoSyncAvailable();

    // Busy / progress
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool isBusy;
    [ObservableProperty] private double workProgress;
    [ObservableProperty] private string workspaceStatus = "Ready. Local subtitles, instant MKV/MP4 merge, and sync work offline without API keys.";

    public bool IsIdle => !IsBusy;
    public bool HasSelectedResult => SelectedResult != null;
    public bool IsBurnInMode => SelectedMuxMode == SubtitleMuxMode.PermanentBurnIn;
    public string MuxModeExplanation => SelectedMuxMode switch
    {
        SubtitleMuxMode.InstantMkvSoft => "Instant MKV merge: stream-copies original video, audio, chapters, metadata & attachments without re-encoding.",
        SubtitleMuxMode.InstantMp4Soft => "Instant MP4 merge: stream-copies compatible video/audio and converts text subtitles to mov_text (no video re-encode).",
        _ => "Permanent burn-in: re-encodes video pixels using your selected Converter encoder & profile (not instant)."
    };

    public event Action<string, string>? RequestOpenInConverter;
    public event Action<string>? RequestOpenInPlayer;
    public event Action? RequestInstallFfsubsync;

    [RelayCommand]
    private void InstallMissingFfsubsync() => RequestInstallFfsubsync?.Invoke();

    public SubtitleWorkspaceViewModel(
        SecretStore secrets,
        Func<PlayerViewModel> getPlayer,
        Func<string?> getLastCompletedDownload,
        Func<ConversionOptions> getConversionOptions,
        Action<string> log,
        Action<string> setStatus,
        Action saveSettings)
    {
        this.secrets = secrets;
        this.getPlayer = getPlayer;
        this.getLastCompletedDownload = getLastCompletedDownload;
        this.getConversionOptions = getConversionOptions;
        this.log = log;
        this.setStatus = setStatus;
        this.saveSettings = saveSettings;

        openSubtitles = new OpenSubtitlesProvider(
            () => OpenSubtitlesApiKey?.Trim(),
            () => OpenSubtitlesUsername?.Trim(),
            () => OpenSubtitlesPassword
        );

        subDl = new SubDlProvider(
            () => SubDlApiKey?.Trim()
        );
        localProvider = new LocalSubtitleProvider();
        searchService = new SubtitleSearchService([localProvider, openSubtitles, subDl]);

        OpenSubtitlesApiKey = secrets.Get("opensubtitles_api_key") ?? "";
        OpenSubtitlesUsername = secrets.Get("opensubtitles_user") ?? "";
        OpenSubtitlesPassword = secrets.Get("opensubtitles_pass") ?? "";
        SubDlApiKey = secrets.Get("subdl_api_key") ?? "";
    }

    public void ApplySettings(AppSettings s)
    {
        EnableOpenSubtitles = s.EnableOpenSubtitles;
        EnableSubDl = s.EnableSubDl;
        EnableLocalProvider = s.EnableLocalSubtitles;
        SaveNextToVideo = s.SaveSubtitlesNextToVideo;
        SubtitleSaveFolder = s.SubtitleSaveFolder;

        if (s.PreferredSubtitleLanguages.Count > 0)
            PrimaryLanguage = SubtitleLanguage.FindByCode(s.PreferredSubtitleLanguages[0]);
        SecondaryLanguage = s.PreferredSubtitleLanguages.Count > 1
            ? SubtitleLanguage.FindByCode(s.PreferredSubtitleLanguages[1])
            : null;

        SyncProviderFlags();
    }

    public void CopyToSettings(AppSettings s)
    {
        s.EnableOpenSubtitles = EnableOpenSubtitles;
        s.EnableSubDl = EnableSubDl;
        s.EnableLocalSubtitles = EnableLocalProvider;
        s.SaveSubtitlesNextToVideo = SaveNextToVideo;
        s.SubtitleSaveFolder = SubtitleSaveFolder;
        var langs = new List<string> { PrimaryLanguage.Code2 };
        if (SecondaryLanguage != null && SecondaryLanguage.Code2 != PrimaryLanguage.Code2)
            langs.Add(SecondaryLanguage.Code2);
        s.PreferredSubtitleLanguages = langs;
    }

    private void SyncProviderFlags()
    {
        openSubtitles.IsEnabled = EnableOpenSubtitles;
        subDl.IsEnabled = EnableSubDl;
        localProvider.IsEnabled = EnableLocalProvider;
    }

    partial void OnEnableOpenSubtitlesChanged(bool value) { SyncProviderFlags(); saveSettings(); }
    partial void OnEnableSubDlChanged(bool value) { SyncProviderFlags(); saveSettings(); }
    partial void OnEnableLocalProviderChanged(bool value) { SyncProviderFlags(); saveSettings(); }
    partial void OnPrimaryLanguageChanged(SubtitleLanguage value)
    {
        MergeTrackTitle = value.Name.Split('(')[0].Trim();
        saveSettings();
    }
    partial void OnSecondaryLanguageChanged(SubtitleLanguage? value) => saveSettings();
    partial void OnSaveNextToVideoChanged(bool value) => saveSettings();
    partial void OnSubtitleSaveFolderChanged(string value) => saveSettings();

    partial void OnSelectedMediaItemChanged(BatchSubtitleItem? value)
    {
        // Fix Pack 03: results and metadata belong to a specific video, never the next queue item.
        inspectionGeneration++;
        CurrentInspection = null;
        ExistingSubtitles.Clear();
        SearchResults.Clear();
        SelectedResult = null;
        SearchTitle = SearchYear = SearchSeason = SearchEpisode = SearchReleaseName = MovieHash = "";
        SearchImdbId = SearchTmdbId = "";
        MergeSubtitlePath = SyncSubtitlePath = value?.MatchedSubtitlePath ?? "";
        MergeTrackTitle = SubtitleLanguage.FindByCode(value?.Language ?? PrimaryLanguage.Code2).Name;
        LastDownloadedSubtitlePath = "";
        inspectionTask = value != null ? InspectVideoAsync(value.VideoPath) : Task.CompletedTask;
    }

    public async Task RefreshProviderStatusesAsync()
    {
        SyncProviderFlags();
        var statuses = await searchService.GetStatusesAsync();
        ProviderStatuses.Clear();
        foreach (var st in statuses) ProviderStatuses.Add(st);
    }

    public void AddVideos(IEnumerable<string> paths)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        BatchSubtitleItem? last = null;
        foreach (var p in paths.Where(File.Exists).Select(Path.GetFullPath))
        {
            var existing = MediaQueue.FirstOrDefault(x => string.Equals(x.VideoPath, p, cmp));
            if (existing != null)
            {
                last = existing;
                continue;
            }
            var item = new BatchSubtitleItem(p) { MergeMode = SelectedMuxMode, Language = PrimaryLanguage.Code2 };
            MediaQueue.Add(item);
            last = item;
        }
        if (last != null) SelectedMediaItem = last;
    }

    public async Task InspectVideoAsync(string videoPath)
    {
        var generation = ++inspectionGeneration;
        try
        {
            WorkspaceStatus = $"Inspecting {Path.GetFileName(videoPath)} with FFprobe…";
            var info = await Task.Run(() => MediaMetadataService.InspectAsync(videoPath));
            if (generation != inspectionGeneration) return;
            CurrentInspection = info;
            SearchTitle = info.Parsed.Title;
            SearchYear = info.Parsed.Year?.ToString(CultureInfo.InvariantCulture) ?? "";
            SearchSeason = info.Parsed.Season?.ToString(CultureInfo.InvariantCulture) ?? "";
            SearchEpisode = info.Parsed.Episode?.ToString(CultureInfo.InvariantCulture) ?? "";
            SearchReleaseName = Path.GetFileNameWithoutExtension(info.FileName);
            MovieHash = info.MovieHash ?? "";

            ExistingSubtitles.Clear();
            foreach (var st in info.SubtitleStreams) ExistingSubtitles.Add(st);

            var res = info.Width.HasValue && info.Height.HasValue ? $"{info.Width}×{info.Height}" : (info.Parsed.Resolution ?? "unknown");
            var fps = info.FrameRate.HasValue ? $"{info.FrameRate:0.###} fps" : "unknown fps";
            var dur = TimeSpan.FromSeconds(Math.Max(0, info.DurationSeconds)).ToString(@"hh\:mm\:ss");
            MediaSummary = $"{info.FileName} • {res} • {fps} • {dur} • {info.AudioStreams.Count} audio / {info.SubtitleStreams.Count} embedded sub(s) • Hash: {(string.IsNullOrEmpty(info.MovieHash) ? "N/A" : info.MovieHash)}";
            if (!IsBusy) WorkspaceStatus = "Media inspected. Ready to search subtitles or merge.";
        }
        catch (Exception ex)
        {
            if (generation != inspectionGeneration) return;
            MediaSummary = "Inspection failed: " + ex.Message;
            WorkspaceStatus = MediaSummary;
            log(MediaSummary);
        }
    }

    [RelayCommand]
    private async Task UseCurrentlyPlayingVideo()
    {
        var p = getPlayer();
        var active = p.Controller.IsRunning ? await p.Controller.GetCurrentMediaPathAsync() : p.PlayerInput.Trim();
        if (string.IsNullOrWhiteSpace(active))
        {
            WorkspaceStatus = "No video is currently loaded in the Player tab.";
            return;
        }
        if (File.Exists(active))
        {
            AddVideos([active]);
            await SearchSubtitles();
        }
        else
        {
            SelectedMediaItem = null;
            SearchTitle = Path.GetFileNameWithoutExtension(active);
            await SearchViaMpv();
        }
    }

    [RelayCommand]
    private void ImportCompletedDownload()
    {
        var dl = getLastCompletedDownload();
        if (string.IsNullOrWhiteSpace(dl) || !File.Exists(dl))
        {
            WorkspaceStatus = "No completed download file is available to import yet.";
            return;
        }
        AddVideos([dl]);
        WorkspaceStatus = $"Imported downloaded media: {Path.GetFileName(dl)}";
    }

    [RelayCommand]
    private void RemoveSelectedMedia()
    {
        if (SelectedMediaItem == null) return;
        MediaQueue.Remove(SelectedMediaItem);
        SelectedMediaItem = MediaQueue.FirstOrDefault();
    }

    [RelayCommand]
    private void ClearMediaQueue()
    {
        MediaQueue.Clear();
        SelectedMediaItem = null;
        CurrentInspection = null;
        ExistingSubtitles.Clear();
        MediaSummary = "Queue cleared. Add a video or type a movie/series title to search.";
    }

    [RelayCommand]
    private async Task SaveCredentials()
    {
        secrets.Set("opensubtitles_api_key", OpenSubtitlesApiKey);
        secrets.Set("opensubtitles_user", OpenSubtitlesUsername);
        secrets.Set("opensubtitles_pass", OpenSubtitlesPassword);
        secrets.Set("subdl_api_key", SubDlApiKey);
        await RefreshProviderStatusesAsync();
        WorkspaceStatus = "Provider API credentials saved securely outside settings.json.";
        setStatus(WorkspaceStatus);
    }

    [RelayCommand]
    private async Task ValidateProviders()
    {
        await SaveCredentials();
        IsBusy = true;
        try
        {
            var msgs = new List<string>();
            foreach (var p in searchService.Providers.Where(x => x.IsEnabled))
            {
                var (_, msg) = await p.ValidateConfigurationAsync();
                msgs.Add($"{p.ProviderName}: {msg}");
            }
            WorkspaceStatus = string.Join(" | ", msgs);
            log("Provider validation: " + WorkspaceStatus);
            await RefreshProviderStatusesAsync();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task SearchSubtitles()
    {
        if (IsBusy)
            return;

        bool openSubtitlesReady =
            EnableOpenSubtitles &&
            !string.IsNullOrWhiteSpace(OpenSubtitlesApiKey);

        bool subDlReady =
            EnableSubDl &&
            !string.IsNullOrWhiteSpace(SubDlApiKey);

        bool localReady =
            EnableLocalProvider &&
            SelectedMediaItem != null &&
            File.Exists(SelectedMediaItem.VideoPath);

        if (!openSubtitlesReady && !subDlReady && !localReady &&
            SelectedMediaItem is { } localMedia && File.Exists(localMedia.VideoPath))
        {
            await SearchViaMpv();
            return;
        }

        if (!openSubtitlesReady &&
            !subDlReady &&
            !localReady)
        {
            WorkspaceStatus =
                "Direct provider search needs a key. For key-free search, select a video and click Search in mpv (no API key).";

            setStatus(WorkspaceStatus);
            log(WorkspaceStatus);
            return;
        }

        if (string.IsNullOrWhiteSpace(SearchTitle) &&
            string.IsNullOrWhiteSpace(SearchImdbId) &&
            string.IsNullOrWhiteSpace(SearchTmdbId) &&
            string.IsNullOrWhiteSpace(SearchReleaseName) &&
            string.IsNullOrWhiteSpace(MovieHash) &&
            SelectedMediaItem == null)
        {
            WorkspaceStatus =
                "Enter a movie or TV series title, " +
                "an IMDb ID, or select a video.";

            setStatus(WorkspaceStatus);
            return;
        }

        IsBusy = true;
        WorkProgress = 0;
        WorkspaceStatus = "Searching subtitle providers...";
        var searchMedia = SelectedMediaItem;
        bool openMpvAfterSearch = false;
        try { workCts?.Cancel(); workCts?.Dispose(); } catch { }
        workCts = new CancellationTokenSource();
        var token = workCts.Token;

        try
        {
            await inspectionTask.WaitAsync(token);
            if (!ReferenceEquals(searchMedia, SelectedMediaItem))
                throw new OperationCanceledException("Selected media changed.");
            SyncProviderFlags();
            openSubtitles.IsEnabled = openSubtitlesReady;
            subDl.IsEnabled = subDlReady;
            localProvider.IsEnabled = EnableLocalProvider;
            var langs = new List<string> { PrimaryLanguage.Code2 };
            if (SecondaryLanguage != null && SecondaryLanguage.Code2 != PrimaryLanguage.Code2)
                langs.Add(SecondaryLanguage.Code2);

            int? yr = int.TryParse(SearchYear.Trim(), out var y) ? y : null;
            int? se = int.TryParse(SearchSeason.Trim(), out var s) ? s : null;
            int? ep = int.TryParse(SearchEpisode.Trim(), out var e) ? e : null;

            var query = new SubtitleQuery(
                LocalVideoPath: SelectedMediaItem?.VideoPath,
                MovieHash: string.IsNullOrWhiteSpace(MovieHash) ? null : MovieHash.Trim(),
                Title: string.IsNullOrWhiteSpace(SearchTitle) ? null : SearchTitle.Trim(),
                ImdbId: string.IsNullOrWhiteSpace(SearchImdbId) ? null : SearchImdbId.Trim(),
                TmdbId: string.IsNullOrWhiteSpace(SearchTmdbId) ? null : SearchTmdbId.Trim(),
                Year: yr,
                Season: se,
                Episode: ep,
                ReleaseName: string.IsNullOrWhiteSpace(SearchReleaseName) ? null : SearchReleaseName.Trim(),
                Fps: CurrentInspection?.FrameRate,
                Languages: langs,
                HearingImpaired: HearingImpairedOnly ? true : null,
                ForcedOnly: ForcedOnly ? true : null,
                ExactMatchOnly: ExactMatchOnly);

            WorkspaceStatus = "Searching enabled subtitle providers…";
            var outcome = await searchService.SearchAsync(query, CurrentInspection, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(searchMedia, SelectedMediaItem))
                throw new OperationCanceledException("Selected media changed.");

            SearchResults.Clear();
            foreach (var item in outcome.Results) SearchResults.Add(item);
            SelectedResult = SearchResults.FirstOrDefault();

            // A search result is not a downloaded subtitle. Preserve metadata and approval
            // of any existing attached file until the user downloads a replacement.
            if (searchMedia != null && SelectedResult != null &&
                (string.IsNullOrWhiteSpace(searchMedia.MatchedSubtitlePath) || !File.Exists(searchMedia.MatchedSubtitlePath)))
            {
                searchMedia.MatchedSubtitlePath = null;
                searchMedia.MatchedSubtitle = SelectedResult.Name;
                searchMedia.Language = SelectedResult.LanguageCode;
                searchMedia.Confidence = SelectedResult.ConfidenceLabel;
                searchMedia.Approved = false;
            }

            var warnSuffix = outcome.ProviderWarnings.Count > 0
                ? "  •  Notes: " + string.Join("; ", outcome.ProviderWarnings)
                : "";
            openMpvAfterSearch = SearchResults.Count == 0 && !openSubtitlesReady && !subDlReady &&
                searchMedia != null && File.Exists(searchMedia.VideoPath);
            WorkspaceStatus = $"Found {SearchResults.Count} subtitle result(s).{warnSuffix}" +
                (!openSubtitlesReady && !subDlReady ? " For online results without a key, click Search in mpv (no API key)." : "");
            setStatus(WorkspaceStatus);
            log(WorkspaceStatus);
        }
        catch (OperationCanceledException)
        {
            WorkspaceStatus = "Subtitle search cancelled.";
        }
        catch (Exception ex)
        {
            WorkspaceStatus = "Subtitle search failed: " + ex.Message;
            setStatus(WorkspaceStatus);
            log(WorkspaceStatus);
        }
        finally { IsBusy = false; }
        if (openMpvAfterSearch && ReferenceEquals(searchMedia, SelectedMediaItem) && !token.IsCancellationRequested)
            await SearchViaMpv();
    }

    // No personal API key needed: delegate search to the installed uosc client.
    [RelayCommand]
    public async Task SearchViaMpv()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var player = getPlayer();
            if (!player.UseManagedConfig || !player.EnableUosc || !player.ConfigService.IsUoscInstalledAndActive())
                throw new InvalidOperationException("Install and enable uosc in Tools & Plugins and enable managed mpv configuration first.");
            var selectedVideo = SelectedMediaItem?.VideoPath;
            var media = selectedVideo;
            if (!player.Controller.IsRunning)
            {
                if (string.IsNullOrWhiteSpace(media)) media = player.PlayerInput.Trim();
                if (string.IsNullOrWhiteSpace(media))
                    throw new InvalidOperationException("Select a video or enter a playable URL in Player first.");
                player.PlayerInput = media;
                await player.Play();
            }
            if (!player.Controller.IsRunning)
                throw new InvalidOperationException("mpv did not start. Check Player status and dependency settings.");
            if (!string.IsNullOrWhiteSpace(selectedVideo))
            {
                var active = await player.Controller.GetCurrentMediaPathAsync();
                if (string.IsNullOrWhiteSpace(active) || !File.Exists(active) ||
                    !string.Equals(Path.GetFullPath(selectedVideo), Path.GetFullPath(active), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("mpv is playing another video. Stop it or select the currently playing video first.");
            }
            if (!await player.Controller.WaitForIpcReadyAsync(TimeSpan.FromSeconds(4)))
                throw new InvalidOperationException("mpv IPC is not ready. Try again after playback starts.");
            var result = await player.Controller.SendCommandAsync(["script-binding", "uosc/download-subtitles"]);
            if (!result.Success) throw new InvalidOperationException(result.Error);
            WorkspaceStatus = "Opened uosc subtitle search in mpv. Select and download a subtitle there, then click Import selected mpv subtitle. If the menu did not appear, restart mpv after enabling uosc or press Alt+S inside mpv.";
        }
        catch (Exception ex) { WorkspaceStatus = "mpv subtitle search: " + ex.Message; }
        finally { IsBusy = false; setStatus(WorkspaceStatus); log(WorkspaceStatus); }
    }

    [RelayCommand]
    private async Task ImportMpvSubtitle()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var selectedAtStart = SelectedMediaItem;
            var generationAtStart = inspectionGeneration;
            var player = getPlayer();
            if (!player.Controller.IsRunning) throw new InvalidOperationException("Start mpv and select a downloaded external subtitle first.");
            var active = await player.Controller.GetCurrentMediaPathAsync();
            if (SelectedMediaItem != null && (string.IsNullOrWhiteSpace(active) || !File.Exists(active) ||
                !string.Equals(Path.GetFullPath(SelectedMediaItem.VideoPath), Path.GetFullPath(active), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw new InvalidOperationException("Selected video does not match the active mpv video. Select the correct video before importing.");
            var tracks = await player.Controller.GetSubtitleTracksAsync();
            var track = tracks.FirstOrDefault(t => t.Selected && t.External && !string.IsNullOrWhiteSpace(t.ExternalFileName));
            var file = track?.ExternalFileName;
            if (string.IsNullOrWhiteSpace(file)) throw new InvalidOperationException("Select a downloaded external subtitle track in mpv first.");
            if (!Path.IsPathRooted(file) && !string.IsNullOrWhiteSpace(active) && File.Exists(active))
                file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(active))!, file);
            if (!Path.IsPathRooted(file) || !File.Exists(file)) throw new InvalidOperationException("The selected subtitle is not an accessible local file. Download it to disk first.");
            if (!new[] { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".sbv" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected file is not a supported text subtitle.");
            var full = Path.GetFullPath(file);
            // Retain a stable copy outside any temporary directory managed by mpv/uosc.
            var current = await player.Controller.GetCurrentMediaPathAsync();
            if (!string.Equals(current, active, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Playback changed while importing. Select the subtitle again.");
            if (generationAtStart != inspectionGeneration || !ReferenceEquals(selectedAtStart, SelectedMediaItem))
                throw new InvalidOperationException("Selected video changed while importing. Select the subtitle again.");
            if (new FileInfo(full).Length > 15 * 1024 * 1024)
                throw new InvalidOperationException("Imported subtitle exceeds the 15 MB safety limit.");
            if (SelectedMediaItem == null && !string.IsNullOrWhiteSpace(active) && File.Exists(active)) AddVideos([active]);
            var destination = Path.GetFullPath(ResolveSubtitleDestinationFolder());
            Directory.CreateDirectory(destination);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.GetDirectoryName(full), destination, comparison))
            {
                var retained = Path.Combine(destination, Path.GetFileName(full));
                var stem = Path.GetFileNameWithoutExtension(full);
                var ext = Path.GetExtension(full);
                for (int i = 2; File.Exists(retained); i++)
                    retained = Path.Combine(destination, $"{stem}-{i}{ext}");
                File.Copy(full, retained, overwrite: false);
                full = retained;
            }
            LastDownloadedSubtitlePath = full;
            MergeSubtitlePath = full;
            SyncSubtitlePath = full;
            var importedLanguage = string.IsNullOrWhiteSpace(track!.Language) ? PrimaryLanguage : SubtitleLanguage.FindByCode(track.Language);
            MergeTrackTitle = importedLanguage.Name;
            if (SelectedMediaItem != null)
            {
                SelectedMediaItem.MatchedSubtitlePath = full;
                SelectedMediaItem.MatchedSubtitle = Path.GetFileName(full);
                SelectedMediaItem.Language = importedLanguage.Code2;
                SelectedMediaItem.Confidence = "Imported from mpv";
                // Require explicit batch approval; imported tracks are available for manual single-file merge.
                SelectedMediaItem.Approved = false;
            }
            WorkspaceStatus = "Imported mpv subtitle: " + Path.GetFileName(full) + ". Ready for sync or manual merge.";
        }
        catch (Exception ex) { WorkspaceStatus = "mpv subtitle import: " + ex.Message; }
        finally { IsBusy = false; setStatus(WorkspaceStatus); log(WorkspaceStatus); }
    }

    private async Task<string> DownloadSelectedCoreAsync(CancellationToken token)
    {
        var result = SelectedResult ?? throw new InvalidOperationException("Select a subtitle result first.");
        var media = SelectedMediaItem;
        var provider = searchService.GetProvider(result.ProviderId)
            ?? throw new InvalidOperationException($"Provider '{result.ProviderId}' not found.");

        var folder = ResolveSubtitleDestinationFolder();
        var saved = await downloadService.DownloadAndSaveAsync(provider, result, folder, media?.VideoPath, overwriteExisting: false, token);
        if (!ReferenceEquals(media, SelectedMediaItem) || !ReferenceEquals(result, SelectedResult))
            throw new InvalidOperationException($"Subtitle saved to {saved}, but selection changed; it was not attached to a different video.");
        LastDownloadedSubtitlePath = saved;
        MergeSubtitlePath = saved;
        SyncSubtitlePath = saved;
        MergeTrackTitle = result.LanguageName.Split('(')[0].Trim();
        if (media != null)
        {
            media.MatchedSubtitlePath = saved;
            media.MatchedSubtitle = Path.GetFileName(saved);
            media.Language = result.LanguageCode;
            media.Confidence = result.ConfidenceLabel;
            media.Approved = result.Confidence is MatchConfidence.Exact or MatchConfidence.High;
        }
        return saved;
    }

    private string ResolveSubtitleDestinationFolder()
    {
        if (SaveNextToVideo && SelectedMediaItem != null && File.Exists(SelectedMediaItem.VideoPath))
            return Path.GetDirectoryName(SelectedMediaItem.VideoPath) ?? Environment.CurrentDirectory;
        if (!string.IsNullOrWhiteSpace(SubtitleSaveFolder))
            return Path.GetFullPath(SubtitleSaveFolder);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Subtitles");
    }

    [RelayCommand]
    private async Task PreviewSelected()
    {
        if (SelectedResult == null) return;
        IsBusy = true;
        try
        {
            if (SelectedResult.LocalFilePath is { } lp && File.Exists(lp))
            {
                PreviewText = SubtitleDownloadService.ReadPreviewText(lp);
                SyncSubtitlePath = lp;
                MergeSubtitlePath = lp;
                WorkspaceStatus = $"Previewing local subtitle: {Path.GetFileName(lp)}";
                return;
            }

            var saved = await DownloadSelectedCoreAsync(CancellationToken.None);
            PreviewText = SubtitleDownloadService.ReadPreviewText(saved);
            WorkspaceStatus = $"Downloaded & previewing: {Path.GetFileName(saved)}";
        }
        catch (Exception ex)
        {
            PreviewText = "Preview failed: " + ex.Message;
            WorkspaceStatus = PreviewText;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DownloadSelected()
    {
        if (IsBusy || SelectedResult == null) return;
        IsBusy = true;
        try
        {
            var saved = await DownloadSelectedCoreAsync(CancellationToken.None);
            PreviewText = SubtitleDownloadService.ReadPreviewText(saved);
            WorkspaceStatus = $"Saved subtitle: {saved}";
            setStatus(WorkspaceStatus);
            log(WorkspaceStatus);
        }
        catch (Exception ex)
        {
            WorkspaceStatus = "Subtitle download failed: " + ex.Message;
            setStatus(WorkspaceStatus);
            log(WorkspaceStatus);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DownloadAndPlay()
    {
        if (IsBusy || SelectedResult == null) return;
        if (SelectedMediaItem == null || !File.Exists(SelectedMediaItem.VideoPath))
        {
            WorkspaceStatus = "Select a local video first to play with this subtitle.";
            return;
        }
        IsBusy = true;
        try
        {
            var saved = await DownloadSelectedCoreAsync(CancellationToken.None);
            var player = getPlayer();
            player.PlayerInput = SelectedMediaItem.VideoPath;
            RequestOpenInPlayer?.Invoke(SelectedMediaItem.VideoPath);
            await player.Play();
            await player.LoadExternalSubtitleAsync(saved);
        }
        catch (Exception ex)
        {
            WorkspaceStatus = "Download & Play failed: " + ex.Message;
            setStatus(WorkspaceStatus);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DownloadAndApplyToCurrentPlayer()
    {
        if (IsBusy || SelectedResult == null) return;
        var player = getPlayer();
        if (!player.Controller.IsRunning)
        {
            WorkspaceStatus = "No active mpv player session. Use 'Download & Play' to launch mpv.";
            return;
        }

        IsBusy = true;
        try
        {
            var expectedMedia = SelectedMediaItem?.VideoPath ?? await player.Controller.GetCurrentMediaPathAsync() ?? "";
            var saved = await DownloadSelectedCoreAsync(CancellationToken.None);
            var (applied, msg) = await player.Controller.ApplySubtitleIfMediaMatchesAsync(
                expectedMedia, saved, SelectedResult.LanguageName, SelectedResult.LanguageCode);
            WorkspaceStatus = msg;
            setStatus(msg);
            log(msg);
            if (applied) await player.RefreshLiveStatus();
        }
        catch (Exception ex)
        {
            WorkspaceStatus = "Apply to player failed: " + ex.Message;
            setStatus(WorkspaceStatus);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DownloadAndMerge()
    {
        if (IsBusy || SelectedResult == null) return;
        IsBusy = true;
        try
        {
            var saved = await DownloadSelectedCoreAsync(CancellationToken.None);
            MergeSubtitlePath = saved;
        }
        catch (Exception ex)
        {
            WorkspaceStatus = "Download failed: " + ex.Message;
            IsBusy = false;
            return;
        }
        IsBusy = false;
        await MergeSingleVideo();
    }

    [RelayCommand]
    private void OpenInConverter()
    {
        var video = SelectedMediaItem?.VideoPath ?? "";
        var sub = !string.IsNullOrWhiteSpace(MergeSubtitlePath) ? MergeSubtitlePath : LastDownloadedSubtitlePath;
        RequestOpenInConverter?.Invoke(video, sub);
    }

    public string FormatSelectedSubtitleInfo()
    {
        if (SelectedResult == null) return "No subtitle selected.";
        return $"Name: {SelectedResult.Name}\nLanguage: {SelectedResult.LanguageName} ({SelectedResult.LanguageCode})\nProvider: {SelectedResult.ProviderName}\nConfidence: {SelectedResult.ConfidenceLabel} ({SelectedResult.MatchReason})\nRelease: {SelectedResult.ReleaseInfo ?? "N/A"}\nFPS: {SelectedResult.Fps?.ToString("0.###") ?? "N/A"}\nFormat: {SelectedResult.Format}\nDownloads: {SelectedResult.DownloadCount}";
    }

    [RelayCommand]
    public async Task MergeSingleVideo()
    {
        if (IsBusy) return;
        var media = SelectedMediaItem;
        if (media == null || !File.Exists(media.VideoPath))
        {
            WorkspaceStatus = "Select a local video file to merge.";
            return;
        }
        if (string.IsNullOrWhiteSpace(MergeSubtitlePath) || !File.Exists(MergeSubtitlePath))
        {
            WorkspaceStatus = "Select or download a subtitle file to merge.";
            return;
        }

        IsBusy = true;
        WorkProgress = 0;
        workCts?.Cancel();
        workCts = new CancellationTokenSource();
        var token = workCts.Token;

        try
        {
            var outFolder = string.IsNullOrWhiteSpace(MergeOutputFolder)
                ? Path.Combine(Path.GetDirectoryName(media.VideoPath) ?? Environment.CurrentDirectory, "merged")
                : Path.GetFullPath(MergeOutputFolder);

            var matchedPath = media.MatchedSubtitlePath;
            var lang3 = !string.IsNullOrWhiteSpace(matchedPath) &&
                string.Equals(Path.GetFullPath(matchedPath), Path.GetFullPath(MergeSubtitlePath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? SubtitleLanguage.FindByCode(media.Language).Code3 : PrimaryLanguage.Code3;
            var track = new ExternalSubtitleTrack(MergeSubtitlePath, lang3, MergeTrackTitle, MergeMarkDefault, MergeMarkForced);

            ConversionOptions? burnOpts = null;
            if (SelectedMuxMode == SubtitleMuxMode.PermanentBurnIn)
            {
                var baseOpts = getConversionOptions();
                var style = new BurnInStyle(BurnInFontName, BurnInFontSize, BurnInPrimaryColor, "&H00000000", "&H80000000", BurnInOutline, 0, 2, BurnInOpaqueBox);
                burnOpts = baseOpts with { Subtitle = MergeSubtitlePath, SubtitleStyle = style };
            }

            media.Status = "Merging…";
            WorkspaceStatus = $"Running {SelectedMuxMode} on {media.VideoFileName}…";

            var req = new SubtitleMuxRequest(media.VideoPath, outFolder, SelectedMuxMode, [track], BurnInOptions: burnOpts);
            var res = await muxService.MuxAsync(
                req,
                p => Dispatcher.UIThread.Post(() =>
                {
                    WorkProgress = p;
                    media.Progress = p;
                }),
                l => Dispatcher.UIThread.Post(() => log(l)),
                token);

            media.Status = "Done";
            media.Progress = 100;
            media.OutputFileName = Path.GetFileName(res.OutputPath);

            var warnMsg = res.Warnings.Count > 0 ? " • Warnings: " + string.Join("; ", res.Warnings) : "";
            WorkspaceStatus = $"Merged successfully: {res.OutputPath} ({res.VideoStreamCount}V/{res.AudioStreamCount}A/{res.SubtitleStreamCount}S){warnMsg}";
            setStatus(WorkspaceStatus);
            log(WorkspaceStatus);
        }
        catch (OperationCanceledException)
        {
            media.Status = "Cancelled";
            WorkspaceStatus = "Merge cancelled. Original video untouched and partial file removed.";
        }
        catch (Exception ex)
        {
            media.Status = "Failed";
            WorkspaceStatus = "Merge failed: " + ex.Message;
            setStatus(WorkspaceStatus);
            log(WorkspaceStatus);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task MergeBatchApproved()
    {
        if (IsBusy) return;
        var approved = MediaQueue.Where(x => x.Approved && !string.IsNullOrWhiteSpace(x.MatchedSubtitlePath) && File.Exists(x.MatchedSubtitlePath)).ToArray();
        if (approved.Length == 0)
        {
            WorkspaceStatus = "No approved batch items with downloaded/local subtitles are ready to merge.";
            return;
        }

        IsBusy = true;
        workCts?.Cancel();
        workCts = new CancellationTokenSource();
        var token = workCts.Token;
        int ok = 0, failed = 0;

        try
        {
            for (int i = 0; i < approved.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = approved[i];
                item.Status = "Merging…";
                try
                {
                    var outFolder = string.IsNullOrWhiteSpace(MergeOutputFolder)
                        ? Path.Combine(Path.GetDirectoryName(item.VideoPath) ?? Environment.CurrentDirectory, "merged")
                        : Path.GetFullPath(MergeOutputFolder);
                    var lang = SubtitleLanguage.FindByCode(item.Language);
                    var track = new ExternalSubtitleTrack(item.MatchedSubtitlePath!, lang.Code3, lang.Name.Split('(')[0].Trim(), IsDefault: true);
                    var req = new SubtitleMuxRequest(item.VideoPath, outFolder, item.MergeMode, [track]);
                    var res = await muxService.MuxAsync(req,
                        p => Dispatcher.UIThread.Post(() =>
                        {
                            item.Progress = p;
                            WorkProgress = 100d * (i + p / 100d) / approved.Length;
                        }),
                        l => Dispatcher.UIThread.Post(() => log(l)),
                        token);
                    item.OutputFileName = Path.GetFileName(res.OutputPath);
                    item.Status = "Done";
                    item.Progress = 100;
                    ok++;
                }
                catch (OperationCanceledException) { item.Status = "Cancelled"; throw; }
                catch (Exception ex)
                {
                    failed++;
                    item.Status = "Failed";
                    log($"Batch merge failed for {item.VideoFileName}: {ex.Message}");
                }
            }
            WorkspaceStatus = $"Batch merge complete: {ok} succeeded, {failed} failed.";
            setStatus(WorkspaceStatus);
        }
        catch (OperationCanceledException)
        {
            WorkspaceStatus = $"Batch merge stopped. {ok} completed file(s) kept.";
            setStatus(WorkspaceStatus);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void CancelWork() => workCts?.Cancel();

    public void Dispose()
    {
        try { workCts?.Cancel(); workCts?.Dispose(); } catch { }
        workCts = null;
    }

    // --- Subtitle Synchronization ---
    [RelayCommand]
    private void ApplySyncOffset()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(SyncSubtitlePath) || !File.Exists(SyncSubtitlePath))
                throw new FileNotFoundException("Choose a subtitle file to synchronize.");
            var raw = SubtitleDownloadService.DecodeSubtitleSafely(File.ReadAllBytes(SyncSubtitlePath));
            var adjusted = SubtitleSyncService.ShiftAndScale(raw, Path.GetExtension(SyncSubtitlePath), SyncOffsetMs, 1.0);
            var saved = SubtitleSyncService.SaveAdjustedSubtitle(SyncSubtitlePath, adjusted, "offset");
            SyncPreviewText = SubtitleDownloadService.ReadPreviewText(saved, 25);
            MergeSubtitlePath = saved;
            WorkspaceStatus = $"Saved shifted subtitle ({SyncOffsetMs:+0;-0;0} ms): {saved} (original unchanged)";
            setStatus(WorkspaceStatus);
        }
        catch (Exception ex) { WorkspaceStatus = "Sync error: " + ex.Message; }
    }

    [RelayCommand]
    private void ApplyFpsSync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(SyncSubtitlePath) || !File.Exists(SyncSubtitlePath))
                throw new FileNotFoundException("Choose a subtitle file to synchronize.");
            var (srcFps, dstFps) = SelectedFpsPreset switch
            {
                "23.976 → 25.000" => (23.976, 25.0),
                "25.000 → 23.976" => (25.0, 23.976),
                "23.976 → 24.000" => (23.976, 24.0),
                "24.000 → 23.976" => (24.0, 23.976),
                "29.970 → 23.976" => (29.970, 23.976),
                _ => (23.976, 29.970)
            };
            var raw = SubtitleDownloadService.DecodeSubtitleSafely(File.ReadAllBytes(SyncSubtitlePath));
            var adjusted = SubtitleSyncService.ConvertFps(raw, Path.GetExtension(SyncSubtitlePath), srcFps, dstFps);
            var saved = SubtitleSyncService.SaveAdjustedSubtitle(SyncSubtitlePath, adjusted, "fps");
            SyncPreviewText = SubtitleDownloadService.ReadPreviewText(saved, 25);
            MergeSubtitlePath = saved;
            WorkspaceStatus = $"Saved FPS-converted subtitle ({SelectedFpsPreset}): {saved}";
            setStatus(WorkspaceStatus);
        }
        catch (Exception ex) { WorkspaceStatus = "FPS sync error: " + ex.Message; }
    }

    [RelayCommand]
    private void ApplyTwoPointSync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(SyncSubtitlePath) || !File.Exists(SyncSubtitlePath))
                throw new FileNotFoundException("Choose a subtitle file to synchronize.");
            if (!TimeSpan.TryParse(TwoPointOrig1, CultureInfo.InvariantCulture, out var o1) ||
                !TimeSpan.TryParse(TwoPointTarget1, CultureInfo.InvariantCulture, out var t1) ||
                !TimeSpan.TryParse(TwoPointOrig2, CultureInfo.InvariantCulture, out var o2) ||
                !TimeSpan.TryParse(TwoPointTarget2, CultureInfo.InvariantCulture, out var t2))
                throw new FormatException("Use hh:mm:ss timestamps (e.g. 00:01:05) for two-point synchronization.");

            var raw = SubtitleDownloadService.DecodeSubtitleSafely(File.ReadAllBytes(SyncSubtitlePath));
            var adjusted = SubtitleSyncService.TwoPointSync(raw, Path.GetExtension(SyncSubtitlePath), o1, t1, o2, t2);
            var saved = SubtitleSyncService.SaveAdjustedSubtitle(SyncSubtitlePath, adjusted, "2pt");
            SyncPreviewText = SubtitleDownloadService.ReadPreviewText(saved, 25);
            MergeSubtitlePath = saved;
            WorkspaceStatus = $"Saved two-point synced subtitle: {saved}";
            setStatus(WorkspaceStatus);
        }
        catch (Exception ex) { WorkspaceStatus = "Two-point sync error: " + ex.Message; }
    }

    [RelayCommand]
    private async Task ApplyDelayToLiveMpv()
    {
        var player = getPlayer();
        if (!player.Controller.IsRunning)
        {
            WorkspaceStatus = "Start mpv first to apply live subtitle delay.";
            return;
        }
        var ok = await player.Controller.SetSubtitleDelayAsync(SyncOffsetMs / 1000.0);
        WorkspaceStatus = ok
            ? $"Applied {SyncOffsetMs:+0;-0;0} ms subtitle delay live to mpv."
            : "Failed to apply subtitle delay via mpv IPC.";
        if (ok) await player.RefreshLiveStatus();
    }

    [RelayCommand]
    private async Task AutoSyncAudio()
    {
        if (IsBusy) return;
        if (SelectedMediaItem == null || !File.Exists(SelectedMediaItem.VideoPath) ||
            string.IsNullOrWhiteSpace(SyncSubtitlePath) || !File.Exists(SyncSubtitlePath))
        {
            WorkspaceStatus = "Select both a local video and a subtitle file for optional ffsubsync audio alignment.";
            return;
        }
        IsBusy = true;
        try
        {
            WorkspaceStatus = "Running optional ffsubsync audio alignment…";
            var saved = await SubtitleSyncService.AutoSyncWithFfsubsyncAsync(
                SelectedMediaItem.VideoPath, SyncSubtitlePath,
                l => Dispatcher.UIThread.Post(() => log(l)));
            SyncPreviewText = SubtitleDownloadService.ReadPreviewText(saved, 25);
            MergeSubtitlePath = saved;
            WorkspaceStatus = $"Audio-synced subtitle saved: {saved} (verify preview before merging)";
            setStatus(WorkspaceStatus);
        }
        catch (Exception ex)
        {
            WorkspaceStatus = ex.Message;
            setStatus(ex.Message);
        }
        finally { IsBusy = false; }
    }
}
