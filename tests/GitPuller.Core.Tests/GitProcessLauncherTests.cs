using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitProcessLauncherTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "MyGitPuller.ProcessTree.Tests", Guid.NewGuid().ToString("N"));

    public GitProcessLauncherTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public async Task WindowsJobLauncher_StartsSuspendedProcessAndConfirmsNormalTreeExit()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var startInfo = CreateGitStartInfo("--version");
        using var process = new WindowsJobGitProcessLauncher().Start(startInfo);

        Assert.True(process.WaitForExit(10_000));
        Assert.True(process.WaitForTreeExit(TimeSpan.FromSeconds(5), out var reason), reason);
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("git version", await process.StandardOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WindowsJobLauncher_ConcurrentShortGitCommandsDrainBothOutputPipes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const int commandCount = 10;
        var executor = new GitCommandExecutor();
        var results = new ConcurrentBag<GitCommandExecutionResult>();

        Parallel.For(
            0,
            commandCount,
            new ParallelOptions { MaxDegreeOfParallelism = commandCount },
            index =>
            {
                var request = GitCommandRequest.Structured(
                    tempRoot,
                    ["--version"],
                    standardInput: null,
                    timeoutMilliseconds: 10_000,
                    GitCommandCategory.Inventory,
                    logicalOperationId: $"concurrent-short-command-{index}",
                    commandAttemptId: $"concurrent-short-command-attempt-{index}",
                    attemptNumber: 1,
                    CancellationToken.None);
                results.Add(executor.Execute(request));
            });

        Assert.Equal(commandCount, results.Count);
        Assert.All(results, result =>
        {
            Assert.Equal(GitCommandOutcome.Success, result.Outcome);
            Assert.Equal(0, result.ExitCode);
            Assert.True(result.ProcessTermination.RootProcessExitConfirmed);
            Assert.True(result.ProcessTermination.ProcessTreeExitConfirmed);
            Assert.Contains("git version", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void ManagedFallback_PreservesSuccessfulRootExitWithoutClaimingTreeConfirmation()
    {
        var executor = new GitCommandExecutor(processLauncher: new ManagedGitProcessLauncher());
        var request = GitCommandRequest.Structured(
            tempRoot,
            ["--version"],
            standardInput: null,
            timeoutMilliseconds: 10_000,
            GitCommandCategory.Inventory,
            logicalOperationId: "fallback-lifecycle",
            commandAttemptId: "fallback-attempt",
            attemptNumber: 1,
            CancellationToken.None);

        var result = executor.Execute(request);

        Assert.Equal(GitCommandOutcome.Success, result.Outcome);
        Assert.True(result.ProcessTermination.RootProcessExitConfirmed);
        Assert.False(result.ProcessTermination.ProcessTreeExitConfirmed);
        Assert.False(result.ProcessTermination.ConfirmationAttempted);
    }

    [Fact]
    public async Task ManagedGitProcessSessionRootExitWithOpenPipes_DoesNotCompleteOutputTasks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var pidFile = Path.Combine(tempRoot, "pipe-holder.pid");
        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            WorkingDirectory = tempRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("sleep 60 & echo $! > \"$GITPULLER_TEST_PID_FILE\"; exit 0");
        startInfo.Environment["GITPULLER_TEST_PID_FILE"] = pidFile;

        try
        {
            using var process = new ManagedGitProcessLauncher().Start(startInfo);
            Assert.True(process.WaitForExit(5_000));
            Assert.True(SpinWait.SpinUntil(() => File.Exists(pidFile), TimeSpan.FromSeconds(5)));
            var outputDrain = Task.WhenAll(process.StandardOutput, process.StandardError);
            var completedTask = await Task.WhenAny(outputDrain, Task.Delay(TimeSpan.FromMilliseconds(250)));
            Assert.NotSame(outputDrain, completedTask);
        }
        finally
        {
            if (File.Exists(pidFile)
                && int.TryParse(File.ReadAllText(pidFile).Trim(), out var childProcessId))
            {
                try
                {
                    using var child = Process.GetProcessById(childProcessId);
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit(5_000);
                }
                catch (ArgumentException)
                {
                    // The shell's child already exited.
                }
                catch (InvalidOperationException)
                {
                    // The shell's child already exited.
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // The shell's child already exited between lookup and termination.
                }
            }
        }
    }

    [Fact]
    public async Task Runner_UnclosedOutputPipesAfterRootExitStopsBeforeFollowUpCommands()
    {
        var repositoryPath = Path.Combine(tempRoot, "pipe-hang-library", "repo");
        var gitDirectory = Path.Combine(repositoryPath, ".git");
        Directory.CreateDirectory(gitDirectory);
        var lockPath = Path.Combine(gitDirectory, "index.lock");
        File.WriteAllText(lockPath, string.Empty);
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow.AddHours(-1));

        var repository = new RepositoryDescriptor(repositoryPath, "repo", string.Empty, RemoteUrl: null);
        var request = new GitPullerRunRequest(
            new GitPullerOptions
            {
                PullFfOnly = false,
                SyncAllBranches = false,
                StaleGitLockAge = TimeSpan.Zero
            },
            new RepositoryInventory(Path.GetDirectoryName(repositoryPath)!, [repository]));
        var ownerProbe = new RecordingOwnerProbe();
        var lockRecovery = new GitLockRecoveryService(ownerProbe, () => DateTimeOffset.UtcNow);
        var neverDraining = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        var launcher = new FakeGitProcessLauncher(_ => new FakeGitProcessSession(
            waitForExit: _ => true,
            terminate: UnconfirmedTermination,
            standardOutput: neverDraining,
            standardError: neverDraining,
            waitForTreeExit: true,
            supportsProcessTreeConfirmation: true));
        var executor = new GitCommandExecutor(processLauncher: launcher);
        var backoffs = new List<int>();
        var runner = new GitPullerRunner(
            executor,
            (_, _, _, _) => new RemoteRefsSnapshot(true, new Dictionary<string, string>(), string.Empty),
            (delay, _) => backoffs.Add(delay),
            lockRecoveryService: lockRecovery);

        var result = await runner.RunRepositoryAsync(request, repositoryPath, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        Assert.Empty(backoffs);
        Assert.Single(ownerProbe.LockPaths); // Startup inspection only; undrained output blocks cleanup.
        Assert.True(File.Exists(lockPath));
        Assert.Contains(result.Logs, log => log.IsError && log.Text.Contains("process tree", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Logs, log => log.IsError && log.Text.Contains("Job Object had reported no active processes", StringComparison.Ordinal));
        Assert.Single(result.Operations);
        Assert.True(result.Operations[0].RootProcessExitConfirmed);
        Assert.True(result.Operations[0].ProcessTreeConfirmationAttempted);
        Assert.False(result.Operations[0].ProcessTreeExitConfirmed);
        Assert.Contains(result.Logs, log => log.IsError && log.Text.Contains("did not reach EOF", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task WindowsJobLauncher_TerminatesRootAndDescendantProcessesAsOneJob()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            WorkingDirectory = tempRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("start \"\" /b ping -n 20 127.0.0.1 >nul & ping -n 20 127.0.0.1 >nul");

        using var process = new WindowsJobGitProcessLauncher().Start(startInfo);
        Assert.False(process.WaitForExit(300));

        var termination = process.TerminateAndConfirm(TimeSpan.FromSeconds(5));

        Assert.True(termination.TerminationRequested);
        var terminationDetails = $"Termination requested: {termination.TerminationRequested}; root exited: {termination.RootProcessExitConfirmed}; tree exited: {termination.ProcessTreeExitConfirmed}; reason: {termination.ConfirmationFailureReason}";
        Assert.True(termination.RootProcessExitConfirmed, terminationDetails);
        Assert.True(termination.ProcessTreeExitConfirmed, terminationDetails);
        await Task.WhenAll(process.StandardOutput, process.StandardError).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Runner_UnconfirmedTimeoutStopsBeforeRetryOrFurtherGitCommands()
    {
        var repositoryPath = Path.Combine(tempRoot, "library", "repo");
        var gitDirectory = Path.Combine(repositoryPath, ".git");
        Directory.CreateDirectory(gitDirectory);
        var lockPath = Path.Combine(gitDirectory, "index.lock");
        File.WriteAllText(lockPath, string.Empty);
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow.AddHours(-1));

        var repository = new RepositoryDescriptor(repositoryPath, "repo", string.Empty, RemoteUrl: null);
        var request = new GitPullerRunRequest(
            new GitPullerOptions
            {
                PullFfOnly = false,
                SyncAllBranches = false,
                StaleGitLockAge = TimeSpan.Zero
            },
            new RepositoryInventory(Path.GetDirectoryName(repositoryPath)!, [repository]));
        var ownerProbe = new RecordingOwnerProbe();
        var lockRecovery = new GitLockRecoveryService(ownerProbe, () => DateTimeOffset.UtcNow);
        var executor = new OneShotTimeoutExecutor();
        var backoffs = new List<int>();
        var runner = new GitPullerRunner(
            executor,
            (_, _, _, _) => new RemoteRefsSnapshot(true, new Dictionary<string, string>(), string.Empty),
            (delay, _) => backoffs.Add(delay),
            lockRecoveryService: lockRecovery);

        var result = await runner.RunRepositoryAsync(request, repositoryPath, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        Assert.Single(executor.Requests);
        Assert.Empty(backoffs);
        Assert.Single(ownerProbe.LockPaths); // Startup inspection only; timeout does not start lock cleanup.
        Assert.True(File.Exists(lockPath));
        Assert.Contains(result.Logs, log => log.IsError && log.Text.Contains("Stopped this repository", StringComparison.Ordinal));
        Assert.Single(result.Operations);
        Assert.True(result.Operations[0].TimedOut);
        Assert.True(result.Operations[0].ProcessTreeConfirmationAttempted);
        Assert.True(result.Operations[0].RootProcessExitConfirmed);
        Assert.False(result.Operations[0].ProcessTreeExitConfirmed);
    }

    [Fact]
    public void CloneTimeoutWithUnconfirmedTree_LeavesPartialTargetUntouched()
    {
        var libraryRoot = Path.Combine(tempRoot, "clone-timeout");
        var launcher = new FakeGitProcessLauncher(startInfo =>
        {
            var targetPath = startInfo.ArgumentList[2];
            Directory.CreateDirectory(targetPath);
            File.WriteAllText(Path.Combine(targetPath, "partial.tmp"), "written by simulated Git");
            return new FakeGitProcessSession(waitForExit: _ => false, terminate: () => UnconfirmedTermination());
        });
        var service = new RepositoryCloneService(launcher);
        var request = new RepositoryAddRequest(libraryRoot, "plugins", "https://example.com/owner/repo.git");

        var result = service.Clone(request, new GitPullerOptions { GitTimeoutMilliseconds = 1 });

        Assert.False(result.Succeeded);
        Assert.NotNull(result.GitResult);
        Assert.True(result.GitResult!.Operations.Single().TimedOut);
        Assert.False(result.GitResult.Operations.Single().ProcessTreeExitConfirmed);
        Assert.True(File.Exists(Path.Combine(result.Preview.TargetPath, "partial.tmp")));
    }

    [Fact]
    public void CloneUndrainedOutputAfterRootExit_ReturnsFailureAndRetainsPartialTarget()
    {
        var libraryRoot = Path.Combine(tempRoot, "clone-pipe-hang");
        var neverDraining = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        var launcher = new FakeGitProcessLauncher(startInfo =>
        {
            var targetPath = startInfo.ArgumentList[2];
            Directory.CreateDirectory(targetPath);
            File.WriteAllText(Path.Combine(targetPath, "partial.tmp"), "written by simulated Git");
            return new FakeGitProcessSession(
                waitForExit: _ => true,
                terminate: UnconfirmedTermination,
                standardOutput: neverDraining,
                standardError: neverDraining);
        });
        var service = new RepositoryCloneService(launcher);
        var request = new RepositoryAddRequest(libraryRoot, "plugins", "https://example.com/owner/repo.git");

        var result = service.Clone(request, new GitPullerOptions { GitTimeoutMilliseconds = 10_000 });

        Assert.False(result.Succeeded);
        Assert.NotNull(result.GitResult);
        Assert.True(result.GitResult!.Operations.Single().ProcessTreeConfirmationAttempted);
        Assert.False(result.GitResult.Operations.Single().ProcessTreeExitConfirmed);
        Assert.Contains(result.GitResult.Logs, log => log.IsError && log.Text.Contains("did not reach EOF", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(result.Preview.TargetPath, "partial.tmp")));
    }

    [Fact]
    public void CloneCancellationWithUnconfirmedTree_LeavesPartialTargetUntouched()
    {
        using var cancellation = new CancellationTokenSource();
        FakeGitProcessSession? session = null;
        var launcher = new FakeGitProcessLauncher(startInfo =>
        {
            var targetPath = startInfo.ArgumentList[2];
            Directory.CreateDirectory(targetPath);
            File.WriteAllText(Path.Combine(targetPath, "partial.tmp"), "written by simulated Git");
            session = new FakeGitProcessSession(
                waitForExit: _ =>
                {
                    cancellation.Cancel();
                    return false;
                },
                terminate: UnconfirmedTermination);
            return session;
        });
        var service = new RepositoryCloneService(launcher);
        var request = new RepositoryAddRequest(Path.Combine(tempRoot, "clone-cancel"), "plugins", "https://example.com/owner/repo.git");
        var preview = service.Preview(request);

        Assert.ThrowsAny<OperationCanceledException>(() => service.Clone(request, new GitPullerOptions(), cancellation.Token));

        Assert.NotNull(session);
        Assert.True(session!.TerminationWasRequested);
        Assert.True(File.Exists(Path.Combine(preview.TargetPath, "partial.tmp")));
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

    private ProcessStartInfo CreateGitStartInfo(string argument)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = tempRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static ProcessTerminationResult UnconfirmedTermination() => new(
        TerminationRequested: true,
        RootProcessExitConfirmed: true,
        ProcessTreeExitConfirmed: false,
        ConfirmationFailureReason: "Test session intentionally cannot confirm its process tree.")
    {
        ConfirmationAttempted = true
    };

    private sealed class OneShotTimeoutExecutor : IGitCommandExecutor
    {
        public List<GitCommandRequest> Requests { get; } = [];

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Add(request);
            var now = DateTimeOffset.UtcNow;
            return new GitCommandExecutionResult
            {
                ExitCode = -1,
                Output = "simulated Git timeout",
                StartedAt = now,
                CompletedAt = now,
                TimedOut = true,
                ProcessStarted = true,
                Outcome = GitCommandOutcome.Timeout,
                ProcessTermination = UnconfirmedTermination()
            };
        }
    }

    private sealed class RecordingOwnerProbe : IGitLockOwnerProbe
    {
        public List<string> LockPaths { get; } = [];

        public GitLockOwnerAssessment AcquireDeletionLease(string repoPath, string lockPath)
        {
            LockPaths.Add(lockPath);
            return new GitLockOwnerAssessment(
                GitLockOwnerState.Unknown,
                DeletionLease: null,
                "No safe owner-free evidence in runner test.");
        }
    }

    private sealed class FakeGitProcessLauncher(Func<ProcessStartInfo, IGitProcessSession> createSession) : IGitProcessLauncher
    {
        public IGitProcessSession Start(ProcessStartInfo startInfo) => createSession(startInfo);
    }

    private sealed class FakeGitProcessSession : IGitProcessSession
    {
        private readonly Func<int, bool> waitForExit;
        private readonly Func<ProcessTerminationResult> terminate;
        private readonly bool waitForTreeExit;
        private readonly bool supportsProcessTreeConfirmation;

        public FakeGitProcessSession(
            Func<int, bool> waitForExit,
            Func<ProcessTerminationResult> terminate,
            Task<string>? standardOutput = null,
            Task<string>? standardError = null,
            bool waitForTreeExit = false,
            bool supportsProcessTreeConfirmation = false)
        {
            this.waitForExit = waitForExit;
            this.terminate = terminate;
            StandardOutput = standardOutput ?? Task.FromResult(string.Empty);
            StandardError = standardError ?? Task.FromResult(string.Empty);
            this.waitForTreeExit = waitForTreeExit;
            this.supportsProcessTreeConfirmation = supportsProcessTreeConfirmation;
        }

        public Task<string> StandardOutput { get; }
        public Task<string> StandardError { get; }
        public bool TerminationWasRequested { get; private set; }
        public int ExitCode => -1;

        public void WriteStandardInput(string value)
        {
        }

        public void CloseStandardInput()
        {
        }

        public bool WaitForExit(int timeoutMilliseconds) => waitForExit(timeoutMilliseconds);

        public bool WaitForTreeExit(TimeSpan timeout, out string? failureReason)
        {
            failureReason = waitForTreeExit ? null : "Fake session does not report tree completion.";
            return waitForTreeExit;
        }

        public bool SupportsProcessTreeConfirmation => supportsProcessTreeConfirmation;

        public ProcessTerminationResult TerminateAndConfirm(TimeSpan waitTimeout)
        {
            TerminationWasRequested = true;
            return terminate();
        }

        public void Dispose()
        {
        }
    }
}
