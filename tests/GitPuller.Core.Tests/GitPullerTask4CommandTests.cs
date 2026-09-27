using System.Collections.Concurrent;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitPullerTask4CommandTests : IDisposable
{
    private const string Sha = "1111111111111111111111111111111111111111";
    private const string TopFetchArguments = "fetch --all --prune --prune-tags --tags --force --recurse-submodules=no";

    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "MyGitPuller.Task4.Tests", Guid.NewGuid().ToString("N"));

    public GitPullerTask4CommandTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public async Task PlainRepository_SkipsTheEntireSubmodulePhase()
    {
        var fixture = CreateFixture(repositoryCount: 1, hasGitmodules: false);
        var executor = new ConcurrentScriptedExecutor(request => DefaultResult(request));
        var runner = CreateRunner(executor);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repositories[0].Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        Assert.DoesNotContain(executor.Requests, request => IsSubmoduleCategory(request.Category));
    }

    [Fact]
    public async Task InitializedSubmodule_RetainsEarlyAndLateStatusSnapshotsAroundManualFetch()
    {
        var fixture = CreateFixture(repositoryCount: 1, hasGitmodules: true, submodulePath: "deps/lib");
        var statusOutput = $" {Sha} deps/lib (heads/main)";
        var executor = new ConcurrentScriptedExecutor(request =>
            request.Category == GitCommandCategory.SubmoduleStatus
                ? CommandResult(request, 0, statusOutput) with { Output = statusOutput.TrimStart() }
                : DefaultResult(request));
        var runner = CreateRunner(executor);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repositories[0].Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var statuses = executor.Requests.Where(request => request.Category == GitCommandCategory.SubmoduleStatus).ToArray();
        Assert.Equal(2, statuses.Length);
        var nestedFetch = Assert.Single(executor.Requests, request => request.Category == GitCommandCategory.SubmoduleFetch);
        Assert.Equal(
            Path.Combine(fixture.Repositories[0].Path, "deps", "lib"),
            nestedFetch.WorkingDirectory.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
        Assert.True(executor.Requests.ToList().IndexOf(statuses[0]) < executor.Requests.ToList().IndexOf(nestedFetch));
        Assert.True(executor.Requests.ToList().IndexOf(nestedFetch) < executor.Requests.ToList().IndexOf(statuses[1]));
    }

    [Fact]
    public async Task SubmoduleUpdateFailure_SkipsEarlyTraversalButRetainsLateStatus()
    {
        var fixture = CreateFixture(repositoryCount: 1, hasGitmodules: true, submodulePath: "deps/lib");
        var executor = new ConcurrentScriptedExecutor(request =>
        {
            if (request.Category == GitCommandCategory.SubmoduleUpdate)
            {
                return CommandResult(request, 1, "injected submodule update failure");
            }

            if (request.Category == GitCommandCategory.SubmoduleStatus)
            {
                return CommandResult(request, 0, $"-{Sha} deps/lib");
            }

            return DefaultResult(request);
        });
        var runner = CreateRunner(executor);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repositories[0].Path, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        Assert.Single(executor.Requests, request => request.Category == GitCommandCategory.SubmoduleStatus);
        Assert.DoesNotContain(executor.Requests, request => request.Category == GitCommandCategory.SubmoduleFetch);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains("Uninitialized submodule: deps/lib", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EarlyStatusFailure_StillRunsLateStatusAsSecondChance()
    {
        var fixture = CreateFixture(repositoryCount: 1, hasGitmodules: true, submodulePath: "deps/lib space");
        var statusAttempt = 0;
        var executor = new ConcurrentScriptedExecutor(request =>
        {
            if (request.Category == GitCommandCategory.SubmoduleStatus)
            {
                statusAttempt++;
                return statusAttempt == 1
                    ? CommandResult(request, 1, "injected early status failure")
                    : CommandResult(request, 0, $"-{Sha} deps/lib space");
            }

            return DefaultResult(request);
        });
        var runner = CreateRunner(executor);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repositories[0].Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        Assert.Equal(2, executor.Requests.Count(request => request.Category == GitCommandCategory.SubmoduleStatus));
        Assert.DoesNotContain(executor.Requests, request => request.Category == GitCommandCategory.SubmoduleFetch);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains("Uninitialized submodule: deps/lib space", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InitializedSubmodulePathWithSpaces_IsUsedWholeForManualFetch()
    {
        var fixture = CreateFixture(repositoryCount: 1, hasGitmodules: true, submodulePath: "deps/lib space");
        var executor = new ConcurrentScriptedExecutor(request =>
            request.Category == GitCommandCategory.SubmoduleStatus
                ? CommandResult(request, 0, $" {Sha} deps/lib space (heads/main)")
                : DefaultResult(request));
        var runner = CreateRunner(executor);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repositories[0].Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var nestedFetch = Assert.Single(executor.Requests, request => request.Category == GitCommandCategory.SubmoduleFetch);
        Assert.Equal(
            Path.Combine(fixture.Repositories[0].Path, "deps", "lib space"),
            nestedFetch.WorkingDirectory.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task TopAndNestedFetchesDisableImplicitRecursion()
    {
        var fixture = CreateFixture(repositoryCount: 1, hasGitmodules: true, submodulePath: "deps/lib");
        var executor = new ConcurrentScriptedExecutor(request =>
            request.Category == GitCommandCategory.SubmoduleStatus
                ? CommandResult(request, 0, $" {Sha} deps/lib (heads/main)")
                : DefaultResult(request));
        var runner = CreateRunner(executor);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repositories[0].Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var topFetch = Assert.Single(executor.Requests, request => request.Category == GitCommandCategory.Fetch);
        Assert.Equal(TopFetchArguments, topFetch.RawArguments);
        var nestedFetch = Assert.Single(executor.Requests, request => request.Category == GitCommandCategory.SubmoduleFetch);
        Assert.Equal(TopFetchArguments, nestedFetch.RawArguments);
    }

    [Fact]
    public async Task TopFetchRetriesPreserveCompleteNoRecursionArguments()
    {
        var fixture = CreateFixture(repositoryCount: 1, hasGitmodules: false);
        var fetchAttempt = 0;
        var executor = new ConcurrentScriptedExecutor(request =>
            request.Category == GitCommandCategory.Fetch
                && request.RawArguments == TopFetchArguments
                && Interlocked.Increment(ref fetchAttempt) < 3
                    ? CommandResult(request, 1, "injected transient fetch failure")
                    : DefaultResult(request));
        var runner = CreateRunner(executor);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repositories[0].Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var fetches = executor.Requests
            .Where(request => request.Category == GitCommandCategory.Fetch && request.RawArguments?.StartsWith("fetch ", StringComparison.Ordinal) == true)
            .ToArray();
        Assert.Equal(3, fetches.Length);
        Assert.All(fetches, request => Assert.Equal(TopFetchArguments, request.RawArguments));
    }

    [Fact]
    public async Task SshFallbackPreservesCompleteNoRecursionFetchArguments()
    {
        var fixture = CreateFixture(repositoryCount: 1, hasGitmodules: false);
        var fetchAttempt = 0;
        var executor = new ConcurrentScriptedExecutor(request =>
        {
            if (request.Category == GitCommandCategory.Fetch)
            {
                return Interlocked.Increment(ref fetchAttempt) == 1
                    ? CommandResult(request, 1, "git@example.test:owner/repo.git Permission denied (publickey).")
                    : CommandResult(request, 0, string.Empty);
            }

            return DefaultResult(request);
        });
        var runner = CreateRunner(executor);

        var result = await runner.RunRepositoryAsync(fixture.Request, fixture.Repositories[0].Path, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var fetches = executor.Requests.Where(request => request.Category == GitCommandCategory.Fetch).ToArray();
        Assert.Equal(2, fetches.Length);
        Assert.Equal(TopFetchArguments, fetches[0].RawArguments);
        Assert.Equal(
            "-c url.\"https://example.test/\".insteadOf=git@example.test: "
            + "-c url.\"https://example.test/\".insteadOf=ssh://git@example.test/ "
            + TopFetchArguments,
            fetches[1].RawArguments);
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

    private Fixture CreateFixture(
        int repositoryCount,
        bool hasGitmodules,
        int maxWorkers = 1,
        string? submodulePath = null)
    {
        var libraryRoot = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"), "library");
        Directory.CreateDirectory(libraryRoot);
        var repositories = new List<RepositoryDescriptor>();

        for (var index = 0; index < repositoryCount; index++)
        {
            var repositoryPath = Path.Combine(libraryRoot, $"repo-{index:D2}");
            Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
            if (hasGitmodules)
            {
                File.WriteAllText(Path.Combine(repositoryPath, ".gitmodules"), string.Empty);
                if (submodulePath != null)
                {
                    Directory.CreateDirectory(Path.Combine(repositoryPath, submodulePath));
                }
            }

            repositories.Add(new RepositoryDescriptor(repositoryPath, $"repo-{index:D2}", string.Empty, RemoteUrl: null));
        }

        var options = new GitPullerOptions
        {
            MaxDegreeOfParallelism = maxWorkers,
            PullFfOnly = false,
            SyncAllBranches = false,
            ForceSync = false,
            CleanUntracked = false,
            InitMissingSubmodules = false
        };
        return new Fixture(
            new GitPullerRunRequest(options, new RepositoryInventory(libraryRoot, repositories)),
            repositories);
    }

    private static GitPullerRunner CreateRunner(IGitCommandExecutor executor)
    {
        return new GitPullerRunner(
            executor,
            (_, _, _, _) => new GitPullerRunner.RemoteRefsSnapshot(
                Succeeded: true,
                new Dictionary<string, string>(StringComparer.Ordinal),
                string.Empty));
    }

    private static GitCommandExecutionResult DefaultResult(GitCommandRequest request)
    {
        return CommandResult(request, 0, string.Empty);
    }

    private static GitCommandExecutionResult CommandResult(
        GitCommandRequest request,
        int exitCode,
        string output,
        bool timedOut = false,
        bool processStarted = true)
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
            ProcessStarted = processStarted,
            ActiveCommandCount = processStarted ? 1 : 0,
            Outcome = timedOut
                ? GitCommandOutcome.Timeout
                : !processStarted
                    ? GitCommandOutcome.StartFailure
                    : exitCode == 0
                        ? GitCommandOutcome.Success
                        : GitCommandOutcome.Failure
        };
    }

    private static bool IsSubmoduleCategory(GitCommandCategory category)
    {
        return category is GitCommandCategory.SubmoduleSync
            or GitCommandCategory.SubmoduleUpdate
            or GitCommandCategory.SubmoduleStatus
            or GitCommandCategory.SubmoduleFetch;
    }

    private sealed record Fixture(GitPullerRunRequest Request, IReadOnlyList<RepositoryDescriptor> Repositories);

    private sealed class ConcurrentScriptedExecutor : IGitCommandExecutor
    {
        private readonly Func<GitCommandRequest, GitCommandExecutionResult> execute;

        public ConcurrentScriptedExecutor(Func<GitCommandRequest, GitCommandExecutionResult> execute)
        {
            this.execute = execute;
        }

        public ConcurrentQueue<GitCommandRequest> Requests { get; } = new();

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Enqueue(request);
            return execute(request);
        }
    }
}
