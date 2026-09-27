using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitPullerFetchRetryTests : IDisposable
{
    private const string TopFetchArguments = "fetch --all --prune --prune-tags --tags --force --recurse-submodules=no";
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "MyGitPuller.FetchRetry.Tests", Guid.NewGuid().ToString("N"));

    public GitPullerFetchRetryTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public async Task PermanentRepositoryNotFound_StopsAfterOneFetchWithoutPruneOrBackoff()
    {
        var fixture = CreateFixture();
        var backoffs = new List<int>();
        var executor = new ScriptedExecutor(request =>
            request.Category == GitCommandCategory.Fetch
                ? Result(request, 1, "remote: Repository not found.")
                : DefaultResult(request));
        var runner = CreateRunner(executor, backoffs);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repository.Path, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        Assert.Single(executor.Requests, request => request.Category == GitCommandCategory.Fetch);
        Assert.Empty(backoffs);
        Assert.DoesNotContain(executor.Requests, request => request.CommandLabel.Contains("remote prune", StringComparison.Ordinal));
        Assert.Contains(result.Logs, log => log.IsError && log.Text.Contains("Repository not found", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TransientFailureThenSuccess_UsesOneLogicalOperationAndOneBackoff()
    {
        var fixture = CreateFixture();
        var backoffs = new List<int>();
        var fetchAttempt = 0;
        var executor = new ScriptedExecutor(request =>
        {
            if (request.Category == GitCommandCategory.Fetch)
            {
                return ++fetchAttempt == 1
                    ? Result(request, 1, "Recv failure: Connection was reset")
                    : Result(request, 0, string.Empty);
            }

            return DefaultResult(request);
        });
        var runner = CreateRunner(executor, backoffs);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repository.Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var attempts = FetchRequests(executor, GitCommandCategory.Fetch);
        Assert.Equal(2, attempts.Count);
        AssertSingleLogicalOperationWithAttempts(attempts, 1, 2);
        Assert.Single(backoffs);
        Assert.DoesNotContain(executor.Requests, request => request.CommandLabel.Contains("remote prune", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownFailure_ExhaustsExactlyOneThreeInvocationBudgetWithoutTrailingBackoff()
    {
        var fixture = CreateFixture();
        var backoffs = new List<int>();
        var fetchAttempt = 0;
        var executor = new ScriptedExecutor(request =>
            request.Category == GitCommandCategory.Fetch
                ? Result(request, 1, $"unknown fetch failure {++fetchAttempt}")
                : DefaultResult(request));
        var runner = CreateRunner(executor, backoffs);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repository.Path, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        var attempts = FetchRequests(executor, GitCommandCategory.Fetch);
        Assert.Equal(GitPullerRunner.MaxFetchAppInvocations, attempts.Count);
        AssertSingleLogicalOperationWithAttempts(attempts, 1, 2, 3);
        Assert.Equal(2, backoffs.Count);
        var failure = Assert.Single(result.Logs, log => log.IsError && log.Text.StartsWith("Fetch failed after retries", StringComparison.Ordinal));
        Assert.Contains("unknown fetch failure 3", failure.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("unknown fetch failure 1", failure.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FetchLockFailures_UseFetchBudgetAndCleanupWithoutNestedRetryMultiplication()
    {
        var fixture = CreateFixture();
        var runRequest = fixture.Request with
        {
            Options = fixture.Request.Options with { StaleGitLockAge = TimeSpan.FromMinutes(10) }
        };
        var lockPath = Path.Combine(fixture.Repository.Path, ".git", "index.lock");
        File.WriteAllText(lockPath, string.Empty);
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow.AddSeconds(-2));
        var backoffs = new List<int>();
        var executor = new ScriptedExecutor(gitRequest =>
        {
            if (gitRequest.Category != GitCommandCategory.Fetch)
            {
                return DefaultResult(gitRequest);
            }

            return Result(gitRequest, 1, "fatal: Unable to create '.git/index.lock': File exists");
        });
        var ownerProbe = new TestOwnerProbe(() => executor.Requests.Count);
        var lockRecoveryService = new GitLockRecoveryService(
            ownerProbe,
            () => DateTimeOffset.UtcNow,
            supportsRecentObservedFailureCleanup: true);
        var runner = CreateRunner(executor, backoffs, lockRecoveryService);

        var result = await runner.RunRepositoryAsync(runRequest, fixture.Repository.Path, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        Assert.Equal(GitPullerRunner.MaxFetchAppInvocations, FetchRequests(executor, GitCommandCategory.Fetch).Count);
        Assert.Equal(2, backoffs.Count);
        Assert.Equal(1, result.LockRecoveryMetrics.AgeGatedSkips); // The proactive scan retained the fresh lock.
        Assert.Single(ownerProbe.Paths); // Owner proof began only after the first Git lock failure.
        Assert.Equal(1, Assert.Single(ownerProbe.RequestCounts));
        Assert.Equal(1, ownerProbe.RequestCounts[0]);
        Assert.Equal(1, result.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(1, result.LockRecoveryMetrics.DeleteSuccesses);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains("Retained recent Git lock file", StringComparison.Ordinal));
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public async Task SshRewriteAndPermanentHttpsFailure_ConsumeTwoAttemptsAndKeepHttpsEvidence()
    {
        var fixture = CreateFixture();
        var backoffs = new List<int>();
        var fetchAttempt = 0;
        var executor = new ScriptedExecutor(request =>
        {
            if (request.Category != GitCommandCategory.Fetch)
            {
                return DefaultResult(request);
            }

            return ++fetchAttempt == 1
                ? Result(request, 1, "git@example.test:owner/repo.git Permission denied (publickey).")
                : Result(request, 1, "remote: Repository not found.");
        });
        var runner = CreateRunner(executor, backoffs);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repository.Path, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        var attempts = FetchRequests(executor, GitCommandCategory.Fetch);
        Assert.Equal(2, attempts.Count);
        AssertSingleLogicalOperationWithAttempts(attempts, 1, 2);
        Assert.Equal(TopFetchArguments, attempts[0].RawArguments);
        Assert.StartsWith("-c url.\"https://example.test/\".insteadOf=git@example.test:", attempts[1].RawArguments, StringComparison.Ordinal);
        Assert.EndsWith(TopFetchArguments, attempts[1].RawArguments, StringComparison.Ordinal);
        Assert.Empty(backoffs);
        var failure = Assert.Single(result.Logs, log => log.IsError && log.Text.StartsWith("Fetch failed after retries", StringComparison.Ordinal));
        Assert.Contains("Repository not found", failure.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Permission denied", failure.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TransientHttpsRetry_PreservesRewrittenArgumentsThroughFinalSuccess()
    {
        var fixture = CreateFixture();
        var backoffs = new List<int>();
        var fetchAttempt = 0;
        var executor = new ScriptedExecutor(request =>
        {
            if (request.Category != GitCommandCategory.Fetch)
            {
                return DefaultResult(request);
            }

            return ++fetchAttempt switch
            {
                1 => Result(request, 1, "git@example.test:owner/repo.git Permission denied (publickey)."),
                2 => Result(request, 1, "HTTP 503 Service Unavailable"),
                _ => Result(request, 0, string.Empty)
            };
        });
        var runner = CreateRunner(executor, backoffs);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repository.Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var attempts = FetchRequests(executor, GitCommandCategory.Fetch);
        Assert.Equal(3, attempts.Count);
        AssertSingleLogicalOperationWithAttempts(attempts, 1, 2, 3);
        Assert.Equal(attempts[1].RawArguments, attempts[2].RawArguments);
        Assert.NotEqual(attempts[0].RawArguments, attempts[1].RawArguments);
        Assert.Single(backoffs);
    }

    [Fact]
    public async Task NestedFetch_UsesTheSameBoundedPolicyWithoutFailingTheWholeRepository()
    {
        var fixture = CreateFixture(submodulePath: "deps/lib");
        var backoffs = new List<int>();
        var executor = new ScriptedExecutor(request =>
        {
            if (request.Category == GitCommandCategory.SubmoduleStatus)
            {
                return Result(request, 0, " 1111111111111111111111111111111111111111 deps/lib (heads/main)");
            }

            if (request.Category == GitCommandCategory.SubmoduleFetch)
            {
                return Result(request, 1, "Recv failure: Connection was reset");
            }

            return DefaultResult(request);
        });
        var runner = CreateRunner(executor, backoffs);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repository.Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var attempts = FetchRequests(executor, GitCommandCategory.SubmoduleFetch);
        Assert.Equal(GitPullerRunner.MaxFetchAppInvocations, attempts.Count);
        AssertSingleLogicalOperationWithAttempts(attempts, 1, 2, 3);
        Assert.All(attempts, attempt => Assert.Contains("--recurse-submodules=no", attempt.RawArguments, StringComparison.Ordinal));
        Assert.Equal(2, backoffs.Count);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains("Submodule fetch failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancellationDuringInjectedBackoff_StopsBeforeSecondAttempt()
    {
        var fixture = CreateFixture();
        using var cancellation = new CancellationTokenSource();
        var executor = new ScriptedExecutor(request =>
            request.Category == GitCommandCategory.Fetch
                ? Result(request, 1, "Recv failure: Connection was reset")
                : DefaultResult(request));
        var runner = new GitPullerRunner(
            executor,
            CreateSnapshot,
            (_, token) =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunRepositoryAsync(fixture.Request, fixture.Repository.Path, progress: null, cancellation.Token));

        Assert.Single(executor.Requests, request => request.Category == GitCommandCategory.Fetch);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private Fixture CreateFixture(string? submodulePath = null)
    {
        var libraryRoot = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"), "library");
        var repositoryPath = Path.Combine(libraryRoot, "repo");
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        if (submodulePath != null)
        {
            File.WriteAllText(Path.Combine(repositoryPath, ".gitmodules"), "[submodule \"lib\"]\n\tpath = " + submodulePath);
            Directory.CreateDirectory(Path.Combine(repositoryPath, submodulePath));
        }

        var repository = new RepositoryDescriptor(repositoryPath, "repo", string.Empty, RemoteUrl: null);
        var request = new GitPullerRunRequest(
            new GitPullerOptions
            {
                PullFfOnly = false,
                SyncAllBranches = false,
                StaleGitLockAge = TimeSpan.Zero
            },
            new RepositoryInventory(libraryRoot, [repository]));
        return new Fixture(request, repository);
    }

    private static GitPullerRunner CreateRunner(
        ScriptedExecutor executor,
        List<int> backoffs,
        GitLockRecoveryService? lockRecoveryService = null)
    {
        return new GitPullerRunner(
            executor,
            CreateSnapshot,
            (delayMilliseconds, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                backoffs.Add(delayMilliseconds);
            },
            lockRecoveryService: lockRecoveryService);
    }

    private static GitPullerRunner.RemoteRefsSnapshot CreateSnapshot(
        string _,
        GitPullerOptions __,
        RepoResult? ___,
        CancellationToken ____)
    {
        return new GitPullerRunner.RemoteRefsSnapshot(true, new Dictionary<string, string>(), string.Empty);
    }

    private static GitCommandExecutionResult DefaultResult(GitCommandRequest request)
    {
        return Result(request, 0, string.Empty);
    }

    private static GitCommandExecutionResult Result(
        GitCommandRequest request,
        int exitCode,
        string output,
        bool timedOut = false)
    {
        var now = DateTimeOffset.UtcNow;
        return new GitCommandExecutionResult
        {
            ExitCode = exitCode,
            Output = output,
            StandardOutput = exitCode == 0 ? output : string.Empty,
            StandardError = exitCode == 0 ? string.Empty : output,
            StartedAt = now,
            CompletedAt = now,
            Elapsed = TimeSpan.Zero,
            TimedOut = timedOut,
            ProcessStarted = true,
            ActiveCommandCount = 1,
            Outcome = timedOut
                ? GitCommandOutcome.Timeout
                : exitCode == 0
                    ? GitCommandOutcome.Success
                    : GitCommandOutcome.Failure
        };
    }

    private static List<GitCommandRequest> FetchRequests(ScriptedExecutor executor, GitCommandCategory category)
    {
        return executor.Requests.Where(request => request.Category == category).ToList();
    }

    private static void AssertSingleLogicalOperationWithAttempts(
        IReadOnlyList<GitCommandRequest> requests,
        params int[] expectedAttempts)
    {
        Assert.Single(requests.Select(request => request.LogicalOperationId).Distinct(StringComparer.Ordinal));
        Assert.Equal(expectedAttempts, requests.Select(request => request.AttemptNumber));
        Assert.Equal(requests.Count, requests.Select(request => request.CommandAttemptId).Distinct(StringComparer.Ordinal).Count());
    }

    private sealed record Fixture(GitPullerRunRequest Request, RepositoryDescriptor Repository);

    private sealed class ScriptedExecutor : IGitCommandExecutor
    {
        private readonly Func<GitCommandRequest, GitCommandExecutionResult> execute;

        public ScriptedExecutor(Func<GitCommandRequest, GitCommandExecutionResult> execute)
        {
            this.execute = execute;
        }

        public List<GitCommandRequest> Requests { get; } = [];

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Add(request);
            return execute(request);
        }
    }

    private sealed class TestOwnerProbe(Func<int>? requestCount = null) : IGitLockOwnerProbe
    {
        public List<string> Paths { get; } = [];
        public List<int> RequestCounts { get; } = [];

        public GitLockOwnerAssessment AcquireDeletionLease(string repoPath, string lockPath)
        {
            Paths.Add(lockPath);
            if (requestCount != null)
            {
                RequestCounts.Add(requestCount());
            }

            return new GitLockOwnerAssessment(
                GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
                new TestDeletionLease(lockPath),
                "The deterministic test lease allows deletion.");
        }
    }

    private sealed class TestDeletionLease(string path) : IGitLockDeletionLease
    {
        public bool TryGetSnapshot(out GitLockFileSnapshot? snapshot, out string? failureReason)
        {
            var info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists)
            {
                snapshot = null;
                failureReason = "File was missing.";
                return false;
            }

            snapshot = new GitLockFileSnapshot(
                info.CreationTimeUtc,
                info.LastWriteTimeUtc,
                info.Length,
                VolumeSerialNumber: 0,
                FileIndex: 0);
            failureReason = null;
            return true;
        }

        public bool TryDelete(string lockPath, out string? failureReason)
        {
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(lockPath), StringComparison.OrdinalIgnoreCase))
            {
                failureReason = "Unexpected lock path.";
                return false;
            }

            File.Delete(lockPath);
            failureReason = null;
            return true;
        }

        public void Dispose()
        {
        }
    }
}
