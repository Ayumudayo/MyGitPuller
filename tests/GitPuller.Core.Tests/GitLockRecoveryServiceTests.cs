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
            supportsRecentObservedFailureCleanup: true);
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
            supportsRecentObservedFailureCleanup: true);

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
            ownerState == GitLockOwnerState.Active ? "active owner" : "owner state is unknown",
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
            supportsRecentObservedFailureCleanup: true);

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
        var lockRecovery = new GitLockRecoveryService(probe, () => now, supportsRecentObservedFailureCleanup: true);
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
