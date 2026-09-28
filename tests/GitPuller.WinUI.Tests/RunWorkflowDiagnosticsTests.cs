using GitPuller;
using GitPuller_WinUI.Services;
using GitPuller_WinUI.ViewModels;

namespace GitPuller.WinUI.Tests;

public sealed class RunWorkflowDiagnosticsTests
{
    [Fact]
    public async Task RunSyncAsync_CapturesLastProgressMetricsForDiagnostics()
    {
        var syncService = new FakeSyncService();
        syncService.RunAllAsyncHandler = (_, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RunStarted(0));
            return Task.FromResult(new GitPullerRunResult());
        };
        var workflow = new RunWorkflow(
            new FakeRunWorkflowHost(),
            syncService,
            ImmediateViewModelDispatcher.Instance,
            runStateStore: null);
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory("test-library", []));

        await workflow.RunSyncAsync(
            _ => Task.FromResult(request),
            CancellationToken.None);

        Assert.Equal(
            new CoalescingProgressSnapshot(1, 2, 2, 0, 0, 0, 2),
            Assert.IsType<CoalescingProgressSnapshot>(workflow.LastProgressMetrics));
    }

    [Fact]
    public async Task RunSyncAsync_FinalizesReportOnlyAfterDispatcherCompletionBarrier()
    {
        var host = new FakeRunWorkflowHost();
        var dispatcher = new QueuedDispatcher();
        GitPullerProgressMetrics? finalizedMetrics = null;
        var syncService = new FakeSyncService
        {
            RunAllAsyncHandler = (_, progress, _) =>
            {
                progress?.Report(GitPullerProgressEvent.RunStarted(0));
                return Task.FromResult(new GitPullerRunResult());
            },
            FinalizeRunReportHandler = (_, metrics) =>
            {
                Assert.Equal(1, host.RunCompletedCallCount);
                finalizedMetrics = metrics;
            }
        };
        await using var workflow = new RunWorkflow(host, syncService, dispatcher, runStateStore: null);

        var runTask = workflow.RunSyncAsync(
            _ => Task.FromResult(CreateRequest()),
            CancellationToken.None);
        await dispatcher.ActionQueued.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, syncService.FinalizeRunReportCallCount);
        Assert.Equal(0, host.RunCompletedCallCount);
        dispatcher.DrainAll();
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, syncService.FinalizeRunReportCallCount);
        Assert.Equal(
            new GitPullerProgressMetrics(1, 2, 1, 1, 0, 0, 1),
            finalizedMetrics);
    }

    [Fact]
    public async Task RunSyncAsync_WhenReportFinalizationThrows_KeepsRunCompleted()
    {
        var host = new FakeRunWorkflowHost();
        var store = new InMemoryRunStateStore();
        var syncService = new FakeSyncService
        {
            FinalizeRunReportHandler = (_, _) =>
                throw new IOException("report file is locked")
        };
        await using var workflow = new RunWorkflow(
            host,
            syncService,
            ImmediateViewModelDispatcher.Instance,
            store);

        await workflow.RunSyncAsync(
            _ => Task.FromResult(CreateRequest()),
            CancellationToken.None);

        Assert.Empty(host.FailureMessages);
        Assert.Equal("report file is locked", workflow.LastReportFinalizationError);
        Assert.Equal(PersistedRunStatus.Completed, store.SavedStates[^1].Status);
    }

    [Fact]
    public async Task RunSyncAsync_WhenDispatcherRejectsProgressEnqueue_FailsAndPersistsFinalState()
    {
        var host = new FakeRunWorkflowHost();
        var store = new InMemoryRunStateStore();
        var syncService = new FakeSyncService
        {
            RunAllAsyncHandler = (_, progress, _) =>
            {
                progress?.Report(GitPullerProgressEvent.RunStarted(0));
                return Task.FromResult(new GitPullerRunResult());
            }
        };
        await using var workflow = new RunWorkflow(
            host,
            syncService,
            new RejectingDispatcher(),
            store);

        await workflow.RunSyncAsync(
                _ => Task.FromResult(CreateRequest()),
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, host.FinishRunCallCount);
        var failureMessage = Assert.Single(host.FailureMessages);
        Assert.False(Assert.Single(host.FailureWasCanceled));
        Assert.Contains("rejected", failureMessage, StringComparison.OrdinalIgnoreCase);
        var failedState = Assert.Single(store.SavedStates, state => state.Status == PersistedRunStatus.Failed);
        Assert.Equal(failureMessage, failedState.ErrorMessage);
    }

    [Fact]
    public async Task RunSyncAsync_WhenDispatcherShutsDownDuringRun_FailsAndPersistsFinalState()
    {
        var host = new FakeRunWorkflowHost();
        var store = new InMemoryRunStateStore();
        var dispatcher = new ShutdownDispatcher();
        var syncService = new FakeSyncService
        {
            RunAllAsyncHandler = (_, progress, _) =>
            {
                progress?.Report(GitPullerProgressEvent.RunStarted(0));
                dispatcher.RaiseShutdownStarting();
                return Task.FromResult(new GitPullerRunResult());
            }
        };
        await using var workflow = new RunWorkflow(host, syncService, dispatcher, store);

        await workflow.RunSyncAsync(
                _ => Task.FromResult(CreateRequest()),
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, dispatcher.TryEnqueueCallCount);
        Assert.Equal(1, host.FinishRunCallCount);
        var failureMessage = Assert.Single(host.FailureMessages);
        Assert.False(Assert.Single(host.FailureWasCanceled));
        Assert.Contains("shutting down", failureMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PersistedRunStatus.Failed, store.SavedStates[^1].Status);
        Assert.Equal(failureMessage, store.SavedStates[^1].ErrorMessage);
    }

    [Fact]
    public async Task RunSyncAsync_WhenCanceled_FinishesAndPersistsCanceledState()
    {
        var host = new FakeRunWorkflowHost();
        var store = new InMemoryRunStateStore();
        using var cancellationSource = new CancellationTokenSource();
        var syncService = new FakeSyncService
        {
            RunAllAsyncHandler = (_, _, cancellationToken) =>
            {
                cancellationSource.Cancel();
                return Task.FromException<GitPullerRunResult>(
                    new OperationCanceledException(cancellationToken));
            }
        };
        await using var workflow = new RunWorkflow(
            host,
            syncService,
            ImmediateViewModelDispatcher.Instance,
            store);

        await workflow.RunSyncAsync(
                _ => Task.FromResult(CreateRequest()),
                cancellationSource.Token)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, host.FinishRunCallCount);
        Assert.Equal("Sync was canceled.", Assert.Single(host.FailureMessages));
        Assert.True(Assert.Single(host.FailureWasCanceled));
        Assert.Equal(PersistedRunStatus.Canceled, store.SavedStates[^1].Status);
        Assert.Equal("Sync was canceled.", store.SavedStates[^1].ErrorMessage);
    }

    [Fact]
    public async Task DisposeAsync_WhenCompletionBarrierIsPending_PersistsCanceledFinalState()
    {
        var host = new FakeRunWorkflowHost();
        var store = new InMemoryRunStateStore();
        var dispatcher = new QueuedDispatcher();
        var syncService = new FakeSyncService
        {
            RunAllAsyncHandler = (_, progress, _) =>
            {
                progress?.Report(GitPullerProgressEvent.RunStarted(0));
                return Task.FromResult(new GitPullerRunResult());
            }
        };
        var workflow = new RunWorkflow(host, syncService, dispatcher, store);

        var runTask = workflow.RunSyncAsync(
            _ => Task.FromResult(CreateRequest()),
            CancellationToken.None);
        await dispatcher.ActionQueued.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(runTask.IsCompleted);
        await workflow.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));
        dispatcher.DrainAll();

        Assert.Equal("Sync was canceled.", Assert.Single(host.FailureMessages));
        Assert.True(Assert.Single(host.FailureWasCanceled));
        Assert.Equal(PersistedRunStatus.Canceled, store.SavedStates[^1].Status);
        Assert.Equal("Sync was canceled.", store.SavedStates[^1].ErrorMessage);
    }

    [Fact]
    public async Task RunSyncAsync_WhenStopBarrierApplyFails_StillPersistsOriginalFailure()
    {
        var host = new FakeRunWorkflowHost
        {
            ProgressApplyException = new InvalidOperationException("progress apply failed")
        };
        var store = new InMemoryRunStateStore();
        var dispatcher = new QueuedDispatcher();
        var syncService = new FakeSyncService
        {
            RunAllAsyncHandler = (_, progress, _) =>
            {
                progress?.Report(GitPullerProgressEvent.RunStarted(0));
                return Task.FromException<GitPullerRunResult>(new IOException("original sync failure"));
            }
        };
        await using var workflow = new RunWorkflow(host, syncService, dispatcher, store);

        var runTask = workflow.RunSyncAsync(
            _ => Task.FromResult(CreateRequest()),
            CancellationToken.None);
        await dispatcher.ActionQueued.WaitAsync(TimeSpan.FromSeconds(2));
        dispatcher.DrainAll();
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("original sync failure", Assert.Single(host.FailureMessages));
        Assert.Equal("progress apply failed", workflow.LastProgressFlushError);
        Assert.Equal(PersistedRunStatus.Failed, store.SavedStates[^1].Status);
        Assert.Equal("original sync failure", store.SavedStates[^1].ErrorMessage);
    }

    [Fact]
    public async Task RetrySelectedAsync_WhenDispatcherRejectsResultEnqueue_FailsAndPersistsFinalState()
    {
        var host = new FakeRunWorkflowHost();
        var store = new InMemoryRunStateStore();
        var syncService = new FakeSyncService
        {
            RetryRepositoryAsyncHandler = (_, _, _, _) => Task.FromResult(new RepoResult())
        };
        await using var workflow = new RunWorkflow(
            host,
            syncService,
            new RejectingAsyncEnqueueDispatcher(),
            store);

        await workflow.RetrySelectedAsync(
                CreateRequest(),
                "test-library\\repo",
                "repo",
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, host.FinishRunCallCount);
        var failureMessage = Assert.Single(host.FailureMessages);
        Assert.False(Assert.Single(host.FailureWasCanceled));
        Assert.Contains("rejected", failureMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, host.RetryCompletedCallCount);
        Assert.Equal(PersistedRunStatus.Failed, store.SavedStates[^1].Status);
        Assert.Equal(failureMessage, store.SavedStates[^1].ErrorMessage);
    }

    private static GitPullerRunRequest CreateRequest()
    {
        return new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory("test-library", []));
    }

    private sealed class FakeSyncService : IGitPullerSyncService
    {
        public Func<
            GitPullerRunRequest,
            IProgress<GitPullerProgressEvent>?,
            CancellationToken,
            Task<GitPullerRunResult>>? RunAllAsyncHandler { get; set; }
        public Func<GitPullerRunRequest, string, IProgress<GitPullerProgressEvent>?, CancellationToken, Task<RepoResult>>?
            RetryRepositoryAsyncHandler { get; set; }
        public Action<GitPullerRunResult, GitPullerProgressMetrics>? FinalizeRunReportHandler { get; set; }
        public int FinalizeRunReportCallCount { get; private set; }

        public string GetDefaultLibraryRoot() => "test-library";

        public Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
            string libraryRoot,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<GitPullerRunResult> RunAllAsync(
            GitPullerRunRequest request,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            return RunAllAsyncHandler?.Invoke(request, progress, cancellationToken)
                ?? Task.FromResult(new GitPullerRunResult());
        }

        public void FinalizeRunReport(
            GitPullerRunResult runResult,
            GitPullerProgressMetrics progressMetrics)
        {
            FinalizeRunReportCallCount++;
            FinalizeRunReportHandler?.Invoke(runResult, progressMetrics);
        }

        public Task<RepoResult> RetryRepositoryAsync(
            GitPullerRunRequest previousRunRequest,
            string repoPath,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            return RetryRepositoryAsyncHandler?.Invoke(
                    previousRunRequest,
                    repoPath,
                    progress,
                    cancellationToken)
                ?? throw new NotSupportedException();
        }

        public Task<GitPullerRunResult> RetryRepositoriesAsync(
            GitPullerRunRequest previousRunRequest,
            IReadOnlyCollection<string> repositoryPaths,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class FakeRunWorkflowHost : IRunWorkflowHost
    {
        public Exception? ProgressApplyException { get; init; }
        public List<string> FailureMessages { get; } = [];
        public List<bool> FailureWasCanceled { get; } = [];
        public int FinishRunCallCount { get; private set; }
        public int RetryCompletedCallCount { get; private set; }
        public int RunCompletedCallCount { get; private set; }

        public string CurrentProgressMessage => "Ready";

        public RunWorkflowSnapshot CaptureRunStateSnapshot()
        {
            return new RunWorkflowSnapshot(
                "test-library",
                0,
                0,
                "Ready",
                null,
                Array.Empty<RepositoryResultViewModel>());
        }

        public void PrepareSync() { }
        public void BeginRun(int totalRepositories, string message) { }
        public void BeginRetry(int totalRepositories, string message) { }
        public void FailRun(string message, bool canceled = false)
        {
            FailureMessages.Add(message);
            FailureWasCanceled.Add(canceled);
        }
        public void FinishRun(bool flushDeferredNavigation) => FinishRunCallCount++;
        public void SetRepositoryNavigationRefreshDeferred(bool deferred) { }
        public void SetRunProgress(int completedRepositories, int totalRepositories, string message)
        {
            if (ProgressApplyException is not null)
            {
                throw ProgressApplyException;
            }
        }
        public void ApplyRepositoryProgressResult(RepoResult result, RepositoryDescriptor? repository) { }
        public void ApplyRepositoryCompletionBatch(IReadOnlyList<GitPullerProgressEvent> completionEvents) { }
        public void ApplyRunCompleted(GitPullerRunResult runResult) => RunCompletedCallCount++;
        public void ApplyRetryCompleted(RepoResult retryResult) => RetryCompletedCallCount++;
        public void ApplyRetryIssuesCompleted(int requestedCount, IReadOnlyList<RepoResult> completedResults) { }
        public void ApplyRetryIssuesCanceled(int requestedCount, IReadOnlyList<RepoResult> completedResults) { }
    }

    private sealed class InMemoryRunStateStore : IRunStateStore
    {
        private readonly object gate = new();
        private readonly List<PersistedRunState> savedStates = [];

        public PersistedRunState? Load(string libraryRoot)
        {
            lock (gate)
            {
                return savedStates.LastOrDefault();
            }
        }

        public void Save(PersistedRunState state)
        {
            lock (gate)
            {
                savedStates.Add(state);
            }
        }

        public PersistedRunState[] SavedStates
        {
            get
            {
                lock (gate)
                {
                    return savedStates.ToArray();
                }
            }
        }
    }

    private sealed class RejectingDispatcher : IViewModelDispatcher
    {
        public bool TryEnqueue(Action action) => false;

        public Task EnqueueAsync(Action action)
        {
            return Task.FromException(new InvalidOperationException("The test dispatcher rejected an action."));
        }
    }

    private sealed class QueuedDispatcher : IViewModelDispatcher
    {
        private readonly Queue<Action> pending = new();
        private readonly TaskCompletionSource actionQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ActionQueued => actionQueued.Task;

        public bool TryEnqueue(Action action)
        {
            pending.Enqueue(action);
            actionQueued.TrySetResult();
            return true;
        }

        public Task EnqueueAsync(Action action)
        {
            return TryEnqueue(action)
                ? Task.CompletedTask
                : Task.FromException(new InvalidOperationException("The test dispatcher rejected an action."));
        }

        public void DrainAll()
        {
            while (pending.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    private sealed class ShutdownDispatcher : IViewModelDispatcherWithLifecycle
    {
        private readonly Queue<Action> pending = new();

        public event Action? ShutdownStarting;
        public int TryEnqueueCallCount { get; private set; }

        public bool TryEnqueue(Action action)
        {
            TryEnqueueCallCount++;
            pending.Enqueue(action);
            return true;
        }

        public Task EnqueueAsync(Action action)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!TryEnqueue(() =>
            {
                try
                {
                    action();
                    completion.SetResult();
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            }))
            {
                completion.SetException(new InvalidOperationException("The test dispatcher rejected an action."));
            }

            return completion.Task;
        }

        public void RaiseShutdownStarting() => ShutdownStarting?.Invoke();
    }

    private sealed class RejectingAsyncEnqueueDispatcher : IViewModelDispatcher
    {
        public bool TryEnqueue(Action action)
        {
            action();
            return true;
        }

        public Task EnqueueAsync(Action action)
        {
            return Task.FromException(new InvalidOperationException("The test dispatcher rejected an action."));
        }
    }
}
