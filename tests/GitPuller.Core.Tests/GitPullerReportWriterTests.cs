namespace GitPuller.Core.Tests;

public sealed class GitPullerReportWriterTests : IDisposable
{
    private readonly string tempRoot;

    public GitPullerReportWriterTests()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "MyGitPullerReportTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public void WriteReports_WritesTimestampedAndLatestReportsUnderLibraryRoot()
    {
        var runResult = CreateRunResult();

        var written = GitPullerReportWriter.WriteReports(
            tempRoot,
            runResult,
            new GitPullerOptions { MaxDegreeOfParallelism = 3, VerboseReport = true },
            runId: "test-run");

        Assert.Equal(Path.Combine(tempRoot, "git_update_report-test-run.md"), written.RunReportPath);
        Assert.Equal(Path.Combine(tempRoot, GitPullerReportWriter.LatestReportFileName), written.LatestReportPath);
        Assert.True(File.Exists(written.RunReportPath));
        Assert.True(File.Exists(written.LatestReportPath));

        var latestReport = File.ReadAllText(written.LatestReportPath);
        Assert.Contains("# Git Update Report", latestReport);
        Assert.Contains("- Requested Workers: 3", latestReport);
        Assert.Contains("## Worker Execution Details", latestReport);
        Assert.Contains("git fetch --all", latestReport);
    }

    [Fact]
    public void FinalizeReports_UpdatesExistingRunReportAndLatestWithoutCreatingAnotherTimestampedFile()
    {
        var runResult = CreateRunResult();
        var written = GitPullerReportWriter.WriteReports(
            tempRoot,
            runResult,
            new GitPullerOptions { VerboseReport = false },
            runId: "progress-run");
        var reportResult = WithReportPaths(runResult, written);
        var metrics = new GitPullerProgressMetrics(12, 10, 3, 7, 1, 0, 3);

        var finalized = GitPullerReportWriter.FinalizeReports(
            reportResult,
            metrics);

        Assert.True(finalized);
        Assert.Contains("## UI Progress Pipeline", File.ReadAllText(written.RunReportPath));
        Assert.Contains("- Report Calls: 12", File.ReadAllText(written.RunReportPath));
        Assert.Contains("- Coalesced Events: 7", File.ReadAllText(written.LatestReportPath));
        Assert.Single(Directory.GetFiles(tempRoot, "git_update_report-*.md"));
    }

    [Fact]
    public void FinalizeReports_DoesNotReplaceLatestWhenANewerRunHasPublished()
    {
        var firstRun = CreateRunResult();
        var firstWritten = GitPullerReportWriter.WriteReports(
            tempRoot,
            firstRun,
            new GitPullerOptions { VerboseReport = false },
            runId: "first-run");
        var firstReportResult = WithReportPaths(firstRun, firstWritten);

        var newerRun = CreateRunResult();
        var newerWritten = GitPullerReportWriter.WriteReports(
            tempRoot,
            newerRun,
            new GitPullerOptions { VerboseReport = false },
            runId: "newer-run");
        var newerLatestContent = File.ReadAllText(newerWritten.LatestReportPath);

        Assert.True(GitPullerReportWriter.FinalizeReports(
            firstReportResult,
            new GitPullerProgressMetrics(2, 2, 1, 1, 0, 0, 1)));

        Assert.Equal(newerLatestContent, File.ReadAllText(newerWritten.LatestReportPath));
        Assert.Contains("## UI Progress Pipeline", File.ReadAllText(firstWritten.RunReportPath));
    }

    [Fact]
    public void BuildReport_IncludesCommandPurposeAndDuration_WhenVerboseReportIsDisabled()
    {
        var report = GitPullerReportWriter.BuildReport(
            CreateRunResult(),
            new GitPullerOptions { VerboseReport = false });

        Assert.DoesNotContain("## Worker Execution Details", report);
        Assert.Contains("### Git Commands", report);
        Assert.Contains("| E:\\Repos\\UpdatedRepo | fetch | Fetch remote branches and tags and prune deleted remote refs. | 1.000s | success | `git fetch --all` |", report);
        Assert.Contains("UpdatedRepo", report);
    }

    [Fact]
    public void BuildReport_RendersCanceledCommandWithoutTreatingItAsExitCode()
    {
        var runResult = CreateRunResult();
        runResult.RepositoryResults[0].Operations[0] = new RepoOperation
        {
            Command = "git fetch --all",
            Category = "fetch",
            Purpose = "Fetch remote branches.",
            WorkingDirectory = runResult.RepositoryResults[0].Path,
            StartedAt = runResult.RepositoryResults[0].StartedAt,
            Elapsed = TimeSpan.FromMilliseconds(125),
            Outcome = RepoOperationOutcome.Canceled,
            ExitCode = -1,
            TerminationRequested = true,
            ProcessTreeConfirmationAttempted = true,
            RootProcessExitConfirmed = true,
            ProcessTreeExitConfirmed = false,
            ProcessTreeConfirmationFailureReason = "child process remained active"
        };

        var report = GitPullerReportWriter.BuildReport(runResult, new GitPullerOptions());

        Assert.Contains("canceled; kill-requested=True; root-exited=True; tree-confirmed=False", report, StringComparison.Ordinal);
        Assert.Contains("tree-confirmation-failed=child process remained active", report, StringComparison.Ordinal);
        Assert.DoesNotContain("exit -1", report, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildReport_RendersStartFailureWithoutTreatingItAsExitCode()
    {
        var runResult = CreateRunResult();
        runResult.RepositoryResults[0].Operations[0] = new RepoOperation
        {
            Command = "git fetch --all",
            Category = "fetch",
            Purpose = "Fetch remote branches.",
            WorkingDirectory = runResult.RepositoryResults[0].Path,
            StartedAt = runResult.RepositoryResults[0].StartedAt,
            Elapsed = TimeSpan.FromMilliseconds(5),
            Outcome = RepoOperationOutcome.StartFailure,
            ExitCode = -1
        };

        var report = GitPullerReportWriter.BuildReport(runResult, new GitPullerOptions());

        Assert.Contains("start failure; process-started=false", report, StringComparison.Ordinal);
        Assert.DoesNotContain("exit -1", report, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildReport_PreservesTimeoutTerminationConfirmationDetail()
    {
        var runResult = CreateRunResult();
        runResult.RepositoryResults[0].Operations[0] = new RepoOperation
        {
            Command = "git fetch --all",
            Category = "fetch",
            Purpose = "Fetch remote branches.",
            WorkingDirectory = runResult.RepositoryResults[0].Path,
            StartedAt = runResult.RepositoryResults[0].StartedAt,
            Elapsed = TimeSpan.FromMilliseconds(125),
            Outcome = RepoOperationOutcome.Timeout,
            ExitCode = -1,
            TimedOut = true,
            TerminationRequested = true,
            ProcessTreeConfirmationAttempted = true,
            RootProcessExitConfirmed = true,
            ProcessTreeExitConfirmed = false,
            ProcessTreeConfirmationFailureReason = "child process remained active"
        };

        var report = GitPullerReportWriter.BuildReport(runResult, new GitPullerOptions());

        Assert.Contains("timeout; kill-requested=True; root-exited=True; tree-confirmed=False", report, StringComparison.Ordinal);
        Assert.Contains("tree-confirmation-failed=child process remained active", report, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildReport_IncludesPathFreeLockRecoveryMetrics()
    {
        var runResult = CreateRunResult();
        var metrics = runResult.RepositoryResults[0].LockRecoveryMetrics;
        metrics.AddScan(TimeSpan.FromMilliseconds(234), adminDirectories: 7, nestedDirectories: 11, candidates: 4, incompleteDiagnostics: 2);
        metrics.RecordAgeGatedSkip();
        metrics.RecordOwnerProbe(GitLockOwnerState.Active);
        metrics.RecordOwnerProbe(GitLockOwnerState.Unknown);
        metrics.RecordOwnerProbe(GitLockOwnerState.ExclusiveDeletionLeaseAcquired);
        metrics.RecordDeleteSuccess();
        metrics.RecordRetainedFile();

        var report = GitPullerReportWriter.BuildReport(runResult, new GitPullerOptions { VerboseReport = false });

        var start = report.IndexOf("### Git Lock Recovery Metrics", StringComparison.Ordinal);
        var end = report.IndexOf("### Git Commands", start, StringComparison.Ordinal);
        Assert.True(start >= 0);
        Assert.True(end > start);
        var summary = report[start..end];
        Assert.Contains("- Scan Passes: 1", summary, StringComparison.Ordinal);
        Assert.Contains("- Cumulative Scan Time: 0.234s", summary, StringComparison.Ordinal);
        Assert.Contains("- Git Admin Directories Visited: 7", summary, StringComparison.Ordinal);
        Assert.Contains("- Nested Directories Visited: 11", summary, StringComparison.Ordinal);
        Assert.Contains("- Lock Candidates: 4", summary, StringComparison.Ordinal);
        Assert.Contains("- Age-Gated Skips: 1", summary, StringComparison.Ordinal);
        Assert.Contains("active=1; unknown=1; deletion-lease=1", summary, StringComparison.Ordinal);
        Assert.Contains("- Delete Successes: 1", summary, StringComparison.Ordinal);
        Assert.Contains("- Retained Files: 1", summary, StringComparison.Ordinal);
        Assert.Contains(
            "`Retained Files` counts retention decisions, not the final on-disk count; a later pass may delete a previously retained path.",
            report,
            StringComparison.Ordinal);
        Assert.Contains("- Incomplete Scan Diagnostics: 2", summary, StringComparison.Ordinal);
        Assert.DoesNotContain(runResult.RepositoryResults[0].Path, summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildReport_RendersWorkflowPhaseMetricsInFixedOrderAndOmitsUninvokedPhases()
    {
        var runResult = CreateRunResult();
        var metrics = runResult.RepositoryResults[0].WorkflowPhaseMetrics;
        metrics.Record(RepositoryWorkflowPhase.SubmoduleWorkflow, TimeSpan.FromSeconds(0.75));
        metrics.Record(RepositoryWorkflowPhase.FetchRetryWorkflow, TimeSpan.FromMilliseconds(250));
        metrics.Record(RepositoryWorkflowPhase.RemoteRefSnapshots, TimeSpan.FromMilliseconds(375));
        metrics.Record(RepositoryWorkflowPhase.RemoteRefSnapshots, TimeSpan.FromMilliseconds(125));
        metrics.Record(RepositoryWorkflowPhase.BranchSynchronization, TimeSpan.FromMilliseconds(500));

        var report = GitPullerReportWriter.BuildReport(runResult, new GitPullerOptions { VerboseReport = false });

        var start = report.IndexOf("## Repository Workflow Phases", StringComparison.Ordinal);
        var end = report.IndexOf("## Repository Result Notes", start, StringComparison.Ordinal);
        Assert.True(start >= 0);
        Assert.True(end > start);
        var section = report[start..end];
        var remoteRefIndex = section.IndexOf("| Remote ref snapshots | 2 | 0.500s |", StringComparison.Ordinal);
        var fetchIndex = section.IndexOf("| Fetch/retry workflow | 1 | 0.250s |", StringComparison.Ordinal);
        var branchIndex = section.IndexOf("| Branch synchronization | 1 | 0.500s |", StringComparison.Ordinal);
        var submoduleIndex = section.IndexOf("| Submodule workflow | 1 | 0.750s |", StringComparison.Ordinal);
        Assert.True(remoteRefIndex >= 0 && fetchIndex > remoteRefIndex);
        Assert.True(branchIndex > fetchIndex && submoduleIndex > branchIndex);
        Assert.DoesNotContain("Commit-delta workflow", section, StringComparison.Ordinal);
        Assert.DoesNotContain("Local-ref snapshot", section, StringComparison.Ordinal);
        Assert.Contains("Phase durations include nested Git command time", section, StringComparison.Ordinal);
        Assert.Contains("can overlap Git lock-recovery scan time when retry cleanup runs inside fetch or submodule workflows", section, StringComparison.Ordinal);
        Assert.Contains("Repository total elapsed time also includes mutex and preflight overhead", section, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static GitPullerRunResult CreateRunResult()
    {
        var result = new RepoResult
        {
            Name = "UpdatedRepo",
            Path = @"E:\Repos\UpdatedRepo",
            NewCommitsCount = 2,
            WorkerSlot = 1,
            StartedAt = DateTimeOffset.Now.AddSeconds(-2),
            CompletedAt = DateTimeOffset.Now,
            Elapsed = TimeSpan.FromSeconds(2)
        };
        result.Operations.Add(new RepoOperation
        {
            Command = "git fetch --all",
            Category = "fetch",
            Purpose = "Fetch remote branches and tags and prune deleted remote refs.",
            WorkingDirectory = result.Path,
            StartedAt = result.StartedAt,
            Elapsed = TimeSpan.FromSeconds(1),
            ExitCode = 0
        });
        result.Logs.Add(new LogItem
        {
            Text = "abc123 Update",
            IsCommit = true
        });

        return new GitPullerRunResult
        {
            RepositoryResults = [result],
            StartedAt = result.StartedAt,
            CompletedAt = result.CompletedAt,
            Elapsed = TimeSpan.FromSeconds(2)
        };
    }

    private static GitPullerRunResult WithReportPaths(
        GitPullerRunResult runResult,
        GitPullerReportWriteResult written)
    {
        return new GitPullerRunResult
        {
            RepositoryResults = runResult.RepositoryResults,
            StartedAt = runResult.StartedAt,
            CompletedAt = runResult.CompletedAt,
            Elapsed = runResult.Elapsed,
            ErrorMessage = runResult.ErrorMessage,
            RunReportPath = written.RunReportPath,
            LatestReportPath = written.LatestReportPath
        };
    }
}
