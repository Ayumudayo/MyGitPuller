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

internal enum RepositoryWatcherChangeKind
{
    Changed,
    Created,
    Deleted,
    Renamed,
    Error
}

internal sealed record RepositoryWatcherChange(
    RepositoryWatcherChangeKind Kind,
    string? Path,
    string? OldPath = null,
    bool IsDirectory = false);

internal interface IRepositoryInventoryWatcher : IDisposable
{
    void Start();
}

internal interface IRepositoryInventoryWatcherFactory
{
    IRepositoryInventoryWatcher? TryCreate(
        string libraryRoot,
        Action<RepositoryWatcherChange> onChanged);
}

internal sealed class FileSystemRepositoryInventoryWatcherFactory : IRepositoryInventoryWatcherFactory
{
    public static FileSystemRepositoryInventoryWatcherFactory Instance { get; } = new();

    private FileSystemRepositoryInventoryWatcherFactory()
    {
    }

    public IRepositoryInventoryWatcher? TryCreate(
        string libraryRoot,
        Action<RepositoryWatcherChange> onChanged)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(onChanged);

        try
        {
            if (!Directory.Exists(libraryRoot))
            {
                return null;
            }

            return new FileSystemRepositoryInventoryWatcher(libraryRoot, onChanged);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed class FileSystemRepositoryInventoryWatcher : IRepositoryInventoryWatcher
    {
        private readonly FileSystemWatcher watcher;
        private readonly Action<RepositoryWatcherChange> onChanged;
        private bool disposed;

        public FileSystemRepositoryInventoryWatcher(
            string libraryRoot,
            Action<RepositoryWatcherChange> onChanged)
        {
            this.onChanged = onChanged;
            watcher = new FileSystemWatcher(libraryRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.DirectoryName
                    | NotifyFilters.FileName
                    | NotifyFilters.LastWrite
                    | NotifyFilters.CreationTime,
                EnableRaisingEvents = false
            };
            watcher.Changed += OnChanged;
            watcher.Created += OnCreated;
            watcher.Deleted += OnDeleted;
            watcher.Renamed += OnRenamed;
            watcher.Error += OnError;
        }

        public void Start()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            watcher.EnableRaisingEvents = true;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnChanged;
            watcher.Created -= OnCreated;
            watcher.Deleted -= OnDeleted;
            watcher.Renamed -= OnRenamed;
            watcher.Error -= OnError;
            watcher.Dispose();
            disposed = true;
        }

        private void OnChanged(object sender, FileSystemEventArgs args)
        {
            Publish(RepositoryWatcherChangeKind.Changed, args.FullPath);
        }

        private void OnCreated(object sender, FileSystemEventArgs args)
        {
            Publish(RepositoryWatcherChangeKind.Created, args.FullPath);
        }

        private void OnDeleted(object sender, FileSystemEventArgs args)
        {
            onChanged(new RepositoryWatcherChange(
                RepositoryWatcherChangeKind.Deleted,
                args.FullPath,
                IsDirectory: true));
        }

        private void OnRenamed(object sender, RenamedEventArgs args)
        {
            onChanged(new RepositoryWatcherChange(
                RepositoryWatcherChangeKind.Renamed,
                args.FullPath,
                args.OldFullPath,
                Directory.Exists(args.FullPath)));
        }

        private void OnError(object sender, ErrorEventArgs args)
        {
            onChanged(new RepositoryWatcherChange(RepositoryWatcherChangeKind.Error, Path: null));
        }

        private void Publish(RepositoryWatcherChangeKind kind, string path)
        {
            onChanged(new RepositoryWatcherChange(kind, path, IsDirectory: Directory.Exists(path)));
        }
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
    private readonly Dictionary<string, RootState> roots = new(StringComparer.OrdinalIgnoreCase);
    private long nextRootGeneration;
    private RepositoryInventoryStamp? activeStamp;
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
                return activeStamp;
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
            Task<ScanPublishResult> scanTask;
            RootState state;
            CancellationToken stateLifetimeToken;

            lock (gate)
            {
                ThrowIfDisposed();
                state = GetOrCreateState(normalizedConfig);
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

            ScanPublishResult publishResult;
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
            if (publishResult.Kind == ScanPublishResultKind.Published)
            {
                return publishResult.Candidate!;
            }

            if (publishResult.Kind == ScanPublishResultKind.Retired)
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
        RootState? previousState = null;

        lock (gate)
        {
            ThrowIfDisposed();
            var root = NormalizePath(candidate.Stamp.LibraryRoot);
            if (!roots.TryGetValue(root, out var state)
                || state.RootGeneration != candidate.Stamp.RootGeneration
                || state.DirtyKind != RepositoryInventoryDirtyKind.None
                || state.DirtyGeneration != candidate.Stamp.SnapshotGeneration
                || state.Snapshot is null)
            {
                return false;
            }

            if (activeStamp is { } previous
                && (!PathsEqual(previous.LibraryRoot, candidate.Stamp.LibraryRoot)
                    || previous.RootGeneration != candidate.Stamp.RootGeneration)
                && roots.TryGetValue(NormalizePath(previous.LibraryRoot), out previousState))
            {
                roots.Remove(previousState.LibraryRoot);
                previousState.LifetimeCancellation.Cancel();
            }

            activeStamp = candidate.Stamp;
        }

        previousState?.Dispose();
        return true;
    }

    public void DiscardCandidate(RepositoryInventoryCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        RootState? discarded = null;

        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            var root = NormalizePath(candidate.Stamp.LibraryRoot);
            if (roots.TryGetValue(root, out var state)
                && state.RootGeneration == candidate.Stamp.RootGeneration
                && (activeStamp is not { } active
                    || !PathsEqual(active.LibraryRoot, root)
                    || active.RootGeneration != state.RootGeneration))
            {
                roots.Remove(root);
                state.LifetimeCancellation.Cancel();
                discarded = state;
            }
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

            var root = NormalizePath(libraryRoot);
            return roots.TryGetValue(root, out var state) && state.Snapshot is not null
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
            var state = roots.GetValueOrDefault(root);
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
                || !roots.TryGetValue(NormalizePath(mutation.LibraryRoot), out var state)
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
                || !roots.TryGetValue(NormalizePath(mutation.LibraryRoot), out var state)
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
            if (disposed || !roots.TryGetValue(NormalizePath(mutation.LibraryRoot), out var state))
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
        RootState[] states;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            states = roots.Values.ToArray();
            roots.Clear();
            activeStamp = null;
            foreach (var state in states)
            {
                state.LifetimeCancellation.Cancel();
            }
        }

        foreach (var state in states)
        {
            state.Dispose();
        }
    }

    private RootState GetOrCreateState(LibraryConfig config)
    {
        var root = NormalizePath(config.LibraryRoot);
        if (roots.TryGetValue(root, out var existing))
        {
            return existing;
        }

        var state = new RootState(
            root,
            Interlocked.Increment(ref nextRootGeneration),
            CreatePolicyFingerprint(config));
        roots.Add(root, state);

        try
        {
            state.Watcher = watcherFactory.TryCreate(
                root,
                change => HandleWatcherChange(root, state.RootGeneration, change));
            if (state.Watcher is not null)
            {
                state.Watcher.Start();
                state.WatcherAvailable = true;
            }
            else
            {
                state.LastInvalidationReason = RepositoryInventoryInvalidationReason.WatcherUnavailable;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            state.Watcher?.Dispose();
            state.Watcher = null;
            state.WatcherAvailable = false;
            state.LastInvalidationReason = RepositoryInventoryInvalidationReason.WatcherUnavailable;
        }

        return state;
    }

    private void ApplyScanPolicy(RootState state, LibraryConfig config)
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

    private bool CanReuseSnapshot(RootState state)
    {
        return state.Snapshot is not null
            && state.DirtyKind == RepositoryInventoryDirtyKind.None
            && state.WatcherAvailable
            && timeProvider.GetUtcNow() - state.ScannedAt <= sessionMaximumAge;
    }

    private async Task<ScanPublishResult> ScanAndPublishAsync(
        RootState state,
        LibraryConfig config,
        long scanGeneration)
    {
        var result = await Task.Run(
            () => scanner.Scan(config, state.LifetimeCancellation.Token),
            state.LifetimeCancellation.Token).ConfigureAwait(false);

        lock (gate)
        {
            if (disposed
                || !roots.TryGetValue(state.LibraryRoot, out var current)
                || !ReferenceEquals(current, state))
            {
                return ScanPublishResult.Retired;
            }

            if (state.DirtyGeneration != scanGeneration)
            {
                return ScanPublishResult.DirtyRace;
            }

            state.Snapshot = result.Inventory;
            state.Metrics = result.Metrics with { InventorySource = "winui-full-scan" };
            state.ScannedAt = timeProvider.GetUtcNow();
            state.DirtyKind = RepositoryInventoryDirtyKind.None;
            state.PublishedGeneration = scanGeneration;
            return ScanPublishResult.Published(CreateCandidate(state, state.Snapshot, state.Metrics));
        }
    }

    private RepositoryInventoryCandidate CreateCachedCandidate(RootState state)
    {
        return CreateCandidate(
            state,
            state.Snapshot!,
            state.Metrics! with { InventorySource = "winui-memory-cache" });
    }

    private static RepositoryInventoryCandidate CreateCandidate(
        RootState state,
        RepositoryInventory inventory,
        RepositoryScanMetrics metrics)
    {
        return new RepositoryInventoryCandidate(inventory, metrics, CreateStamp(state));
    }

    private void HandleWatcherChange(
        string libraryRoot,
        long rootGeneration,
        RepositoryWatcherChange change)
    {
        lock (gate)
        {
            if (disposed
                || !roots.TryGetValue(libraryRoot, out var state)
                || state.RootGeneration != rootGeneration)
            {
                return;
            }

            RemoveExpiredMutationLeases(state);
            if (change.Kind == RepositoryWatcherChangeKind.Error)
            {
                state.WatcherAvailable = false;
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
        RootState state,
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

                if (PathsEqual(path, Path.Combine(repoPath, ".git", "config")))
                {
                    return RepositoryInventoryDirtyKind.Metadata;
                }

                // Object/ref/worktree churn below a known repository does not change inventory.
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

    private bool IsCorrelatedMutationEvent(RootState state, RepositoryWatcherChange change)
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

    private void AddCompletedMutationLease(RootState state, RepositoryInventoryMutation mutation)
    {
        state.CompletedMutationLeases.Add(new CompletedMutationLease(
            mutation,
            timeProvider.GetUtcNow() + MutationEventGracePeriod));
    }

    private void RemoveExpiredMutationLeases(RootState state)
    {
        var now = timeProvider.GetUtcNow();
        state.CompletedMutationLeases.RemoveAll(lease => lease.ExpiresAt <= now);
    }

    private void MarkDirtyUnderLock(
        string libraryRoot,
        RepositoryInventoryInvalidationReason reason)
    {
        if (roots.TryGetValue(NormalizePath(libraryRoot), out var state))
        {
            MarkDirtyState(state, RepositoryInventoryDirtyKind.Topology, reason);
        }
    }

    private static void MarkDirtyState(
        RootState state,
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

    private static RepositoryInventoryStamp CreateStamp(RootState state)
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

    private sealed class RootState : IDisposable
    {
        public RootState(string libraryRoot, long rootGeneration, string scanPolicyFingerprint)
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
        public IRepositoryInventoryWatcher? Watcher { get; set; }
        public CancellationTokenSource LifetimeCancellation { get; } = new();
        public Task<ScanPublishResult>? ScanTask { get; set; }
        public Dictionary<Guid, RepositoryInventoryMutation> ActiveMutations { get; } = [];
        public List<CompletedMutationLease> CompletedMutationLeases { get; } = [];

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

    private sealed record CompletedMutationLease(
        RepositoryInventoryMutation Mutation,
        DateTimeOffset ExpiresAt);

    private enum ScanPublishResultKind
    {
        Published,
        DirtyRace,
        Retired
    }

    private sealed record ScanPublishResult(
        ScanPublishResultKind Kind,
        RepositoryInventoryCandidate? Candidate = null)
    {
        public static ScanPublishResult DirtyRace { get; } = new(ScanPublishResultKind.DirtyRace);
        public static ScanPublishResult Retired { get; } = new(ScanPublishResultKind.Retired);

        public static ScanPublishResult Published(RepositoryInventoryCandidate candidate)
        {
            return new ScanPublishResult(ScanPublishResultKind.Published, candidate);
        }
    }
}
