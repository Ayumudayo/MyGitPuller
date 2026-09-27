using GitPuller;

namespace GitPuller_WinUI.Services;

public interface IGitPullerSyncService
{
    string GetDefaultLibraryRoot();

    Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
        string libraryRoot,
        CancellationToken cancellationToken);

    Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
        string libraryRoot,
        RepositoryInventoryFreshness freshness,
        CancellationToken cancellationToken)
    {
        return LoadLibraryAsync(libraryRoot, cancellationToken);
    }

    bool TryActivateLibrary(GitPullerLibraryLoadResult loadResult)
    {
        return true;
    }

    void DiscardLibraryCandidate(GitPullerLibraryLoadResult loadResult)
    {
    }

    Task<GitPullerRunResult> RunAllAsync(
        GitPullerRunRequest request,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken);

    void FinalizeRunReport(
        GitPullerRunResult runResult,
        GitPullerProgressMetrics progressMetrics)
    {
    }

    Task<RepoResult> RetryRepositoryAsync(
        GitPullerRunRequest previousRunRequest,
        string repoPath,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken);

    Task<GitPullerRunResult> RetryRepositoriesAsync(
        GitPullerRunRequest previousRunRequest,
        IReadOnlyCollection<string> repositoryPaths,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken);
}

public sealed record GitPullerLibraryLoadResult(
    string LibraryRoot,
    GitPullerOptions Options,
    RepositoryInventory Inventory,
    IReadOnlyList<RemovedRepositoryRecord> RemovedRepositories,
    IReadOnlyList<string> ConfiguredCategories,
    RepositoryInventoryStamp? InventoryStamp = null,
    RepositoryScanMetrics? ScanMetrics = null,
    RepositoryInventoryResolutionMetrics? InventoryResolutionMetrics = null)
{
    internal RepositoryScanMetrics? CandidateMetrics { get; init; }

    public GitPullerRunRequest CreateRunRequest()
    {
        return new GitPullerRunRequest(Options, Inventory)
        {
            ScanMetrics = InventoryResolutionMetrics?.Outcome == RepositoryInventoryResolutionOutcome.CacheHit
                ? null
                : ScanMetrics,
            InventoryResolutionMetrics = InventoryResolutionMetrics
        };
    }
}

public interface IGitPullerReportService
{
    GitPullerReportWriteResult WriteReports(
        string libraryRoot,
        GitPullerRunResult runResult,
        GitPullerOptions options,
        CancellationToken cancellationToken);

    bool FinalizeReports(
        GitPullerRunResult runResult,
        GitPullerProgressMetrics progressMetrics)
    {
        return false;
    }
}

public sealed class GitPullerReportService : IGitPullerReportService
{
    public GitPullerReportWriteResult WriteReports(
        string libraryRoot,
        GitPullerRunResult runResult,
        GitPullerOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return GitPullerReportWriter.WriteReports(libraryRoot, runResult, options);
    }

    public bool FinalizeReports(
        GitPullerRunResult runResult,
        GitPullerProgressMetrics progressMetrics)
    {
        return GitPullerReportWriter.FinalizeReports(runResult, progressMetrics);
    }
}

public interface IGitPullerRunner
{
    Task<GitPullerRunResult> RunAllAsync(
        GitPullerRunRequest request,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken);

    Task<RepoResult> RetryRepositoryAsync(
        GitPullerRunRequest previousRunRequest,
        string repoPath,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken);

    Task<GitPullerRunResult> RetryRepositoriesAsync(
        GitPullerRunRequest previousRunRequest,
        IReadOnlyCollection<string> repositoryPaths,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken);
}

public sealed class GitPullerRunnerAdapter : IGitPullerRunner
{
    private readonly GitPullerRunner inner;

    public GitPullerRunnerAdapter(GitPullerRunner inner)
    {
        this.inner = inner;
    }

    public Task<GitPullerRunResult> RunAllAsync(
        GitPullerRunRequest request,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        return inner.RunAllAsync(request, progress, cancellationToken);
    }

    public Task<RepoResult> RetryRepositoryAsync(
        GitPullerRunRequest previousRunRequest,
        string repoPath,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        return inner.RetryRepositoryAsync(previousRunRequest, repoPath, progress, cancellationToken);
    }

    public Task<GitPullerRunResult> RetryRepositoriesAsync(
        GitPullerRunRequest previousRunRequest,
        IReadOnlyCollection<string> repositoryPaths,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        return inner.RetryRepositoriesAsync(previousRunRequest, repositoryPaths, progress, cancellationToken);
    }
}

public sealed class CoreGitPullerSyncService : IGitPullerSyncService, IDisposable
{
    private const string PreferredDefaultLibraryRoot = @"E:\FF14\Repos\Remotes";
    private const string FallbackLibraryRoot = @"E:\FF14\Repos\MyRepos";

    private readonly LibraryConfigStore configStore;
    private readonly RepositoryInventoryCoordinator inventoryCoordinator;
    private readonly IGitPullerRunner runner;
    private readonly IGitPullerReportService reportService;
    private readonly Func<string, bool> directoryExists;
    private readonly string? defaultLibraryRoot;
    private RepositoryInventoryCoordinator? ownedInventoryCoordinator;

    public CoreGitPullerSyncService(
        RepositoryInventoryCoordinator inventoryCoordinator,
        GitRepositoryScanner? scanner = null,
        LibraryConfigStore? configStore = null,
        GitPullerRunner? runner = null,
        IGitPullerRunner? gitPullerRunner = null,
        IGitPullerReportService? reportService = null,
        Func<string, bool>? directoryExists = null,
        string? defaultLibraryRoot = null)
    {
        this.configStore = configStore ?? new LibraryConfigStore();
        this.inventoryCoordinator = inventoryCoordinator
            ?? throw new ArgumentNullException(nameof(inventoryCoordinator));
        this.runner = gitPullerRunner ?? new GitPullerRunnerAdapter(runner ?? new GitPullerRunner());
        this.reportService = reportService ?? new GitPullerReportService();
        this.directoryExists = directoryExists ?? Directory.Exists;
        this.defaultLibraryRoot = defaultLibraryRoot;
    }

    /// <summary>
    /// Creates a service with its own inventory coordinator for isolated tests and samples.
    /// Production composition should pass a coordinator shared with repository management.
    /// </summary>
    internal static CoreGitPullerSyncService CreateIsolated(
        GitRepositoryScanner? scanner = null,
        LibraryConfigStore? configStore = null,
        GitPullerRunner? runner = null,
        IGitPullerRunner? gitPullerRunner = null,
        IGitPullerReportService? reportService = null,
        Func<string, bool>? directoryExists = null,
        string? defaultLibraryRoot = null)
    {
        var inventoryCoordinator = new RepositoryInventoryCoordinator(scanner ?? new GitRepositoryScanner());
        var service = new CoreGitPullerSyncService(
            inventoryCoordinator,
            scanner,
            configStore,
            runner,
            gitPullerRunner,
            reportService,
            directoryExists,
            defaultLibraryRoot);
        service.ownedInventoryCoordinator = inventoryCoordinator;
        return service;
    }

    public void Dispose() => Interlocked.Exchange(ref ownedInventoryCoordinator, null)?.Dispose();

    public string GetDefaultLibraryRoot()
    {
        if (!string.IsNullOrWhiteSpace(defaultLibraryRoot))
        {
            return Path.GetFullPath(defaultLibraryRoot);
        }

        if (directoryExists(PreferredDefaultLibraryRoot))
        {
            return PreferredDefaultLibraryRoot;
        }

        if (directoryExists(FallbackLibraryRoot))
        {
            return FallbackLibraryRoot;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(userProfile)
            ? Environment.CurrentDirectory
            : userProfile;
    }

    public async Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
        string libraryRoot,
        CancellationToken cancellationToken)
    {
        return await LoadLibraryAsync(
            libraryRoot,
            RepositoryInventoryFreshness.PreferFresh,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
        string libraryRoot,
        RepositoryInventoryFreshness freshness,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);

        var config = await configStore.LoadAsync(libraryRoot, cancellationToken).ConfigureAwait(false);
        var candidate = await inventoryCoordinator.GetCandidateAsync(
            config,
            freshness,
            cancellationToken).ConfigureAwait(false);
        return new GitPullerLibraryLoadResult(
            config.LibraryRoot,
            config.DefaultOptions,
            candidate.Inventory,
            config.RemovedRepositories,
            config.Categories,
            candidate.Stamp,
            candidate.InventoryResolutionMetrics?.Outcome == RepositoryInventoryResolutionOutcome.CacheHit
                ? null
                : candidate.Metrics,
            candidate.InventoryResolutionMetrics)
        {
            CandidateMetrics = candidate.Metrics
        };
    }

    public bool TryActivateLibrary(GitPullerLibraryLoadResult loadResult)
    {
        ArgumentNullException.ThrowIfNull(loadResult);
        return TryCreateCandidate(loadResult, out var candidate)
            && inventoryCoordinator.TryActivate(candidate);
    }

    public void DiscardLibraryCandidate(GitPullerLibraryLoadResult loadResult)
    {
        ArgumentNullException.ThrowIfNull(loadResult);
        if (TryCreateCandidate(loadResult, out var candidate))
        {
            inventoryCoordinator.DiscardCandidate(candidate);
        }
    }

    private static bool TryCreateCandidate(
        GitPullerLibraryLoadResult loadResult,
        out RepositoryInventoryCandidate candidate)
    {
        var metrics = loadResult.CandidateMetrics ?? loadResult.ScanMetrics;
        if (loadResult.InventoryStamp is not { } stamp || metrics is null)
        {
            candidate = null!;
            return false;
        }

        candidate = new RepositoryInventoryCandidate(loadResult.Inventory, metrics, stamp)
        {
            InventoryResolutionMetrics = loadResult.InventoryResolutionMetrics
        };
        return true;
    }

    public async Task<GitPullerRunResult> RunAllAsync(
        GitPullerRunRequest request,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        var progressProxy = progress is null
            ? null
            : new RunCompletedDeferringProgress(progress);
        var runResult = await runner.RunAllAsync(request, progressProxy, cancellationToken).ConfigureAwait(false);
        var resolutionMetrics = runResult.InventoryResolutionMetrics ?? request.InventoryResolutionMetrics;
        var scanMetrics = runResult.ScanMetrics;
        if (resolutionMetrics?.Outcome == RepositoryInventoryResolutionOutcome.CacheHit)
        {
            scanMetrics = null;
        }
        else if (scanMetrics is null && request.ScanMetrics is not null)
        {
            scanMetrics = request.ScanMetrics;
        }

        if (!ReferenceEquals(scanMetrics, runResult.ScanMetrics)
            || !ReferenceEquals(resolutionMetrics, runResult.InventoryResolutionMetrics))
        {
            runResult = CopyWithInventoryMetrics(runResult, scanMetrics, resolutionMetrics);
        }

        GitPullerReportWriteResult? reportResult = null;
        string? warningMessage = null;
        try
        {
            reportResult = reportService.WriteReports(request.Inventory.LibraryRoot, runResult, request.Options, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            warningMessage = $"Report writing failed: {ex.Message}";
        }

        var completedResult = new GitPullerRunResult
        {
            RepositoryResults = runResult.RepositoryResults,
            StartedAt = runResult.StartedAt,
            CompletedAt = runResult.CompletedAt,
            Elapsed = runResult.Elapsed,
            ErrorMessage = runResult.ErrorMessage,
            WarningMessage = CombineWarningMessages(runResult.WarningMessage, warningMessage),
            LatestReportPath = reportResult?.LatestReportPath ?? runResult.LatestReportPath,
            RunReportPath = reportResult?.RunReportPath ?? runResult.RunReportPath,
            ScanMetrics = runResult.ScanMetrics,
            InventoryResolutionMetrics = runResult.InventoryResolutionMetrics
        };

        progress?.Report(GitPullerProgressEvent.RunCompleted(completedResult));
        return completedResult;
    }

    public void FinalizeRunReport(
        GitPullerRunResult runResult,
        GitPullerProgressMetrics progressMetrics)
    {
        ArgumentNullException.ThrowIfNull(runResult);
        ArgumentNullException.ThrowIfNull(progressMetrics);
        reportService.FinalizeReports(runResult, progressMetrics);
    }

    private static string? CombineWarningMessages(params string?[] warnings)
    {
        var activeWarnings = warnings
            .Where(warning => !string.IsNullOrWhiteSpace(warning))
            .Select(warning => warning!.Trim())
            .ToArray();
        return activeWarnings.Length == 0
            ? null
            : string.Join(" ", activeWarnings);
    }

    private static GitPullerRunResult CopyWithInventoryMetrics(
        GitPullerRunResult runResult,
        RepositoryScanMetrics? scanMetrics,
        RepositoryInventoryResolutionMetrics? resolutionMetrics)
    {
        return new GitPullerRunResult
        {
            RepositoryResults = runResult.RepositoryResults,
            StartedAt = runResult.StartedAt,
            CompletedAt = runResult.CompletedAt,
            Elapsed = runResult.Elapsed,
            WasCanceled = runResult.WasCanceled,
            ErrorMessage = runResult.ErrorMessage,
            WarningMessage = runResult.WarningMessage,
            LatestReportPath = runResult.LatestReportPath,
            RunReportPath = runResult.RunReportPath,
            ScanMetrics = scanMetrics,
            InventoryResolutionMetrics = resolutionMetrics
        };
    }

    public Task<RepoResult> RetryRepositoryAsync(
        GitPullerRunRequest previousRunRequest,
        string repoPath,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        return runner.RetryRepositoryAsync(previousRunRequest, repoPath, progress, cancellationToken);
    }

    public Task<GitPullerRunResult> RetryRepositoriesAsync(
        GitPullerRunRequest previousRunRequest,
        IReadOnlyCollection<string> repositoryPaths,
        IProgress<GitPullerProgressEvent>? progress,
        CancellationToken cancellationToken)
    {
        return runner.RetryRepositoriesAsync(previousRunRequest, repositoryPaths, progress, cancellationToken);
    }
}

internal sealed class RunCompletedDeferringProgress : IProgress<GitPullerProgressEvent>
{
    private readonly IProgress<GitPullerProgressEvent> inner;

    public RunCompletedDeferringProgress(IProgress<GitPullerProgressEvent> inner)
    {
        this.inner = inner;
    }

    public void Report(GitPullerProgressEvent value)
    {
        if (value.Kind != GitPullerProgressEventKind.RunCompleted)
        {
            inner.Report(value);
        }
    }
}
