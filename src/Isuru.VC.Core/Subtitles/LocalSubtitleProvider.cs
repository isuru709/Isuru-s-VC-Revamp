using System.Text.RegularExpressions;

namespace Isuru.VC.Core.Subtitles;

/// <summary>
/// Offline subtitle provider that discovers local .srt/.ass/.ssa/.vtt files alongside the selected video
/// or inside common Subs/Subtitles subdirectories. Always works without API credentials or internet.
/// </summary>
public sealed class LocalSubtitleProvider : ISubtitleProvider
{
    public static readonly string[] SupportedExtensions = [".srt", ".ass", ".ssa", ".vtt"];

    public string ProviderId => "local";
    public string ProviderName => "Local Files";
    public bool IsOnline => false;
    public bool IsEnabled { get; set; } = true;

    public Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, CancellationToken token = default)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(query.LocalVideoPath) || !File.Exists(query.LocalVideoPath))
            return Task.FromResult<IReadOnlyList<SubtitleCandidate>>([]);

        var videoDir = Path.GetDirectoryName(Path.GetFullPath(query.LocalVideoPath));
        if (string.IsNullOrWhiteSpace(videoDir) || !Directory.Exists(videoDir))
            return Task.FromResult<IReadOnlyList<SubtitleCandidate>>([]);

        var videoStem = Path.GetFileNameWithoutExtension(query.LocalVideoPath);
        var dirs = new List<string> { videoDir };
        foreach (var subName in new[] { "Subs", "subs", "Subtitles", "subtitles", videoStem })
        {
            var candidateDir = Path.Combine(videoDir, subName);
            if (Directory.Exists(candidateDir)) dirs.Add(candidateDir);
        }

        var found = new List<SubtitleCandidate>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var dir in dirs)
        {
            token.ThrowIfCancellationRequested();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (var f in files)
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (!SupportedExtensions.Contains(ext)) continue;
                var full = Path.GetFullPath(f);
                if (!seen.Add(full)) continue;

                var fname = Path.GetFileName(full);
                var stem = Path.GetFileNameWithoutExtension(full);
                var langCode = InferLanguageCode(stem);
                var lang = SubtitleLanguage.FindByCode(langCode);
                var hi = Regex.IsMatch(fname, @"(?i)(?:^|[\._\-\s])(hi|sdh|cc)(?:$|[\._\-\s])");
                var forced = Regex.IsMatch(fname, @"(?i)(?:^|[\._\-\s])forced(?:$|[\._\-\s])");
                var exactStem = stem.Equals(videoStem, StringComparison.OrdinalIgnoreCase) ||
                                stem.StartsWith(videoStem + ".", StringComparison.OrdinalIgnoreCase);

                if (query.Languages is { Count: > 0 } &&
                    !query.Languages.Any(l => l.Equals(lang.Code2, StringComparison.OrdinalIgnoreCase)) &&
                    !exactStem)
                    continue;

                var parsed = MediaMetadataService.ParseFilename(fname);
                found.Add(new SubtitleCandidate(
                    ProviderId, ProviderName, full, fname,
                    lang.Code2, lang.Name, ext.TrimStart('.'), stem, null,
                    0, 0, hi, forced, false, null, null, parsed.Season, parsed.Episode,
                    full, LocalFilePath: full));
            }
        }

        return Task.FromResult<IReadOnlyList<SubtitleCandidate>>(found);
    }

    public async Task<(byte[] Content, string FileName)> DownloadAsync(SubtitleCandidate candidate, CancellationToken token = default)
    {
        var path = candidate.LocalFilePath ?? candidate.DownloadTokenOrUrl;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("Local subtitle file not found.", path);
        var bytes = await File.ReadAllBytesAsync(path, token);
        return (bytes, Path.GetFileName(path));
    }

    public Task<(bool Valid, string Message)> ValidateConfigurationAsync(CancellationToken token = default)
        => Task.FromResult((true, "Local subtitle provider is always ready offline."));

    public Task<ProviderStatus> GetProviderStatusAsync(CancellationToken token = default)
        => Task.FromResult(new ProviderStatus(ProviderId, ProviderName, IsEnabled, true, false, IsEnabled ? "Ready (offline)" : "Disabled"));

    public static string InferLanguageCode(string stem)
    {
        var parts = stem.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= Math.Max(0, parts.Length - 2); i--)
        {
            var token = parts[i].ToLowerInvariant();
            if (token is "forced" or "hi" or "sdh" or "cc") continue;
            var match = SubtitleLanguage.All.FirstOrDefault(l =>
                l.Code2.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                l.Code3.Equals(token, StringComparison.OrdinalIgnoreCase) ||
                l.Name.StartsWith(token, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match.Code2;
        }
        return "en";
    }
}
