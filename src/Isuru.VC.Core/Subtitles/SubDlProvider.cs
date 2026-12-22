using System.Net;
using System.Text.Json;

namespace Isuru.VC.Core.Subtitles;

/// <summary>
/// Official SubDL REST API v1 client (https://api.subdl.com/api/v1/subtitles).
/// Requires a user-supplied SubDL API key.
/// </summary>
public sealed class SubDlProvider : ISubtitleProvider
{
    private const string ApiBase = "https://api.subdl.com/api/v1";
    private const string DownloadBase = "https://dl.subdl.com";

    private readonly HttpClient http;
    private readonly Func<string?> getApiKey;

    public string ProviderId => "subdl";
    public string ProviderName => "SubDL";
    public bool IsOnline => true;
    public bool IsEnabled { get; set; } = true;

    public SubDlProvider(Func<string?> getApiKey, HttpMessageHandler? handler = null)
    {
        this.getApiKey = getApiKey;
        http = handler != null ? new HttpClient(handler) : new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(25);
        http.DefaultRequestHeaders.Add("User-Agent", "IsuruVC/2.0");
    }

    public async Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, CancellationToken token = default)
    {
        if (!IsEnabled) return [];
        var apiKey = getApiKey()?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("SubDL API key is not configured. Add your personal API key in Tools & Plugins or Subtitle settings.");

        var qs = new List<string>
        {
            "api_key=" + Uri.EscapeDataString(apiKey),
            "subs_per_page=30"
        };
        if (!string.IsNullOrWhiteSpace(query.ImdbId)) qs.Add("imdb_id=" + Uri.EscapeDataString(query.ImdbId.Trim()));
        if (!string.IsNullOrWhiteSpace(query.TmdbId)) qs.Add("tmdb_id=" + Uri.EscapeDataString(query.TmdbId.Trim()));
        if (!string.IsNullOrWhiteSpace(query.ReleaseName)) qs.Add("file_name=" + Uri.EscapeDataString(query.ReleaseName.Trim()));
        if (!string.IsNullOrWhiteSpace(query.Title)) qs.Add("film_name=" + Uri.EscapeDataString(query.Title.Trim()));
        if (query.Year.HasValue) qs.Add("year=" + query.Year.Value);
        if (query.Season.HasValue) qs.Add("season_number=" + query.Season.Value);
        if (query.Episode.HasValue) qs.Add("episode_number=" + query.Episode.Value);
        if (query.Season.HasValue || query.Episode.HasValue) qs.Add("type=tv");

        var langs = (query.Languages is { Count: > 0 } ? query.Languages : ["en"])
            .Select(c => SubtitleLanguage.FindByCode(c).SubDlCode)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        qs.Add("languages=" + Uri.EscapeDataString(string.Join(',', langs)));

        if (qs.Count <= 3) return [];

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/subtitles?{string.Join('&', qs)}");
        req.Headers.Add("X-API-Key", apiKey);

        using var resp = await http.SendAsync(req, token);
        EnsureSuccess(resp, "SubDL search");

        var body = await resp.Content.ReadAsStringAsync(token);
        var items = ParseSearchResponse(body);

        if (query.HearingImpaired == true) items = items.Where(x => x.IsHearingImpaired).ToList();
        else if (query.HearingImpaired == false) items = items.Where(x => !x.IsHearingImpaired).ToList();
        if (query.ForcedOnly == true) items = items.Where(x => x.IsForced).ToList();

        return items;
    }

    public async Task<(byte[] Content, string FileName)> DownloadAsync(SubtitleCandidate candidate, CancellationToken token = default)
    {
        // Anonymous downloads do not require forwarding the search API key.
        var rawUrl = candidate.DownloadTokenOrUrl?.Trim();
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new InvalidOperationException("SubDL result has no download URL.");

        var url = rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? rawUrl
            : DownloadBase + (rawUrl.StartsWith('/') ? rawUrl : "/" + rawUrl);

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.Host.Equals("dl.subdl.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Untrusted SubDL download URL.");

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        // Never attach credentials to a returned download URL.

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        EnsureSuccess(resp, "SubDL download");
        const int max = 15 * 1024 * 1024;
        if (resp.Content.Headers.ContentLength is long length && length > max)
            throw new InvalidOperationException("SubDL archive exceeded safety size limit (15 MB).");
        await using var stream = await resp.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), deadline.Token)) > 0)
        {
            if (buffer.Length + read > max) throw new InvalidOperationException("SubDL archive exceeded safety size limit (15 MB).");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();

        var fileName = Path.GetFileName(new Uri(url).AbsolutePath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = candidate.Name + ".zip";
        return (bytes, fileName);
    }

    public async Task<(bool Valid, string Message)> ValidateConfigurationAsync(CancellationToken token = default)
    {
        var apiKey = getApiKey()?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "No API key set. Create a free account at subdl.com for an API key.");

        try
        {
            var key = Uri.EscapeDataString(apiKey);

            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"{ApiBase}/subtitles?api_key={key}" +
                "&film_name=Matrix&type=movie" +
                "&languages=EN&subs_per_page=1"
            );
            req.Headers.Add("X-API-Key", apiKey);
            using var resp = await http.SendAsync(req, token);
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                return (false, $"SubDL rejected the API key (HTTP {(int)resp.StatusCode}).");
            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                return (true, "SubDL rate limit reached (HTTP 429). Try again shortly.");
            if (!resp.IsSuccessStatusCode)
                return (false, $"SubDL returned HTTP {(int)resp.StatusCode}.");

            var body = await resp.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.False)
            {
                var err = doc.RootElement.TryGetProperty("error", out var ep) ? ep.GetString() : "Invalid key";
                return (false, "SubDL error: " + err);
            }
            return (true, "SubDL API key verified.");
        }
        catch (Exception ex)
        {
            return (false, "Validation failed: " + ex.Message);
        }
    }

    public Task<ProviderStatus> GetProviderStatusAsync(CancellationToken token = default)
    {
        var configured = !string.IsNullOrWhiteSpace(getApiKey());
        var msg = !IsEnabled ? "Disabled" : configured ? "API key configured (ready)" : "Needs free user API key";
        return Task.FromResult(new ProviderStatus(ProviderId, ProviderName, IsEnabled, configured, true, msg));
    }

    private static void EnsureSuccess(HttpResponseMessage resp, string operation)
    {
        if (resp.IsSuccessStatusCode) return;
        throw resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new InvalidOperationException($"{operation} failed: invalid SubDL API key (HTTP 401)."),
            HttpStatusCode.Forbidden => new InvalidOperationException($"{operation} failed: access denied (HTTP 403)."),
            HttpStatusCode.TooManyRequests => new InvalidOperationException($"{operation} failed: SubDL rate limit exceeded (HTTP 429)."),
            _ => new InvalidOperationException($"{operation} failed with HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).")
        };
    }

    public static IReadOnlyList<SubtitleCandidate> ParseSearchResponse(string json)
    {
        var list = new List<SubtitleCandidate>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.False)
        {
            var err = root.TryGetProperty("error", out var ep) ? ep.GetString() : "SubDL returned an error.";
            throw new InvalidOperationException(err);
        }

        if (!root.TryGetProperty("subtitles", out var subs) || subs.ValueKind != JsonValueKind.Array)
            return list;

        int counter = 0;
        foreach (var item in subs.EnumerateArray())
        {
            counter++;
            var relName = item.TryGetProperty("release_name", out var rn) ? rn.GetString() : null;
            var name = item.TryGetProperty("name", out var nm) ? nm.GetString() : null;
            var langRaw = item.TryGetProperty("lang", out var lg) ? lg.GetString()
                : item.TryGetProperty("language", out var lg2) ? lg2.GetString() : "EN";
            var langInfo = SubtitleLanguage.FindByCode(langRaw);
            var url = item.TryGetProperty("url", out var up) ? up.GetString() : null;
            var hi = item.TryGetProperty("hi", out var hip) && hip.ValueKind == JsonValueKind.True;
            var forced = (relName ?? name ?? "").Contains("forced", StringComparison.OrdinalIgnoreCase);
            int? season = item.TryGetProperty("season", out var sn) && sn.ValueKind == JsonValueKind.Number ? sn.GetInt32() : null;
            int? episode = item.TryGetProperty("episode", out var en) && en.ValueKind == JsonValueKind.Number ? en.GetInt32() : null;

            if (string.IsNullOrWhiteSpace(url)) continue;

            var display = !string.IsNullOrWhiteSpace(relName) ? relName : (!string.IsNullOrWhiteSpace(name) ? name : $"subdl_{counter}");
            var fmt = Path.GetExtension(name ?? display).TrimStart('.').ToLowerInvariant();
            if (fmt is not ("srt" or "ass" or "ssa" or "vtt")) fmt = "srt";

            var id = item.TryGetProperty("sd_id", out var sd) ? sd.ToString() + "_" + counter : $"subdl_{counter}";
            list.Add(new SubtitleCandidate(
                "subdl", "SubDL", id, display,
                langInfo.Code2, langInfo.Name, fmt, relName ?? name, null,
                0, 0, hi, forced, false, null, null, season, episode, url));
        }

        return list;
    }
}
