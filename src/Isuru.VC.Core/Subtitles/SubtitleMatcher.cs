using System.Text.RegularExpressions;

namespace Isuru.VC.Core.Subtitles;

public static class SubtitleMatcher
{
    public static IReadOnlyList<SubtitleCandidate> RankAndDeduplicate(
        IEnumerable<SubtitleCandidate> candidates,
        SubtitleQuery query,
        MediaInspectionResult? inspection = null)
    {
        var parsedQuery = inspection?.Parsed
            ?? (!string.IsNullOrWhiteSpace(query.ReleaseName)
                ? MediaMetadataService.ParseFilename(query.ReleaseName)
                : !string.IsNullOrWhiteSpace(query.LocalVideoPath)
                    ? MediaMetadataService.ParseFilename(query.LocalVideoPath)
                    : null);

        var prefLangs = (query.Languages is { Count: > 0 } ? query.Languages : ["en"]).ToList();
        var scored = new List<SubtitleCandidate>();

        foreach (var c in candidates)
        {
            var (score, confidence, reason) = Score(c, query, parsedQuery, prefLangs, inspection?.FrameRate ?? query.Fps);
            if (query.ExactMatchOnly && confidence != MatchConfidence.Exact) continue;
            scored.Add(c with { MatchScore = Math.Round(score, 1), Confidence = confidence, MatchReason = reason });
        }

        // Deduplicate identical (language + normalized release/filename) while keeping highest score and combining provider info.
        var dedup = new Dictionary<string, SubtitleCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in scored.OrderByDescending(x => x.MatchScore).ThenByDescending(x => x.DownloadCount))
        {
            var normName = NormalizeKey(item.ReleaseInfo ?? item.Name);
            var key = $"{item.LanguageCode}|{normName}|{item.IsHearingImpaired}|{item.IsForced}";
            if (!dedup.TryGetValue(key, out var existing))
            {
                dedup[key] = item;
            }
            else if (!existing.ProviderName.Contains(item.ProviderName, StringComparison.OrdinalIgnoreCase))
            {
                dedup[key] = existing with { ProviderName = $"{existing.ProviderName} + {item.ProviderName}" };
            }
        }

        return dedup.Values
            .OrderByDescending(x => x.MatchScore)
            .ThenByDescending(x => x.Rating)
            .ThenByDescending(x => x.DownloadCount)
            .ToList();
    }

    private static (double Score, MatchConfidence Confidence, string Reason) Score(
        SubtitleCandidate c,
        SubtitleQuery query,
        ParsedMediaIdentity? parsed,
        List<string> preferredLanguages,
        double? targetFps)
    {
        double score = 0;
        var reasons = new List<string>();
        bool exactEvidence = false;
        bool strongEvidence = false;

        // 1. Exact video hash match (highest accuracy)
        if (c.MovieHashMatched)
        {
            score += 100;
            exactEvidence = true;
            reasons.Add("Exact moviehash match");
        }

        // Exact local stem match alongside video
        if (c.ProviderId == "local" && !string.IsNullOrWhiteSpace(query.LocalVideoPath))
        {
            var vStem = Path.GetFileNameWithoutExtension(query.LocalVideoPath);
            var cStem = Path.GetFileNameWithoutExtension(c.Name);
            if (cStem.Equals(vStem, StringComparison.OrdinalIgnoreCase) ||
                cStem.StartsWith(vStem + ".", StringComparison.OrdinalIgnoreCase))
            {
                score += 85;
                exactEvidence = true;
                reasons.Add("Local filename match");
            }
        }

        // 2. Exact IMDb / TMDB identity
        if (!string.IsNullOrWhiteSpace(query.ImdbId) && !string.IsNullOrWhiteSpace(c.ImdbId) &&
            NormalizeImdb(query.ImdbId) == NormalizeImdb(c.ImdbId))
        {
            score += 45;
            strongEvidence = true;
            reasons.Add("IMDb match");
        }
        else if (!string.IsNullOrWhiteSpace(query.TmdbId) && !string.IsNullOrWhiteSpace(c.TmdbId) &&
                 query.TmdbId.Trim() == c.TmdbId.Trim())
        {
            score += 45;
            strongEvidence = true;
            reasons.Add("TMDB match");
        }

        // 3. Matching season & episode
        var wantS = query.Season ?? parsed?.Season;
        var wantE = query.Episode ?? parsed?.Episode;
        var cParsed = MediaMetadataService.ParseFilename(c.ReleaseInfo ?? c.Name);
        var gotS = c.Season ?? cParsed.Season;
        var gotE = c.Episode ?? cParsed.Episode;

        if (wantS.HasValue && wantE.HasValue)
        {
            if (gotS == wantS && gotE == wantE)
            {
                score += 35;
                strongEvidence = true;
                reasons.Add($"S{wantS:00}E{wantE:00} match");
            }
            else if (gotS.HasValue || gotE.HasValue)
            {
                score -= 50;
                reasons.Add("Episode mismatch");
            }
        }

        // 4. Matching release group
        var candText = (c.ReleaseInfo ?? "") + " " + c.Name;
        if (!string.IsNullOrWhiteSpace(parsed?.ReleaseGroup) &&
            candText.Contains(parsed.ReleaseGroup, StringComparison.OrdinalIgnoreCase))
        {
            score += 30;
            strongEvidence = true;
            reasons.Add($"Group {parsed.ReleaseGroup}");
        }

        // 5. Matching source (WEB-DL/BluRay) and resolution
        if (!string.IsNullOrWhiteSpace(parsed?.Source) &&
            candText.Contains(parsed.Source, StringComparison.OrdinalIgnoreCase))
        {
            score += 18;
            reasons.Add(parsed.Source);
        }
        if (!string.IsNullOrWhiteSpace(parsed?.Resolution) &&
            candText.Contains(parsed.Resolution, StringComparison.OrdinalIgnoreCase))
        {
            score += 10;
            reasons.Add(parsed.Resolution);
        }

        // Title token overlap (never alone promoted to Exact!)
        var wantTitle = !string.IsNullOrWhiteSpace(query.Title) ? query.Title : parsed?.Title;
        if (!string.IsNullOrWhiteSpace(wantTitle))
        {
            var overlap = TokenOverlap(wantTitle, candText);
            score += overlap * 20;
            if (overlap >= 0.7) reasons.Add("Title match");
        }

        // 6. Language preference order
        var langIdx = preferredLanguages.FindIndex(l => l.Equals(c.LanguageCode, StringComparison.OrdinalIgnoreCase));
        if (langIdx >= 0) score += Math.Max(4, 14 - langIdx * 3);

        // 7. FPS match when reliable
        if (targetFps is > 10 && c.Fps is > 10)
        {
            if (Math.Abs(targetFps.Value - c.Fps.Value) <= 0.15)
            {
                score += 12;
                reasons.Add($"FPS {c.Fps:0.###}");
            }
            else
            {
                score -= 8;
                reasons.Add($"FPS differs ({c.Fps:0.###})");
            }
        }

        // 8. Rating & download popularity tie-breakers
        score += Math.Clamp(c.Rating, 0, 10) * 0.6;
        if (c.DownloadCount > 0) score += Math.Min(8, Math.Log10(c.DownloadCount + 1) * 1.8);

        MatchConfidence conf;
        if (exactEvidence && score >= 85)
            conf = MatchConfidence.Exact;
        else if (strongEvidence && score >= 55)
            conf = MatchConfidence.High;
        else if (score >= 28)
            conf = MatchConfidence.Possible;
        else
            conf = MatchConfidence.Low;

        // Guardrail: title-only matches are never labeled Exact.
        if (!exactEvidence && conf == MatchConfidence.Exact)
            conf = MatchConfidence.High;

        return (score, conf, reasons.Count > 0 ? string.Join(" • ", reasons) : "Title/metadata candidate");
    }

    private static string NormalizeImdb(string imdb) => imdb.Trim().TrimStart('t', 'T').TrimStart('0');

    private static string NormalizeKey(string text)
        => Regex.Replace(text.ToLowerInvariant(), @"[^a-z0-9\p{L}]+", "");

    private static double TokenOverlap(string queryTitle, string candidateText)
    {
        var qTokens = Regex.Matches(queryTitle.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value).Where(t => t.Length > 1).Distinct().ToArray();
        if (qTokens.Length == 0) return 0;
        var cLower = candidateText.ToLowerInvariant();
        int matched = qTokens.Count(t => cLower.Contains(t, StringComparison.Ordinal));
        return (double)matched / qTokens.Length;
    }
}
