using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     AB#11118: serialises the operations that change what a workload runs - deploy, undeploy and the chart version
///     write - per workload within this controller process. Two concurrent deploys of an agent host would otherwise
///     rotate its host client twice and could reach the operator in the opposite order: the release would then run
///     with the secret of the first rotation, which the second one already replaced. Operations on different
///     workloads still run in parallel.
/// </summary>
/// <remarks>
///     Not re-entrant: an operation that holds the lock of a workload must not call another locked operation of the
///     same workload. In-process only - the controller runs as one replica per cluster; a second replica would need a
///     distributed lock.
/// </remarks>
public sealed class WorkloadOperationLock
{
    /// <summary>The instance of the process; DI registers it, callers without DI fall back to it.</summary>
    public static WorkloadOperationLock Shared { get; } = new();

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Waits until no other operation of the workload runs and returns the handle that releases it.</summary>
    public async Task<IDisposable> AcquireAsync(string tenantId, OctoObjectId workloadRtId,
        CancellationToken cancellationToken = default)
    {
        var key = $"{tenantId}\n{workloadRtId}";
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                _entries[key] = entry;
            }

            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            Release(key, entry, held: false);
            throw;
        }

        return new Handle(this, key, entry);
    }

    /// <summary>The number of workloads with a waiting or running operation (tests: entries are removed again).</summary>
    internal int TrackedCount
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    private void Release(string key, Entry entry, bool held)
    {
        if (held)
        {
            entry.Semaphore.Release();
        }

        lock (_entries)
        {
            entry.References--;
            if (entry.References == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References { get; set; }
    }

    private sealed class Handle(WorkloadOperationLock owner, string key, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(key, entry, held: true);
            }
        }
    }
}
