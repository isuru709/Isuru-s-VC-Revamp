using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Isuru.VC.Core.Capabilities;

namespace Isuru.VC.Core.Ffmpeg;

/// <summary>
/// Performs real runtime validation of an explicit FFmpeg + FFprobe pair using synthetic media
/// in an isolated temp directory. Never resolves global PATH during staged candidate testing.
/// </summary>
public sealed class FfmpegValidationService
{
    public async Task<FfmpegValidationReport> ValidateInstallationAsync(
        string ffmpegPath,
        string ffprobePath,
        string sourceHint,
        bool isAppManaged = false,
        bool isCustom = false,
        Action<FfmpegOperationStage, string>? onStage = null,
        CancellationToken token = default)
    {
        var failed = new List<string>();
        var warnings = new List<string>();
        var verifiedCpu = new List<string>();
        var verifiedGpu = new List<string>();
        var now = DateTimeOffset.UtcNow;

        onStage?.Invoke(FfmpegOperationStage.TestingExecutable, "Inspecting FFmpeg and FFprobe executable pair…");
        var inst = await FfmpegInstallationService.InspectPairAsync(ffmpegPath, ffprobePath, sourceHint, isAppManaged, isCustom, token);

        bool ffVerOk = !string.IsNullOrWhiteSpace(inst.FfmpegVersion) && inst.FfmpegVersion != "unavailable";
        bool fpVerOk = !string.IsNullOrWhiteSpace(inst.FfprobeVersion) && inst.FfprobeVersion != "unavailable";
        bool pairOk = inst.IsValidPair;
        if (!pairOk)
        {
            failed.Add(inst.ValidationError ?? "Invalid FFmpeg/FFprobe installation pair.");
            return new FfmpegValidationReport(
                false, inst, ffVerOk, fpVerOk, false,
                false, false, false, false, false, false, false, false, false, false, false,
                verifiedCpu, verifiedGpu, failed, warnings, now);
        }

        // Check muxers, audio encoders, filters (libass/subtitles)
        var muxersRes = await RunProcessAsync(ffmpegPath, ["-hide_banner", "-muxers"], null, TimeSpan.FromSeconds(10), token);
        bool muxersOk = muxersRes.ExitCode == 0 &&
                        muxersRes.Stdout.Contains("matroska", StringComparison.OrdinalIgnoreCase) &&
                        muxersRes.Stdout.Contains("mp4", StringComparison.OrdinalIgnoreCase) &&
                        muxersRes.Stdout.Contains("mp3", StringComparison.OrdinalIgnoreCase);
        if (!muxersOk) failed.Add("Required muxers (mp4, matroska, mp3) missing.");

        var encRes = await RunProcessAsync(ffmpegPath, ["-hide_banner", "-encoders"], null, TimeSpan.FromSeconds(10), token);
        bool audioEncOk = encRes.ExitCode == 0 &&
                          encRes.Stdout.Contains("aac", StringComparison.OrdinalIgnoreCase) &&
                          encRes.Stdout.Contains("libmp3lame", StringComparison.OrdinalIgnoreCase);
        if (!audioEncOk) failed.Add("Required audio encoders (aac, libmp3lame) missing.");

        var filtersRes = await RunProcessAsync(ffmpegPath, ["-hide_banner", "-filters"], null, TimeSpan.FromSeconds(10), token);
        bool filtersOk = filtersRes.ExitCode == 0 &&
                         filtersRes.Stdout.Contains("scale", StringComparison.OrdinalIgnoreCase) &&
                         filtersRes.Stdout.Contains("subtitles", StringComparison.OrdinalIgnoreCase);
        if (!filtersOk) failed.Add("Required video filters (scale, subtitles/libass) missing.");

        var workDir = Path.Combine(Path.GetTempPath(), "isuru-ffmpeg-val-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        bool h264Ok = false, h265Ok = false, mp3Ok = false, burnInOk = false, mkvMuxOk = false, mp4MuxOk = false, progressOk = false, ffprobeInspectOk = false;

        var verifiedDeviceCaps = new List<DeviceEncoderCapabilityKey>();
        int verifiedLegacyPresets = 0;
        int totalLegacyPresets = 0;
        bool outputBitDepthVerified = false;
        string? bitDepthSummary = null;

        try
        {
            // Generate small synthetic source MP4 (video + audio) using the candidate itself
            onStage?.Invoke(FfmpegOperationStage.TestingCpuEncoders, "Testing CPU encoders (H.264 / H.265 / MP3) with synthetic media…");
            var srcMp4 = Path.Combine(workDir, "src.mp4");
            var genRes = await RunProcessAsync(ffmpegPath,
            [
                "-hide_banner", "-y",
                "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=1",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=1",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "24", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "96k",
                "-progress", "pipe:1", "-nostats",
                srcMp4
            ], workDir, TimeSpan.FromSeconds(25), token);

            h264Ok = genRes.ExitCode == 0 && File.Exists(srcMp4) && new FileInfo(srcMp4).Length > 0;
            progressOk = genRes.Stdout.Contains("out_time_us=", StringComparison.Ordinal) || genRes.Stdout.Contains("progress=end", StringComparison.Ordinal);
            if (h264Ok) verifiedCpu.Add("libx264");
            else failed.Add("Software H.264 (libx264) test encode failed.");
            if (!progressOk) warnings.Add("FFmpeg progress pipe output format differed from expected out_time_us=.");

            // Test FFprobe media inspection & real 8-bit output verification on synthetic file
            if (h264Ok)
            {
                var fpJson = await RunProcessAsync(ffprobePath,
                    ["-v", "error", "-print_format", "json", "-count_frames", "-show_format", "-show_streams", srcMp4],
                    workDir, TimeSpan.FromSeconds(10), token);
                ffprobeInspectOk = fpJson.ExitCode == 0 &&
                                   fpJson.Stdout.Contains("\"codec_type\": \"video\"", StringComparison.OrdinalIgnoreCase) &&
                                   fpJson.Stdout.Contains("\"codec_type\": \"audio\"", StringComparison.OrdinalIgnoreCase);
                if (!ffprobeInspectOk) failed.Add("FFprobe JSON inspection failed on synthetic video.");
                else
                {
                    var bd8 = EncoderCapabilityService.ParseFfprobeBitDepthInspection(fpJson.Stdout, 8);
                    outputBitDepthVerified = bd8.Ok;
                    bitDepthSummary = bd8.Ok
                        ? $"8-bit verified ({bd8.CodecName}/{bd8.PixelFormat})"
                        : bd8.Reason;
                    if (!bd8.Ok && !string.IsNullOrWhiteSpace(bd8.Reason))
                        warnings.Add("8-bit output inspection: " + bd8.Reason);
                }
            }

            // Test libx265 when compiled in
            if (encRes.Stdout.Contains("libx265", StringComparison.Ordinal))
            {
                var r265 = await RunProcessAsync(ffmpegPath,
                    ["-hide_banner", "-v", "error", "-f", "lavfi", "-i", "color=size=320x240:rate=25", "-frames:v", "3", "-c:v", "libx265", "-preset", "fast", "-crf", "25", "-pix_fmt", "yuv420p", "-f", "null", "-"],
                    workDir, TimeSpan.FromSeconds(20), token);
                h265Ok = r265.ExitCode == 0;
                if (h265Ok) verifiedCpu.Add("libx265");
                else warnings.Add("libx265 is compiled in but failed synthetic test.");
            }

            // Test MP3 extraction
            if (h264Ok)
            {
                var outMp3 = Path.Combine(workDir, "out.mp3");
                var rMp3 = await RunProcessAsync(ffmpegPath,
                    ["-hide_banner", "-v", "error", "-y", "-i", srcMp4, "-map", "0:a:0", "-vn", "-c:a", "libmp3lame", "-b:a", "128k", outMp3],
                    workDir, TimeSpan.FromSeconds(15), token);
                mp3Ok = rMp3.ExitCode == 0 && File.Exists(outMp3) && new FileInfo(outMp3).Length > 0;
                if (!mp3Ok) failed.Add("MP3 extraction (libmp3lame) test failed.");
            }

            // Test subtitle burn-in, MKV soft muxing, and MP4 mov_text muxing
            onStage?.Invoke(FfmpegOperationStage.TestingAppFunctionality, "Testing subtitle burn-in, MKV muxing, and MP4 muxing…");
            if (h264Ok)
            {
                var srtPath = Path.Combine(workDir, "subtitle.srt");
                File.WriteAllText(srtPath, "1\r\n00:00:00,000 --> 00:00:00,900\r\nTest subtitle • සිංහල\r\n", new UTF8Encoding(false));

                var burnOut = Path.Combine(workDir, "burn.mp4");
                var rBurn = await RunProcessAsync(ffmpegPath,
                    ["-hide_banner", "-v", "error", "-y", "-i", srcMp4, "-vf", "subtitles=subtitle.srt:charenc=UTF-8", "-c:v", "libx264", "-preset", "veryfast", "-crf", "24", "-pix_fmt", "yuv420p", "-c:a", "copy", burnOut],
                    workDir, TimeSpan.FromSeconds(25), token);
                burnInOk = rBurn.ExitCode == 0 && File.Exists(burnOut) && new FileInfo(burnOut).Length > 0;
                if (!burnInOk) failed.Add("Subtitle burn-in (libass) test failed.");

                var mkvOut = Path.Combine(workDir, "mux.mkv");
                var rMkv = await RunProcessAsync(ffmpegPath,
                    ["-hide_banner", "-v", "error", "-y", "-i", srcMp4, "-i", srtPath, "-map", "0:v:0", "-map", "0:a:0", "-map", "1:0", "-c", "copy", "-metadata:s:s:0", "language=eng", mkvOut],
                    workDir, TimeSpan.FromSeconds(15), token);
                mkvMuxOk = rMkv.ExitCode == 0 && File.Exists(mkvOut) && new FileInfo(mkvOut).Length > 0;
                if (!mkvMuxOk) failed.Add("Instant MKV subtitle muxing test failed.");

                var mp4Out = Path.Combine(workDir, "mux.mp4");
                var rMp4 = await RunProcessAsync(ffmpegPath,
                    ["-hide_banner", "-v", "error", "-y", "-i", srcMp4, "-i", srtPath, "-map", "0:v:0", "-map", "0:a:0", "-map", "1:0", "-c:v", "copy", "-c:a", "copy", "-c:s", "mov_text", mp4Out],
                    workDir, TimeSpan.FromSeconds(15), token);
                mp4MuxOk = rMp4.ExitCode == 0 && File.Exists(mp4Out) && new FileInfo(mp4Out).Length > 0;
                if (!mp4MuxOk) failed.Add("Instant MP4 mov_text subtitle muxing test failed.");
            }

            // Probe actual GPU & remaining CPU encoders using THIS explicit staged ffmpeg binary
            onStage?.Invoke(FfmpegOperationStage.TestingGpuEncoders, "Probing GPU & software encoders (per-device + ffprobe bit-depth) on candidate build…");
            var isolatedCapService = new EncoderCapabilityService(
                findFfmpeg: () => ffmpegPath,
                cachePath: Path.Combine(workDir, "probe-cache.json"));
            var capReport = await isolatedCapService.DetectAllAsync(forceRefresh: true, null, token);
            foreach (var cap in capReport.Capabilities)
            {
                if (cap.ModeResults is { Count: > 0 })
                {
                    foreach (var mr in cap.ModeResults.Where(m => m.ProfileMode == EncodingProfileMode.LegacyOriginal))
                    {
                        totalLegacyPresets++;
                        if (mr.Supported) verifiedLegacyPresets++;
                    }
                }

                if (!cap.IsUsable) continue;
                if (cap.Family == "cpu")
                {
                    if (!verifiedCpu.Contains(cap.EncoderId, StringComparer.Ordinal))
                        verifiedCpu.Add(cap.EncoderId);
                }
                else
                {
                    if (!verifiedGpu.Contains(cap.EncoderId, StringComparer.Ordinal))
                        verifiedGpu.Add(cap.EncoderId);

                    var devs = cap.UsableDevices is { Count: > 0 }
                        ? cap.UsableDevices
                        : [new UsableDeviceOption(cap.DeviceIdentifier ?? "auto", cap.DeviceName, cap.HardwareVendor, cap.Supports8Bit, cap.Supports10Bit, cap.Supports12Bit)];

                    foreach (var dev in devs)
                    {
                        if (dev.Supports8Bit)
                            verifiedDeviceCaps.Add(new DeviceEncoderCapabilityKey(dev.DeviceId, dev.Vendor, dev.DeviceName, cap.EncoderId, 8, cap.PreferredVerifiedProfile, true));
                        if (dev.Supports10Bit)
                            verifiedDeviceCaps.Add(new DeviceEncoderCapabilityKey(dev.DeviceId, dev.Vendor, dev.DeviceName, cap.EncoderId, 10, cap.PreferredVerifiedProfile, true));
                        if (dev.Supports12Bit)
                            verifiedDeviceCaps.Add(new DeviceEncoderCapabilityKey(dev.DeviceId, dev.Vendor, dev.DeviceName, cap.EncoderId, 12, cap.PreferredVerifiedProfile, true));
                    }
                }
            }

            var has10 = capReport.Capabilities.Any(c => c.IsUsable && c.Supports10Bit);
            var has12 = capReport.Capabilities.Any(c => c.IsUsable && c.Supports12Bit);
            if (outputBitDepthVerified)
                bitDepthSummary = $"ffprobe verified: 8-bit{(has10 ? ", 10-bit" : "")}{(has12 ? ", 12-bit" : "")}";
        }
        finally
        {
            if (Directory.Exists(workDir))
                try { Directory.Delete(workDir, true); } catch { }
        }

        var allVerified = verifiedCpu.Concat(verifiedGpu).Distinct(StringComparer.Ordinal).ToArray();
        var updatedInst = inst with { VerifiedWorkingEncoders = allVerified, VerifiedAt = DateTimeOffset.UtcNow };
        bool passed = failed.Count == 0 && pairOk && muxersOk && audioEncOk && filtersOk && h264Ok && mp3Ok && burnInOk && mkvMuxOk && mp4MuxOk && ffprobeInspectOk;

        return new FfmpegValidationReport(
            passed,
            updatedInst,
            ffVerOk, fpVerOk, pairOk,
            muxersOk, audioEncOk, filtersOk,
            h264Ok, h265Ok, mp3Ok, burnInOk, mkvMuxOk, mp4MuxOk, progressOk, ffprobeInspectOk,
            verifiedCpu, verifiedGpu, failed, warnings, DateTimeOffset.UtcNow,
            VerifiedDeviceCapabilities: verifiedDeviceCaps,
            VerifiedLegacyOriginalPresets: verifiedLegacyPresets,
            TotalLegacyOriginalPresets: totalLegacyPresets,
            OutputBitDepthVerified: outputBitDepthVerified,
            BitDepthVerificationSummary: bitDepthSummary);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string exePath, string[] args, string? cwd, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            var dir = Path.GetDirectoryName(exePath) ?? "";
            var ffCandidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            var fpCandidate = Path.Combine(dir, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
            using var p = new Process
            {
                StartInfo = Tools.StartInfo(
                    exePath, args, cwd,
                    explicitFfmpegPath: File.Exists(ffCandidate) ? ffCandidate : null,
                    explicitFfprobePath: File.Exists(fpCandidate) ? fpCandidate : null)
            };
            p.Start();
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var reg = cts.Token.Register(() => Tools.Kill(p));
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }
}
