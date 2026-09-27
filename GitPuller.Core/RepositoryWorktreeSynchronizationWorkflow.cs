namespace GitPuller;

/// <summary>
/// Applies the selected pull or force-sync policy to one repository's checked-out worktree.
/// </summary>
internal sealed class RepositoryWorktreeSynchronizationWorkflow
{
    private readonly GitCommandGateway gitCommandGateway;
    private readonly GitFetchRetryWorkflow gitFetchRetryWorkflow;

    public RepositoryWorktreeSynchronizationWorkflow(
        GitCommandGateway gitCommandGateway,
        GitFetchRetryWorkflow gitFetchRetryWorkflow)
    {
        this.gitCommandGateway = gitCommandGateway ?? throw new ArgumentNullException(nameof(gitCommandGateway));
        this.gitFetchRetryWorkflow = gitFetchRetryWorkflow ?? throw new ArgumentNullException(nameof(gitFetchRetryWorkflow));
    }

    public void Synchronize(string repoPath, GitPullerOptions options, RepoResult result, CancellationToken cancellationToken)
    {
        if (options.ForceSync)
        {
            ForceSynchronize(repoPath, options, result, cancellationToken);
            return;
        }

        PullFastForwardOnly(repoPath, options, result, cancellationToken);
    }

    private void ForceSynchronize(string repoPath, GitPullerOptions options, RepoResult result, CancellationToken cancellationToken)
    {
        var (rcHead, outHead) = gitCommandGateway.RunGit(
            repoPath,
            "symbolic-ref -q --short refs/remotes/origin/HEAD",
            GitCommandCategory.Worktree,
            options,
            result,
            cancellationToken);
        if (rcHead != 0 || string.IsNullOrWhiteSpace(outHead))
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = "Could not determine origin/HEAD; force sync failed.", IsError = true });
            return;
        }

        var remoteRef = outHead.Trim();
        var branchName = remoteRef.StartsWith("origin/", StringComparison.OrdinalIgnoreCase)
            ? remoteRef["origin/".Length..]
            : remoteRef;

        CleanBeforeForceCheckoutIfConfigured(repoPath, options, result, cancellationToken);

        var (rcCheckout, outCheckout) = gitCommandGateway.RunGit(
            repoPath,
            new[] { "checkout", "-f", "-B", branchName, remoteRef },
            GitCommandCategory.Worktree,
            options,
            result,
            cancellationToken);
        if (rcCheckout != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Force sync checkout failed:\n{outCheckout}", IsError = true });
            return;
        }

        var (rcReset, outReset) = gitCommandGateway.RunGit(
            repoPath,
            new[] { "reset", "--hard", remoteRef },
            GitCommandCategory.Worktree,
            options,
            result,
            cancellationToken);
        if (rcReset != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Force sync reset failed:\n{outReset}", IsError = true });
            return;
        }

        CleanAfterForceResetIfConfigured(repoPath, options, result, cancellationToken);
    }

    private void CleanBeforeForceCheckoutIfConfigured(
        string repoPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        if (!options.CleanUntracked)
        {
            return;
        }

        var (rcClean, output) = gitCommandGateway.RunGit(
            repoPath,
            new[] { "clean", "-fdx" },
            GitCommandCategory.Worktree,
            options,
            result,
            cancellationToken);
        if (rcClean != 0)
        {
            result.Logs.Add(new LogItem
            {
                Text = $"git clean failed before force sync checkout:\n{output}",
                IsWarning = true
            });
        }
    }

    private void CleanAfterForceResetIfConfigured(
        string repoPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        if (!options.CleanUntracked)
        {
            return;
        }

        var (rcClean, output) = gitCommandGateway.RunGit(
            repoPath,
            new[] { "clean", "-fdx" },
            GitCommandCategory.Worktree,
            options,
            result,
            cancellationToken);
        if (rcClean != 0)
        {
            result.Logs.Add(new LogItem { Text = $"git clean failed:\n{output}", IsWarning = true });
        }
    }

    private void PullFastForwardOnly(string repoPath, GitPullerOptions options, RepoResult result, CancellationToken cancellationToken)
    {
        var (rcPull, output) = gitFetchRetryWorkflow.RunGitWithSshToHttpsFallback(
            repoPath,
            "pull --ff-only --recurse-submodules=no",
            GitCommandCategory.Worktree,
            options,
            result,
            cancellationToken);
        if (rcPull != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Pull (ff-only) failed:\n{output}", IsError = true });
        }
    }
}
