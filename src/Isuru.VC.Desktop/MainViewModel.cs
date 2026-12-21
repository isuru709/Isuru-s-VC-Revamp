using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Isuru.VC.Core;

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

public sealed record ToolCheckItem(string Name, bool Found, string Detail);

public partial class MainViewModel : ObservableObject
{
    public ObservableCollection<QueueItem> Files { get; } = [];
    public ObservableCollection<Encoder> Encoders { get; } = new(EncodingPlan.Encoders);
    public ObservableCollection<ToolCheckItem> ToolChecks { get; } = [];

    public string[] Formats => EncodingPlan.Formats;
    public Resolution[] Resolutions => EncodingPlan.Resolutions;
    public Mode[] Modes => [Isuru.VC.Core.Mode.Compress, Isuru.VC.Core.Mode.Quality, Isuru.VC.Core.Mode.Fast];
    public string[] DownloadTypes => ["Video + audio", "MP3 audio"];
    public string[] Qualities => ["Best available", "1080p", "720p", "480p"];
    public string PlatformBadge => OperatingSystem.IsWindows() ? "LOCAL • WINDOWS" : OperatingSystem.IsLinux() ? "LOCAL • LINUX" : "LOCAL • DESKTOP";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedFile), nameof(CanMoveUp), nameof(CanMoveDown))]
    private QueueItem? selectedFile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideo), nameof(CompatibilityWarning), nameof(HasCompatibilityWarning), nameof(CanStartConversion), nameof(ModeSummary))]
    private string format = "mp4";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompatibilityWarning), nameof(HasCompatibilityWarning), nameof(CanStartConversion), nameof(CanToggle10Bit), nameof(TenBitHint))]
    private Encoder encoder = EncodingPlan.Encoders[1];

    [ObservableProperty] private Resolution resolution = EncodingPlan.Resolutions[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeSummary))]
    private Mode mode = Isuru.VC.Core.Mode.Compress;

    [ObservableProperty] private bool preserveAspect = true;
    [ObservableProperty] private bool highBitDepth;
    [ObservableProperty] private string subtitle = "";
    [ObservableProperty] private string outputFolder = "";
    [ObservableProperty] private string customName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConversionIdle), nameof(HasWork), nameof(CanStartConversion), nameof(CanUseCustomName), nameof(CanMoveUp), nameof(CanMoveDown), nameof(HasSelectedFile), nameof(HasFiles), nameof(CanClearQueue))]
    private bool isConverting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConversionPercentText))]
    private double conversionProgress;

    [ObservableProperty] private string conversionStatus = "Ready to convert.";
    [ObservableProperty] private string pauseLabel = "Pause";

    [ObservableProperty] private string url = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VideoDownload))]
    private string downloadType = "Video + audio";

    [ObservableProperty] private string quality = "Best available";
    [ObservableProperty] private bool playlist;
    [ObservableProperty] private string downloadFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    [ObservableProperty] private decimal? fragments = 16;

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

    [ObservableProperty] private string playerInput = "";
    [ObservableProperty] private bool fullscreen = true;
    [ObservableProperty] private string playerStatus = "Ready to play.";

    [ObservableProperty] private string toolsStatus = "Checking dependencies…";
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
    public string? CompatibilityWarning => EncodingPlan.CompatibilityHint(Format, Encoder);
    public bool HasCompatibilityWarning => CompatibilityWarning != null;
    public bool CanStartConversion => ConversionIdle && !HasCompatibilityWarning;
    public bool CanToggle10Bit => IsVideo && Encoder != null && EncodingPlan.Supports10Bit(Encoder) && Encoder.Id != "libvvenc";
    public string TenBitHint => Encoder?.Id == "libvvenc"
        ? "VVC (libvvenc) always encodes in 10-bit."
        : CanToggle10Bit
            ? "Try 10-bit encoding (requires encoder/driver support)"
            : "10-bit encoding is not used for this encoder (8-bit default)";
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
    public bool HasWork => IsDownloading || IsConverting || IsUpdating;
    public bool CookiesActive => !string.IsNullOrWhiteSpace(Cookies);
    public string CookiesBadgeText => CookiesActive
        ? $"Using local cookies file: {Path.GetFileName(Cookies)} (never persisted)"
        : "No cookies selected (public media only)";

    private CancellationTokenSource? conversionCts, downloadCts;
    private RunningJob? converter;
    private Process? player;
    private bool pauseRequested;
    private string? pausedExe;
    private string[]? pausedArgs;
    private readonly Dictionary<string, string> verifiedVaapiDevices = new(StringComparer.Ordinal);
    private readonly Queue<string> activity = new();
    private bool loadingSettings;
    private string currentTheme = "Dark";

    public MainViewModel()
    {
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
            if (EncodingPlan.AllEncoders.FirstOrDefault(e => e.Id == s.EncoderId) is { } enc)
            {
                if (!Encoders.Contains(enc) && enc.Family != "vaapi") Encoders.Add(enc);
                if (Encoders.Contains(enc)) Encoder = enc;
            }
            if (EncodingPlan.Resolutions.FirstOrDefault(r => r.Label == s.ResolutionLabel) is { } res) Resolution = res;
            Mode = s.Mode;
            PreserveAspect = s.PreserveAspect;
            HighBitDepth = s.HighBitDepth;
            OutputFolder = s.OutputFolder;
            if (DownloadTypes.Contains(s.DownloadType)) DownloadType = s.DownloadType;
            if (Qualities.Contains(s.Quality)) Quality = s.Quality;
            Playlist = s.Playlist;
            if (!string.IsNullOrWhiteSpace(s.DownloadFolder)) DownloadFolder = s.DownloadFolder;
            Fragments = Math.Clamp(s.Fragments, 1, 16);
            Fullscreen = s.Fullscreen;
            DesktopNotifications = s.DesktopNotifications;
        }
        finally
        {
            loadingSettings = false;
        }
    }

    public void SaveSettings()
    {
        if (loadingSettings) return;
        AppSettings.Save(new AppSettings
        {
            Theme = currentTheme,
            Format = Format,
            EncoderId = Encoder?.Id ?? "libx264",
            ResolutionLabel = Resolution?.Label ?? EncodingPlan.Resolutions[0].Label,
            Mode = Mode,
            PreserveAspect = PreserveAspect,
            HighBitDepth = HighBitDepth,
            OutputFolder = OutputFolder,
            DownloadType = DownloadType,
            Quality = Quality,
            Playlist = Playlist,
            DownloadFolder = DownloadFolder,
            Fragments = Math.Clamp((int)(Fragments ?? 16), 1, 16),
            Fullscreen = Fullscreen,
            DesktopNotifications = DesktopNotifications
        });
    }

    partial void OnFormatChanged(string value) => SaveSettings();
    partial void OnEncoderChanged(Encoder value) => SaveSettings();
    partial void OnResolutionChanged(Resolution value) => SaveSettings();
    partial void OnModeChanged(Mode value) => SaveSettings();
    partial void OnPreserveAspectChanged(bool value) => SaveSettings();
    partial void OnHighBitDepthChanged(bool value) => SaveSettings();
    partial void OnOutputFolderChanged(string value) => SaveSettings();
    partial void OnDownloadTypeChanged(string value) => SaveSettings();
    partial void OnQualityChanged(string value) => SaveSettings();
    partial void OnPlaylistChanged(bool value) => SaveSettings();
    partial void OnDownloadFolderChanged(string value) => SaveSettings();
    partial void OnFragmentsChanged(decimal? value) => SaveSettings();
    partial void OnFullscreenChanged(bool value) => SaveSettings();
    partial void OnDesktopNotificationsChanged(bool value) => SaveSettings();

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
        if (Files.Count > 0)
            SelectedFile = Files[Math.Min(idx, Files.Count - 1)];
        else
            SelectedFile = null;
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

    [RelayCommand]
    private void FixCompatibility()
    {
        if (Encoder == null || Format == "mp3") return;
        if (EncodingPlan.Compatible("mp4", Encoder))
        {
            Format = "mp4";
            Status = "Switched output format to MP4 for compatibility.";
        }
        else if (Encoders.FirstOrDefault(e => EncodingPlan.Compatible(Format, e)) is { } match)
        {
            Encoder = match;
            Status = $"Switched encoder to {match.Label} for {Format.ToUpperInvariant()} compatibility.";
        }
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
        var names = new[] { "ffmpeg", "ffprobe", "yt-dlp", "mpv", "deno" };
        ToolChecks.Clear();
        foreach (var n in names)
        {
            var path = Tools.Find(n);
            ToolChecks.Add(new ToolCheckItem(n, path != null, path ?? "Not found on PATH or tools/"));
        }

        ToolsStatus = string.Join("  •  ", ToolChecks.Select(t => $"{t.Name}: {(t.Found ? "found" : "missing")}"));
        if (Tools.Find("ffmpeg") == null) return;

        try
        {
            using var c = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var available = await Tools.ListedEncoders(c.Token);
            var selectedId = Encoder?.Id ?? AppSettings.Load().EncoderId;

            List<Encoder> filtered = EncodingPlan.Encoders.Where(x => available.Contains(x.Id)).ToList();

            // On Linux, probe VAAPI encoders against real /dev/dri/renderD* nodes and only list verified ones.
            verifiedVaapiDevices.Clear();
            int vaapiCount = 0;
            if (OperatingSystem.IsLinux())
            {
                foreach (var va in EncodingPlan.VaapiEncoders.Where(x => available.Contains(x.Id)))
                {
                    var dev = await Tools.FindWorkingVaapiDevice(va, Isuru.VC.Core.Mode.Compress, false, c.Token);
                    if (dev != null)
                    {
                        verifiedVaapiDevices[va.Id] = dev;
                        filtered.Add(va);
                        vaapiCount++;
                    }
                }
            }

            if (filtered.Count == 0)
            {
                ToolsStatus += "\nNo supported video encoders listed by FFmpeg.";
                return;
            }

            if (!IsConverting)
            {
                Encoders.Clear();
                foreach (var e in filtered) Encoders.Add(e);
                Encoder = filtered.FirstOrDefault(e => e.Id == selectedId)
                    ?? filtered.FirstOrDefault(e => e.Id == "libx264")
                    ?? filtered[0];
            }

            var vaNote = OperatingSystem.IsLinux()
                ? (vaapiCount > 0 ? $" (+ {vaapiCount} verified Linux VAAPI GPU encoder(s))" : " (no working Linux VAAPI hardware detected)")
                : "";
            ToolsStatus += $"\n{filtered.Count - vaapiCount} FFmpeg encoders listed{vaNote}. Hardware encoders are probed before conversion.";
        }
        catch (Exception e)
        {
            Error("Encoder detection: " + e.Message);
        }
    }

    private ConversionOptions Options(string? vaapiDev = null)
    {
        var enc = Encoder ?? EncodingPlan.Encoders[1];
        if (vaapiDev == null && enc.Family == "vaapi")
            verifiedVaapiDevices.TryGetValue(enc.Id, out vaapiDev);

        return new ConversionOptions(
            Format,
            enc,
            Mode,
            Resolution ?? EncodingPlan.Resolutions[0],
            string.IsNullOrWhiteSpace(Subtitle) ? null : Path.GetFullPath(Subtitle.Trim()),
            PreserveAspect,
            HighBitDepth,
            vaapiDev);
    }

    [RelayCommand]
    private async Task TestEncoder()
    {
        try
        {
            Status = "Probing selected encoder…";
            using var c = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var dev = await Tools.Probe(Options(), c.Token);
            if (dev != null && Encoder != null) verifiedVaapiDevices[Encoder.Id] = dev;
            Status = dev != null
                ? $"Selected encoder smoke test passed ({Encoder?.Id} on {dev})."
                : $"Selected encoder smoke test passed ({Encoder?.Id}).";
            AddLog(Status);
        }
        catch (Exception e)
        {
            Error(e.Message);
        }
    }

    [RelayCommand]
    private async Task Convert()
    {
        if (IsConverting) return;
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

            var exe = Tools.Require("ffmpeg");
            Tools.Require("ffprobe");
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

            ConversionStatus = "Probing selected encoder…";
            var verifiedDev = await Tools.Probe(o, token);
            if (verifiedDev != null)
            {
                o = o with { VaapiDevice = verifiedDev };
                verifiedVaapiDevices[o.Encoder.Id] = verifiedDev;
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

                    var duration = await Tools.Duration(input, token);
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

                    // Re-verify target path right before moving to avoid race with concurrently created files.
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
            conversionCts = null;
            IsConverting = false;
            PauseLabel = "Pause";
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
        IsDownloading = true;
        pauseRequested = false;
        using var cts = new CancellationTokenSource();
        downloadCts = cts;
        try
        {
            string exe;
            string[] args;
            if (DownloadPaused && pausedExe != null && pausedArgs != null)
            {
                exe = pausedExe;
                args = pausedArgs;
            }
            else
            {
                var targetDir = Path.GetFullPath(DownloadFolder);
                Directory.CreateDirectory(targetDir);
                exe = Tools.Require("yt-dlp");
                args = Tools.DownloadArgs(Url.Trim(), targetDir, Cookies.Trim(), Playlist, !VideoDownload, Quality, (int)(Fragments ?? 16));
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

            DownloadProgress = 100;
            DownloadStatus = $"Download completed in {Path.GetFullPath(DownloadFolder)}.";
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
    private void PlayUrl()
    {
        var u = Url.Trim();
        if (string.IsNullOrWhiteSpace(u))
        {
            Error("Enter a URL first to play online.");
            return;
        }
        PlayerInput = u;
        Play();
    }

    [RelayCommand]
    private void Play()
    {
        try
        {
            var exe = Tools.Require("mpv");
            var args = Tools.BuildMpvArgs(PlayerInput, Fullscreen, Cookies, Tools.Find("yt-dlp"));
            StopPlayer();
            var info = Tools.StartInfo(exe, args);
            info.RedirectStandardOutput = false;
            info.RedirectStandardError = false;
            var p = new Process { StartInfo = info, EnableRaisingEvents = true };
            player = p;
            p.Exited += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(player, p))
                {
                    PlayerStatus = $"Player closed (exit {p.ExitCode}).";
                    player = null;
                    p.Dispose();
                }
            });
            try { p.Start(); }
            catch
            {
                player = null;
                p.Dispose();
                throw;
            }
            PlayerStatus = "mpv launched.";
            Status = PlayerStatus;
        }
        catch (Exception e)
        {
            PlayerStatus = e.Message;
            Error(e.Message);
        }
    }

    [RelayCommand]
    public void StopPlayer()
    {
        var p = player;
        player = null;
        if (p != null)
        {
            Tools.Kill(p);
            p.Dispose();
        }
        PlayerStatus = "Player closed.";
    }

    [RelayCommand]
    private async Task Update()
    {
        if (!DownloadEditable) return;
        IsUpdating = true;
        Status = "Checking yt-dlp updates…";
        var lines = new List<string>();
        try
        {
            using var c = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await new RunningJob().Run(Tools.Require("yt-dlp"), ["--ignore-config", "-U"], null, (l, e) =>
            {
                lock (lines) lines.Add(l);
                Dispatcher.UIThread.Post(() => AddLog(l));
            }, c.Token);

            var joined = string.Join("\n", lines);
            if (joined.Contains("up to date", StringComparison.OrdinalIgnoreCase))
                Status = "yt-dlp is already up to date.";
            else if (joined.Contains("Updated yt-dlp", StringComparison.OrdinalIgnoreCase))
                Status = "yt-dlp updated successfully.";
            else if (joined.Contains("installed yt-dlp with pip", StringComparison.OrdinalIgnoreCase) ||
                     joined.Contains("package manager", StringComparison.OrdinalIgnoreCase))
                Status = OperatingSystem.IsLinux()
                    ? "yt-dlp is package-managed. Update via: pipx upgrade yt-dlp"
                    : "yt-dlp is package-managed. Update via: winget upgrade -e --id yt-dlp.yt-dlp";
            else
                Status = "yt-dlp update command completed. See activity log.";
        }
        catch (Exception e)
        {
            var hint = OperatingSystem.IsLinux()
                ? " If installed via pipx/apt, run: pipx upgrade yt-dlp"
                : " If installed via WinGet, run: winget upgrade -e --id yt-dlp.yt-dlp";
            Error(e.Message + hint);
        }
        finally
        {
            IsUpdating = false;
        }
    }
}
