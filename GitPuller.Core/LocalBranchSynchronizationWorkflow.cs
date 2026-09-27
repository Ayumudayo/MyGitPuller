namespace GitPuller;

/// <summary>
/// Plans and applies local branch updates from one remote and one local ref snapshot.
/// </summary>
internal sealed class LocalBranchSynchronizationWorkflow
{
    private readonly GitCommandGateway commandGateway;

    public LocalBranchSynchronizationWorkflow(GitCommandGateway commandGateway)
    {
        this.commandGateway = commandGateway ?? throw new ArgumentNullException(nameof(commandGateway));
    }

    public void Synchronize(
        string repositoryPath,
        Dictionary<string, string> remoteRefs,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken,
        RepositoryWorkflowPhaseMetrics? phaseMetrics = null)
    {
        LocalRefsSnapshot localRefs;
        if (phaseMetrics is null)
        {
            localRefs = ReadLocalRefsSnapshot(repositoryPath, options, result, cancellationToken);
        }
        else
        {
            localRefs = phaseMetrics.Measure(
                RepositoryWorkflowPhase.LocalRefSnapshot,
                () => ReadLocalRefsSnapshot(repositoryPath, options, result, cancellationToken));
        }

        if (!localRefs.Succeeded)
        {
            result.Logs.Add(new LogItem
            {
                Text = $"Could not snapshot local branches; local branch sync will be skipped.\n{localRefs.Output}",
                IsWarning = true
            });
            return;
        }

        if (phaseMetrics is null)
        {
            SynchronizeBranches(repositoryPath, remoteRefs, options, result, cancellationToken, localRefs);
        }
        else
        {
            phaseMetrics.Measure(
                RepositoryWorkflowPhase.BranchSynchronization,
                () => SynchronizeBranches(repositoryPath, remoteRefs, options, result, cancellationToken, localRefs));
        }
    }

    private LocalRefsSnapshot ReadLocalRefsSnapshot(
        string repositoryPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        var (snapshotExitCode, snapshotOutput) = commandGateway.RunGit(
            repositoryPath,
            [
                "for-each-ref",
                "--format=%(refname)%00%(objectname)%00%(upstream:short)%00%(HEAD)",
                "refs/heads"
            ],
            GitCommandCategory.RefSnapshot,
            options,
            result,
            cancellationToken);
        return snapshotExitCode == 0 && LocalRefsSnapshot.TryParse(snapshotOutput, out var parsedSnapshot)
            ? parsedSnapshot
            : LocalRefsSnapshot.Failed(snapshotOutput);
    }

    private void SynchronizeBranches(
        string repositoryPath,
        Dictionary<string, string> remoteRefs,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken,
        LocalRefsSnapshot localRefs)
    {
        var remoteLocalBranchNames = new HashSet<string>(StringComparer.Ordinal);
        var refCommands = new List<string>();
        var newlyCreatedBranches = new List<RemoteBranchRef>();

        foreach (var remoteBranch in GetRemoteBranches(remoteRefs))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var localRef = $"refs/heads/{remoteBranch.LocalBranchName}";

            if (!IsSafeRefName(remoteBranch.LocalBranchName))
            {
                result.Logs.Add(new LogItem
                {
                    Text = $"Skipped remote branch with unsafe local branch name: {remoteBranch.RemoteShortName}",
                    IsWarning = true
                });
                continue;
            }

            remoteLocalBranchNames.Add(remoteBranch.LocalBranchName);

            if (string.Equals(localRefs.CurrentBranchName, remoteBranch.LocalBranchName, StringComparison.Ordinal))
            {
                if (!localRefs.Branches.TryGetValue(localRef, out var currentBranch)
                    || !BranchTracksRemote(currentBranch, remoteBranch))
                {
                    EnsureBranchTracksRemote(repositoryPath, remoteBranch, options, result, cancellationToken);
                }

                continue;
            }

            if (!localRefs.Branches.TryGetValue(localRef, out var localBranch))
            {
                refCommands.Add($"create {localRef} {remoteBranch.Sha}");
                newlyCreatedBranches.Add(remoteBranch);
                continue;
            }

            if (string.Equals(localBranch.Sha, remoteBranch.Sha, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (options.ForceSync)
            {
                refCommands.Add($"update {localRef} {remoteBranch.Sha}");
                continue;
            }

            var (ancestorExitCode, _) = commandGateway.RunGit(
                repositoryPath,
                $"merge-base --is-ancestor {localBranch.Sha} {remoteBranch.Sha}",
                GitCommandCategory.BranchUpdate,
                options,
                result,
                cancellationToken);
            if (ancestorExitCode == 0)
            {
                FastForwardLocalBranch(
                    repositoryPath,
                    localRef,
                    localBranch.Sha,
                    remoteBranch.Sha,
                    options,
                    result,
                    cancellationToken);
            }
            else
            {
                result.Logs.Add(new LogItem
                {
                    Text = $"Local branch '{remoteBranch.LocalBranchName}' diverged from '{remoteBranch.RemoteShortName}'. Kept local branch; remote-tracking ref is still backed up.",
                    IsWarning = true
                });
            }
        }

        if (options.ForceSync)
        {
            AddLocalBranchDeleteCommands(localRefs, remoteLocalBranchNames, refCommands, result);
        }

        ApplyRefUpdates(repositoryPath, options, refCommands, result, cancellationToken);

        foreach (var remoteBranch in newlyCreatedBranches)
        {
            EnsureBranchTracksRemote(repositoryPath, remoteBranch, options, result, cancellationToken);
        }
    }

    private static bool BranchTracksRemote(LocalBranchState localBranch, RemoteBranchRef remoteBranch) =>
        string.Equals(localBranch.UpstreamShortName, remoteBranch.RemoteShortName, StringComparison.Ordinal)
        || string.Equals(localBranch.UpstreamShortName, $"remotes/{remoteBranch.RemoteShortName}", StringComparison.Ordinal);

    private static List<RemoteBranchRef> GetRemoteBranches(Dictionary<string, string> remoteRefs)
    {
        var branches = new List<RemoteBranchRef>();
        const string prefix = "refs/remotes/";

        foreach (var entry in remoteRefs.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            var refName = entry.Key;
            if (!refName.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = refName[prefix.Length..];
            var slashIndex = rest.IndexOf('/');
            if (slashIndex <= 0 || slashIndex == rest.Length - 1)
            {
                continue;
            }

            var remoteName = rest[..slashIndex];
            var branchName = rest[(slashIndex + 1)..];
            if (branchName.Equals("HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            var localBranchName = remoteName.Equals("origin", StringComparison.OrdinalIgnoreCase)
                ? branchName
                : $"{remoteName}/{branchName}";

            branches.Add(new RemoteBranchRef
            {
                RemoteName = remoteName,
                BranchName = branchName,
                LocalBranchName = localBranchName,
                RemoteShortName = $"{remoteName}/{branchName}",
                RemoteRefName = refName,
                Sha = entry.Value
            });
        }

        return branches;
    }

    private void EnsureBranchTracksRemote(
        string repositoryPath,
        RemoteBranchRef remoteBranch,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        var upstreamRef = string.Equals(remoteBranch.LocalBranchName, remoteBranch.RemoteShortName, StringComparison.Ordinal)
            ? remoteBranch.RemoteRefName
            : remoteBranch.RemoteShortName;
        var (exitCode, output) = commandGateway.RunGit(
            repositoryPath,
            new[] { "branch", "--set-upstream-to", upstreamRef, remoteBranch.LocalBranchName },
            GitCommandCategory.BranchUpdate,
            options,
            result,
            cancellationToken);
        if (exitCode != 0)
        {
            result.Logs.Add(new LogItem
            {
                Text = $"Could not set upstream for current branch '{remoteBranch.LocalBranchName}' to '{remoteBranch.RemoteShortName}':\n{output}",
                IsWarning = true
            });
        }
    }

    private void FastForwardLocalBranch(
        string repositoryPath,
        string localRef,
        string oldSha,
        string newSha,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        var (exitCode, output) = commandGateway.RunGit(
            repositoryPath,
            $"update-ref {localRef} {newSha} {oldSha}",
            GitCommandCategory.BranchUpdate,
            options,
            result,
            cancellationToken);
        if (exitCode != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem
            {
                Text = $"Could not fast-forward {localRef} to {newSha}:\n{output}",
                IsError = true
            });
        }
    }

    private void ApplyRefUpdates(
        string repositoryPath,
        GitPullerOptions options,
        List<string> commands,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        if (commands.Count == 0)
        {
            return;
        }

        var input = string.Join("\n", commands) + "\n";
        var (exitCode, output) = commandGateway.RunGitWithInput(
            repositoryPath,
            new[] { "update-ref", "--stdin" },
            input,
            GitCommandCategory.BranchUpdate,
            options,
            result,
            cancellationToken);
        if (exitCode != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Batch update-ref failed:\n{output}", IsError = true });
        }
    }

    private static void AddLocalBranchDeleteCommands(
        LocalRefsSnapshot localRefs,
        HashSet<string> remoteLocalBranchNames,
        List<string> commands,
        RepoResult result)
    {
        foreach (var localBranch in localRefs.Branches.Values.OrderBy(branch => branch.FullRefName, StringComparer.Ordinal))
        {
            if (remoteLocalBranchNames.Contains(localBranch.BranchName)
                || localBranch.IsCurrent
                || !IsSafeRefName(localBranch.BranchName))
            {
                continue;
            }

            commands.Add($"delete {localBranch.FullRefName}");
            result.Logs.Add(new LogItem
            {
                Text = $"Queued deletion for local-only branch '{localBranch.BranchName}' because no matching remote branch exists."
            });
        }
    }

    private static bool IsSafeRefName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            return false;
        }

        if (branchName.StartsWith("/", StringComparison.Ordinal)
            || branchName.EndsWith("/", StringComparison.Ordinal)
            || branchName.Contains("..", StringComparison.Ordinal)
            || branchName.Contains("@{", StringComparison.Ordinal)
            || branchName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !branchName.Any(ch => char.IsWhiteSpace(ch) || ch == '\\' || ch == '~' || ch == '^' || ch == ':' || ch == '?' || ch == '*' || ch == '[');
    }
}
