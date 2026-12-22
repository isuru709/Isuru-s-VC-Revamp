using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Isuru.VC.Core.Subtitles;

public sealed class SubtitleSyncService
{
    private static readonly Regex SrtTimeRegex = new(
        @"^(?<sh>\d{1,2}):(?<sm>\d{2}):(?<ss>\d{2})[,\.](?<sms>\d{1,3})\s*-->\s*(?<eh>\d{1,2}):(?<em2>\d{2}):(?<es>\d{2})[,\.](?<ems>\d{1,3})(?<rest>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex AssDialogueRegex = new(
        @"^(Dialogue:\s*\d+,)(?<start>\d+:\d{2}:\d{2}\.\d{2}),(?<end>\d+:\d{2}:\d{2}\.\d{2})(,.*)$",
        RegexOptions.Compiled);

    public static IReadOnlyList<SubtitleCue> ParseSrtOrVtt(string content)
    {
        var cues = new List<SubtitleCue>();
        var blocks = Regex.Split(content.Replace("\r\n", "\n"), @"\n{2,}");
        int idx = 1;
        foreach (var block in blocks)
        {
            var lines = block.Split('\n').Select(l => l.TrimEnd()).ToArray();
            int timeLineIdx = -1;
            Match? match = null;
            for (int i = 0; i < Math.Min(lines.Length, 3); i++)
            {
                var m = SrtTimeRegex.Match(lines[i].Trim());
                if (m.Success)
                {
                    timeLineIdx = i;
                    match = m;
                    break;
                }
            }
            if (match == null || timeLineIdx < 0) continue;
            var start = ParseSrtTimestamp(match, "s");
            var end = ParseSrtTimestamp(match, "e");
            var text = string.Join(Environment.NewLine, lines.Skip(timeLineIdx + 1));
            cues.Add(new SubtitleCue(idx++, start, end, text));
        }
        return cues;
    }

    public static string ShiftAndScale(
        string subtitleContent,
        string extension,
        double offsetMs = 0,
        double speedScale = 1.0)
    {
        if (!double.IsFinite(offsetMs) || !double.IsFinite(speedScale) || speedScale <= 0.1 || speedScale > 10.0)
            throw new ArgumentOutOfRangeException(nameof(speedScale), "Invalid synchronization offset or scale.");

        var ext = extension.TrimStart('.').ToLowerInvariant();
        if (ext is "ass" or "ssa")
            return TransformAss(subtitleContent, t => TransformTime(t, offsetMs, speedScale));

        return TransformSrtOrVtt(subtitleContent, ext == "vtt", t => TransformTime(t, offsetMs, speedScale));
    }

    public static string ConvertFps(string subtitleContent, string extension, double sourceFps, double targetFps)
    {
        if (sourceFps <= 0 || targetFps <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceFps), "FPS values must be positive.");
        return ShiftAndScale(subtitleContent, extension, offsetMs: 0, speedScale: sourceFps / targetFps);
    }

    public static string TwoPointSync(
        string subtitleContent,
        string extension,
        TimeSpan originalPoint1,
        TimeSpan targetPoint1,
        TimeSpan originalPoint2,
        TimeSpan targetPoint2)
    {
        var origDelta = (originalPoint2 - originalPoint1).TotalMilliseconds;
        var targetDelta = (targetPoint2 - targetPoint1).TotalMilliseconds;
        if (Math.Abs(origDelta) < 100 || targetDelta <= 0)
            throw new ArgumentException("Two-point sync points must be distinct and ordered chronologically.");

        var scale = targetDelta / origDelta;
        var offsetMs = targetPoint1.TotalMilliseconds - (originalPoint1.TotalMilliseconds * scale);
        return ShiftAndScale(subtitleContent, extension, offsetMs, scale);
    }

    public static string SaveAdjustedSubtitle(string originalPath, string adjustedContent, string suffix = "synced")
    {
        if (string.IsNullOrWhiteSpace(adjustedContent))
            throw new InvalidOperationException("Adjusted subtitle content is empty.");

        var full = Path.GetFullPath(originalPath);
        var dir = Path.GetDirectoryName(full) ?? Environment.CurrentDirectory;
        var stem = Path.GetFileNameWithoutExtension(full);
        var ext = Path.GetExtension(full);
        var dest = Path.Combine(dir, $"{stem}.{suffix}{ext}");
        int n = 2;
        while (File.Exists(dest) || string.Equals(dest, full, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            dest = Path.Combine(dir, $"{stem}.{suffix} ({n++}){ext}");

        // Atomic write via unique temp file so cancellation/error never leaves a partial subtitle file
        var tmp = Path.Combine(dir, $".isuru-sub-{Environment.ProcessId}-{Guid.NewGuid():N}{ext}");
        try
        {
            File.WriteAllText(tmp, adjustedContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, dest, overwrite: false);
            return Path.GetFullPath(dest);
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }

    public static bool IsAutoSyncAvailable() => Tools.Find("ffsubsync") != null;

    public static async Task<string> AutoSyncWithFfsubsyncAsync(
        string videoPath,
        string subtitlePath,
        Action<string>? onLog = null,
        CancellationToken token = default,
        Isuru.VC.Core.Dependencies.DependencyOperationLock? opLock = null)
    {
        var exe = Tools.Find("ffsubsync")
            ?? throw new InvalidOperationException("Private 'ffsubsync' is not installed. Click 'Install Missing Dependency' or open Tools & Plugins.");
        _ = Tools.Require("ffmpeg"); // Ensure private FFmpeg is available for ffsubsync audio extraction

        using var lease = opLock?.AcquireMediaJobLease("Subtitle auto-sync (ffsubsync)");
        var fullSub = Path.GetFullPath(subtitlePath);
        var dir = Path.GetDirectoryName(fullSub) ?? Environment.CurrentDirectory;
        var stem = Path.GetFileNameWithoutExtension(fullSub);
        var ext = Path.GetExtension(fullSub);
        var dest = Path.Combine(dir, $"{stem}.autosync{ext}");
        int n = 2;
        while (File.Exists(dest)) dest = Path.Combine(dir, $"{stem}.autosync ({n++}){ext}");

        var tmp = Path.Combine(dir, $".isuru-autosync-{Environment.ProcessId}-{Guid.NewGuid():N}{ext}");
        try
        {
            await new RunningJob().Run(exe, [videoPath, "-i", fullSub, "-o", tmp], null, (line, _) => onLog?.Invoke(line), token);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(tmp) || new FileInfo(tmp).Length == 0)
                throw new IOException("ffsubsync did not produce a valid synchronized subtitle file.");
            File.Move(tmp, dest, overwrite: false);
            return dest;
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }

    private static TimeSpan TransformTime(TimeSpan original, double offsetMs, double scale)
    {
        var ms = original.TotalMilliseconds * scale + offsetMs;
        if (ms < 0) ms = 0;
        return TimeSpan.FromMilliseconds(Math.Round(ms));
    }

    private static string TransformSrtOrVtt(string content, bool isVtt, Func<TimeSpan, TimeSpan> mapper)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder(content.Length + 64);
        var sep = isVtt ? '.' : ',';

        for (int i = 0; i < lines.Length; i++)
        {
            var m = SrtTimeRegex.Match(lines[i].Trim());
            if (m.Success)
            {
                var start = mapper(ParseSrtTimestamp(m, "s"));
                var end = mapper(ParseSrtTimestamp(m, "e"));
                if (end <= start) end = start + TimeSpan.FromMilliseconds(100);
                var rest = m.Groups["rest"].Value;
                sb.Append($"{FormatSrtTime(start, sep)} --> {FormatSrtTime(end, sep)}{rest}");
            }
            else
            {
                sb.Append(lines[i]);
            }
            if (i < lines.Length - 1) sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string TransformAss(string content, Func<TimeSpan, TimeSpan> mapper)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder(content.Length + 64);
        for (int i = 0; i < lines.Length; i++)
        {
            var m = AssDialogueRegex.Match(lines[i]);
            if (m.Success)
            {
                var start = mapper(ParseAssTime(m.Groups["start"].Value));
                var end = mapper(ParseAssTime(m.Groups["end"].Value));
                if (end <= start) end = start + TimeSpan.FromMilliseconds(100);
                sb.Append(m.Groups[1].Value);
                sb.Append(FormatAssTime(start));
                sb.Append(',');
                sb.Append(FormatAssTime(end));
                sb.Append(m.Groups[2].Value);
            }
            else
            {
                sb.Append(lines[i]);
            }
            if (i < lines.Length - 1) sb.Append('\n');
        }
        return sb.ToString();
    }

    private static TimeSpan ParseSrtTimestamp(Match m, string prefix)
    {
        int h = int.Parse(m.Groups[prefix + "h"].Value, CultureInfo.InvariantCulture);
        int min = int.Parse(m.Groups[prefix + "m" + (prefix == "e" ? "2" : "")].Value, CultureInfo.InvariantCulture);
        int s = int.Parse(m.Groups[prefix + "s"].Value, CultureInfo.InvariantCulture);
        var msRaw = m.Groups[prefix + "ms"].Value.PadRight(3, '0');
        int ms = int.Parse(msRaw[..3], CultureInfo.InvariantCulture);
        return new TimeSpan(0, h, min, s, ms);
    }

    private static string FormatSrtTime(TimeSpan t, char msSep)
    {
        var totalHours = (int)t.TotalHours;
        return $"{totalHours:00}:{t.Minutes:00}:{t.Seconds:00}{msSep}{t.Milliseconds:000}";
    }

    private static TimeSpan ParseAssTime(string s)
    {
        var parts = s.Split(':', '.');
        int h = int.Parse(parts[0], CultureInfo.InvariantCulture);
        int min = int.Parse(parts[1], CultureInfo.InvariantCulture);
        int sec = int.Parse(parts[2], CultureInfo.InvariantCulture);
        int cs = int.Parse(parts[3], CultureInfo.InvariantCulture);
        return new TimeSpan(0, h, min, sec, cs * 10);
    }

    private static string FormatAssTime(TimeSpan t)
    {
        var h = (int)t.TotalHours;
        var cs = t.Milliseconds / 10;
        return $"{h}:{t.Minutes:00}:{t.Seconds:00}.{cs:00}";
    }
}
