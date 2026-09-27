using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class RepositoryScanMetricsReportingTests
{
    [Fact]
    public async Task RunAllAsync_CarriesInventoryScanMetricsIntoRunResult()
    {
        var metrics = new RepositoryScanMetrics
        {
            InventorySource = "strict-full-scan",
            DirectoryDiscoveryElapsed = TimeSpan.FromMilliseconds(125),
            MetadataReadElapsed = TimeSpan.FromMilliseconds(75),
            TotalElapsed = TimeSpan.FromMilliseconds(200),
            RepositoriesFound = 3
        };
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(Path.GetTempPath(), []))
        {
            ScanMetrics = metrics,
            InventoryResolutionMetrics = new RepositoryInventoryResolutionMetrics(RepositoryInventoryResolutionOutcome.ScanStarted)
        };

        var result = await new GitPullerRunner().RunAllAsync(
            request,
            progress: null,
            CancellationToken.None);

        Assert.Same(metrics, result.ScanMetrics);
        Assert.Equal(RepositoryInventoryResolutionOutcome.ScanStarted, result.InventoryResolutionMetrics?.Outcome);
    }

    [Fact]
    public async Task RetryRepositoriesAsync_CarriesOriginalInventoryScanMetrics()
    {
        var metrics = new RepositoryScanMetrics { InventorySource = "winui-memory-cache" };
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(Path.GetTempPath(), []))
        {
            ScanMetrics = metrics
        };

        var result = await new GitPullerRunner().RetryRepositoriesAsync(
            request,
            Array.Empty<string>(),
            progress: null,
            CancellationToken.None);

        Assert.Empty(result.RepositoryResults);
        Assert.Same(metrics, result.ScanMetrics);
    }

    [Fact]
    public void BuildReport_IncludesCompactPathFreeInventoryMetricsByDefault()
    {
        const string privatePath = @"C:\private\library\repo";
        var result = new GitPullerRunResult
        {
            ScanMetrics = new RepositoryScanMetrics
            {
                InventorySource = "winui-memory-cache",
                DirectoryDiscoveryElapsed = TimeSpan.FromMilliseconds(1234),
                MetadataReadElapsed = TimeSpan.FromMilliseconds(250),
                TotalElapsed = TimeSpan.FromMilliseconds(1484),
                DirectoriesVisited = 12,
                EntriesVisited = 34,
                DirectoriesSkippedByBuiltInPolicy = 5,
                DirectoriesSkippedByExplicitPolicy = 2,
                DirectoryErrorCount = 1,
                RepositoriesFound = 7,
                ConfigurationFilesRead = 4,
                ConfigurationBytesRead = 8192,
                GitFallbackAttempts = 3,
                GitFallbackTimeouts = 1,
                Warnings = [new RepositoryScanWarning(privatePath, "IOException", privatePath)]
            }
        };

        var report = GitPullerReportWriter.BuildReport(result, new GitPullerOptions());
        var sectionStart = report.IndexOf("## Repository Inventory Scan", StringComparison.Ordinal);
        Assert.True(sectionStart >= 0);
        var sectionEnd = report.IndexOf("## Repository Result Notes", sectionStart, StringComparison.Ordinal);

        Assert.True(sectionEnd > sectionStart);
        var section = report[sectionStart..sectionEnd];
        Assert.Contains("- Source: winui-memory-cache", section, StringComparison.Ordinal);
        Assert.Contains("- Directory Discovery: 1.234s", section, StringComparison.Ordinal);
        Assert.Contains("- Metadata Read: 0.250s", section, StringComparison.Ordinal);
        Assert.Contains("- Total Scan: 1.484s", section, StringComparison.Ordinal);
        Assert.Contains("- Directories Visited: 12", section, StringComparison.Ordinal);
        Assert.Contains("- Entries Visited: 34", section, StringComparison.Ordinal);
        Assert.Contains("- Directories Skipped: built-in=5; configured=2", section, StringComparison.Ordinal);
        Assert.Contains("- Directory Errors: 1", section, StringComparison.Ordinal);
        Assert.Contains("- Repositories Found: 7", section, StringComparison.Ordinal);
        Assert.Contains("- Configuration Files Read: 4 (8192 bytes)", section, StringComparison.Ordinal);
        Assert.Contains("- Git Fallback Attempts: 3 (timeouts=1)", section, StringComparison.Ordinal);
        Assert.DoesNotContain(privatePath, section, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildReport_RedactsUnrecognizedInventorySource()
    {
        const string privatePath = @"C:\private\library";
        var report = GitPullerReportWriter.BuildReport(
            new GitPullerRunResult
            {
                ScanMetrics = new RepositoryScanMetrics { InventorySource = privatePath }
            },
            new GitPullerOptions());

        var sectionStart = report.IndexOf("## Repository Inventory Scan", StringComparison.Ordinal);
        Assert.True(sectionStart >= 0);
        var sectionEnd = report.IndexOf("## Repository Result Notes", sectionStart, StringComparison.Ordinal);
        Assert.True(sectionEnd > sectionStart);
        var section = report[sectionStart..sectionEnd];

        Assert.Contains("- Source: other", section, StringComparison.Ordinal);
        Assert.DoesNotContain(privatePath, section, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildReport_ReportsCacheHitAndOmitsPriorScanMetrics()
    {
        var report = GitPullerReportWriter.BuildReport(
            new GitPullerRunResult
            {
                InventoryResolutionMetrics = new RepositoryInventoryResolutionMetrics(RepositoryInventoryResolutionOutcome.CacheHit),
                ScanMetrics = new RepositoryScanMetrics
                {
                    InventorySource = "winui-full-scan",
                    TotalElapsed = TimeSpan.FromSeconds(19),
                    RepositoriesFound = 3
                }
            },
            new GitPullerOptions());

        Assert.Contains("## Repository Inventory Resolution", report, StringComparison.Ordinal);
        Assert.Contains("- Outcome: cache hit", report, StringComparison.Ordinal);
        Assert.Contains("- Cache Hits: 1", report, StringComparison.Ordinal);
        Assert.Contains("- Cache Misses: 0", report, StringComparison.Ordinal);
        Assert.Contains("- Joined In-Flight Scans: 0", report, StringComparison.Ordinal);
        Assert.DoesNotContain("## Repository Inventory Scan", report, StringComparison.Ordinal);
        Assert.DoesNotContain("19.000s", report, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildReport_ReportsJoinedScanAsMissAndJoinedScan()
    {
        var report = GitPullerReportWriter.BuildReport(
            new GitPullerRunResult
            {
                InventoryResolutionMetrics = new RepositoryInventoryResolutionMetrics(RepositoryInventoryResolutionOutcome.JoinedInFlightScan),
                ScanMetrics = new RepositoryScanMetrics
                {
                    InventorySource = "winui-full-scan",
                    TotalElapsed = TimeSpan.FromMilliseconds(250)
                }
            },
            new GitPullerOptions());

        Assert.Contains("- Outcome: joined in-flight scan", report, StringComparison.Ordinal);
        Assert.Contains("- Cache Hits: 0", report, StringComparison.Ordinal);
        Assert.Contains("- Cache Misses: 1", report, StringComparison.Ordinal);
        Assert.Contains("- Joined In-Flight Scans: 1", report, StringComparison.Ordinal);
        Assert.Contains("## Repository Inventory Scan", report, StringComparison.Ordinal);
        Assert.Contains("- Total Scan: 0.250s", report, StringComparison.Ordinal);
    }
}
