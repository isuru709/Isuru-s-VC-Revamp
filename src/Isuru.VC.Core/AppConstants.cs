namespace Isuru.VC.Core;

/// <summary>
/// Single source of truth for application branding, version, and active external URLs.
/// </summary>
public static class AppConstants
{
    public const string AppName = "Isuru's VC";
    public const string AppFullTitle = "Isuru's VC — Media Studio";
    public const string AppVersion = "2.2.0";
    public const string UserAgent = "IsuruVC/2.2.0 (+https://isuruhub.us)";
    public const string WebsiteDomain = "isuruhub.us";
    public const string WebsiteUrl = "https://isuruhub.us";
    public const string FfmpegOfficialDownloadPage = "https://ffmpeg.org/download.html";
    public const string MpvOfficialInstallationPage = "https://mpv.io/installation/";
    public const int EncoderPresetSchemaVersion = 3;

    public static string DefaultAppDataDirectory()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "IsuruVC");
    }
}
