using System.Collections.Concurrent;
using System.Diagnostics;

namespace GitPuller;

/// <summary>
/// Schedules a bounded batch of repository operations and aggregates ordered results and progress.
/// </summary>
internal sealed class RepositoryBatchWorkflow
{
    internal const int MaxParallelRepositories = 4;

    private readonly Func<RepositoryDescriptor, GitPullerOptions, CancellationToken, RepoResult> executeRepository;
    private readonly Func<Func<RepoResult>, RepoResult> finalizeRepositoryResult;

    public RepositoryBatchWorkflow(
        Func<RepositoryDescriptor, GitPullerOptions, CancellationToken, RepoResult> executeRepository,
        Func<Func<RepoResult>, RepoResult> finalizeRepositoryResult)
    {
        this.executeRepository = executeRepository ?? throw new ArgumentNullException(nameof(executeRepository));
        this.finalizeRepositoryResult = finalizeRepositoryResult ?? throw new ArgumentNullException(nameof(finalizeRepositoryResult));
    }

    public async Task<GitPullerRunResult> RunAsync(
        IReadOnlyList<RepositoryDescriptor> repositories,
        GitPullerOptions options,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken,
        RepositoryScanMetrics? scanMetrics = null,
        int maxParallelRepositories = MaxParallelRepositories,
        int? workerCountOverride = null,
        bool throwWhenCanceled = false,
        bool containRepositoryExceptions = true,
        RepositoryInventoryResolutionMetrics? inventoryResolutionMetrics = null)
    {
        var scheduledRepositories = DeduplicateRepositoryTargets(repositories);
        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        var resultsByIndex = new ConcurrentDictionary<int, RepoResult>();
        var repositoryGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        var completedRepositories = 0;
        var nextRepositoryIndex = -1;

        progress?.Report(GitPullerProgressEvent.RunStarted(scheduledRepositories.Count));

        void RunWorker(int workerSlot)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var repositoryIndex = Interlocked.Increment(ref nextRepositoryIndex);
                if (repositoryIndex >= scheduledRepositories.Count || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var repository = scheduledRepositories[repositoryIndex];
                var gateIdentity = GetRepositoryBatchIdentity(repository.Path);
                var repositoryGate = repositoryGates.GetOrAdd(gateIdentity, _ => new SemaphoreSlim(1, 1));
                var gateAcquired = false;

                try
                {
                    repositoryGate.Wait(cancellationToken);
                    gateAcquired = true;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    progress?.Report(GitPullerProgressEvent.RepositoryStarted(
                        repository,
                        scheduledRepositories.Count,
                        Volatile.Read(ref completedRepositories)));

                    RepoResult result;
                    try
                    {
                        result = executeRepository(repository, options, cancellationToken);
                        result.WorkerSlot = workerSlot;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception) when (containRepositoryExceptions)
                    {
                        result = CreateBatchFailureResult(repository, exception);
                        result.WorkerSlot = workerSlot;
                    }

                    resultsByIndex[repositoryIndex] = result;
                    var completed = Interlocked.Increment(ref completedRepositories);
                    progress?.Report(GitPullerProgressEvent.RepositoryCompleted(
                        repository,
                        result,
                        scheduledRepositories.Count,
                        completed));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                finally
                {
                    if (gateAcquired)
                    {
                        repositoryGate.Release();
                    }
                }
            }
        }

        var configuredWorkers = workerCountOverride ?? Math.Max(1, options.MaxDegreeOfParallelism);
        var concurrencyLimit = Math.Max(1, maxParallelRepositories);
        var workerCount = Math.Min(scheduledRepositories.Count, Math.Min(configuredWorkers, concurrencyLimit));
        try
        {
            var workers = Enumerable.Range(0, workerCount)
                .Select(index => Task.Run(() => RunWorker(index + 1), CancellationToken.None))
                .ToArray();
            await Task.WhenAll(workers).ConfigureAwait(false);

            if (throwWhenCanceled)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            foreach (var repositoryGate in repositoryGates.Values)
            {
                repositoryGate.Dispose();
            }
        }

        stopwatch.Stop();
        var runResult = new GitPullerRunResult
        {
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.Now,
            Elapsed = stopwatch.Elapsed,
            WasCanceled = cancellationToken.IsCancellationRequested,
            RepositoryResults = resultsByIndex
                .OrderBy(entry => entry.Key)
                .Select(entry => entry.Value)
                .ToArray(),
            ScanMetrics = inventoryResolutionMetrics?.Outcome == RepositoryInventoryResolutionOutcome.CacheHit
                ? null
                : scanMetrics,
            InventoryResolutionMetrics = inventoryResolutionMetrics
        };

        progress?.Report(GitPullerProgressEvent.RunCompleted(runResult));
        return runResult;
    }

    private static string GetRepositoryBatchIdentity(string repositoryPath)
    {
        try
        {
            return GitRepositorySupport.NormalizeRepoPath(
                GitRepositorySupport.GetRepoMutexIdentityPath(repositoryPath));
        }
        catch
        {
            return GitRepositorySupport.NormalizeRepoPath(repositoryPath);
        }
    }

    private static IReadOnlyList<RepositoryDescriptor> DeduplicateRepositoryTargets(
        IReadOnlyList<RepositoryDescriptor> repositories)
    {
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueRepositories = new List<RepositoryDescriptor>(repositories.Count);
        foreach (var repository in repositories)
        {
            var targetIdentity = GitRepositorySupport.NormalizeRepoPath(repository.Path);
            if (seenTargets.Add(targetIdentity))
            {
                uniqueRepositories.Add(repository);
            }
        }

        return uniqueRepositories;
    }

    private RepoResult CreateBatchFailureResult(RepositoryDescriptor repository, Exception exception)
    {
        return finalizeRepositoryResult(() =>
        {
            var result = new RepoResult
            {
                Path = repository.Path,
                Name = repository.Name,
                Failed = true
            };
            result.Logs.Add(new LogItem
            {
                Text = $"Repository retry failed unexpectedly: {exception.Message}",
                IsError = true
            });
            return result;
        });
    }
}
