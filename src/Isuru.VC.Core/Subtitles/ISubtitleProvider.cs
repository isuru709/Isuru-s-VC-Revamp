namespace Isuru.VC.Core.Subtitles;

public interface ISubtitleProvider
{
    string ProviderId { get; }
    string ProviderName { get; }
    bool IsOnline { get; }
    bool IsEnabled { get; set; }

    Task<IReadOnlyList<SubtitleCandidate>> SearchAsync(SubtitleQuery query, CancellationToken token = default);
    Task<(byte[] Content, string FileName)> DownloadAsync(SubtitleCandidate candidate, CancellationToken token = default);
    Task<(bool Valid, string Message)> ValidateConfigurationAsync(CancellationToken token = default);
    Task<ProviderStatus> GetProviderStatusAsync(CancellationToken token = default);
}
