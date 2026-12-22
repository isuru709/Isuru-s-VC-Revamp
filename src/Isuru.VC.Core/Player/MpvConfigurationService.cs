using System.Globalization;
using System.Text;
using Isuru.VC.Core.Dependencies;

namespace Isuru.VC.Core.Player;

public sealed record MpvPlaybackSettings(
    bool Fullscreen = true,
    bool HardwareDecoding = true,
    bool ResumePosition = true,
    string PreferredSubtitleLanguages = "en,eng,si,sin",
    string PreferredAudioLanguages = "en,eng,ja,jpn",
    int SubtitleFontSize = 44,
    int SubtitlePosition = 96,
    double PlaybackSpeed = 1.0,
    string ScreenshotDirectory = "",
    string StreamingQuality = "Best available",
    bool AutoLoadExternalSubtitles = true,
    bool UseManagedConfig = true,
    bool EnableUosc = true,
    bool EnableThumbfast = false);

public sealed class MpvConfigurationService
{
    public string ManagedConfigDir { get; }

    public MpvConfigurationService(string? managedConfigDir = null)
    {
        ManagedConfigDir = managedConfigDir ?? DefaultManagedConfigDir();
    }

    public static string DefaultManagedConfigDir()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "IsuruVC", "mpv-config");
    }

    public void EnsureDirectoryLayout()
    {
        Directory.CreateDirectory(ManagedConfigDir);
        foreach (var sub in new[] { "scripts", "script-opts", "fonts", "subtitles", "watch_later", "disabled-scripts" })
            Directory.CreateDirectory(Path.Combine(ManagedConfigDir, sub));
    }

    public bool IsUoscInstalledAndActive()
    {
        var uoscMain = Path.Combine(ManagedConfigDir, "scripts", "uosc", "main.lua");
        if (!File.Exists(uoscMain)) return false;
        var manifest = PluginManifest.Load(PluginManifest.DefaultPath(ManagedConfigDir));
        var entry = manifest.Find("uosc");
        return entry == null || entry.Enabled;
    }

    public bool IsThumbfastInstalledAndActive()
    {
        var tf = Path.Combine(ManagedConfigDir, "scripts", "thumbfast.lua");
        if (!File.Exists(tf)) return false;
        var manifest = PluginManifest.Load(PluginManifest.DefaultPath(ManagedConfigDir));
        var entry = manifest.Find("thumbfast");
        return entry == null || entry.Enabled;
    }

    public void WriteManagedConfig(MpvPlaybackSettings settings)
    {
        EnsureDirectoryLayout();
        var useUoscUi = settings.EnableUosc && IsUoscInstalledAndActive();

        var mpvConf = new StringBuilder();
        mpvConf.AppendLine("# Managed by Isuru's VC — safe per-app mpv configuration.");
        mpvConf.AppendLine("# Your personal ~/.config/mpv or %APPDATA%/mpv is never modified.");
        mpvConf.AppendLine();

        // Disable built-in OSC ONLY when uosc is actually installed and enabled; otherwise clean fallback.
        if (useUoscUi)
        {
            mpvConf.AppendLine("osc=no");
            mpvConf.AppendLine("osd-bar=no");
            mpvConf.AppendLine("border=no");
        }
        else
        {
            mpvConf.AppendLine("osc=yes");
            mpvConf.AppendLine("osd-bar=yes");
        }

        mpvConf.AppendLine(settings.HardwareDecoding ? "hwdec=auto-safe" : "hwdec=no");
        mpvConf.AppendLine(settings.ResumePosition ? "save-position-on-quit=yes" : "save-position-on-quit=no");
        mpvConf.AppendLine($"watch-later-directory={Path.Combine(ManagedConfigDir, "watch_later")}");
        mpvConf.AppendLine(settings.AutoLoadExternalSubtitles ? "sub-auto=fuzzy" : "sub-auto=no");
        mpvConf.AppendLine($"sub-file-paths=sub:subs:subtitles:{Path.Combine(ManagedConfigDir, "subtitles")}");

        if (!string.IsNullOrWhiteSpace(settings.PreferredSubtitleLanguages))
            mpvConf.AppendLine($"slang={SanitizeConfValue(settings.PreferredSubtitleLanguages)}");
        if (!string.IsNullOrWhiteSpace(settings.PreferredAudioLanguages))
            mpvConf.AppendLine($"alang={SanitizeConfValue(settings.PreferredAudioLanguages)}");

        mpvConf.AppendLine($"sub-font-size={Math.Clamp(settings.SubtitleFontSize, 16, 90)}");
        mpvConf.AppendLine($"sub-pos={Math.Clamp(settings.SubtitlePosition, 0, 100)}");
        mpvConf.AppendLine($"speed={Math.Clamp(settings.PlaybackSpeed, 0.25, 4.0).ToString("0.##", CultureInfo.InvariantCulture)}");

        var shotDir = string.IsNullOrWhiteSpace(settings.ScreenshotDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "IsuruVC-Screenshots")
            : settings.ScreenshotDirectory;
        mpvConf.AppendLine($"screenshot-directory={SanitizeConfValue(shotDir)}");

        var ytdlFmt = settings.StreamingQuality switch
        {
            "1080p" => "bestvideo[height<=?1080]+bestaudio/best[height<=?1080]",
            "720p" => "bestvideo[height<=?720]+bestaudio/best[height<=?720]",
            "480p" => "bestvideo[height<=?480]+bestaudio/best[height<=?480]",
            _ => "bestvideo+bestaudio/best"
        };
        mpvConf.AppendLine($"ytdl-format={ytdlFmt}");
        File.WriteAllText(Path.Combine(ManagedConfigDir, "mpv.conf"), mpvConf.ToString(), new UTF8Encoding(false));

        // Managed input.conf: helpful shortcuts + explicitly disable destructive file-deletion bindings.
        var inputConf = new StringBuilder();
        inputConf.AppendLine("# Managed by Isuru's VC — safe playback keybindings");
        inputConf.AppendLine("SPACE cycle pause");
        inputConf.AppendLine("Alt+s script-binding uosc/download-subtitles #! Subtitles > Download online subtitles");
        inputConf.AppendLine("S script-binding uosc/subtitles              #! Subtitles > Select subtitle track");
        inputConf.AppendLine("A script-binding uosc/audio                  #! Audio > Select audio track");
        inputConf.AppendLine("DEL ignore");
        inputConf.AppendLine("Shift+DEL ignore");
        inputConf.AppendLine("Ctrl+DEL ignore");
        File.WriteAllText(Path.Combine(ManagedConfigDir, "input.conf"), inputConf.ToString(), new UTF8Encoding(false));

        // Ensure uosc.conf respects language preferences and disables destructive delete actions if uosc is installed.
        var uoscConfPath = Path.Combine(ManagedConfigDir, "script-opts", "uosc.conf");
        if (useUoscUi && !File.Exists(uoscConfPath))
        {
            var uoscConf = new StringBuilder();
            uoscConf.AppendLine("# Managed uosc defaults by Isuru's VC");
            uoscConf.AppendLine($"languages={SanitizeConfValue(string.IsNullOrWhiteSpace(settings.PreferredSubtitleLanguages) ? "slang,en" : "slang," + settings.PreferredSubtitleLanguages)}");
            uoscConf.AppendLine($"subtitles_directory={Path.Combine(ManagedConfigDir, "subtitles")}");
            uoscConf.AppendLine("controls=menu,gap,subtitles,<has_many_audio>audio,<has_many_video>video,gap,space,speed,space,shuffle,loop-playlist,loop-file,gap,prev,items,next,gap,fullscreen");
            File.WriteAllText(uoscConfPath, uoscConf.ToString(), new UTF8Encoding(false));
        }
    }

    public void RestoreDefaultConfig(MpvPlaybackSettings? settings = null)
    {
        EnsureDirectoryLayout();
        foreach (var file in new[] { "mpv.conf", "input.conf" })
        {
            var p = Path.Combine(ManagedConfigDir, file);
            if (File.Exists(p)) try { File.Delete(p); } catch { }
        }
        var uoscConf = Path.Combine(ManagedConfigDir, "script-opts", "uosc.conf");
        if (File.Exists(uoscConf)) try { File.Delete(uoscConf); } catch { }
        WriteManagedConfig(settings ?? new MpvPlaybackSettings());
    }

    public string[] BuildManagedMpvArgs(
        string input,
        MpvPlaybackSettings settings,
        string? cookies,
        string? ytdlpPath,
        string? ipcServerPath)
    {
        var trimmed = input.Trim();
        var isUrl = Tools.IsWebUrl(trimmed);
        if (!isUrl && !File.Exists(trimmed))
            throw new ArgumentException("Select a local file or valid HTTP/HTTPS URL.");

        var resolvedInput = isUrl ? trimmed : Path.GetFullPath(trimmed);
        var args = new List<string>();

        if (settings.UseManagedConfig)
        {
            WriteManagedConfig(settings);
            args.Add($"--config-dir={ManagedConfigDir}");
        }

        if (!string.IsNullOrWhiteSpace(ipcServerPath))
            args.Add($"--input-ipc-server={ipcServerPath}");

        if (settings.Fullscreen)
            args.Add("--fullscreen");

        // Intelligent language-based track selection instead of blindly forcing --sid=1
        if (!string.IsNullOrWhiteSpace(settings.PreferredSubtitleLanguages))
            args.Add($"--slang={SanitizeConfValue(settings.PreferredSubtitleLanguages)}");
        else
            args.Add("--sid=auto");

        if (!string.IsNullOrWhiteSpace(ytdlpPath) && !ytdlpPath.Contains(',') && ytdlpPath.IndexOfAny(['\r', '\n']) < 0)
            args.Add("--script-opts-append=ytdl_hook-ytdl_path=" + ytdlpPath);

        if (isUrl && !string.IsNullOrWhiteSpace(cookies))
        {
            var cPath = Path.GetFullPath(cookies.Trim());
            if (!File.Exists(cPath)) throw new FileNotFoundException("Cookie file missing", cPath);
            if (cPath.Contains(',') || cPath.IndexOfAny(['\r', '\n']) >= 0)
                throw new ArgumentException("mpv cookie path cannot contain commas or newlines.");
            args.Add("--ytdl-raw-options-append=cookies=" + cPath);
        }

        args.AddRange(["--", resolvedInput]);
        return args.ToArray();
    }

    private static string SanitizeConfValue(string value)
        => value.Replace("\r", "").Replace("\n", "").Trim();
}
