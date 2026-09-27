using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.Tests;

public sealed class GitPullerInventoryMetricsTests
{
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
