namespace GitPuller;

/// <summary>
/// Creates, executes, retries, and records the Git command attempts issued by a runner.
/// Repository workflow decisions remain with <see cref="GitPullerRunner"/>.
/// </summary>
internal sealed class GitCommandGateway
{
    internal const int MaxLockAttempts = 3;
    internal const int RetryDelayBaseMilliseconds = 1000;

    private readonly IGitCommandExecutor commandExecutor;
    private readonly GitLockRecoveryService lockRecoveryService;

    public GitCommandGateway(
        IGitCommandExecutor commandExecutor,
        GitLockRecoveryService lockRecoveryService)
    {
        this.commandExecutor = commandExecutor ?? throw new ArgumentNullException(nameof(commandExecutor));
        this.lockRecoveryService = lockRecoveryService ?? throw new ArgumentNullException(nameof(lockRecoveryService));
    }

    public LogicalOperation CreateLogicalOperation() => new();

    public (int rc, string output) RunGit(
        string workingDirectory,
        string arguments,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken) =>
        RunGit(
            workingDirectory,
            arguments,
            category,
            options,
            repositoryResult,
            cancellationToken,
            CreateLogicalOperation());

    public (int rc, string output) RunGit(
        string workingDirectory,
        string arguments,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken,
        LogicalOperation logicalOperation)
    {
        (int rc, string output) lastResult = (-1, string.Empty);

        for (var attempt = 0; attempt < MaxLockAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var executionResult = ExecuteRawAttempt(
                workingDirectory,
                arguments,
                category,
                options.GitTimeoutMilliseconds,
                repositoryResult,
                cancellationToken,
                logicalOperation);
            var output = GetCommandOutput(category, executionResult);
            lastResult = (executionResult.ExitCode, output);
            if (executionResult.ExitCode == 0
                || !LooksLikeGitLockFailure(output)
                || attempt == MaxLockAttempts - 1)
            {
                return lastResult;
            }

            lockRecoveryService.Cleanup(
                workingDirectory,
                options,
                repositoryResult,
                IsObservedGitLockFailure(executionResult, output)
                    ? GitLockCleanupContext.ObservedGitLockFailure
                    : GitLockCleanupContext.Proactive);
            WaitBeforeRetry(RetryDelayBaseMilliseconds * (attempt + 1), cancellationToken);
        }

        return lastResult;
    }

    public (int rc, string output) RunGit(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken) =>
        RunGitWithInput(
            workingDirectory,
            arguments,
            standardInput: null,
            category,
            options,
            repositoryResult,
            cancellationToken);

    public (int rc, string output) RunGitWithInput(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        string? standardInput,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken)
    {
        var logicalOperation = CreateLogicalOperation();
        (int rc, string output) lastResult = (-1, string.Empty);

        for (var attempt = 0; attempt < MaxLockAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var executionResult = ExecuteStructuredAttempt(
                workingDirectory,
                arguments,
                standardInput,
                category,
                options.GitTimeoutMilliseconds,
                repositoryResult,
                cancellationToken,
                logicalOperation);
            var output = GetCommandOutput(category, executionResult);
            lastResult = (executionResult.ExitCode, output);
            if (executionResult.ExitCode == 0
                || !LooksLikeGitLockFailure(output)
                || attempt == MaxLockAttempts - 1)
            {
                return lastResult;
            }

            lockRecoveryService.Cleanup(
                workingDirectory,
                options,
                repositoryResult,
                IsObservedGitLockFailure(executionResult, output)
                    ? GitLockCleanupContext.ObservedGitLockFailure
                    : GitLockCleanupContext.Proactive);
            WaitBeforeRetry(RetryDelayBaseMilliseconds * (attempt + 1), cancellationToken);
        }

        return lastResult;
    }

    public GitCommandExecutionResult ExecuteRawAttempt(
        string workingDirectory,
        string arguments,
        GitCommandCategory category,
        int timeoutMilliseconds,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken,
        LogicalOperation logicalOperation)
    {
        var request = GitCommandRequest.Raw(
            workingDirectory,
            arguments,
            timeoutMilliseconds,
            category,
            logicalOperation.Id,
            GitCommandIds.CreateCommandAttemptId(),
            logicalOperation.NextAttemptNumber(),
            cancellationToken);
        return ExecuteAndRecord(request, repositoryResult);
    }

    public GitCommandExecutionResult ExecuteStructuredAttempt(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        string? standardInput,
        GitCommandCategory category,
        int timeoutMilliseconds,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken,
        LogicalOperation logicalOperation)
    {
        var request = GitCommandRequest.Structured(
            workingDirectory,
            arguments,
            standardInput,
            timeoutMilliseconds,
            category,
            logicalOperation.Id,
            GitCommandIds.CreateCommandAttemptId(),
            logicalOperation.NextAttemptNumber(),
            cancellationToken);
        return ExecuteAndRecord(request, repositoryResult);
    }

    public GitCommandExecutionResult ExecuteAndRecord(
        GitCommandRequest request,
        RepoResult? repositoryResult)
    {
        try
        {
            var executionResult = commandExecutor.Execute(request);
            RecordOperation(repositoryResult, request, executionResult);
            EnsureProcessTreeExited(request, executionResult, repositoryResult);
            return executionResult;
        }
        catch (GitCommandExecutionCanceledException exception)
        {
            RecordOperation(repositoryResult, request, exception.ExecutionResult);
            throw;
        }
    }

    public static void WaitBeforeRetry(int delayMilliseconds, CancellationToken cancellationToken)
    {
        if (delayMilliseconds <= 0)
        {
            return;
        }

        if (cancellationToken.WaitHandle.WaitOne(delayMilliseconds))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static string GetCommandOutput(
        GitCommandCategory category,
        GitCommandExecutionResult executionResult) =>
        category == GitCommandCategory.SubmoduleStatus
        && executionResult.ExitCode == 0
        && !string.IsNullOrEmpty(executionResult.StandardOutput)
            ? executionResult.StandardOutput.TrimEnd('\r', '\n')
            : executionResult.Output;

    internal static bool IsObservedGitLockFailure(
        GitCommandExecutionResult executionResult,
        string output)
    {
        return executionResult.ProcessStarted
            && executionResult.ExitCode >= 0
            && executionResult.Outcome == GitCommandOutcome.Failure
            && !executionResult.TimedOut
            && !executionResult.Canceled
            && GitRetryPolicy.Assess(output, timedOut: false).Cause == GitRetryCause.Lock;
    }

    private static void EnsureProcessTreeExited(
        GitCommandRequest request,
        GitCommandExecutionResult executionResult,
        RepoResult? repositoryResult)
    {
        if (executionResult.ProcessStarted
            && (executionResult.TimedOut || executionResult.ProcessTermination.ConfirmationAttempted)
            && !executionResult.ProcessTermination.ProcessTreeExitConfirmed)
        {
            throw new GitProcessTreeUnconfirmedException(request, executionResult, repositoryResult);
        }
    }

    private static void RecordOperation(
        RepoResult? repositoryResult,
        GitCommandRequest request,
        GitCommandExecutionResult executionResult)
    {
        if (repositoryResult is null)
        {
            return;
        }

        repositoryResult.Operations.Add(new RepoOperation
        {
            Command = request.CommandLabel,
            Category = request.Category.ToMetricName(),
            Purpose = request.Category.ToPurposeDescription(request.CommandLabel),
            WorkingDirectory = request.WorkingDirectory,
            StartedAt = executionResult.StartedAt,
            Elapsed = executionResult.Elapsed,
            Outcome = ToRepoOperationOutcome(executionResult.Outcome),
            ExitCode = executionResult.ExitCode,
            TimedOut = executionResult.TimedOut,
            TerminationRequested = executionResult.ProcessTermination.TerminationRequested,
            ProcessTreeConfirmationAttempted = executionResult.ProcessTermination.ConfirmationAttempted,
            RootProcessExitConfirmed = executionResult.ProcessTermination.RootProcessExitConfirmed,
            ProcessTreeExitConfirmed = executionResult.ProcessTermination.ProcessTreeExitConfirmed,
            ProcessTreeConfirmationFailureReason = executionResult.ProcessTermination.ConfirmationFailureReason
        });
    }

    private static RepoOperationOutcome ToRepoOperationOutcome(GitCommandOutcome outcome) =>
        outcome switch
        {
            GitCommandOutcome.Success => RepoOperationOutcome.Success,
            GitCommandOutcome.Failure => RepoOperationOutcome.Failure,
            GitCommandOutcome.Timeout => RepoOperationOutcome.Timeout,
            GitCommandOutcome.Canceled => RepoOperationOutcome.Canceled,
            GitCommandOutcome.StartFailure => RepoOperationOutcome.StartFailure,
            _ => RepoOperationOutcome.Unknown
        };

    private static bool LooksLikeGitLockFailure(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        return output.IndexOf(".lock", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("cannot lock", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("could not lock", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("Unable to create", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("another git process seems to be running", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal sealed class LogicalOperation
    {
        private int attemptNumber;

        public string Id { get; } = GitCommandIds.CreateLogicalOperationId();

        public int NextAttemptNumber() => Interlocked.Increment(ref attemptNumber);
    }
}
