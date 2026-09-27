using System.Collections.Concurrent;
using System.Text.Json;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitPullerRunnerCommandTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "MyGitPuller.Command.Tests",
        Guid.NewGuid().ToString("N"));

    public GitPullerRunnerCommandTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public void Executor_StructuredArgumentsAndStdin_PublishesSingleAttemptMetadata()
    {
        var observer = new RecordingObserver();
        var executor = new GitCommandExecutor(observer);
        var request = GitCommandRequest.Structured(
            tempRoot,
            ["hash-object", "--stdin"],
            standardInput: "hello\n",
            timeoutMilliseconds: 10_000,
            GitCommandCategory.RefSnapshot,
            logicalOperationId: "logical-1",
            commandAttemptId: "attempt-1",
            attemptNumber: 1,
            CancellationToken.None);

        var result = executor.Execute(request);

        Assert.True(result.ExitCode == 0, result.Output);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));
        Assert.False(string.IsNullOrWhiteSpace(result.StandardOutput));
        Assert.True(string.IsNullOrWhiteSpace(result.StandardError));
        Assert.True(result.ProcessStarted);
        Assert.False(result.TimedOut);
        Assert.False(result.Canceled);
        Assert.Equal(1, result.ActiveCommandCount);

        var started = Assert.Single(observer.Started);
        var completed = Assert.Single(observer.Completed);
        Assert.Equal(tempRoot, started.WorkingDirectory);
        Assert.Equal(GitCommandCategory.RefSnapshot, started.Category);
        Assert.Equal("logical-1", started.LogicalOperationId);
        Assert.Equal("attempt-1", started.CommandAttemptId);
        Assert.Equal(1, started.AttemptNumber);
        Assert.Equal("hello\n", started.StandardInput);
        Assert.Equal(["hash-object", "--stdin"], started.Arguments);
        Assert.Null(started.RawArguments);
        Assert.True(completed.ProcessStarted);
        Assert.Equal(GitCommandOutcome.Success, completed.Outcome);
        Assert.Equal(0, completed.ExitCode);
        Assert.True(completed.CompletedAt >= completed.StartedAt);
    }

    [Fact]
    public void Executor_CancellationBeforeEntry_PublishesZeroAttempts()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var observer = new RecordingObserver();
        var executor = new GitCommandExecutor(observer);
        var request = GitCommandRequest.Structured(
            tempRoot,
            ["--version"],
            standardInput: null,
            timeoutMilliseconds: 10_000,
            GitCommandCategory.MaintenanceFallback,
            logicalOperationId: "logical-canceled",
            commandAttemptId: "attempt-canceled",
            attemptNumber: 1,
            cts.Token);

        Assert.ThrowsAny<OperationCanceledException>(() => executor.Execute(request));
        Assert.Empty(observer.Started);
        Assert.Empty(observer.Completed);
    }

    [Fact]
    public void Executor_StartFailure_CountsAttemptWithoutClaimingProcessStart()
    {
        var observer = new RecordingObserver();
        var executor = new GitCommandExecutor(observer);
        var missingWorkingDirectory = Path.Combine(tempRoot, "missing", Guid.NewGuid().ToString("N"));
        var request = GitCommandRequest.Structured(
            missingWorkingDirectory,
            ["--version"],
            standardInput: null,
            timeoutMilliseconds: 10_000,
            GitCommandCategory.MaintenanceFallback,
            logicalOperationId: "logical-start-failure",
            commandAttemptId: "attempt-start-failure",
            attemptNumber: 1,
            CancellationToken.None);

        var result = executor.Execute(request);

        Assert.Equal(-1, result.ExitCode);
        Assert.False(result.ProcessStarted);
        Assert.Single(observer.Started);
        var completed = Assert.Single(observer.Completed);
        Assert.False(completed.ProcessStarted);
        Assert.Equal(GitCommandOutcome.StartFailure, completed.Outcome);
    }

    [Fact]
    public void RunObserver_StartFailure_ReportsZeroPeakActiveChildren()
    {
        var summaryPath = Path.Combine(tempRoot, "start-failure-summary.json");
        using (var observer = new GitCommandRunObserver(summaryPath, tracePath: null, metricScope: "runner"))
        {
            var executor = new GitCommandExecutor(observer);
            var request = GitCommandRequest.Structured(
                Path.Combine(tempRoot, "missing", Guid.NewGuid().ToString("N")),
                ["--version"],
                standardInput: null,
                timeoutMilliseconds: 10_000,
                GitCommandCategory.MaintenanceFallback,
                logicalOperationId: "logical-start-failure-summary",
                commandAttemptId: "attempt-start-failure-summary",
                attemptNumber: 1,
                CancellationToken.None);

            var result = executor.Execute(request);
            Assert.False(result.ProcessStarted);
            Assert.Equal(0, result.ActiveCommandCount);
        }

        using var summary = JsonDocument.Parse(File.ReadAllText(summaryPath));
        Assert.Equal(1, summary.RootElement.GetProperty("AppGitInvocationCount").GetInt32());
        Assert.Equal(0, summary.RootElement.GetProperty("ProcessStartedCount").GetInt32());
        Assert.Equal(0, summary.RootElement.GetProperty("PeakActiveCommandCount").GetInt32());
    }

    [Fact]
    public async Task RunObserver_ConcurrentStartedProcesses_ReportPeakOfAtLeastTwo()
    {
        var summaryPath = Path.Combine(tempRoot, "concurrent-summary.json");
        using (var observer = new GitCommandRunObserver(summaryPath, tracePath: null, metricScope: "runner"))
        {
            var executor = new GitCommandExecutor(observer);
            GitCommandRequest CreateRequest(int id) => GitCommandRequest.Structured(
                tempRoot,
                ["-c", "alias.pause=!ping -n 2 127.0.0.1 >/dev/null", "pause"],
                standardInput: null,
                timeoutMilliseconds: 10_000,
                GitCommandCategory.MaintenanceFallback,
                logicalOperationId: $"logical-concurrent-{id}",
                commandAttemptId: $"attempt-concurrent-{id}",
                attemptNumber: 1,
                CancellationToken.None);

            var first = Task.Run(() => executor.Execute(CreateRequest(1)));
            var second = Task.Run(() => executor.Execute(CreateRequest(2)));
            var results = await Task.WhenAll(first, second);
            Assert.All(results, result => Assert.Equal(0, result.ExitCode));
        }

        using var summary = JsonDocument.Parse(File.ReadAllText(summaryPath));
        Assert.Equal(2, summary.RootElement.GetProperty("AppGitInvocationCount").GetInt32());
        Assert.Equal(2, summary.RootElement.GetProperty("ProcessStartedCount").GetInt32());
        Assert.True(summary.RootElement.GetProperty("PeakActiveCommandCount").GetInt32() >= 2);
    }

    [Fact]
    public void Executor_NonzeroExit_IsOneAttemptAndDoesNotApplyRunnerRetryPolicy()
    {
        var observer = new RecordingObserver();
        var executor = new GitCommandExecutor(observer);
        var request = GitCommandRequest.Structured(
            tempRoot,
            ["rev-parse", "--definitely-not-a-valid-option"],
            standardInput: null,
            timeoutMilliseconds: 10_000,
            GitCommandCategory.RefSnapshot,
            logicalOperationId: "logical-failure",
            commandAttemptId: "attempt-failure",
            attemptNumber: 1,
            CancellationToken.None);

        var result = executor.Execute(request);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Single(observer.Started);
        var completed = Assert.Single(observer.Completed);
        Assert.Equal(GitCommandOutcome.Failure, completed.Outcome);
    }

    [Fact]
    public async Task Runner_RoutesVisibleAndHiddenGitCommandsThroughInjectedExecutor()
    {
        var repositoryPath = Path.Combine(tempRoot, "library", "repo");
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        var repository = new RepositoryDescriptor(repositoryPath, "repo", string.Empty, RemoteUrl: null);
        var request = new GitPullerRunRequest(
            new GitPullerOptions
            {
                PullFfOnly = false,
                SyncAllBranches = false
            },
            new RepositoryInventory(Path.GetDirectoryName(repositoryPath)!, [repository]));
        var executor = new ScriptedExecutor(command =>
            CommandResult(command, exitCode: 0, output: string.Empty));
        var snapshotCount = 0;
        var runner = new GitPullerRunner(
            executor,
            (_, _, _, _) =>
            {
                snapshotCount++;
                return new GitPullerRunner.RemoteRefsSnapshot(true, new Dictionary<string, string>(), string.Empty);
            });

        var result = await runner.RunRepositoryAsync(request, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        Assert.Equal(2, snapshotCount);
        Assert.Collection(executor.Requests, command =>
        {
            Assert.Equal(GitCommandCategory.Fetch, command.Category);
            Assert.Equal("fetch --all --prune --prune-tags --tags --force --recurse-submodules=no", command.RawArguments);
        });
        Assert.All(executor.Requests, command =>
        {
            Assert.Equal(repositoryPath, command.WorkingDirectory);
            Assert.False(string.IsNullOrWhiteSpace(command.LogicalOperationId));
            Assert.False(string.IsNullOrWhiteSpace(command.CommandAttemptId));
            Assert.Equal(1, command.AttemptNumber);
        });

        Assert.Single(result.Operations);
    }

    [Fact]
    public async Task Runner_LockRetryAndSshFallback_ShareLogicalOperationWithMonotonicAttempts()
    {
        var repositoryPath = Path.Combine(tempRoot, "retry-library", "repo");
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        var repository = new RepositoryDescriptor(repositoryPath, "repo", string.Empty, RemoteUrl: null);
        var request = new GitPullerRunRequest(
            new GitPullerOptions
            {
                PullFfOnly = false,
                SyncAllBranches = false
            },
            new RepositoryInventory(Path.GetDirectoryName(repositoryPath)!, [repository]));
        var fetchAttempt = 0;
        var executor = new ScriptedExecutor(command =>
        {
            if (command.Category == GitCommandCategory.Fetch)
            {
                fetchAttempt++;
                return fetchAttempt switch
                {
                    1 => CommandResult(command, exitCode: 1, output: "Unable to create '.git/index.lock': File exists"),
                    2 => CommandResult(command, exitCode: 1, output: "git@example.test:owner/repo.git Permission denied (publickey)."),
                    _ => CommandResult(command, exitCode: 0, output: string.Empty)
                };
            }

            return CommandResult(command, exitCode: 0, output: string.Empty);
        });
        var runner = new GitPullerRunner(
            executor,
            (_, _, _, _) => new GitPullerRunner.RemoteRefsSnapshot(
                true,
                new Dictionary<string, string>(),
                string.Empty));

        var result = await runner.RunRepositoryAsync(request, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var fetchRequests = executor.Requests
            .Where(command => command.Category == GitCommandCategory.Fetch)
            .ToList();
        Assert.Equal(3, fetchRequests.Count);
        Assert.Single(fetchRequests.Select(command => command.LogicalOperationId).Distinct(StringComparer.Ordinal));
        Assert.Equal([1, 2, 3], fetchRequests.Select(command => command.AttemptNumber));
        Assert.Equal(3, fetchRequests.Select(command => command.CommandAttemptId).Distinct(StringComparer.Ordinal).Count());
        Assert.StartsWith("-c url.", fetchRequests[2].RawArguments, StringComparison.Ordinal);
    }

    [Fact]
    public void RunObserver_WritesAtomicSanitizedSummaryAndOptionalJsonLinesTrace()
    {
        var summaryPath = Path.Combine(tempRoot, "metrics", "summary.json");
        var tracePath = Path.Combine(tempRoot, "metrics", "commands.jsonl");
        var sentinels = new[]
        {
            "SENTINEL_PASSWORD",
            "SENTINEL_TOKEN",
            "SENTINEL_URI_PASSWORD",
            "SENTINEL_AUTHORIZATION",
            "SENTINEL_OAUTH",
            "SENTINEL_CLIENT_SECRET",
            "SENTINEL_REFRESH_TOKEN",
            "SENTINEL_USERINFO"
        };

        using (var observer = new GitCommandRunObserver(summaryPath, tracePath, metricScope: "runner"))
        {
            var executor = new GitCommandExecutor(observer);
            var request = GitCommandRequest.Structured(
                tempRoot,
                [
                    "--version",
                    $"https://user:{sentinels[0]}@example.test/repo?access_token={sentinels[1]}",
                    $"ssh://user:{sentinels[2]}@example.test/owner/repo.git",
                    $"git+ssh://{sentinels[7]}@example.test/owner/repo.git",
                    $"Authorization=Basic {sentinels[3]}",
                    $"https://example.test/repo?oauth_token={sentinels[4]}&client_secret={sentinels[5]}&refresh_token={sentinels[6]}"
                ],
                standardInput: null,
                timeoutMilliseconds: 10_000,
                GitCommandCategory.Fetch,
                logicalOperationId: "logical-secret",
                commandAttemptId: "attempt-secret",
                attemptNumber: 1,
                CancellationToken.None);

            executor.Execute(request);
        }

        Assert.True(File.Exists(summaryPath));
        Assert.True(File.Exists(tracePath));
        Assert.False(File.Exists(summaryPath + ".tmp"));
        Assert.False(File.Exists(tracePath + ".tmp"));

        var persisted = File.ReadAllText(summaryPath) + File.ReadAllText(tracePath);
        Assert.All(sentinels, sentinel => Assert.DoesNotContain(sentinel, persisted, StringComparison.Ordinal));

        using var summary = JsonDocument.Parse(File.ReadAllText(summaryPath));
        Assert.Equal(1, summary.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal("runner", summary.RootElement.GetProperty("MetricScope").GetString());
        Assert.Equal(1, summary.RootElement.GetProperty("AppGitInvocationCount").GetInt32());
        Assert.Equal(1, summary.RootElement.GetProperty("ProcessStartedCount").GetInt32());
        Assert.Equal(1, summary.RootElement.GetProperty("LogicalOperationCount").GetInt32());
        Assert.Equal(1, summary.RootElement.GetProperty("Categories").GetProperty("fetch").GetInt32());

        var traceLines = File.ReadAllLines(tracePath);
        Assert.Single(traceLines);
        using var trace = JsonDocument.Parse(traceLines[0]);
        Assert.Equal("runner", trace.RootElement.GetProperty("MetricScope").GetString());
        Assert.Equal("fetch", trace.RootElement.GetProperty("Category").GetString());
        Assert.Equal("logical-secret", trace.RootElement.GetProperty("LogicalOperationId").GetString());
        Assert.Equal("attempt-secret", trace.RootElement.GetProperty("CommandAttemptId").GetString());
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

    private static GitCommandExecutionResult CommandResult(GitCommandRequest request, int exitCode, string output)
    {
        var startedAt = DateTimeOffset.UtcNow;
        return new GitCommandExecutionResult
        {
            ExitCode = exitCode,
            Output = output,
            StandardOutput = exitCode == 0 ? output : string.Empty,
            StandardError = exitCode == 0 ? string.Empty : output,
            StartedAt = startedAt,
            CompletedAt = startedAt,
            Elapsed = TimeSpan.Zero,
            ProcessStarted = true,
            ActiveCommandCount = 1,
            Outcome = exitCode == 0 ? GitCommandOutcome.Success : GitCommandOutcome.Failure
        };
    }

    private sealed class RecordingObserver : IGitCommandObserver
    {
        public ConcurrentQueue<GitCommandAttemptStarted> Started { get; } = new();
        public ConcurrentQueue<GitCommandAttemptCompleted> Completed { get; } = new();

        public void OnAttemptStarted(GitCommandAttemptStarted attempt)
        {
            Started.Enqueue(attempt);
        }

        public void OnAttemptCompleted(GitCommandAttemptCompleted attempt)
        {
            Completed.Enqueue(attempt);
        }
    }

    private sealed class ScriptedExecutor : IGitCommandExecutor
    {
        private readonly Func<GitCommandRequest, GitCommandExecutionResult> execute;

        public ScriptedExecutor(Func<GitCommandRequest, GitCommandExecutionResult> execute)
        {
            this.execute = execute;
        }

        public List<GitCommandRequest> Requests { get; } = new();

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Add(request);
            return execute(request);
        }
    }
}
