namespace GitPuller_WinUI.Services;

/// <summary>
/// Owns the live inventory roots and their activation generations.
/// The coordinator serializes calls while holding its gate.
/// </summary>
internal sealed class RepositoryInventoryStateStore
{
    private readonly Dictionary<string, RepositoryInventoryRootState> roots = new(StringComparer.OrdinalIgnoreCase);
    private long nextRootGeneration;
    private RepositoryInventoryStamp? activeStamp;

    public RepositoryInventoryStamp? ActiveStamp => activeStamp;

    public bool TryGet(string normalizedLibraryRoot, out RepositoryInventoryRootState state)
    {
        return roots.TryGetValue(normalizedLibraryRoot, out state!);
    }

    public RepositoryInventoryRootState? Get(string normalizedLibraryRoot)
    {
        return roots.GetValueOrDefault(normalizedLibraryRoot);
    }

    public RepositoryInventoryRootState GetOrCreate(
        string normalizedLibraryRoot,
        string scanPolicyFingerprint)
    {
        if (roots.TryGetValue(normalizedLibraryRoot, out var existing))
        {
            return existing;
        }

        var state = new RepositoryInventoryRootState(
            normalizedLibraryRoot,
            Interlocked.Increment(ref nextRootGeneration),
            scanPolicyFingerprint);
        roots.Add(normalizedLibraryRoot, state);
        return state;
    }

    public bool IsCurrent(RepositoryInventoryRootState state)
    {
        return roots.TryGetValue(state.LibraryRoot, out var current)
            && ReferenceEquals(current, state);
    }

    public bool TryActivate(
        RepositoryInventoryCandidate candidate,
        Func<string, string> normalizePath,
        out RepositoryInventoryRootState? previousState)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(normalizePath);
        previousState = null;

        var root = normalizePath(candidate.Stamp.LibraryRoot);
        if (!roots.TryGetValue(root, out var state)
            || state.RootGeneration != candidate.Stamp.RootGeneration
            || state.DirtyKind != RepositoryInventoryDirtyKind.None
            || state.DirtyGeneration != candidate.Stamp.SnapshotGeneration
            || state.Snapshot is null)
        {
            return false;
        }

        if (activeStamp is { } previous
            && (!string.Equals(
                    normalizePath(previous.LibraryRoot),
                    root,
                    StringComparison.OrdinalIgnoreCase)
                || previous.RootGeneration != candidate.Stamp.RootGeneration)
            && roots.TryGetValue(normalizePath(previous.LibraryRoot), out previousState))
        {
            roots.Remove(previousState.LibraryRoot);
            previousState.LifetimeCancellation.Cancel();
        }

        activeStamp = candidate.Stamp;
        return true;
    }

    public RepositoryInventoryRootState? Discard(
        RepositoryInventoryCandidate candidate,
        Func<string, string> normalizePath)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(normalizePath);

        var root = normalizePath(candidate.Stamp.LibraryRoot);
        if (!roots.TryGetValue(root, out var state)
            || state.RootGeneration != candidate.Stamp.RootGeneration
            || (activeStamp is { } active
                && string.Equals(
                    normalizePath(active.LibraryRoot),
                    root,
                    StringComparison.OrdinalIgnoreCase)
                && active.RootGeneration == state.RootGeneration))
        {
            return null;
        }

        roots.Remove(root);
        state.LifetimeCancellation.Cancel();
        return state;
    }

    public RepositoryInventoryRootState[] RetireAll()
    {
        var states = roots.Values.ToArray();
        roots.Clear();
        activeStamp = null;
        foreach (var state in states)
        {
            state.LifetimeCancellation.Cancel();
        }

        return states;
    }
}
