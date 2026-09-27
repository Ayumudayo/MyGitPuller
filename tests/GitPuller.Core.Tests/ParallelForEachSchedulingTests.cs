using System.Collections.Concurrent;

namespace GitPuller.Core.Tests;

public sealed class ParallelForEachSchedulingTests
{
    [Fact]
    public async Task CurrentParallelForEach_FreedWorkerTakesAllRemainingRepositories()
    {
        using var longRepositoryStarted = new ManualResetEventSlim();
        using var releaseLongRepository = new ManualResetEventSlim();
        using var shortRepositoriesCompleted = new CountdownEvent(3);

        var run = Task.Run(() =>
            Parallel.ForEach(
                Enumerable.Range(0, 4),
                new ParallelOptions { MaxDegreeOfParallelism = 2 },
                repository =>
                {
                    if (repository == 0)
                    {
                        longRepositoryStarted.Set();
                        releaseLongRepository.Wait(TimeSpan.FromSeconds(10));
                        return;
                    }

                    shortRepositoriesCompleted.Signal();
                }));

        try
        {
            Assert.True(longRepositoryStarted.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(shortRepositoriesCompleted.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(run.IsCompleted);
        }
        finally
        {
            releaseLongRepository.Set();
        }

        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CurrentParallelForEach_ExecutesExactlyOnceAndRespectsConcurrencyLimit()
    {
        const int maxDegreeOfParallelism = 3;
        using var initialWorkersStarted = new CountdownEvent(maxDegreeOfParallelism);
        using var releaseWorkers = new ManualResetEventSlim();
        var invocationCounts = new ConcurrentDictionary<int, int>();
        var active = 0;
        var maximumActive = 0;
        var initialStarts = 0;

        var run = Task.Run(() =>
            Parallel.ForEach(
                Enumerable.Range(0, 24),
                new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism },
                repository =>
                {
                    invocationCounts.AddOrUpdate(repository, 1, (_, count) => count + 1);
                    var nowActive = Interlocked.Increment(ref active);
                    UpdateMaximum(ref maximumActive, nowActive);
                    if (Interlocked.Increment(ref initialStarts) <= maxDegreeOfParallelism)
                    {
                        initialWorkersStarted.Signal();
                    }

                    releaseWorkers.Wait(TimeSpan.FromSeconds(10));
                    Interlocked.Decrement(ref active);
                }));

        try
        {
            Assert.True(initialWorkersStarted.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(maxDegreeOfParallelism, Volatile.Read(ref maximumActive));
        }
        finally
        {
            releaseWorkers.Set();
        }

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(24, invocationCounts.Count);
        Assert.All(invocationCounts.Values, count => Assert.Equal(1, count));
        Assert.InRange(maximumActive, 1, maxDegreeOfParallelism);
    }

    [Fact]
    public async Task CurrentParallelForEach_CancellationStopsNewRepositoryStarts()
    {
        using var cancellation = new CancellationTokenSource();
        using var longRepositoryStarted = new ManualResetEventSlim();
        using var cancelingRepositoryStarted = new ManualResetEventSlim();
        using var releaseLongRepository = new ManualResetEventSlim();
        var started = new ConcurrentBag<int>();

        var run = Task.Run(() =>
            Parallel.ForEach(
                Enumerable.Range(0, 12),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 2,
                    CancellationToken = cancellation.Token
                },
                repository =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    started.Add(repository);
                    if (repository == 0)
                    {
                        longRepositoryStarted.Set();
                        releaseLongRepository.Wait(TimeSpan.FromSeconds(10));
                        return;
                    }

                    Assert.True(longRepositoryStarted.Wait(TimeSpan.FromSeconds(10)));
                    cancellation.Cancel();
                    cancelingRepositoryStarted.Set();
                }));

        try
        {
            Assert.True(longRepositoryStarted.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(cancelingRepositoryStarted.Wait(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            releaseLongRepository.Set();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, started.Count);
        Assert.Contains(0, started);
    }

    private static void UpdateMaximum(ref int maximum, int candidate)
    {
        while (true)
        {
            var observed = Volatile.Read(ref maximum);
            if (candidate <= observed || Interlocked.CompareExchange(ref maximum, candidate, observed) == observed)
            {
                return;
            }
        }
    }
}
