using System.Collections.Concurrent;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitPullerSubsetRunTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "MyGitPuller.Subset.Tests",
        Guid.NewGuid().ToString("N"));

    public GitPullerSubsetRunTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public async Task RetryRepositoriesAsync_NormalizesDeduplicatesAndFiltersToInventory()
    {
        var repositories = CreateRepositories("Alpha", "Beta");
        var outsider = Path.Combine(tempRoot, "outside", "Other");
        var executions = new ConcurrentBag<string>();
        var progress = new RecordingProgress();
        var runner = CreateRunner((repository, _, _) =>
        {
            executions.Add(repository.Path);
            return Success(repository);
        });

        var result = await runner.RetryRepositoriesAsync(
            CreateRequest(repositories, workers: 4),
            [
                repositories[0].Path,
                repositories[0].Path + Path.DirectorySeparatorChar,
                repositories[0].Path.ToUpperInvariant(),
                outsider,
                repositories[1].Path
            ],
            progress,
            CancellationToken.None);

        Assert.False(result.WasCanceled);
        Assert.Equal(2, result.TotalRepositories);
        Assert.Equal(2, executions.Count);
        Assert.All(repositories, repository =>
            Assert.Equal(1, executions.Count(path => PathEquals(path, repository.Path))));
        Assert.DoesNotContain(executions, path => PathEquals(path, outsider));
        Assert.Equal(2, progress.Events.Count(x => x.Kind == GitPullerProgressEventKind.RepositoryStarted));
        Assert.Equal(2, progress.Events.Count(x => x.Kind == GitPullerProgressEventKind.RepositoryCompleted));
        Assert.Equal(1, progress.Events.Count(x => x.Kind == GitPullerProgressEventKind.RunStarted));
        Assert.Equal(1, progress.Events.Count(x => x.Kind == GitPullerProgressEventKind.RunCompleted));
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(8, 4)]
    public async Task RetryRepositoriesAsync_BoundsConcurrencyByConfiguredWorkersAndFour(
        int configuredWorkers,
        int expectedPeak)
    {
        var repositories = CreateRepositories(Enumerable.Range(1, 8).Select(index => $"Repo{index}").ToArray());
        using var expectedWorkersEntered = new CountdownEvent(expectedPeak);
        using var release = new ManualResetEventSlim();
        var active = 0;
        var peak = 0;
        var runner = CreateRunner((repository, _, _) =>
        {
            var nowActive = Interlocked.Increment(ref active);
            UpdateMaximum(ref peak, nowActive);
            if (!expectedWorkersEntered.IsSet)
            {
                expectedWorkersEntered.Signal();
            }
            release.Wait(TimeSpan.FromSeconds(10));
            Interlocked.Decrement(ref active);
            return Success(repository);
        });

        var runTask = runner.RetryRepositoriesAsync(
            CreateRequest(repositories, configuredWorkers),
            repositories.Select(repository => repository.Path).ToArray(),
            progress: null,
            CancellationToken.None);

        try
        {
            Assert.True(expectedWorkersEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(expectedPeak, Volatile.Read(ref peak));
        }
        finally
        {
            release.Set();
        }

        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(repositories.Count, result.TotalRepositories);
        Assert.Equal(expectedPeak, peak);
        Assert.All(result.RepositoryResults, repositoryResult =>
            Assert.InRange(repositoryResult.WorkerSlot, 1, expectedPeak));
        Assert.Equal(expectedPeak, result.RepositoryResults.Select(repositoryResult => repositoryResult.WorkerSlot).Distinct().Count());
    }

    [Fact]
    public async Task RunAllAsync_AssignsStableBoundedSlotsAndExecutesEachRepositoryOnce()
    {
        const int configuredWorkers = 5;
        var repositories = CreateRepositories(Enumerable.Range(1, 16).Select(index => $"RunAll{index}").ToArray());
        using var initialWorkersEntered = new CountdownEvent(configuredWorkers);
        using var releaseInitialWorkers = new ManualResetEventSlim();
        var executionCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var activeExecutions = 0;
        var peakExecutions = 0;
        var initialExecutionCount = 0;
        var runner = CreateRunner((repository, _, _) =>
        {
            executionCounts.AddOrUpdate(repository.Path, 1, (_, count) => count + 1);
            var active = Interlocked.Increment(ref activeExecutions);
            UpdateMaximum(ref peakExecutions, active);
            if (Interlocked.Increment(ref initialExecutionCount) <= configuredWorkers)
            {
                initialWorkersEntered.Signal();
                releaseInitialWorkers.Wait(TimeSpan.FromSeconds(10));
            }

            Interlocked.Decrement(ref activeExecutions);
            return Success(repository);
        });

        var runTask = runner.RunAllAsync(
            CreateRequest(repositories, configuredWorkers),
            progress: null,
            CancellationToken.None);

        try
        {
            Assert.True(initialWorkersEntered.Wait(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            releaseInitialWorkers.Set();
        }

        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(repositories.Count, result.TotalRepositories);
        Assert.Equal(repositories.Count, executionCounts.Count);
        Assert.All(executionCounts.Values, count => Assert.Equal(1, count));
        Assert.Equal(configuredWorkers, peakExecutions);
        Assert.All(result.RepositoryResults, repositoryResult =>
            Assert.InRange(repositoryResult.WorkerSlot, 1, configuredWorkers));
        Assert.Equal(configuredWorkers, result.RepositoryResults.Select(repositoryResult => repositoryResult.WorkerSlot).Distinct().Count());
    }

    [Fact]
    public async Task RunAllAsync_UnlimitedParallelismUsesProcessorBoundedWorkerPool()
    {
        var repositories = CreateRepositories(Enumerable.Range(1, 8).Select(index => $"Unlimited{index}").ToArray());
        var expectedWorkers = Math.Max(1, Math.Min(repositories.Count, Environment.ProcessorCount));
        using var initialWorkersEntered = new CountdownEvent(expectedWorkers);
        using var releaseInitialWorkers = new ManualResetEventSlim();
        var activeExecutions = 0;
        var peakExecutions = 0;
        var initialExecutionCount = 0;
        var runner = CreateRunner((repository, _, _) =>
        {
            var active = Interlocked.Increment(ref activeExecutions);
            UpdateMaximum(ref peakExecutions, active);
            if (Interlocked.Increment(ref initialExecutionCount) <= expectedWorkers)
            {
                initialWorkersEntered.Signal();
                releaseInitialWorkers.Wait(TimeSpan.FromSeconds(10));
            }

            Interlocked.Decrement(ref activeExecutions);
            return Success(repository);
        });

        var runTask = runner.RunAllAsync(
            CreateRequest(repositories, workers: -1),
            progress: null,
            CancellationToken.None);

        try
        {
            Assert.True(initialWorkersEntered.Wait(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            releaseInitialWorkers.Set();
        }

        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(repositories.Count, result.TotalRepositories);
        Assert.Equal(expectedWorkers, peakExecutions);
        Assert.Equal(expectedWorkers, result.RepositoryResults.Select(repositoryResult => repositoryResult.WorkerSlot).Distinct().Count());
        Assert.All(result.RepositoryResults, repositoryResult =>
            Assert.InRange(repositoryResult.WorkerSlot, 1, expectedWorkers));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public async Task RunAllAsync_RejectsInvalidConfiguredParallelism(int configuredWorkers)
    {
        var repository = CreateRepositories("InvalidParallelism")[0];
        var executionCount = 0;
        var progress = new RecordingProgress();
        var runner = CreateRunner((target, _, _) =>
        {
            Interlocked.Increment(ref executionCount);
            return Success(target);
        });

        var runTask = runner.RunAllAsync(
            CreateRequest([repository], workers: configuredWorkers),
            progress,
            CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await runTask.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(0, executionCount);
        Assert.Empty(progress.Events);
    }

    [Fact]
    public async Task RunAllAsync_DeduplicatesCanonicalRepositoryTargetsBeforeScheduling()
    {
        var repository = CreateRepositories("DuplicateTarget")[0];
        var duplicateDescriptor = repository with { Path = repository.Path + Path.DirectorySeparatorChar };
        var repositories = new[] { repository, duplicateDescriptor };
        var invocationCount = 0;
        var runner = CreateRunner((target, _, _) =>
        {
            Interlocked.Increment(ref invocationCount);
            return Success(target);
        });

        var result = await runner.RunAllAsync(
            CreateRequest(repositories, workers: 2),
            progress: null,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, invocationCount);
        Assert.Single(result.RepositoryResults);
        Assert.Equal(repository.Path, Assert.Single(result.RepositoryResults).Path);
        Assert.Equal(1, Assert.Single(result.RepositoryResults).WorkerSlot);
    }

    [Fact]
    public async Task RunAllAsync_CancellationRetainsParallelForEachThrowingBehavior()
    {
        var repositories = CreateRepositories("CancelFirst", "CancelSecond");
        using var cancellation = new CancellationTokenSource();
        var executions = new ConcurrentBag<string>();
        var progress = new RecordingProgress();
        var runner = CreateRunner((repository, _, _) =>
        {
            executions.Add(repository.Name);
            cancellation.Cancel();
            return Success(repository);
        });

        var runTask = runner.RunAllAsync(
            CreateRequest(repositories, workers: 1),
            progress,
            cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await runTask.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(["CancelFirst"], executions);
        Assert.Equal(1, progress.Events.Count(x => x.Kind == GitPullerProgressEventKind.RunStarted));
        Assert.Equal(1, progress.Events.Count(x => x.Kind == GitPullerProgressEventKind.RepositoryCompleted));
        Assert.DoesNotContain(progress.Events, x => x.Kind == GitPullerProgressEventKind.RunCompleted);
    }

    [Fact]
    public async Task RetryRepositoriesAsync_ContainsThrownFailureAndContinuesOtherRepositories()
    {
        var repositories = CreateRepositories("Success", "Throws", "AlsoSuccess");
        var runner = CreateRunner((repository, _, _) =>
        {
            if (repository.Name == "Throws")
            {
                throw new InvalidOperationException("injected batch failure");
            }

            return Success(repository);
        });

        var result = await runner.RetryRepositoriesAsync(
            CreateRequest(repositories, workers: 3),
            repositories.Select(repository => repository.Path).ToArray(),
            progress: null,
            CancellationToken.None);

        Assert.Equal(3, result.TotalRepositories);
        Assert.Equal(2, result.SuccessCount);
        var failed = Assert.Single(result.RepositoryResults, item => item.Failed);
        Assert.Equal("Throws", failed.Name);
        Assert.Contains(failed.Logs, log => log.IsError && log.Text.Contains("injected batch failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetryRepositoriesAsync_CancellationPreservesCompletedAndStartsNoMoreWork()
    {
        var repositories = CreateRepositories("First", "NeverStarted1", "NeverStarted2");
        using var cts = new CancellationTokenSource();
        var executions = new ConcurrentBag<string>();
        var runner = CreateRunner((repository, _, _) =>
        {
            executions.Add(repository.Name);
            cts.Cancel();
            return Success(repository);
        });

        var result = await runner.RetryRepositoriesAsync(
            CreateRequest(repositories, workers: 1),
            repositories.Select(repository => repository.Path).ToArray(),
            progress: null,
            cts.Token);

        Assert.True(result.WasCanceled);
        Assert.Equal(["First"], executions);
        var completed = Assert.Single(result.RepositoryResults);
        Assert.Equal("First", completed.Name);
        Assert.False(completed.Failed);
    }

    [Fact]
    public async Task RetryRepositoriesAsync_PreCanceledTokenStartsNothingAndReturnsCanceledPartialResult()
    {
        var repositories = CreateRepositories("First", "Second");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var executionCount = 0;
        var runner = CreateRunner((repository, _, _) =>
        {
            Interlocked.Increment(ref executionCount);
            return Success(repository);
        });

        var result = await runner.RetryRepositoriesAsync(
            CreateRequest(repositories, workers: 2),
            repositories.Select(repository => repository.Path).ToArray(),
            progress: null,
            cts.Token);

        Assert.True(result.WasCanceled);
        Assert.Empty(result.RepositoryResults);
        Assert.Equal(0, executionCount);
    }

    [Fact]
    public async Task RetryRepositoriesAsync_SerializesDifferentWorktreesSharingOneGitDirectory()
    {
        var commonGitDirectory = Path.Combine(tempRoot, "common", ".git");
        var firstPath = Path.Combine(tempRoot, "worktrees", "First");
        var secondPath = Path.Combine(tempRoot, "worktrees", "Second");
        Directory.CreateDirectory(Path.Combine(commonGitDirectory, "worktrees", "First"));
        Directory.CreateDirectory(Path.Combine(commonGitDirectory, "worktrees", "Second"));
        Directory.CreateDirectory(firstPath);
        Directory.CreateDirectory(secondPath);
        File.WriteAllText(Path.Combine(firstPath, ".git"), $"gitdir: {Path.Combine(commonGitDirectory, "worktrees", "First")}");
        File.WriteAllText(Path.Combine(secondPath, ".git"), $"gitdir: {Path.Combine(commonGitDirectory, "worktrees", "Second")}");
        var repositories = new[]
        {
            new RepositoryDescriptor(firstPath, "First", string.Empty, null),
            new RepositoryDescriptor(secondPath, "Second", string.Empty, null)
        };
        using var firstEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        var entered = 0;
        var active = 0;
        var peak = 0;
        var runner = CreateRunner((repository, _, _) =>
        {
            var entry = Interlocked.Increment(ref entered);
            var nowActive = Interlocked.Increment(ref active);
            UpdateMaximum(ref peak, nowActive);
            if (entry == 1)
            {
                firstEntered.Set();
                releaseFirst.Wait(TimeSpan.FromSeconds(10));
            }

            Interlocked.Decrement(ref active);
            return Success(repository);
        });

        var runTask = runner.RetryRepositoriesAsync(
            CreateRequest(repositories, workers: 2),
            repositories.Select(repository => repository.Path).ToArray(),
            progress: null,
            CancellationToken.None);

        try
        {
            Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));
            await Task.Delay(150);
            Assert.Equal(1, Volatile.Read(ref entered));
        }
        finally
        {
            releaseFirst.Set();
        }

        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, result.TotalRepositories);
        Assert.Equal(2, entered);
        Assert.Equal(1, peak);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort test cleanup.
        }
    }

    private GitPullerRunner CreateRunner(GitPullerRunner.RepositoryBatchExecutor executor)
    {
        return new GitPullerRunner(
            new GitCommandExecutor(),
            remoteRefsSnapshotReader: null,
            fetchRetryBackoff: null,
            repositoryBatchExecutor: executor);
    }

    private GitPullerRunRequest CreateRequest(IReadOnlyList<RepositoryDescriptor> repositories, int workers)
    {
        return new GitPullerRunRequest(
            new GitPullerOptions { MaxDegreeOfParallelism = workers },
            new RepositoryInventory(tempRoot, repositories));
    }

    private IReadOnlyList<RepositoryDescriptor> CreateRepositories(params string[] names)
    {
        return names
            .Select(name => new RepositoryDescriptor(Path.Combine(tempRoot, name), name, string.Empty, null))
            .ToArray();
    }

    private static RepoResult Success(RepositoryDescriptor repository)
    {
        return new RepoResult { Path = repository.Path, Name = repository.Name };
    }

    private static bool PathEquals(string left, string right)
    {
        return string.Equals(
            GitRepositorySupport.NormalizeRepoPath(left),
            GitRepositorySupport.NormalizeRepoPath(right),
            StringComparison.OrdinalIgnoreCase);
    }

    private static void UpdateMaximum(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }

    private sealed class RecordingProgress : IProgress<GitPullerProgressEvent>
    {
        public ConcurrentQueue<GitPullerProgressEvent> Events { get; } = new();

        public void Report(GitPullerProgressEvent value)
        {
            Events.Enqueue(value);
        }
    }
}
