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
