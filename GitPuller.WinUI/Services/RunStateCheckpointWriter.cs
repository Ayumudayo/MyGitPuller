using System.Threading.Channels;

namespace GitPuller_WinUI.Services;

/// <summary>
/// Serializes run-state persistence on one background writer and coalesces pending progress snapshots.
/// </summary>
public sealed class RunStateCheckpointWriter : IAsyncDisposable
{
    public const int DefaultCompletedRepositoriesPerCheckpoint = 5;
    public static readonly TimeSpan DefaultMaximumCheckpointInterval = TimeSpan.FromSeconds(30);

    private readonly object gate = new();
    private readonly IRunStateStore store;
    private readonly TimeProvider timeProvider;
    private readonly int completedRepositoriesPerCheckpoint;
    private readonly TimeSpan maximumCheckpointInterval;
    private readonly Channel<QueueItem> queue;
    private readonly Task writerTask;

    private RunGeneration? activeGeneration;
    private long latestSequence;
    private bool initialWriteAccepted;
    private bool terminalWriteAccepted;
    private int lastScheduledCheckpointCompleted;
    private DateTimeOffset lastPhysicalCheckpointAt;
    private bool hasPhysicalCheckpoint;
    private WriteRequest? deferredCheckpoint;
    private ITimer? checkpointTimer;
    private bool accepting = true;
    private Exception? lastWriteException;

    public RunStateCheckpointWriter(
        IRunStateStore store,
        TimeProvider? timeProvider = null,
        int completedRepositoriesPerCheckpoint = DefaultCompletedRepositoriesPerCheckpoint,
        TimeSpan? maximumCheckpointInterval = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (completedRepositoriesPerCheckpoint <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(completedRepositoriesPerCheckpoint),
                "The completed-repository checkpoint interval must be positive.");
        }

        var resolvedMaximumInterval = maximumCheckpointInterval ?? DefaultMaximumCheckpointInterval;
        if (resolvedMaximumInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumCheckpointInterval),
                "The maximum checkpoint interval must be positive.");
        }

        this.store = store;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.completedRepositoriesPerCheckpoint = completedRepositoriesPerCheckpoint;
        this.maximumCheckpointInterval = resolvedMaximumInterval;
        queue = Channel.CreateUnbounded<QueueItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        writerTask = Task.Factory.StartNew(
            WriteLoop,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Gets the most recent physical persistence failure. Failures never fault run operations.
    /// </summary>
    public Exception? LastWriteException => Volatile.Read(ref lastWriteException);

    /// <summary>
    /// Writes the first Running snapshot for a root/run generation and waits for that write attempt.
    /// </summary>
    public ValueTask<bool> BeginRunAsync(
        long rootGeneration,
        long runGeneration,
        long sequence,
        PersistedRunState state)
    {
        ValidateVersion(rootGeneration, runGeneration, sequence);
        ValidateStatus(state, PersistedRunStatus.Running, nameof(state));

        lock (gate)
        {
            ThrowIfNotAccepting();
            var generation = new RunGeneration(rootGeneration, runGeneration);
            var comparison = CompareGeneration(generation, activeGeneration);
            if (comparison < 0 || (comparison == 0 && (initialWriteAccepted || terminalWriteAccepted || sequence <= latestSequence)))
            {
                return ValueTask.FromResult(false);
            }

            activeGeneration = generation;
            latestSequence = sequence;
            initialWriteAccepted = true;
            terminalWriteAccepted = false;
            lastScheduledCheckpointCompleted = state.CompletedRepositories;
            hasPhysicalCheckpoint = false;
            DiscardDeferredCheckpoint();

            return EnqueueAwaitedWrite(
                generation,
                sequence,
                CloneSnapshot(state),
                WriteKind.Initial);
        }
    }

    /// <summary>
    /// Queues a Running checkpoint when either the completion or elapsed-time threshold is reached.
    /// </summary>
    /// <returns><see langword="true"/> only when a physical checkpoint was queued.</returns>
    public bool TryCheckpoint(
        long rootGeneration,
        long runGeneration,
        long sequence,
        PersistedRunState state)
    {
        ValidateVersion(rootGeneration, runGeneration, sequence);
        ValidateStatus(state, PersistedRunStatus.Running, nameof(state));

        lock (gate)
        {
            ThrowIfNotAccepting();
            var generation = new RunGeneration(rootGeneration, runGeneration);
            if (activeGeneration != generation ||
                !initialWriteAccepted ||
                terminalWriteAccepted ||
                sequence <= latestSequence)
            {
                return false;
            }

            latestSequence = sequence;
            var now = timeProvider.GetUtcNow();
            var completionThresholdReached =
                (long)state.CompletedRepositories - lastScheduledCheckpointCompleted >= completedRepositoriesPerCheckpoint;
            var timeThresholdReached =
                hasPhysicalCheckpoint && now - lastPhysicalCheckpointAt >= maximumCheckpointInterval;
            var request = new WriteRequest(
                generation,
                sequence,
                CloneSnapshot(state),
                WriteKind.Progress,
                Completion: null);
            if (!completionThresholdReached && !timeThresholdReached)
            {
                deferredCheckpoint = request;
                ScheduleCheckpointTimer(now);
                return false;
            }

            DiscardDeferredCheckpoint();
            if (!queue.Writer.TryWrite(request))
            {
                return false;
            }

            lastScheduledCheckpointCompleted = state.CompletedRepositories;
            return true;
        }
    }

    /// <summary>
    /// Queues a terminal snapshot and waits until all older writes and this final write have finished.
    /// </summary>
    public ValueTask<bool> WriteFinalAsync(
        long rootGeneration,
        long runGeneration,
        long sequence,
        PersistedRunState state)
    {
        ValidateVersion(rootGeneration, runGeneration, sequence);
        ArgumentNullException.ThrowIfNull(state);
        if (!IsTerminal(state.Status))
        {
            throw new ArgumentException("A final run-state snapshot must have a terminal status.", nameof(state));
        }

        lock (gate)
        {
            ThrowIfNotAccepting();
            var generation = new RunGeneration(rootGeneration, runGeneration);
            if (activeGeneration != generation ||
                !initialWriteAccepted ||
                terminalWriteAccepted ||
                sequence <= latestSequence)
            {
                return ValueTask.FromResult(false);
            }

            latestSequence = sequence;
            terminalWriteAccepted = true;
            DiscardDeferredCheckpoint();
            return EnqueueAwaitedWrite(
                generation,
                sequence,
                CloneSnapshot(state),
                WriteKind.Final);
        }
    }

    /// <summary>
    /// Waits until every checkpoint accepted before this call has been attempted.
    /// </summary>
    public ValueTask FlushAsync()
    {
        lock (gate)
        {
            if (!accepting)
            {
                return new ValueTask(writerTask);
            }

            var completion = NewCompletionSource();
            if (!queue.Writer.TryWrite(new FlushRequest(completion)))
            {
                return new ValueTask(writerTask);
            }

            return new ValueTask(completion.Task);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (accepting)
            {
                accepting = false;
                if (!terminalWriteAccepted && deferredCheckpoint is not null)
                {
                    queue.Writer.TryWrite(deferredCheckpoint);
                    lastScheduledCheckpointCompleted = deferredCheckpoint.State.CompletedRepositories;
                    deferredCheckpoint = null;
                }

                checkpointTimer?.Dispose();
                checkpointTimer = null;
                queue.Writer.TryComplete();
            }
        }

        GC.SuppressFinalize(this);
        return new ValueTask(writerTask);
    }

    private ValueTask<bool> EnqueueAwaitedWrite(
        RunGeneration generation,
        long sequence,
        PersistedRunState state,
        WriteKind kind)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.Writer.TryWrite(new WriteRequest(generation, sequence, state, kind, completion)))
        {
            completion.TrySetResult(false);
        }

        return new ValueTask<bool>(completion.Task);
    }

    private void WriteLoop()
    {
        while (queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            WriteRequest? pendingWrite = null;
            while (queue.Reader.TryRead(out var item))
            {
                if (item is WriteRequest write)
                {
                    if (pendingWrite is null)
                    {
                        pendingWrite = write;
                    }
                    else if (CanSupersede(pendingWrite, write))
                    {
                        pendingWrite.Completion?.TrySetResult(false);
                        pendingWrite = write;
                    }
                    else
                    {
                        Persist(pendingWrite);
                        pendingWrite = write;
                    }

                    continue;
                }

                if (pendingWrite is not null)
                {
                    Persist(pendingWrite);
                    pendingWrite = null;
                }

                ((FlushRequest)item).Completion.TrySetResult(true);
            }

            if (pendingWrite is not null)
            {
                Persist(pendingWrite);
            }
        }
    }

    private void Persist(WriteRequest request)
    {
        var succeeded = false;
        try
        {
            store.Save(request.State);
            succeeded = true;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref lastWriteException, ex);
        }
        finally
        {
            RecordPhysicalWriteAttempt(request);
            request.Completion?.TrySetResult(succeeded);
        }
    }

    private void RecordPhysicalWriteAttempt(WriteRequest request)
    {
        if (request.Kind == WriteKind.Final)
        {
            return;
        }

        lock (gate)
        {
            if (activeGeneration != request.Generation)
            {
                return;
            }

            lastPhysicalCheckpointAt = timeProvider.GetUtcNow();
            hasPhysicalCheckpoint = true;
            if (accepting && !terminalWriteAccepted && deferredCheckpoint is not null)
            {
                ScheduleCheckpointTimer(lastPhysicalCheckpointAt);
            }
        }
    }

    private void ScheduleCheckpointTimer(DateTimeOffset now)
    {
        if (!accepting ||
            terminalWriteAccepted ||
            deferredCheckpoint is null ||
            !hasPhysicalCheckpoint)
        {
            return;
        }

        var elapsed = now - lastPhysicalCheckpointAt;
        var dueTime = elapsed >= maximumCheckpointInterval
            ? TimeSpan.Zero
            : maximumCheckpointInterval - elapsed;
        checkpointTimer ??= timeProvider.CreateTimer(
            OnCheckpointTimer,
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        checkpointTimer.Change(dueTime, Timeout.InfiniteTimeSpan);
    }

    private void OnCheckpointTimer(object? state)
    {
        lock (gate)
        {
            if (!accepting ||
                terminalWriteAccepted ||
                deferredCheckpoint is null ||
                !hasPhysicalCheckpoint)
            {
                return;
            }

            var now = timeProvider.GetUtcNow();
            if (now - lastPhysicalCheckpointAt < maximumCheckpointInterval)
            {
                ScheduleCheckpointTimer(now);
                return;
            }

            var checkpoint = deferredCheckpoint;
            deferredCheckpoint = null;
            checkpointTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (queue.Writer.TryWrite(checkpoint))
            {
                lastScheduledCheckpointCompleted = checkpoint.State.CompletedRepositories;
            }
        }
    }

    private void DiscardDeferredCheckpoint()
    {
        deferredCheckpoint = null;
        checkpointTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private static bool CanSupersede(WriteRequest pending, WriteRequest next)
    {
        if (pending.Kind != WriteKind.Progress)
        {
            return false;
        }

        if (next.Generation == pending.Generation)
        {
            return next.Kind is WriteKind.Progress or WriteKind.Final;
        }

        return next.Kind == WriteKind.Initial && CompareGeneration(next.Generation, pending.Generation) > 0;
    }

    private static PersistedRunState CloneSnapshot(PersistedRunState state)
    {
        return new PersistedRunState
        {
            LibraryRoot = state.LibraryRoot,
            Status = state.Status,
            StartedAt = state.StartedAt,
            CompletedAt = state.CompletedAt,
            CompletedRepositories = state.CompletedRepositories,
            TotalRepositories = state.TotalRepositories,
            Message = state.Message,
            ErrorMessage = state.ErrorMessage,
            WarningMessage = state.WarningMessage,
            LatestReportPath = state.LatestReportPath,
            RepositoryResults = state.RepositoryResults?
                .OfType<PersistedRepositoryResult>()
                .Select(result => new PersistedRepositoryResult
                {
                    Name = result.Name,
                    Category = result.Category,
                    Path = result.Path,
                    RemoteUrl = result.RemoteUrl,
                    Status = result.Status,
                    NewCommitsCount = result.NewCommitsCount,
                    ElapsedMilliseconds = result.ElapsedMilliseconds,
                    CompletedAt = result.CompletedAt,
                    Diagnostic = result.Diagnostic,
                    LogLines = result.LogLines?.ToList() ?? []
                })
                .ToList() ?? []
        };
    }

    private static int CompareGeneration(RunGeneration candidate, RunGeneration? current)
    {
        return current is null ? 1 : CompareGeneration(candidate, current.Value);
    }

    private static int CompareGeneration(RunGeneration left, RunGeneration right)
    {
        var rootComparison = left.Root.CompareTo(right.Root);
        return rootComparison != 0 ? rootComparison : left.Run.CompareTo(right.Run);
    }

    private static void ValidateVersion(long rootGeneration, long runGeneration, long sequence)
    {
        if (rootGeneration < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rootGeneration));
        }

        if (runGeneration < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(runGeneration));
        }

        if (sequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sequence));
        }
    }

    private static void ValidateStatus(
        PersistedRunState state,
        PersistedRunStatus expected,
        string parameterName)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Status != expected)
        {
            throw new ArgumentException($"The run-state snapshot must have status {expected}.", parameterName);
        }
    }

    private static bool IsTerminal(PersistedRunStatus status)
    {
        return status is PersistedRunStatus.Completed or
            PersistedRunStatus.Failed or
            PersistedRunStatus.Canceled or
            PersistedRunStatus.Interrupted;
    }

    private void ThrowIfNotAccepting()
    {
        if (!accepting)
        {
            throw new ObjectDisposedException(nameof(RunStateCheckpointWriter));
        }
    }

    private static TaskCompletionSource<bool> NewCompletionSource()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct RunGeneration(long Root, long Run);

    private abstract record QueueItem;

    private sealed record WriteRequest(
        RunGeneration Generation,
        long Sequence,
        PersistedRunState State,
        WriteKind Kind,
        TaskCompletionSource<bool>? Completion) : QueueItem;

    private sealed record FlushRequest(TaskCompletionSource<bool> Completion) : QueueItem;

    private enum WriteKind
    {
        Initial,
        Progress,
        Final
    }
}
