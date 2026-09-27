using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.Tests;

public sealed class GitPullerInventoryMetricsTests
{
    [Fact]
    public async Task LoadLibraryAsync_CacheHitOmitsCurrentRunMetricsButPreservesResolution()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gitpuller-inventory-resolution-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        using var coordinator = new RepositoryInventoryCoordinator();
        using var syncService = new CoreGitPullerSyncService(
            coordinator,
            configStore: new LibraryConfigStore(),
            directoryExists: _ => true,
            defaultLibraryRoot: root);

        try
        {
            var first = await syncService.LoadLibraryAsync(root, CancellationToken.None);
            var cached = await syncService.LoadLibraryAsync(root, CancellationToken.None);

            Assert.NotNull(first.ScanMetrics);
            Assert.Null(cached.ScanMetrics);
            Assert.NotNull(cached.CandidateMetrics);
            Assert.Equal("winui-memory-cache", cached.CandidateMetrics.InventorySource);
            Assert.Equal(RepositoryInventoryResolutionOutcome.CacheHit, cached.InventoryResolutionMetrics?.Outcome);
            Assert.True(syncService.TryActivateLibrary(cached));
            var request = cached.CreateRunRequest();
            Assert.Null(request.ScanMetrics);
            Assert.Equal(RepositoryInventoryResolutionOutcome.CacheHit, request.InventoryResolutionMetrics?.Outcome);
        }
        finally
        {
            coordinator.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LibraryLoadResult_CreateRunRequest_PreservesScanMetricsFromInventoryCandidate()
    {
        var metrics = new RepositoryScanMetrics
        {
            InventorySource = "winui-memory-cache",
            TotalElapsed = TimeSpan.FromMilliseconds(420),
            RepositoriesFound = 2
        };
        var loadResult = new GitPullerLibraryLoadResult(
            "test-library",
            new GitPullerOptions(),
            new RepositoryInventory("test-library", []),
            [],
            [],
            new RepositoryInventoryStamp("test-library", 4, 9),
            metrics);

        var request = loadResult.CreateRunRequest();

        Assert.Same(metrics, request.ScanMetrics);
    }

    [Fact]
    public void LibraryLoadResult_CreateRunRequest_PreservesInventoryResolution()
    {
        var resolution = new RepositoryInventoryResolutionMetrics(RepositoryInventoryResolutionOutcome.JoinedInFlightScan);
        var loadResult = new GitPullerLibraryLoadResult(
            "test-library",
            new GitPullerOptions(),
            new RepositoryInventory("test-library", []),
            [],
            [],
            new RepositoryInventoryStamp("test-library", 4, 9),
            new RepositoryScanMetrics { TotalElapsed = TimeSpan.FromSeconds(5) },
            resolution);

        var request = loadResult.CreateRunRequest();

        Assert.Same(resolution, request.InventoryResolutionMetrics);
        Assert.Equal(1, request.InventoryResolutionMetrics?.CacheMissCount);
        Assert.Equal(1, request.InventoryResolutionMetrics?.JoinedInFlightScanCount);
    }

    [Fact]
    public void LibraryLoadResult_CreateRunRequest_OmitsOldScanMetricsForCacheHit()
    {
        var resolution = new RepositoryInventoryResolutionMetrics(RepositoryInventoryResolutionOutcome.CacheHit);
        var loadResult = new GitPullerLibraryLoadResult(
            "test-library",
            new GitPullerOptions(),
            new RepositoryInventory("test-library", []),
            [],
            [],
            new RepositoryInventoryStamp("test-library", 4, 9),
            new RepositoryScanMetrics { TotalElapsed = TimeSpan.FromSeconds(5) },
            resolution);

        var request = loadResult.CreateRunRequest();

        Assert.Null(request.ScanMetrics);
        Assert.Same(resolution, request.InventoryResolutionMetrics);
    }

    [Fact]
    public async Task RunAllAsync_AppliesFallbackScanMetricsBeforeWritingReport()
    {
        var metrics = new RepositoryScanMetrics
        {
            InventorySource = "winui-full-scan",
            RepositoriesFound = 1
        };
        var reportService = new CapturingReportService();
        using var syncService = CoreGitPullerSyncService.CreateIsolated(
            gitPullerRunner: new StaticRunner(new GitPullerRunResult()),
            reportService: reportService);
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(Path.GetTempPath(), []))
        {
            ScanMetrics = metrics
        };

        var result = await syncService.RunAllAsync(request, progress: null, CancellationToken.None);

        Assert.Same(metrics, reportService.RunResult?.ScanMetrics);
        Assert.Same(metrics, result.ScanMetrics);
    }

    [Fact]
    public async Task RunAllAsync_DoesNotReportStaleScanMetricsForCacheHit()
    {
        var staleMetrics = new RepositoryScanMetrics
        {
            InventorySource = "winui-full-scan",
            TotalElapsed = TimeSpan.FromSeconds(19),
            RepositoriesFound = 3
        };
        var resolution = new RepositoryInventoryResolutionMetrics(RepositoryInventoryResolutionOutcome.CacheHit);
        var reportService = new CapturingReportService();
        using var syncService = CoreGitPullerSyncService.CreateIsolated(
            gitPullerRunner: new StaticRunner(new GitPullerRunResult
            {
                ScanMetrics = staleMetrics,
                InventoryResolutionMetrics = resolution
            }),
            reportService: reportService);
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(Path.GetTempPath(), []))
        {
            ScanMetrics = staleMetrics,
            InventoryResolutionMetrics = resolution
        };

        var result = await syncService.RunAllAsync(request, progress: null, CancellationToken.None);

        Assert.Null(reportService.RunResult?.ScanMetrics);
        Assert.Same(resolution, reportService.RunResult?.InventoryResolutionMetrics);
        Assert.Null(result.ScanMetrics);
        Assert.Same(resolution, result.InventoryResolutionMetrics);
    }

    private sealed class StaticRunner(GitPullerRunResult result) : IGitPullerRunner
    {
        public Task<GitPullerRunResult> RunAllAsync(
            GitPullerRunRequest request,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken) => Task.FromResult(result);

        public Task<RepoResult> RetryRepositoryAsync(
            GitPullerRunRequest previousRunRequest,
            string repoPath,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<GitPullerRunResult> RetryRepositoriesAsync(
            GitPullerRunRequest previousRunRequest,
            IReadOnlyCollection<string> repositoryPaths,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CapturingReportService : IGitPullerReportService
    {
        public GitPullerRunResult? RunResult { get; private set; }

        public GitPullerReportWriteResult WriteReports(
            string libraryRoot,
            GitPullerRunResult runResult,
            GitPullerOptions options,
            CancellationToken cancellationToken)
        {
            RunResult = runResult;
            return new GitPullerReportWriteResult("run-report.md", "latest-report.md", string.Empty);
        }
    }
}
