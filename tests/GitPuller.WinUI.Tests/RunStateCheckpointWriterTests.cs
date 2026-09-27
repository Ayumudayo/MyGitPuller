using GitPuller_WinUI.Services;

namespace GitPuller.WinUI.Tests;

public sealed class RunStateCheckpointWriterTests
{
    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-07-13T00:00:00Z");

    [Fact]
    public async Task BeginRunAsync_WritesFirstRunningOnce_OffCallerThread()
    {
        var store = new RecordingRunStateStore();
        var callerThread = Environment.CurrentManagedThreadId;
        await using var writer = new RunStateCheckpointWriter(store, new ManualTimeProvider(Epoch));

        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));
        Assert.False(await writer.BeginRunAsync(1, 1, 1, State(PersistedRunStatus.Running, 0)));

        var saved = store.Snapshot();
        Assert.Single(saved);
        Assert.Equal(PersistedRunStatus.Running, saved[0].State.Status);
        Assert.DoesNotContain(saved, write => write.ThreadId == callerThread);
    }

    [Fact]
    public async Task TryCheckpoint_UsesCompletionAndElapsedTimeThresholds()
    {
        var time = new ManualTimeProvider(Epoch);
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, time);
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));

        for (var completed = 1; completed < 5; completed++)
        {
            Assert.False(writer.TryCheckpoint(1, 1, completed, State(PersistedRunStatus.Running, completed)));
        }

        Assert.True(writer.TryCheckpoint(1, 1, 5, State(PersistedRunStatus.Running, 5)));
        await writer.FlushAsync();
        Assert.Equal([0, 5], store.Snapshot().Select(write => write.State.CompletedRepositories));

        time.Advance(TimeSpan.FromSeconds(29));
        Assert.False(writer.TryCheckpoint(1, 1, 6, State(PersistedRunStatus.Running, 6)));
        time.Advance(TimeSpan.FromSeconds(1));
        await writer.FlushAsync();

        Assert.Equal([0, 5, 6], store.Snapshot().Select(write => write.State.CompletedRepositories));
    }

    [Fact]
    public async Task QuietRepository_TimerPersistsLatestSnapshotWithoutAnotherProgressCall()
    {
        var time = new ManualTimeProvider(Epoch);
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, time);
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));
        Assert.False(writer.TryCheckpoint(1, 1, 1, State(PersistedRunStatus.Running, 1)));

        time.Advance(TimeSpan.FromSeconds(30));
        await writer.FlushAsync();

        Assert.Equal([0, 1], store.Snapshot().Select(write => write.State.CompletedRepositories));
    }

    [Fact]
    public async Task TryCheckpoint_RepositoryStartedOnlyBurstDoesNotWriteRepeatedly()
    {
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, new ManualTimeProvider(Epoch));
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));

        for (var sequence = 1; sequence <= 108; sequence++)
        {
            Assert.False(writer.TryCheckpoint(1, 1, sequence, State(PersistedRunStatus.Running, 0)));
        }

        await writer.FlushAsync();
        Assert.Single(store.Snapshot());
    }

    [Fact]
    public async Task CompletionBurst_PerformsAtMostTwentyFivePhysicalWrites()
    {
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, new ManualTimeProvider(Epoch));
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));

        for (var completed = 1; completed <= 108; completed++)
        {
            writer.TryCheckpoint(1, 1, completed, State(PersistedRunStatus.Running, completed));
        }

        Assert.True(await writer.WriteFinalAsync(1, 1, 109, State(PersistedRunStatus.Completed, 108)));

        var saved = store.Snapshot();
        Assert.True(saved.Length <= 25, $"Expected at most 25 writes, observed {saved.Length}.");
        Assert.Equal(PersistedRunStatus.Completed, saved[^1].State.Status);
        Assert.Equal(108, saved[^1].State.CompletedRepositories);
    }

    [Fact]
    public async Task PendingProgress_LatestSnapshotWins()
    {
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, new ManualTimeProvider(Epoch));
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));
        var writeBlock = store.BlockNextWrite();

        Assert.True(writer.TryCheckpoint(1, 1, 5, State(PersistedRunStatus.Running, 5)));
        Assert.True(writeBlock.Started.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(writer.TryCheckpoint(1, 1, 10, State(PersistedRunStatus.Running, 10)));
        Assert.True(writer.TryCheckpoint(1, 1, 15, State(PersistedRunStatus.Running, 15)));
        Assert.True(writer.TryCheckpoint(1, 1, 20, State(PersistedRunStatus.Running, 20)));
        writeBlock.Release.Set();
        await writer.FlushAsync();

        var completed = store.Snapshot().Select(write => write.State.CompletedRepositories).ToArray();
        Assert.Equal(20, completed[^1]);
        Assert.DoesNotContain(10, completed);
        Assert.DoesNotContain(15, completed);
    }

    [Fact]
    public async Task StaleGenerationAndSequence_AreRejected()
    {
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, new ManualTimeProvider(Epoch));
        Assert.True(await writer.BeginRunAsync(2, 3, 10, State(PersistedRunStatus.Running, 0)));

        Assert.False(writer.TryCheckpoint(1, 99, 11, State(PersistedRunStatus.Running, 5)));
        Assert.False(writer.TryCheckpoint(2, 2, 11, State(PersistedRunStatus.Running, 5)));
        Assert.False(writer.TryCheckpoint(2, 3, 10, State(PersistedRunStatus.Running, 5)));
        Assert.True(await writer.WriteFinalAsync(2, 3, 11, State(PersistedRunStatus.Completed, 1)));
        Assert.False(writer.TryCheckpoint(2, 3, 12, State(PersistedRunStatus.Running, 6)));
        Assert.True(await writer.BeginRunAsync(2, 4, 0, State(PersistedRunStatus.Running, 0)));
        Assert.True(await writer.BeginRunAsync(3, 0, 0, State(PersistedRunStatus.Running, 0)));

        Assert.Equal(
            [
                PersistedRunStatus.Running,
                PersistedRunStatus.Completed,
                PersistedRunStatus.Running,
                PersistedRunStatus.Running
            ],
            store.Snapshot().Select(write => write.State.Status));
    }

    [Fact]
    public async Task QueuedSnapshot_IsDetachedFromCallerMutations()
    {
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, new ManualTimeProvider(Epoch));
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));
        var writeBlock = store.BlockNextWrite();
        var state = State(PersistedRunStatus.Running, 5);
        state.RepositoryResults.Add(new PersistedRepositoryResult
        {
            Name = "before",
            LogLines = ["before"]
        });

        Assert.True(writer.TryCheckpoint(1, 1, 5, state));
        Assert.True(writeBlock.Started.Wait(TimeSpan.FromSeconds(5)));
        state.CompletedRepositories = 99;
        state.RepositoryResults[0].Name = "after";
        state.RepositoryResults[0].LogLines[0] = "after";
        writeBlock.Release.Set();
        await writer.FlushAsync();

        var saved = store.Snapshot()[^1].State;
        Assert.Equal(5, saved.CompletedRepositories);
        Assert.Equal("before", Assert.Single(saved.RepositoryResults).Name);
        Assert.Equal("before", Assert.Single(saved.RepositoryResults[0].LogLines));
    }

    [Theory]
    [InlineData(PersistedRunStatus.Completed)]
    [InlineData(PersistedRunStatus.Failed)]
    [InlineData(PersistedRunStatus.Canceled)]
    [InlineData(PersistedRunStatus.Interrupted)]
    public async Task WriteFinalAsync_IsAwaitedAndAlwaysPersistsLast(PersistedRunStatus status)
    {
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, new ManualTimeProvider(Epoch));
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));
        var writeBlock = store.BlockNextWrite();
        Assert.True(writer.TryCheckpoint(1, 1, 5, State(PersistedRunStatus.Running, 5)));
        Assert.True(writeBlock.Started.Wait(TimeSpan.FromSeconds(5)));

        var finalTask = writer.WriteFinalAsync(1, 1, 6, State(status, 5)).AsTask();
        Assert.False(finalTask.IsCompleted);
        Assert.False(writer.TryCheckpoint(1, 1, 7, State(PersistedRunStatus.Running, 6)));
        writeBlock.Release.Set();

        Assert.True(await finalTask);
        Assert.Equal(status, store.Snapshot()[^1].State.Status);
    }

    [Fact]
    public async Task PersistenceFailure_IsBestEffort_AndWriterContinues()
    {
        var store = new RecordingRunStateStore { FailNextWrite = true };
        await using var writer = new RunStateCheckpointWriter(store, new ManualTimeProvider(Epoch));

        Assert.False(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));
        Assert.NotNull(writer.LastWriteException);
        Assert.True(writer.TryCheckpoint(1, 1, 5, State(PersistedRunStatus.Running, 5)));
        await writer.FlushAsync();
        Assert.Equal(5, Assert.Single(store.Snapshot()).State.CompletedRepositories);
        Assert.True(await writer.WriteFinalAsync(1, 1, 6, State(PersistedRunStatus.Completed, 5)));
    }

    [Fact]
    public async Task FinalBeforeTimerDue_DiscardsDeferredRunningSnapshot()
    {
        var time = new ManualTimeProvider(Epoch);
        var store = new RecordingRunStateStore();
        await using var writer = new RunStateCheckpointWriter(store, time);
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));
        Assert.False(writer.TryCheckpoint(1, 1, 1, State(PersistedRunStatus.Running, 1)));
        time.Advance(TimeSpan.FromSeconds(29));

        Assert.True(await writer.WriteFinalAsync(1, 1, 2, State(PersistedRunStatus.Completed, 1)));
        time.Advance(TimeSpan.FromSeconds(1));
        await writer.FlushAsync();

        Assert.Equal(
            [PersistedRunStatus.Running, PersistedRunStatus.Completed],
            store.Snapshot().Select(write => write.State.Status));
    }

    [Fact]
    public async Task DisposeAsync_FlushesPendingLatestSnapshot()
    {
        var time = new ManualTimeProvider(Epoch);
        var store = new RecordingRunStateStore();
        var writer = new RunStateCheckpointWriter(store, time);
        Assert.True(await writer.BeginRunAsync(1, 1, 0, State(PersistedRunStatus.Running, 0)));
        var writeBlock = store.BlockNextWrite();
        Assert.False(writer.TryCheckpoint(1, 1, 1, State(PersistedRunStatus.Running, 1)));

        var disposeTask = writer.DisposeAsync().AsTask();
        Assert.True(writeBlock.Started.Wait(TimeSpan.FromSeconds(5)));
        Assert.False(disposeTask.IsCompleted);
        writeBlock.Release.Set();
        await disposeTask;
        time.Advance(TimeSpan.FromSeconds(30));

        var saved = store.Snapshot();
        Assert.Equal([0, 1], saved.Select(write => write.State.CompletedRepositories));
    }

    private static PersistedRunState State(PersistedRunStatus status, int completed)
    {
        return new PersistedRunState
        {
            LibraryRoot = @"E:\Repos",
            Status = status,
            StartedAt = Epoch,
            CompletedAt = status == PersistedRunStatus.Running ? null : Epoch.AddMinutes(1),
            CompletedRepositories = completed,
            TotalRepositories = 108,
            Message = $"{status}:{completed}"
        };
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset utcNow;

        public ManualTimeProvider(DateTimeOffset utcNow)
        {
            this.utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
            {
                return utcNow;
            }
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (gate)
            {
                timers.Add(timer);
                timer.ChangeCore(utcNow, dueTime, period);
            }

            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            lock (gate)
            {
                utcNow += elapsed;
            }

            while (true)
            {
                TimerCallback? callback = null;
                object? state = null;
                lock (gate)
                {
                    foreach (var timer in timers)
                    {
                        if (timer.TryTakeDue(utcNow, out callback, out state))
                        {
                            break;
                        }
                    }
                }

                if (callback is null)
                {
                    return;
                }

                callback(state);
            }
        }

        private bool Change(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                if (timer.IsDisposed)
                {
                    return false;
                }

                timer.ChangeCore(utcNow, dueTime, period);
                return true;
            }
        }

        private void Dispose(ManualTimer timer)
        {
            lock (gate)
            {
                timer.IsDisposed = true;
                timers.Remove(timer);
            }
        }

        private sealed class ManualTimer(
            ManualTimeProvider owner,
            TimerCallback callback,
            object? state) : ITimer
        {
            private DateTimeOffset? nextDue;
            private TimeSpan period = Timeout.InfiniteTimeSpan;

            public bool IsDisposed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                return owner.Change(this, dueTime, period);
            }

            public void Dispose()
            {
                owner.Dispose(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            public void ChangeCore(DateTimeOffset now, TimeSpan dueTime, TimeSpan newPeriod)
            {
                nextDue = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
                period = newPeriod;
            }

            public bool TryTakeDue(
                DateTimeOffset now,
                out TimerCallback? dueCallback,
                out object? dueState)
            {
                if (IsDisposed || nextDue is null || nextDue > now)
                {
                    dueCallback = null;
                    dueState = null;
                    return false;
                }

                dueCallback = callback;
                dueState = state;
                nextDue = period == Timeout.InfiniteTimeSpan ? null : nextDue + period;
                return true;
            }
        }
    }

    private sealed class RecordingRunStateStore : IRunStateStore
    {
        private readonly object gate = new();
        private readonly List<SavedWrite> writes = [];
        private WriteBlock? nextWriteBlock;
        private int failNextWrite;

        public bool FailNextWrite
        {
            get => Volatile.Read(ref failNextWrite) != 0;
            set => Volatile.Write(ref failNextWrite, value ? 1 : 0);
        }

        public PersistedRunState? Load(string libraryRoot) => null;

        public void Save(PersistedRunState state)
        {
            WriteBlock? writeBlock;
            lock (gate)
            {
                writeBlock = nextWriteBlock;
                nextWriteBlock = null;
            }

            if (writeBlock is not null)
            {
                writeBlock.Started.Set();
                if (!writeBlock.Release.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The test did not release the blocked write.");
                }
            }

            if (Interlocked.Exchange(ref failNextWrite, 0) != 0)
            {
                throw new IOException("Expected persistence failure.");
            }

            lock (gate)
            {
                writes.Add(new SavedWrite(state, Environment.CurrentManagedThreadId));
            }
        }

        public WriteBlock BlockNextWrite()
        {
            lock (gate)
            {
                return nextWriteBlock = new WriteBlock();
            }
        }

        public SavedWrite[] Snapshot()
        {
            lock (gate)
            {
                return writes.ToArray();
            }
        }
    }

    private sealed record SavedWrite(PersistedRunState State, int ThreadId);

    private sealed class WriteBlock
    {
        public ManualResetEventSlim Started { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(false);
    }
}
