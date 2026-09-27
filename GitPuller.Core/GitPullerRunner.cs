using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GitPuller;

public sealed class GitPullerRunner
{
    internal const int MaxFetchAppInvocations = 3;
    internal const int MaxGitLockAttempts = 3;
    internal const int MaxRetryRepositoryParallelism = 4;
    private const int GitLockRetryDelayMs = 1000;

    private readonly ConcurrentDictionary<int, int> workerSlotsByThreadId = new();
    private readonly IGitCommandExecutor commandExecutor;
    private readonly RemoteRefsSnapshotReader remoteRefsSnapshotReader;
    private readonly Action<int, CancellationToken> fetchRetryBackoff;
    private readonly RepositoryBatchExecutor repositoryBatchExecutor;
    private int nextWorkerSlot;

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
        RepositoryBatchExecutor? repositoryBatchExecutor = null)
    {
        this.commandExecutor = commandExecutor ?? throw new ArgumentNullException(nameof(commandExecutor));
        this.remoteRefsSnapshotReader = remoteRefsSnapshotReader ?? ReadRemoteRefsSnapshot;
        this.fetchRetryBackoff = fetchRetryBackoff ?? WaitBeforeRetry;
        this.repositoryBatchExecutor = repositoryBatchExecutor ?? RunRepository;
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

    private sealed class GitCommandLogicalOperation
    {
        private int attemptNumber;

        public string Id { get; } = GitCommandIds.CreateLogicalOperationId();

        public int NextAttemptNumber() => Interlocked.Increment(ref attemptNumber);
    }

    public Task<GitPullerRunResult> RunAllAsync(GitPullerRunRequest request, IProgress<GitPullerProgressEvent>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => RunAll(request, progress, cancellationToken), cancellationToken);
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
        return RunRepositoryBatchAsync(previousRunRequest, repositories, progress, cancellationToken);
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

    private async Task<GitPullerRunResult> RunRepositoryBatchAsync(
        GitPullerRunRequest request,
        IReadOnlyList<RepositoryDescriptor> repositories,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken)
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
                        result = repositoryBatchExecutor(repository, request.Options, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        result = CreateBatchFailureResult(repository, ex);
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

        var configuredWorkers = Math.Max(1, request.Options.MaxDegreeOfParallelism);
        var workerCount = Math.Min(repositories.Count, Math.Min(configuredWorkers, MaxRetryRepositoryParallelism));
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
                .ToArray()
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
        return FinalizeRepositoryResult(() =>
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

    private GitPullerRunResult RunAll(GitPullerRunRequest request, IProgress<GitPullerProgressEvent>? progress, CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        var repositories = request.Inventory.Repositories;
        progress?.Report(GitPullerProgressEvent.RunStarted(repositories.Count));

        var results = new ConcurrentBag<RepoResult>();
        var completedRepositories = 0;
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = request.Options.MaxDegreeOfParallelism,
            CancellationToken = cancellationToken
        };

        Parallel.ForEach(repositories, options, repository =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(GitPullerProgressEvent.RepositoryStarted(repository, repositories.Count, Volatile.Read(ref completedRepositories)));

            var result = RunRepository(repository, request.Options, cancellationToken);
            results.Add(result);
            var completed = Interlocked.Increment(ref completedRepositories);
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(repository, result, repositories.Count, completed));
        });

        stopwatch.Stop();
        var runResult = new GitPullerRunResult
        {
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.Now,
            Elapsed = stopwatch.Elapsed,
            RepositoryResults = results.ToList()
        };

        progress?.Report(GitPullerProgressEvent.RunCompleted(runResult));
        return runResult;
    }

    private int GetWorkerSlot()
    {
        var threadId = Environment.CurrentManagedThreadId;
        return workerSlotsByThreadId.GetOrAdd(threadId, _ => Interlocked.Increment(ref nextWorkerSlot));
    }

    private RepoResult RunRepository(
        RepositoryDescriptor repository,
        GitPullerOptions options,
        CancellationToken cancellationToken)
    {
        return FinalizeRepositoryResult(() => ProcessRepository(repository, options, remoteRefsSnapshotReader, cancellationToken));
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

        result.WorkerSlot = GetWorkerSlot();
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

        TryCleanupStaleGitLocks(repository.Path, options, result);

        var beforeRefs = remoteRefsSnapshotReader(repository.Path, options, result, cancellationToken);
        if (!beforeRefs.Succeeded)
        {
            result.Logs.Add(new LogItem
            {
                Text = $"Could not snapshot remote refs before fetch; commit delta calculation will be skipped.\n{beforeRefs.Output}",
                IsWarning = true
            });
        }
        var (rc, outputText) = RunFetchWithRetryPolicy(
            repository.Path,
            "fetch --all --prune --prune-tags --tags --force --recurse-submodules=no",
            GitCommandCategory.Fetch,
            options,
            result,
            cancellationToken);

        if (rc != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Fetch failed after retries:\n{outputText}", IsError = true });
            return result;
        }

        var afterRefs = remoteRefsSnapshotReader(repository.Path, options, result, cancellationToken);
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
            ProcessCommitDeltas(
                repository.Path,
                beforeRefs.Refs,
                afterRefs.Refs,
                options,
                result,
                cancellationToken);
        }

        if (options.PullFfOnly)
        {
            if (options.ForceSync)
            {
                TrySyncWorkingTree(repository.Path, options, result, cancellationToken);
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

                TrySyncWorkingTree(repository.Path, options, result, cancellationToken);
            }
        }

        ProcessSubmodulesIfConfigured(repository.Path, options, result, cancellationToken);

        return result;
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

    private static void TryCleanupStaleGitLocks(
        string repoPath,
        GitPullerOptions options,
        RepoResult? result,
        bool removeRecentUnusedLocks = false)
    {
        if (!options.StaleGitLockCleanup)
        {
            return;
        }

        foreach (var lockFile in EnumerateGitLockFiles(repoPath))
        {
            try
            {
                var info = new FileInfo(lockFile);
                if (!info.Exists)
                {
                    continue;
                }

                var age = DateTime.UtcNow - info.LastWriteTimeUtc;
                if (age < options.StaleGitLockAge && !removeRecentUnusedLocks)
                {
                    continue;
                }

                using (new FileStream(lockFile, FileMode.Open, FileAccess.Read, FileShare.Delete))
                {
                    File.Delete(lockFile);
                }

                result?.Logs.Add(new LogItem
                {
                    Text = $"Removed stale Git lock file ({age.TotalMinutes:F1} min old; verified unused): {lockFile}",
                    IsWarning = true
                });
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
            catch (Exception ex)
            {
                result?.Logs.Add(new LogItem
                {
                    Text = $"Could not remove stale Git lock file '{lockFile}' because it may be in use or inaccessible: {ex.Message}",
                    IsWarning = true
                });
            }
        }
    }

    private static IEnumerable<string> EnumerateGitLockFiles(string repoPath)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string gitDir;
        try
        {
            gitDir = GitRepositorySupport.ResolveGitDirPath(repoPath);
        }
        catch
        {
            yield break;
        }

        if (Directory.Exists(gitDir))
        {
            directories.Add(gitDir);
        }

        var commonDirFile = Path.Combine(gitDir, "commondir");
        if (File.Exists(commonDirFile))
        {
            try
            {
                var commonDirRaw = File.ReadAllText(commonDirFile, Encoding.UTF8).Trim();
                if (!string.IsNullOrWhiteSpace(commonDirRaw))
                {
                    var commonDir = Path.IsPathRooted(commonDirRaw)
                        ? commonDirRaw
                        : Path.GetFullPath(Path.Combine(gitDir, commonDirRaw));
                    if (Directory.Exists(commonDir))
                    {
                        directories.Add(commonDir);
                    }
                }
            }
            catch
            {
            }
        }

        foreach (var directory in directories.ToArray())
        {
            foreach (var submoduleGitDir in EnumerateSubmoduleGitDirectories(Path.Combine(directory, "modules")))
            {
                directories.Add(submoduleGitDir);
            }
        }

        foreach (var directory in directories)
        {
            foreach (var file in SafeEnumerateFiles(directory, "*.lock", SearchOption.TopDirectoryOnly))
            {
                yield return file;
            }

            foreach (var refsDirectoryName in new[] { "refs", Path.Combine("logs", "refs") })
            {
                var refsDirectory = Path.Combine(directory, refsDirectoryName);
                foreach (var file in SafeEnumerateFiles(refsDirectory, "*.lock", SearchOption.AllDirectories))
                {
                    yield return file;
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateSubmoduleGitDirectories(string modulesDirectory)
    {
        if (!Directory.Exists(modulesDirectory))
        {
            yield break;
        }

        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(modulesDirectory);

        while (pendingDirectories.Count > 0)
        {
            var current = pendingDirectories.Pop();
            foreach (var candidate in SafeEnumerateDirectories(current))
            {
                if (File.Exists(Path.Combine(candidate, "HEAD"))
                    && Directory.Exists(Path.Combine(candidate, "objects")))
                {
                    yield return candidate;

                    var nestedModules = Path.Combine(candidate, "modules");
                    if (Directory.Exists(nestedModules))
                    {
                        pendingDirectories.Push(nestedModules);
                    }
                }
                else
                {
                    pendingDirectories.Push(candidate);
                }
            }
        }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        string[] directories;
        try
        {
            directories = Directory.Exists(path) ? Directory.GetDirectories(path) : Array.Empty<string>();
        }
        catch
        {
            return Array.Empty<string>();
        }

        return directories.Where(directory =>
        {
            try
            {
                return (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0;
            }
            catch
            {
                return false;
            }
        });
    }

    private static IEnumerable<string> SafeEnumerateFiles(string path, string pattern, SearchOption searchOption)
    {
        if (!Directory.Exists(path))
        {
            yield break;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(path, pattern, searchOption);
        }
        catch
        {
            yield break;
        }

        foreach (var file in files)
        {
            yield return file;
        }
    }

    private void TrySyncLocalBranches(
        string repoPath,
        Dictionary<string, string> remoteRefs,
        LocalRefsSnapshot localRefs,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        var remoteLocalBranchNames = new HashSet<string>(StringComparer.Ordinal);
        var refCommands = new List<string>();
        var newlyCreatedBranches = new List<RemoteBranchRef>();

        foreach (var remoteBranch in GetRemoteBranches(remoteRefs))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var localRef = $"refs/heads/{remoteBranch.LocalBranchName}";

            if (!IsSafeRefName(remoteBranch.LocalBranchName))
            {
                result.Logs.Add(new LogItem
                {
                    Text = $"Skipped remote branch with unsafe local branch name: {remoteBranch.RemoteShortName}",
                    IsWarning = true
                });
                continue;
            }

            remoteLocalBranchNames.Add(remoteBranch.LocalBranchName);

            if (string.Equals(localRefs.CurrentBranchName, remoteBranch.LocalBranchName, StringComparison.Ordinal))
            {
                if (!localRefs.Branches.TryGetValue(localRef, out var currentBranch)
                    || !BranchTracksRemote(currentBranch, remoteBranch))
                {
                    EnsureBranchTracksRemote(repoPath, remoteBranch, options, result, cancellationToken);
                }

                continue;
            }

            if (!localRefs.Branches.TryGetValue(localRef, out var localBranch))
            {
                refCommands.Add($"create {localRef} {remoteBranch.Sha}");
                newlyCreatedBranches.Add(remoteBranch);
                continue;
            }

            if (string.Equals(localBranch.Sha, remoteBranch.Sha, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (options.ForceSync)
            {
                refCommands.Add($"update {localRef} {remoteBranch.Sha}");
                continue;
            }

            var (rcAncestor, _) = RunGit(repoPath, $"merge-base --is-ancestor {localBranch.Sha} {remoteBranch.Sha}", GitCommandCategory.BranchUpdate, options, result, cancellationToken);
            if (rcAncestor == 0)
            {
                FastForwardLocalBranch(repoPath, localRef, localBranch.Sha, remoteBranch.Sha, options, result, cancellationToken);
            }
            else
            {
                result.Logs.Add(new LogItem
                {
                    Text = $"Local branch '{remoteBranch.LocalBranchName}' diverged from '{remoteBranch.RemoteShortName}'. Kept local branch; remote-tracking ref is still backed up.",
                    IsWarning = true
                });
            }
        }

        if (options.ForceSync)
        {
            AddLocalBranchDeleteCommands(localRefs, remoteLocalBranchNames, refCommands, result);
        }

        ApplyRefUpdates(repoPath, options, refCommands, result, cancellationToken);

        foreach (var remoteBranch in newlyCreatedBranches)
        {
            EnsureBranchTracksRemote(repoPath, remoteBranch, options, result, cancellationToken);
        }
    }

    private static bool BranchTracksRemote(LocalBranchState localBranch, RemoteBranchRef remoteBranch)
    {
        return string.Equals(localBranch.UpstreamShortName, remoteBranch.RemoteShortName, StringComparison.Ordinal)
            || string.Equals(localBranch.UpstreamShortName, $"remotes/{remoteBranch.RemoteShortName}", StringComparison.Ordinal);
    }

    private static List<RemoteBranchRef> GetRemoteBranches(Dictionary<string, string> remoteRefs)
    {
        var branches = new List<RemoteBranchRef>();
        const string prefix = "refs/remotes/";

        foreach (var kvp in remoteRefs.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var refName = kvp.Key;
            if (!refName.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = refName[prefix.Length..];
            var slashIndex = rest.IndexOf('/');
            if (slashIndex <= 0 || slashIndex == rest.Length - 1)
            {
                continue;
            }

            var remoteName = rest[..slashIndex];
            var branchName = rest[(slashIndex + 1)..];
            if (branchName.Equals("HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            var localBranchName = remoteName.Equals("origin", StringComparison.OrdinalIgnoreCase)
                ? branchName
                : $"{remoteName}/{branchName}";

            branches.Add(new RemoteBranchRef
            {
                RemoteName = remoteName,
                BranchName = branchName,
                LocalBranchName = localBranchName,
                RemoteShortName = $"{remoteName}/{branchName}",
                RemoteRefName = refName,
                Sha = kvp.Value
            });
        }

        return branches;
    }

    private void EnsureBranchTracksRemote(
        string repoPath,
        RemoteBranchRef remoteBranch,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        var upstreamRef = string.Equals(remoteBranch.LocalBranchName, remoteBranch.RemoteShortName, StringComparison.Ordinal)
            ? remoteBranch.RemoteRefName
            : remoteBranch.RemoteShortName;
        var (rcSet, outSet) = RunGit(
            repoPath,
            new[] { "branch", "--set-upstream-to", upstreamRef, remoteBranch.LocalBranchName },
            GitCommandCategory.BranchUpdate,
            options,
            result,
            cancellationToken);
        if (rcSet != 0)
        {
            result.Logs.Add(new LogItem
            {
                Text = $"Could not set upstream for current branch '{remoteBranch.LocalBranchName}' to '{remoteBranch.RemoteShortName}':\n{outSet}",
                IsWarning = true
            });
        }
    }

    private void FastForwardLocalBranch(string repoPath, string localRef, string oldSha, string newSha, GitPullerOptions options, RepoResult result, CancellationToken cancellationToken)
    {
        var (rc, output) = RunGit(repoPath, $"update-ref {localRef} {newSha} {oldSha}", GitCommandCategory.BranchUpdate, options, result, cancellationToken);
        if (rc != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem
            {
                Text = $"Could not fast-forward {localRef} to {newSha}:\n{output}",
                IsError = true
            });
        }
    }

    private void ApplyRefUpdates(string repoPath, GitPullerOptions options, List<string> commands, RepoResult result, CancellationToken cancellationToken)
    {
        if (commands.Count == 0)
        {
            return;
        }

        var input = string.Join("\n", commands) + "\n";
        var (rc, output) = RunGitWithInput(repoPath, new[] { "update-ref", "--stdin" }, input, GitCommandCategory.BranchUpdate, options, result, cancellationToken);
        if (rc != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Batch update-ref failed:\n{output}", IsError = true });
        }
    }

    private static void AddLocalBranchDeleteCommands(
        LocalRefsSnapshot localRefs,
        HashSet<string> remoteLocalBranchNames,
        List<string> commands,
        RepoResult result)
    {
        foreach (var localBranch in localRefs.Branches.Values.OrderBy(branch => branch.FullRefName, StringComparer.Ordinal))
        {
            if (remoteLocalBranchNames.Contains(localBranch.BranchName)
                || localBranch.IsCurrent
                || !IsSafeRefName(localBranch.BranchName))
            {
                continue;
            }

            commands.Add($"delete {localBranch.FullRefName}");
            result.Logs.Add(new LogItem
            {
                Text = $"Queued deletion for local-only branch '{localBranch.BranchName}' because no matching remote branch exists."
            });
        }
    }

    private static bool IsSafeRefName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName))
        {
            return false;
        }

        if (branchName.StartsWith("/", StringComparison.Ordinal)
            || branchName.EndsWith("/", StringComparison.Ordinal)
            || branchName.Contains("..", StringComparison.Ordinal)
            || branchName.Contains("@{", StringComparison.Ordinal)
            || branchName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !branchName.Any(ch => char.IsWhiteSpace(ch) || ch == '\\' || ch == '~' || ch == '^' || ch == ':' || ch == '?' || ch == '*' || ch == '[');
    }

    private void TrySyncWorkingTree(string repoPath, GitPullerOptions options, RepoResult result, CancellationToken cancellationToken)
    {
        if (options.ForceSync)
        {
            var (rcHead, outHead) = RunGit(repoPath, "symbolic-ref -q --short refs/remotes/origin/HEAD", GitCommandCategory.Worktree, options, result, cancellationToken);
            if (rcHead != 0 || string.IsNullOrWhiteSpace(outHead))
            {
                result.Failed = true;
                result.Logs.Add(new LogItem { Text = "Could not determine origin/HEAD; force sync failed.", IsError = true });
                return;
            }

            var remoteRef = outHead.Trim();
            var branchName = remoteRef.StartsWith("origin/", StringComparison.OrdinalIgnoreCase)
                ? remoteRef["origin/".Length..]
                : remoteRef;

            var (rcCheckout, outCheckout) = RunGit(repoPath, new[] { "checkout", "-f", "-B", branchName, remoteRef }, GitCommandCategory.Worktree, options, result, cancellationToken);
            if (rcCheckout != 0)
            {
                result.Failed = true;
                result.Logs.Add(new LogItem { Text = $"Force sync checkout failed:\n{outCheckout}", IsError = true });
                return;
            }

            var (rcReset, outReset) = RunGit(repoPath, new[] { "reset", "--hard", remoteRef }, GitCommandCategory.Worktree, options, result, cancellationToken);
            if (rcReset != 0)
            {
                result.Failed = true;
                result.Logs.Add(new LogItem { Text = $"Force sync reset failed:\n{outReset}", IsError = true });
                return;
            }

            if (options.CleanUntracked)
            {
                var (rcClean, outClean) = RunGit(repoPath, new[] { "clean", "-fdx" }, GitCommandCategory.Worktree, options, result, cancellationToken);
                if (rcClean != 0)
                {
                    result.Logs.Add(new LogItem { Text = $"git clean failed:\n{outClean}", IsWarning = true });
                }
            }

            return;
        }

        var (rcPull, outPull) = RunGitWithSshToHttpsFallback(repoPath, "pull --ff-only --recurse-submodules=no", GitCommandCategory.Worktree, options, result, cancellationToken);
        if (rcPull != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Pull (ff-only) failed:\n{outPull}", IsError = true });
        }
    }

    private void ProcessSubmodulesIfConfigured(
        string repoPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(repoPath, ".gitmodules")))
        {
            return;
        }

        var postUpdateStatus = TryUpdateSubmodules(repoPath, options, result, cancellationToken);
        ReportUninitializedSubmodules(repoPath, options, result, cancellationToken, postUpdateStatus);
    }

    private void ReportUninitializedSubmodules(
        string repoPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken,
        string? knownStatusOutput = null)
    {
        var (rc, output) = knownStatusOutput is null
            ? RunGit(repoPath, "submodule status --recursive", GitCommandCategory.SubmoduleStatus, options, result, cancellationToken)
            : (0, knownStatusOutput);
        if (rc != 0)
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

    private string? TryUpdateSubmodules(string repoPath, GitPullerOptions options, RepoResult result, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(repoPath, ".gitmodules")))
        {
            return null;
        }

        var (rcSync, outSync) = RunGit(repoPath, "submodule sync --recursive", GitCommandCategory.SubmoduleSync, options, result, cancellationToken);
        if (rcSync != 0)
        {
            result.Logs.Add(new LogItem { Text = $"Submodule sync failed:\n{outSync}", IsWarning = true });
        }

        var args = options.InitMissingSubmodules
            ? "submodule update --init --recursive"
            : "submodule update --recursive";

        if (options.ForceSync)
        {
            args += " --force";
        }

        var (rcSubmodule, outSubmodule) = RunGitWithSshToHttpsFallback(repoPath, args, GitCommandCategory.SubmoduleUpdate, options, result, cancellationToken);
        if (rcSubmodule != 0)
        {
            result.Failed = true;
            result.Logs.Add(new LogItem { Text = $"Submodule update failed:\n{outSubmodule}", IsError = true });
            return null;
        }

        return TryFetchSubmoduleRemotes(repoPath, options, result, cancellationToken);
    }

    private string? TryFetchSubmoduleRemotes(string repoPath, GitPullerOptions options, RepoResult result, CancellationToken cancellationToken)
    {
        var (rc, output) = RunGit(repoPath, "submodule status --recursive", GitCommandCategory.SubmoduleStatus, options, result, cancellationToken);
        if (rc != 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            return output;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SubmoduleStatusEntry.TryParse(line, out var entry) || entry.IsUninitialized)
            {
                continue;
            }

            var relativePath = entry.Path;
            if (!seen.Add(relativePath))
            {
                continue;
            }

            var subPath = Path.Combine(repoPath, relativePath);
            if (!Directory.Exists(subPath))
            {
                continue;
            }

            using var submoduleLease = TryAcquireRepoMutex(subPath, options, result);
            if (submoduleLease == null)
            {
                continue;
            }

            TryCleanupStaleGitLocks(subPath, options, result);

            var (rcFetch, outFetch) = RunFetchWithRetryPolicy(
                subPath,
                "fetch --all --prune --prune-tags --tags --force --recurse-submodules=no",
                GitCommandCategory.SubmoduleFetch,
                options,
                result,
                cancellationToken);
            if (rcFetch != 0)
            {
                result.Logs.Add(new LogItem { Text = $"Submodule fetch failed ({relativePath}):\n{outFetch}", IsWarning = true });
            }

            if (options.ForceSync && options.CleanUntracked)
            {
                var (rcClean, outClean) = RunGit(subPath, new[] { "clean", "-fdx" }, GitCommandCategory.Worktree, options, result, cancellationToken);
                if (rcClean != 0)
                {
                    result.Logs.Add(new LogItem { Text = $"Submodule clean failed ({relativePath}):\n{outClean}", IsWarning = true });
                }
            }
        }

        return output;
    }

    private void ProcessCommitDeltas(
        string repoPath,
        IReadOnlyDictionary<string, string> beforeRefs,
        IReadOnlyDictionary<string, string> afterRefs,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = CommitDeltaPlanner.Create(beforeRefs, afterRefs);
        var seenCommits = new HashSet<string>(StringComparer.Ordinal);
        CommitDeltaBatchParseResult? parsedNewRefBatch = null;

        if (plan.NewRefBatch != null)
        {
            var command = CommitDeltaPlanner.BuildNewRefBatchCommand(plan.NewRefBatch);
            var (rcBatch, batchOutput) = RunGitWithInput(
                repoPath,
                command.Arguments,
                command.StandardInput,
                GitCommandCategory.CommitLog,
                options,
                result,
                cancellationToken);
            if (rcBatch == 0)
            {
                var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(batchOutput, plan.NewRefBatch);
                if (parsed.Succeeded)
                {
                    parsedNewRefBatch = parsed;
                }
            }
        }

        foreach (var entry in plan.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Kind == CommitDeltaEntryKind.NewRefTip)
            {
                if (parsedNewRefBatch != null)
                {
                    if (CommitDeltaPlanner.TryRenderNewRefEntry(
                        entry,
                        parsedNewRefBatch,
                        seenCommits,
                        out var displayLine))
                    {
                        AddCommit(result, displayLine!);
                    }

                    continue;
                }

                var (rcLog, logOutput) = RunGit(
                    repoPath,
                    $"log -1 --format=\"%h %s (%an)\" {entry.NewSha}",
                    GitCommandCategory.CommitLog,
                    options,
                    result,
                    cancellationToken);
                if (rcLog == 0 && !string.IsNullOrWhiteSpace(logOutput))
                {
                    ParseAndAddCommits(result, logOutput, seenCommits);
                }

                continue;
            }

            var (rcRange, rangeOutput) = RunGit(
                repoPath,
                $"log --format=\"%h %s (%an)\" {entry.OldSha}..{entry.NewSha}",
                GitCommandCategory.CommitLog,
                options,
                result,
                cancellationToken);
            if (rcRange == 0 && !string.IsNullOrWhiteSpace(rangeOutput))
            {
                ParseAndAddCommits(result, rangeOutput, seenCommits);
            }
        }
    }

    private static void ParseAndAddCommits(RepoResult result, string logOutput, HashSet<string> seenCommits)
    {
        foreach (var line in logOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (CommitDeltaPlanner.TryAddDisplayLineWithCurrentDedup(line, seenCommits, out var displayLine))
            {
                AddCommit(result, displayLine!);
            }
        }
    }

    private static void AddCommit(RepoResult result, string displayLine)
    {
        result.NewCommitsCount++;
        result.Logs.Add(new LogItem { Text = displayLine, IsCommit = true });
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

        var localRefs = ReadLocalRefsSnapshot(repoPath, options, result, cancellationToken);
        if (!localRefs.Succeeded)
        {
            result.Logs.Add(new LogItem
            {
                Text = $"Could not snapshot local branches; local branch sync will be skipped.\n{localRefs.Output}",
                IsWarning = true
            });
            return;
        }

        TrySyncLocalBranches(repoPath, remoteRefs.Refs, localRefs, options, result, cancellationToken);
    }

    private LocalRefsSnapshot ReadLocalRefsSnapshot(
        string repoPath,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        var (rc, output) = RunGit(
            repoPath,
            [
                "for-each-ref",
                "--format=%(refname)%00%(objectname)%00%(upstream:short)%00%(HEAD)",
                "refs/heads"
            ],
            GitCommandCategory.RefSnapshot,
            options,
            result,
            cancellationToken);

        if (rc != 0 || !LocalRefsSnapshot.TryParse(output, out var snapshot))
        {
            return LocalRefsSnapshot.Failed(output);
        }

        return snapshot;
    }

    private RemoteRefsSnapshot ReadRemoteRefsSnapshot(
        string repoPath,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken)
    {
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        var (rc, output) = RunGit(repoPath, "for-each-ref --format=\"%(refname) %(objectname)\" refs/remotes", GitCommandCategory.RefSnapshot, options, result, cancellationToken);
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

    private (int rc, string output) RunGit(
        string cwd,
        string args,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken)
    {
        return RunGit(
            cwd,
            args,
            category,
            options,
            result,
            cancellationToken,
            new GitCommandLogicalOperation());
    }

    private (int rc, string output) RunGit(
        string cwd,
        string args,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken,
        GitCommandLogicalOperation logicalOperation)
    {
        (int rc, string output) lastResult = (-1, string.Empty);

        for (var attempt = 0; attempt < MaxGitLockAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = GitCommandRequest.Raw(
                cwd,
                args,
                options.GitTimeoutMilliseconds,
                category,
                logicalOperation.Id,
                GitCommandIds.CreateCommandAttemptId(),
                logicalOperation.NextAttemptNumber(),
                cancellationToken);
            lastResult = ExecuteAndRecord(request, result);
            if (lastResult.rc == 0 || !LooksLikeGitLockFailure(lastResult.output) || attempt == MaxGitLockAttempts - 1)
            {
                return lastResult;
            }

            TryCleanupStaleGitLocks(cwd, options, result, removeRecentUnusedLocks: true);
            WaitBeforeRetry(GitLockRetryDelayMs * (attempt + 1), cancellationToken);
        }

        return lastResult;
    }

    private (int rc, string output) RunGit(
        string cwd,
        IReadOnlyList<string> args,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken)
    {
        return RunGitWithInput(cwd, args, stdin: null, category, options, result, cancellationToken);
    }

    private (int rc, string output) RunGitWithInput(
        string cwd,
        IReadOnlyList<string> args,
        string? stdin,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken)
    {
        (int rc, string output) lastResult = (-1, string.Empty);
        var logicalOperationId = GitCommandIds.CreateLogicalOperationId();

        for (var attempt = 0; attempt < MaxGitLockAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = GitCommandRequest.Structured(
                cwd,
                args,
                stdin,
                options.GitTimeoutMilliseconds,
                category,
                logicalOperationId,
                GitCommandIds.CreateCommandAttemptId(),
                attempt + 1,
                cancellationToken);
            lastResult = ExecuteAndRecord(request, result);
            if (lastResult.rc == 0 || !LooksLikeGitLockFailure(lastResult.output) || attempt == MaxGitLockAttempts - 1)
            {
                return lastResult;
            }

            TryCleanupStaleGitLocks(cwd, options, result, removeRecentUnusedLocks: true);
            WaitBeforeRetry(GitLockRetryDelayMs * (attempt + 1), cancellationToken);
        }

        return lastResult;
    }

    private (int rc, string output) ExecuteAndRecord(GitCommandRequest request, RepoResult? result)
    {
        var executionResult = ExecuteAndRecordResult(request, result);
        var output = request.Category == GitCommandCategory.SubmoduleStatus
            && executionResult.ExitCode == 0
            && !string.IsNullOrEmpty(executionResult.StandardOutput)
                ? executionResult.StandardOutput.TrimEnd('\r', '\n')
                : executionResult.Output;
        return (executionResult.ExitCode, output);
    }

    private GitCommandExecutionResult ExecuteAndRecordResult(GitCommandRequest request, RepoResult? result)
    {
        try
        {
            var executionResult = commandExecutor.Execute(request);
            RecordOperation(result, request, executionResult);
            return executionResult;
        }
        catch (GitCommandExecutionCanceledException ex)
        {
            RecordOperation(result, request, ex.ExecutionResult);
            throw;
        }
    }

    private static void RecordOperation(RepoResult? result, GitCommandRequest request, GitCommandExecutionResult executionResult)
    {
        if (result == null)
        {
            return;
        }

        result.Operations.Add(new RepoOperation
        {
            Command = request.CommandLabel,
            Category = request.Category.ToMetricName(),
            Purpose = request.Category.ToPurposeDescription(request.CommandLabel),
            WorkingDirectory = request.WorkingDirectory,
            StartedAt = executionResult.StartedAt,
            Elapsed = executionResult.Elapsed,
            ExitCode = executionResult.ExitCode,
            TimedOut = executionResult.TimedOut
        });
    }

    private (int rc, string output) RunFetchWithRetryPolicy(
        string cwd,
        string args,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken)
    {
        var logicalOperation = new GitCommandLogicalOperation();
        var selectedArguments = args;
        var usingHttpsRewrite = false;
        (int rc, string output) lastResult = (-1, string.Empty);

        for (var attemptIndex = 0; attemptIndex < MaxFetchAppInvocations; attemptIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = GitCommandRequest.Raw(
                cwd,
                selectedArguments,
                options.GitTimeoutMilliseconds,
                category,
                logicalOperation.Id,
                GitCommandIds.CreateCommandAttemptId(),
                logicalOperation.NextAttemptNumber(),
                cancellationToken);
            var executionResult = ExecuteAndRecordResult(request, result);
            lastResult = (executionResult.ExitCode, executionResult.Output);
            if (executionResult.ExitCode == 0)
            {
                return lastResult;
            }

            var assessment = GitRetryPolicy.Assess(executionResult.Output, executionResult.TimedOut);
            if (executionResult.TimedOut)
            {
                TryCleanupStaleGitLocks(cwd, options, result, removeRecentUnusedLocks: true);
            }

            if (assessment.SshRewriteEligible && !usingHttpsRewrite)
            {
                var rewritePrefix = TryBuildSshToHttpsRewritePrefix(cwd, executionResult.Output);
                if (!string.IsNullOrWhiteSpace(rewritePrefix))
                {
                    selectedArguments = $"{rewritePrefix} {args}";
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
                TryCleanupStaleGitLocks(cwd, options, result, removeRecentUnusedLocks: true);
            }

            if (attemptIndex == MaxFetchAppInvocations - 1)
            {
                return lastResult;
            }

            fetchRetryBackoff(GitLockRetryDelayMs * (attemptIndex + 1), cancellationToken);
        }

        return lastResult;
    }

    private static string TryBuildSshToHttpsRewritePrefix(string cwd, string output)
    {
        var hosts = ExtractHostsFromText(output);
        if (hosts.Count == 0)
        {
            var configuredOrigin = GitRepositoryScanner.TryReadOriginRemoteUrlFromGitConfig(cwd);
            if (!string.IsNullOrWhiteSpace(configuredOrigin))
            {
                hosts.UnionWith(ExtractHostsFromText(configuredOrigin));
            }
        }

        if (hosts.Count == 0)
        {
            hosts.UnionWith(ExtractHostsFromGitmodules(cwd));
        }

        return BuildSshToHttpsRewritePrefix(hosts);
    }

    private (int rc, string output) RunGitWithSshToHttpsFallback(
        string cwd,
        string args,
        GitCommandCategory category,
        GitPullerOptions options,
        RepoResult? result,
        CancellationToken cancellationToken)
    {
        var logicalOperation = new GitCommandLogicalOperation();
        var (rc, output) = RunGit(cwd, args, category, options, result, cancellationToken, logicalOperation);
        if (rc == 0 || !LooksLikeSshAuthOrHostKeyFailure(output))
        {
            return (rc, output);
        }

        var hosts = ExtractHostsFromText(output);
        if (hosts.Count == 0)
        {
            var (rcRemotes, outRemotes) = RunGit(
                cwd,
                "remote -v",
                GitCommandCategory.MaintenanceFallback,
                options,
                result,
                cancellationToken,
                logicalOperation);
            if (rcRemotes == 0 && !string.IsNullOrWhiteSpace(outRemotes))
            {
                hosts = ExtractHostsFromText(outRemotes);
            }
        }

        if (hosts.Count == 0)
        {
            hosts = ExtractHostsFromGitmodules(cwd);
        }

        var rewritePrefix = BuildSshToHttpsRewritePrefix(hosts);
        if (string.IsNullOrWhiteSpace(rewritePrefix))
        {
            return (rc, output);
        }

        var (rcRetry, retryOutput) = RunGit(
            cwd,
            $"{rewritePrefix} {args}",
            category,
            options,
            result,
            cancellationToken,
            logicalOperation);
        if (rcRetry == 0)
        {
            return (rcRetry, retryOutput);
        }

        var combined = new StringBuilder();
        combined.AppendLine(output);
        combined.AppendLine();
        combined.AppendLine("--- retry with ssh->https rewrite ---");
        combined.AppendLine(retryOutput);
        return (rcRetry, combined.ToString().Trim());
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

    private static bool LooksLikeGitLockFailure(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        return output.IndexOf(".lock", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("cannot lock", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("could not lock", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("Unable to create", StringComparison.OrdinalIgnoreCase) >= 0
            || output.IndexOf("another git process seems to be running", StringComparison.OrdinalIgnoreCase) >= 0;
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

    private static HashSet<string> ExtractHostsFromGitmodules(string repoPath)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = Path.Combine(repoPath, ".gitmodules");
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

    private static void WaitBeforeRetry(int delayMilliseconds, CancellationToken cancellationToken)
    {
        if (delayMilliseconds <= 0)
        {
            return;
        }

        if (cancellationToken.WaitHandle.WaitOne(delayMilliseconds))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

}
