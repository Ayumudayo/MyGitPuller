namespace GitPuller;

/// <summary>
/// Path-free aggregate statistics for stale Git lock discovery and recovery.
/// Instances are owned by a repository result and accumulate across cleanup passes.
/// </summary>
public sealed class GitLockRecoveryMetrics
{
    private long scanElapsedTicks;
    private long scanPasses;
    private long gitAdminDirectoriesVisited;
    private long nestedDirectoriesVisited;
    private long lockCandidates;
    private long ageGatedSkips;
    private long activeOwnerProbes;
    private long unknownOwnerProbes;
    private long deletionLeasesAcquired;
    private long deleteSuccesses;
    private long retainedFiles;
    private long incompleteScanDiagnostics;

    public TimeSpan ScanElapsed => TimeSpan.FromTicks(Interlocked.Read(ref scanElapsedTicks));
    public long ScanPasses => Interlocked.Read(ref scanPasses);
    public long GitAdminDirectoriesVisited => Interlocked.Read(ref gitAdminDirectoriesVisited);
    public long NestedDirectoriesVisited => Interlocked.Read(ref nestedDirectoriesVisited);
    public long LockCandidates => Interlocked.Read(ref lockCandidates);
    public long AgeGatedSkips => Interlocked.Read(ref ageGatedSkips);
    public long ActiveOwnerProbes => Interlocked.Read(ref activeOwnerProbes);
    public long UnknownOwnerProbes => Interlocked.Read(ref unknownOwnerProbes);
    public long DeletionLeasesAcquired => Interlocked.Read(ref deletionLeasesAcquired);
    public long DeleteSuccesses => Interlocked.Read(ref deleteSuccesses);
    public long RetainedFiles => Interlocked.Read(ref retainedFiles);
    public long IncompleteScanDiagnostics => Interlocked.Read(ref incompleteScanDiagnostics);

    internal void AddScan(TimeSpan elapsed, long adminDirectories, long nestedDirectories, long candidates, long incompleteDiagnostics)
    {
        Interlocked.Increment(ref scanPasses);
        Interlocked.Add(ref scanElapsedTicks, elapsed.Ticks);
        Interlocked.Add(ref gitAdminDirectoriesVisited, adminDirectories);
        Interlocked.Add(ref nestedDirectoriesVisited, nestedDirectories);
        Interlocked.Add(ref lockCandidates, candidates);
        Interlocked.Add(ref incompleteScanDiagnostics, incompleteDiagnostics);
    }

    internal void RecordAgeGatedSkip() => Interlocked.Increment(ref ageGatedSkips);

    internal void RecordOwnerProbe(GitLockOwnerState state)
    {
        switch (state)
        {
            case GitLockOwnerState.Active:
                Interlocked.Increment(ref activeOwnerProbes);
                break;
            case GitLockOwnerState.ExclusiveDeletionLeaseAcquired:
                Interlocked.Increment(ref deletionLeasesAcquired);
                break;
            default:
                Interlocked.Increment(ref unknownOwnerProbes);
                break;
        }
    }

    internal void RecordUnknownOwnerProbe() => Interlocked.Increment(ref unknownOwnerProbes);
    internal void RecordDeleteSuccess() => Interlocked.Increment(ref deleteSuccesses);
    internal void RecordRetainedFile() => Interlocked.Increment(ref retainedFiles);
}
