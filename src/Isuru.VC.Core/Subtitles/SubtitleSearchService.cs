namespace Isuru.VC.Core.Subtitles;

public sealed record SubtitleSearchOutcome(
    IReadOnlyList<SubtitleCandidate> Results,
    IReadOnlyList<string> ProviderWarnings);

public sealed class SubtitleSearchService
{
    private readonly IReadOnlyList<ISubtitleProvider> providers;

    public SubtitleSearchService(IEnumerable<ISubtitleProvider> providers)
    {
        this.providers = providers.ToList();
    }

    public IReadOnlyList<ISubtitleProvider> Providers => providers;

    public ISubtitleProvider? GetProvider(string providerId)
        => providers.FirstOrDefault(p => p.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<ProviderStatus>> GetStatusesAsync(CancellationToken token = default)
    {
        var list = new List<ProviderStatus>();
        foreach (var p in providers)
            list.Add(await p.GetProviderStatusAsync(token));
        return list;
    }

    public async Task<SubtitleSearchOutcome> SearchAsync(
        SubtitleQuery query,
        MediaInspectionResult? inspection = null,
        CancellationToken token = default)
    {
        var all = new List<SubtitleCandidate>();
        var warnings = new List<string>();

        var enabled = providers.Where(p => p.IsEnabled).ToArray();
        if (enabled.Length == 0)
            return new SubtitleSearchOutcome([], ["No subtitle providers are enabled."]);

        var tasks = enabled.Select(async provider =>
        {
            try
            {
                var found = await provider.SearchAsync(query, token);
                return (provider.ProviderName, Found: found, Error: (string?)null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (provider.ProviderName, Found: (IReadOnlyList<SubtitleCandidate>)[], Error: ex.Message);
            }
        });

        var results = await Task.WhenAll(tasks);
        foreach (var r in results)
        {
            all.AddRange(r.Found);
            if (!string.IsNullOrWhiteSpace(r.Error))
                warnings.Add($"{r.ProviderName}: {r.Error}");
        }

        var ranked = SubtitleMatcher.RankAndDeduplicate(all, query, inspection);
        return new SubtitleSearchOutcome(ranked, warnings);
    }
}
