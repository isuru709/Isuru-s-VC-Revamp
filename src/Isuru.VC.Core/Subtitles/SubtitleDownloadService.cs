using System.IO.Compression;
using System.Text;

namespace Isuru.VC.Core.Subtitles;

public sealed class SubtitleDownloadService
{
    private const long MaxArchiveBytes = 15 * 1024 * 1024;       // 15 MB download ceiling
    private const long MaxExtractedFileBytes = 10 * 1024 * 1024; // 10 MB per extracted subtitle
    private const int MaxZipEntries = 100;

    private static readonly HashSet<string> AllowedSubtitleExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".sbv"
    };

    private static readonly HashSet<string> BlockedExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".bat", ".cmd", ".ps1", ".sh", ".vbs", ".js", ".msi", ".com", ".scr", ".so", ".dylib"
    };

    public async Task<string> DownloadAndSaveAsync(
        ISubtitleProvider provider,
        SubtitleCandidate candidate,
        string destinationFolder,
        string? videoPath = null,
        bool overwriteExisting = false,
        CancellationToken token = default)
    {
        if (candidate.ProviderId == "local" && !string.IsNullOrWhiteSpace(candidate.LocalFilePath) && File.Exists(candidate.LocalFilePath))
        {
            var targetDirLocal = Path.GetFullPath(destinationFolder);
            if (Path.GetDirectoryName(Path.GetFullPath(candidate.LocalFilePath))!.Equals(targetDirLocal, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return Path.GetFullPath(candidate.LocalFilePath);
        }

        var (rawBytes, rawName) = await provider.DownloadAsync(candidate, token);
        return SaveSubtitlePayload(rawBytes, rawName, candidate, destinationFolder, videoPath, overwriteExisting);
    }

    public string SaveSubtitlePayload(
        byte[] rawBytes,
        string rawFileName,
        SubtitleCandidate candidate,
        string destinationFolder,
        string? videoPath = null,
        bool overwriteExisting = false)
    {
        if (rawBytes.Length == 0)
            throw new InvalidOperationException("Downloaded subtitle content is empty.");
        if (rawBytes.Length > MaxArchiveBytes)
            throw new InvalidOperationException("Downloaded subtitle payload exceeds safety limit (15 MB).");

        byte[] subtitleBytes;
        string extractedExt;

        if (IsZipArchive(rawBytes) || rawFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            (subtitleBytes, extractedExt) = ExtractBestSubtitleFromZip(rawBytes, candidate);
        }
        else
        {
            extractedExt = Path.GetExtension(rawFileName).ToLowerInvariant();
            if (!AllowedSubtitleExts.Contains(extractedExt))
                extractedExt = "." + (string.IsNullOrWhiteSpace(candidate.Format) ? "srt" : candidate.Format.TrimStart('.').ToLowerInvariant());
            if (!AllowedSubtitleExts.Contains(extractedExt))
                extractedExt = ".srt";
            subtitleBytes = rawBytes;
        }

        // Safely normalize text encoding to UTF-8 without BOM while preserving ASS/SSA formatting and Sinhala/Unicode.
        var normalizedText = DecodeSubtitleSafely(subtitleBytes);
        var fullFolder = Path.GetFullPath(destinationFolder);
        Directory.CreateDirectory(fullFolder);

        var fileName = BuildReadableSubtitleFileName(videoPath, candidate, extractedExt);
        var destPath = Path.Combine(fullFolder, fileName);

        if (!overwriteExisting)
        {
            var stem = Path.GetFileNameWithoutExtension(fileName);
            int n = 2;
            while (File.Exists(destPath))
                destPath = Path.Combine(fullFolder, $"{stem} ({n++}){extractedExt}");
        }

        var tmp = destPath + $".tmp-{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tmp, normalizedText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, destPath, overwriteExisting);
            return Path.GetFullPath(destPath);
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }

    public static (byte[] Content, string Extension) ExtractBestSubtitleFromZip(byte[] zipBytes, SubtitleCandidate? hint = null)
    {
        if (zipBytes.Length > MaxArchiveBytes)
            throw new InvalidOperationException("Subtitle ZIP archive exceeds maximum allowed size.");

        using var ms = new MemoryStream(zipBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        if (zip.Entries.Count > MaxZipEntries)
            throw new InvalidOperationException($"Subtitle archive rejected: contains too many entries ({zip.Entries.Count}).");

        long totalUncompressed = 0;
        var validEntries = new List<(ZipArchiveEntry Entry, string Ext)>();

        foreach (var entry in zip.Entries)
        {
            // Protect against Zip-Slip path traversal
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.Contains("..", StringComparison.Ordinal) || normalized.Contains(':'))
                throw new InvalidOperationException($"Archive rejected due to unsafe path entry: {entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry

            var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (BlockedExts.Contains(ext))
                throw new InvalidOperationException($"Archive rejected: contains disallowed executable file '{entry.Name}'.");

            if (!AllowedSubtitleExts.Contains(ext)) continue;

            if (entry.Length > MaxExtractedFileBytes)
                throw new InvalidOperationException($"Archive entry '{entry.Name}' exceeds maximum allowed subtitle size.");

            totalUncompressed += entry.Length;
            if (totalUncompressed > MaxArchiveBytes * 2)
                throw new InvalidOperationException("Archive rejected: uncompressed size exceeds safety ceiling (possible zip bomb).");

            validEntries.Add((entry, ext));
        }

        if (validEntries.Count == 0)
            throw new InvalidOperationException("Archive did not contain any supported subtitle files (.srt, .ass, .ssa, .vtt).");

        // Prefer entry matching episode/season or .srt/.ass
        var picked = validEntries
            .OrderByDescending(e =>
            {
                int score = e.Ext is ".srt" ? 10 : e.Ext is ".ass" or ".ssa" ? 8 : 5;
                if (hint?.Season is int s && hint?.Episode is int ep)
                {
                    var p = MediaMetadataService.ParseFilename(e.Entry.Name);
                    if (p.Season == s && p.Episode == ep) score += 50;
                }
                return score;
            })
            .First();

        using var entryStream = picked.Entry.Open();
        using var outMs = new MemoryStream();
        byte[] buf = new byte[8192];
        int read;
        long written = 0;
        while ((read = entryStream.Read(buf, 0, buf.Length)) > 0)
        {
            written += read;
            if (written > MaxExtractedFileBytes)
                throw new InvalidOperationException("Extracted subtitle exceeded maximum size while reading (zip bomb protection).");
            outMs.Write(buf, 0, read);
        }

        return (outMs.ToArray(), picked.Ext);
    }

    public static string DecodeSubtitleSafely(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        // Try strict UTF-8 first (handles English, Sinhala, Tamil, Arabic, CJK, etc. cleanly without corruption).
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Fallback to Latin1 (ISO-8859-1) for legacy Western European SRT files.
            return Encoding.Latin1.GetString(bytes);
        }
    }

    public static string BuildReadableSubtitleFileName(string? videoPath, SubtitleCandidate candidate, string extension)
    {
        var ext = extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
        var lang = SubtitleLanguage.FindByCode(candidate.LanguageCode).Code2;
        var suffix = candidate.IsForced ? $".{lang}.forced" : candidate.IsHearingImpaired ? $".{lang}.hi" : $".{lang}";

        string baseStem;
        if (!string.IsNullOrWhiteSpace(videoPath))
        {
            baseStem = Path.GetFileNameWithoutExtension(videoPath);
        }
        else
        {
            var raw = Path.GetFileNameWithoutExtension(candidate.Name);
            baseStem = SanitizeFileName(raw);
            if (string.IsNullOrWhiteSpace(baseStem)) baseStem = "subtitle";
        }

        return SanitizeFileName(baseStem) + suffix + ext;
    }

    public static string ReadPreviewText(string subtitlePath, int maxLines = 45)
    {
        if (!File.Exists(subtitlePath)) return "Subtitle file not found.";
        var text = DecodeSubtitleSafely(File.ReadAllBytes(subtitlePath));
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        return string.Join(Environment.NewLine, lines.Take(maxLines));
    }

    private static bool IsZipArchive(byte[] bytes)
        => bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && (bytes[2] == 0x03 || bytes[2] == 0x05);

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().Trim('.');
        return cleaned.Length > 180 ? cleaned[..180] : cleaned;
    }
}
