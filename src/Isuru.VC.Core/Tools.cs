using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Isuru.VC.Core.Dependencies;
using Isuru.VC.Core.Ffmpeg;

namespace Isuru.VC.Core;

public static class Tools
{
    private static readonly object ActiveInstallGate = new();
    private static FfmpegInstallation? activeFfmpeg;

    public static void SetActiveFfmpegInstallation(FfmpegInstallation? installation)
    {
        lock (ActiveInstallGate) activeFfmpeg = installation is { IsValidPair: true } ? installation : null;
    }

    public static FfmpegInstallation? GetActiveFfmpegInstallation()
    {
        lock (ActiveInstallGate)
        {
            if (activeFfmpeg != null && (!File.Exists(activeFfmpeg.FfmpegPath) || !File.Exists(activeFfmpeg.FfprobePath)))
                activeFfmpeg = null;
            return activeFfmpeg;
        }
    }

    /// <summary>
    /// Unified hybrid resolver:
    /// - Managed media applications (ffmpeg, ffprobe, yt-dlp, deno, mpv, python, ffsubsync)
    ///   resolve through ManagedToolRegistry.Default according to DependencyResolutionMode
    ///   (HybridAutomatic default, PrivateOnly, or SystemPreferred).
    /// - Legitimate OS diagnostic/platform utilities (nvidia-smi, lspci, vainfo, tar, etc.)
    ///   resolve through SystemUtilityResolver.
    /// </summary>
    public static string? Find(string name)
    {
        if (ManagedToolRegistry.TryParseManagedTool(name, out var managedTool))
        {
            var reg = ManagedToolRegistry.Default;
            bool privateOnly = reg.ResolutionMode == DependencyResolutionMode.PrivateOnly;

            if (managedTool == ManagedMediaTool.Ffmpeg)
            {
                var pinned = GetActiveFfmpegInstallation();
                if (pinned != null && File.Exists(pinned.FfmpegPath) &&
                    (!privateOnly || ManagedToolRegistry.IsInsideRoot(pinned.FfmpegPath, reg.AppDataRoot)))
                    return pinned.FfmpegPath;
            }
            else if (managedTool == ManagedMediaTool.Ffprobe)
            {
                var pinned = GetActiveFfmpegInstallation();
                if (pinned != null && File.Exists(pinned.FfprobePath) &&
                    (!privateOnly || ManagedToolRegistry.IsInsideRoot(pinned.FfprobePath, reg.AppDataRoot)))
                    return pinned.FfprobePath;
            }

            return reg.FindExecutable(managedTool);
        }

        if (SystemUtilityResolver.IsAllowedSystemUtility(name))
            return SystemUtilityResolver.Find(name);

        return null;
    }

    public static string Require(string name)
    {
        var path = Find(name);
        if (path != null) return path;
        if (ManagedToolRegistry.TryParseManagedTool(name, out var tool))
            throw new InvalidOperationException($"{ManagedToolRegistry.DisplayName(tool)} is not installed or unavailable ({ManagedToolRegistry.Default.ResolutionMode}). Open '05 Tools & Plugins' to install it.");
        throw new InvalidOperationException($"Required utility '{name}' not found.");
    }

    public static bool IsWebUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var u) &&
        (u.Scheme == "http" || u.Scheme == "https") &&
        !string.IsNullOrEmpty(u.Host);

    public static ProcessStartInfo StartInfo(
        string exe,
        IEnumerable<string> args,
        string? cwd = null,
        bool applyPrivateChildEnv = false,
        string? explicitFfmpegPath = null,
        string? explicitFfprobePath = null)
    {
        var s = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (cwd != null) s.WorkingDirectory = cwd;
        foreach (var a in args) s.ArgumentList.Add(a);

        // Configure safe per-process child environment when launching private or managed media tools
        var exeName = Path.GetFileNameWithoutExtension(exe);
        bool isMediaExe = ManagedToolRegistry.TryParseManagedTool(exeName, out _);
        if (applyPrivateChildEnv || isMediaExe || ManagedToolRegistry.IsInsideRoot(exe, ManagedToolRegistry.Default.AppDataRoot))
            ManagedToolRegistry.Default.ConfigureChildProcessEnvironment(s, explicitFfmpegPath, explicitFfprobePath);

        return s;
    }

    public static Task<string> Capture(string tool, IEnumerable<string> args, CancellationToken token)
        => CaptureExecutable(Require(tool), tool, args, token);

    public static async Task<string> CaptureExecutable(string exePath, string label, IEnumerable<string> args, CancellationToken token)
    {
        using var p = new Process { StartInfo = StartInfo(exePath, args) };
        p.Start();
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var reg = token.Register(() => Kill(p));
        await p.WaitForExitAsync();
        var output = await stdout;
        var error = await stderr;
        token.ThrowIfCancellationRequested();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"{label} failed ({p.ExitCode}): {error.Trim()}");
        return output;
    }

    public static void Kill(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public static async Task<double> Duration(string path, CancellationToken token, FfmpegInstallation? installation = null)
    {
        var ffprobe = installation?.FfprobePath ?? Require("ffprobe");
        var s = await CaptureExecutable(ffprobe, "ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path], token);
        if (double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) && n > 0)
            return n;

        // Fallback for containers (some MKV/WebM/TS files) where format=duration is N/A.
        var streamOut = await CaptureExecutable(ffprobe, "ffprobe", ["-v", "error", "-show_entries", "stream=duration", "-of", "default=noprint_wrappers=1:nokey=1", path], token);
        double max = 0;
        foreach (var line in streamOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) && v > max)
                max = v;
        }
        return max;
    }

    public static async Task<HashSet<string>> ListedEncoders(CancellationToken token, FfmpegInstallation? installation = null)
    {
        var ffmpeg = installation?.FfmpegPath ?? Require("ffmpeg");
        var s = await CaptureExecutable(ffmpeg, "ffmpeg", ["-hide_banner", "-encoders"], token);
        return Regex.Matches(s, @"(?m)^\s*V\S{5}\s+(\S+)").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
    }

    public static string[] VaapiRenderNodes()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/dri")) return [];
        try
        {
            return Directory.EnumerateFiles("/dev/dri", "renderD*")
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    public static async Task<string?> FindWorkingVaapiDevice(Encoder encoder, Mode mode, bool highBitDepth, CancellationToken token, FfmpegInstallation? installation = null, bool useCqp = true)
    {
        if (!OperatingSystem.IsLinux() || encoder.Family != "vaapi") return null;
        var ffmpeg = installation?.FfmpegPath ?? Require("ffmpeg");
        var uploadFmt = EncodingPlan.VaapiUploadFormat(encoder, highBitDepth);
        var preset = EncodingPlan.VaapiPresetWithRateControl(encoder, mode, useCqp);
        foreach (var dev in VaapiRenderNodes())
        {
            token.ThrowIfCancellationRequested();
            using var c = CancellationTokenSource.CreateLinkedTokenSource(token);
            c.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await CaptureExecutable(ffmpeg, "ffmpeg",
                    ["-hide_banner", "-v", "error", "-vaapi_device", dev, "-f", "lavfi", "-i", "color=size=320x240:rate=25", "-frames:v", "3", "-vf", $"format={uploadFmt},hwupload", ..preset, "-f", "null", "-"],
                    c.Token);
                return dev;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { }
        }
        return null;
    }

    public static async Task<string?> Probe(ConversionOptions o, CancellationToken token, FfmpegInstallation? installation = null)
    {
        if (o.Format == "mp3") return null;
        if (!EncodingPlan.Compatible(o.Format, o.Encoder))
            throw new ArgumentException(EncodingPlan.CompatibilityHint(o.Format, o.Encoder) ?? "Incompatible format and encoder.");

        var ffmpeg = installation?.FfmpegPath ?? Require("ffmpeg");
        var bitDepth = o.ResolvedBitDepth;

        if (o.Encoder.Family == "vaapi")
        {
            if (!OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("VAAPI encoders are supported on Linux only.");
            var dev = !string.IsNullOrWhiteSpace(o.VaapiDevice)
                ? o.VaapiDevice
                : await FindWorkingVaapiDevice(o.Encoder, o.Mode, bitDepth >= 10, token, installation);
            if (string.IsNullOrWhiteSpace(dev))
                throw new InvalidOperationException($"No working Linux VAAPI render node found for {o.Encoder.Id} ({bitDepth}-bit). Choose a software encoder or 8-bit.");

            using var cVa = CancellationTokenSource.CreateLinkedTokenSource(token);
            cVa.CancelAfter(TimeSpan.FromSeconds(20));
            var uploadFmt = EncodingPlan.VaapiUploadFormat(o.Encoder, bitDepth >= 10);
            var vaapiPreset = o.VaapiUseCqp
                ? EncodingPlan.Preset(o.Encoder, o.Mode, bitDepth, o.ProfileMode)
                : EncodingPlan.VaapiPresetWithRateControl(o.Encoder, o.Mode, useCqp: false);
            try
            {
                await CaptureExecutable(ffmpeg, "ffmpeg",
                    ["-hide_banner", "-v", "error", "-vaapi_device", dev, "-f", "lavfi", "-i", "color=size=320x240:rate=25", "-frames:v", "3", "-vf", $"format={uploadFmt},hwupload", ..vaapiPreset, "-f", "null", "-"],
                    cVa.Token);
                return dev;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new InvalidOperationException("VAAPI encoder probe timed out. Try a software encoder.");
            }
        }

        using var c = CancellationTokenSource.CreateLinkedTokenSource(token);
        c.CancelAfter(TimeSpan.FromSeconds(30));
        var initArgs = EncodingPlan.BuildHardwareInitArgs(o.Encoder, o.VaapiDevice, o.HardwareDeviceId);
        var extraDeviceArgs = EncodingPlan.BuildHardwareDeviceProbeArgs(o.Encoder, o.HardwareDeviceId);
        // Confirmed Bug B fix: preflight MUST execute the exact same o.ProfileMode and hardware device init as real conversion!
        var presetArgs = EncodingPlan.Preset(o.Encoder, o.Mode, bitDepth, o.ProfileMode);
        try
        {
            await CaptureExecutable(ffmpeg, "ffmpeg",
                ["-hide_banner", "-v", "error", ..initArgs, "-f", "lavfi", "-i", "color=size=320x240:rate=25", "-frames:v", "3", ..presetArgs, ..extraDeviceArgs, "-f", "null", "-"],
                c.Token);
            return null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("Encoder probe timed out. Try a software encoder.");
        }
    }

    public sealed record VerifiedConversionPlan(
        ConversionOptions ResolvedOptions,
        string? VerifiedDevice,
        bool UsedCompatibilityFallback,
        string? FallbackNote);

    /// <summary>
    /// Stage 5 required argument resolution strategy:
    /// 1. Executes the selected profile (preferring exact LegacyOriginal when requested).
    /// 2. If successful, returns those exact options UNCHANGED.
    /// 3. If LegacyOriginal fails, captures the real FFmpeg error and tests documented LegacyCompatible fallback.
    /// 4. For VAAPI, if CQP fails on a working device, tests minimal/auto VAAPI rate control before failing.
    /// Preflight and actual conversion always execute the exact same ResolvedOptions.
    /// </summary>
    public static async Task<VerifiedConversionPlan> ProbeAndResolveOptionsAsync(
        ConversionOptions o,
        CancellationToken token,
        FfmpegInstallation? installation = null)
    {
        if (o.Format == "mp3")
            return new VerifiedConversionPlan(o, null, false, null);

        try
        {
            var dev = await Probe(o, token, installation);
            var resolved = dev != null && o.Encoder.Family == "vaapi" ? o with { VaapiDevice = dev } : o;
            return new VerifiedConversionPlan(resolved, dev ?? o.HardwareDeviceId, false, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception primaryEx)
        {
            if (o.Encoder.Family == "vaapi" && o.VaapiUseCqp)
            {
                var minVaapi = o with { VaapiUseCqp = false };
                try
                {
                    var dev = await Probe(minVaapi, token, installation);
                    var resolved = dev != null ? minVaapi with { VaapiDevice = dev } : minVaapi;
                    return new VerifiedConversionPlan(resolved, dev, true,
                        $"VAAPI CQP failed ({primaryEx.Message}); using verified default VAAPI rate control.");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { throw primaryEx; }
            }

            if (o.ProfileMode == EncodingProfileMode.LegacyOriginal)
            {
                var compat = o with { ProfileMode = EncodingProfileMode.LegacyCompatible };
                try
                {
                    var dev = await Probe(compat, token, installation);
                    var resolved = dev != null && compat.Encoder.Family == "vaapi" ? compat with { VaapiDevice = dev } : compat;
                    return new VerifiedConversionPlan(resolved, dev ?? compat.HardwareDeviceId, true,
                        $"Legacy Original failed ({primaryEx.Message}); verified Legacy Compatible fallback applied.");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { throw primaryEx; }
            }

            throw;
        }
    }

    public static string[] DownloadArgs(
        string url,
        string folder,
        string? cookies,
        bool playlist,
        bool audio,
        string quality,
        int fragments,
        bool downloadSubtitles = false,
        string? subtitleLanguages = null,
        FfmpegInstallation? installation = null)
    {
        if (!IsWebUrl(url)) throw new ArgumentException("Enter an HTTP or HTTPS media URL.");
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        if (!string.IsNullOrWhiteSpace(cookies))
        {
            if (cookies.IndexOfAny(['\r', '\n']) >= 0) throw new ArgumentException("Invalid cookie file path.");
            if (!File.Exists(cookies)) throw new FileNotFoundException("Cookie file not found", cookies);
        }

        var ffmpegLocation = installation is { IsValidPair: true }
            ? installation.DirectoryPath
            : Path.GetDirectoryName(Require("ffmpeg")) ?? Require("ffmpeg");

        List<string> a =
        [
            "--ignore-config",
            "--no-overwrites",
            "--continue",
            "--newline",
            "--progress",
            "--progress-template", "download:VC_PROGRESS:%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s|%(info.playlist_index)s|%(info.n_entries)s",
            playlist ? "--yes-playlist" : "--no-playlist",
            "--concurrent-fragments", Math.Clamp(fragments, 1, 16).ToString(CultureInfo.InvariantCulture),
            "--ffmpeg-location", ffmpegLocation,
            "-P", folder,
            "-o", "%(title).180B [%(id)s].%(ext)s"
        ];

        if (!string.IsNullOrWhiteSpace(cookies)) a.AddRange(["--cookies", Path.GetFullPath(cookies)]);
        else a.Add("--no-cookies");

        var deno = Find("deno");
        if (deno != null) a.AddRange(["--js-runtimes", "deno:" + deno]);

        if (audio)
        {
            a.AddRange(["-x", "--audio-format", "mp3", "--audio-quality", "192K"]);
        }
        else
        {
            var f = quality switch
            {
                "1080p" => "bv*[height<=1080]+ba/b[height<=1080]",
                "720p" => "bv*[height<=720]+ba/b[height<=720]",
                "480p" => "bv*[height<=480]+ba/b[height<=480]",
                _ => "bv*+ba/b"
            };
            a.AddRange(["-f", f, "--merge-output-format", "mkv"]);

            if (downloadSubtitles)
            {
                var langs = string.IsNullOrWhiteSpace(subtitleLanguages) ? "en" : subtitleLanguages.Trim();
                a.AddRange(["--write-subs", "--sub-langs", langs, "--convert-subs", "srt"]);
            }
        }

        a.AddRange(["--", url]);
        return a.ToArray();
    }

    public static string[] BuildMpvArgs(string input, bool fullscreen, string? cookies, string? ytdlpPath)
    {
        var trimmed = input.Trim();
        var isUrl = IsWebUrl(trimmed);
        if (!isUrl && !File.Exists(trimmed))
            throw new ArgumentException("Select a local file or valid HTTP/HTTPS URL.");

        var resolvedInput = isUrl ? trimmed : Path.GetFullPath(trimmed);
        List<string> a = ["--sid=1"];
        if (fullscreen) a.Add("--fullscreen");

        if (!string.IsNullOrWhiteSpace(ytdlpPath) && !ytdlpPath.Contains(',') && ytdlpPath.IndexOfAny(['\r', '\n']) < 0)
            a.Add("--script-opts-append=ytdl_hook-ytdl_path=" + ytdlpPath);

        if (isUrl && !string.IsNullOrWhiteSpace(cookies))
        {
            var cPath = Path.GetFullPath(cookies.Trim());
            if (!File.Exists(cPath)) throw new FileNotFoundException("Cookie file missing", cPath);
            if (cPath.Contains(',') || cPath.IndexOfAny(['\r', '\n']) >= 0)
                throw new ArgumentException("mpv cookie path cannot contain commas or newlines.");
            a.Add("--ytdl-raw-options-append=cookies=" + cPath);
        }

        a.AddRange(["--", resolvedInput]);
        return a.ToArray();
    }

    public static string SanitizeLogLine(string line, string? cookiePath = null)
    {
        if (!string.IsNullOrWhiteSpace(cookiePath))
        {
            line = line.Replace(cookiePath, "[cookie file]", StringComparison.Ordinal);
            try
            {
                var full = Path.GetFullPath(cookiePath);
                if (!string.Equals(full, cookiePath, StringComparison.Ordinal))
                    line = line.Replace(full, "[cookie file]", StringComparison.Ordinal);
            }
            catch { }
        }
        line = Regex.Replace(line, @"(--cookies(?:\s+|=))(?:'[^']*'|""[^""]*""|\S+)", "$1[cookie file]", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"(cookies=)[^,\s'""]+", "$1[cookie file]", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"(Authorization|Cookie|Api-Key)\s*:\s*[^\r\n]+", "$1: [redacted]", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"(api[_-]?key=)[^&\s'""]+", "$1[redacted]", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"https?://[^\s'""<>]+", "[URL]", RegexOptions.IgnoreCase);
        return line.Length > 1500 ? line[..1500] + "…" : line;
    }

    public static void TryNotify(string title, string message)
    {
        try
        {
            if (OperatingSystem.IsLinux() && Find("notify-send") is { } ns)
            {
                using var p = Process.Start(new ProcessStartInfo(ns)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList = { "-a", "Isuru's VC", title, message }
                });
            }
        }
        catch { }
    }

    public static void OpenFolder(string folderPath)
    {
        var full = Path.GetFullPath(folderPath);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        if (OperatingSystem.IsWindows())
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, ArgumentList = { full } });
        else if (OperatingSystem.IsLinux())
            Process.Start(new ProcessStartInfo("xdg-open") { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { full } });
        else
            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
    }

    public static void OpenExternal(string target)
    {
        if (OperatingSystem.IsLinux())
            Process.Start(new ProcessStartInfo("xdg-open") { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { target } });
        else
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    }

    public static void Pause(Process p, bool pause)
    {
        if (p.HasExited) throw new InvalidOperationException("Process has already exited.");
        if (OperatingSystem.IsWindows())
        {
            var code = pause ? NtSuspendProcess(p.Handle) : NtResumeProcess(p.Handle);
            if (code != 0) throw new InvalidOperationException($"Process pause/resume failed: {code}");
        }
        else if (OperatingSystem.IsLinux())
        {
            if (kill(p.Id, pause ? 19 : 18) != 0)
                throw new InvalidOperationException($"Process pause/resume failed (errno {Marshal.GetLastWin32Error()}).");
        }
        else
        {
            throw new PlatformNotSupportedException("Pause is supported on Windows and Linux.");
        }
    }

    [DllImport("ntdll.dll")] private static extern int NtSuspendProcess(IntPtr h);
    [DllImport("ntdll.dll")] private static extern int NtResumeProcess(IntPtr h);
    [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);
}

public sealed class RunningJob
{
    private readonly object gate = new();
    private Process? process;
    private bool paused;

    public bool Paused { get { lock (gate) return paused; } }
    public int? ProcessId { get { lock (gate) return process?.Id; } }

    public void TogglePause()
    {
        lock (gate)
        {
            if (process == null || process.HasExited)
                throw new InvalidOperationException("No active encoding process.");
            Tools.Pause(process, !paused);
            paused = !paused;
        }
    }

    public async Task Run(string exe, IEnumerable<string> args, string? cwd, Action<string, bool> line, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var p = new Process { StartInfo = Tools.StartInfo(exe, args, cwd) };
        lock (gate)
        {
            if (process != null) throw new InvalidOperationException("Job already running");
            p.Start();
            process = p;
            paused = false;
        }

        using var reg = token.Register(() =>
        {
            lock (gate)
            {
                if (paused)
                {
                    try { Tools.Pause(p, false); } catch { }
                    paused = false;
                }
                Tools.Kill(p);
            }
        });

        async Task Read(StreamReader reader, bool error)
        {
            while (await reader.ReadLineAsync() is string s)
            {
                try { line(s, error); } catch { }
            }
        }

        try
        {
            var output = Read(p.StandardOutput, false);
            var errors = Read(p.StandardError, true);
            await p.WaitForExitAsync();
            await Task.WhenAll(output, errors);
            token.ThrowIfCancellationRequested();
            if (p.ExitCode != 0)
                throw new InvalidOperationException($"{Path.GetFileName(exe)} exited with code {p.ExitCode}. See the activity log.");
        }
        finally
        {
            lock (gate)
            {
                process = null;
                paused = false;
            }
        }
    }
}
