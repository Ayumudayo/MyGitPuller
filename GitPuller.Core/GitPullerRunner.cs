using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace GitPuller;

public sealed class GitPullerRunner
{
    internal const int MaxFetchAppInvocations = GitFetchRetryWorkflow.MaxFetchAppInvocations;
    internal const int MaxRetryRepositoryParallelism = RepositoryBatchWorkflow.MaxParallelRepositories;

    private readonly GitCommandGateway gitCommandGateway;
    private readonly GitFetchRetryWorkflow gitFetchRetryWorkflow;
    private readonly LocalBranchSynchronizationWorkflow localBranchSynchronizationWorkflow;
    private readonly SubmoduleSynchronizationWorkflow submoduleSynchronizationWorkflow;
    private readonly RepositoryBatchWorkflow repositoryBatchWorkflow;
    private readonly RepositoryWorktreeSynchronizationWorkflow repositoryWorktreeSynchronizationWorkflow;
    private readonly CommitDeltaReportingWorkflow commitDeltaReportingWorkflow;
    private readonly RemoteRefsSnapshotReader remoteRefsSnapshotReader;
    private readonly GitLockRecoveryService lockRecoveryService;

    public GitPullerRunner()
        : this(new GitCommandExecutor(), remoteRefsSnapshotReader: null, fetchRetryBackoff: null)
    {
    }

    internal GitPullerRunner(RemoteRefsSnapshotReader? remoteRefsSnapshotReader)
        : this(new GitCommandExecutor(), remoteRefsSnapshotReader, fetchRetryBackoff: null)
    {
    }

    internal GitPullerRunner(
        IGitCommandExecutor commandExecutor,
        RemoteRefsSnapshotReader? remoteRefsSnapshotReader = null,
        Action<int, CancellationToken>? fetchRetryBackoff = null,
        RepositoryBatchExecutor? repositoryBatchExecutor = null,
        GitLockRecoveryService? lockRecoveryService = null)
    {
        ArgumentNullException.ThrowIfNull(commandExecutor);
        this.remoteRefsSnapshotReader = remoteRefsSnapshotReader ?? ReadRemoteRefsSnapshot;
        this.lockRecoveryService = lockRecoveryService ?? new GitLockRecoveryService();
        var batchExecutor = repositoryBatchExecutor ?? RunRepository;
        gitCommandGateway = new GitCommandGateway(commandExecutor, this.lockRecoveryService);
        gitFetchRetryWorkflow = new GitFetchRetryWorkflow(
            gitCommandGateway,
            this.lockRecoveryService,
            fetchRetryBackoff ?? GitCommandGateway.WaitBeforeRetry);
        localBranchSynchronizationWorkflow = new LocalBranchSynchronizationWorkflow(gitCommandGateway);
        submoduleSynchronizationWorkflow = new SubmoduleSynchronizationWorkflow(
            gitCommandGateway,
            gitFetchRetryWorkflow,
            this.lockRecoveryService,
            TryAcquireRepoMutex);
        repositoryWorktreeSynchronizationWorkflow = new RepositoryWorktreeSynchronizationWorkflow(
            gitCommandGateway,
            gitFetchRetryWorkflow);
        commitDeltaReportingWorkflow = new CommitDeltaReportingWorkflow(gitCommandGateway);
        repositoryBatchWorkflow = new RepositoryBatchWorkflow(
            (repository, options, cancellationToken) => batchExecutor(repository, options, cancellationToken),
            FinalizeRepositoryResult);
    }

    internal delegate RemoteRefsSnapshot RemoteRefsSnapshotReader(
        string repoPath,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken);

    internal delegate RepoResult RepositoryBatchExecutor(
        RepositoryDescriptor repository,
        GitPullerOptions options,
        CancellationToken cancellationToken);

    internal sealed record RemoteRefsSnapshot(
        bool Succeeded,
        Dictionary<string, string> Refs,
        string Output);

    public Task<GitPullerRunResult> RunAllAsync(GitPullerRunRequest request, IProgress<GitPullerProgressEvent>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(
            () =>
            {
                // Preserve Parallel.ForEach's accepted values and validation: -1 means the
                // runtime's default parallelism, while 0 and values below -1 are rejected.
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = request.Options.MaxDegreeOfParallelism
                };
                var configuredWorkers = parallelOptions.MaxDegreeOfParallelism == -1
                    ? Math.Max(1, Environment.ProcessorCount)
                    : parallelOptions.MaxDegreeOfParallelism;

                return repositoryBatchWorkflow.RunAsync(
                    request.Inventory.Repositories,
                    request.Options,
                    progress,
                    cancellationToken,
                    request.ScanMetrics,
                    maxParallelRepositories: configuredWorkers,
                    workerCountOverride: configuredWorkers,
                    throwWhenCanceled: true,
                    containRepositoryExceptions: false,
                    inventoryResolutionMetrics: request.InventoryResolutionMetrics);
            },
            cancellationToken);
    }

    public Task<RepoResult> RunRepositoryAsync(GitPullerRunRequest request, string repoPath, IProgress<GitPullerProgressEvent>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoPath);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var repository = FindInventoryRepository(request, repoPath);
            if (repository == null)
            {
                var rejectedRepository = GitRepositorySupport.CreateRepositoryDescriptor(request.Inventory.LibraryRoot, repoPath, remoteUrl: null);
                progress?.Report(GitPullerProgressEvent.RepositoryStarted(rejectedRepository, 1, 0));
                var rejectedResult = RejectRepository(
                    rejectedRepository,
                    $"Repository is not part of the selected repository inventory: {GitRepositorySupport.NormalizeRepoPath(repoPath)}",
                    cancellationToken);
                progress?.Report(GitPullerProgressEvent.RepositoryCompleted(rejectedRepository, rejectedResult, 1, 1));
                return rejectedResult;
            }

            progress?.Report(GitPullerProgressEvent.RepositoryStarted(repository, 1, 0));
            var result = RunRepository(repository, request.Options, cancellationToken);
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(repository, result, 1, 1));
            return result;
        }, cancellationToken);
    }

    public Task<RepoResult> RetryRepositoryAsync(GitPullerRunRequest previousRunRequest, string repoPath, IProgress<GitPullerProgressEvent>? progress, CancellationToken cancellationToken)
    {
        return RunRepositoryAsync(previousRunRequest, repoPath, progress, cancellationToken);
    }

    public Task<GitPullerRunResult> RetryRepositoriesAsync(
        GitPullerRunRequest previousRunRequest,
        IReadOnlyCollection<string> repositoryPaths,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previousRunRequest);
        ArgumentNullException.ThrowIfNull(repositoryPaths);

        var repositories = ResolveSelectedRepositories(previousRunRequest, repositoryPaths);
        return repositoryBatchWorkflow.RunAsync(
            repositories,
            previousRunRequest.Options,
            progress,
            cancellationToken,
            previousRunRequest.ScanMetrics,
            inventoryResolutionMetrics: previousRunRequest.InventoryResolutionMetrics);
    }

    private static RepositoryDescriptor? FindInventoryRepository(GitPullerRunRequest request, string repoPath)
    {
        var normalizedRepoPath = GitRepositorySupport.NormalizeRepoPath(repoPath);
        return request.Inventory.Repositories.FirstOrDefault(repository =>
            string.Equals(GitRepositorySupport.NormalizeRepoPath(repository.Path), normalizedRepoPath, StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<RepositoryDescriptor> ResolveSelectedRepositories(
        GitPullerRunRequest request,
        IReadOnlyCollection<string> repositoryPaths)
    {
        var inventoryByPath = new Dictionary<string, RepositoryDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var repository in request.Inventory.Repositories)
        {
            inventoryByPath.TryAdd(GitRepositorySupport.NormalizeRepoPath(repository.Path), repository);
        }

        var selectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repositories = new List<RepositoryDescriptor>();
        foreach (var repositoryPath in repositoryPaths)
        {
            if (string.IsNullOrWhiteSpace(repositoryPath))
            {
                continue;
            }

            var normalizedPath = GitRepositorySupport.NormalizeRepoPath(repositoryPath);
            if (selectedPaths.Add(normalizedPath)
                && inventoryByPath.TryGetValue(normalizedPath, out var repository))
            {
                repositories.Add(repository);
            }
        }

        return repositories;
    }

    private RepoResult RunRepository(
        RepositoryDescriptor repository,
        GitPullerOptions options,
        CancellationToken cancellationToken)
    {
        return FinalizeRepositoryResult(() =>
        {
            try
            {
                return ProcessRepository(repository, options, remoteRefsSnapshotReader, cancellationToken);
            }
            catch (GitProcessTreeUnconfirmedException ex)
            {
                var failedResult = ex.RepositoryResult ?? new RepoResult
                {
                    Path = repository.Path,
                    Name = repository.Name
                };
                failedResult.Failed = true;
                failedResult.Logs.Add(new LogItem
                {
                    Text = string.Join(Environment.NewLine,
                        "Stopped this repository because a Git process tree could not be confirmed as exited.",
                        $"Command: {ex.Request.CommandLabel}",
                        $"Working directory: {ex.Request.WorkingDirectory}",
                        $"Termination requested: {ex.ExecutionResult.ProcessTermination.TerminationRequested}",
                        $"Root process exit confirmed: {ex.ExecutionResult.ProcessTermination.RootProcessExitConfirmed}",
                        $"Full process tree exit confirmed: {ex.ExecutionResult.ProcessTermination.ProcessTreeExitConfirmed}",
                        $"Reason: {ex.ExecutionResult.ProcessTermination.ConfirmationFailureReason ?? "No confirmation evidence was provided."}",
                        ex.ExecutionResult.Output),
                    IsError = true
                });
                return failedResult;
            }
        });
    }

    private RepoResult RejectRepository(RepositoryDescriptor repository, string message, CancellationToken cancellationToken)
    {
        return FinalizeRepositoryResult(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = new RepoResult
            {
                Path = repository.Path,
                Name = repository.Name,
                Failed = true
            };
            result.Logs.Add(new LogItem { Text = message, IsError = true });
            return result;
        });
    }

    private RepoResult FinalizeRepositoryResult(Func<RepoResult> createResult)
    {
        var repositoryStartedAt = DateTimeOffset.Now;
        var repositoryStopwatch = Stopwatch.StartNew();
        var result = createResult();
        repositoryStopwatch.Stop();

        // Single-repository and rejected-repository calls execute outside a batch scheduler.
        // A batch scheduler overwrites this with the logical slot that actually ran the item.
        result.WorkerSlot = 1;
        result.StartedAt = repositoryStartedAt;
        result.CompletedAt = DateTimeOffset.Now;
        result.Elapsed = repositoryStopwatch.Elapsed;
        result.Diagnostic = GitFailureClassifier.Classify(result);
        return result;
    }

    private RepoResult ProcessRepository(
        RepositoryDescriptor repository,
        GitPullerOptions options,
        RemoteRefsSnapshotReader remoteRefsSnapshotReader,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new RepoResult
        {
            Path = repository.Path,
            Name = repository.Name
        };

        if (!GitRepositorySupport.IsGitRepoRoot(repository.Path, out var isSubmoduleRepo) || isSubmoduleRepo)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = "Not a supported git repository.", IsError = true });
            return result;
        }

        using var repoLease = TryAcquireRepoMutex(repository.Path, options, result);
        if (repoLease == null)
        {
            return result;
        }

        lockRecoveryService.Cleanup(repository.Path, options, result);

        var phaseMetrics = result.WorkflowPhaseMetrics;
        var beforeRefs = phaseMetrics.Measure(
            RepositoryWorkflowPhase.RemoteRefSnapshots,
            () => remoteRefsSnapshotReader(repository.Path, options, result, cancellationToken));
        if (!beforeRefs.Succeeded)
        {
            result.Logs.Add(new LogItem
            {
                Text = $"Could not snapshot remote refs before fetch; commit delta calculation will be skipped.\n{beforeRefs.Output}",
                IsWarning = true
            });
        }
        var (rc, outputText) = phaseMetrics.Measure(
            RepositoryWorkflowPhase.FetchRetryWorkflow,
            () => gitFetchRetryWorkflow.RunFetchWithRetryPolicy(
                repository.Path,
                "fetch --all --prune --prune-tags --tags --force --recurse-submodules=no",
                GitCommandCategory.Fetch,
                options,
                result,
                cancellationToken));

        if (rc != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Fetch failed after retries:\n{outputText}", IsError = true });
            return result;
        }

        var afterRefs = phaseMetrics.Measure(
            RepositoryWorkflowPhase.RemoteRefSnapshots,
            () => remoteRefsSnapshotReader(repository.Path, options, result, cancellationToken));
        if (!afterRefs.Succeeded)
        {
            result.Logs.Add(new LogItem
            {
                Text = $"Could not snapshot remote refs after fetch; commit delta calculation and local branch sync will be skipped.\n{afterRefs.Output}",
                IsWarning = true
            });
        }

        if (beforeRefs.Succeeded && afterRefs.Succeeded)
        {
            phaseMetrics.Measure(
                RepositoryWorkflowPhase.CommitDeltaWorkflow,
                () => commitDeltaReportingWorkflow.Process(
                    repository.Path,
                    beforeRefs.Refs,
                    afterRefs.Refs,
                    options,
                    result,
                    cancellationToken));
        }

        if (options.PullFfOnly)
        {
            if (options.ForceSync)
            {
                SynchronizeWorktree(repository.Path, options, result, cancellationToken);
                if (options.SyncAllBranches)
                {
                    TrySyncLocalBranchesIfRefsAvailable(repository.Path, afterRefs, options, result, cancellationToken);
                }
            }
            else
            {
                if (options.SyncAllBranches)
                {
                    TrySyncLocalBranchesIfRefsAvailable(repository.Path, afterRefs, options, result, cancellationToken);
                }

                SynchronizeWorktree(repository.Path, options, result, cancellationToken);
            }
        }

        phaseMetrics.Measure(
            RepositoryWorkflowPhase.SubmoduleWorkflow,
            () => submoduleSynchronizationWorkflow.ProcessIfConfigured(repository.Path, options, result, cancellationToken));

        return result;
    }

    private void SynchronizeWorktree(
        string repositoryPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        result.WorkflowPhaseMetrics.Measure(
            RepositoryWorkflowPhase.WorktreeSynchronization,
            () => repositoryWorktreeSynchronizationWorkflow.Synchronize(
                repositoryPath,
                options,
                result,
                cancellationToken));
    }

    private static RepoMutexLease? TryAcquireRepoMutex(string repoPath, GitPullerOptions options, RepoResult result)
    {
        string normalized;
        try
        {
            normalized = GitRepositorySupport.GetRepoMutexIdentityPath(repoPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }
        catch
        {
            normalized = repoPath.ToUpperInvariant();
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        var mutexName = $"MyGitPuller_{hash}";
        var mutex = new Mutex(false, mutexName);

        try
        {
            if (!mutex.WaitOne(options.GitTimeoutMilliseconds))
            {
                mutex.Dispose();
                result.Failed = true;
                result.Logs.Add(new LogItem
                {
                    Text = $"Timed out waiting for another GitPuller worker using this repository: {repoPath}",
                    IsError = true
                });
                return null;
            }
        }
        catch (AbandonedMutexException)
        {
            result.Logs.Add(new LogItem
            {
                Text = "Recovered an abandoned GitPuller repository mutex; continuing after previous process exit.",
                IsWarning = true
            });
        }
        catch (Exception ex)
        {
            mutex.Dispose();
            result.Failed = true;
            result.Logs.Add(new LogItem
            {
                Text = $"Could not acquire repository mutex: {ex.Message}",
                IsError = true
            });
            return null;
        }

        return new RepoMutexLease(mutex);
    }

    private void TrySyncLocalBranchesIfRefsAvailable(
        string repoPath,
        RemoteRefsSnapshot remoteRefs,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        if (!remoteRefs.Succeeded)
        {
            return;
        }

        localBranchSynchronizationWorkflow.Synchronize(
            repoPath,
            remoteRefs.Refs,
            options,
            result,
            cancellationToken,
            result.WorkflowPhaseMetrics);
    }

    private RemoteRefsSnapshot ReadRemoteRefsSnapshot(
        string repoPath,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken)
    {
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        var (rc, output) = gitCommandGateway.RunGit(repoPath, "for-each-ref --format=\"%(refname) %(objectname)\" refs/remotes", GitCommandCategory.RefSnapshot, options, result, cancellationToken);
        if (rc != 0)
        {
            return new RemoteRefsSnapshot(Succeeded: false, refs, output);
        }

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = line.Split(' ');
            if (parts.Length >= 2)
            {
                refs[parts[0]] = parts[1];
            }
        }

        return new RemoteRefsSnapshot(Succeeded: true, refs, output);
    }

}
