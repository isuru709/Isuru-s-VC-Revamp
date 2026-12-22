using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Isuru.VC.Core.Subtitles;

public static class MediaMetadataService
{
    private static readonly Regex SeasonEpisodeRegex = new(
        @"(?i)(?:^|[\s\._\-\[\(])(?:S(?<s>\d{1,2})[\s\._\-]?E(?<e>\d{1,3})|(?<s>\d{1,2})x(?<e>\d{1,3})|Season[\s\._\-]*(?<s>\d{1,2})[\s\._\-]*Episode[\s\._\-]*(?<e>\d{1,3}))(?=$|[\s\._\-\]\)])",
        RegexOptions.Compiled);

    private static readonly Regex ResolutionRegex = new(
        @"(?i)\b(2160p|1440p|1080p|900p|720p|576p|480p|360p|4K|UHD)\b",
        RegexOptions.Compiled);

    private static readonly Regex SourceRegex = new(
        @"(?i)\b(WEB-DL|WEBDL|WEBRip|BluRay|Blu-Ray|BDRip|BRRip|REMUX|HDRip|DVDRip|HDTV|CAMRip|TS|NF|AMZN|DSNP|HMAX)\b",
        RegexOptions.Compiled);

    private static readonly Regex CodecOrAudioJunkRegex = new(
        @"(?i)\b(x264|x265|h\.?264|h\.?265|hevc|av1|xvid|divx|10bit|8bit|hdr10\+?|hdr|dv|dovi|aac|ac3|eac3|ddp\d?\.?\d?|dts|dts-hd|truehd|atmos|flac|mp3|5\.1|7\.1|2\.0|6ch|2ch|proper|repack|extended|uncut|unrated|directors\.?cut|dual\.?audio|multi|eng|hin|sin|sinhala)\b",
        RegexOptions.Compiled);

    public static ParsedMediaIdentity ParseFilename(string fileNameOrPath)
    {
        var stem = Path.GetFileNameWithoutExtension(fileNameOrPath.Trim());
        if (string.IsNullOrWhiteSpace(stem))
            return new ParsedMediaIdentity("", null, null, null, null, null, null, false);

        int? season = null, episode = null;
        int cutIndex = stem.Length;

        var seMatch = SeasonEpisodeRegex.Match(stem);
        if (seMatch.Success)
        {
            if (int.TryParse(seMatch.Groups["s"].Value, out var s)) season = s;
            if (int.TryParse(seMatch.Groups["e"].Value, out var e)) episode = e;
            cutIndex = Math.Min(cutIndex, seMatch.Index);
        }

        var resMatch = ResolutionRegex.Match(stem);
        string? resolution = resMatch.Success ? resMatch.Groups[1].Value : null;
        if (resMatch.Success) cutIndex = Math.Min(cutIndex, resMatch.Index);

        var srcMatch = SourceRegex.Match(stem);
        string? source = srcMatch.Success ? srcMatch.Groups[1].Value : null;
        if (srcMatch.Success) cutIndex = Math.Min(cutIndex, srcMatch.Index);

        // Extract release year (1900..2099), ignoring resolution numbers and season/episode matches.
        int? year = null;
        foreach (Match ym in Regex.Matches(stem, @"(?<!\d)(19\d{2}|20\d{2})(?!\d|p|P)"))
        {
            if (seMatch.Success && ym.Index >= seMatch.Index && ym.Index < seMatch.Index + seMatch.Length)
                continue;
            // Do not treat the very first token as a year (e.g., movie "1917" or "2012") unless another token precedes it.
            if (ym.Index == 0) continue;
            if (int.TryParse(ym.Groups[1].Value, out var y) && y >= 1900 && y <= DateTime.UtcNow.Year + 2)
            {
                year = y;
                cutIndex = Math.Min(cutIndex, ym.Index);
                break;
            }
        }

        // Release group usually follows the last hyphen after technical tags (e.g., "-YTS", "-SPARKS", "-Pahe.in")
        string? releaseGroup = null;
        var grpMatch = Regex.Match(stem, @"-([A-Za-z0-9][A-Za-z0-9\.]{1,20})(?:\[[^\]]*\])?$");
        if (grpMatch.Success)
        {
            var g = grpMatch.Groups[1].Value;
            if (!ResolutionRegex.IsMatch(g) && !SourceRegex.IsMatch(g) && !Regex.IsMatch(g, @"^\d+$"))
                releaseGroup = g;
        }

        var titlePart = stem[..Math.Clamp(cutIndex, 0, stem.Length)];
        // Strip bracketed website prefixes/tags like [YTS.MX] or (2024)
        titlePart = Regex.Replace(titlePart, @"\[[^\]]*\]|\([^)]*\)", " ");
        titlePart = CodecOrAudioJunkRegex.Replace(titlePart, " ");
        titlePart = titlePart.Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');
        titlePart = Regex.Replace(titlePart, @"\s+", " ").Trim();

        if (string.IsNullOrWhiteSpace(titlePart))
        {
            titlePart = Regex.Replace(stem.Replace('.', ' ').Replace('_', ' '), @"\s+", " ").Trim();
        }

        return new ParsedMediaIdentity(titlePart, year, season, episode, releaseGroup, resolution, source, season.HasValue || episode.HasValue);
    }

    /// <summary>
    /// Standard OpenSubtitles 64-bit moviehash: fileSize + little-endian uint64 sum of first 64 KiB and last 64 KiB.
    /// </summary>
    public static string? ComputeOpenSubtitlesHash(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        var info = new FileInfo(filePath);
        const int chunkSize = 65536;
        if (info.Length < chunkSize) return null;

        ulong hash = (ulong)info.Length;
        byte[] buffer = new byte[chunkSize];

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        ReadExact(fs, buffer);
        hash = AddChunk(hash, buffer);

        fs.Seek(info.Length - chunkSize, SeekOrigin.Begin);
        ReadExact(fs, buffer);
        hash = AddChunk(hash, buffer);

        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static void ReadExact(Stream s, byte[] buf)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int read = s.Read(buf, offset, buf.Length - offset);
            if (read <= 0) break;
            offset += read;
        }
    }

    private static ulong AddChunk(ulong hash, byte[] buffer)
    {
        unchecked
        {
            for (int i = 0; i + 8 <= buffer.Length; i += 8)
                hash += BitConverter.ToUInt64(buffer, i);
        }
        return hash;
    }

    public static async Task<MediaInspectionResult> InspectAsync(string filePath, CancellationToken token = default)
    {
        var full = Path.GetFullPath(filePath);
        if (!File.Exists(full)) throw new FileNotFoundException("Media file not found", full);

        var fi = new FileInfo(full);
        var parsed = ParseFilename(fi.Name);
        var movieHash = ComputeOpenSubtitlesHash(full);

        var videoStreams = new List<MediaStreamInfo>();
        var audioStreams = new List<MediaStreamInfo>();
        var subtitleStreams = new List<MediaStreamInfo>();
        var attachmentStreams = new List<MediaStreamInfo>();
        double duration = 0;
        double? fps = null;
        int? width = null;
        int? height = null;
        int chapters = 0;
        string? formatName = null;

        if (Tools.Find("ffprobe") != null)
        {
            var json = await Tools.Capture("ffprobe",
                ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", "-show_chapters", full],
                token);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("format", out var fmt))
            {
                if (fmt.TryGetProperty("format_name", out var fn)) formatName = fn.GetString();
                if (fmt.TryGetProperty("duration", out var d) && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dv) && double.IsFinite(dv))
                    duration = dv;
                if (fmt.TryGetProperty("tags", out var ftags) && ftags.TryGetProperty("title", out var metaTitle))
                {
                    var mt = metaTitle.GetString()?.Trim();
                    if (string.IsNullOrWhiteSpace(parsed.Title) && !string.IsNullOrWhiteSpace(mt))
                        parsed = parsed with { Title = mt };
                }
            }

            if (root.TryGetProperty("chapters", out var chaps) && chaps.ValueKind == JsonValueKind.Array)
                chapters = chaps.GetArrayLength();

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in streams.EnumerateArray())
                {
                    int idx = st.TryGetProperty("index", out var ix) ? ix.GetInt32() : 0;
                    string ctype = st.TryGetProperty("codec_type", out var ct) ? (ct.GetString() ?? "") : "";
                    string cname = st.TryGetProperty("codec_name", out var cn) ? (cn.GetString() ?? "") : "";

                    string? lang = null, title = null;
                    if (st.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in tags.EnumerateObject())
                        {
                            if (prop.Name.Equals("language", StringComparison.OrdinalIgnoreCase)) lang = prop.Value.GetString();
                            else if (prop.Name.Equals("title", StringComparison.OrdinalIgnoreCase)) title = prop.Value.GetString();
                        }
                    }

                    bool isDef = false, isForced = false;
                    if (st.TryGetProperty("disposition", out var disp) && disp.ValueKind == JsonValueKind.Object)
                    {
                        if (disp.TryGetProperty("default", out var df)) isDef = df.GetInt32() == 1;
                        if (disp.TryGetProperty("forced", out var fc)) isForced = fc.GetInt32() == 1;
                    }

                    int? w = st.TryGetProperty("width", out var wp) && wp.ValueKind == JsonValueKind.Number ? wp.GetInt32() : null;
                    int? h = st.TryGetProperty("height", out var hp) && hp.ValueKind == JsonValueKind.Number ? hp.GetInt32() : null;
                    double? streamFps = ParseFraction(st.TryGetProperty("avg_frame_rate", out var afr) ? afr.GetString() : null)
                        ?? ParseFraction(st.TryGetProperty("r_frame_rate", out var rfr) ? rfr.GetString() : null);

                    if (duration <= 0 && st.TryGetProperty("duration", out var sd) && double.TryParse(sd.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sdv) && double.IsFinite(sdv))
                        duration = sdv;

                    var info = new MediaStreamInfo(idx, ctype, cname, lang, title, isDef, isForced, w, h, streamFps);
                    switch (ctype)
                    {
                        case "video":
                            videoStreams.Add(info);
                            width ??= w;
                            height ??= h;
                            fps ??= streamFps;
                            break;
                        case "audio":
                            audioStreams.Add(info);
                            break;
                        case "subtitle":
                            subtitleStreams.Add(info);
                            break;
                        case "attachment":
                            attachmentStreams.Add(info);
                            break;
                    }
                }
            }
        }

        return new MediaInspectionResult(
            full, fi.Name, fi.Length, movieHash, duration, fps, width, height, chapters, formatName, parsed,
            videoStreams, audioStreams, subtitleStreams, attachmentStreams);
    }

    private static double? ParseFraction(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "0/0") return null;
        var parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            var val = num / den;
            return val is > 1 and < 240 ? Math.Round(val, 3) : null;
        }
        return null;
    }
}
