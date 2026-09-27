namespace GitPuller;

internal sealed record ProcessTerminationResult(
    bool TerminationRequested,
    bool RootProcessExitConfirmed,
    bool ProcessTreeExitConfirmed,
    string? ConfirmationFailureReason)
{
    public bool ConfirmationAttempted { get; init; }

    public static ProcessTerminationResult NotAttempted { get; } = new(
        TerminationRequested: false,
        RootProcessExitConfirmed: false,
        ProcessTreeExitConfirmed: false,
        ConfirmationFailureReason: null);
}

internal sealed class GitProcessTreeUnconfirmedException : Exception
{
    public GitProcessTreeUnconfirmedException(
        GitCommandRequest request,
        GitCommandExecutionResult executionResult,
        RepoResult? repositoryResult)
        : base("Git process-tree exit could not be confirmed.")
    {
        Request = request;
        ExecutionResult = executionResult;
        RepositoryResult = repositoryResult;
    }

    public GitCommandRequest Request { get; }
    public GitCommandExecutionResult ExecutionResult { get; }
    public RepoResult? RepositoryResult { get; }
}
