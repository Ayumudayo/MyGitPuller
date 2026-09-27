using GitPuller;

namespace GitPuller_WinUI.Services;

internal sealed class RepositoryInventoryRootState : IDisposable
{
    private RepositoryInventoryMutationTracker? mutationTracker;

    public RepositoryInventoryRootState(string libraryRoot, long rootGeneration, string scanPolicyFingerprint)
    {
        LibraryRoot = libraryRoot;
        RootGeneration = rootGeneration;
        ScanPolicyFingerprint = scanPolicyFingerprint;
    }

    public string LibraryRoot { get; }
    public long RootGeneration { get; }
    public long DirtyGeneration { get; set; }
    public long PublishedGeneration { get; set; }
    public RepositoryInventoryDirtyKind DirtyKind { get; set; } = RepositoryInventoryDirtyKind.Topology;
    public RepositoryInventoryInvalidationReason? LastInvalidationReason { get; set; }
    public string ScanPolicyFingerprint { get; set; }
    public RepositoryInventory? Snapshot { get; set; }
    public RepositoryScanMetrics? Metrics { get; set; }
    public DateTimeOffset ScannedAt { get; set; }
    public bool WatcherAvailable { get; set; }
    public bool WatcherRecoveryRescanRequired { get; set; }
    public IRepositoryInventoryWatcher? Watcher { get; set; }
    public long WatcherGeneration { get; set; }
    public CancellationTokenSource LifetimeCancellation { get; } = new();
    public Task<RepositoryInventoryScanPublishResult>? ScanTask { get; set; }

    // Coordinator callers access this while holding the coordinator gate, which
    // also serializes lazy initialization and all tracker mutations.
    public RepositoryInventoryMutationTracker GetMutationTracker(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        return mutationTracker ??= new RepositoryInventoryMutationTracker(LibraryRoot, timeProvider);
    }

    public void Dispose()
    {
        Watcher?.Dispose();
        if (ScanTask is { IsCompleted: false } scanTask)
        {
            _ = scanTask.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                LifetimeCancellation,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        else
        {
            LifetimeCancellation.Dispose();
        }
    }
}

internal enum RepositoryInventoryScanPublishResultKind
{
    Published,
    DirtyRace,
    Retired
}

internal sealed record RepositoryInventoryScanPublishResult(
    RepositoryInventoryScanPublishResultKind Kind,
    RepositoryInventoryCandidate? Candidate = null)
{
    public static RepositoryInventoryScanPublishResult DirtyRace { get; } = new(RepositoryInventoryScanPublishResultKind.DirtyRace);
    public static RepositoryInventoryScanPublishResult Retired { get; } = new(RepositoryInventoryScanPublishResultKind.Retired);

    public static RepositoryInventoryScanPublishResult Published(RepositoryInventoryCandidate candidate)
    {
        return new RepositoryInventoryScanPublishResult(RepositoryInventoryScanPublishResultKind.Published, candidate);
    }
}
