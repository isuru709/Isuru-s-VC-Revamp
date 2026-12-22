using System.IO.Compression;
using System.Net;
using System.Text;
using Isuru.VC.Core;
using Isuru.VC.Core.Capabilities;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Player;
using Isuru.VC.Core.Subtitles;

namespace Isuru.VC.Checks;

public static class Stage2To12Tests
{
    private static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception("FAIL: " + msg);
        Console.WriteLine("PASS: " + msg);
    }

    private static void CheckThrows<TEx>(Action act, string msg) where TEx : Exception
    {
        try { act(); }
        catch (TEx) { Console.WriteLine("PASS: " + msg); return; }
        throw new Exception($"FAIL: Expected {typeof(TEx).Name}: {msg}");
    }

    private static async Task CheckThrowsAsync<TEx>(Func<Task> act, string msg) where TEx : Exception
    {
        try { await act(); }
        catch (TEx) { Console.WriteLine("PASS: " + msg); return; }
        throw new Exception($"FAIL: Expected {typeof(TEx).Name}: {msg}");
    }

    public static async Task RunUnitTestsAsync(string root)
    {
        await RunGpuCapabilityUnitTestsAsync(root);
        await RunSubtitleAndProviderUnitTestsAsync(root);
        await RunSyncAndPluginUnitTestsAsync(root);
    }

    private static async Task RunGpuCapabilityUnitTestsAsync(string root)
    {
        var allCompiled = EncodingPlan.AllEncoders.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var cpuOnlyEnv = new HardwareEnvironment("Linux", [], false, false, false, false, false, false, false, "cpu-only");
        var intelEnv = new HardwareEnvironment("Linux", [new("Intel", "Intel UHD 620", "0000:00:02.0", "/dev/dri/renderD128", "i915")], false, false, true, false, true, true, false, "intel-igpu");
        var amdEnv = new HardwareEnvironment("Windows", [new("AMD", "Radeon RX 6700 XT", "PCI\\VEN_1002", null, "24.1")], false, true, false, false, false, false, true, "amd-win");
        var nvEnv = new HardwareEnvironment("Windows", [new("NVIDIA", "RTX 3060", "PCI\\VEN_10DE", null, "560")], true, false, false, true, false, false, false, "nv-win");
        var hybridIntelAmd = new HardwareEnvironment("Linux", [new("Intel", "UHD 620", "0000:00:02.0", "/dev/dri/renderD128", "i915"), new("AMD", "Radeon 540X", "0000:03:00.0", "/dev/dri/renderD129", "amdgpu")], false, true, true, false, true, true, true, "hybrid-ia");
        var hybridIntelNv = new HardwareEnvironment("Windows", [new("Intel", "UHD 770", "PCI\\VEN_8086", null, "31.0"), new("NVIDIA", "RTX 4070", "PCI\\VEN_10DE", null, "560")], true, false, true, true, false, true, false, "hybrid-in");

        // 1. Missing FFmpeg -> zero usable encoders (never falls back to listing all 16)
        var missingSvc = new EncoderCapabilityService(findFfmpeg: () => null, detectHardware: _ => Task.FromResult(cpuOnlyEnv), cachePath: Path.Combine(root, "c1.json"));
        var missingRep = await missingSvc.DetectAllAsync(forceRefresh: true);
        Check(EncoderCapabilityService.FilterUsableEncoders(missingRep.Capabilities, "mp4").Count == 0, "GPU: Missing FFmpeg exposes 0 encoders");

        // 2. CPU-only system with FFmpeg compiled with unsupported hardware encoders
        var cpuSvc = new EncoderCapabilityService(
            findFfmpeg: () => "/usr/bin/ffmpeg",
            detectHardware: _ => Task.FromResult(cpuOnlyEnv),
            getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg 6.1"),
            listFfmpegEncoders: (_, _) => Task.FromResult(allCompiled),
            probeRunner: (_, args, _, _) =>
            {
                var enc = args[Array.IndexOf(args, "-c:v") + 1];
                var ok = enc is "libx264" or "libx265" or "libxvid";
                return Task.FromResult(ok ? (0, "", "", false) : (1, "", "No capable devices found", false));
            },
            cachePath: Path.Combine(root, "c2.json"));
        var cpuRep = await cpuSvc.DetectAllAsync(forceRefresh: true);
        var cpuUsable = EncoderCapabilityService.FilterUsableEncoders(cpuRep.Capabilities, "mp4");
        Check(cpuUsable.All(e => e.Family == "cpu") && cpuUsable.Count == 3, "GPU: CPU-only system hides all unverified hardware encoders");
        Check(cpuRep.Capabilities.Single(c => c.EncoderId == "h264_nvenc").Status == EncoderVerificationStatus.HardwareNotFound, "GPU: NVIDIA marked HardwareNotFound on CPU-only host");

        // 3. Intel iGPU: QSV runtime missing (MFX -9), VAAPI H.264 8-bit works, AV1 unsupported, 10-bit unsupported
        var intelSvc = new EncoderCapabilityService(
            findFfmpeg: () => "/usr/bin/ffmpeg",
            detectHardware: _ => Task.FromResult(intelEnv),
            getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg 6.1"),
            listFfmpegEncoders: (_, _) => Task.FromResult(allCompiled),
            probeRunner: (_, args, _, _) =>
            {
                var enc = args[Array.IndexOf(args, "-c:v") + 1];
                if (enc.EndsWith("_qsv")) return Task.FromResult((1, "", "Error creating a MFX session: -9", false));
                if (enc == "h264_vaapi") return Task.FromResult((0, "", "", false));
                if (enc == "hevc_vaapi" && args.Any(a => a.Contains("p010le"))) return Task.FromResult((1, "", "No usable encoding entrypoint found for profile VAProfileHEVCMain10", false));
                if (enc == "hevc_vaapi") return Task.FromResult((0, "", "", false));
                if (enc == "av1_vaapi") return Task.FromResult((1, "", "No usable encoding profile found", false));
                if (enc == "libx264") return Task.FromResult((0, "", "", false));
                return Task.FromResult((1, "", "Unsupported", false));
            },
            cachePath: Path.Combine(root, "c3.json"));
        var intelRep = await intelSvc.DetectAllAsync(forceRefresh: true);
        Check(intelRep.Capabilities.Single(c => c.EncoderId == "h264_qsv").Status == EncoderVerificationStatus.DriverOrRuntimeUnavailable, "GPU: Missing Intel MFX runtime classified DriverOrRuntimeUnavailable");
        Check(intelRep.Capabilities.Single(c => c.EncoderId == "av1_vaapi").Status == EncoderVerificationStatus.UnsupportedCodec, "GPU: Unsupported AV1 classified UnsupportedCodec");
        var hevcVa = intelRep.Capabilities.Single(c => c.EncoderId == "hevc_vaapi");
        Check(hevcVa.Supports8Bit && !hevcVa.Supports10Bit, "GPU: 8-bit and 10-bit probed separately (HEVC VAAPI 8-bit only)");
        Check(!EncoderCapabilityService.FilterUsableEncoders(intelRep.Capabilities, "mp4", require10Bit: true).Any(e => e.Id == "hevc_vaapi"), "GPU: 10-bit filter excludes 8-bit-only encoder");

        // 4. AMD GPU (Windows AMF) + Timeout handling
        var amdSvc = new EncoderCapabilityService(
            findFfmpeg: () => "ffmpeg.exe",
            detectHardware: _ => Task.FromResult(amdEnv),
            getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg 7.1"),
            listFfmpegEncoders: (_, _) => Task.FromResult(allCompiled),
            probeRunner: (_, args, _, _) =>
            {
                var enc = args[Array.IndexOf(args, "-c:v") + 1];
                if (enc == "av1_amf") return Task.FromResult((-1, "", "Probe timed out.", true));
                if (enc is "h264_amf" or "hevc_amf" or "libx264") return Task.FromResult((0, "", "", false));
                return Task.FromResult((1, "", "Unsupported", false));
            },
            cachePath: Path.Combine(root, "c4.json"));
        var amdRep = await amdSvc.DetectAllAsync(forceRefresh: true);
        Check(amdRep.Capabilities.Single(c => c.EncoderId == "h264_amf").IsUsable && amdRep.Capabilities.Single(c => c.EncoderId == "av1_amf").Status == EncoderVerificationStatus.TimedOut, "GPU: AMD AMF available & timeout classified TimedOut");

        // 5. NVIDIA GPU + Hybrid Intel/AMD + Hybrid Intel/NVIDIA + Cache validation
        var nvSvc = new EncoderCapabilityService(
            findFfmpeg: () => "ffmpeg.exe",
            detectHardware: _ => Task.FromResult(nvEnv),
            getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg 7.1"),
            listFfmpegEncoders: (_, _) => Task.FromResult(allCompiled),
            probeRunner: (_, args, _, _) =>
            {
                var enc = args[Array.IndexOf(args, "-c:v") + 1];
                if (enc is "h264_nvenc" or "hevc_nvenc" or "libx264") return Task.FromResult((0, "", "", false));
                return Task.FromResult((1, "", "No capable devices", false));
            },
            cachePath: Path.Combine(root, "c5.json"));
        var nvRep = await nvSvc.DetectAllAsync(forceRefresh: false);
        Check(!nvRep.FromCache && nvRep.RecommendedEncoderId == "hevc_nvenc", "GPU: NVIDIA fresh probe recommends hevc_nvenc");
        var nvCached = await nvSvc.DetectAllAsync(forceRefresh: false);
        Check(nvCached.FromCache && nvCached.RecommendedEncoderId == "hevc_nvenc", "GPU: Cache reused when FFmpeg/version/GPU signature match");

        var hybridIaSvc = new EncoderCapabilityService(
            findFfmpeg: () => "/usr/bin/ffmpeg",
            detectHardware: _ => Task.FromResult(hybridIntelAmd),
            getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg 6.1"),
            listFfmpegEncoders: (_, _) => Task.FromResult(allCompiled),
            probeRunner: (_, args, _, _) =>
            {
                var enc = args[Array.IndexOf(args, "-c:v") + 1];
                var devIdx = Array.IndexOf(args, "-vaapi_device");
                var dev = devIdx >= 0 ? args[devIdx + 1] : null;
                if (enc == "h264_vaapi" && dev == "/dev/dri/renderD128") return Task.FromResult((0, "", "", false));
                if (enc == "hevc_vaapi" && dev == "/dev/dri/renderD129") return Task.FromResult((0, "", "", false));
                if (enc == "libx264") return Task.FromResult((0, "", "", false));
                return Task.FromResult((1, "", "No usable encoding entrypoint", false));
            },
            cachePath: Path.Combine(root, "c6.json"));
        var hybridIaRep = await hybridIaSvc.DetectAllAsync(forceRefresh: true);
        Check(hybridIaRep.Capabilities.Single(c => c.EncoderId == "h264_vaapi").DeviceIdentifier == "/dev/dri/renderD128" &&
              hybridIaRep.Capabilities.Single(c => c.EncoderId == "hevc_vaapi").DeviceIdentifier == "/dev/dri/renderD129",
              "GPU: Intel+AMD hybrid maps each VAAPI codec to its verified render node");

        var hybridInSvc = new EncoderCapabilityService(
            findFfmpeg: () => "ffmpeg.exe",
            detectHardware: _ => Task.FromResult(hybridIntelNv),
            getFfmpegVersion: (_, _) => Task.FromResult("ffmpeg 7.1"),
            listFfmpegEncoders: (_, _) => Task.FromResult(allCompiled),
            probeRunner: (_, args, _, _) =>
            {
                var enc = args[Array.IndexOf(args, "-c:v") + 1];
                return Task.FromResult(enc is "h264_nvenc" or "h264_qsv" or "libx264" ? (0, "", "", false) : (1, "", "Unsupported", false));
            },
            cachePath: Path.Combine(root, "c7.json"));
        var hybridInRep = await hybridInSvc.DetectAllAsync(forceRefresh: true);
        Check(hybridInRep.Capabilities.Single(c => c.EncoderId == "h264_nvenc").IsUsable &&
              hybridInRep.Capabilities.Single(c => c.EncoderId == "h264_qsv").IsUsable,
              "GPU: Intel+NVIDIA hybrid verifies both vendors independently");
    }

    private static async Task RunSubtitleAndProviderUnitTestsAsync(string root)
    {
        // Filename parsing: movies, TV episodes, Unicode/Sinhala, avoiding year-vs-episode confusion
        var m1 = MediaMetadataService.ParseFilename("Inception.2010.1080p.BluRay.x264-SPARKS.mkv");
        Check(m1.Title == "Inception" && m1.Year == 2010 && m1.Resolution == "1080p" && m1.Source == "BluRay" && m1.ReleaseGroup == "SPARKS" && !m1.IsEpisode, "Subtitles: Movie filename parsing");

        var tv1 = MediaMetadataService.ParseFilename("Breaking.Bad.S02E04.720p.WEB-DL-NTb.mkv");
        Check(tv1.Title == "Breaking Bad" && tv1.Season == 2 && tv1.Episode == 4 && tv1.Year == null && tv1.IsEpisode, "Subtitles: TV S02E04 parsing (no false year)");

        var tv2 = MediaMetadataService.ParseFilename("1917.2019.2160p.WEB-DL.mkv");
        Check(tv2.Title == "1917" && tv2.Year == 2019 && tv2.Resolution == "2160p", "Subtitles: Movie starting with year ('1917') parsed accurately");

        var siName = MediaMetadataService.ParseFilename("සිංහල චිත්‍රපටය (2024) 1080p.mkv");
        Check(siName.Title.Contains("සිංහල") && siName.Year == 2024, "Subtitles: Sinhala Unicode filename parsed cleanly");

        // Exact OpenSubtitles 64-bit moviehash
        var hashFile = Path.Combine(root, "moviehash.bin");
        var data = new byte[131072]; // 128 KiB (all 0x01)
        Array.Fill(data, (byte)0x01);
        File.WriteAllBytes(hashFile, data);
        var hash = MediaMetadataService.ComputeOpenSubtitlesHash(hashFile);
        // 131072 + 16384 * 0x0101010101010101UL
        ulong expectedHash = unchecked((ulong)data.Length + 16384UL * 0x0101010101010101UL);
        Check(hash == expectedHash.ToString("x16"), $"Subtitles: OpenSubtitles 64-bit moviehash exact ({hash})");

        // Language mapping
        Check(SubtitleLanguage.FindByCode("si").Code3 == "sin" && SubtitleLanguage.FindByCode("si").SubDlCode == "SI", "Subtitles: Sinhala language mapping (si/sin/SI)");
        Check(SubtitleLanguage.FindByCode("eng").Code2 == "en", "Subtitles: 3-letter to 2-letter language mapping");

        // Mocked OpenSubtitles & SubDL responses + 401 auth failure + 429 rate limit + empty results
        var osJson = """
        {
          "data": [
            {
              "attributes": {
                "language": "en",
                "release": "Inception.2010.1080p.BluRay.x264-SPARKS",
                "fps": 23.976,
                "ratings": 9.2,
                "download_count": 42000,
                "hearing_impaired": false,
                "foreign_parts_only": false,
                "moviehash_match": true,
                "feature_details": { "imdb_id": 1375666, "tmdb_id": 27205 },
                "files": [{ "file_id": 998877, "file_name": "Inception.2010.1080p.BluRay.x264-SPARKS.srt" }]
              }
            },
            {
              "attributes": {
                "language": "si",
                "release": "Inception.2010.WEBRip",
                "fps": 25.0,
                "ratings": 7.5,
                "download_count": 1200,
                "hearing_impaired": false,
                "foreign_parts_only": false,
                "moviehash_match": false,
                "files": [{ "file_id": 112233, "file_name": "Inception.si.srt" }]
              }
            }
          ]
        }
        """;

        var subdlJson = """
        {
          "status": true,
          "subtitles": [
            {
              "sd_id": 55,
              "release_name": "Inception.2010.1080p.BluRay.x264-SPARKS",
              "name": "Inception.2010.1080p.BluRay.x264-SPARKS.srt",
              "lang": "EN",
              "hi": false,
              "url": "/subtitle/55-1.zip"
            }
          ]
        }
        """;

        var mockOs = new OpenSubtitlesProvider(() => "test-key", handler: new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(osJson) }));
        var mockSubDl = new SubDlProvider(() => "test-key", handler: new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(subdlJson) }));
        var searchSvc = new SubtitleSearchService([mockOs, mockSubDl]);
        var q = new SubtitleQuery(Title: "Inception", Year: 2010, MovieHash: hash, ImdbId: "tt1375666", ReleaseName: "Inception.2010.1080p.BluRay.x264-SPARKS", Fps: 23.976, Languages: ["en", "si"]);
        var outcome = await searchSvc.SearchAsync(q);
        Check(outcome.Results.Count == 2, "Subtitles: Deduplicated identical OpenSubtitles + SubDL release");
        Check(outcome.Results[0].Confidence == MatchConfidence.Exact && outcome.Results[0].ProviderName.Contains("OpenSubtitles") && outcome.Results[0].ProviderName.Contains("SubDL"), "Subtitles: Moviehash match ranked Exact and preserves merged provider info");
        Check(outcome.Results[1].Confidence != MatchConfidence.Exact, "Subtitles: Title-only match never labeled Exact");

        // Auth failure (401), rate limit (429), empty result
        var authFailOs = new OpenSubtitlesProvider(() => "bad", handler: new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        await CheckThrowsAsync<InvalidOperationException>(() => authFailOs.SearchAsync(q), "Subtitles: OpenSubtitles HTTP 401 surfaces clear error");

        var rateLimitSubDl = new SubDlProvider(() => "k", handler: new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        await CheckThrowsAsync<InvalidOperationException>(() => rateLimitSubDl.SearchAsync(q), "Subtitles: SubDL HTTP 429 surfaces rate-limit error");

        var emptyOs = new OpenSubtitlesProvider(() => "k", handler: new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") }));
        Check((await emptyOs.SearchAsync(q)).Count == 0, "Subtitles: Empty search response handled cleanly");

        // Safe ZIP extraction: reject zip-slip and executable files; accept Sinhala SRT & ASS preserving formatting
        var badSlipZip = BuildZip(("../../evil.srt", Encoding.UTF8.GetBytes("bad")));
        CheckThrows<InvalidOperationException>(() => SubtitleDownloadService.ExtractBestSubtitleFromZip(badSlipZip), "Subtitles: Rejects zip-slip path traversal archive");

        var badExeZip = BuildZip(("payload.exe", new byte[] { 0x4D, 0x5A }), ("movie.srt", Encoding.UTF8.GetBytes("1\n00:00:01,000 --> 00:00:02,000\nHi\n")));
        CheckThrows<InvalidOperationException>(() => SubtitleDownloadService.ExtractBestSubtitleFromZip(badExeZip), "Subtitles: Rejects archive containing executable");

        var sinhalaAss = "[Script Info]\nTitle: සිංහල\n[Events]\nDialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,{\\b1}ආයුබෝවන්{\\b0}\n";
        var goodZip = BuildZip(("movie.si.ass", Encoding.UTF8.GetBytes(sinhalaAss)));
        var dlSvc = new SubtitleDownloadService();
        var savedAss = dlSvc.SaveSubtitlePayload(goodZip, "pack.zip", outcome.Results[1], root, Path.Combine(root, "Film.mkv"));
        var savedContent = File.ReadAllText(savedAss, Encoding.UTF8);
        Check(savedAss.EndsWith("Film.si.ass") && savedContent.Contains("{\\b1}ආයුබෝවන්{\\b0}"), "Subtitles: ZIP extracted safely with Sinhala UTF-8 & ASS formatting preserved");

        // SecretStore does not write to AppSettings
        var secretStore = new SecretStore(Path.Combine(root, "creds.dat"));
        secretStore.Set("opensubtitles_api_key", "super-secret-key-999");
        Check(secretStore.Get("opensubtitles_api_key") == "super-secret-key-999", "SecretStore round-trip works");
    }

    private static async Task RunSyncAndPluginUnitTestsAsync(string root)
    {
        // Subtitle synchronization: positive/negative offset clamping, FPS 23.976->25, two-point sync
        var sampleSrt = "1\n00:00:01,000 --> 00:00:03,000\nLine one\n\n2\n00:01:00,000 --> 00:01:02,000\nLine two\n";
        var shiftedNeg = SubtitleSyncService.ShiftAndScale(sampleSrt, ".srt", offsetMs: -2500);
        var cuesNeg = SubtitleSyncService.ParseSrtOrVtt(shiftedNeg);
        Check(cuesNeg[0].Start == TimeSpan.Zero && cuesNeg[0].End > cuesNeg[0].Start, "Sync: Negative shift clamps at 00:00:00,000 with non-reversed interval");
        Check(Math.Abs(cuesNeg[1].Start.TotalMilliseconds - 57500) < 5, "Sync: Millisecond shift accurate");

        var fpsConv = SubtitleSyncService.ConvertFps(sampleSrt, ".srt", 23.976, 25.0);
        var cuesFps = SubtitleSyncService.ParseSrtOrVtt(fpsConv);
        Check(cuesFps[1].Start < TimeSpan.FromSeconds(60) && cuesFps[1].Start > TimeSpan.FromSeconds(57), "Sync: 23.976->25 FPS conversion scales timestamps accurately");

        var twoPt = SubtitleSyncService.TwoPointSync(sampleSrt, ".srt", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(62));
        var cues2Pt = SubtitleSyncService.ParseSrtOrVtt(twoPt);
        Check(Math.Abs(cues2Pt[0].Start.TotalSeconds - 2.0) < 0.05 && Math.Abs(cues2Pt[1].Start.TotalSeconds - 62.0) < 0.05, "Sync: Two-point linear synchronization accurate");

        var origSyncFile = Path.Combine(root, "orig_sub.srt");
        File.WriteAllText(origSyncFile, sampleSrt);
        var newSyncFile = SubtitleSyncService.SaveAdjustedSubtitle(origSyncFile, shiftedNeg);
        Check(newSyncFile != origSyncFile && File.ReadAllText(origSyncFile) == sampleSrt, "Sync: Original subtitle file remains untouched");

        // Managed mpv config + uosc installation, disable fallback, and rollback on broken update
        var mpvDir = Path.Combine(root, "mpv-managed");
        var cfgSvc = new MpvConfigurationService(mpvDir);
        var pluginMgr = new MpvPluginManager(cfgSvc);

        // Before uosc install -> built-in OSC stays enabled
        cfgSvc.WriteManagedConfig(new MpvPlaybackSettings(EnableUosc: true));
        var confBefore = File.ReadAllText(Path.Combine(mpvDir, "mpv.conf"));
        var inputConf = File.ReadAllText(Path.Combine(mpvDir, "input.conf"));
        Check(confBefore.Contains("osc=yes") && inputConf.Contains("DEL ignore"), "Player: Fallback to built-in OSC when uosc absent & delete shortcuts disabled");

        // Install valid uosc archive v1
        var uoscV1 = BuildZip(("scripts/uosc/main.lua", Encoding.UTF8.GetBytes("-- uosc v1")), ("fonts/uosc_icons.otf", new byte[] { 1, 2, 3 }));
        var installed = pluginMgr.InstallUoscFromArchiveBytes(uoscV1, "5.13.0", "test-v1");
        Check(installed.Enabled && cfgSvc.IsUoscInstalledAndActive(), "Player: uosc staged install activates cleanly");
        cfgSvc.WriteManagedConfig(new MpvPlaybackSettings(EnableUosc: true));
        Check(File.ReadAllText(Path.Combine(mpvDir, "mpv.conf")).Contains("osc=no"), "Player: Built-in OSC disabled only when uosc is installed & enabled");

        // Failed update with invalid archive -> rolls back and preserves v1!
        var brokenUosc = BuildZip(("scripts/uosc/readme.txt", Encoding.UTF8.GetBytes("missing main.lua")));
        CheckThrows<InvalidOperationException>(() => pluginMgr.InstallUoscFromArchiveBytes(brokenUosc, "5.14.0-bad", "test-bad"), "Player: Broken uosc archive rejected");
        Check(File.ReadAllText(Path.Combine(mpvDir, "scripts", "uosc", "main.lua")).Contains("uosc v1"), "Player: Failed plugin update rolls back cleanly to previous version");

        // Disable uosc -> mpv falls back to built-in OSC
        pluginMgr.SetPluginEnabled(MpvPluginManager.UoscId, false);
        cfgSvc.WriteManagedConfig(new MpvPlaybackSettings(EnableUosc: true));
        Check(File.ReadAllText(Path.Combine(mpvDir, "mpv.conf")).Contains("osc=yes"), "Player: Disabling uosc cleanly restores built-in OSC fallback");

        // Managed mpv args include --config-dir, --input-ipc-server, --slang, and cookies only for URLs
        var cookieFile = Path.Combine(root, "c.txt");
        File.WriteAllText(cookieFile, "# Netscape\n");
        var webArgs = cfgSvc.BuildManagedMpvArgs("https://example.org/v", new MpvPlaybackSettings(), cookieFile, "/usr/bin/yt-dlp", "/tmp/test.sock");
        Check(webArgs.Any(a => a.StartsWith("--config-dir=")) && webArgs.Contains("--input-ipc-server=/tmp/test.sock") && webArgs.Any(a => a.StartsWith("--ytdl-raw-options-append=cookies=")), "Player: Managed mpv args wire config-dir, IPC socket, and web cookies");

        // DependencyUpdateService blocks mpv update when player is running
        var depSvc = new DependencyUpdateService(cfgSvc, pluginMgr);
        var (okUpd, updMsg) = await depSvc.CheckMpvUpdateAsync(isPlayerRunning: true);
        Check(!okUpd && updMsg.Contains("Close the active mpv", StringComparison.OrdinalIgnoreCase), "Deps: mpv update check blocked while player session active");
        await Task.CompletedTask;
    }

    public static async Task RunMediaIntegrationTestsAsync(string root, string sampleVideoPath, CancellationToken token)
    {
        // 1. Real host hardware & encoder capability probe + cache verification
        var capSvc = new EncoderCapabilityService(cachePath: Path.Combine(root, "host-gpu-cache.json"));
        var rep1 = await capSvc.DetectAllAsync(forceRefresh: true, token: token);
        Check(rep1.Capabilities.Any(c => c.EncoderId == "libx264" && c.IsUsable), "Real Host GPU Probe: libx264 verified usable");
        Check(rep1.Capabilities.Single(c => c.EncoderId == "h264_nvenc").IsUsable == false || rep1.Environment.HasNvidiaGpu, "Real Host GPU Probe: NVIDIA NVENC only usable when NVIDIA GPU present");
        var rep2 = await capSvc.DetectAllAsync(forceRefresh: false, token: token);
        Check(rep2.FromCache, "Real Host GPU Probe: Cache hit on identical FFmpeg/GPU signature");

        // 2. Real Instant MKV soft-subtitle merge (2 languages: English + Sinhala UTF-8, chapters + metadata preserved, zero video re-encode)
        var muxSvc = new SubtitleMuxService();
        var metaIn = Path.Combine(root, "chaptered_input.mkv");
        var ffMeta = Path.Combine(root, "ffmeta.txt");
        File.WriteAllText(ffMeta, ";FFMETADATA1\ntitle=Test Movie Title\n\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1000\ntitle=Intro\n\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=1000\nEND=2000\ntitle=Main\n");
        await new RunningJob().Run(Tools.Require("ffmpeg"),
            ["-hide_banner", "-loglevel", "error", "-i", sampleVideoPath, "-i", ffMeta, "-map_metadata", "1", "-map_chapters", "1", "-c", "copy", metaIn],
            root, (_, _) => { }, token);

        var enSrt = Path.Combine(root, "english.srt");
        var siSrt = Path.Combine(root, "sinhala.srt");
        File.WriteAllText(enSrt, "1\n00:00:00,100 --> 00:00:01,500\nHello world\n", new UTF8Encoding(false));
        File.WriteAllText(siSrt, "1\n00:00:00,100 --> 00:00:01,500\nආයුබෝවන් ලෝකය\n", new UTF8Encoding(false));

        var mkvOutDir = Path.Combine(root, "mux_mkv");
        var mkvRes = await muxSvc.MuxAsync(new SubtitleMuxRequest(
            metaIn, mkvOutDir, SubtitleMuxMode.InstantMkvSoft,
            [
                new ExternalSubtitleTrack(enSrt, "eng", "English", IsDefault: true),
                new ExternalSubtitleTrack(siSrt, "sin", "Sinhala", IsDefault: false)
            ]), token: token);

        var mkvProbe = await MediaMetadataService.InspectAsync(mkvRes.OutputPath, token);
        Check(mkvProbe.VideoStreams.Count == 1 && mkvProbe.AudioStreams.Count == 1 && mkvProbe.SubtitleStreams.Count == 2 && mkvProbe.ChapterCount == 2,
            $"Real MKV Instant Merge: preserved 1V/1A/2 chapters + added 2 soft subtitles (en+si)");
        Check(mkvProbe.SubtitleStreams.Any(s => s.Language == "sin") && mkvProbe.SubtitleStreams.Any(s => s.Language == "eng"),
            "Real MKV Instant Merge: FFprobe confirmed eng + sin language tags");

        // 3. Real Instant MP4 soft-subtitle merge (mov_text, stream-copy H.264/AAC)
        var mp4OutDir = Path.Combine(root, "mux_mp4");
        var mp4Res = await muxSvc.MuxAsync(new SubtitleMuxRequest(
            sampleVideoPath, mp4OutDir, SubtitleMuxMode.InstantMp4Soft,
            [new ExternalSubtitleTrack(enSrt, "eng", "English", IsDefault: true)]), token: token);
        var mp4Probe = await MediaMetadataService.InspectAsync(mp4Res.OutputPath, token);
        Check(mp4Probe.VideoStreams.Count == 1 && mp4Probe.AudioStreams.Count == 1 && mp4Probe.SubtitleStreams.Count == 1 && mp4Probe.SubtitleStreams[0].CodecName == "mov_text",
            "Real MP4 Instant Merge: preserved video/audio + wrote mov_text subtitle");

        // 4. Real Live mpv JSON IPC test (no playback restart when adding subtitle + delay + stale-media guard + cleanup)
        if (Tools.Find("mpv") != null)
        {
            var ipcCfg = new MpvConfigurationService(Path.Combine(root, "mpv-ipc-cfg"));
            using var ctrl = new MpvController();
            await ctrl.LaunchAsync(
                sampleVideoPath, ipcCfg,
                new MpvPlaybackSettings(Fullscreen: false, HardwareDecoding: false, UseManagedConfig: true, EnableUosc: false),
                extraPreArgs: ["--vo=null", "--ao=null", "--loop-file=inf", "--no-terminal"],
                token: token);

            Check(ctrl.IsRunning, "Live mpv IPC: headless mpv launched");
            var pidBefore = await ctrl.SendCommandAsync(["get_property", "pid"], token: token);
            Check(pidBefore.Success, "Live mpv IPC: responded to get_property pid over private local socket");

            var tracksBefore = await ctrl.GetSubtitleTracksAsync(token);
            var added = await ctrl.AddExternalSubtitleAsync(enSrt, "English", "en", token);
            Check(added, "Live mpv IPC: sub-add succeeded live");

            var tracksAfter = await ctrl.GetSubtitleTracksAsync(token);
            var pidAfter = await ctrl.SendCommandAsync(["get_property", "pid"], token: token);
            Check(tracksAfter.Count == tracksBefore.Count + 1 && pidBefore.Data.ToString() == pidAfter.Data.ToString(),
                "Live mpv IPC: external subtitle applied live without restarting mpv");

            Check(await ctrl.SetSubtitleDelayAsync(0.5, token) && Math.Abs(await ctrl.GetSubtitleDelayAsync(token) - 0.5) < 0.05,
                "Live mpv IPC: sub-delay adjusted live (+0.5s)");

            var (appliedStale, staleMsg) = await ctrl.ApplySubtitleIfMediaMatchesAsync(Path.Combine(root, "different_video.mp4"), siSrt, "Sinhala", "si", token);
            Check(!appliedStale && staleMsg.Contains("changed", StringComparison.OrdinalIgnoreCase),
                "Live mpv IPC: stale-media guard prevented applying subtitle to mismatched active video");

            var ep = ctrl.IpcEndpoint;
            ctrl.Stop();
            await Task.Delay(150, token);
            Check(!ctrl.IsRunning && (string.IsNullOrEmpty(ep) || !File.Exists(ep)), "Live mpv IPC: stopped cleanly and removed private socket");
        }
        else
        {
            Console.WriteLine("SKIP: mpv not installed for live IPC test");
        }
    }

    private static byte[] BuildZip(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var s = entry.Open();
                s.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
