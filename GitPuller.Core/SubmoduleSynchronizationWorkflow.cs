namespace GitPuller;

/// <summary>
/// Coordinates configured submodule updates, status reporting, and per-submodule fetches.
/// </summary>
internal sealed class SubmoduleSynchronizationWorkflow
{
    private readonly GitCommandGateway commandGateway;
    private readonly GitFetchRetryWorkflow fetchRetryWorkflow;
    private readonly GitLockRecoveryService lockRecoveryService;
    private readonly Func<string, GitPullerOptions, RepoResult, IDisposable?> acquireRepositoryMutex;

    public SubmoduleSynchronizationWorkflow(
        GitCommandGateway commandGateway,
        GitFetchRetryWorkflow fetchRetryWorkflow,
        GitLockRecoveryService lockRecoveryService,
        Func<string, GitPullerOptions, RepoResult, IDisposable?> acquireRepositoryMutex)
    {
        this.commandGateway = commandGateway ?? throw new ArgumentNullException(nameof(commandGateway));
        this.fetchRetryWorkflow = fetchRetryWorkflow ?? throw new ArgumentNullException(nameof(fetchRetryWorkflow));
        this.lockRecoveryService = lockRecoveryService ?? throw new ArgumentNullException(nameof(lockRecoveryService));
        this.acquireRepositoryMutex = acquireRepositoryMutex ?? throw new ArgumentNullException(nameof(acquireRepositoryMutex));
    }

    public void ProcessIfConfigured(
        string repositoryPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(repositoryPath, ".gitmodules")))
        {
            return;
        }

        var postUpdateStatus = TryUpdateSubmodules(repositoryPath, options, result, cancellationToken);
        ReportUninitializedSubmodules(repositoryPath, options, result, cancellationToken, postUpdateStatus);
    }

    private void ReportUninitializedSubmodules(
        string repositoryPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken,
        string? knownStatusOutput = null)
    {
        var (exitCode, output) = knownStatusOutput is null
            ? commandGateway.RunGit(
                repositoryPath,
                "submodule status --recursive",
                GitCommandCategory.SubmoduleStatus,
                options,
                result,
                cancellationToken)
            : (0, knownStatusOutput);
        if (exitCode != 0)
        {
            return;
        }

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (SubmoduleStatusEntry.TryParse(line, out var entry) && entry.IsUninitialized)
            {
                result.Logs.Add(new LogItem { Text = $"Uninitialized submodule: {entry.Path}", IsWarning = true });
            }
        }
    }

    private string? TryUpdateSubmodules(
        string repositoryPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(repositoryPath, ".gitmodules")))
        {
            return null;
        }

        var (syncExitCode, syncOutput) = commandGateway.RunGit(
            repositoryPath,
            "submodule sync --recursive",
            GitCommandCategory.SubmoduleSync,
            options,
            result,
            cancellationToken);
        if (syncExitCode != 0)
        {
            result.Logs.Add(new LogItem { Text = $"Submodule sync failed:\n{syncOutput}", IsWarning = true });
        }

        var updateArguments = options.InitMissingSubmodules
            ? "submodule update --init --recursive"
            : "submodule update --recursive";

        if (options.ForceSync)
        {
            updateArguments += " --force";
        }

        var (updateExitCode, updateOutput) = fetchRetryWorkflow.RunGitWithSshToHttpsFallback(
            repositoryPath,
            updateArguments,
            GitCommandCategory.SubmoduleUpdate,
            options,
            result,
            cancellationToken);
        if (updateExitCode != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Submodule update failed:\n{updateOutput}", IsError = true });
            return null;
        }

        return TryFetchSubmoduleRemotes(repositoryPath, options, result, cancellationToken);
    }

    private string? TryFetchSubmoduleRemotes(
        string repositoryPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        var (statusExitCode, statusOutput) = commandGateway.RunGit(
            repositoryPath,
            "submodule status --recursive",
            GitCommandCategory.SubmoduleStatus,
            options,
            result,
            cancellationToken);
        if (statusExitCode != 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(statusOutput))
        {
            return statusOutput;
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(statusOutput);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SubmoduleStatusEntry.TryParse(line, out var entry) || entry.IsUninitialized)
            {
                continue;
            }

            var relativePath = entry.Path;
            if (!seenPaths.Add(relativePath))
            {
                continue;
            }

            var submodulePath = Path.Combine(repositoryPath, relativePath);
            if (!Directory.Exists(submodulePath))
            {
                continue;
            }

            using var submoduleLease = acquireRepositoryMutex(submodulePath, options, result);
            if (submoduleLease is null)
            {
                continue;
            }

            lockRecoveryService.Cleanup(submodulePath, options, result);

            var (fetchExitCode, fetchOutput) = fetchRetryWorkflow.RunFetchWithRetryPolicy(
                submodulePath,
                "fetch --all --prune --prune-tags --tags --force --recurse-submodules=no",
                GitCommandCategory.SubmoduleFetch,
                options,
                result,
                cancellationToken);
            if (fetchExitCode != 0)
            {
                result.Logs.Add(new LogItem { Text = $"Submodule fetch failed ({relativePath}):\n{fetchOutput}", IsWarning = true });
            }

            if (options.ForceSync && options.CleanUntracked)
            {
                var (cleanExitCode, cleanOutput) = commandGateway.RunGit(
                    submodulePath,
                    new[] { "clean", "-fdx" },
                    GitCommandCategory.Worktree,
                    options,
                    result,
                    cancellationToken);
                if (cleanExitCode != 0)
                {
                    result.Logs.Add(new LogItem
                    {
                        Text = $"Submodule clean failed ({relativePath}):\n{cleanOutput}",
                        IsWarning = true
                    });
                }
            }
        }

        var (lateStatusExitCode, lateStatusOutput) = commandGateway.RunGit(
            repositoryPath,
            "submodule status --recursive",
            GitCommandCategory.SubmoduleStatus,
            options,
            result,
            cancellationToken);
        return lateStatusExitCode == 0 ? lateStatusOutput : statusOutput;
    }
}
