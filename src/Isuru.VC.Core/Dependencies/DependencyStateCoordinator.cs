namespace Isuru.VC.Core.Dependencies;

public sealed record DependencyChangedEvent(
    long Sequence,
    string Reason,
    bool RequiresHardwareReload,
    IReadOnlyList<string> AffectedToolIds,
    DateTimeOffset Timestamp);

/// <summary>
/// Centralized thread-safe event hub for Stage 9: guarantees that any dependency install,
/// update, repair, rollback, FFmpeg switch, or dependency-mode change triggers immediate
/// active executable re-resolution, hardware cache invalidation, and Convert dropdown reload
/// without requiring an application restart.
/// Uses monotonic sequence numbers so stale async scans can never overwrite newer reports.
/// </summary>
public sealed class DependencyStateCoordinator
{
    private long sequence;
    public long CurrentSequence => Interlocked.Read(ref sequence);

    public event Action<DependencyChangedEvent>? DependencyChanged;

    public DependencyChangedEvent NotifyChanged(
        string reason,
        bool requiresHardwareReload = true,
        params string[] affectedToolIds)
    {
        var seq = Interlocked.Increment(ref sequence);
        var evt = new DependencyChangedEvent(seq, reason, requiresHardwareReload, affectedToolIds, DateTimeOffset.UtcNow);
        DependencyChanged?.Invoke(evt);
        return evt;
    }

    public bool IsCurrent(long observedSequence) => observedSequence >= Interlocked.Read(ref sequence);
}
