using GitPuller;

namespace GitPuller_WinUI.Services;

public enum RepositoryInventoryFreshness
{
    PreferFresh,
    ForceRescan
}

public enum RepositoryInventoryDirtyKind
{
    None,
    Metadata,
    Topology
}

public enum RepositoryInventoryInvalidationReason
{
    WatcherMetadataChanged,
    WatcherTopologyChanged,
    WatcherUnavailable,
    WatcherOverflow,
    ScanPolicyChanged,
    SessionMaximumAge,
    MutationDeltaFailed,
    ExplicitForceRescan
}

public readonly record struct RepositoryInventoryStamp(
    string LibraryRoot,
    long RootGeneration,
    long SnapshotGeneration);

public sealed record RepositoryInventoryCandidate(
    RepositoryInventory Inventory,
    RepositoryScanMetrics Metrics,
    RepositoryInventoryStamp Stamp);

public sealed record RepositoryInventoryMutation(
    Guid Id,
    string LibraryRoot,
    IReadOnlyList<string> ExpectedPaths,
    RepositoryInventoryStamp Stamp);

internal interface IRepositoryInventoryScanner
{
    RepositoryScanResult Scan(LibraryConfig config, CancellationToken cancellationToken);
}

internal sealed class CoreRepositoryInventoryScanner : IRepositoryInventoryScanner
{
    private readonly GitRepositoryScanner scanner;

    public CoreRepositoryInventoryScanner(GitRepositoryScanner scanner)
    {
        this.scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
    }

    public RepositoryScanResult Scan(LibraryConfig config, CancellationToken cancellationToken)
    {
        return scanner.ScanLibraryRoot(
            config.LibraryRoot,
            GitRepositoryScanPolicy.FromConfig(config),
            cancellationToken);
    }
}

public sealed class RepositoryInventoryCoordinator : IDisposable
{
    private static readonly TimeSpan DefaultSessionMaximumAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MutationEventGracePeriod = TimeSpan.FromSeconds(5);

    private readonly object gate = new();
    private readonly IRepositoryInventoryScanner scanner;
    private readonly IRepositoryInventoryWatcherFactory watcherFactory;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan sessionMaximumAge;
    private readonly RepositoryInventoryStateStore stateStore = new();
    private bool disposed;

    public RepositoryInventoryCoordinator(
        GitRepositoryScanner? scanner = null,
        TimeProvider? timeProvider = null,
        TimeSpan? sessionMaximumAge = null)
        : this(
            new CoreRepositoryInventoryScanner(scanner ?? new GitRepositoryScanner()),
            FileSystemRepositoryInventoryWatcherFactory.Instance,
            timeProvider ?? TimeProvider.System,
            sessionMaximumAge ?? DefaultSessionMaximumAge)
    {
    }

    internal RepositoryInventoryCoordinator(
        IRepositoryInventoryScanner scanner,
        IRepositoryInventoryWatcherFactory watcherFactory,
        TimeProvider timeProvider,
        TimeSpan sessionMaximumAge)
    {
        this.scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        this.watcherFactory = watcherFactory ?? throw new ArgumentNullException(nameof(watcherFactory));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        if (sessionMaximumAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(sessionMaximumAge));
        }

        this.sessionMaximumAge = sessionMaximumAge;
    }

    public RepositoryInventoryStamp? ActiveStamp
    {
        get
        {
            lock (gate)
            {
                return stateStore.ActiveStamp;
            }
        }
    }

    public async Task<RepositoryInventoryCandidate> GetCandidateAsync(
        LibraryConfig config,
        RepositoryInventoryFreshness freshness,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.LibraryRoot);

        var normalizedConfig = CloneConfig(config);
        var forceRescan = freshness == RepositoryInventoryFreshness.ForceRescan;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<RepositoryInventoryScanPublishResult> scanTask;
            RepositoryInventoryRootState state;
            CancellationToken stateLifetimeToken;

            lock (gate)
            {
                ThrowIfDisposed();
                state = GetOrCreateState(normalizedConfig);
                EnsureWatcherAvailable(state);
                stateLifetimeToken = state.LifetimeCancellation.Token;
                ApplyScanPolicy(state, normalizedConfig);
                RemoveExpiredMutationLeases(state);

                if (state.ScanTask is not null)
                {
                    scanTask = state.ScanTask;
                }
                else if (!forceRescan && CanReuseSnapshot(state))
                {
                    return CreateCachedCandidate(state);
                }
                else
                {
                    if (forceRescan)
                    {
                        state.LastInvalidationReason = RepositoryInventoryInvalidationReason.ExplicitForceRescan;
                    }
                    else if (state.Snapshot is not null
                        && timeProvider.GetUtcNow() - state.ScannedAt > sessionMaximumAge)
                    {
                        state.LastInvalidationReason = RepositoryInventoryInvalidationReason.SessionMaximumAge;
                    }

                    var scanGeneration = state.DirtyGeneration;
                    scanTask = ScanAndPublishAsync(state, normalizedConfig, scanGeneration);
                    state.ScanTask = scanTask;
                }
            }

            RepositoryInventoryScanPublishResult publishResult;
            try
            {
                publishResult = await scanTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (gate)
                {
                    if (ReferenceEquals(state.ScanTask, scanTask) && scanTask.IsCompleted)
                    {
                        state.ScanTask = null;
                    }
                }
            }

            forceRescan = false;
            if (publishResult.Kind == RepositoryInventoryScanPublishResultKind.Published)
            {
                return publishResult.Candidate!;
            }

            if (publishResult.Kind == RepositoryInventoryScanPublishResultKind.Retired)
            {
                throw new OperationCanceledException(
                    "The repository inventory root was retired before its scan could be published.",
                    innerException: null,
                    stateLifetimeToken);
            }

            // A watcher event raced the scan. Only this outcome may retry against the
            // new dirty generation; a retired root must never be recreated by this call.
        }
    }

    public bool TryActivate(RepositoryInventoryCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        RepositoryInventoryRootState? previousState;

        lock (gate)
        {
            ThrowIfDisposed();
            if (!stateStore.TryActivate(candidate, NormalizePath, out previousState))
            {
                return false;
            }
        }

        previousState?.Dispose();
        return true;
    }

    public void DiscardCandidate(RepositoryInventoryCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        RepositoryInventoryRootState? discarded;

        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            discarded = stateStore.Discard(candidate, NormalizePath);
        }

        discarded?.Dispose();
    }

    public RepositoryInventoryCandidate? TryGetSnapshot(string libraryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        lock (gate)
        {
            if (disposed)
            {
                return null;
            }

            var state = stateStore.Get(NormalizePath(libraryRoot));
            return state is { Snapshot: not null }
                ? CreateCandidate(state, state.Snapshot, state.Metrics!)
                : null;
        }
    }

    public RepositoryInventoryMutation BeginMutation(string libraryRoot, params string[] expectedPaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        lock (gate)
        {
            ThrowIfDisposed();
            var root = NormalizePath(libraryRoot);
            var state = stateStore.Get(root);
            var stamp = state is null
                ? new RepositoryInventoryStamp(root, RootGeneration: 0, SnapshotGeneration: 0)
                : CreateStamp(state);
            var mutation = new RepositoryInventoryMutation(
                Guid.NewGuid(),
                root,
                (expectedPaths ?? [])
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(NormalizePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                stamp);
            state?.ActiveMutations.Add(mutation.Id, mutation);
            return mutation;
        }
    }

    public bool TryApplyAddedRepository(
        RepositoryInventoryMutation mutation,
        RepositoryDescriptor repository,
        out RepositoryInventoryCandidate? candidate)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        ArgumentNullException.ThrowIfNull(repository);

        lock (gate)
        {
            candidate = null;
            if (disposed
                || !stateStore.TryGet(NormalizePath(mutation.LibraryRoot), out var state)
                || !state.ActiveMutations.Remove(mutation.Id)
                || state.RootGeneration != mutation.Stamp.RootGeneration
                || state.DirtyGeneration != mutation.Stamp.SnapshotGeneration
                || state.Snapshot is null
                || !PathsEqual(state.LibraryRoot, mutation.LibraryRoot))
            {
                MarkDirtyUnderLock(mutation.LibraryRoot, RepositoryInventoryInvalidationReason.MutationDeltaFailed);
                return false;
            }

            var repositories = state.Snapshot.Repositories
                .Where(existing => !PathsEqual(existing.Path, repository.Path))
                .Append(repository)
                .OrderBy(existing => existing.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            state.Snapshot = new RepositoryInventory(state.LibraryRoot, repositories);
            state.Metrics = state.Metrics! with
            {
                RepositoriesFound = repositories.Length,
                InventorySource = "winui-management-delta"
            };
            AddCompletedMutationLease(state, mutation);
            candidate = CreateCandidate(state, state.Snapshot, state.Metrics);
            return true;
        }
    }

    public RepositoryInventoryCandidate? CompleteMutation(RepositoryInventoryMutation mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        lock (gate)
        {
            if (disposed
                || !stateStore.TryGet(NormalizePath(mutation.LibraryRoot), out var state)
                || !state.ActiveMutations.Remove(mutation.Id)
                || state.RootGeneration != mutation.Stamp.RootGeneration)
            {
                return null;
            }

            AddCompletedMutationLease(state, mutation);
            return state.Snapshot is null
                ? null
                : CreateCandidate(state, state.Snapshot, state.Metrics!);
        }
    }

    public void AbortMutation(RepositoryInventoryMutation mutation, bool markDirty = false)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        lock (gate)
        {
            if (disposed || !stateStore.TryGet(NormalizePath(mutation.LibraryRoot), out var state))
            {
                return;
            }

            state.ActiveMutations.Remove(mutation.Id);
            if (markDirty)
            {
                MarkDirtyState(state, RepositoryInventoryDirtyKind.Topology, RepositoryInventoryInvalidationReason.MutationDeltaFailed);
            }
        }
    }

    public void MarkDirty(string libraryRoot, RepositoryInventoryInvalidationReason reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        lock (gate)
        {
            if (!disposed)
            {
                MarkDirtyUnderLock(libraryRoot, reason);
            }
        }
    }

    public void Dispose()
    {
        RepositoryInventoryRootState[] states;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            states = stateStore.RetireAll();
        }

        foreach (var state in states)
        {
            state.Dispose();
        }
    }

    private RepositoryInventoryRootState GetOrCreateState(LibraryConfig config)
    {
        var root = NormalizePath(config.LibraryRoot);
        if (stateStore.TryGet(root, out var existing))
        {
            return existing;
        }

        var state = stateStore.GetOrCreate(
            root,
            CreatePolicyFingerprint(config));

        return state;
    }

    private void EnsureWatcherAvailable(RepositoryInventoryRootState state)
    {
        if (state.WatcherAvailable && state.Watcher is not null)
        {
            return;
        }

        state.Watcher?.Dispose();
        state.Watcher = null;
        state.WatcherAvailable = false;
        var watcherGeneration = ++state.WatcherGeneration;
        IRepositoryInventoryWatcher? watcher = null;

        try
        {
            watcher = watcherFactory.TryCreate(
                state.LibraryRoot,
                change => HandleWatcherChange(state.LibraryRoot, state.RootGeneration, watcherGeneration, change));
            if (watcher is null)
            {
                state.LastInvalidationReason = RepositoryInventoryInvalidationReason.WatcherUnavailable;
                state.WatcherRecoveryRescanRequired = true;
                return;
            }

            // Publish before Start so synchronous startup errors are associated with
            // this generation and cannot be overwritten by the successful return path.
            state.Watcher = watcher;
            watcher.Start();
            if (stateStore.IsCurrent(state)
                && state.WatcherGeneration == watcherGeneration
                && ReferenceEquals(state.Watcher, watcher))
            {
                state.WatcherAvailable = true;
                if (state.WatcherRecoveryRescanRequired)
                {
                    state.WatcherRecoveryRescanRequired = false;
                    MarkDirtyState(
                        state,
                        RepositoryInventoryDirtyKind.Topology,
                        RepositoryInventoryInvalidationReason.WatcherOverflow);
                }
            }
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or ArgumentException)
        {
            watcher?.Dispose();
            if (state.WatcherGeneration == watcherGeneration)
            {
                state.Watcher = null;
                state.WatcherGeneration++;
                state.WatcherAvailable = false;
            }

            state.LastInvalidationReason = RepositoryInventoryInvalidationReason.WatcherUnavailable;
            state.WatcherRecoveryRescanRequired = true;
        }
    }

    private void ApplyScanPolicy(RepositoryInventoryRootState state, LibraryConfig config)
    {
        var fingerprint = CreatePolicyFingerprint(config);
        if (string.Equals(state.ScanPolicyFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }

        state.ScanPolicyFingerprint = fingerprint;
        MarkDirtyState(
            state,
            RepositoryInventoryDirtyKind.Topology,
            RepositoryInventoryInvalidationReason.ScanPolicyChanged);
    }

    private bool CanReuseSnapshot(RepositoryInventoryRootState state)
    {
        return state.Snapshot is not null
            && state.DirtyKind == RepositoryInventoryDirtyKind.None
            && state.WatcherAvailable
            && timeProvider.GetUtcNow() - state.ScannedAt <= sessionMaximumAge;
    }

    private async Task<RepositoryInventoryScanPublishResult> ScanAndPublishAsync(
        RepositoryInventoryRootState state,
        LibraryConfig config,
        long scanGeneration)
    {
        var result = await Task.Run(
            () => scanner.Scan(config, state.LifetimeCancellation.Token),
            state.LifetimeCancellation.Token).ConfigureAwait(false);

        lock (gate)
        {
            if (disposed || !stateStore.IsCurrent(state))
            {
                return RepositoryInventoryScanPublishResult.Retired;
            }

            if (state.DirtyGeneration != scanGeneration)
            {
                return RepositoryInventoryScanPublishResult.DirtyRace;
            }

            state.Snapshot = result.Inventory;
            state.Metrics = result.Metrics with { InventorySource = "winui-full-scan" };
            state.ScannedAt = timeProvider.GetUtcNow();
            state.DirtyKind = RepositoryInventoryDirtyKind.None;
            state.PublishedGeneration = scanGeneration;
            return RepositoryInventoryScanPublishResult.Published(CreateCandidate(state, state.Snapshot, state.Metrics));
        }
    }

    private RepositoryInventoryCandidate CreateCachedCandidate(RepositoryInventoryRootState state)
    {
        return CreateCandidate(
            state,
            state.Snapshot!,
            state.Metrics! with { InventorySource = "winui-memory-cache" });
    }

    private static RepositoryInventoryCandidate CreateCandidate(
        RepositoryInventoryRootState state,
        RepositoryInventory inventory,
        RepositoryScanMetrics metrics)
    {
        return new RepositoryInventoryCandidate(inventory, metrics, CreateStamp(state));
    }

    private void HandleWatcherChange(
        string libraryRoot,
        long rootGeneration,
        long watcherGeneration,
        RepositoryWatcherChange change)
    {
        lock (gate)
        {
            if (disposed
                || !stateStore.TryGet(libraryRoot, out var state)
                || state.RootGeneration != rootGeneration
                || state.WatcherGeneration != watcherGeneration)
            {
                return;
            }

            RemoveExpiredMutationLeases(state);
            if (change.Kind == RepositoryWatcherChangeKind.Error)
            {
                state.WatcherAvailable = false;
                state.WatcherRecoveryRescanRequired = true;
                // Invalidate callbacks immediately, then let the next coordinator
                // request dispose/recreate the watcher outside the event callback.
                state.WatcherGeneration++;
                MarkDirtyState(
                    state,
                    RepositoryInventoryDirtyKind.Topology,
                    RepositoryInventoryInvalidationReason.WatcherOverflow);
                return;
            }

            if (IsCorrelatedMutationEvent(state, change))
            {
                return;
            }

            var dirtyKind = ClassifyChange(state, change);
            if (dirtyKind == RepositoryInventoryDirtyKind.None)
            {
                return;
            }

            MarkDirtyState(
                state,
                dirtyKind,
                dirtyKind == RepositoryInventoryDirtyKind.Metadata
                    ? RepositoryInventoryInvalidationReason.WatcherMetadataChanged
                    : RepositoryInventoryInvalidationReason.WatcherTopologyChanged);
        }
    }

    private static RepositoryInventoryDirtyKind ClassifyChange(
        RepositoryInventoryRootState state,
        RepositoryWatcherChange change)
    {
        var paths = new[] { change.Path, change.OldPath }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => NormalizePath(path!))
            .ToArray();

        foreach (var path in paths)
        {
            if (PathsEqual(path, LibraryConfigStore.GetDefaultConfigPath(state.LibraryRoot)))
            {
                return RepositoryInventoryDirtyKind.Topology;
            }

            foreach (var repository in state.Snapshot?.Repositories ?? [])
            {
                var repoPath = NormalizePath(repository.Path);
                if (PathsEqual(path, repoPath))
                {
                    return RepositoryInventoryDirtyKind.Topology;
                }

                if (!IsBelow(path, repoPath))
                {
                    continue;
                }

                var gitAdminPath = Path.Combine(repoPath, ".git");
                if (PathsEqual(path, gitAdminPath))
                {
                    // The .git entry can be either an admin directory or a gitdir
                    // pointer file for linked worktrees. Its replacement/removal
                    // changes repository topology in either representation.
                    return RepositoryInventoryDirtyKind.Topology;
                }

                if (PathsEqual(path, Path.Combine(gitAdminPath, "config")))
                {
                    return RepositoryInventoryDirtyKind.Metadata;
                }

                if (PathsEqual(path, Path.Combine(gitAdminPath, "commondir"))
                    || IsGitAdministrativeTopologyPath(gitAdminPath, path))
                {
                    return RepositoryInventoryDirtyKind.Topology;
                }

                // Ordinary Git data churn below a known repository does not change inventory.
                goto NextPath;
            }

            if (Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)
                || change.IsDirectory
                || change.Kind is RepositoryWatcherChangeKind.Deleted or RepositoryWatcherChangeKind.Renamed)
            {
                return RepositoryInventoryDirtyKind.Topology;
            }

        NextPath:
            ;
        }

        return RepositoryInventoryDirtyKind.None;
    }

    private static bool IsGitAdministrativeTopologyPath(string gitAdminPath, string path)
    {
        var worktreesPath = Path.Combine(gitAdminPath, "worktrees");
        var modulesPath = Path.Combine(gitAdminPath, "modules");
        return PathsEqual(path, worktreesPath)
            || IsBelow(path, worktreesPath)
            || PathsEqual(path, modulesPath)
            || IsBelow(path, modulesPath);
    }

    private bool IsCorrelatedMutationEvent(RepositoryInventoryRootState state, RepositoryWatcherChange change)
    {
        foreach (var mutation in state.ActiveMutations.Values.Concat(state.CompletedMutationLeases.Select(lease => lease.Mutation)))
        {
            if (IsMutationMatch(state.LibraryRoot, mutation, change.Path)
                || IsMutationMatch(state.LibraryRoot, mutation, change.OldPath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMutationMatch(
        string libraryRoot,
        RepositoryInventoryMutation mutation,
        string? eventPath)
    {
        if (string.IsNullOrWhiteSpace(eventPath))
        {
            return false;
        }

        var normalizedEventPath = NormalizePath(eventPath);
        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var configDirectory = Path.GetDirectoryName(configPath)!;
        if (PathsEqual(normalizedEventPath, configPath)
            || PathsEqual(normalizedEventPath, configDirectory)
            || PathsEqual(Path.GetDirectoryName(normalizedEventPath), configDirectory))
        {
            return true;
        }

        return mutation.ExpectedPaths.Any(expectedPath =>
            PathsEqual(normalizedEventPath, expectedPath)
            || IsBelow(normalizedEventPath, expectedPath)
            || (!PathsEqual(normalizedEventPath, libraryRoot)
                && IsBelow(expectedPath, normalizedEventPath)
                && IsBelow(normalizedEventPath, libraryRoot)));
    }

    private void AddCompletedMutationLease(RepositoryInventoryRootState state, RepositoryInventoryMutation mutation)
    {
        state.CompletedMutationLeases.Add(new RepositoryInventoryCompletedMutationLease(
            mutation,
            timeProvider.GetUtcNow() + MutationEventGracePeriod));
    }

    private void RemoveExpiredMutationLeases(RepositoryInventoryRootState state)
    {
        var now = timeProvider.GetUtcNow();
        state.CompletedMutationLeases.RemoveAll(lease => lease.ExpiresAt <= now);
    }

    private void MarkDirtyUnderLock(
        string libraryRoot,
        RepositoryInventoryInvalidationReason reason)
    {
        if (stateStore.TryGet(NormalizePath(libraryRoot), out var state))
        {
            MarkDirtyState(state, RepositoryInventoryDirtyKind.Topology, reason);
        }
    }

    private static void MarkDirtyState(
        RepositoryInventoryRootState state,
        RepositoryInventoryDirtyKind dirtyKind,
        RepositoryInventoryInvalidationReason reason)
    {
        state.DirtyGeneration++;
        state.DirtyKind = dirtyKind > state.DirtyKind ? dirtyKind : state.DirtyKind;
        state.LastInvalidationReason = reason;
    }

    private static string CreatePolicyFingerprint(LibraryConfig config)
    {
        return string.Join(
            "\n",
            GitRepositoryScanPolicy.FromConfig(config).ExcludedRelativePaths);
    }

    private static LibraryConfig CloneConfig(LibraryConfig config)
    {
        var root = NormalizePath(config.LibraryRoot);
        return new LibraryConfig
        {
            LibraryRoot = root,
            Categories = (config.Categories ?? []).ToList(),
            Repositories = (config.Repositories ?? []).ToList(),
            RemovedRepositories = (config.RemovedRepositories ?? []).ToList(),
            ExcludedPaths = GitRepositoryScanPolicy.FromConfig(config).ExcludedRelativePaths.ToList(),
            DefaultOptions = config.DefaultOptions ?? new GitPullerOptions()
        };
    }

    private static RepositoryInventoryStamp CreateStamp(RepositoryInventoryRootState state)
    {
        return new RepositoryInventoryStamp(
            state.LibraryRoot,
            state.RootGeneration,
            state.PublishedGeneration);
    }

    private static bool IsBelow(string path, string parent)
    {
        return path.StartsWith(
            parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathsEqual(string? left, string? right)
    {
        return !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        return string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
    }

}
