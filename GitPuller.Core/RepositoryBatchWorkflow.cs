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
        RepositoryScanMetrics? scanMetrics = null)
    {
        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        var resultsByIndex = new ConcurrentDictionary<int, RepoResult>();
        var repositoryGates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        var completedRepositories = 0;
        var nextRepositoryIndex = -1;

        progress?.Report(GitPullerProgressEvent.RunStarted(repositories.Count));

        void RunWorker()
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var repositoryIndex = Interlocked.Increment(ref nextRepositoryIndex);
                if (repositoryIndex >= repositories.Count || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var repository = repositories[repositoryIndex];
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
                        repositories.Count,
                        Volatile.Read(ref completedRepositories)));

                    RepoResult result;
                    try
                    {
                        result = executeRepository(repository, options, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        result = CreateBatchFailureResult(repository, exception);
                    }

                    resultsByIndex[repositoryIndex] = result;
                    var completed = Interlocked.Increment(ref completedRepositories);
                    progress?.Report(GitPullerProgressEvent.RepositoryCompleted(
                        repository,
                        result,
                        repositories.Count,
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

        var configuredWorkers = Math.Max(1, options.MaxDegreeOfParallelism);
        var workerCount = Math.Min(repositories.Count, Math.Min(configuredWorkers, MaxParallelRepositories));
        try
        {
            var workers = Enumerable.Range(0, workerCount)
                .Select(_ => Task.Run(RunWorker, CancellationToken.None))
                .ToArray();
            await Task.WhenAll(workers).ConfigureAwait(false);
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
            ScanMetrics = scanMetrics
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
