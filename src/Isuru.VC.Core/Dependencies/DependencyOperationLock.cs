namespace Isuru.VC.Core.Dependencies;

/// <summary>
/// Shared synchronization gate preventing dependency/FFmpeg/mpv/plugin updates from
/// racing with active media jobs (conversion, download, subtitle merge, playback) or each other.
/// </summary>
public sealed class DependencyOperationLock
{
    private readonly object sync = new();
    private readonly Dictionary<Guid, string> activeJobs = new();
    private string? activeUpdateOperation;

    public bool HasActiveMediaJobs
    {
        get { lock (sync) return activeJobs.Count > 0; }
    }

    public bool HasActiveUpdate
    {
        get { lock (sync) return activeUpdateOperation != null; }
    }

    public string? ActiveUpdateName
    {
        get { lock (sync) return activeUpdateOperation; }
    }

    public IReadOnlyList<string> ActiveJobNames
    {
        get { lock (sync) return activeJobs.Values.ToArray(); }
    }

    public IDisposable AcquireMediaJobLease(string jobDescription)
    {
        lock (sync)
        {
            if (activeUpdateOperation != null)
                throw new InvalidOperationException($"Cannot start '{jobDescription}' while dependency update '{activeUpdateOperation}' is in progress. Wait for the update to finish.");
            var id = Guid.NewGuid();
            activeJobs[id] = jobDescription;
            return new Lease(() => ReleaseMediaJob(id));
        }
    }

    public IDisposable AcquireUpdateLease(string updateDescription)
    {
        lock (sync)
        {
            if (activeUpdateOperation != null)
                throw new InvalidOperationException($"Another dependency update ('{activeUpdateOperation}') is already in progress.");
            if (activeJobs.Count > 0)
            {
                var jobs = string.Join(", ", activeJobs.Values.Distinct());
                throw new InvalidOperationException($"Cannot run '{updateDescription}' while active media job(s) are running ({jobs}). Stop or wait for them first.");
            }
            activeUpdateOperation = updateDescription;
            return new Lease(ReleaseUpdate);
        }
    }

    private void ReleaseMediaJob(Guid id)
    {
        lock (sync) activeJobs.Remove(id);
    }

    private void ReleaseUpdate()
    {
        lock (sync) activeUpdateOperation = null;
    }

    private sealed class Lease(Action onDispose) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                onDispose();
        }
    }
}
