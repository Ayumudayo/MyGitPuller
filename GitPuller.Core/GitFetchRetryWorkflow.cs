using System.Text;
using System.Text.RegularExpressions;

namespace GitPuller;

/// <summary>
/// Applies the application-level fetch retry and SSH-to-HTTPS fallback policies.
/// Individual command attempts and their report records are owned by <see cref="GitCommandGateway"/>.
/// </summary>
internal sealed class GitFetchRetryWorkflow
{
    internal const int MaxFetchAppInvocations = 3;

    private readonly GitCommandGateway commandGateway;
    private readonly GitLockRecoveryService lockRecoveryService;
    private readonly Action<int, CancellationToken> backoff;

    public GitFetchRetryWorkflow(
        GitCommandGateway commandGateway,
        GitLockRecoveryService lockRecoveryService,
        Action<int, CancellationToken> backoff)
    {
        this.commandGateway = commandGateway ?? throw new ArgumentNullException(nameof(commandGateway));
        this.lockRecoveryService = lockRecoveryService ?? throw new ArgumentNullException(nameof(lockRecoveryService));
        this.backoff = backoff ?? throw new ArgumentNullException(nameof(backoff));
    }

    public (int rc, string output) RunFetchWithRetryPolicy(
        string workingDirectory,
        string arguments,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken)
    {
        var logicalOperation = commandGateway.CreateLogicalOperation();
        var selectedArguments = arguments;
        var usingHttpsRewrite = false;
        (int rc, string output) lastResult = (-1, string.Empty);

        for (var attemptIndex = 0; attemptIndex < MaxFetchAppInvocations; attemptIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var executionResult = commandGateway.ExecuteRawAttempt(
                workingDirectory,
                selectedArguments,
                category,
                options.GitTimeoutMilliseconds,
                repositoryResult,
                cancellationToken,
                logicalOperation);
            lastResult = (executionResult.ExitCode, executionResult.Output);
            if (executionResult.ExitCode == 0)
            {
                return lastResult;
            }

            var assessment = GitRetryPolicy.Assess(executionResult.Output, executionResult.TimedOut);
            if (executionResult.TimedOut)
            {
                var cleanupContext = executionResult.ProcessTermination.ProcessTreeExitConfirmed
                    ? GitLockCleanupContext.TimedOutGitProcessTreeExited
                    : GitLockCleanupContext.Proactive;
                lockRecoveryService.Cleanup(workingDirectory, options, repositoryResult, cleanupContext);
            }

            if (assessment.SshRewriteEligible && !usingHttpsRewrite)
            {
                var rewritePrefix = TryBuildSshToHttpsRewritePrefix(workingDirectory, executionResult.Output);
                if (!string.IsNullOrWhiteSpace(rewritePrefix))
                {
                    selectedArguments = $"{rewritePrefix} {arguments}";
                    usingHttpsRewrite = true;
                    continue;
                }
            }

            if (assessment.Cause == GitRetryCause.PermanentActionRequired)
            {
                return lastResult;
            }

            if (assessment.Cause == GitRetryCause.Lock)
            {
                lockRecoveryService.Cleanup(
                    workingDirectory,
                    options,
                    repositoryResult,
                    GitCommandGateway.IsObservedGitLockFailure(executionResult, executionResult.Output)
                        ? GitLockCleanupContext.ObservedGitLockFailure
                        : GitLockCleanupContext.Proactive);
            }

            if (attemptIndex == MaxFetchAppInvocations - 1)
            {
                return lastResult;
            }

            backoff(GitCommandGateway.RetryDelayBaseMilliseconds * (attemptIndex + 1), cancellationToken);
        }

        return lastResult;
    }

    public (int rc, string output) RunGitWithSshToHttpsFallback(
        string workingDirectory,
        string arguments,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken)
    {
        var logicalOperation = commandGateway.CreateLogicalOperation();
        var (exitCode, output) = commandGateway.RunGit(
            workingDirectory,
            arguments,
            category,
            options,
            repositoryResult,
            cancellationToken,
            logicalOperation);
        if (exitCode == 0 || !LooksLikeSshAuthOrHostKeyFailure(output))
        {
            return (exitCode, output);
        }

        var hosts = ExtractHostsFromText(output);
        if (hosts.Count == 0)
        {
            var (remoteExitCode, remoteOutput) = commandGateway.RunGit(
                workingDirectory,
                "remote -v",
                GitCommandCategory.MaintenanceFallback,
                options,
                repositoryResult,
                cancellationToken,
                logicalOperation);
            if (remoteExitCode == 0 && !string.IsNullOrWhiteSpace(remoteOutput))
            {
                hosts = ExtractHostsFromText(remoteOutput);
            }
        }

        if (hosts.Count == 0)
        {
            hosts = ExtractHostsFromGitmodules(workingDirectory);
        }

        var rewritePrefix = BuildSshToHttpsRewritePrefix(hosts);
        if (string.IsNullOrWhiteSpace(rewritePrefix))
        {
            return (exitCode, output);
        }

        var (retryExitCode, retryOutput) = commandGateway.RunGit(
            workingDirectory,
            $"{rewritePrefix} {arguments}",
            category,
            options,
            repositoryResult,
            cancellationToken,
            logicalOperation);
        if (retryExitCode == 0)
        {
            return (retryExitCode, retryOutput);
        }

        var combined = new StringBuilder();
        combined.AppendLine(output);
        combined.AppendLine();
        combined.AppendLine("--- retry with ssh->https rewrite ---");
        combined.AppendLine(retryOutput);
        return (retryExitCode, combined.ToString().Trim());
    }

    private static string TryBuildSshToHttpsRewritePrefix(string workingDirectory, string output)
    {
        var hosts = ExtractHostsFromText(output);
        if (hosts.Count == 0)
        {
            var configuredOrigin = GitRepositoryScanner.TryReadOriginRemoteUrlFromGitConfig(workingDirectory);
            if (!string.IsNullOrWhiteSpace(configuredOrigin))
            {
                hosts.UnionWith(ExtractHostsFromText(configuredOrigin));
            }
        }

        if (hosts.Count == 0)
        {
            hosts.UnionWith(ExtractHostsFromGitmodules(workingDirectory));
        }

        return BuildSshToHttpsRewritePrefix(hosts);
    }

    private static bool LooksLikeSshAuthOrHostKeyFailure(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        return output.IndexOf("Host key verification failed", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("Permission denied (publickey", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("Could not read from remote repository", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("fatal: Could not read from remote repository", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static HashSet<string> ExtractHostsFromText(string text)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
        {
            return hosts;
        }

        foreach (Match match in Regex.Matches(text, @"git@([A-Za-z0-9\.-]+):", RegexOptions.IgnoreCase))
        {
            var host = match.Groups[1].Value;
            if (!string.IsNullOrWhiteSpace(host))
            {
                hosts.Add(host);
            }
        }

        foreach (Match match in Regex.Matches(text, @"ssh://git@([A-Za-z0-9\.-]+)/", RegexOptions.IgnoreCase))
        {
            var host = match.Groups[1].Value;
            if (!string.IsNullOrWhiteSpace(host))
            {
                hosts.Add(host);
            }
        }

        foreach (Match match in Regex.Matches(text, @"https?://([A-Za-z0-9\.-]+)/", RegexOptions.IgnoreCase))
        {
            var host = match.Groups[1].Value;
            if (!string.IsNullOrWhiteSpace(host))
            {
                hosts.Add(host);
            }
        }

        return hosts;
    }

    private static HashSet<string> ExtractHostsFromGitmodules(string repositoryPath)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = Path.Combine(repositoryPath, ".gitmodules");
            if (!File.Exists(path))
            {
                return hosts;
            }

            var text = File.ReadAllText(path, Encoding.UTF8);
            return ExtractHostsFromText(text);
        }
        catch
        {
            return hosts;
        }
    }

    private static string BuildSshToHttpsRewritePrefix(IEnumerable<string> hosts)
    {
        var builder = new StringBuilder();
        foreach (var host in hosts)
        {
            if (string.IsNullOrWhiteSpace(host) || !Regex.IsMatch(host, @"^[A-Za-z0-9\.-]+$"))
            {
                continue;
            }

            builder.Append($"-c url.\"https://{host}/\".insteadOf=git@{host}: ");
            builder.Append($"-c url.\"https://{host}/\".insteadOf=ssh://git@{host}/ ");
        }

        return builder.ToString().Trim();
    }
}
