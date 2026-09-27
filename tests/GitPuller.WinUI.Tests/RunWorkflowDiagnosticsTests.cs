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

    private sealed class FakeSyncService : IGitPullerSyncService
    {
        public Func<
            GitPullerRunRequest,
            IProgress<GitPullerProgressEvent>?,
            CancellationToken,
            Task<GitPullerRunResult>>? RunAllAsyncHandler { get; set; }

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

        public Task<RepoResult> RetryRepositoryAsync(
            GitPullerRunRequest previousRunRequest,
            string repoPath,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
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
        public void FailRun(string message, bool canceled = false) { }
        public void FinishRun(bool flushDeferredNavigation) { }
        public void SetRepositoryNavigationRefreshDeferred(bool deferred) { }
        public void SetRunProgress(int completedRepositories, int totalRepositories, string message) { }
        public void ApplyRepositoryProgressResult(RepoResult result, RepositoryDescriptor? repository) { }
        public void ApplyRepositoryCompletionBatch(IReadOnlyList<GitPullerProgressEvent> completionEvents) { }
        public void ApplyRunCompleted(GitPullerRunResult runResult) { }
        public void ApplyRetryCompleted(RepoResult retryResult) { }
        public void ApplyRetryIssuesCompleted(int requestedCount, IReadOnlyList<RepoResult> completedResults) { }
        public void ApplyRetryIssuesCanceled(int requestedCount, IReadOnlyList<RepoResult> completedResults) { }
    }
}
