using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GitPuller;

internal enum GitCommandCategory
{
    Inventory,
    Fetch,
    RefSnapshot,
    BranchUpdate,
    CommitLog,
    Worktree,
    SubmoduleSync,
    SubmoduleUpdate,
    SubmoduleStatus,
    SubmoduleFetch,
    LockCleanup,
    MaintenanceFallback
}

internal static class GitCommandCategoryExtensions
{
    public static string ToPurposeDescription(this GitCommandCategory category, string commandLabel)
    {
        if (category == GitCommandCategory.Worktree)
        {
            if (commandLabel.Contains("symbolic-ref -q --short refs/remotes/origin/HEAD", StringComparison.Ordinal))
            {
                return "Resolve the default branch through origin/HEAD.";
            }

            if (commandLabel.Contains("checkout -f -B", StringComparison.Ordinal))
            {
                return "Force checkout the selected remote branch.";
            }

            if (commandLabel.Contains("reset --hard", StringComparison.Ordinal))
            {
                return "Make the index and tracked worktree match the selected remote branch.";
            }

            if (commandLabel.Contains("clean -fdx", StringComparison.Ordinal))
            {
                return "Remove untracked and ignored files after force sync.";
            }

            if (commandLabel.Contains("pull --ff-only", StringComparison.Ordinal))
            {
                return "Advance the checked-out branch with a fast-forward-only pull.";
            }
        }

        return category switch
        {
            GitCommandCategory.Inventory => "Inspect repository state needed to choose the update actions.",
            GitCommandCategory.Fetch => "Fetch remote branches and tags and prune deleted remote refs.",
            GitCommandCategory.RefSnapshot => "Read local or remote refs in one batch for branch and change planning.",
            GitCommandCategory.BranchUpdate => "Create or update local branch refs to match remote branches.",
            GitCommandCategory.CommitLog => "Read commit history to report incoming changes.",
            GitCommandCategory.Worktree => "Update or inspect the checked-out worktree.",
            GitCommandCategory.SubmoduleSync => "Synchronize configured submodule URLs.",
            GitCommandCategory.SubmoduleUpdate => "Initialize or update submodules recursively.",
            GitCommandCategory.SubmoduleStatus => "Inspect recursive submodule state and commit IDs.",
            GitCommandCategory.SubmoduleFetch => "Fetch remote data needed by submodule synchronization.",
            GitCommandCategory.LockCleanup => "Remove stale Git lock files before retrying an operation.",
            GitCommandCategory.MaintenanceFallback => "Run fallback repository maintenance after the primary operation failed.",
            _ => "Run a Git operation required by the repository update."
        };
    }

    public static string ToMetricName(this GitCommandCategory category)
    {
        return category switch
        {
            GitCommandCategory.Inventory => "inventory",
            GitCommandCategory.Fetch => "fetch",
            GitCommandCategory.RefSnapshot => "ref-snapshot",
            GitCommandCategory.BranchUpdate => "branch-update",
            GitCommandCategory.CommitLog => "commit-log",
            GitCommandCategory.Worktree => "worktree",
            GitCommandCategory.SubmoduleSync => "submodule-sync",
            GitCommandCategory.SubmoduleUpdate => "submodule-update",
            GitCommandCategory.SubmoduleStatus => "submodule-status",
            GitCommandCategory.SubmoduleFetch => "submodule-fetch",
            GitCommandCategory.LockCleanup => "lock-cleanup",
            GitCommandCategory.MaintenanceFallback => "maintenance-fallback",
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, null)
        };
    }
}

internal enum GitCommandOutcome
{
    Success,
    Failure,
    Timeout,
    Canceled,
    StartFailure
}

internal static class GitCommandOutcomeExtensions
{
    public static string ToMetricName(this GitCommandOutcome outcome)
    {
        return outcome switch
        {
            GitCommandOutcome.Success => "success",
            GitCommandOutcome.Failure => "failure",
            GitCommandOutcome.Timeout => "timeout",
            GitCommandOutcome.Canceled => "canceled",
            GitCommandOutcome.StartFailure => "start-failure",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
        };
    }
}

internal sealed record GitCommandRequest
{
    private GitCommandRequest()
    {
    }

    public required string WorkingDirectory { get; init; }
    public IReadOnlyList<string>? Arguments { get; init; }
    public string? RawArguments { get; init; }
    public string? StandardInput { get; init; }
    public required int TimeoutMilliseconds { get; init; }
    public required GitCommandCategory Category { get; init; }
    public required string LogicalOperationId { get; init; }
    public required string CommandAttemptId { get; init; }
    public required int AttemptNumber { get; init; }
    public required CancellationToken CancellationToken { get; init; }

    public string CommandLabel => RawArguments != null
        ? $"git {RawArguments}"
        : $"git {FormatArgsForLog(Arguments ?? Array.Empty<string>())}";

    public static GitCommandRequest Structured(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        string? standardInput,
        int timeoutMilliseconds,
        GitCommandCategory category,
        string logicalOperationId,
        string commandAttemptId,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return Create(
            workingDirectory,
            arguments.ToArray(),
            rawArguments: null,
            standardInput,
            timeoutMilliseconds,
            category,
            logicalOperationId,
            commandAttemptId,
            attemptNumber,
            cancellationToken);
    }

    public static GitCommandRequest Raw(
        string workingDirectory,
        string rawArguments,
        int timeoutMilliseconds,
        GitCommandCategory category,
        string logicalOperationId,
        string commandAttemptId,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rawArguments);
        return Create(
            workingDirectory,
            arguments: null,
            rawArguments,
            standardInput: null,
            timeoutMilliseconds,
            category,
            logicalOperationId,
            commandAttemptId,
            attemptNumber,
            cancellationToken);
    }

    private static GitCommandRequest Create(
        string workingDirectory,
        IReadOnlyList<string>? arguments,
        string? rawArguments,
        string? standardInput,
        int timeoutMilliseconds,
        GitCommandCategory category,
        string logicalOperationId,
        string commandAttemptId,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalOperationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandAttemptId);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMilliseconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptNumber, 1);

        return new GitCommandRequest
        {
            WorkingDirectory = workingDirectory,
            Arguments = arguments,
            RawArguments = rawArguments,
            StandardInput = standardInput,
            TimeoutMilliseconds = timeoutMilliseconds,
            Category = category,
            LogicalOperationId = logicalOperationId,
            CommandAttemptId = commandAttemptId,
            AttemptNumber = attemptNumber,
            CancellationToken = cancellationToken
        };
    }

    internal static string FormatArgsForLog(IEnumerable<string> arguments)
    {
        return string.Join(" ", arguments.Select(argument =>
        {
            if (argument.Length == 0)
            {
                return "\"\"";
            }

            if (argument.Any(char.IsWhiteSpace) || argument.Contains('"'))
            {
                return "\"" + argument.Replace("\"", "\\\"") + "\"";
            }

            return argument;
        }));
    }
}

internal sealed record GitCommandExecutionResult
{
    public int ExitCode { get; init; }
    public string Output { get; init; } = string.Empty;
    public string StandardOutput { get; init; } = string.Empty;
    public string StandardError { get; init; } = string.Empty;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public TimeSpan Elapsed { get; init; }
    public bool TimedOut { get; init; }
    public bool Canceled { get; init; }
    public bool ProcessStarted { get; init; }
    public int ActiveCommandCount { get; init; }
    public GitCommandOutcome Outcome { get; init; }
    public ProcessTerminationResult ProcessTermination { get; init; } = ProcessTerminationResult.NotAttempted;
}

internal sealed record GitCommandAttemptStarted(
    string WorkingDirectory,
    IReadOnlyList<string>? Arguments,
    string? RawArguments,
    string? StandardInput,
    int TimeoutMilliseconds,
    GitCommandCategory Category,
    string LogicalOperationId,
    string CommandAttemptId,
    int AttemptNumber,
    DateTimeOffset StartedAt,
    int ActiveCommandCount,
    string CommandLabel);

internal sealed record GitCommandAttemptCompleted(
    string WorkingDirectory,
    GitCommandCategory Category,
    string LogicalOperationId,
    string CommandAttemptId,
    int AttemptNumber,
    bool ProcessStarted,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    TimeSpan Elapsed,
    int ExitCode,
    bool TimedOut,
    bool Canceled,
    ProcessTerminationResult ProcessTermination,
    GitCommandOutcome Outcome,
    int ActiveCommandCount,
    string CommandLabel);

internal interface IGitCommandObserver
{
    void OnAttemptStarted(GitCommandAttemptStarted attempt);
    void OnAttemptCompleted(GitCommandAttemptCompleted attempt);
}

internal interface IGitCommandExecutor
{
    GitCommandExecutionResult Execute(GitCommandRequest request);
}

internal sealed class GitCommandExecutionCanceledException : OperationCanceledException
{
    public GitCommandExecutionCanceledException(GitCommandExecutionResult executionResult, CancellationToken cancellationToken)
        : base("The Git command was canceled.", innerException: null, cancellationToken)
    {
        ExecutionResult = executionResult;
    }

    public GitCommandExecutionResult ExecutionResult { get; }
}

internal static class GitCommandIds
{
    public static string CreateLogicalOperationId() => $"logical-{Guid.NewGuid():N}";
    public static string CreateCommandAttemptId() => $"attempt-{Guid.NewGuid():N}";
}

internal sealed class GitCommandExecutor : IGitCommandExecutor
{
    private readonly IGitCommandObserver? observer;
    private readonly IGitProcessLauncher processLauncher;
    private int activeCommandCount;

    public GitCommandExecutor(IGitCommandObserver? observer = null, IGitProcessLauncher? processLauncher = null)
    {
        this.observer = observer;
        this.processLauncher = processLauncher ?? GitProcessLaunchers.CreateDefault();
    }

    public GitCommandExecutionResult Execute(GitCommandRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.CancellationToken.ThrowIfCancellationRequested();

        var processStartInfo = CreateProcessStartInfo(request);
        request.CancellationToken.ThrowIfCancellationRequested();

        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        var activeAtStart = 0;
        var activeCountIncremented = false;
        var processStarted = false;
        IGitProcessSession? process = null;

        NotifyStarted(new GitCommandAttemptStarted(
            request.WorkingDirectory,
            request.Arguments,
            request.RawArguments,
            request.StandardInput,
            request.TimeoutMilliseconds,
            request.Category,
            request.LogicalOperationId,
            request.CommandAttemptId,
            request.AttemptNumber,
            startedAt,
            activeAtStart,
            request.CommandLabel));

        try
        {
            // This is the app-invocation counter boundary. Cancellation observed above it is not an attempt.
            process = processLauncher.Start(processStartInfo);
            processStarted = true;
            activeAtStart = Interlocked.Increment(ref activeCommandCount);
            activeCountIncremented = true;
                var stdout = process.StandardOutput;
                var stderr = process.StandardError;

                if (request.StandardInput != null)
                {
                    process.WriteStandardInput(request.StandardInput);
                    process.CloseStandardInput();
                }

                if (!WaitForExit(process, request.TimeoutMilliseconds, request.CancellationToken))
                {
                    var termination = process.TerminateAndConfirm(TimeSpan.FromSeconds(5));
                    var timeoutDetails = BuildTimeoutDetails(
                        stdout,
                        stderr,
                        request.TimeoutMilliseconds,
                        request.CommandLabel,
                        request.WorkingDirectory,
                        termination);
                    return Complete(
                        request,
                        startedAt,
                        stopwatch,
                        activeAtStart,
                        processStarted: true,
                        exitCode: -1,
                        timeoutDetails,
                        timedOut: true,
                        canceled: false,
                        GitCommandOutcome.Timeout,
                        processTermination: termination);
                }

                var processTreeConfirmed = process.WaitForTreeExit(TimeSpan.FromSeconds(5), out var treeFailureReason);
                if (!processTreeConfirmed && process.SupportsProcessTreeConfirmation)
                {
                    var termination = process.TerminateAndConfirm(TimeSpan.FromSeconds(5));
                    var treeFailureOutput = string.Join(Environment.NewLine,
                        "The root Git process exited without confirming that its full process tree exited.",
                        "Root process exit confirmed: true.",
                        $"Full process tree exit confirmed: {termination.ProcessTreeExitConfirmed}.",
                        $"Tree wait: {treeFailureReason ?? "no reason provided"}",
                        $"Termination: {termination.ConfirmationFailureReason ?? "no reason provided"}");
                    return Complete(
                        request,
                        startedAt,
                        stopwatch,
                        activeAtStart,
                        processStarted: true,
                        exitCode: -1,
                        output: treeFailureOutput,
                        timedOut: false,
                        canceled: false,
                        GitCommandOutcome.Failure,
                        processTermination: termination with { RootProcessExitConfirmed = true });
                }

                if (!GitProcessOutputDrain.WaitForCompletion(stdout, stderr))
                {
                    var termination = process.TerminateAndConfirm(TimeSpan.FromSeconds(5));
                    var reason = "Standard output or standard error remained open after the Git root process exited; treating process-tree exit as unconfirmed.";
                    var outputTermination = termination with
                    {
                        RootProcessExitConfirmed = true,
                        ProcessTreeExitConfirmed = false,
                        ConfirmationFailureReason = string.IsNullOrWhiteSpace(termination.ConfirmationFailureReason)
                            ? reason
                            : $"{termination.ConfirmationFailureReason} {reason}",
                        ConfirmationAttempted = true
                    };
                    var outputDrainFailure = string.Join(Environment.NewLine,
                        "Git exited, but redirected output did not reach EOF within the post-exit drain period.",
                        $"Output drain limit: {GitProcessOutputDrain.PostExitGracePeriod.TotalSeconds:0} seconds.",
                        $"Standard output complete: {stdout.IsCompleted}.",
                        $"Standard error complete: {stderr.IsCompleted}.",
                        "The process tree is treated as unconfirmed; no repository follow-up should run.");
                    return Complete(
                        request,
                        startedAt,
                        stopwatch,
                        activeAtStart,
                        processStarted: true,
                        exitCode: -1,
                        output: outputDrainFailure,
                        timedOut: false,
                        canceled: false,
                        GitCommandOutcome.Failure,
                        processTermination: outputTermination);
                }

                var output = (stdout.Result + "\n" + stderr.Result).Trim();
                var exitCode = process.ExitCode;
                var outcome = exitCode == 0 ? GitCommandOutcome.Success : GitCommandOutcome.Failure;
                return Complete(
                    request,
                    startedAt,
                    stopwatch,
                    activeAtStart,
                    processStarted: true,
                    exitCode,
                    output,
                    timedOut: false,
                    canceled: false,
                    outcome,
                    stdout.Result,
                    stderr.Result,
                    new ProcessTerminationResult(
                        TerminationRequested: false,
                        RootProcessExitConfirmed: true,
                        ProcessTreeExitConfirmed: processTreeConfirmed,
                        ConfirmationFailureReason: treeFailureReason)
                    {
                        ConfirmationAttempted = process.SupportsProcessTreeConfirmation
                    });
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
            var termination = process == null
                ? ProcessTerminationResult.NotAttempted
                : process.TerminateAndConfirm(TimeSpan.FromSeconds(5));
            var result = Complete(
                request,
                startedAt,
                stopwatch,
                activeAtStart,
                processStarted,
                exitCode: -1,
                output: string.Empty,
                timedOut: false,
                canceled: true,
                GitCommandOutcome.Canceled,
                processTermination: termination);
            throw new GitCommandExecutionCanceledException(result, request.CancellationToken);
        }
        catch (Exception ex)
        {
            var termination = process == null
                ? ProcessTerminationResult.NotAttempted
                : process.TerminateAndConfirm(TimeSpan.FromSeconds(5));
            return Complete(
                request,
                startedAt,
                stopwatch,
                activeAtStart,
                processStarted,
                exitCode: -1,
                output: $"{ex.Message}\nCommand: {request.CommandLabel}\nRepository: {request.WorkingDirectory}",
                timedOut: false,
                canceled: false,
                processStarted ? GitCommandOutcome.Failure : GitCommandOutcome.StartFailure,
                processTermination: termination);
        }
        finally
        {
            process?.Dispose();
            if (activeCountIncremented)
            {
                Interlocked.Decrement(ref activeCommandCount);
            }
        }
    }

    private static ProcessStartInfo CreateProcessStartInfo(GitCommandRequest request)
    {
        var processStartInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = request.StandardInput != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (request.RawArguments != null)
        {
            processStartInfo.Arguments = request.RawArguments;
        }
        else
        {
            foreach (var argument in request.Arguments ?? Array.Empty<string>())
            {
                processStartInfo.ArgumentList.Add(argument);
            }
        }

        processStartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        processStartInfo.Environment["GCM_INTERACTIVE"] = "never";
        return processStartInfo;
    }

    private GitCommandExecutionResult Complete(
        GitCommandRequest request,
        DateTimeOffset startedAt,
        Stopwatch stopwatch,
        int activeCommandCount,
        bool processStarted,
        int exitCode,
        string output,
        bool timedOut,
        bool canceled,
        GitCommandOutcome outcome,
        string standardOutput = "",
        string standardError = "",
        ProcessTerminationResult? processTermination = null)
    {
        stopwatch.Stop();
        var result = new GitCommandExecutionResult
        {
            ExitCode = exitCode,
            Output = output,
            StandardOutput = standardOutput,
            StandardError = standardError,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.Now,
            Elapsed = stopwatch.Elapsed,
            TimedOut = timedOut,
            Canceled = canceled,
            ProcessStarted = processStarted,
            ActiveCommandCount = activeCommandCount,
            Outcome = outcome,
            ProcessTermination = processTermination ?? ProcessTerminationResult.NotAttempted
        };

        NotifyCompleted(new GitCommandAttemptCompleted(
            request.WorkingDirectory,
            request.Category,
            request.LogicalOperationId,
            request.CommandAttemptId,
            request.AttemptNumber,
            result.ProcessStarted,
            result.StartedAt,
            result.CompletedAt,
            result.Elapsed,
            result.ExitCode,
            result.TimedOut,
            result.Canceled,
            result.ProcessTermination,
            result.Outcome,
            result.ActiveCommandCount,
            request.CommandLabel));

        return result;
    }

    private void NotifyStarted(GitCommandAttemptStarted attempt)
    {
        try
        {
            observer?.OnAttemptStarted(attempt);
        }
        catch
        {
            // Observability must not change Git behavior.
        }
    }

    private void NotifyCompleted(GitCommandAttemptCompleted attempt)
    {
        try
        {
            observer?.OnAttemptCompleted(attempt);
        }
        catch
        {
            // Observability must not change Git behavior.
        }
    }

    private static bool WaitForExit(IGitProcessSession process, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        var waitedMilliseconds = 0;
        const int pollMilliseconds = 200;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.WaitForExit(pollMilliseconds))
            {
                return true;
            }

            waitedMilliseconds += pollMilliseconds;
            if (waitedMilliseconds >= timeoutMilliseconds)
            {
                return false;
            }
        }
    }

    private static string BuildTimeoutDetails(
        Task<string> stdout,
        Task<string> stderr,
        int timeoutMilliseconds,
        string commandLabel,
        string workingDirectory,
        ProcessTerminationResult termination)
    {
        var timeoutDetails = new StringBuilder();
        timeoutDetails.AppendLine($"Timeout ({timeoutMilliseconds / 1000}s)");
        timeoutDetails.AppendLine($"Command: {commandLabel}");
        timeoutDetails.AppendLine($"Repository: {workingDirectory}");

        timeoutDetails.AppendLine($"Termination requested: {termination.TerminationRequested}.");
        timeoutDetails.AppendLine($"Root process exit confirmed: {termination.RootProcessExitConfirmed}.");
        timeoutDetails.AppendLine($"Full process tree exit confirmed: {termination.ProcessTreeExitConfirmed}.");
        if (!string.IsNullOrWhiteSpace(termination.ConfirmationFailureReason))
        {
            timeoutDetails.AppendLine($"Termination confirmation: {termination.ConfirmationFailureReason}");
        }

        try
        {
            Task.WaitAll([stdout, stderr], 2000);
        }
        catch
        {
        }

        var partialStdout = stdout.Status == TaskStatus.RanToCompletion ? stdout.Result : string.Empty;
        var partialStderr = stderr.Status == TaskStatus.RanToCompletion ? stderr.Result : string.Empty;
        var partialOutput = (partialStdout + "\n" + partialStderr).Trim();
        if (!string.IsNullOrWhiteSpace(partialOutput))
        {
            timeoutDetails.AppendLine();
            timeoutDetails.AppendLine("Partial output:");
            timeoutDetails.AppendLine(partialOutput);
        }

        return timeoutDetails.ToString().Trim();
    }

}
