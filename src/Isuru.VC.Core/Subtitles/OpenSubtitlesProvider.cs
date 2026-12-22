using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Isuru.VC.Core.Subtitles;

/// <summary>
/// Official OpenSubtitles.com REST API v1 client.
/// Requires a user-supplied Api-Key (and optional username/password login for higher download quotas).
/// </summary>
public sealed class OpenSubtitlesProvider : ISubtitleProvider
{
    private const string DefaultBaseUrl = "https://api.opensubtitles.com/api/v1";
    private const string UserAgentValue = "IsuruVC v2.0";

    private readonly HttpClient http;
    private readonly Func<string?> getApiKey;
    private readonly Func<string?> getUsername;
    private readonly Func<string?> getPassword;
    private string? bearerToken;
    private string activeBaseUrl = DefaultBaseUrl;
    private DateTimeOffset tokenExpiry = DateTimeOffset.MinValue;
    private DateTimeOffset lastRequestAt = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim rateGate = new(1, 1);

    public string ProviderId => "opensubtitles";
    public string ProviderName => "OpenSubtitles.com";
    public bool IsOnline => true;
    public bool IsEnabled { get; set; } = true;

    public OpenSubtitlesProvider(
        Func<string?> getApiKey,
        Func<string?>? getUsername = null,
        Func<string?>? getPassword = null,
        HttpMessageHandler? handler = null)
    {
        this.getApiKey = getApiKey;
        this.getUsername = getUsername ?? (() => null);
        this.getPassword = getPassword ?? (() => null);
        http = handler != null ? new HttpClient(handler) : new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(25);
    }

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, CancellationToken token = default)
    {
        if (!IsEnabled) return [];
        var apiKey = getApiKey()?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("OpenSubtitles.com API key is not configured. Add your personal API key in Tools & Plugins or Subtitle settings.");

        var qs = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.MovieHash)) qs.Add("moviehash=" + Uri.EscapeDataString(query.MovieHash.Trim()));
        if (!string.IsNullOrWhiteSpace(query.ImdbId))
        {
            var imdb = query.ImdbId.Trim().TrimStart('t', 'T');
            if (int.TryParse(imdb, out var imdbNum)) qs.Add("imdb_id=" + imdbNum);
        }
        if (!string.IsNullOrWhiteSpace(query.TmdbId) && int.TryParse(query.TmdbId.Trim(), out var tmdbNum))
            qs.Add("tmdb_id=" + tmdbNum);
        if (!string.IsNullOrWhiteSpace(query.Title)) qs.Add("query=" + Uri.EscapeDataString(query.Title.Trim()));
        if (query.Year.HasValue) qs.Add("year=" + query.Year.Value);
        if (query.Season.HasValue) qs.Add("season_number=" + query.Season.Value);
        if (query.Episode.HasValue) qs.Add("episode_number=" + query.Episode.Value);

        var langs = (query.Languages is { Count: > 0 } ? query.Languages : ["en"])
            .Select(c => SubtitleLanguage.FindByCode(c).OpenSubtitlesCode)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        qs.Add("languages=" + Uri.EscapeDataString(string.Join(',', langs)));

        if (query.HearingImpaired == true) qs.Add("hearing_impaired=only");
        else if (query.HearingImpaired == false) qs.Add("hearing_impaired=exclude");

        if (query.ForcedOnly == true) qs.Add("foreign_parts_only=only");
        if (query.ExactMatchOnly && !string.IsNullOrWhiteSpace(query.MovieHash)) qs.Add("moviehash_match=only");

        if (qs.Count <= 1) return [];

        using var req = CreateRequest(HttpMethod.Get, $"{activeBaseUrl}/subtitles?{string.Join('&', qs)}", apiKey);
        using var resp = await SendRateLimitedAsync(req, token);
        EnsureSuccess(resp, "OpenSubtitles search");

        var body = await resp.Content.ReadAsStringAsync(token);
        return ParseSearchResponse(body);
    }

    public async Task<(byte[] Content, string FileName)> DownloadAsync(SubtitleCandidate candidate, CancellationToken token = default)
    {
        var apiKey = getApiKey()?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("OpenSubtitles.com API key is required to download subtitles.");

        if (!int.TryParse(candidate.DownloadTokenOrUrl, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fileId))
            throw new InvalidOperationException("Invalid OpenSubtitles file_id.");

        await EnsureOptionalLoginAsync(apiKey, token);

        using var req = CreateRequest(HttpMethod.Post, $"{activeBaseUrl}/download", apiKey, includeAuth: true);
        req.Content = new StringContent(JsonSerializer.Serialize(new { file_id = fileId }), Encoding.UTF8, "application/json");

        using var resp = await SendRateLimitedAsync(req, token);
        EnsureSuccess(resp, "OpenSubtitles download");

        var json = await resp.Content.ReadAsStringAsync(token);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var link = root.TryGetProperty("link", out var lp) ? lp.GetString() : null;
        var fileName = root.TryGetProperty("file_name", out var fn) ? fn.GetString() : null;

        if (string.IsNullOrWhiteSpace(link) || !Tools.IsWebUrl(link))
            throw new InvalidOperationException("OpenSubtitles did not return a valid temporary download URL.");

        using var fileResp = await http.GetAsync(link, token);
        if (!fileResp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Subtitle download link returned HTTP {(int)fileResp.StatusCode}. Links expire quickly; try again.");

        var bytes = await fileResp.Content.ReadAsByteArrayAsync(token);
        if (bytes.Length > 15 * 1024 * 1024)
            throw new InvalidOperationException("Subtitle response exceeded safety size limit (15 MB).");

        return (bytes, string.IsNullOrWhiteSpace(fileName) ? candidate.Name + "." + candidate.Format : fileName);
    }

    public async Task<(bool Valid, string Message)> ValidateConfigurationAsync(CancellationToken token = default)
    {
        var apiKey = getApiKey()?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "No API key set. Register a free API key at opensubtitles.com.");

        try
        {
            using var req = CreateRequest(HttpMethod.Get, $"{DefaultBaseUrl}/infos/languages", apiKey);
            using var resp = await SendRateLimitedAsync(req, token);
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                return (false, $"OpenSubtitles rejected the API key (HTTP {(int)resp.StatusCode}).");
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                return (true, "API key reached temporary rate limit (HTTP 429). Try again shortly.");
            if (!resp.IsSuccessStatusCode)
                return (false, $"OpenSubtitles returned HTTP {(int)resp.StatusCode}.");

            if (!string.IsNullOrWhiteSpace(getUsername()) && !string.IsNullOrWhiteSpace(getPassword()))
                await EnsureOptionalLoginAsync(apiKey, token, force: true);

            return (true, "OpenSubtitles.com API key verified.");
        }
        catch (Exception ex)
        {
            return (false, "Validation failed: " + ex.Message);
        }
    }

    public Task<ProviderStatus> GetProviderStatusAsync(CancellationToken token = default)
    {
        var configured = !string.IsNullOrWhiteSpace(getApiKey());
        var msg = !IsEnabled
            ? "Disabled"
            : configured
                ? "API key configured (ready)"
                : "Needs free user API key";
        return Task.FromResult(new ProviderStatus(ProviderId, ProviderName, IsEnabled, configured, true, msg));
    }

    private async Task EnsureOptionalLoginAsync(string apiKey, CancellationToken token, bool force = false)
    {
        var user = getUsername()?.Trim();
        var pass = getPassword()?.Trim();
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass)) return;
        if (!force && !string.IsNullOrWhiteSpace(bearerToken) && DateTimeOffset.UtcNow < tokenExpiry) return;

        using var req = CreateRequest(HttpMethod.Post, $"{DefaultBaseUrl}/login", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(new { username = user, password = pass }), Encoding.UTF8, "application/json");
        using var resp = await SendRateLimitedAsync(req, token);
        EnsureSuccess(resp, "OpenSubtitles login");

        var json = await resp.Content.ReadAsStringAsync(token);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("token", out var tok))
        {
            bearerToken = tok.GetString();
            tokenExpiry = DateTimeOffset.UtcNow.AddHours(12);
        }
        if (doc.RootElement.TryGetProperty("base_url", out var bu) && !string.IsNullOrWhiteSpace(bu.GetString()))
        {
            var host = bu.GetString()!.Trim().TrimEnd('/');
            activeBaseUrl = host.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? host + "/api/v1"
                : $"https://{host}/api/v1";
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url, string apiKey, bool includeAuth = false)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("Api-Key", apiKey);
        req.Headers.Add("User-Agent", UserAgentValue);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (includeAuth && !string.IsNullOrWhiteSpace(bearerToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return req;
    }

    private async Task<HttpResponseMessage> SendRateLimitedAsync(HttpRequestMessage req, CancellationToken token)
    {
        await rateGate.WaitAsync(token);
        try
        {
            var elapsed = DateTimeOffset.UtcNow - lastRequestAt;
            if (elapsed < TimeSpan.FromMilliseconds(350))
                await Task.Delay(TimeSpan.FromMilliseconds(350) - elapsed, token);
            lastRequestAt = DateTimeOffset.UtcNow;
            return await http.SendAsync(req, token);
        }
        finally
        {
            rateGate.Release();
        }
    }

    private static void EnsureSuccess(HttpResponseMessage resp, string operation)
    {
        if (resp.IsSuccessStatusCode) return;
        throw resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new InvalidOperationException($"{operation} failed: invalid API key or credentials (HTTP 401)."),
            HttpStatusCode.Forbidden => new InvalidOperationException($"{operation} failed: access denied or quota exceeded (HTTP 403)."),
            HttpStatusCode.TooManyRequests => new InvalidOperationException($"{operation} failed: provider rate limit reached (HTTP 429). Wait and retry."),
            HttpStatusCode.NotAcceptable => new InvalidOperationException($"{operation} failed: daily download quota exhausted (HTTP 406)."),
            _ => new InvalidOperationException($"{operation} failed with HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).")
        };
    }

    public static IReadOnlyList<SubtitleCandidate> ParseSearchResponse(string json)
    {
        var list = new List<SubtitleCandidate>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("attributes", out var attr) || attr.ValueKind != JsonValueKind.Object)
                continue;

            var langCode = attr.TryGetProperty("language", out var lp) ? (lp.GetString() ?? "en") : "en";
            var langInfo = SubtitleLanguage.FindByCode(langCode);
            var release = attr.TryGetProperty("release", out var rp) ? rp.GetString() : null;
            var fps = attr.TryGetProperty("fps", out var fp) && fp.ValueKind == JsonValueKind.Number ? fp.GetDouble() : (double?)null;
            var rating = attr.TryGetProperty("ratings", out var rat) && rat.ValueKind == JsonValueKind.Number ? rat.GetDouble() : 0;
            var downloads = attr.TryGetProperty("download_count", out var dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetInt32() : 0;
            var hi = attr.TryGetProperty("hearing_impaired", out var hip) && hip.ValueKind == JsonValueKind.True;
            var forced = attr.TryGetProperty("foreign_parts_only", out var fpo) && fpo.ValueKind == JsonValueKind.True;
            var hashMatched = attr.TryGetProperty("moviehash_match", out var mhm) && mhm.ValueKind == JsonValueKind.True;

            string? imdb = null, tmdb = null;
            int? season = null, episode = null;
            if (attr.TryGetProperty("feature_details", out var fd) && fd.ValueKind == JsonValueKind.Object)
            {
                if (fd.TryGetProperty("imdb_id", out var im) && im.ValueKind == JsonValueKind.Number) imdb = "tt" + im.GetInt64();
                if (fd.TryGetProperty("tmdb_id", out var tm) && tm.ValueKind == JsonValueKind.Number) tmdb = tm.GetInt64().ToString(CultureInfo.InvariantCulture);
                if (fd.TryGetProperty("season_number", out var sn) && sn.ValueKind == JsonValueKind.Number) season = sn.GetInt32();
                if (fd.TryGetProperty("episode_number", out var en) && en.ValueKind == JsonValueKind.Number) episode = en.GetInt32();
            }

            if (!attr.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var f in files.EnumerateArray())
            {
                if (!f.TryGetProperty("file_id", out var fid) || fid.ValueKind != JsonValueKind.Number) continue;
                var fileId = fid.GetInt64().ToString(CultureInfo.InvariantCulture);
                var fileName = f.TryGetProperty("file_name", out var fn) ? fn.GetString() : null;
                var name = !string.IsNullOrWhiteSpace(fileName) ? fileName : (release ?? $"subtitle_{fileId}");
                var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(ext) || ext.Length > 4) ext = "srt";

                list.Add(new SubtitleCandidate(
                    "opensubtitles", "OpenSubtitles.com", fileId, name,
                    langInfo.Code2, langInfo.Name, ext, release, fps is > 0 ? fps : null,
                    rating, downloads, hi, forced, hashMatched, imdb, tmdb, season, episode, fileId));
            }
        }
        return list;
    }
}
