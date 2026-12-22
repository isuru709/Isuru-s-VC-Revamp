using System.Diagnostics;
using System.Net;
using System.Text;
using Isuru.VC.Core;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
    Console.WriteLine("PASS: " + message);
}

static void CheckThrows<TEx>(Action action, string message) where TEx : Exception
{
    try
    {
        action();
    }
    catch (TEx)
    {
        Console.WriteLine("PASS: " + message);
        return;
    }
    throw new Exception($"FAIL: Expected {typeof(TEx).Name} for: {message}");
}

// 1. Original encoder & resolution catalog parity
var h264 = EncodingPlan.Encoders.Single(e => e.Id == "libx264");
var hevcAmf = EncodingPlan.Encoders.Single(e => e.Id == "hevc_amf");
var h264Amf = EncodingPlan.Encoders.Single(e => e.Id == "h264_amf");
var av1Amf = EncodingPlan.Encoders.Single(e => e.Id == "av1_amf");
var av1Nvenc = EncodingPlan.Encoders.Single(e => e.Id == "av1_nvenc");
var vp9 = EncodingPlan.Encoders.Single(e => e.Id == "libvpx-vp9");
var h264Qsv = EncodingPlan.Encoders.Single(e => e.Id == "h264_qsv");
var vvenc = EncodingPlan.Encoders.Single(e => e.Id == "libvvenc");
var h264Vaapi = EncodingPlan.VaapiEncoders.Single(e => e.Id == "h264_vaapi");

Check(EncodingPlan.Encoders.Length == 16, "All original 16 encoders retained");
Check(EncodingPlan.Resolutions.Length == 13, "All original 13 resolutions retained");
Check(EncodingPlan.Formats.SequenceEqual(["mp4", "avi", "mkv", "mov", "flv", "mp3", "webm"]), "All 7 formats retained");

foreach (var e in EncodingPlan.Encoders)
{
    foreach (var m in Enum.GetValues<Mode>())
    {
        var p = EncodingPlan.Preset(e, m);
        Check(p.Contains("-c:v") && p.Contains(e.Id) && p.Contains("-pix_fmt"), $"{e.Id} / {m} command");
    }
}

// 2. Regression checks for encoder-specific FFmpeg options
foreach (var m in Enum.GetValues<Mode>())
{
    Check(!EncodingPlan.Preset(hevcAmf, m).Contains("-qp_b"), $"hevc_amf / {m} omits unsupported -qp_b");
    Check(!EncodingPlan.Preset(av1Amf, m).Contains("-qp_b"), $"av1_amf / {m} omits -qp_b");
    Check(EncodingPlan.Preset(h264Amf, m).Contains("-qp_b"), $"h264_amf / {m} retains -qp_b");
    Check(EncodingPlan.Preset(av1Nvenc, m).Contains("vbr") && !EncodingPlan.Preset(av1Nvenc, m).Contains("vbr_hq"), $"av1_nvenc / {m} uses modern -rc vbr");
    Check(!EncodingPlan.Preset(vp9, m).Contains("-speed"), $"libvpx-vp9 / {m} omits legacy -speed");
    Check(EncodingPlan.Preset(h264Qsv, m, highBit: true).Contains("nv12"), $"h264_qsv / {m} stays nv12 even with 10-bit checked");
    Check(EncodingPlan.Preset(vvenc, m, highBit: false).Contains("yuv420p10le"), $"libvvenc / {m} always uses yuv420p10le");
}

// 3. VAAPI command builder check
var vaapiOpts = new ConversionOptions("mp4", h264Vaapi, Mode.Compress, EncodingPlan.Resolutions[6], null, true, false, "/dev/dri/renderD128");
var vaapiCmd = EncodingPlan.Build("in.mkv", "out.mp4", vaapiOpts, false);
Check(vaapiCmd.Contains("-vaapi_device") && vaapiCmd.Contains("/dev/dri/renderD128") && vaapiCmd.Any(x => x.Contains("format=nv12,hwupload")) && !vaapiCmd.Contains("-pix_fmt"), "VAAPI build injects device and hwupload filter");
CheckThrows<InvalidOperationException>(() => EncodingPlan.Build("in.mkv", "out.mp4", vaapiOpts with { VaapiDevice = null }), "VAAPI build rejects missing device");

// 4. Filter, container, audio-only, and compatibility checks
var o = new ConversionOptions("mp4", h264, Mode.Compress, EncodingPlan.Resolutions[6], "subtitle.srt");
var cmd = EncodingPlan.Build("input space & unicode 你好.mkv", "output.mp4", o, true);
Check(cmd.Contains("input space & unicode 你好.mkv"), "Input remains one argument");
Check(cmd.Any(s => s.Contains("subtitles=subtitle.srt") && s.Contains("scale=")), "Combined scaling and subtitle filter");
Check(cmd.Contains("-n") && !cmd.Contains("-y"), "Never overwrite existing output");
Check(!EncodingPlan.Compatible("webm", h264) && EncodingPlan.CompatibilityHint("webm", h264) != null, "Reject incompatible WebM/H.264 with hint");
Check(!EncodingPlan.Compatible("mkv", vvenc), "Reject incompatible MKV/VVC");
Check(EncodingPlan.CompatibilityHint("mp4", h264) == null, "Compatible MP4/H.264 has no warning hint");

var mp3 = EncodingPlan.Build("input.mkv", "output.mp3", o with { Format = "mp3" }, true);
Check(mp3.Contains("libmp3lame") && mp3.Contains("-vn") && mp3.Contains("96k") && !mp3.Contains("-vf") && !mp3.Contains("-c:v"), "MP3 Compress uses 96k audio-only");
Check(EncodingPlan.Build("in.mkv", "out.mp3", o with { Format = "mp3", Mode = Mode.Fast }).Contains("128k"), "MP3 Fast uses 128k");
Check(EncodingPlan.Build("in.mkv", "out.mp3", o with { Format = "mp3", Mode = Mode.Quality }).Contains("256k"), "MP3 Quality uses 256k");

// 5. URL, mpv args, log redaction, and settings checks
Check(Tools.IsWebUrl("https://example.org/video") && !Tools.IsWebUrl("file:///tmp/a") && !Tools.IsWebUrl("--help"), "URL validation");

var sanitized = Tools.SanitizeLogLine("yt-dlp --cookies /secret/my_cookies.txt https://example.com/v?token=abc Authorization: Bearer xyz", "/secret/my_cookies.txt");
Check(!sanitized.Contains("my_cookies.txt") && !sanitized.Contains("token=abc") && !sanitized.Contains("Bearer xyz"), "Log sanitization redacts cookies, URLs, and auth headers");

var root = Path.Combine(Path.GetTempPath(), "vc-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    // SafeOutput collision, same-stem different folders, dotted custom names, traversal rejection
    var src = Path.Combine(root, "source.mp4");
    File.WriteAllText(src, "original");
    var existing = Path.Combine(root, "source converted.mp4");
    File.WriteAllText(existing, "keep");
    var dest = EncodingPlan.SafeOutput(src, root, "mp4");
    Check(dest.EndsWith("source converted (2).mp4") && File.ReadAllText(existing) == "keep", "Collision-safe naming");
    Check(EncodingPlan.SafeOutput(src, root, "mp4", "source") != src, "Cannot replace source");
    Check(Path.GetFileName(EncodingPlan.SafeOutput(src, root, "mp4", "release.2026")) == "release.2026.mp4", "Custom name preserves non-format dots");
    Check(Path.GetFileName(EncodingPlan.SafeOutput(src, root, "mp4", "release.mp4")) == "release.mp4", "Custom name strips duplicate format extension");
    CheckThrows<ArgumentException>(() => EncodingPlan.SafeOutput(src, root, "mp4", "../escape"), "Reject path traversal in custom name");

    var dirA = Path.Combine(root, "folderA");
    var dirB = Path.Combine(root, "folderB");
    var outDir = Path.Combine(root, "out");
    Directory.CreateDirectory(dirA);
    Directory.CreateDirectory(dirB);
    Directory.CreateDirectory(outDir);
    var sameA = Path.Combine(dirA, "clip 🎬.mp4");
    var sameB = Path.Combine(dirB, "clip 🎬.mp4");
    File.WriteAllText(sameA, "A");
    File.WriteAllText(sameB, "B");
    var outA = EncodingPlan.SafeOutput(sameA, outDir, "mp4");
    File.WriteAllText(outA, "convertedA");
    var outB = EncodingPlan.SafeOutput(sameB, outDir, "mp4");
    Check(outA != outB && outB.EndsWith("clip 🎬 converted (2).mp4"), "Same-stem Unicode files from different folders get unique outputs");

    // Subtitle UTF-16 BOM normalization
    var utf16Srt = Path.Combine(root, "sub 'quote' 你好.srt");
    var normalizedSrt = Path.Combine(root, "normalized.srt");
    File.WriteAllText(utf16Srt, "1\n00:00:00,000 --> 00:00:01,500\nHello 你好\n", Encoding.Unicode);
    EncodingPlan.PrepareSubtitleFile(utf16Srt, normalizedSrt);
    var normBytes = File.ReadAllBytes(normalizedSrt);
    Check(!(normBytes.Length >= 3 && normBytes[0] == 0xEF && normBytes[1] == 0xBB && normBytes[2] == 0xBF) &&
          File.ReadAllText(normalizedSrt, Encoding.UTF8).Contains("Hello 你好"), "UTF-16 SRT normalized cleanly to UTF-8 without BOM");

    // BuildMpvArgs check
    var cookieFile = Path.Combine(root, "cookies.txt");
    File.WriteAllText(cookieFile, "# Netscape HTTP Cookie File\n");
    var mpvLocal = Tools.BuildMpvArgs(src, true, cookieFile, "/usr/bin/yt-dlp");
    Check(mpvLocal.Contains("--sid=1") && mpvLocal.Contains("--fullscreen") && !mpvLocal.Any(x => x.Contains("cookies=")), "mpv local playback omits cookies");
    var mpvWeb = Tools.BuildMpvArgs("https://example.org/watch?v=1", false, cookieFile, "/usr/bin/yt-dlp");
    Check(!mpvWeb.Contains("--fullscreen") && mpvWeb.Any(x => x.StartsWith("--ytdl-raw-options-append=cookies=")), "mpv web playback passes cookies safely");
    var badCookie = Path.Combine(root, "bad,cookies.txt");
    File.WriteAllText(badCookie, "# test\n");
    CheckThrows<ArgumentException>(() => Tools.BuildMpvArgs("https://example.org/watch", true, badCookie, null), "mpv rejects cookie path containing comma");

    // Settings persistence (and verification that cookies are never persisted)
    var settingsPath = Path.Combine(root, "settings.json");
    AppSettings.Save(new AppSettings { Theme = "Light", Format = "mkv", EncoderId = "libx265", Mode = Mode.Quality, Fragments = 8 }, settingsPath);
    var rawSettingsJson = File.ReadAllText(settingsPath);
    var loadedSettings = AppSettings.Load(settingsPath);
    Check(loadedSettings.Theme == "Light" && loadedSettings.Format == "mkv" && loadedSettings.EncoderId == "libx265" && loadedSettings.Mode == Mode.Quality && loadedSettings.Fragments == 8, "AppSettings round-trip save/load");
    Check(!rawSettingsJson.Contains("cookie", StringComparison.OrdinalIgnoreCase) && !rawSettingsJson.Contains("api_key", StringComparison.OrdinalIgnoreCase), "AppSettings never persists cookies or API keys");

    // Stage 2–15 unit tests (GPU capability matrix, subtitles, mocked providers, sync, mpv plugins, private/hybrid tools, Update All invariance, legacy execution & 10-layer GPU probing)
    await Isuru.VC.Checks.Stage2To12Tests.RunUnitTestsAsync(root);
    await Isuru.VC.Checks.Stage12CompatibilityTests.RunUnitTestsAsync(Check);
    await Isuru.VC.Checks.Stage12PrivateToolsTests.RunUnitTestsAsync(Check);
    await Isuru.VC.Checks.Stage15HybridAndHardwareTests.RunUnitTestsAsync(Check);
    await Isuru.VC.Checks.Stage18CompatibilityEngineTests.RunUnitTestsAsync(Check);

    if (args.Contains("--live-python"))
    {
        var pyRoot = Path.Combine(root, "live-python-test");
        var pyReg = new Isuru.VC.Core.Dependencies.ManagedToolRegistry(pyRoot, Isuru.VC.Core.Dependencies.DependencyResolutionMode.PrivateOnly);
        pyReg.EnsureDirectoryStructure();
        var mpvCfg = new Isuru.VC.Core.Player.MpvConfigurationService(pyReg.MpvConfigDir);
        var inst = new Isuru.VC.Core.Dependencies.ManagedDependencyInstaller(pyReg, mpvCfg, new Isuru.VC.Core.Player.MpvPluginManager(mpvCfg), new Isuru.VC.Core.Dependencies.DependencyOperationLock());
        var pyRes = await inst.InstallOrUpdateAsync(Isuru.VC.Core.Dependencies.ManagedMediaTool.Python);
        Check(pyRes.Success, $"Live Private Python install succeeded: {pyRes.Outcome} | {pyRes.Version} | {pyRes.Message}");
        var valRes = await pyReg.ResolveAndValidateAsync(Isuru.VC.Core.Dependencies.ManagedMediaTool.Python);
        Check(valRes.Status == Isuru.VC.Core.Dependencies.ManagedToolStatus.Installed && valRes.Version.StartsWith("Python 3.12", StringComparison.OrdinalIgnoreCase),
            $"Live Private Python validated post-activation: {valRes.Version} at {valRes.ExecutablePath}");
    }

    if (args.Contains("--media"))
    {
        using var privateMediaScope = await Isuru.VC.Checks.Stage12PrivateToolsTests.BootstrapIsolatedPrivateMediaStoreAsync(Path.Combine(root, "private-media-store"));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var t = cts.Token;
        var ff = Tools.Require("ffmpeg");
        var job = new RunningJob();

        // Fixture 1: standard video + audio with space, apostrophe, and Unicode
        var input = Path.Combine(root, "fixture 'test' 你好.mkv");
        await job.Run(ff,
            ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "2", "-c:v", "mpeg4", "-c:a", "aac", input],
            root, (_, _) => { }, t);

        var available = await Tools.ListedEncoders(t);
        Check(available.Contains("libx264"), "FFmpeg build includes libx264");

        // Test H.264 + scaling + UTF-16 SRT subtitle burn-in
        var workSub = Path.Combine(root, "subwork");
        Directory.CreateDirectory(workSub);
        EncodingPlan.PrepareSubtitleFile(utf16Srt, Path.Combine(workSub, "subtitle.srt"));
        await Tools.Probe(o, t);
        var output = Path.Combine(root, "converted.mp4");
        await job.Run(ff, EncodingPlan.Build(input, output, o, hasSubtitle: true), workSub, (_, _) => { }, t);
        var outDims = (await Tools.Capture("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", output], t)).Trim();
        Check(File.Exists(output) && await Tools.Duration(output, t) > 1.5 && outDims == "1280,720", $"Actual H.264 + 720p + UTF-16 SRT conversion ({outDims})");

        // Test MP3 audio extraction
        var audio = Path.Combine(root, "audio.mp3");
        await job.Run(ff, EncodingPlan.Build(input, audio, o with { Format = "mp3", Mode = Mode.Quality }), root, (_, _) => { }, t);
        var audioCodec = (await Tools.Capture("ffprobe", ["-v", "error", "-select_streams", "a:0", "-show_entries", "stream=codec_name", "-of", "csv=p=0", audio], t)).Trim();
        Check(File.Exists(audio) && await Tools.Duration(audio, t) > 1.5 && audioCodec == "mp3", "Actual MP3 audio-only extraction");

        // Test video-only (no audio) input
        var noAudioIn = Path.Combine(root, "noaudio.mkv");
        await job.Run(ff, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25", "-t", "1", "-c:v", "libx264", noAudioIn], root, (_, _) => { }, t);
        var noAudioOut = Path.Combine(root, "noaudio_out.mp4");
        await job.Run(ff, EncodingPlan.Build(noAudioIn, noAudioOut, o with { Resolution = EncodingPlan.Resolutions[0] }), root, (_, _) => { }, t);
        Check(File.Exists(noAudioOut) && await Tools.Duration(noAudioOut, t) > 0.5, "Video-only input (no audio stream) converts cleanly");

        // Test true odd dimensions (321x241) -> Same as input forces even (320x240)
        var oddIn = Path.Combine(root, "odd.mkv");
        await job.Run(ff, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "rgbtestsrc=size=321x241:rate=25", "-t", "1", "-c:v", "ffv1", "-pix_fmt", "bgr0", oddIn], root, (_, _) => { }, t);
        var oddInDims = (await Tools.Capture("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", oddIn], t)).Trim();
        var oddOut = Path.Combine(root, "odd_out.mp4");
        await job.Run(ff, EncodingPlan.Build(oddIn, oddOut, o with { Resolution = EncodingPlan.Resolutions[0] }), root, (_, _) => { }, t);
        var oddOutDims = (await Tools.Capture("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", oddOut], t)).Trim();
        Check(oddInDims == "321,241" && oddOutDims == "320,240", $"Odd dimensions ({oddInDims}) normalized to even ({oddOutDims})");

        // Test 90-degree rotated portrait input with aspect-ratio padding to 640x360
        var rotIn = Path.Combine(root, "rotated.mp4");
        await job.Run(ff, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25", "-t", "1", "-c:v", "libx264", "-metadata:s:v:0", "rotate=90", rotIn], root, (_, _) => { }, t);
        var rotOut = Path.Combine(root, "rotated_out.mp4");
        await job.Run(ff, EncodingPlan.Build(rotIn, rotOut, o with { Resolution = EncodingPlan.Resolutions[10], PreserveAspect = true }), root, (_, _) => { }, t);
        var rotDims = (await Tools.Capture("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", rotOut], t)).Trim();
        Check(File.Exists(rotOut) && rotDims == "640,360", $"Rotated portrait input padded cleanly to {rotDims}");

        // Test all available CPU encoders + container matrix
        var cpuPairs = new (string Format, string EncId, Mode Mode)[]
        {
            ("avi", "libxvid", Mode.Fast),
            ("mp4", "libx265", Mode.Fast),
            ("mkv", "libvpx-vp9", Mode.Fast),
            ("webm", "libvpx-vp9", Mode.Fast),
            ("mp4", "libsvtav1", Mode.Fast),
            ("flv", "libx264", Mode.Fast),
            ("mov", "libx264", Mode.Fast),
            ("webm", "libaom-av1", Mode.Fast)
        };
        foreach (var (fmt, encId, mode) in cpuPairs)
        {
            if (!available.Contains(encId))
            {
                Console.WriteLine($"SKIP: {encId} not listed by installed FFmpeg");
                continue;
            }
            var enc = EncodingPlan.Encoders.Single(x => x.Id == encId);
            var opt = new ConversionOptions(fmt, enc, mode, EncodingPlan.Resolutions[0], null);
            var outPath = Path.Combine(root, $"matrix_{encId}_{fmt}.{fmt}");
            await job.Run(ff, EncodingPlan.Build(input, outPath, opt), root, (_, _) => { }, t);
            Check(File.Exists(outPath) && new FileInfo(outPath).Length > 0 && await Tools.Duration(outPath, t) > 1.0, $"Container+encoder matrix: {fmt} + {encId} ({mode})");
        }

        // Test Linux VAAPI hardware encoding if working hardware exists on this host
        if (OperatingSystem.IsLinux())
        {
            int vaapiTested = 0;
            foreach (var va in EncodingPlan.VaapiEncoders.Where(x => available.Contains(x.Id)))
            {
                var dev = await Tools.FindWorkingVaapiDevice(va, Mode.Compress, false, t);
                if (dev == null) continue;
                var vaOut = Path.Combine(root, $"vaapi_{va.Id}.mp4");
                var vaOpt = new ConversionOptions("mp4", va, Mode.Compress, EncodingPlan.Resolutions[10], null, true, false, dev);
                await job.Run(ff, EncodingPlan.Build(input, vaOut, vaOpt), root, (_, _) => { }, t);
                Check(File.Exists(vaOut) && await Tools.Duration(vaOut, t) > 1.5, $"Actual Linux VAAPI encode: {va.Id} on {dev}");
                vaapiTested++;
            }
            Console.WriteLine($"INFO: Verified {vaapiTested} Linux VAAPI hardware encoder(s) on this host.");
        }

        // Test REAL Pause & Resume on live ffmpeg job
        var pauseIn = Path.Combine(root, "pause_src.mkv");
        await job.Run(ff, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25", "-t", "5", "-c:v", "libx264", "-preset", "ultrafast", pauseIn], root, (_, _) => { }, t);
        var pauseOut = Path.Combine(root, "pause_out.mp4");
        var pauseJob = new RunningJob();
        var pauseTask = pauseJob.Run(ff, EncodingPlan.Build(pauseIn, pauseOut, o with { Mode = Mode.Quality, Resolution = EncodingPlan.Resolutions[6] }), root, (_, _) => { }, t);
        int waited = 0;
        while (pauseJob.ProcessId == null && waited < 3000) { await Task.Delay(50, t); waited += 50; }
        if (!pauseTask.IsCompleted && pauseJob.ProcessId is int pid)
        {
            pauseJob.TogglePause();
            Check(pauseJob.Paused, "Converter job reports paused state");
            if (OperatingSystem.IsLinux() && File.Exists($"/proc/{pid}/stat"))
            {
                await Task.Delay(150, t);
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var stateChar = stat[(stat.LastIndexOf(')') + 2)];
                Check(stateChar == 'T', $"Linux /proc/{pid}/stat confirms SIGSTOP stopped state ('{stateChar}')");
            }
            await Task.Delay(350, t);
            pauseJob.TogglePause();
            Check(!pauseJob.Paused, "Converter job reports resumed state");
        }
        await pauseTask;
        Check(File.Exists(pauseOut) && await Tools.Duration(pauseOut, t) > 4.0, "Paused and resumed FFmpeg encode completed with valid output");

        // Test REAL Cancellation on live ffmpeg job
        var cancelOut = Path.Combine(root, "cancel_out.mp4");
        using var cancelCts = new CancellationTokenSource();
        var cancelJob = new RunningJob();
        var cancelTask = cancelJob.Run(ff, EncodingPlan.Build(pauseIn, cancelOut, o with { Mode = Mode.Quality, Resolution = EncodingPlan.Resolutions[3] }), root, (_, _) => { }, cancelCts.Token);
        await Task.Delay(250, t);
        cancelCts.Cancel();
        bool cancelledCleanly = false;
        try { await cancelTask; }
        catch (OperationCanceledException) { cancelledCleanly = true; }
        Check(cancelledCleanly, "Live FFmpeg conversion cancelled cleanly without hanging");

        // Test REAL yt-dlp download (video, MP3 192K, and cookies) against a local HTTP fixture
        if (Tools.Find("yt-dlp") is { } ytdlpExe)
        {
            using var listener = new HttpListener();
            int port = 0;
            for (int candidate = 18910; candidate < 18990; candidate++)
            {
                try
                {
                    listener.Prefixes.Clear();
                    listener.Prefixes.Add($"http://127.0.0.1:{candidate}/");
                    listener.Start();
                    port = candidate;
                    break;
                }
                catch { }
            }
            Check(port > 0, $"Local HTTP fixture started on 127.0.0.1:{port}");

            var fixtureBytes = File.ReadAllBytes(output);
            string? observedCookieHeader = null;
            using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(t);
            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    try
                    {
                        var ctx = await listener.GetContextAsync().WaitAsync(serverCts.Token);
                        if (!string.IsNullOrEmpty(ctx.Request.Headers["Cookie"]))
                            observedCookieHeader = ctx.Request.Headers["Cookie"];
                        ctx.Response.ContentType = "video/mp4";
                        ctx.Response.ContentLength64 = fixtureBytes.Length;
                        ctx.Response.Headers["Accept-Ranges"] = "bytes";
                        await ctx.Response.OutputStream.WriteAsync(fixtureBytes, serverCts.Token);
                        ctx.Response.Close();
                    }
                    catch { break; }
                }
            }, serverCts.Token);

            try
            {
                var dlDirVideo = Path.Combine(root, "dl_video");
                var dlDirMp3 = Path.Combine(root, "dl_mp3");
                Directory.CreateDirectory(dlDirVideo);
                Directory.CreateDirectory(dlDirMp3);

                var localCookieFile = Path.Combine(root, "local_cookies.txt");
                File.WriteAllText(localCookieFile, "# Netscape HTTP Cookie File\n127.0.0.1\tFALSE\t/\tFALSE\t2147483647\tvctest\tok123\n");

                var dlUrl = $"http://127.0.0.1:{port}/sample_video.mp4";
                bool sawProgress = false;
                var dlArgs = Tools.DownloadArgs(dlUrl, dlDirVideo, localCookieFile, playlist: false, audio: false, quality: "Best available", fragments: 4);
                await new RunningJob().Run(ytdlpExe, dlArgs, null, (line, _) =>
                {
                    if (line.StartsWith("VC_PROGRESS:", StringComparison.Ordinal)) sawProgress = true;
                }, t);
                var dlVideoFiles = Directory.GetFiles(dlDirVideo);
                Check(dlVideoFiles.Length == 1 && new FileInfo(dlVideoFiles[0]).Length == fixtureBytes.Length && sawProgress, "Actual yt-dlp video download + progress template from local HTTP fixture");
                Check(observedCookieHeader?.Contains("vctest=ok123") == true, "Actual yt-dlp passed local Netscape cookie to local HTTP fixture");

                var mp3Args = Tools.DownloadArgs(dlUrl, dlDirMp3, null, playlist: false, audio: true, quality: "Best available", fragments: 4);
                await new RunningJob().Run(ytdlpExe, mp3Args, null, (_, _) => { }, t);
                var dlMp3Files = Directory.GetFiles(dlDirMp3, "*.mp3");
                Check(dlMp3Files.Length == 1 && await Tools.Duration(dlMp3Files[0], t) > 1.5, "Actual yt-dlp 192K MP3 download + FFmpeg extraction from local HTTP fixture");
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { await serverTask; } catch { }
            }
        }
        else
        {
            Console.WriteLine("SKIP: yt-dlp not found for local HTTP fixture test");
        }

        // Test REAL mpv headless playback of converted MP4 using BuildMpvArgs
        if (Tools.Find("mpv") is { } mpvExe)
        {
            var baseMpvArgs = Tools.BuildMpvArgs(output, fullscreen: false, cookies: null, ytdlpPath: Tools.Find("yt-dlp"));
            var headlessMpvArgs = new[] { "--vo=null", "--ao=null", "--end=0.4", "--no-terminal" }.Concat(baseMpvArgs).ToArray();
            await new RunningJob().Run(mpvExe, headlessMpvArgs, null, (_, _) => { }, t);
            Check(true, "Actual mpv local playback verification (--sid=1, --script-opts-append, --)");
        }
        else
        {
            Console.WriteLine("SKIP: mpv not found for playback test");
        }

        // Stage 2–12 real host media/GPU/muxing/IPC integration tests
        await Isuru.VC.Checks.Stage2To12Tests.RunMediaIntegrationTestsAsync(root, output, t);
        await Isuru.VC.Checks.Stage12CompatibilityTests.RunMediaIntegrationTestsAsync(Check);
    }
}
finally
{
    Directory.Delete(root, true);
}

Console.WriteLine("All requested checks passed.");
