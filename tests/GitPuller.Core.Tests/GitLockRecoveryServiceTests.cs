using System.Diagnostics;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitLockRecoveryServiceTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "MyGitPuller.LockRecovery.Tests", Guid.NewGuid().ToString("N"));

    public GitLockRecoveryServiceTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public void AgedLock_IsRetainedWhenOwnerStateIsUnknown()
    {
        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-2));
        var probe = new RecordingOwnerProbe(_ => new GitLockOwnerAssessment(
            GitLockOwnerState.Unknown,
            DeletionLease: null,
            "Process ownership could not be established."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe, () => DateTimeOffset.UtcNow);

        service.Cleanup(fixture.RepositoryPath, new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) }, result);

        Assert.True(File.Exists(lockPath));
        var warning = Assert.Single(result.Logs);
        Assert.Contains("Retained Git lock file", warning.Text, StringComparison.Ordinal);
        Assert.Contains("owner state is unknown", warning.Text, StringComparison.Ordinal);
        Assert.Contains("Process ownership could not be established", warning.Text, StringComparison.Ordinal);
        Assert.Single(probe.Paths);
        Assert.Equal(1, result.LockRecoveryMetrics.ScanPasses);
        Assert.Equal(1, result.LockRecoveryMetrics.GitAdminDirectoriesVisited);
        Assert.Equal(1, result.LockRecoveryMetrics.LockCandidates);
        Assert.Equal(1, result.LockRecoveryMetrics.UnknownOwnerProbes);
        Assert.Equal(1, result.LockRecoveryMetrics.RetainedFiles);
        Assert.Equal(0, result.LockRecoveryMetrics.DeleteSuccesses);
    }

    [Fact]
    public void OwnerProbeFailure_IsCountedAsUnknownAndRetained()
    {
        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-2));
        var probe = new RecordingOwnerProbe(_ => throw new InvalidOperationException("Owner probe failed."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe, () => DateTimeOffset.UtcNow);

        service.Cleanup(fixture.RepositoryPath, new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) }, result);

        Assert.True(File.Exists(lockPath));
        Assert.Equal(1, result.LockRecoveryMetrics.UnknownOwnerProbes);
        Assert.Equal(1, result.LockRecoveryMetrics.RetainedFiles);
        Assert.Equal(0, result.LockRecoveryMetrics.ActiveOwnerProbes + result.LockRecoveryMetrics.DeletionLeasesAcquired);
    }

    [Fact]
    public void CleanupDisabled_PreservesLocksWithoutProbingOwnership()
    {
        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-2));
        var probe = new RecordingOwnerProbe(_ => throw new InvalidOperationException("Disabled cleanup must not probe owners."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe);

        service.Cleanup(fixture.RepositoryPath, new GitPullerOptions { StaleGitLockCleanup = false }, result);

        Assert.True(File.Exists(lockPath));
        Assert.Empty(probe.Paths);
        Assert.Empty(result.Logs);
        Assert.Equal(0, result.LockRecoveryMetrics.ScanPasses);
    }

    [Fact]
    public void RecentLockBelowConfiguredAge_IsRetainedBeforeOwnerProbe()
    {
        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddMinutes(-1));
        var probe = new RecordingOwnerProbe(_ => throw new InvalidOperationException("Recent lock should be age-skipped."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe);

        service.Cleanup(fixture.RepositoryPath, new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) }, result);

        Assert.True(File.Exists(lockPath));
        Assert.Empty(probe.Paths);
        Assert.Contains("Retained recent Git lock file", Assert.Single(result.Logs).Text, StringComparison.Ordinal);
        Assert.Equal(1, result.LockRecoveryMetrics.AgeGatedSkips);
        Assert.Equal(0, result.LockRecoveryMetrics.ActiveOwnerProbes + result.LockRecoveryMetrics.UnknownOwnerProbes + result.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(1, result.LockRecoveryMetrics.RetainedFiles);
    }

    [Fact]
    public void RecentLockProactiveCleanup_RemainsGatedByConfiguredAge()
    {
        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddSeconds(-2));
        var probe = new RecordingOwnerProbe(_ => new GitLockOwnerAssessment(
            GitLockOwnerState.Unknown,
            DeletionLease: null,
            "No safe owner-free evidence."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe, () => DateTimeOffset.UtcNow);

        service.Cleanup(fixture.RepositoryPath, new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) }, result);

        Assert.True(File.Exists(lockPath));
        Assert.Empty(probe.Paths);
        Assert.Contains("Retained recent Git lock file", Assert.Single(result.Logs).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void FetchWorkflow_ObservedGitLockFailureCanRemoveRecentOrphanWithExclusiveLease()
    {
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), now.AddSeconds(-2));
        var probe = new RecordingOwnerProbe(path => new GitLockOwnerAssessment(
            GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
            new FakeDeletionLease(path),
            "The fake lease confirms owner-free state and protects deletion."));
        var lockRecovery = new GitLockRecoveryService(
            probe,
            () => now,
            supportsRecentOrphanCleanup: true);
        var attempt = 0;
        var executor = new SequencedExecutor(request =>
            ++attempt == 1
                ? CreateExecutionResult(1, "fatal: Unable to create '.git/index.lock': File exists")
                : CreateExecutionResult(0, string.Empty));
        var gateway = new GitCommandGateway(executor, lockRecovery);
        var fetchWorkflow = new GitFetchRetryWorkflow(gateway, lockRecovery, (_, _) => { });
        var repositoryResult = new RepoResult { Path = fixture.RepositoryPath, Name = "repo" };

        var (exitCode, _) = fetchWorkflow.RunFetchWithRetryPolicy(
            fixture.RepositoryPath,
            "fetch --prune",
            GitCommandCategory.Fetch,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            repositoryResult,
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(2, executor.Requests.Count);
        Assert.False(File.Exists(lockPath));
        Assert.Equal(lockPath, Assert.Single(probe.Paths));
        Assert.Equal(1, repositoryResult.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(1, repositoryResult.LockRecoveryMetrics.DeleteSuccesses);
        Assert.Contains(repositoryResult.Logs, log => log.Text.Contains("race-free deletion lease was held", StringComparison.Ordinal));
    }

    [Fact]
    public void FetchWorkflow_ConfirmedTimeoutCanRemoveRecentOrphanBeforeRetry()
    {
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "refs", "tags", "fetch-created.lock"), now.AddSeconds(-2));
        var probe = new RecordingOwnerProbe(path => new GitLockOwnerAssessment(
            GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
            new FakeDeletionLease(path),
            "The fake lease confirms no owner and protects deletion."));
        var lockRecovery = new GitLockRecoveryService(
            probe,
            () => now,
            supportsRecentOrphanCleanup: true);
        var attempt = 0;
        var executor = new SequencedExecutor(_ =>
            ++attempt == 1
                ? CreateTimeoutExecutionResult("fatal: fetch timed out", processTreeExited: true)
                : CreateExecutionResult(0, string.Empty));
        var gateway = new GitCommandGateway(executor, lockRecovery);
        var fetchWorkflow = new GitFetchRetryWorkflow(gateway, lockRecovery, (_, _) => { });
        var repositoryResult = new RepoResult { Path = fixture.RepositoryPath, Name = "repo" };

        var (exitCode, _) = fetchWorkflow.RunFetchWithRetryPolicy(
            fixture.RepositoryPath,
            "fetch --prune",
            GitCommandCategory.Fetch,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            repositoryResult,
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(2, executor.Requests.Count);
        Assert.False(File.Exists(lockPath));
        Assert.Equal(lockPath, Assert.Single(probe.Paths));
        Assert.Equal(1, repositoryResult.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(1, repositoryResult.LockRecoveryMetrics.DeleteSuccesses);
        Assert.Equal(0, repositoryResult.LockRecoveryMetrics.AgeGatedSkips);
    }

    [Fact]
    public void FetchWorkflow_UnconfirmedTimeoutNeverProbesOrDeletesRecentLock()
    {
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "refs", "tags", "unconfirmed-timeout.lock"), now.AddSeconds(-2));
        var probe = new RecordingOwnerProbe(_ => throw new InvalidOperationException("Unconfirmed timeout must not probe ownership."));
        var lockRecovery = new GitLockRecoveryService(
            probe,
            () => now,
            supportsRecentOrphanCleanup: true);
        var executor = new SequencedExecutor(_ =>
            CreateTimeoutExecutionResult("fatal: fetch timed out", processTreeExited: false));
        var gateway = new GitCommandGateway(executor, lockRecovery);
        var fetchWorkflow = new GitFetchRetryWorkflow(gateway, lockRecovery, (_, _) => { });

        Assert.Throws<GitProcessTreeUnconfirmedException>(() => fetchWorkflow.RunFetchWithRetryPolicy(
            fixture.RepositoryPath,
            "fetch --prune",
            GitCommandCategory.Fetch,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            new RepoResult { Path = fixture.RepositoryPath, Name = "repo" },
            CancellationToken.None));

        Assert.Single(executor.Requests);
        Assert.True(File.Exists(lockPath));
        Assert.Empty(probe.Paths);
    }

    [Fact]
    public void FetchWorkflow_RefAlreadyExistsRechecksOwnerAndDeletesOnlyAfterItExits()
    {
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "refs", "tags", "v1.2.3.lock"), now.AddSeconds(-2));
        var ownerProbeAttempt = 0;
        var probe = new RecordingOwnerProbe(path =>
            ++ownerProbeAttempt == 1
                ? new GitLockOwnerAssessment(GitLockOwnerState.Active, null, "A Git process still owns the lock.")
                : new GitLockOwnerAssessment(
                    GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
                    new FakeDeletionLease(path),
                    "The owner exited and the exclusive lease pins the orphan lock."));
        var lockRecovery = new GitLockRecoveryService(
            probe,
            () => now,
            supportsRecentOrphanCleanup: true);
        const string lockFailure = "error: fetching ref refs/tags/v1.2.3 failed: reference already exists";
        var attempt = 0;
        var executor = new SequencedExecutor(_ =>
            ++attempt < 3
                ? CreateExecutionResult(1, lockFailure)
                : CreateExecutionResult(0, string.Empty));
        var gateway = new GitCommandGateway(executor, lockRecovery);
        var fetchWorkflow = new GitFetchRetryWorkflow(gateway, lockRecovery, (_, _) => { });
        var repositoryResult = new RepoResult { Path = fixture.RepositoryPath, Name = "repo" };

        var (exitCode, _) = fetchWorkflow.RunFetchWithRetryPolicy(
            fixture.RepositoryPath,
            "fetch --prune",
            GitCommandCategory.Fetch,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            repositoryResult,
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(3, executor.Requests.Count);
        Assert.Equal(2, probe.Paths.Count);
        Assert.All(probe.Paths, path => Assert.Equal(lockPath, path));
        Assert.False(File.Exists(lockPath));
        Assert.Equal(1, repositoryResult.LockRecoveryMetrics.ActiveOwnerProbes);
        Assert.Equal(1, repositoryResult.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(1, repositoryResult.LockRecoveryMetrics.DeleteSuccesses);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FetchWorkflow_RefAlreadyExistsRetainsLockWhenOwnerCannotBeCleared(bool hasActiveOwner)
    {
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "refs", "tags", "v1.2.3.lock"), now.AddSeconds(-2));
        var ownerState = hasActiveOwner ? GitLockOwnerState.Active : GitLockOwnerState.Unknown;
        var probe = new RecordingOwnerProbe(_ => new GitLockOwnerAssessment(
            ownerState,
            DeletionLease: null,
            "The owner state is not proven clear."));
        var lockRecovery = new GitLockRecoveryService(
            probe,
            () => now,
            supportsRecentOrphanCleanup: true);
        const string lockFailure = "error: fetching ref refs/tags/v1.2.3 failed: reference already exists";
        var executor = new SequencedExecutor(_ => CreateExecutionResult(1, lockFailure));
        var gateway = new GitCommandGateway(executor, lockRecovery);
        var fetchWorkflow = new GitFetchRetryWorkflow(gateway, lockRecovery, (_, _) => { });

        var (exitCode, _) = fetchWorkflow.RunFetchWithRetryPolicy(
            fixture.RepositoryPath,
            "fetch --prune",
            GitCommandCategory.Fetch,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            new RepoResult { Path = fixture.RepositoryPath, Name = "repo" },
            CancellationToken.None);

        Assert.Equal(1, exitCode);
        Assert.Equal(GitFetchRetryWorkflow.MaxFetchAppInvocations, executor.Requests.Count);
        Assert.Equal(GitFetchRetryWorkflow.MaxFetchAppInvocations, probe.Paths.Count);
        Assert.All(probe.Paths, path => Assert.Equal(lockPath, path));
        Assert.True(File.Exists(lockPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ObservedRecentLock_ActiveOrUnknownOwnerIsRetained(bool hasActiveOwner)
    {
        var ownerState = hasActiveOwner ? GitLockOwnerState.Active : GitLockOwnerState.Unknown;
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), now.AddSeconds(-2));
        var probe = new RecordingOwnerProbe(_ => new GitLockOwnerAssessment(
            ownerState,
            DeletionLease: null,
            ownerState == GitLockOwnerState.Active ? "An active Git process owns this lock." : "The owner state is unknown."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(
            probe,
            () => now,
            supportsRecentOrphanCleanup: true);

        service.Cleanup(
            fixture.RepositoryPath,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            result,
            GitLockCleanupContext.ObservedGitLockFailure);

        Assert.True(File.Exists(lockPath));
        Assert.Equal(lockPath, Assert.Single(probe.Paths));
        Assert.Equal(ownerState == GitLockOwnerState.Active ? 1L : 0L, result.LockRecoveryMetrics.ActiveOwnerProbes);
        Assert.Equal(ownerState == GitLockOwnerState.Unknown ? 1L : 0L, result.LockRecoveryMetrics.UnknownOwnerProbes);
        Assert.Equal(1, result.LockRecoveryMetrics.RetainedFiles);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains(
            ownerState == GitLockOwnerState.Active ? "active Git process may own the lock" : "owner state is unknown",
            StringComparison.Ordinal));
    }

    [Fact]
    public void ObservedRecentLock_ProbeFailureRetainsLock()
    {
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), now.AddSeconds(-2));
        var probe = new RecordingOwnerProbe(_ => throw new InvalidOperationException("Owner query failed."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(
            probe,
            () => now,
            supportsRecentOrphanCleanup: true);

        service.Cleanup(
            fixture.RepositoryPath,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            result,
            GitLockCleanupContext.ObservedGitLockFailure);

        Assert.True(File.Exists(lockPath));
        Assert.Single(probe.Paths);
        Assert.Equal(1, result.LockRecoveryMetrics.UnknownOwnerProbes);
        Assert.Equal(1, result.LockRecoveryMetrics.RetainedFiles);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains("Owner query failed", StringComparison.Ordinal));
    }

    [Fact]
    public void ObservedRecentLock_WithoutValidatedWindowsLeaseRemainsAgeGated()
    {
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), now.AddSeconds(-2));
        var probe = new RecordingOwnerProbe(_ => throw new InvalidOperationException("Unvalidated probes must not run."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe, () => now);

        service.Cleanup(
            fixture.RepositoryPath,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            result,
            GitLockCleanupContext.ObservedGitLockFailure);

        Assert.True(File.Exists(lockPath));
        Assert.Empty(probe.Paths);
        Assert.Equal(1, result.LockRecoveryMetrics.AgeGatedSkips);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains(
            "validated Windows owner probe and exclusive deletion lease",
            StringComparison.Ordinal));
    }

    [Fact]
    public void Gateway_DoesNotTreatUnrelatedLockFilenameAsObservedGitLockFailure()
    {
        var fixture = CreateRepository();
        var now = DateTimeOffset.UtcNow;
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), now.AddSeconds(-2));
        var probe = new RecordingOwnerProbe(_ => throw new InvalidOperationException("Proactive age gate should run before owner probing."));
        var lockRecovery = new GitLockRecoveryService(probe, () => now, supportsRecentOrphanCleanup: true);
        var attempt = 0;
        var executor = new SequencedExecutor(request =>
            ++attempt == 1
                ? CreateExecutionResult(1, "fatal: could not read notes.backup.lock because the document is malformed")
                : CreateExecutionResult(0, string.Empty));
        var gateway = new GitCommandGateway(executor, lockRecovery);

        var (exitCode, _) = gateway.RunGit(
            fixture.RepositoryPath,
            "fetch --prune",
            GitCommandCategory.Fetch,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            new RepoResult(),
            CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(2, executor.Requests.Count);
        Assert.True(File.Exists(lockPath));
        Assert.Empty(probe.Paths);
    }

    [Fact]
    public void Cleanup_DeletesOnlyWhileProbeLeaseIsHeld()
    {
        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var probe = new RecordingOwnerProbe(path => new GitLockOwnerAssessment(
            GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
            new FakeDeletionLease(path),
            "The fake lease protects deletion."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe, () => DateTimeOffset.UtcNow);

        service.Cleanup(fixture.RepositoryPath, new GitPullerOptions { StaleGitLockAge = TimeSpan.Zero }, result);

        Assert.False(File.Exists(lockPath));
        Assert.Equal(lockPath, Assert.Single(probe.Paths));
        Assert.Contains("race-free deletion lease was held", Assert.Single(result.Logs).Text, StringComparison.Ordinal);
        Assert.Equal(1, result.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(1, result.LockRecoveryMetrics.DeleteSuccesses);
        Assert.Equal(0, result.LockRecoveryMetrics.RetainedFiles);
    }

    [Fact]
    public void Cleanup_RetainsLockWhoseMetadataChangesBeforeLeaseDeletion()
    {
        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var probe = new RecordingOwnerProbe(path =>
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return new GitLockOwnerAssessment(
                GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
                new FakeDeletionLease(path),
                "The fake lease is held.");
        });
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe, () => DateTimeOffset.UtcNow);

        service.Cleanup(fixture.RepositoryPath, new GitPullerOptions { StaleGitLockAge = TimeSpan.Zero }, result);

        Assert.True(File.Exists(lockPath));
        Assert.Contains("identity metadata changed", Assert.Single(result.Logs).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void LockEnumeration_CoversWorktreeCommonDirAndNestedSubmoduleAdminDirs()
    {
        var fixture = CreateWorktreeWithNestedModules();
        var lockPaths = GitLockRecoveryService.EnumerateGitLockFiles(fixture.RepositoryPath);

        Assert.Contains(fixture.WorktreeLock, lockPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(fixture.CommonDirLock, lockPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(fixture.ModuleLock, lockPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(fixture.NestedModuleLock, lockPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(fixture.NestedCommonDirLock, lockPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(fixture.WorktreeHeadReflogLock, lockPaths, StringComparer.OrdinalIgnoreCase);

        var scan = GitLockRecoveryService.ScanGitLockFiles(fixture.RepositoryPath);
        Assert.Equal(5, scan.GitAdminDirectoriesVisited);
        Assert.Equal(6, scan.LockFiles.Count);
        Assert.True(scan.NestedDirectoriesVisited > 0);
        Assert.True(scan.Elapsed >= TimeSpan.Zero);
    }

    [Fact]
    public void OrdinaryGitDirectory_HasACompleteLockScanWithoutOptionalCommonDirWarning()
    {
        var fixture = CreateRepository();

        var scan = GitLockRecoveryService.ScanGitLockFiles(fixture.RepositoryPath);

        Assert.Empty(scan.Diagnostics);
    }

    [Fact]
    public void Cleanup_ReportsIncompleteScanWhenGitdirCannotBeResolved()
    {
        var repositoryPath = Path.Combine(tempRoot, "invalid-gitdir");
        Directory.CreateDirectory(repositoryPath);
        File.WriteAllText(Path.Combine(repositoryPath, ".git"), "gitdir: \0invalid\n");
        var probe = new RecordingOwnerProbe(_ => throw new InvalidOperationException("No lock files should be scanned."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe);

        service.Cleanup(repositoryPath, new GitPullerOptions(), result);

        Assert.Empty(probe.Paths);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains("scan was incomplete", StringComparison.Ordinal));
        Assert.Equal(1, result.LockRecoveryMetrics.ScanPasses);
        Assert.True(result.LockRecoveryMetrics.IncompleteScanDiagnostics > 0);
        Assert.Equal(0, result.LockRecoveryMetrics.GitAdminDirectoriesVisited);
        Assert.Equal(0, result.LockRecoveryMetrics.LockCandidates);
    }

    [Fact]
    public void Cleanup_AggregatesRootAndSubmoduleMetricsOnOneRepositoryResult()
    {
        var fixture = CreateRepository();
        var rootLock = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var submodulePath = Path.Combine(fixture.RepositoryPath, "submodule");
        var submoduleGitDirectory = Path.Combine(submodulePath, ".git");
        CreateGitAdminDirectory(submoduleGitDirectory);
        var submoduleLock = CreateLock(Path.Combine(submoduleGitDirectory, "config.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var probe = new RecordingOwnerProbe(path => new GitLockOwnerAssessment(
            GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
            new FakeDeletionLease(path),
            "The fake lease protects deletion."));
        var result = new RepoResult();
        var service = new GitLockRecoveryService(probe, () => DateTimeOffset.UtcNow);
        var options = new GitPullerOptions { StaleGitLockAge = TimeSpan.Zero };

        service.Cleanup(fixture.RepositoryPath, options, result);
        service.Cleanup(submodulePath, options, result);

        Assert.False(File.Exists(rootLock));
        Assert.False(File.Exists(submoduleLock));
        Assert.Equal(2, result.LockRecoveryMetrics.ScanPasses);
        Assert.Equal(2, result.LockRecoveryMetrics.GitAdminDirectoriesVisited);
        Assert.Equal(2, result.LockRecoveryMetrics.LockCandidates);
        Assert.Equal(2, result.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(2, result.LockRecoveryMetrics.DeleteSuccesses);
        Assert.Equal(0, result.LockRecoveryMetrics.RetainedFiles);
    }

    [Fact]
    public void WindowsExclusiveDeleteLease_DeletesThroughTheHeldNativeHandle()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var lockPath = CreateLock(Path.Combine(tempRoot, "native-index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        Assert.True(WindowsGitLockOwnerProbe.TryAcquireExclusiveFileLease(lockPath, out var lease, out var failureReason), failureReason);
        using (lease)
        {
            Assert.True(lease!.TryDelete(lockPath, out failureReason), failureReason);
        }

        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void WindowsExclusiveDeleteLease_FailsWhenAnotherHandleIsOpen()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var lockPath = CreateLock(Path.Combine(tempRoot, "busy-index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        using var activeWriter = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.False(WindowsGitLockOwnerProbe.TryAcquireExclusiveFileLease(lockPath, out var lease, out _));
        Assert.Null(lease);
        Assert.True(File.Exists(lockPath));
    }

    [Fact]
    public void WindowsExclusiveDeleteLease_BlocksNewOpensUntilDisposed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var lockPath = CreateLock(Path.Combine(tempRoot, "exclusive-index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        Assert.True(WindowsGitLockOwnerProbe.TryAcquireExclusiveFileLease(lockPath, out var lease, out var failureReason), failureReason);

        using (lease)
        {
            Assert.Throws<IOException>(() =>
            {
                using var unexpectedOpen = new FileStream(
                    lockPath,
                    FileMode.Open,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);
            });
            Assert.True(File.Exists(lockPath));
        }

        using var reopened = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
    }

    [Fact]
    public void WindowsOwnerProbe_RetainsLockWhileAnAppManagedGitCommandUsesTheRepository()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var service = new GitLockRecoveryService(new WindowsGitLockOwnerProbe(_ => new GitProcessScan(true, [], null)));
        var options = new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) };
        var activeResult = new RepoResult();

        using (ActiveGitProcessRegistry.Register(fixture.RepositoryPath, Environment.ProcessId))
        {
            service.Cleanup(fixture.RepositoryPath, options, activeResult);
        }

        Assert.True(File.Exists(lockPath));
        Assert.Equal(1, activeResult.LockRecoveryMetrics.ActiveOwnerProbes);
        Assert.Equal(1, activeResult.LockRecoveryMetrics.RetainedFiles);
        Assert.Contains(activeResult.Logs, log => log.IsWarning && log.Text.Contains("app-managed Git command", StringComparison.Ordinal));

        var exitedResult = new RepoResult();
        service.Cleanup(fixture.RepositoryPath, options, exitedResult);

        Assert.False(File.Exists(lockPath));
        Assert.Equal(1, exitedResult.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(1, exitedResult.LockRecoveryMetrics.DeleteSuccesses);
        Assert.Equal(0, exitedResult.LockRecoveryMetrics.RetainedFiles);
    }

    [Fact]
    public void WindowsOwnerProbe_ReusesOneProcessSnapshotForMultipleLockFilesInACleanupPass()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var fixture = CreateRepository();
        var firstLock = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var secondLock = CreateLock(Path.Combine(fixture.GitDirectory, "refs", "tags", "stale.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var processSnapshotCalls = 0;
        var probe = new WindowsGitLockOwnerProbe(_ =>
        {
            processSnapshotCalls++;
            return new GitProcessScan(true, [], null);
        });
        var service = new GitLockRecoveryService(probe);
        var result = new RepoResult();

        service.Cleanup(fixture.RepositoryPath, new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) }, result);

        Assert.Equal(1, processSnapshotCalls);
        Assert.False(File.Exists(firstLock));
        Assert.False(File.Exists(secondLock));
        Assert.Equal(2, result.LockRecoveryMetrics.DeletionLeasesAcquired);
        Assert.Equal(2, result.LockRecoveryMetrics.DeleteSuccesses);
    }

    [Fact]
    public void WindowsOwnerProbe_RetainsLockReplacedAfterBatchedSnapshot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "refs", "tags", "replaced-after-snapshot.lock"), DateTimeOffset.UtcNow.AddMinutes(-20));
        var probe = new WindowsGitLockOwnerProbe(_ =>
        {
            File.Delete(lockPath);
            File.WriteAllText(lockPath, "replacement created after the file snapshot");
            File.SetLastWriteTimeUtc(lockPath, DateTimeOffset.UtcNow.AddMinutes(-20).UtcDateTime);
            return new GitProcessScan(true, [], null);
        });
        var service = new GitLockRecoveryService(probe);
        var result = new RepoResult();

        service.Cleanup(
            fixture.RepositoryPath,
            new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) },
            result,
            GitLockCleanupContext.ObservedGitLockFailure);

        Assert.True(File.Exists(lockPath));
        Assert.Equal(1, result.LockRecoveryMetrics.UnknownOwnerProbes);
        Assert.Equal(1, result.LockRecoveryMetrics.RetainedFiles);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains("lock path was replaced", StringComparison.Ordinal));
    }

    [Fact]
    public void ProcessScan_ExcludesTrackedTreesFromOtherCheckoutsButKeepsExternalGitTree()
    {
        var processes = new GitProcessIdentity[]
        {
            new(100, 1, "git.exe", 1_000),
            new(101, 100, "git-remote-https.exe", 2_000),
            new(102, 101, "git.exe", 3_000),
            new(200, 1, "git.exe", 4_000),
            new(201, 200, "git-remote-https.exe", 5_000),
            new(300, 100, "notepad.exe", 2_000)
        };
        var trackedRoots = new ActiveGitProcessRegistry.ActiveGitProcess[]
        {
            new(@"C:\repos\tracked", 100, 1_000)
        };

        var untrackedGitProcesses = WindowsGitLockOwnerProbe.FindUntrackedGitProcesses(
            processes,
            trackedRoots,
            @"C:\repos\tracked\");

        Assert.Equal([200u, 201u], untrackedGitProcesses.Select(process => process.ProcessId));

        var crossRepositoryGitProcesses = WindowsGitLockOwnerProbe.FindUntrackedGitProcesses(
            processes,
            trackedRoots,
            @"C:\repos\other");
        Assert.Equal([200u, 201u], crossRepositoryGitProcesses.Select(process => process.ProcessId));
    }

    [Fact]
    public void ProcessScan_ExcludesOnlyExactReadOnlyNoIndexDiffInvocations()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var processes = new GitProcessIdentity[]
        {
            new(100, 1, "git.exe", 1_000, true),
            new(200, 1, "git.exe", 2_000),
            new(300, 1, "git.exe", 3_000)
        };

        Assert.True(ReadOnlyGitDiffProcessPolicy.IsKnownReadOnlyNoIndexDiff("git.exe", CreateReadOnlyNoIndexDiffCommandLine()));
        var unsafeCommandLines = new[]
        {
            CreateReadOnlyNoIndexDiffCommandLine().Replace("--no-ext-diff", "--ext-diff", StringComparison.Ordinal),
            CreateReadOnlyNoIndexDiffCommandLine().Replace("--no-textconv", "--textconv", StringComparison.Ordinal),
            CreateReadOnlyNoIndexDiffCommandLine().Replace("--no-index", "--output=changed.txt --no-index", StringComparison.Ordinal),
            CreateReadOnlyNoIndexDiffCommandLine().Replace("-- /dev/null -", "-- /dev/null - extra", StringComparison.Ordinal),
            CreateReadOnlyNoIndexDiffCommandLine().Replace("-c core.fsmonitor=", "-c core.fsmonitor= -c core.sshCommand=cmd", StringComparison.Ordinal),
            CreateReadOnlyNoIndexDiffCommandLine().Replace(" diff --", " reset --")
        };
        Assert.All(unsafeCommandLines, commandLine =>
            Assert.False(ReadOnlyGitDiffProcessPolicy.IsKnownReadOnlyNoIndexDiff("git.exe", commandLine)));
        Assert.False(ReadOnlyGitDiffProcessPolicy.IsKnownReadOnlyNoIndexDiff("other.exe", CreateReadOnlyNoIndexDiffCommandLine()));

        var untrackedGitProcesses = WindowsGitLockOwnerProbe.FindUntrackedGitProcesses(
            processes,
            [],
            tempRoot);

        Assert.Equal([200u, 300u], untrackedGitProcesses.Select(process => process.ProcessId));
    }

    [Fact]
    public void ProcessScan_AttachesCommandLineOnlyWhenProcessIdentityIsUnchanged()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var processes = new GitProcessIdentity[]
        {
            new(100, 1, "git.exe", 1_000),
            new(200, 1, "git.exe", 2_000)
        };
        var commandLineSnapshot = new GitProcessCommandLineSnapshot(
            true,
            new Dictionary<uint, GitProcessCommandLine>
            {
                [100] = new GitProcessCommandLine(CreateReadOnlyNoIndexDiffCommandLine(), @"C:\GitRoot\cmd\git.exe"),
                [200] = new GitProcessCommandLine(CreateReadOnlyNoIndexDiffCommandLine(), @"C:\GitRoot\cmd\git.exe")
            },
            null);
        var acceptedIdentityLease = new TestGitProcessIdentityLease(1_000, @"C:\GitRoot\cmd\git.exe");
        var reusedIdentityLease = new TestGitProcessIdentityLease(2_001, @"C:\GitRoot\cmd\git.exe");
        var retainedLeases = new List<IDisposable>();

        var verified = WindowsGitLockOwnerProbe.AttachVerifiedCommandLines(
            processes,
            commandLineSnapshot,
            processId => processId == 100 ? acceptedIdentityLease : reusedIdentityLease,
            imagePath => imagePath.StartsWith(@"C:\GitRoot\", StringComparison.OrdinalIgnoreCase),
            retainedLeases);
        var failedRead = WindowsGitLockOwnerProbe.AttachVerifiedCommandLines(
            processes,
            commandLineSnapshot with { Succeeded = false },
            _ => throw new InvalidOperationException("A failed WMI query must not open process identity leases."),
            _ => true,
            []);

        Assert.True(verified.Single(process => process.ProcessId == 100).IsKnownReadOnlyNoIndexDiff);
        Assert.False(verified.Single(process => process.ProcessId == 200).IsKnownReadOnlyNoIndexDiff);
        Assert.All(failedRead, process => Assert.False(process.IsKnownReadOnlyNoIndexDiff));
        Assert.Single(retainedLeases);
        Assert.True(reusedIdentityLease.IsDisposed);
        using (new GitProcessScan(true, verified, null, retainedLeases))
        {
            Assert.False(acceptedIdentityLease.IsDisposed);
        }

        Assert.True(acceptedIdentityLease.IsDisposed);
    }

    [Fact]
    public void DirectDeletionLease_RetainsProcessIdentityUntilFileLeaseIsDisposed()
    {
        var lockPath = CreateLock(Path.Combine(tempRoot, "direct-owner", "index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var processIdentityLease = new TestGitProcessIdentityLease(1_000, @"C:\GitRoot\cmd\git.exe");
        var deletionLease = new RetainedProcessGitLockDeletionLease(
            new FakeDeletionLease(lockPath),
            [processIdentityLease]);

        using (deletionLease)
        {
            Assert.True(deletionLease.TryDelete(lockPath, out var failureReason), failureReason);
            Assert.False(processIdentityLease.IsDisposed);
        }

        Assert.True(processIdentityLease.IsDisposed);
    }

    [Fact]
    public void DirectDeletionLease_DisposesProcessIdentityWhenFileLeaseDisposeThrows()
    {
        var processIdentityLease = new TestGitProcessIdentityLease(1_000, @"C:\GitRoot\cmd\git.exe");
        var deletionLease = new RetainedProcessGitLockDeletionLease(
            new ThrowingDisposeDeletionLease(),
            [processIdentityLease]);

        Assert.Throws<InvalidOperationException>(deletionLease.Dispose);
        Assert.True(processIdentityLease.IsDisposed);
    }

    [Fact]
    public void WindowsOwnerProbeDirectLease_TransfersProcessIdentityLeaseToDeletionLease()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var fixture = CreateRepository();
        var lockPath = CreateLock(Path.Combine(fixture.GitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-1));
        var processIdentityLease = new TestGitProcessIdentityLease(1_000, @"C:\GitRoot\cmd\git.exe");
        var ownerProbe = new WindowsGitLockOwnerProbe(_ =>
            new GitProcessScan(true, [], null, [processIdentityLease]));
        var assessment = ownerProbe.AcquireDeletionLease(fixture.RepositoryPath, lockPath);

        Assert.Equal(GitLockOwnerState.ExclusiveDeletionLeaseAcquired, assessment.State);
        Assert.NotNull(assessment.DeletionLease);
        Assert.False(processIdentityLease.IsDisposed);
        using (assessment.DeletionLease)
        {
            Assert.True(assessment.DeletionLease.TryDelete(lockPath, out var failureReason), failureReason);
            Assert.False(processIdentityLease.IsDisposed);
        }

        Assert.True(processIdentityLease.IsDisposed);
    }

    [Fact]
    public void GitExecutablePathPolicy_RejectsImageWithoutGitForWindowsMetadata()
    {
        var installationRoot = Path.Combine(tempRoot, "Git");
        var executableDirectory = Path.Combine(installationRoot, "cmd");
        Directory.CreateDirectory(executableDirectory);
        var executablePath = Path.Combine(executableDirectory, "git.exe");
        File.WriteAllText(executablePath, "not a Git executable");

        Assert.False(GitExecutablePathPolicy.IsTrustedImagePath(executablePath, executableDirectory));
    }

    [Fact]
    public async Task WindowsProcessScan_ExcludesLiveReadOnlyNoIndexDiffUsingWmiCommandLine()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = tempRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in CreateReadOnlyNoIndexDiffArguments())
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the read-only Git diff probe process.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            Assert.False(process.HasExited, "The no-index diff probe exited before the process scan could inspect it.");

            using var processScan = WindowsGitLockOwnerProbe.EnumerateUntrackedGitProcesses(tempRoot);

            Assert.True(processScan.Succeeded, processScan.FailureReason);
            Assert.DoesNotContain(processScan.Processes, candidate => candidate.ProcessId == unchecked((uint)process.Id));
        }
        finally
        {
            process.StandardInput.Close();
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                await process.WaitForExitAsync();
            }
        }

        await Task.WhenAll(standardOutput, standardError);
    }

    [Fact]
    public void ProcessScan_DoesNotTreatReusedParentPidAsAnAppOwnedDescendant()
    {
        var processes = new GitProcessIdentity[]
        {
            new(100, 1, "git.exe", 5_000),
            new(101, 100, "git-remote-https.exe", 3_000)
        };
        var trackedRoots = new ActiveGitProcessRegistry.ActiveGitProcess[]
        {
            new(@"C:\repos\tracked", 100, 1_000)
        };

        var untrackedGitProcesses = WindowsGitLockOwnerProbe.FindUntrackedGitProcesses(
            processes,
            trackedRoots,
            @"C:\repos\tracked");

        Assert.Equal([100u, 101u], untrackedGitProcesses.Select(process => process.ProcessId));
    }

    [Fact]
    public void ProcessScan_DoesNotExcludeGitTreeRegisteredFromAnAncestorContainerDirectory()
    {
        var processes = new GitProcessIdentity[]
        {
            new(100, 1, "git.exe", 1_000),
            new(101, 100, "git-remote-https.exe", 2_000)
        };
        var trackedRoots = new ActiveGitProcessRegistry.ActiveGitProcess[]
        {
            new(@"C:\repos", 100, 1_000)
        };

        var untrackedGitProcesses = WindowsGitLockOwnerProbe.FindUntrackedGitProcesses(
            processes,
            trackedRoots,
            @"C:\repos\sibling-checkout");

        Assert.Equal([100u, 101u], untrackedGitProcesses.Select(process => process.ProcessId));
    }

    [Fact]
    public async Task WindowsOwnerProbe_UsesExactGitLockHandleToRetainActiveOwnerAndRecoverOrphan()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var repositoryPath = Path.Combine(tempRoot, "git-ref-lock-owner");
        Directory.CreateDirectory(repositoryPath);
        await RunGitCommandAsync(repositoryPath, "init", "--quiet");
        await RunGitCommandAsync(
            repositoryPath,
            "-c", "user.name=Lock Recovery Test",
            "-c", "user.email=lock-recovery@example.invalid",
            "commit", "--allow-empty", "-m", "seed");
        var commit = (await RunGitCommandAsync(repositoryPath, "rev-parse", "HEAD")).Trim();
        Assert.False(string.IsNullOrWhiteSpace(commit));

        var lockPath = Path.Combine(repositoryPath, ".git", "refs", "tags", "active-owner.lock");
        var holder = await StartGitUpdateRefWhilePreparedAsync(repositoryPath, commit, lockPath);
        using var observedProcesses = WindowsGitLockOwnerProbe.EnumerateUntrackedGitProcesses(repositoryPath);
        Assert.True(observedProcesses.Succeeded, observedProcesses.FailureReason);
        Assert.Contains(observedProcesses.Processes, process => process.ProcessId == unchecked((uint)holder.Process.Id));

        var probe = new WindowsGitLockOwnerProbe(_ =>
        {
            var processScan = WindowsGitLockOwnerProbe.EnumerateUntrackedGitProcesses(repositoryPath);
            return processScan.Succeeded
                ? new GitProcessScan(
                    true,
                    processScan.Processes
                        .Where(process => process.ProcessId == unchecked((uint)holder.Process.Id))
                        .ToArray(),
                    null)
                : processScan;
        });
        var service = new GitLockRecoveryService(probe);
        var options = new GitPullerOptions { StaleGitLockAge = TimeSpan.FromMinutes(10) };
        try
        {
            var activeResult = new RepoResult();
            service.Cleanup(repositoryPath, options, activeResult, GitLockCleanupContext.ObservedGitLockFailure);

            Assert.True(File.Exists(lockPath));
            Assert.Equal(1, activeResult.LockRecoveryMetrics.ActiveOwnerProbes);
            Assert.Equal(1, activeResult.LockRecoveryMetrics.RetainedFiles);
            Assert.Contains(activeResult.Logs, log => log.IsWarning && log.Text.Contains("active Git process may own the lock", StringComparison.Ordinal));

            TryKillProcessTree(holder.Process);
            Assert.True(holder.Process.WaitForExit(10_000), "The blocked git update-ref process did not exit after termination.");
            await Task.WhenAll(holder.StandardOutput, holder.StandardError).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(File.Exists(lockPath), "The terminated Git process should leave its in-progress lock file for recovery.");

            var recoveredResult = new RepoResult();
            service.Cleanup(repositoryPath, options, recoveredResult, GitLockCleanupContext.ObservedGitLockFailure);

            Assert.False(File.Exists(lockPath));
            Assert.Equal(1, recoveredResult.LockRecoveryMetrics.DeletionLeasesAcquired);
            Assert.Equal(1, recoveredResult.LockRecoveryMetrics.DeleteSuccesses);
            Assert.Equal(0, recoveredResult.LockRecoveryMetrics.RetainedFiles);
        }
        finally
        {
            if (!holder.Process.HasExited)
            {
                TryKillProcessTree(holder.Process);
                holder.Process.WaitForExit(10_000);
            }

            holder.Process.Dispose();
        }
    }

    [Fact]
    public void WindowsExclusiveDeleteLease_RejectsLockSymlinkWithoutTouchingTarget()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var targetPath = Path.Combine(tempRoot, "outside-target.lock");
        var repositoryGitDirectory = Path.Combine(tempRoot, "repository", ".git");
        Directory.CreateDirectory(repositoryGitDirectory);
        var linkPath = Path.Combine(repositoryGitDirectory, "index.lock");
        File.WriteAllText(targetPath, "target remains intact");
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }

        Assert.False(WindowsGitLockOwnerProbe.TryAcquireExclusiveFileLease(linkPath, out var lease, out var failureReason));
        Assert.Null(lease);
        Assert.Contains("reparse point", failureReason, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(linkPath));
        Assert.Equal("target remains intact", File.ReadAllText(targetPath));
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

    private string CreateLock(string path, DateTimeOffset modifiedAt)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
        File.SetLastWriteTimeUtc(path, modifiedAt.UtcDateTime);
        return path;
    }

    private static async Task<string> RunGitCommandAsync(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start git.exe to initialize the lock-owner test repository.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            if (!process.WaitForExit(10_000))
            {
                throw new TimeoutException("git init could not be terminated after exceeding its 30-second limit.");
            }

            await Task.WhenAll(standardOutput, standardError).WaitAsync(TimeSpan.FromSeconds(10));
            throw new TimeoutException("git init did not finish within 30 seconds.");
        }

        var output = await standardOutput;
        var error = await standardError;
        Assert.True(process.ExitCode == 0, $"Git command '{string.Join(' ', arguments)}' failed with exit code {process.ExitCode}. stdout: {output} stderr: {error}");
        return output;
    }

    private static string CreateReadOnlyNoIndexDiffCommandLine()
    {
        return "\"C:\\Program Files\\Git\\cmd\\git.exe\" "
            + string.Join(' ', CreateReadOnlyNoIndexDiffArguments());
    }

    private static string[] CreateReadOnlyNoIndexDiffArguments()
    {
        return
        [
            "-c", "diff.mnemonicPrefix=false",
            "-c", "diff.noprefix=false",
            "-c", "core.quotePath=false",
            "-c", "safe.bareRepository=explicit",
            "-c", "core.hooksPath=NUL",
            "-c", "core.fsmonitor=",
            "diff",
            "--no-ext-diff",
            "--no-textconv",
            "--color=never",
            "--src-prefix=a/",
            "--dst-prefix=b/",
            "--no-index",
            "--raw",
            "--numstat",
            "-z",
            "--",
            "/dev/null",
            "-"
        ];
    }

    private sealed class TestGitProcessIdentityLease(long creationTimeUtcFileTime, string imagePath) : IGitProcessIdentityLease
    {
        public long CreationTimeUtcFileTime { get; } = creationTimeUtcFileTime;
        public string ImagePath { get; } = imagePath;
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    private sealed class ThrowingDisposeDeletionLease : IGitLockDeletionLease
    {
        public bool TryGetSnapshot(out GitLockFileSnapshot? snapshot, out string? failureReason)
        {
            snapshot = null;
            failureReason = "Not used by this test.";
            return false;
        }

        public bool TryDelete(string lockPath, out string? failureReason)
        {
            failureReason = "Not used by this test.";
            return false;
        }

        public void Dispose()
        {
            throw new InvalidOperationException("Simulated file lease disposal failure.");
        }
    }

    private static async Task<GitLockProcess> StartGitUpdateRefWhilePreparedAsync(
        string workingDirectory,
        string targetCommit,
        string lockPath)
    {
        var gitDirectory = Path.Combine(workingDirectory, ".git");
        var readyPath = Path.Combine(gitDirectory, "lock-owner-hook-ready");
        var hookPath = Path.Combine(gitDirectory, "hooks", "reference-transaction");
        File.WriteAllText(
            hookPath,
            "#!/bin/sh\n"
            + "if [ \"$1\" = prepared ]; then\n"
            + "  printf ready > .git/lock-owner-hook-ready\n"
            + "  while [ ! -f .git/lock-owner-hook-release ]; do sleep 0.05; done\n"
            + "fi\n");

        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("update-ref");
        startInfo.ArgumentList.Add("refs/tags/active-owner");
        startInfo.ArgumentList.Add(targetCommit);

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start git.exe update-ref for the lock-owner test.");
        var holder = new GitLockProcess(
            process,
            process.StandardOutput.ReadToEndAsync(),
            process.StandardError.ReadToEndAsync());
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(readyPath) && File.Exists(lockPath))
            {
                return holder;
            }

            if (process.HasExited)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }

        if (!process.HasExited)
        {
            TryKillProcessTree(process);
            process.WaitForExit(10_000);
        }

        var output = await holder.StandardOutput.WaitAsync(TimeSpan.FromSeconds(10));
        var error = await holder.StandardError.WaitAsync(TimeSpan.FromSeconds(10));
        process.Dispose();
        throw new InvalidOperationException(
            $"git update-ref did not hold its reference lock before the deadline. stdout: {output} stderr: {error}");
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private sealed record GitLockProcess(Process Process, Task<string> StandardOutput, Task<string> StandardError);

    private static void CreateGitAdminDirectory(string gitDirectory)
    {
        Directory.CreateDirectory(Path.Combine(gitDirectory, "objects"));
        Directory.CreateDirectory(Path.Combine(gitDirectory, "refs"));
        File.WriteAllText(Path.Combine(gitDirectory, "HEAD"), "ref: refs/heads/main\n");
    }

    private RepositoryFixture CreateRepository()
    {
        var repositoryPath = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
        var gitDirectory = Path.Combine(repositoryPath, ".git");
        CreateGitAdminDirectory(gitDirectory);
        return new RepositoryFixture(repositoryPath, gitDirectory);
    }

    private WorktreeFixture CreateWorktreeWithNestedModules()
    {
        var repositoryPath = Path.Combine(tempRoot, "worktree");
        var commonGitDirectory = Path.Combine(tempRoot, "worktree-common", "repo.git");
        var worktreeGitDirectory = Path.Combine(commonGitDirectory, "worktrees", "active");
        Directory.CreateDirectory(repositoryPath);
        Directory.CreateDirectory(worktreeGitDirectory);
        File.WriteAllText(Path.Combine(repositoryPath, ".git"), "gitdir: ../worktree-common/repo.git/worktrees/active\n");
        CreateGitAdminDirectory(worktreeGitDirectory);
        File.WriteAllText(Path.Combine(worktreeGitDirectory, "commondir"), "../..\n");
        CreateGitAdminDirectory(commonGitDirectory);

        var moduleGitDirectory = Path.Combine(commonGitDirectory, "modules", "lib");
        CreateGitAdminDirectory(moduleGitDirectory);
        var sharedCommonDirectory = Path.Combine(commonGitDirectory, "modules", "shared", "lib-common");
        CreateGitAdminDirectory(sharedCommonDirectory);
        File.WriteAllText(Path.Combine(moduleGitDirectory, "commondir"), "../shared/lib-common\n");

        var nestedModuleGitDirectory = Path.Combine(moduleGitDirectory, "modules", "nested");
        CreateGitAdminDirectory(nestedModuleGitDirectory);

        return new WorktreeFixture(
            repositoryPath,
            CreateLock(Path.Combine(worktreeGitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-1)),
            CreateLock(Path.Combine(commonGitDirectory, "packed-refs.lock"), DateTimeOffset.UtcNow.AddHours(-1)),
            CreateLock(Path.Combine(moduleGitDirectory, "index.lock"), DateTimeOffset.UtcNow.AddHours(-1)),
            CreateLock(Path.Combine(nestedModuleGitDirectory, "refs", "heads", "nested.lock"), DateTimeOffset.UtcNow.AddHours(-1)),
            CreateLock(Path.Combine(sharedCommonDirectory, "config.lock"), DateTimeOffset.UtcNow.AddHours(-1)),
            CreateLock(Path.Combine(worktreeGitDirectory, "logs", "HEAD.lock"), DateTimeOffset.UtcNow.AddHours(-1)));
    }

    private sealed record RepositoryFixture(string RepositoryPath, string GitDirectory);

    private sealed record WorktreeFixture(
        string RepositoryPath,
        string WorktreeLock,
        string CommonDirLock,
        string ModuleLock,
        string NestedModuleLock,
        string NestedCommonDirLock,
        string WorktreeHeadReflogLock);

    private static GitCommandExecutionResult CreateExecutionResult(int exitCode, string output)
    {
        var now = DateTimeOffset.UtcNow;
        var succeeded = exitCode == 0;
        return new GitCommandExecutionResult
        {
            ExitCode = exitCode,
            Output = output,
            StandardOutput = succeeded ? output : string.Empty,
            StandardError = succeeded ? string.Empty : output,
            StartedAt = now,
            CompletedAt = now,
            Elapsed = TimeSpan.Zero,
            ProcessStarted = true,
            Outcome = succeeded ? GitCommandOutcome.Success : GitCommandOutcome.Failure
        };
    }

    private static GitCommandExecutionResult CreateTimeoutExecutionResult(
        string output,
        bool processTreeExited)
    {
        var result = CreateExecutionResult(-1, output);
        return result with
        {
            TimedOut = true,
            Outcome = GitCommandOutcome.Timeout,
            ProcessTermination = new ProcessTerminationResult(
                TerminationRequested: true,
                RootProcessExitConfirmed: true,
                ProcessTreeExitConfirmed: processTreeExited,
                ConfirmationFailureReason: processTreeExited ? null : "Timed-out process tree exit was not confirmed.")
            {
                ConfirmationAttempted = true
            }
        };
    }

    private sealed class SequencedExecutor(Func<GitCommandRequest, GitCommandExecutionResult> execute) : IGitCommandExecutor
    {
        public List<GitCommandRequest> Requests { get; } = [];

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Add(request);
            return execute(request);
        }
    }

    private sealed class RecordingOwnerProbe(Func<string, GitLockOwnerAssessment> assess) : IGitLockOwnerProbe
    {
        public List<string> Paths { get; } = [];

        public GitLockOwnerAssessment AcquireDeletionLease(string repoPath, string lockPath)
        {
            Paths.Add(lockPath);
            return assess(lockPath);
        }
    }

    private sealed class FakeDeletionLease(string path) : IGitLockDeletionLease
    {
        public bool TryGetSnapshot(out GitLockFileSnapshot? snapshot, out string? failureReason)
        {
            var info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists)
            {
                snapshot = null;
                failureReason = "File was missing.";
                return false;
            }

            snapshot = new GitLockFileSnapshot(
                info.CreationTimeUtc,
                info.LastWriteTimeUtc,
                info.Length,
                VolumeSerialNumber: 0,
                FileIndex: 0);
            failureReason = null;
            return true;
        }

        public bool TryDelete(string lockPath, out string? failureReason)
        {
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(lockPath), StringComparison.OrdinalIgnoreCase))
            {
                failureReason = "Lease path did not match the target lock path.";
                return false;
            }

            File.Delete(lockPath);
            failureReason = null;
            return true;
        }

        public void Dispose()
        {
        }
    }
}
