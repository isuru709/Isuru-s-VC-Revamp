using System.Text.Json;

namespace Isuru.VC.Core;

/// <summary>
/// Persists non-sensitive user preferences to settings.json.
/// Never stores cookies, API keys, passwords, or auth tokens.
/// </summary>
public sealed class AppSettings
{
    public string Theme { get; set; } = "Dark";
    public string Format { get; set; } = "mp4";
    public string EncoderId { get; set; } = "libx264";
    public string ResolutionLabel { get; set; } = "Same as input";
    public Mode Mode { get; set; } = Mode.Compress;
    public bool PreserveAspect { get; set; } = true;
    public bool HighBitDepth { get; set; }
    public int BitDepth { get; set; } = 8;
    public EncodingProfileMode ProfileMode { get; set; } = EncodingProfileMode.LegacyOriginal;
    public string? PreferredHardwareDeviceId { get; set; }
    public Dependencies.DependencyResolutionMode DependencyMode { get; set; } = Dependencies.DependencyResolutionMode.HybridAutomatic;
    public bool IncludeFfsubsyncInUpdateAll { get; set; } = true;
    public string OutputFolder { get; set; } = "";
    public string DownloadType { get; set; } = "Video + audio";
    public string Quality { get; set; } = "Best available";
    public bool Playlist { get; set; }
    public bool DownloadSubtitles { get; set; }
    public string DownloadSubtitleLanguages { get; set; } = "en,si";
    public string DownloadFolder { get; set; } = "";
    public int Fragments { get; set; } = 16;

    // Player & managed mpv preferences
    public bool Fullscreen { get; set; } = true;
    public bool PlayerHardwareDecoding { get; set; } = true;
    public bool PlayerResumePosition { get; set; } = true;
    public string PlayerSubtitleLanguages { get; set; } = "en,eng,si,sin";
    public string PlayerAudioLanguages { get; set; } = "en,eng,ja,jpn";
    public int PlayerSubtitleFontSize { get; set; } = 44;
    public int PlayerSubtitlePosition { get; set; } = 96;
    public double PlayerSpeed { get; set; } = 1.0;
    public string PlayerScreenshotFolder { get; set; } = "";
    public string PlayerStreamingQuality { get; set; } = "Best available";
    public bool PlayerAutoLoadSubtitles { get; set; } = true;
    public bool UseManagedMpvConfig { get; set; } = true;
    public bool EnableUoscUi { get; set; } = true;
    public bool EnableThumbfast { get; set; }

    // Subtitle workspace preferences (no API keys!)
    public List<string> PreferredSubtitleLanguages { get; set; } = ["en", "si"];
    public bool EnableOpenSubtitles { get; set; } = true;
    public bool EnableSubDl { get; set; } = true;
    public bool EnableLocalSubtitles { get; set; } = true;
    public string SubtitleSaveFolder { get; set; } = "";
    public bool SaveSubtitlesNextToVideo { get; set; } = true;

    public bool DesktopNotifications { get; set; } = true;

    private static readonly object SaveGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DefaultPath()
        => Path.Combine(AppConstants.DefaultAppDataDirectory(), "settings.json");

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath();
        try
        {
            if (!File.Exists(path)) return new AppSettings();
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded == null) return new AppSettings();
            loaded.Fragments = Math.Clamp(loaded.Fragments, 1, 16);
            loaded.PlayerSubtitleFontSize = Math.Clamp(loaded.PlayerSubtitleFontSize, 16, 90);
            loaded.PlayerSubtitlePosition = Math.Clamp(loaded.PlayerSubtitlePosition, 0, 100);
            loaded.PlayerSpeed = Math.Clamp(loaded.PlayerSpeed <= 0 ? 1.0 : loaded.PlayerSpeed, 0.25, 4.0);
            if (loaded.Theme is not ("Dark" or "Light")) loaded.Theme = "Dark";
            if (!EncodingPlan.Formats.Contains(loaded.Format)) loaded.Format = "mp4";
            if (loaded.BitDepth is not (8 or 10 or 12)) loaded.BitDepth = loaded.HighBitDepth ? 10 : 8;
            if (loaded.PreferredSubtitleLanguages is null or { Count: 0 })
                loaded.PreferredSubtitleLanguages = ["en"];
            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        path ??= DefaultPath();
        lock (SaveGate)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                // Non-fatal: settings persistence should never break core workflows.
            }
        }
    }
}
