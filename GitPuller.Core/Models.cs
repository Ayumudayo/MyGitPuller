using System.Threading;

namespace GitPuller;

public sealed class RepoResult
{
    public string Path { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int NewCommitsCount { get; set; }
    public bool Failed { get; set; }
    public int WorkerSlot { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
    public TimeSpan Elapsed { get; set; }
    public List<RepoOperation> Operations { get; } = new();
    public List<LogItem> Logs { get; } = new();
    public GitLockRecoveryMetrics LockRecoveryMetrics { get; } = new();
    internal RepositoryWorkflowPhaseMetrics WorkflowPhaseMetrics { get; } = new();
    public FailureDiagnostic? Diagnostic { get; set; }
}

public sealed class RepoOperation
{
    public string Command { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
    public TimeSpan Elapsed { get; set; }
    public RepoOperationOutcome Outcome { get; set; }
    public int ExitCode { get; set; }
    public bool TimedOut { get; set; }
    public bool TerminationRequested { get; set; }
    public bool ProcessTreeConfirmationAttempted { get; set; }
    public bool RootProcessExitConfirmed { get; set; }
    public bool ProcessTreeExitConfirmed { get; set; }
    public string? ProcessTreeConfirmationFailureReason { get; set; }
}

/// <summary>
/// Describes how a recorded Git command attempt ended independently of its process exit code.
/// </summary>
public enum RepoOperationOutcome
{
    /// <summary>The operation was created without an explicit outcome, such as by older callers.</summary>
    Unknown,

    /// <summary>The command completed successfully.</summary>
    Success,

    /// <summary>The command started and completed with a nonzero exit code or another execution failure.</summary>
    Failure,

    /// <summary>The command exceeded its configured timeout.</summary>
    Timeout,

    /// <summary>The command was canceled.</summary>
    Canceled,

    /// <summary>The command process could not be started.</summary>
    StartFailure
}

internal sealed class RemoteBranchRef
{
    public string RemoteName { get; set; } = string.Empty;
    public string BranchName { get; set; } = string.Empty;
    public string LocalBranchName { get; set; } = string.Empty;
    public string RemoteShortName { get; set; } = string.Empty;
    public string RemoteRefName { get; set; } = string.Empty;
    public string Sha { get; set; } = string.Empty;
}

internal sealed class RepoMutexLease : IDisposable
{
    private readonly Mutex mutex;
    private bool disposed;

    public RepoMutexLease(Mutex mutex)
    {
        this.mutex = mutex;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        try
        {
            mutex.ReleaseMutex();
        }
        finally
        {
            mutex.Dispose();
        }
    }
}

public sealed class LogItem
{
    public string Text { get; set; } = string.Empty;
    public bool IsError { get; set; }
    public bool IsWarning { get; set; }
    public bool IsCommit { get; set; }
}
