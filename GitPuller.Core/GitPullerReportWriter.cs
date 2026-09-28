using System.Text;

namespace GitPuller;

public sealed record GitPullerReportWriteResult(
    string RunReportPath,
    string LatestReportPath,
    string ReportText);

public static class GitPullerReportWriter
{
    public const string LatestReportFileName = "git_update_report.md";
    private static readonly object ReportWriteGate = new();

    private static readonly (RepositoryWorkflowPhase Phase, string Name)[] RepositoryWorkflowPhaseOrder =
    [
        (RepositoryWorkflowPhase.RemoteRefSnapshots, "Remote ref snapshots"),
        (RepositoryWorkflowPhase.FetchRetryWorkflow, "Fetch/retry workflow"),
        (RepositoryWorkflowPhase.CommitDeltaWorkflow, "Commit-delta workflow"),
        (RepositoryWorkflowPhase.LocalRefSnapshot, "Local-ref snapshot"),
        (RepositoryWorkflowPhase.BranchSynchronization, "Branch synchronization"),
        (RepositoryWorkflowPhase.WorktreeSynchronization, "Worktree synchronization"),
        (RepositoryWorkflowPhase.SubmoduleWorkflow, "Submodule workflow")
    ];

    public static GitPullerReportWriteResult WriteReports(
        string libraryRoot,
        GitPullerRunResult runResult,
        GitPullerOptions options,
        string? runId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(runResult);
        ArgumentNullException.ThrowIfNull(options);

        var normalizedRoot = Path.GetFullPath(libraryRoot);
        Directory.CreateDirectory(normalizedRoot);

        var resolvedRunId = GetRunId(runId);
        var reportPath = Path.Combine(normalizedRoot, $"git_update_report-{resolvedRunId}.md");
        var latestReportPath = Path.Combine(normalizedRoot, LatestReportFileName);
        var reportText = BuildReport(
            runResult,
            options,
            reportId: Path.GetFileNameWithoutExtension(reportPath));

        lock (ReportWriteGate)
        {
            File.WriteAllText(reportPath, reportText, Encoding.UTF8);
            File.WriteAllText(latestReportPath, reportText, Encoding.UTF8);
        }

        return new GitPullerReportWriteResult(reportPath, latestReportPath, reportText);
    }

    public static bool FinalizeReports(
        GitPullerRunResult runResult,
        GitPullerProgressMetrics progressMetrics)
    {
        ArgumentNullException.ThrowIfNull(runResult);
        ArgumentNullException.ThrowIfNull(progressMetrics);

        var runReportPath = runResult.RunReportPath;
        var latestReportPath = runResult.LatestReportPath;
        if (string.IsNullOrWhiteSpace(runReportPath)
            || string.IsNullOrWhiteSpace(latestReportPath)
            || !Path.GetFileName(runReportPath).StartsWith("git_update_report-", StringComparison.Ordinal)
            || !string.Equals(
                Path.GetFileName(latestReportPath),
                LatestReportFileName,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                Path.GetDirectoryName(Path.GetFullPath(runReportPath)),
                Path.GetDirectoryName(Path.GetFullPath(latestReportPath)),
                StringComparison.OrdinalIgnoreCase)
            || !File.Exists(runReportPath))
        {
            return false;
        }

        var reportId = Path.GetFileNameWithoutExtension(runReportPath);
        var progressSection = BuildProgressMetricsSection(progressMetrics);

        lock (ReportWriteGate)
        {
            if (!File.Exists(runReportPath))
            {
                return false;
            }

            var previousRunReport = File.ReadAllText(runReportPath, Encoding.UTF8);
            if (!ContainsReportId(previousRunReport, reportId)
                || previousRunReport.Contains("## UI Progress Pipeline", StringComparison.Ordinal))
            {
                return false;
            }

            var finalizedReport = string.Concat(
                previousRunReport.TrimEnd(),
                Environment.NewLine,
                Environment.NewLine,
                progressSection);
            var latestReport = File.Exists(latestReportPath)
                ? File.ReadAllText(latestReportPath, Encoding.UTF8)
                : null;
            var updateLatest = latestReport is not null
                && ContainsReportId(latestReport, reportId)
                && string.Equals(
                    latestReport,
                    previousRunReport,
                    StringComparison.Ordinal);

            WriteReportAtomically(runReportPath, finalizedReport);
            if (updateLatest)
            {
                // Re-check immediately before replacement so a newer run that published
                // while this report was being finalized is preserved.
                var currentLatestReport = File.Exists(latestReportPath)
                    ? File.ReadAllText(latestReportPath, Encoding.UTF8)
                    : null;
                if (currentLatestReport is not null
                    && ContainsReportId(currentLatestReport, reportId)
                    && string.Equals(
                        currentLatestReport,
                        previousRunReport,
                        StringComparison.Ordinal))
                {
                    WriteReportAtomically(latestReportPath, finalizedReport);
                }
            }
        }

        return true;
    }

    public static string BuildReport(
        GitPullerRunResult runResult,
        GitPullerOptions options,
        string? reportId = null)
    {
        ArgumentNullException.ThrowIfNull(runResult);
        ArgumentNullException.ThrowIfNull(options);

        var orderedResults = runResult.RepositoryResults
            .OrderBy(result => result.StartedAt == default ? DateTimeOffset.MaxValue : result.StartedAt)
            .ThenBy(result => result.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var workerGroups = orderedResults
            .GroupBy(result => result.WorkerSlot)
            .OrderBy(group => group.Key)
            .ToList();

        var reportBuilder = new StringBuilder();
        reportBuilder.AppendLine("# Git Update Report");
        if (!string.IsNullOrWhiteSpace(reportId))
        {
            reportBuilder.AppendLine($"<!-- report-id: {reportId} -->");
        }

        reportBuilder.AppendLine($"Generated: {DateTime.Now}");
        reportBuilder.AppendLine();
        reportBuilder.AppendLine("## Run Summary");
        reportBuilder.AppendLine($"- Total Repositories: {runResult.TotalRepositories}");
        reportBuilder.AppendLine($"- Requested Workers: {options.MaxDegreeOfParallelism}");
        reportBuilder.AppendLine($"- Successful Repositories: {runResult.SuccessCount}");
        reportBuilder.AppendLine($"- Failed Repositories: {runResult.FailCount}");
        reportBuilder.AppendLine($"- Total New Commits: {runResult.TotalNewCommitsCount}");
        reportBuilder.AppendLine($"- Wall-clock Elapsed: {runResult.Elapsed.TotalSeconds:F2}s");
        reportBuilder.AppendLine();

        if (orderedResults.Any(result => result.LockRecoveryMetrics.ScanPasses > 0))
        {
            reportBuilder.AppendLine(
                "Note: Lock-recovery counters are cumulative across scan passes. `Retained Files` counts retention decisions, not the final on-disk count; a later pass may delete a previously retained path.");
            reportBuilder.AppendLine();
        }

        AppendRepositoryInventoryResolutionMetrics(reportBuilder, runResult.InventoryResolutionMetrics);
        var scanMetrics = runResult.InventoryResolutionMetrics?.Outcome == RepositoryInventoryResolutionOutcome.CacheHit
            ? null
            : runResult.ScanMetrics;
        AppendRepositoryInventoryMetrics(reportBuilder, scanMetrics);
        AppendRepositoryWorkflowPhaseMetrics(reportBuilder, orderedResults);

        if (options.VerboseReport)
        {
            reportBuilder.AppendLine("## Worker Execution Details");
            foreach (var workerGroup in workerGroups)
            {
                var workerTotal = TimeSpan.FromTicks(workerGroup.Sum(result => result.Elapsed.Ticks));
                reportBuilder.AppendLine($"### Worker {workerGroup.Key}");
                reportBuilder.AppendLine($"- Repositories Handled: {workerGroup.Count()}");
                reportBuilder.AppendLine($"- Cumulative Repository Time: {workerTotal.TotalSeconds:F2}s");
                reportBuilder.AppendLine();

                foreach (var result in workerGroup)
                {
                    reportBuilder.AppendLine($"#### {result.Name}");
                    reportBuilder.AppendLine($"- Repository Path: `{result.Path}`");
                    reportBuilder.AppendLine($"- Started At: {result.StartedAt:yyyy-MM-dd HH:mm:ss zzz}");
                    reportBuilder.AppendLine($"- Completed At: {result.CompletedAt:yyyy-MM-dd HH:mm:ss zzz}");
                    reportBuilder.AppendLine($"- Total Elapsed: {result.Elapsed.TotalSeconds:F2}s");

                    reportBuilder.AppendLine();
                }
            }
        }

        reportBuilder.AppendLine("## Repository Result Notes");
        foreach (var result in orderedResults)
        {
            var icon = result.Failed ? "❌" : "✅";
            reportBuilder.AppendLine($"## {icon} {result.Name}");
            if (result.Failed)
            {
                reportBuilder.AppendLine("**FAILED**");
            }

            if (result.NewCommitsCount > 0)
            {
                reportBuilder.AppendLine($"- New Commits: {result.NewCommitsCount}");
            }

            AppendLockRecoveryMetrics(reportBuilder, result.LockRecoveryMetrics);

            reportBuilder.AppendLine("### Git Commands");
            if (result.Operations.Count == 0)
            {
                reportBuilder.AppendLine("- No Git commands were recorded.");
            }
            else
            {
                reportBuilder.AppendLine("| Started | Working Directory | Category | Purpose | Duration | Result | Command |");
                reportBuilder.AppendLine("| --- | --- | --- | --- | ---: | --- | --- |");
                foreach (var operation in result.Operations.OrderBy(operation => operation.StartedAt))
                {
                    var status = GetOperationStatus(operation);
                    if (operation.RootProcessExitConfirmed && !operation.ProcessTreeExitConfirmed)
                    {
                        var confirmationState = operation.ProcessTreeConfirmationAttempted ? "failed" : "unavailable";
                        status += $"; tree-confirmation-{confirmationState}={EscapeTableCell(operation.ProcessTreeConfirmationFailureReason ?? "no reason provided")}";
                    }
                    var purpose = EscapeTableCell(operation.Purpose);
                    var command = EscapeTableCell(operation.Command);
                    var category = EscapeTableCell(operation.Category);
                    var workingDirectory = EscapeTableCell(operation.WorkingDirectory);
                    reportBuilder.AppendLine($"| {operation.StartedAt:HH:mm:ss.fff zzz} | {workingDirectory} | {category} | {purpose} | {operation.Elapsed.TotalSeconds:F3}s | {status} | `{command}` |");
                }
            }

            if (result.Logs.Count > 0)
            {
                reportBuilder.AppendLine("```");
                foreach (var log in result.Logs)
                {
                    reportBuilder.AppendLine(log.Text);
                }

                reportBuilder.AppendLine("```");
            }

            reportBuilder.AppendLine();
        }

        return reportBuilder.ToString();
    }

    private static void WriteReportAtomically(string reportPath, string reportText)
    {
        var temporaryPath = $"{reportPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, reportText, Encoding.UTF8);
            File.Move(temporaryPath, reportPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static string BuildProgressMetricsSection(GitPullerProgressMetrics metrics)
    {
        var sectionBuilder = new StringBuilder();
        sectionBuilder.AppendLine("## UI Progress Pipeline");
        sectionBuilder.AppendLine("These counters were captured after the UI dispatcher completion barrier.");
        sectionBuilder.AppendLine($"- Report Calls: {metrics.ReportCalls}");
        sectionBuilder.AppendLine($"- Accepted Events: {metrics.AcceptedEvents}");
        sectionBuilder.AppendLine($"- Applied Batches: {metrics.AppliedBatches}");
        sectionBuilder.AppendLine($"- Coalesced Events: {metrics.CoalescedEvents}");
        sectionBuilder.AppendLine($"- Dropped Events: {metrics.DroppedEvents}");
        sectionBuilder.AppendLine($"- Dispatcher Rejections: {metrics.DispatcherRejections}");
        sectionBuilder.AppendLine($"- Dispatcher Drains: {metrics.Drains}");
        return sectionBuilder.ToString();
    }

    private static bool ContainsReportId(string reportText, string reportId)
    {
        return reportText.Contains($"<!-- report-id: {reportId} -->", StringComparison.Ordinal);
    }

    private static string GetOperationStatus(RepoOperation operation)
    {
        var outcome = operation.Outcome;
        if (outcome == RepoOperationOutcome.Unknown)
        {
            // Preserve report output for callers that construct RepoOperation without the newer outcome field.
            outcome = operation.TimedOut
                ? RepoOperationOutcome.Timeout
                : operation.ExitCode == 0
                    ? RepoOperationOutcome.Success
                    : RepoOperationOutcome.Failure;
        }

        return outcome switch
        {
            RepoOperationOutcome.Success => "success",
            RepoOperationOutcome.Failure => operation.ExitCode >= 0
                ? $"failure; exit {operation.ExitCode}"
                : "failure; exit code unavailable",
            RepoOperationOutcome.Timeout => $"timeout; kill-requested={operation.TerminationRequested}; root-exited={operation.RootProcessExitConfirmed}; tree-confirmed={operation.ProcessTreeExitConfirmed}",
            RepoOperationOutcome.Canceled => $"canceled; kill-requested={operation.TerminationRequested}; root-exited={operation.RootProcessExitConfirmed}; tree-confirmed={operation.ProcessTreeExitConfirmed}",
            RepoOperationOutcome.StartFailure => "start failure; process-started=false",
            _ => operation.ExitCode == 0 ? "success" : $"exit {operation.ExitCode}"
        };
    }

    private static void AppendLockRecoveryMetrics(StringBuilder reportBuilder, GitLockRecoveryMetrics metrics)
    {
        if (metrics.ScanPasses == 0)
        {
            return;
        }

        reportBuilder.AppendLine("### Git Lock Recovery Metrics");
        reportBuilder.AppendLine($"- Scan Passes: {metrics.ScanPasses}");
        reportBuilder.AppendLine($"- Cumulative Scan Time: {metrics.ScanElapsed.TotalSeconds:F3}s");
        reportBuilder.AppendLine($"- Git Admin Directories Visited: {metrics.GitAdminDirectoriesVisited}");
        reportBuilder.AppendLine($"- Nested Directories Visited: {metrics.NestedDirectoriesVisited}");
        reportBuilder.AppendLine($"- Lock Candidates: {metrics.LockCandidates}");
        reportBuilder.AppendLine($"- Age-Gated Skips: {metrics.AgeGatedSkips}");
        reportBuilder.AppendLine($"- Owner Probes: active={metrics.ActiveOwnerProbes}; unknown={metrics.UnknownOwnerProbes}; deletion-lease={metrics.DeletionLeasesAcquired}");
        reportBuilder.AppendLine($"- Delete Successes: {metrics.DeleteSuccesses}");
        reportBuilder.AppendLine($"- Retained Files: {metrics.RetainedFiles}");
        reportBuilder.AppendLine($"- Incomplete Scan Diagnostics: {metrics.IncompleteScanDiagnostics}");
        reportBuilder.AppendLine();
    }

    private static void AppendRepositoryInventoryMetrics(
        StringBuilder reportBuilder,
        RepositoryScanMetrics? metrics)
    {
        if (metrics is null)
        {
            return;
        }

        reportBuilder.AppendLine("## Repository Inventory Scan");
        reportBuilder.AppendLine($"- Source: {GetPathFreeInventorySource(metrics.InventorySource)}");
        reportBuilder.AppendLine($"- Directory Discovery: {metrics.DirectoryDiscoveryElapsed.TotalSeconds:F3}s");
        reportBuilder.AppendLine($"- Metadata Read: {metrics.MetadataReadElapsed.TotalSeconds:F3}s");
        reportBuilder.AppendLine($"- Total Scan: {metrics.TotalElapsed.TotalSeconds:F3}s");
        reportBuilder.AppendLine($"- Directories Visited: {metrics.DirectoriesVisited}");
        reportBuilder.AppendLine($"- Entries Visited: {metrics.EntriesVisited}");
        reportBuilder.AppendLine($"- Directories Skipped: built-in={metrics.DirectoriesSkippedByBuiltInPolicy}; configured={metrics.DirectoriesSkippedByExplicitPolicy}");
        reportBuilder.AppendLine($"- Directory Errors: {metrics.DirectoryErrorCount}");
        reportBuilder.AppendLine($"- Repositories Found: {metrics.RepositoriesFound}");
        reportBuilder.AppendLine($"- Configuration Files Read: {metrics.ConfigurationFilesRead} ({metrics.ConfigurationBytesRead} bytes)");
        reportBuilder.AppendLine($"- Git Fallback Attempts: {metrics.GitFallbackAttempts} (timeouts={metrics.GitFallbackTimeouts})");
        reportBuilder.AppendLine();
    }

    private static void AppendRepositoryInventoryResolutionMetrics(
        StringBuilder reportBuilder,
        RepositoryInventoryResolutionMetrics? metrics)
    {
        if (metrics is null)
        {
            return;
        }

        reportBuilder.AppendLine("## Repository Inventory Resolution");
        reportBuilder.AppendLine($"- Outcome: {metrics.OutcomeLabel}");
        reportBuilder.AppendLine($"- Cache Hits: {metrics.CacheHitCount}");
        reportBuilder.AppendLine($"- Cache Misses: {metrics.CacheMissCount}");
        reportBuilder.AppendLine($"- Joined In-Flight Scans: {metrics.JoinedInFlightScanCount}");
        reportBuilder.AppendLine();
    }

    private static void AppendRepositoryWorkflowPhaseMetrics(
        StringBuilder reportBuilder,
        IReadOnlyList<RepoResult> orderedResults)
    {
        var repositoriesWithMetrics = orderedResults
            .Where(result => result.WorkflowPhaseMetrics.HasAny)
            .ToList();
        if (repositoriesWithMetrics.Count == 0)
        {
            return;
        }

        reportBuilder.AppendLine("## Repository Workflow Phases");
        reportBuilder.AppendLine("Phase durations include nested Git command time and can overlap Git lock-recovery scan time when retry cleanup runs inside fetch or submodule workflows; do not add them to Git command or lock scan durations. Repository total elapsed time also includes mutex and preflight overhead that these phases do not cover.");
        reportBuilder.AppendLine();

        foreach (var result in repositoriesWithMetrics)
        {
            reportBuilder.AppendLine($"### {result.Name} (`{EscapeTableCell(result.Path)}`)");
            reportBuilder.AppendLine("| Phase | Invocations | Elapsed |");
            reportBuilder.AppendLine("| --- | ---: | ---: |");
            foreach (var (phase, name) in RepositoryWorkflowPhaseOrder)
            {
                if (!result.WorkflowPhaseMetrics.TryGet(phase, out var metric))
                {
                    continue;
                }

                reportBuilder.AppendLine($"| {name} | {metric.InvocationCount} | {metric.Elapsed.TotalSeconds:F3}s |");
            }

            reportBuilder.AppendLine();
        }
    }

    private static string GetPathFreeInventorySource(string source)
    {
        return source switch
        {
            "strict-full-scan" => source,
            "winui-full-scan" => source,
            "winui-memory-cache" => source,
            "winui-management-delta" => source,
            "winui-config-fallback" => source,
            _ => "other"
        };
    }

    private static string GetRunId(string? runId)
    {
        return string.IsNullOrWhiteSpace(runId)
            ? DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")
            : runId.Trim();
    }

    private static string EscapeTableCell(string value)
    {
        return value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
    }
}
