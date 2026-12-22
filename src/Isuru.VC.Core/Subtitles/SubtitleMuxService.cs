using System.Globalization;

namespace Isuru.VC.Core.Subtitles;

public sealed class SubtitleMuxService
{
    private static readonly HashSet<string> Mp4CompatibleVideoCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "h264", "hevc", "h265", "mpeg4", "av1", "vp9", "mjpeg"
    };

    private static readonly HashSet<string> Mp4CompatibleAudioCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "mp3", "ac3", "eac3", "alac", "opus", "flac", "mp2"
    };

    public static Mp4CompatibilityPlan AnalyzeMp4Compatibility(SubtitleMuxRequest request, MediaInspectionResult inspection)
    {
        var omitted = new List<string>();
        var lossy = new List<string>();
        var warnings = new List<string>();

        var badVideo = inspection.VideoStreams.FirstOrDefault(v => !Mp4CompatibleVideoCodecs.Contains(v.CodecName));
        var badAudio = inspection.AudioStreams.FirstOrDefault(a => !Mp4CompatibleAudioCodecs.Contains(a.CodecName));
        bool canCopyVA = badVideo == null && badAudio == null;
        if (badVideo != null) warnings.Add($"Video codec '{badVideo.CodecName}' cannot be stream-copied into MP4.");
        if (badAudio != null) warnings.Add($"Audio codec '{badAudio.CodecName}' cannot be stream-copied into MP4.");

        foreach (var sub in request.ExternalSubtitles)
        {
            var ext = Path.GetExtension(sub.FilePath).ToLowerInvariant();
            if (ext is ".ass" or ".ssa")
                lossy.Add($"External '{Path.GetFileName(sub.FilePath)}' ({ext.ToUpperInvariant()} styling will be flattened to MP4 mov_text)");
            else if (ext is ".sup" or ".idx" or ".sub")
                omitted.Add($"External bitmap subtitle '{Path.GetFileName(sub.FilePath)}' cannot be muxed into MP4");
        }

        var selectedExisting = request.KeepExistingSubtitleIndices != null
            ? inspection.SubtitleStreams.Where(s => request.KeepExistingSubtitleIndices.Contains(s.Index)).ToList()
            : inspection.SubtitleStreams.ToList();

        foreach (var s in selectedExisting)
        {
            if (s.CodecName is "ass" or "ssa")
                lossy.Add($"Embedded track #{s.Index} ({s.CodecName}, {s.Language ?? "und"}) will lose ASS/SSA styling in MP4 mov_text");
            else if (s.CodecName is not ("mov_text" or "subrip" or "srt" or "webvtt"))
                omitted.Add($"Embedded non-text subtitle track #{s.Index} ({s.CodecName}, {s.Language ?? "und"}) will be omitted in MP4");
        }

        if (inspection.AttachmentStreams.Count > 0)
            omitted.Add($"{inspection.AttachmentStreams.Count} embedded font/attachment stream(s) will be omitted in MP4");

        bool requiresConfirm = omitted.Count > 0 || lossy.Count > 0;
        var rec = requiresConfirm || !canCopyVA
            ? "Use Instant MKV soft merge to preserve all video/audio codecs, ASS/SSA styling, bitmap subtitles, and font attachments without loss."
            : "Fully compatible with lossless MP4 mov_text soft merge.";

        return new Mp4CompatibilityPlan(canCopyVA, requiresConfirm, omitted, lossy, warnings, rec);
    }

    public async Task<SubtitleMuxResult> MuxAsync(
        SubtitleMuxRequest request,
        Action<double>? onProgress = null,
        Action<string>? onLog = null,
        CancellationToken token = default)
    {
        if (!File.Exists(request.InputVideoPath))
            throw new FileNotFoundException("Input video file not found.", request.InputVideoPath);
        if (request.ExternalSubtitles.Count == 0 && request.Mode != SubtitleMuxMode.InstantMkvSoft)
            throw new ArgumentException("Select at least one external subtitle track to merge.");

        foreach (var sub in request.ExternalSubtitles)
        {
            if (!File.Exists(sub.FilePath))
                throw new FileNotFoundException("External subtitle file not found.", sub.FilePath);
        }

        var pinnedInstall = Tools.GetActiveFfmpegInstallation();
        var inspection = await MediaMetadataService.InspectAsync(request.InputVideoPath, token);
        if (inspection.VideoStreams.Count == 0)
            throw new InvalidOperationException("Input file does not contain a video stream.");

        var fullFolder = Path.GetFullPath(request.OutputFolder);
        Directory.CreateDirectory(fullFolder);

        var warnings = new List<string>();
        int expectedKeptSubs = 0;

        if (request.Mode == SubtitleMuxMode.InstantMp4Soft)
        {
            var mp4Plan = AnalyzeMp4Compatibility(request, inspection);
            if (!mp4Plan.CanStreamCopyVideoAndAudio)
                throw new InvalidOperationException(string.Join(" ", mp4Plan.Warnings) + " " + mp4Plan.Recommendation);
            if (mp4Plan.RequiresConfirmation && !request.ConfirmLossyMp4Changes)
            {
                var details = string.Join("; ", mp4Plan.LossyConversions.Concat(mp4Plan.OmittedTracks));
                throw new InvalidOperationException(
                    $"MP4 confirmation required before lossy conversion or track omission: {details}. {mp4Plan.Recommendation}");
            }
            warnings.AddRange(mp4Plan.LossyConversions);
            warnings.AddRange(mp4Plan.OmittedTracks);
            expectedKeptSubs = (request.KeepExistingSubtitleIndices != null
                ? inspection.SubtitleStreams.Where(s => request.KeepExistingSubtitleIndices.Contains(s.Index))
                : inspection.SubtitleStreams)
                .Count(s => s.CodecName is "mov_text" or "subrip" or "srt" or "ass" or "ssa" or "webvtt");
        }
        else if (request.Mode == SubtitleMuxMode.InstantMkvSoft)
        {
            expectedKeptSubs = request.KeepExistingSubtitleIndices != null
                ? inspection.SubtitleStreams.Count(s => request.KeepExistingSubtitleIndices.Contains(s.Index))
                : inspection.SubtitleStreams.Count;
        }

        var targetExt = request.Mode switch
        {
            SubtitleMuxMode.InstantMkvSoft => "mkv",
            SubtitleMuxMode.InstantMp4Soft => "mp4",
            SubtitleMuxMode.PermanentBurnIn => request.BurnInOptions?.Format is { } fmt && fmt != "mp3" ? fmt : "mp4",
            _ => "mkv"
        };

        var defaultStem = string.IsNullOrWhiteSpace(request.CustomOutputName)
            ? Path.GetFileNameWithoutExtension(request.InputVideoPath) + (request.Mode == SubtitleMuxMode.PermanentBurnIn ? " burned" : " subbed")
            : request.CustomOutputName;

        var destPath = EncodingPlan.SafeOutput(request.InputVideoPath, fullFolder, targetExt, defaultStem);
        var tempPath = Path.Combine(fullFolder, $".isuru-vc-mux-{Guid.NewGuid():N}.{targetExt}");
        var workDir = Path.Combine(Path.GetTempPath(), "isuru-vc-mux-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            string[] ffmpegArgs;
            if (request.Mode == SubtitleMuxMode.PermanentBurnIn)
            {
                ffmpegArgs = await BuildBurnInArgsAsync(request, tempPath, workDir, warnings, token);
            }
            else if (request.Mode == SubtitleMuxMode.InstantMp4Soft)
            {
                ffmpegArgs = BuildMp4SoftMuxArgs(request, inspection, tempPath, workDir, warnings);
            }
            else
            {
                ffmpegArgs = BuildMkvSoftMuxArgs(request, inspection, tempPath, workDir, warnings);
            }

            var ffmpeg = pinnedInstall?.FfmpegPath ?? Tools.Require("ffmpeg");
            var job = new RunningJob();
            var duration = inspection.DurationSeconds;

            await job.Run(ffmpeg, ffmpegArgs, workDir, (line, isErr) =>
            {
                if (isErr)
                {
                    onLog?.Invoke(line);
                    return;
                }
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && duration > 0 &&
                    long.TryParse(line[12..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                {
                    onProgress?.Invoke(Math.Clamp(us / 1_000_000d / duration * 100d, 0, 99.5));
                }
            }, token);

            token.ThrowIfCancellationRequested();

            if (!File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
                throw new IOException("FFmpeg produced an empty or missing output file.");

            // Comprehensive post-mux verification against the expected stream mapping plan
            var verified = await MediaMetadataService.InspectAsync(tempPath, token);
            VerifyMuxOutputPlan(request, inspection, verified, expectedKeptSubs, warnings);

            if (File.Exists(destPath))
                destPath = EncodingPlan.SafeOutput(request.InputVideoPath, fullFolder, targetExt, defaultStem);

            File.Move(tempPath, destPath, overwrite: false);
            tempPath = "";
            onProgress?.Invoke(100);

            return new SubtitleMuxResult(
                destPath,
                request.Mode,
                verified.VideoStreams.Count,
                verified.AudioStreams.Count,
                verified.SubtitleStreams.Count,
                warnings,
                verified.ChapterCount,
                verified.AttachmentStreams.Count);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                try { File.Delete(tempPath); } catch { }
            if (Directory.Exists(workDir))
                try { Directory.Delete(workDir, true); } catch { }
        }
    }

    private static void VerifyMuxOutputPlan(
        SubtitleMuxRequest request,
        MediaInspectionResult source,
        MediaInspectionResult output,
        int expectedKeptSubs,
        List<string> warnings)
    {
        if (output.VideoStreams.Count == 0)
            throw new IOException("Verification failed: output contains no video stream.");

        if (request.Mode is SubtitleMuxMode.InstantMkvSoft or SubtitleMuxMode.InstantMp4Soft)
        {
            if (output.VideoStreams.Count != source.VideoStreams.Count)
                throw new IOException($"Verification failed: expected {source.VideoStreams.Count} video track(s), found {output.VideoStreams.Count}.");
            if (output.AudioStreams.Count != source.AudioStreams.Count)
                throw new IOException($"Verification failed: expected {source.AudioStreams.Count} audio track(s), found {output.AudioStreams.Count}.");

            // Confirm lossless stream copy (video & audio codecs unchanged)
            for (int i = 0; i < source.VideoStreams.Count; i++)
            {
                if (!string.Equals(source.VideoStreams[i].CodecName, output.VideoStreams[i].CodecName, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Verification failed: video track #{i} codec changed from '{source.VideoStreams[i].CodecName}' to '{output.VideoStreams[i].CodecName}' during instant merge.");
            }
            for (int i = 0; i < source.AudioStreams.Count; i++)
            {
                if (!string.Equals(source.AudioStreams[i].CodecName, output.AudioStreams[i].CodecName, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Verification failed: audio track #{i} codec changed from '{source.AudioStreams[i].CodecName}' to '{output.AudioStreams[i].CodecName}' during instant merge.");
            }

            int expectedTotalSubs = expectedKeptSubs + request.ExternalSubtitles.Count;
            if (output.SubtitleStreams.Count != expectedTotalSubs)
                throw new IOException($"Verification failed: expected {expectedTotalSubs} subtitle track(s) ({expectedKeptSubs} kept + {request.ExternalSubtitles.Count} added), found {output.SubtitleStreams.Count}.");

            // Verify newly appended subtitle metadata & dispositions
            for (int i = 0; i < request.ExternalSubtitles.Count; i++)
            {
                var spec = request.ExternalSubtitles[i];
                var actual = output.SubtitleStreams[expectedKeptSubs + i];
                var expectedLang = SubtitleLanguage.FindByCode(spec.LanguageCode3).Code3;
                if (!string.Equals(actual.Language, expectedLang, StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"Subtitle track #{expectedKeptSubs + i} language tag reported as '{actual.Language ?? "und"}' instead of '{expectedLang}'.");
                if (request.Mode == SubtitleMuxMode.InstantMp4Soft && !string.Equals(actual.CodecName, "mov_text", StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Verification failed: MP4 subtitle track codec is '{actual.CodecName}' instead of mov_text.");
                if (request.Mode == SubtitleMuxMode.InstantMkvSoft && spec.IsDefault && !actual.IsDefault)
                    warnings.Add($"Subtitle track '{spec.Title}' default disposition was not reported as active.");
                if (request.Mode == SubtitleMuxMode.InstantMkvSoft && spec.IsForced && !actual.IsForced)
                    warnings.Add($"Subtitle track '{spec.Title}' forced disposition was not reported as active.");
            }

            if (request.Mode == SubtitleMuxMode.InstantMkvSoft)
            {
                if (output.AttachmentStreams.Count != source.AttachmentStreams.Count)
                    throw new IOException($"Verification failed: expected {source.AttachmentStreams.Count} attachment stream(s), found {output.AttachmentStreams.Count}.");
                if (source.ChapterCount > 0 && output.ChapterCount < source.ChapterCount)
                    throw new IOException($"Verification failed: expected {source.ChapterCount} chapter(s), found {output.ChapterCount}.");
            }
        }

        if (source.DurationSeconds > 0 && output.DurationSeconds > 0 &&
            Math.Abs(output.DurationSeconds - source.DurationSeconds) > Math.Max(3.0, source.DurationSeconds * 0.05))
        {
            warnings.Add($"Output duration ({output.DurationSeconds:F1}s) differs noticeably from source ({source.DurationSeconds:F1}s).");
        }
    }

    public static string[] BuildMkvSoftMuxArgs(
        SubtitleMuxRequest request,
        MediaInspectionResult inspection,
        string outputPath,
        string workDir,
        List<string> warnings)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-n", "-i", request.InputVideoPath };

        var normalizedExternalPaths = new List<string>();
        for (int i = 0; i < request.ExternalSubtitles.Count; i++)
        {
            var ext = Path.GetExtension(request.ExternalSubtitles[i].FilePath).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext)) ext = ".srt";
            var staged = Path.Combine(workDir, $"ext_{i}{ext}");
            var text = SubtitleDownloadService.DecodeSubtitleSafely(File.ReadAllBytes(request.ExternalSubtitles[i].FilePath));
            File.WriteAllText(staged, text, new System.Text.UTF8Encoding(false));
            normalizedExternalPaths.Add(staged);
            args.AddRange(["-i", staged]);
        }

        // Explicit FFprobe-based stream mapping preserving video, audio, attachments, metadata, and chapters.
        foreach (var v in inspection.VideoStreams) args.AddRange(["-map", $"0:{v.Index}"]);
        foreach (var a in inspection.AudioStreams) args.AddRange(["-map", $"0:{a.Index}"]);

        var keepExisting = request.KeepExistingSubtitleIndices != null
            ? inspection.SubtitleStreams.Where(s => request.KeepExistingSubtitleIndices.Contains(s.Index)).ToList()
            : inspection.SubtitleStreams.ToList();

        foreach (var s in keepExisting) args.AddRange(["-map", $"0:{s.Index}"]);
        foreach (var att in inspection.AttachmentStreams) args.AddRange(["-map", $"0:{att.Index}"]);

        for (int i = 0; i < normalizedExternalPaths.Count; i++)
            args.AddRange(["-map", $"{i + 1}:0"]);

        args.AddRange(["-map_metadata", "0", "-map_chapters", "0", "-c", "copy"]);

        // Configure metadata & disposition for newly appended external subtitle streams
        int outSubIdx = keepExisting.Count;
        bool anyNewDefault = request.ExternalSubtitles.Any(x => x.IsDefault);
        if (anyNewDefault)
        {
            for (int j = 0; j < keepExisting.Count; j++)
                args.AddRange([$" -disposition:s:{j}".Trim(), "0"]);
        }

        for (int i = 0; i < request.ExternalSubtitles.Count; i++)
        {
            var spec = request.ExternalSubtitles[i];
            var lang3 = SubtitleLanguage.FindByCode(spec.LanguageCode3).Code3;
            args.AddRange([$"-metadata:s:s:{outSubIdx}", $"language={lang3}"]);
            if (!string.IsNullOrWhiteSpace(spec.Title))
                args.AddRange([$"-metadata:s:s:{outSubIdx}", $"title={spec.Title.Trim()}"]);

            var dispParts = new List<string>();
            if (spec.IsDefault) dispParts.Add("default");
            if (spec.IsForced) dispParts.Add("forced");
            args.AddRange([$"-disposition:s:{outSubIdx}", dispParts.Count > 0 ? string.Join('+', dispParts) : "0"]);
            outSubIdx++;
        }

        args.AddRange(["-progress", "pipe:1", "-nostats", outputPath]);
        return args.ToArray();
    }

    public static string[] BuildMp4SoftMuxArgs(
        SubtitleMuxRequest request,
        MediaInspectionResult inspection,
        string outputPath,
        string workDir,
        List<string> warnings)
    {
        // Validate MP4 stream-copy compatibility instead of silently re-encoding video.
        var unsupportedVideo = inspection.VideoStreams.FirstOrDefault(v => !Mp4CompatibleVideoCodecs.Contains(v.CodecName));
        if (unsupportedVideo != null)
            throw new InvalidOperationException($"Video codec '{unsupportedVideo.CodecName}' cannot be stream-copied into MP4 without re-encoding. Use Instant MKV soft merge instead.");

        var unsupportedAudio = inspection.AudioStreams.FirstOrDefault(a => !Mp4CompatibleAudioCodecs.Contains(a.CodecName));
        if (unsupportedAudio != null)
            throw new InvalidOperationException($"Audio codec '{unsupportedAudio.CodecName}' cannot be stream-copied into MP4 without re-encoding. Use Instant MKV soft merge instead.");

        var args = new List<string> { "-hide_banner", "-nostdin", "-n", "-i", request.InputVideoPath };

        for (int i = 0; i < request.ExternalSubtitles.Count; i++)
        {
            var src = request.ExternalSubtitles[i].FilePath;
            var ext = Path.GetExtension(src).ToLowerInvariant();
            if (ext is ".ass" or ".ssa")
                warnings.Add($"'{Path.GetFileName(src)}' uses {ext.ToUpperInvariant()} styling which MP4 mov_text cannot fully preserve. Use MKV to keep full ASS styling.");
            if (ext is ".sup" or ".idx" or ".sub")
                throw new InvalidOperationException($"Bitmap/image subtitle '{Path.GetFileName(src)}' is not compatible with MP4 mov_text. Use Instant MKV soft merge instead.");

            var staged = Path.Combine(workDir, $"ext_{i}{(string.IsNullOrEmpty(ext) ? ".srt" : ext)}");
            var text = SubtitleDownloadService.DecodeSubtitleSafely(File.ReadAllBytes(src));
            File.WriteAllText(staged, text, new System.Text.UTF8Encoding(false));
            args.AddRange(["-i", staged]);
        }

        foreach (var v in inspection.VideoStreams) args.AddRange(["-map", $"0:{v.Index}"]);
        foreach (var a in inspection.AudioStreams) args.AddRange(["-map", $"0:{a.Index}"]);

        // Keep only text-based existing subtitles that can convert to mov_text
        var keepExisting = (request.KeepExistingSubtitleIndices != null
            ? inspection.SubtitleStreams.Where(s => request.KeepExistingSubtitleIndices.Contains(s.Index))
            : inspection.SubtitleStreams)
            .Where(s => s.CodecName is "mov_text" or "subrip" or "srt" or "ass" or "ssa" or "webvtt")
            .ToList();

        if (keepExisting.Count < inspection.SubtitleStreams.Count && request.KeepExistingSubtitleIndices == null)
            warnings.Add("Some non-text embedded subtitle tracks were omitted because MP4 only supports mov_text subtitles. Use MKV to preserve all tracks.");

        foreach (var s in keepExisting) args.AddRange(["-map", $"0:{s.Index}"]);
        for (int i = 0; i < request.ExternalSubtitles.Count; i++)
            args.AddRange(["-map", $"{i + 1}:0"]);

        args.AddRange(["-map_metadata", "0", "-map_chapters", "0", "-c:v", "copy", "-c:a", "copy", "-c:s", "mov_text", "-movflags", "+faststart"]);

        int outSubIdx = keepExisting.Count;
        for (int i = 0; i < request.ExternalSubtitles.Count; i++)
        {
            var spec = request.ExternalSubtitles[i];
            var lang3 = SubtitleLanguage.FindByCode(spec.LanguageCode3).Code3;
            args.AddRange([$"-metadata:s:s:{outSubIdx}", $"language={lang3}"]);
            if (!string.IsNullOrWhiteSpace(spec.Title))
                args.AddRange([$"-metadata:s:s:{outSubIdx}", $"title={spec.Title.Trim()}"]);
            var dispParts = new List<string>();
            if (spec.IsDefault) dispParts.Add("default");
            if (spec.IsForced) dispParts.Add("forced");
            args.AddRange([$"-disposition:s:{outSubIdx}", dispParts.Count > 0 ? string.Join('+', dispParts) : "0"]);
            outSubIdx++;
        }

        args.AddRange(["-progress", "pipe:1", "-nostats", outputPath]);
        return args.ToArray();
    }

    private static async Task<string[]> BuildBurnInArgsAsync(
        SubtitleMuxRequest request,
        string outputPath,
        string workDir,
        List<string> warnings,
        CancellationToken token)
    {
        if (request.ExternalSubtitles.Count > 1)
            warnings.Add("Permanent burn-in renders only the first selected subtitle track into the video pixels.");

        var opts = request.BurnInOptions
            ?? new ConversionOptions("mp4", EncodingPlan.Encoders[1], Mode.Compress, EncodingPlan.Resolutions[0], request.ExternalSubtitles[0].FilePath);

        if (opts.Format == "mp3")
            opts = opts with { Format = "mp4" };

        var subFile = request.ExternalSubtitles[0].FilePath;
        EncodingPlan.PrepareSubtitleFile(subFile, Path.Combine(workDir, "subtitle.srt"));

        // Re-verify the chosen encoder & profile before running burn-in so preflight matches actual conversion.
        var plan = await Tools.ProbeAndResolveOptionsAsync(opts, token);
        opts = plan.ResolvedOptions;
        if (!string.IsNullOrWhiteSpace(plan.FallbackNote))
            warnings.Add(plan.FallbackNote);

        return EncodingPlan.Build(request.InputVideoPath, outputPath, opts, hasSubtitle: true);
    }
}
