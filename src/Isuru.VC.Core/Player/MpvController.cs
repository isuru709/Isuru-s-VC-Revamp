using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Isuru.VC.Core.Player;

public sealed record MpvSubtitleTrack(int Id, string Title, string Language, bool Selected, bool External, string? ExternalFileName);

public sealed record MpvPlayerState(
    bool IsRunning,
    bool IsPaused,
    string? MediaPath,
    double PositionSeconds,
    double DurationSeconds,
    double Speed,
    double SubtitleDelaySeconds,
    IReadOnlyList<MpvSubtitleTrack> SubtitleTracks);

/// <summary>
/// Manages an external mpv process and communicates via private local JSON IPC
/// (Unix domain socket on Linux with 0700 private session folder; Named Pipe on Windows).
/// </summary>
public sealed class MpvController : IDisposable
{
    private readonly object gate = new();
    private readonly SemaphoreSlim ipcGate = new(1, 1);
    private Process? process;
    private string? ipcEndpoint;
    private string? privateSocketDir;
    private string? launchedMedia;
    private int requestIdCounter = 1;

    public event Action<int>? Exited;

    public bool IsRunning
    {
        get
        {
            lock (gate)
            {
                try { return process != null && !process.HasExited; }
                catch { return false; }
            }
        }
    }

    public string? IpcEndpoint { get { lock (gate) return ipcEndpoint; } }
    public string? LaunchedMedia { get { lock (gate) return launchedMedia; } }

    public async Task LaunchAsync(
        string input,
        MpvConfigurationService configService,
        MpvPlaybackSettings settings,
        string? cookies = null,
        string? ytdlpPath = null,
        string[]? extraPreArgs = null,
        CancellationToken token = default)
    {
        Stop();

        var mpvExe = Tools.Require("mpv");
        var endpoint = CreatePrivateIpcEndpoint(out var sockDir);
        var coreArgs = configService.BuildManagedMpvArgs(input, settings, cookies, ytdlpPath, endpoint);
        var allArgs = extraPreArgs is { Length: > 0 } ? [..extraPreArgs, ..coreArgs] : coreArgs;

        var psi = Tools.StartInfo(mpvExe, allArgs);
        psi.RedirectStandardOutput = false;
        psi.RedirectStandardError = false;

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        lock (gate)
        {
            process = p;
            ipcEndpoint = endpoint;
            privateSocketDir = sockDir;
            launchedMedia = Tools.IsWebUrl(input.Trim()) ? input.Trim() : Path.GetFullPath(input.Trim());
        }

        p.Exited += (_, _) =>
        {
            int code = 0;
            try { code = p.ExitCode; } catch { }
            CleanupEndpoint(sockDir, endpoint);
            lock (gate)
            {
                if (ReferenceEquals(process, p))
                {
                    process = null;
                    ipcEndpoint = null;
                    privateSocketDir = null;
                    launchedMedia = null;
                }
            }
            try { p.Dispose(); } catch { }
            Exited?.Invoke(code);
        };

        try
        {
            p.Start();
        }
        catch
        {
            CleanupEndpoint(sockDir, endpoint);
            lock (gate)
            {
                process = null;
                ipcEndpoint = null;
                privateSocketDir = null;
                launchedMedia = null;
            }
            p.Dispose();
            throw;
        }

        // Wait briefly for IPC socket/pipe readiness (best-effort; do not fail launch if mpv exits quickly on short clip)
        await WaitForIpcReadyAsync(TimeSpan.FromSeconds(4), token);
    }

    public async Task<bool> WaitForIpcReadyAsync(TimeSpan maxWait, CancellationToken token = default)
    {
        var deadline = DateTimeOffset.UtcNow + maxWait;
        while (DateTimeOffset.UtcNow < deadline && IsRunning)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var res = await SendCommandAsync(["get_property", "pid"], TimeSpan.FromMilliseconds(400), token);
                if (res.Success) return true;
            }
            catch { }
            await Task.Delay(120, token);
        }
        return false;
    }

    public async Task<bool> TogglePauseAsync(CancellationToken token = default)
        => (await SendCommandAsync(["cycle", "pause"], token: token)).Success;

    public async Task<bool> SetPausedAsync(bool paused, CancellationToken token = default)
        => (await SendCommandAsync(["set_property", "pause", paused], token: token)).Success;

    public async Task<double> GetPositionAsync(CancellationToken token = default)
        => await GetDoublePropertyAsync("time-pos", token);

    public async Task<double> GetDurationAsync(CancellationToken token = default)
        => await GetDoublePropertyAsync("duration", token);

    public async Task<bool> SeekAsync(double seconds, bool absolute = false, CancellationToken token = default)
        => (await SendCommandAsync(["seek", seconds, absolute ? "absolute" : "relative"], token: token)).Success;

    public async Task<string?> GetCurrentMediaPathAsync(CancellationToken token = default)
    {
        var r = await SendCommandAsync(["get_property", "path"], token: token);
        if (!r.Success || r.Data == null || r.Data.Value.ValueKind != JsonValueKind.String)
            return LaunchedMedia;
        return r.Data.Value.GetString();
    }

    public async Task<IReadOnlyList<MpvSubtitleTrack>> GetSubtitleTracksAsync(CancellationToken token = default)
    {
        var r = await SendCommandAsync(["get_property", "track-list"], token: token);
        var list = new List<MpvSubtitleTrack>();
        if (!r.Success || r.Data == null || r.Data.Value.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var tr in r.Data.Value.EnumerateArray())
        {
            var type = tr.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            if (!string.Equals(type, "sub", StringComparison.OrdinalIgnoreCase)) continue;
            int id = tr.TryGetProperty("id", out var ip) && ip.ValueKind == JsonValueKind.Number ? ip.GetInt32() : 0;
            string title = tr.TryGetProperty("title", out var tlp) ? (tlp.GetString() ?? "") : "";
            string lang = tr.TryGetProperty("lang", out var lgp) ? (lgp.GetString() ?? "") : "";
            bool sel = tr.TryGetProperty("selected", out var sp) && sp.ValueKind == JsonValueKind.True;
            bool ext = tr.TryGetProperty("external", out var ep) && ep.ValueKind == JsonValueKind.True;
            string? extFile = tr.TryGetProperty("external-filename", out var efp) ? efp.GetString() : null;
            list.Add(new MpvSubtitleTrack(id, title, lang, sel, ext, extFile));
        }
        return list;
    }

    /// <summary>
    /// Adds and selects an external subtitle via JSON IPC without restarting mpv or losing playback position.
    /// </summary>
    public async Task<bool> AddExternalSubtitleAsync(string subtitleFilePath, string? title = null, string? lang = null, CancellationToken token = default)
    {
        var full = Path.GetFullPath(subtitleFilePath);
        if (!File.Exists(full)) throw new FileNotFoundException("Subtitle file not found", full);

        object[] cmd = string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(lang)
            ? ["sub-add", full, "select"]
            : ["sub-add", full, "select", title ?? Path.GetFileNameWithoutExtension(full), lang ?? ""];
        return (await SendCommandAsync(cmd, token: token)).Success;
    }

    /// <summary>
    /// Verifies that mpv is still playing the expected media before applying a newly downloaded subtitle.
    /// </summary>
    public async Task<(bool Applied, string Message)> ApplySubtitleIfMediaMatchesAsync(
        string expectedMediaPath,
        string subtitleFilePath,
        string? title = null,
        string? lang = null,
        CancellationToken token = default)
    {
        if (!IsRunning)
            return (false, "mpv is no longer running.");

        var active = await GetCurrentMediaPathAsync(token);
        if (!string.IsNullOrWhiteSpace(expectedMediaPath) && !string.IsNullOrWhiteSpace(active))
        {
            var same = string.Equals(NormalizeMediaCompare(expectedMediaPath), NormalizeMediaCompare(active),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            if (!same)
                return (false, "Active media in mpv changed while searching; subtitle was saved but not applied to the new video.");
        }

        var ok = await AddExternalSubtitleAsync(subtitleFilePath, title, lang, token);
        return ok
            ? (true, $"Applied '{Path.GetFileName(subtitleFilePath)}' live to mpv.")
            : (false, "Failed to apply subtitle via mpv IPC.");
    }

    public async Task<bool> SelectSubtitleTrackAsync(int trackId, CancellationToken token = default)
        => (await SendCommandAsync(["set_property", "sid", trackId], token: token)).Success;

    public async Task<bool> DisableSubtitlesAsync(CancellationToken token = default)
        => (await SendCommandAsync(["set_property", "sid", "no"], token: token)).Success;

    public async Task<bool> RemoveExternalSubtitleAsync(int? trackId = null, CancellationToken token = default)
    {
        object[] cmd = trackId.HasValue ? ["sub-remove", trackId.Value] : ["sub-remove"];
        return (await SendCommandAsync(cmd, token: token)).Success;
    }

    public async Task<bool> SetSubtitleDelayAsync(double seconds, CancellationToken token = default)
        => (await SendCommandAsync(["set_property", "sub-delay", seconds], token: token)).Success;

    public async Task<bool> AdjustSubtitleDelayAsync(double deltaSeconds, CancellationToken token = default)
        => (await SendCommandAsync(["add", "sub-delay", deltaSeconds], token: token)).Success;

    public async Task<double> GetSubtitleDelayAsync(CancellationToken token = default)
        => await GetDoublePropertyAsync("sub-delay", token);

    public async Task<bool> SetSpeedAsync(double speed, CancellationToken token = default)
        => (await SendCommandAsync(["set_property", "speed", Math.Clamp(speed, 0.25, 4.0)], token: token)).Success;

    public async Task<MpvPlayerState> GetStatusAsync(CancellationToken token = default)
    {
        if (!IsRunning)
            return new MpvPlayerState(false, false, null, 0, 0, 1.0, 0, []);

        var path = await GetCurrentMediaPathAsync(token);
        var pos = await GetPositionAsync(token);
        var dur = await GetDurationAsync(token);
        var speed = await GetDoublePropertyAsync("speed", token);
        if (speed <= 0) speed = 1.0;
        var delay = await GetSubtitleDelayAsync(token);
        var pauseRes = await SendCommandAsync(["get_property", "pause"], token: token);
        bool paused = pauseRes.Success && pauseRes.Data is { ValueKind: JsonValueKind.True };
        var subs = await GetSubtitleTracksAsync(token);

        return new MpvPlayerState(true, paused, path, pos, dur, speed, delay, subs);
    }

    public void Stop()
    {
        Process? p;
        string? sockDir;
        string? ep;
        lock (gate)
        {
            p = process;
            sockDir = privateSocketDir;
            ep = ipcEndpoint;
            process = null;
            privateSocketDir = null;
            ipcEndpoint = null;
            launchedMedia = null;
        }
        if (p != null)
        {
            Tools.Kill(p);
            try { p.Dispose(); } catch { }
        }
        CleanupEndpoint(sockDir, ep);
    }

    public void Dispose()
    {
        Stop();
        ipcGate.Dispose();
    }

    private async Task<double> GetDoublePropertyAsync(string prop, CancellationToken token)
    {
        var r = await SendCommandAsync(["get_property", prop], token: token);
        if (r.Success && r.Data is { ValueKind: JsonValueKind.Number } d && d.TryGetDouble(out var v) && double.IsFinite(v))
            return v;
        return 0;
    }

    public async Task<(bool Success, JsonElement? Data, string Error)> SendCommandAsync(
        object[] command,
        TimeSpan? timeout = null,
        CancellationToken token = default)
    {
        string? endpoint;
        lock (gate) endpoint = ipcEndpoint;
        if (string.IsNullOrWhiteSpace(endpoint) || !IsRunning)
            return (false, null, "mpv is not running.");

        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(3);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(effectiveTimeout);

        bool acquired = false;
        try
        {
            await ipcGate.WaitAsync(cts.Token);
            acquired = true;
            var reqId = Interlocked.Increment(ref requestIdCounter);
            var payload = JsonSerializer.Serialize(new { command, request_id = reqId }) + "\n";
            var payloadBytes = Encoding.UTF8.GetBytes(payload);

            await using var stream = await ConnectStreamAsync(endpoint, cts.Token);
            await stream.WriteAsync(payloadBytes, cts.Token);
            await stream.FlushAsync(cts.Token);

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            while (!cts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("request_id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.GetInt32() == reqId)
                {
                    var err = root.TryGetProperty("error", out var ep) ? (ep.GetString() ?? "") : "";
                    JsonElement? data = root.TryGetProperty("data", out var dp) ? dp.Clone() : null;
                    return (err.Equals("success", StringComparison.OrdinalIgnoreCase), data, err);
                }
            }
            return (false, null, "IPC closed before response.");
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
        finally
        {
            if (acquired) ipcGate.Release();
        }
    }

    private static async Task<Stream> ConnectStreamAsync(string endpoint, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipeName = endpoint.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase)
                ? endpoint[9..]
                : endpoint;
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(2000, token);
            return pipe;
        }

        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), token);
            return new NetworkStream(sock, ownsSocket: true);
        }
        catch
        {
            sock.Dispose();
            throw;
        }
    }

    private static string CreatePrivateIpcEndpoint(out string? privateDir)
    {
        if (OperatingSystem.IsWindows())
        {
            privateDir = null;
            return $@"\\.\pipe\isuru-vc-mpv-{Environment.ProcessId}-{Guid.NewGuid():N}";
        }

        var dir = Path.Combine(Path.GetTempPath(), $"isuru-vc-ipc-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch { }
        privateDir = dir;
        return Path.Combine(dir, "mpv.sock");
    }

    private static void CleanupEndpoint(string? dir, string? ep)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (!string.IsNullOrWhiteSpace(ep) && File.Exists(ep)) try { File.Delete(ep); } catch { }
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static string NormalizeMediaCompare(string media)
    {
        var t = media.Trim();
        if (Tools.IsWebUrl(t)) return t;
        try { return Path.GetFullPath(t); }
        catch { return t; }
    }
}
