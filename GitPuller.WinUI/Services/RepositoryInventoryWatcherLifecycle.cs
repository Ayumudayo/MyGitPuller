namespace GitPuller_WinUI.Services;

/// <summary>
/// Owns watcher installation, callback lifetime validation, and recovery for inventory roots.
/// The coordinator supplies its existing gate so watcher callbacks serialize with scans and root transitions.
/// </summary>
internal sealed class RepositoryInventoryWatcherLifecycle
{
    private readonly object coordinatorGate;
    private readonly IRepositoryInventoryWatcherFactory watcherFactory;
    private readonly RepositoryInventoryStateStore stateStore;
    private readonly TimeProvider timeProvider;
    private readonly Func<bool> isDisposed;
    private readonly Action<RepositoryInventoryRootState, RepositoryInventoryDirtyKind, RepositoryInventoryInvalidationReason>
        markDirty;

    public RepositoryInventoryWatcherLifecycle(
        object coordinatorGate,
        IRepositoryInventoryWatcherFactory watcherFactory,
        RepositoryInventoryStateStore stateStore,
        TimeProvider timeProvider,
        Func<bool> isDisposed,
        Action<RepositoryInventoryRootState, RepositoryInventoryDirtyKind, RepositoryInventoryInvalidationReason> markDirty)
    {
        this.coordinatorGate = coordinatorGate ?? throw new ArgumentNullException(nameof(coordinatorGate));
        this.watcherFactory = watcherFactory ?? throw new ArgumentNullException(nameof(watcherFactory));
        this.stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.isDisposed = isDisposed ?? throw new ArgumentNullException(nameof(isDisposed));
        this.markDirty = markDirty ?? throw new ArgumentNullException(nameof(markDirty));
    }

    /// <summary>
    /// Ensures a watcher exists for a root. Calls are serialized with coordinator state changes
    /// using the same gate as <see cref="RepositoryInventoryCoordinator"/>.
    /// </summary>
    public void EnsureAvailable(RepositoryInventoryRootState state)
    {
        lock (coordinatorGate)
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
                    change => HandleWatcherChange(
                        state.LibraryRoot,
                        state.RootGeneration,
                        watcherGeneration,
                        change));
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
                        markDirty(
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
    }

    private void HandleWatcherChange(
        string libraryRoot,
        long rootGeneration,
        long watcherGeneration,
        RepositoryWatcherChange change)
    {
        lock (coordinatorGate)
        {
            if (isDisposed()
                || !stateStore.TryGet(libraryRoot, out var state)
                || state.RootGeneration != rootGeneration
                || state.WatcherGeneration != watcherGeneration)
            {
                return;
            }

            var mutationTracker = state.GetMutationTracker(timeProvider);
            mutationTracker.RemoveExpiredLeases();
            if (change.Kind == RepositoryWatcherChangeKind.Error)
            {
                state.WatcherAvailable = false;
                state.WatcherRecoveryRescanRequired = true;
                // Invalidate callbacks immediately, then let the next coordinator
                // request dispose/recreate the watcher outside the event callback.
                state.WatcherGeneration++;
                var errorDecision = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
                    state.LibraryRoot,
                    state.Snapshot,
                    change);
                markDirty(state, errorDecision.DirtyKind, errorDecision.Reason!.Value);
                return;
            }

            if (mutationTracker.IsCorrelatedMutationEvent(change))
            {
                return;
            }

            var decision = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
                state.LibraryRoot,
                state.Snapshot,
                change);
            if (decision.ShouldInvalidate)
            {
                markDirty(state, decision.DirtyKind, decision.Reason!.Value);
            }
        }
    }
}
