using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.ViewModels;

/// <summary>
/// Owns the run/retry lifecycle and its persisted progress state. The host is
/// deliberately limited to binding-facing state updates and repository-result
/// projection.
/// </summary>
internal sealed class RunWorkflow : IAsyncDisposable
{
    private readonly IRunWorkflowHost host;
    private readonly IGitPullerSyncService? syncService;
    private readonly IViewModelDispatcher dispatcher;
    private readonly IRunStateStore? runStateStore;
    private readonly RunStateCheckpointWriter? checkpointWriter;
    private long rootGeneration = 1;
    private long nextRunGeneration;
    private RunStateVersion? activeRunStateVersion;
    private bool runCompletionApplied;

    public RunWorkflow(
        IRunWorkflowHost host,
        IGitPullerSyncService? syncService,
        IViewModelDispatcher dispatcher,
        IRunStateStore? runStateStore)
    {
        this.host = host;
        this.syncService = syncService;
        this.dispatcher = dispatcher;
        this.runStateStore = runStateStore;
        checkpointWriter = runStateStore is null ? null : new RunStateCheckpointWriter(runStateStore);
    }

    public DateTimeOffset CurrentRunStartedAt { get; set; }

    internal CoalescingProgressSnapshot? LastProgressMetrics { get; private set; }

    internal string? LastReportFinalizationError { get; private set; }

    public void NotifyLibraryRootChanged() => Interlocked.Increment(ref rootGeneration);

    public async Task<PreparedRunState?> LoadPersistedRunStateAsync(
        string libraryRoot,
        CancellationToken cancellationToken)
    {
        if (runStateStore is null)
        {
            return null;
        }

        var state = await runStateStore
            .LoadAsync(libraryRoot, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (state is null || !PathsEqual(state.LibraryRoot, libraryRoot))
        {
            return null;
        }

        return await Task.Run(
            () => PreparePersistedRunState(state),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task PersistInterruptedRunStateAsync(
        PreparedRunState? preparedRunState,
        CancellationToken cancellationToken)
    {
        if (runStateStore is null || preparedRunState?.InterruptedState is not { } interruptedState)
        {
            return;
        }

        await runStateStore
            .SaveAsync(interruptedState, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RunSyncAsync(
        Func<CancellationToken, Task<GitPullerRunRequest>> loadRequestAsync,
        CancellationToken cancellationToken)
    {
        if (syncService is null)
        {
            return;
        }

        LastProgressMetrics = null;
        LastReportFinalizationError = null;
        host.PrepareSync();
        RunStateVersion? runStateVersion = null;
        CoalescingProgress? progress = null;

        try
        {
            var request = await loadRequestAsync(cancellationToken);
            runCompletionApplied = false;
            CurrentRunStartedAt = DateTimeOffset.Now;
            host.BeginRun(request.Inventory.Repositories.Count, "Starting sync...");
            runStateVersion = await BeginRunStateAsync();

            host.SetRepositoryNavigationRefreshDeferred(true);
            progress = CreateProgress(runStateVersion);
            var runResult = await syncService.RunAllAsync(
                request,
                progress,
                cancellationToken);
            await progress.CompleteAsync(runResult);
            FinalizeRunReportBestEffort(runResult, progress.MetricsSnapshot);
            await WriteFinalRunStateAsync(
                runStateVersion,
                string.IsNullOrWhiteSpace(runResult.ErrorMessage)
                    ? PersistedRunStatus.Completed
                    : PersistedRunStatus.Failed,
                runResult.CompletedAt == default ? DateTimeOffset.Now : runResult.CompletedAt,
                runResult.ErrorMessage,
                runResult.WarningMessage);
        }
        catch (OperationCanceledException)
        {
            if (progress is not null)
            {
                await progress.StopAsync();
            }

            host.FailRun("Sync was canceled.", canceled: true);
            await WriteFinalRunStateAsync(
                runStateVersion,
                PersistedRunStatus.Canceled,
                completedAt: DateTimeOffset.Now,
                errorMessage: "Sync was canceled.");
        }
        catch (Exception ex)
        {
            if (progress is not null)
            {
                await progress.StopAsync();
            }

            host.FailRun(ex.Message);
            await WriteFinalRunStateAsync(
                runStateVersion,
                PersistedRunStatus.Failed,
                completedAt: DateTimeOffset.Now,
                errorMessage: ex.Message);
        }
        finally
        {
            LastProgressMetrics = progress?.MetricsSnapshot;
            host.FinishRun(flushDeferredNavigation: true);
        }
    }

    public async Task RetrySelectedAsync(
        GitPullerRunRequest request,
        string repositoryPath,
        string repositoryName,
        CancellationToken cancellationToken)
    {
        if (syncService is null)
        {
            return;
        }

        LastProgressMetrics = null;
        CurrentRunStartedAt = DateTimeOffset.Now;
        host.BeginRetry(1, $"Retrying {repositoryName}...");
        var runStateVersion = await BeginRunStateAsync();
        var progress = CreateProgress(runStateVersion);

        try
        {
            var retryResult = await syncService.RetryRepositoryAsync(
                request,
                repositoryPath,
                progress,
                cancellationToken);
            await progress.StopAsync();
            await dispatcher.EnqueueAsync(() => host.ApplyRetryCompleted(retryResult));
            await WriteFinalRunStateAsync(
                runStateVersion,
                PersistedRunStatus.Completed,
                completedAt: retryResult.CompletedAt == default ? DateTimeOffset.Now : retryResult.CompletedAt);
        }
        catch (OperationCanceledException)
        {
            await progress.StopAsync();
            host.FailRun("Retry was canceled.", canceled: true);
            await WriteFinalRunStateAsync(
                runStateVersion,
                PersistedRunStatus.Canceled,
                completedAt: DateTimeOffset.Now,
                errorMessage: "Retry was canceled.");
        }
        catch (Exception ex)
        {
            await progress.StopAsync();
            host.FailRun(ex.Message);
            await WriteFinalRunStateAsync(
                runStateVersion,
                PersistedRunStatus.Failed,
                completedAt: DateTimeOffset.Now,
                errorMessage: ex.Message);
        }
        finally
        {
            LastProgressMetrics = progress.MetricsSnapshot;
            host.FinishRun(flushDeferredNavigation: false);
        }
    }

    public async Task RetrySelectedIssuesAsync(
        GitPullerRunRequest request,
        IReadOnlyList<string> targetPaths,
        CancellationToken cancellationToken)
    {
        if (syncService is null || targetPaths.Count == 0)
        {
            return;
        }

        LastProgressMetrics = null;
        CurrentRunStartedAt = DateTimeOffset.Now;
        host.BeginRetry(targetPaths.Count, $"Retrying {targetPaths.Count} repositories...");
        var runStateVersion = await BeginRunStateAsync();
        CoalescingProgress? progress = null;

        try
        {
            host.SetRepositoryNavigationRefreshDeferred(true);
            progress = CreateProgress(runStateVersion, applyRunCompletion: false);
            var runResult = await syncService.RetryRepositoriesAsync(
                request,
                targetPaths,
                progress,
                cancellationToken);
            await progress.CompleteAsync(runResult);

            if (runResult.WasCanceled)
            {
                await dispatcher.EnqueueAsync(() => host.ApplyRetryIssuesCanceled(
                    targetPaths.Count,
                    runResult.RepositoryResults));
                await WriteFinalRunStateAsync(
                    runStateVersion,
                    PersistedRunStatus.Canceled,
                    completedAt: runResult.CompletedAt == default ? DateTimeOffset.Now : runResult.CompletedAt,
                    errorMessage: "Retry selected was canceled.");
                return;
            }

            await dispatcher.EnqueueAsync(() => host.ApplyRetryIssuesCompleted(
                targetPaths.Count,
                runResult.RepositoryResults));
            await WriteFinalRunStateAsync(
                runStateVersion,
                PersistedRunStatus.Completed,
                completedAt: runResult.CompletedAt == default ? DateTimeOffset.Now : runResult.CompletedAt,
                warningMessage: runResult.WarningMessage);
        }
        catch (OperationCanceledException)
        {
            if (progress is not null)
            {
                await progress.StopAsync();
            }

            host.FailRun("Retry selected was canceled.", canceled: true);
            await WriteFinalRunStateAsync(
                runStateVersion,
                PersistedRunStatus.Canceled,
                completedAt: DateTimeOffset.Now,
                errorMessage: "Retry selected was canceled.");
        }
        catch (Exception ex)
        {
            if (progress is not null)
            {
                await progress.StopAsync();
            }

            host.FailRun(ex.Message);
            await WriteFinalRunStateAsync(
                runStateVersion,
                PersistedRunStatus.Failed,
                completedAt: DateTimeOffset.Now,
                errorMessage: ex.Message);
        }
        finally
        {
            LastProgressMetrics = progress?.MetricsSnapshot;
            host.FinishRun(flushDeferredNavigation: true);
        }
    }

    public void ResetLoadedRun()
    {
        CurrentRunStartedAt = default;
        runCompletionApplied = false;
    }

    public async ValueTask DisposeAsync()
    {
        if (checkpointWriter is not null)
        {
            await checkpointWriter.DisposeAsync().ConfigureAwait(false);
        }
    }

    private CoalescingProgress CreateProgress(
        RunStateVersion? runStateVersion = null,
        bool applyRunCompletion = true)
    {
        return new CoalescingProgress(
            dispatcher,
            progressEvents => ApplyProgressBatch(progressEvents, runStateVersion, applyRunCompletion));
    }

    private void FinalizeRunReportBestEffort(
        GitPullerRunResult runResult,
        CoalescingProgressSnapshot metrics)
    {
        try
        {
            syncService?.FinalizeRunReport(
                runResult,
                new GitPullerProgressMetrics(
                    metrics.ReportCalls,
                    metrics.AcceptedEvents,
                    metrics.AppliedBatches,
                    metrics.CoalescedEvents,
                    metrics.DroppedEvents,
                    metrics.DispatcherRejections,
                    metrics.Drains));
        }
        catch (Exception ex)
        {
            LastReportFinalizationError = ex.Message;
        }
    }

    private void ApplyProgressBatch(
        IReadOnlyList<GitPullerProgressEvent> progressEvents,
        RunStateVersion? runStateVersion,
        bool applyRunCompletion)
    {
        if (progressEvents.Count == 1)
        {
            ApplyProgressEvent(progressEvents[0], runStateVersion, applyRunCompletion);
            return;
        }

        var completionEvents = progressEvents
            .Where(progressEvent =>
                progressEvent.Kind == GitPullerProgressEventKind.RepositoryCompleted
                && progressEvent.RepositoryResult is not null)
            .ToArray();
        if (completionEvents.Length > 0)
        {
            host.ApplyRepositoryCompletionBatch(completionEvents);
        }

        var finalResult = progressEvents
            .LastOrDefault(progressEvent => progressEvent.Kind == GitPullerProgressEventKind.RunCompleted)
            ?.RunResult;
        if (finalResult is not null)
        {
            if (applyRunCompletion)
            {
                ApplyRunCompleted(finalResult);
            }

            return;
        }

        ApplyProgressStatus(progressEvents[^1]);
        TryCheckpointRunState(runStateVersion);
    }

    private void ApplyProgressEvent(
        GitPullerProgressEvent progressEvent,
        RunStateVersion? runStateVersion,
        bool applyRunCompletion)
    {
        switch (progressEvent.Kind)
        {
            case GitPullerProgressEventKind.RunStarted:
            case GitPullerProgressEventKind.RepositoryStarted:
                ApplyProgressStatus(progressEvent);
                TryCheckpointRunState(runStateVersion);
                break;

            case GitPullerProgressEventKind.RepositoryCompleted:
                if (progressEvent.RepositoryResult is not null)
                {
                    host.ApplyRepositoryProgressResult(
                        progressEvent.RepositoryResult,
                        progressEvent.Repository);
                }

                ApplyProgressStatus(progressEvent);
                TryCheckpointRunState(runStateVersion);
                break;

            case GitPullerProgressEventKind.RunCompleted:
                if (applyRunCompletion && progressEvent.RunResult is not null)
                {
                    ApplyRunCompleted(progressEvent.RunResult);
                }
                break;
        }
    }

    private void ApplyProgressStatus(GitPullerProgressEvent progressEvent)
    {
        var message = progressEvent.Kind switch
        {
            GitPullerProgressEventKind.RunStarted => progressEvent.Message ?? "Sync started.",
            GitPullerProgressEventKind.RepositoryStarted => progressEvent.Repository is null
                ? "Running repository..."
                : $"Running {progressEvent.Repository.Name}...",
            GitPullerProgressEventKind.RepositoryCompleted => progressEvent.Repository is null
                ? "Repository completed."
                : $"Completed {progressEvent.Repository.Name}.",
            _ => progressEvent.Message ?? host.CurrentProgressMessage
        };
        host.SetRunProgress(
            progressEvent.CompletedRepositories,
            progressEvent.TotalRepositories,
            message);
    }

    private void ApplyRunCompleted(GitPullerRunResult runResult)
    {
        if (runCompletionApplied)
        {
            return;
        }

        runCompletionApplied = true;
        host.ApplyRunCompleted(runResult);
    }

    private PersistedRunState CreateRunStateSnapshot(
        PersistedRunStatus status,
        DateTimeOffset? completedAt = null,
        string? errorMessage = null,
        string? warningMessage = null)
    {
        var snapshot = host.CaptureRunStateSnapshot();
        return new PersistedRunState
        {
            LibraryRoot = snapshot.LibraryRoot,
            Status = status,
            StartedAt = CurrentRunStartedAt == default ? DateTimeOffset.Now : CurrentRunStartedAt,
            CompletedAt = completedAt,
            CompletedRepositories = snapshot.CompletedRepositories,
            TotalRepositories = snapshot.TotalRepositories,
            Message = snapshot.Message,
            ErrorMessage = errorMessage,
            WarningMessage = warningMessage,
            LatestReportPath = snapshot.LatestReportPath,
            RepositoryResults = snapshot.RepositoryResults
                .Select(PersistedRepositoryResult.FromViewModel)
                .ToList()
        };
    }

    private async Task<RunStateVersion?> BeginRunStateAsync()
    {
        if (checkpointWriter is null)
        {
            return null;
        }

        var version = new RunStateVersion(
            Volatile.Read(ref rootGeneration),
            Interlocked.Increment(ref nextRunGeneration));
        activeRunStateVersion = version;
        try
        {
            await checkpointWriter.BeginRunAsync(
                version.RootGeneration,
                version.RunGeneration,
                version.NextSequence(),
                CreateRunStateSnapshot(PersistedRunStatus.Running));
        }
        catch (Exception ex) when (ex is ObjectDisposedException or ArgumentException or InvalidOperationException)
        {
            // Persistence is best effort and must not fail a Git operation.
        }

        return version;
    }

    private void TryCheckpointRunState(RunStateVersion? version)
    {
        if (version is null || checkpointWriter is null)
        {
            return;
        }

        try
        {
            checkpointWriter.TryCheckpoint(
                version.RootGeneration,
                version.RunGeneration,
                version.NextSequence(),
                CreateRunStateSnapshot(PersistedRunStatus.Running));
        }
        catch (Exception ex) when (ex is ObjectDisposedException or ArgumentException or InvalidOperationException)
        {
            // Persistence is best effort and must not fail a Git operation.
        }
    }

    private async Task WriteFinalRunStateAsync(
        RunStateVersion? version,
        PersistedRunStatus status,
        DateTimeOffset? completedAt = null,
        string? errorMessage = null,
        string? warningMessage = null)
    {
        if (version is null || checkpointWriter is null)
        {
            return;
        }

        try
        {
            await checkpointWriter.WriteFinalAsync(
                version.RootGeneration,
                version.RunGeneration,
                version.NextSequence(),
                CreateRunStateSnapshot(status, completedAt, errorMessage, warningMessage));
        }
        catch (Exception ex) when (ex is ObjectDisposedException or ArgumentException or InvalidOperationException)
        {
            // Persistence is best effort and must not fail a Git operation.
        }
        finally
        {
            if (ReferenceEquals(activeRunStateVersion, version))
            {
                activeRunStateVersion = null;
            }
        }
    }

    private static PreparedRunState PreparePersistedRunState(PersistedRunState state)
    {
        var repositoryResults = (state.RepositoryResults ?? [])
            .Select(result => result.ToViewModel())
            .ToArray();
        return new PreparedRunState(
            state,
            repositoryResults,
            state.Status == PersistedRunStatus.Running
                ? CreateInterruptedRunState(state)
                : null);
    }

    private static PersistedRunState CreateInterruptedRunState(PersistedRunState state)
    {
        var previousMessage = string.IsNullOrWhiteSpace(state.Message)
            ? GetDefaultPersistedRunMessage(state.Status)
            : state.Message;
        var repositoryResults = state.RepositoryResults ?? [];
        var totalRepositories = Math.Max(
            Math.Max(0, state.TotalRepositories),
            Math.Max(repositoryResults.Count, state.CompletedRepositories));
        var completedRepositories = Math.Clamp(
            state.CompletedRepositories,
            0,
            totalRepositories == 0 ? int.MaxValue : totalRepositories);
        return new PersistedRunState
        {
            LibraryRoot = state.LibraryRoot,
            Status = PersistedRunStatus.Interrupted,
            StartedAt = state.StartedAt,
            CompletedAt = DateTimeOffset.Now,
            CompletedRepositories = completedRepositories,
            TotalRepositories = totalRepositories,
            Message = $"Previous sync was interrupted. Last saved progress: {previousMessage}",
            ErrorMessage = $"Previous sync was interrupted before completion. Last saved progress: {previousMessage}",
            WarningMessage = state.WarningMessage,
            LatestReportPath = state.LatestReportPath,
            RepositoryResults = repositoryResults
                .Select(ClonePersistedRepositoryResult)
                .ToList()
        };
    }

    private static PersistedRepositoryResult ClonePersistedRepositoryResult(PersistedRepositoryResult result)
    {
        return new PersistedRepositoryResult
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
        };
    }

    internal static string GetDefaultPersistedRunMessage(PersistedRunStatus status)
    {
        return status switch
        {
            PersistedRunStatus.Running => "Sync was running.",
            PersistedRunStatus.Failed => "Sync failed.",
            PersistedRunStatus.Canceled => "Sync was canceled.",
            PersistedRunStatus.Interrupted => "Sync was interrupted.",
            _ => "Sync completed."
        };
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class RunStateVersion(long rootGeneration, long runGeneration)
    {
        private long sequence = -1;

        public long RootGeneration { get; } = rootGeneration;
        public long RunGeneration { get; } = runGeneration;
        public long NextSequence() => Interlocked.Increment(ref sequence);
    }
}

internal sealed record PreparedRunState(
    PersistedRunState State,
    IReadOnlyList<RepositoryResultViewModel> RepositoryResults,
    PersistedRunState? InterruptedState);

internal sealed record RunWorkflowSnapshot(
    string LibraryRoot,
    int CompletedRepositories,
    int TotalRepositories,
    string Message,
    string? LatestReportPath,
    IReadOnlyList<RepositoryResultViewModel> RepositoryResults);

internal interface IRunWorkflowHost
{
    string CurrentProgressMessage { get; }
    RunWorkflowSnapshot CaptureRunStateSnapshot();
    void PrepareSync();
    void BeginRun(int totalRepositories, string message);
    void BeginRetry(int totalRepositories, string message);
    void FailRun(string message, bool canceled = false);
    void FinishRun(bool flushDeferredNavigation);
    void SetRepositoryNavigationRefreshDeferred(bool deferred);
    void SetRunProgress(int completedRepositories, int totalRepositories, string message);
    void ApplyRepositoryProgressResult(RepoResult result, RepositoryDescriptor? repository);
    void ApplyRepositoryCompletionBatch(IReadOnlyList<GitPullerProgressEvent> completionEvents);
    void ApplyRunCompleted(GitPullerRunResult runResult);
    void ApplyRetryCompleted(RepoResult retryResult);
    void ApplyRetryIssuesCompleted(int requestedCount, IReadOnlyList<RepoResult> completedResults);
    void ApplyRetryIssuesCanceled(int requestedCount, IReadOnlyList<RepoResult> completedResults);
}
