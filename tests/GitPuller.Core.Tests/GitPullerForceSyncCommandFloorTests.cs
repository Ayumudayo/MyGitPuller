using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitPullerForceSyncCommandFloorTests : IDisposable
{
    private const string OriginHeadCommand = "symbolic-ref -q --short refs/remotes/origin/HEAD";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "MyGitPuller.ForceSync.Tests-" + Guid.NewGuid().ToString("N"));
    private readonly string isolatedGlobalConfig;

    public GitPullerForceSyncCommandFloorTests()
    {
        Directory.CreateDirectory(tempRoot);
        isolatedGlobalConfig = Path.Combine(tempRoot, "global.gitconfig");
        File.WriteAllText(isolatedGlobalConfig, string.Empty, Utf8NoBom);
    }

    [Theory]
    [InlineData(RepositoryState.UnchangedClean)]
    [InlineData(RepositoryState.TrackedDirty)]
    [InlineData(RepositoryState.Staged)]
    [InlineData(RepositoryState.Conflicted)]
    [InlineData(RepositoryState.UntrackedAndIgnored)]
    [InlineData(RepositoryState.UntrackedObstruction)]
    [InlineData(RepositoryState.UntrackedDirectoryObstruction)]
    [InlineData(RepositoryState.WrongBranch)]
    [InlineData(RepositoryState.DetachedHead)]
    [InlineData(RepositoryState.MissingTargetBranch)]
    [InlineData(RepositoryState.DivergedTargetBranch)]
    public async Task ForceSync_StateMatrix_RetainsFiveCommandFloorAndRepairsPrimaryWorktree(RepositoryState state)
    {
        var fixture = CreateRepositoryFixture();
        ArrangeState(fixture, state);
        var executor = new RecordingGitExecutor(isolatedGlobalConfig);
        var runner = CreateRunner(executor, fixture.RepositoryPath, cleanUntracked: true);

        var result = await runner.Runner.RunRepositoryAsync(
            runner.Request,
            fixture.RepositoryPath,
            progress: null,
            CancellationToken.None);

        Assert.False(result.Failed);
        AssertFiveCommandFloor(executor.Requests, expectedBranch: "main", expectedRemoteRef: "origin/main");
        AssertNoStatusShortcut(executor.Requests);
        AssertPrimaryWorktreeMatchesOrigin(fixture.RepositoryPath, expectWorktreeClean: true);
        Assert.False(File.Exists(Path.Combine(fixture.RepositoryPath, ".git", "MERGE_HEAD")));
    }

    [Fact]
    public async Task ForceSync_CleanUntrackedFalse_RetainsCheckoutAndResetWithoutEitherClean()
    {
        var fixture = CreateRepositoryFixture();
        WriteText(Path.Combine(fixture.RepositoryPath, "tracked.txt"), "dirty tracked bytes\n");
        WriteText(Path.Combine(fixture.RepositoryPath, "keep-untracked.txt"), "keep me\n");
        WriteText(Path.Combine(fixture.RepositoryPath, "ignored-keep.tmp"), "keep ignored\n");
        var executor = new RecordingGitExecutor(isolatedGlobalConfig);
        var runner = CreateRunner(executor, fixture.RepositoryPath, cleanUntracked: false);

        var result = await runner.Runner.RunRepositoryAsync(
            runner.Request,
            fixture.RepositoryPath,
            progress: null,
            CancellationToken.None);

        Assert.False(result.Failed);
        AssertThreeCommandFloorWithoutClean(executor.Requests, expectedBranch: "main", expectedRemoteRef: "origin/main");
        AssertNoStatusShortcut(executor.Requests);
        AssertPrimaryRefAndTrackedBytesMatchOrigin(fixture.RepositoryPath);
        Assert.True(File.Exists(Path.Combine(fixture.RepositoryPath, "keep-untracked.txt")));
        Assert.True(File.Exists(Path.Combine(fixture.RepositoryPath, "ignored-keep.tmp")));
    }

    [Fact]
    public async Task ForceSync_PostCheckoutHookSmudgeFilterAndExternalWriter_AreRepairedByResetAndPostClean()
    {
        var fixture = CreateRepositoryFixture();
        InstallAdversarialHookAndFilter(fixture.RepositoryPath);
        File.Delete(Path.Combine(fixture.RepositoryPath, "filtered.txt"));

        using var releaseExternalWriter = new ManualResetEventSlim();
        using var externalWriterCompleted = new ManualResetEventSlim();
        var externalWriter = Task.Run(() =>
        {
            Assert.True(releaseExternalWriter.Wait(TimeSpan.FromSeconds(10)));
            WriteText(Path.Combine(fixture.RepositoryPath, "external-writer.tmp"), "external writer\n");
            WriteText(Path.Combine(fixture.RepositoryPath, ".git", "external-writer-ran"), "ran\n");
            externalWriterCompleted.Set();
        });
        var executor = new RecordingGitExecutor(
            isolatedGlobalConfig,
            afterActualCommand: (request, executionResult) =>
            {
                if (executionResult.ExitCode == 0 && ArgumentsEqual(request, "reset", "--hard", "origin/main"))
                {
                    releaseExternalWriter.Set();
                    Assert.True(externalWriterCompleted.Wait(TimeSpan.FromSeconds(10)));
                }
            });
        var runner = CreateRunner(executor, fixture.RepositoryPath, cleanUntracked: true);

        var result = await runner.Runner.RunRepositoryAsync(
            runner.Request,
            fixture.RepositoryPath,
            progress: null,
            CancellationToken.None);
        await externalWriter;

        Assert.False(result.Failed);
        AssertFiveCommandFloor(executor.Requests, expectedBranch: "main", expectedRemoteRef: "origin/main");
        AssertNoStatusShortcut(executor.Requests);
        Assert.True(File.Exists(Path.Combine(fixture.RepositoryPath, ".git", "post-checkout-ran")));
        Assert.True(File.Exists(Path.Combine(fixture.RepositoryPath, ".git", "smudge-filter-ran")));
        Assert.True(File.Exists(Path.Combine(fixture.RepositoryPath, ".git", "external-writer-ran")));
        Assert.False(File.Exists(Path.Combine(fixture.RepositoryPath, "hook-untracked.tmp")));
        Assert.False(File.Exists(Path.Combine(fixture.RepositoryPath, "ignored-hook.tmp")));
        Assert.False(Directory.Exists(Path.Combine(fixture.RepositoryPath, "ignored-dir")));
        Assert.False(File.Exists(Path.Combine(fixture.RepositoryPath, "filter-side-effect.tmp")));
        Assert.False(File.Exists(Path.Combine(fixture.RepositoryPath, "external-writer.tmp")));
        AssertPrimaryWorktreeMatchesOrigin(fixture.RepositoryPath, expectWorktreeClean: true);
        Assert.False(File.Exists(Path.Combine(fixture.RepositoryPath, ".git", "MERGE_HEAD")));
    }

    [Fact]
    public async Task ForceSync_MissingOriginHead_FailsBeforeAnyDestructiveWorktreeCommand()
    {
        var fixture = CreateRepositoryFixture();
        RunGit(fixture.RepositoryPath, "remote", "set-head", "origin", "-d");
        WriteText(Path.Combine(fixture.RepositoryPath, "tracked.txt"), "must remain dirty\n");
        WriteText(Path.Combine(fixture.RepositoryPath, "must-remain-untracked.txt"), "must remain\n");
        var executor = new RecordingGitExecutor(isolatedGlobalConfig);
        var runner = CreateRunner(executor, fixture.RepositoryPath, cleanUntracked: true);

        var result = await runner.Runner.RunRepositoryAsync(
            runner.Request,
            fixture.RepositoryPath,
            progress: null,
            CancellationToken.None);

        Assert.True(result.Failed);
        var worktreeRequests = WorktreeRequests(executor.Requests);
        var originHead = Assert.Single(worktreeRequests);
        Assert.Equal(OriginHeadCommand, originHead.RawArguments);
        Assert.Contains(result.Logs, log => log.IsError && log.Text.Contains("origin/HEAD", StringComparison.Ordinal));
        AssertNoStatusShortcut(executor.Requests);
        Assert.Equal("must remain dirty\n", File.ReadAllText(Path.Combine(fixture.RepositoryPath, "tracked.txt"), Utf8NoBom));
        Assert.True(File.Exists(Path.Combine(fixture.RepositoryPath, "must-remain-untracked.txt")));
    }

    [Fact]
    public async Task ForceSync_CheckoutFailure_StopsBeforeResetAndPostCleanWithExistingDiagnostic()
    {
        var fixture = CreateRepositoryFixture();
        var executor = new RecordingGitExecutor(
            isolatedGlobalConfig,
            intercept: request => ArgumentsEqual(request, "checkout", "-f", "-B", "main", "origin/main")
                ? SyntheticResult(request, 1, "injected checkout failure")
                : null);
        var runner = CreateRunner(executor, fixture.RepositoryPath, cleanUntracked: true);

        var result = await runner.Runner.RunRepositoryAsync(
            runner.Request,
            fixture.RepositoryPath,
            progress: null,
            CancellationToken.None);

        Assert.True(result.Failed);
        Assert.Collection(
            WorktreeRequests(executor.Requests),
            request => Assert.Equal(OriginHeadCommand, request.RawArguments),
            request => Assert.True(ArgumentsEqual(request, "clean", "-fdx")),
            request => Assert.True(ArgumentsEqual(request, "checkout", "-f", "-B", "main", "origin/main")));
        Assert.Contains(result.Logs, log => log.IsError && log.Text.Contains("Force sync checkout failed", StringComparison.Ordinal));
        AssertNoStatusShortcut(executor.Requests);
    }

    [Fact]
    public async Task ForceSync_ResetFailure_StopsBeforePostCleanWithExistingDiagnostic()
    {
        var fixture = CreateRepositoryFixture();
        var executor = new RecordingGitExecutor(
            isolatedGlobalConfig,
            intercept: request => ArgumentsEqual(request, "reset", "--hard", "origin/main")
                ? SyntheticResult(request, 1, "injected reset failure")
                : null);
        var runner = CreateRunner(executor, fixture.RepositoryPath, cleanUntracked: true);

        var result = await runner.Runner.RunRepositoryAsync(
            runner.Request,
            fixture.RepositoryPath,
            progress: null,
            CancellationToken.None);

        Assert.True(result.Failed);
        Assert.Collection(
            WorktreeRequests(executor.Requests),
            request => Assert.Equal(OriginHeadCommand, request.RawArguments),
            request => Assert.True(ArgumentsEqual(request, "clean", "-fdx")),
            request => Assert.True(ArgumentsEqual(request, "checkout", "-f", "-B", "main", "origin/main")),
            request => Assert.True(ArgumentsEqual(request, "reset", "--hard", "origin/main")));
        Assert.Contains(result.Logs, log => log.IsError && log.Text.Contains("Force sync reset failed", StringComparison.Ordinal));
        AssertNoStatusShortcut(executor.Requests);
    }

    [Fact]
    public async Task ForceSync_CleanFailuresRemainWarningsAndDoNotRemoveEitherCleanFromFloor()
    {
        var fixture = CreateRepositoryFixture();
        var executor = new RecordingGitExecutor(
            isolatedGlobalConfig,
            intercept: request => ArgumentsEqual(request, "clean", "-fdx")
                ? SyntheticResult(request, 1, "injected clean failure")
                : null);
        var runner = CreateRunner(executor, fixture.RepositoryPath, cleanUntracked: true);

        var result = await runner.Runner.RunRepositoryAsync(
            runner.Request,
            fixture.RepositoryPath,
            progress: null,
            CancellationToken.None);

        Assert.False(result.Failed);
        AssertFiveCommandFloor(executor.Requests, expectedBranch: "main", expectedRemoteRef: "origin/main");
        Assert.Equal(
            2,
            result.Logs.Count(log => log.IsWarning && log.Text.Contains("git clean failed", StringComparison.Ordinal)));
        AssertNoStatusShortcut(executor.Requests);
    }

    public void Dispose()
    {
        try
        {
            if (!Directory.Exists(tempRoot))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            foreach (var directory in Directory.EnumerateDirectories(tempRoot, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length))
            {
                File.SetAttributes(directory, FileAttributes.Normal);
            }

            Directory.Delete(tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    private RunnerFixture CreateRunner(
        RecordingGitExecutor executor,
        string repositoryPath,
        bool cleanUntracked)
    {
        var repository = new RepositoryDescriptor(repositoryPath, "repo", string.Empty, RemoteUrl: null);
        var options = new GitPullerOptions
        {
            ForceSync = true,
            CleanUntracked = cleanUntracked,
            PullFfOnly = true,
            SyncAllBranches = false,
            InitMissingSubmodules = false,
            MaxDegreeOfParallelism = 1
        };
        var request = new GitPullerRunRequest(
            options,
            new RepositoryInventory(Path.GetDirectoryName(repositoryPath)!, [repository]));
        var runner = new GitPullerRunner(
            executor,
            (_, _, _, _) => new GitPullerRunner.RemoteRefsSnapshot(
                Succeeded: true,
                new Dictionary<string, string>(StringComparer.Ordinal),
                string.Empty));
        return new RunnerFixture(runner, request);
    }

    private RepositoryFixture CreateRepositoryFixture()
    {
        var caseRoot = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
        var remotePath = Path.Combine(caseRoot, "remote.git");
        var seedPath = Path.Combine(caseRoot, "seed");
        var repositoryPath = Path.Combine(caseRoot, "repository with spaces");
        Directory.CreateDirectory(caseRoot);

        RunGit(caseRoot, "init", "--bare", remotePath);
        RunGit(caseRoot, "clone", remotePath, seedPath);
        ConfigureRepository(seedPath);
        RunGit(seedPath, "checkout", "-b", "main");
        WriteText(Path.Combine(seedPath, ".gitignore"), "ignored*.tmp\nignored-dir/\n");
        WriteText(Path.Combine(seedPath, ".gitattributes"), "filtered.txt filter=sideeffect\n");
        WriteText(Path.Combine(seedPath, "tracked.txt"), "remote tracked bytes\n");
        WriteText(Path.Combine(seedPath, "conflict.txt"), "conflict base\n");
        WriteText(Path.Combine(seedPath, "filtered.txt"), "filtered base\n");
        RunGit(seedPath, "add", "--all");
        RunGit(seedPath, "commit", "-m", "initial main");
        RunGit(seedPath, "push", "-u", "origin", "main");
        RunGit(remotePath, "symbolic-ref", "HEAD", "refs/heads/main");

        RunGit(caseRoot, "clone", "--no-local", "--branch", "main", remotePath, repositoryPath);
        ConfigureRepository(repositoryPath);
        RunGit(repositoryPath, "remote", "set-head", "origin", "-a");
        return new RepositoryFixture(remotePath, seedPath, repositoryPath);
    }

    private void ArrangeState(RepositoryFixture fixture, RepositoryState state)
    {
        switch (state)
        {
            case RepositoryState.UnchangedClean:
                return;

            case RepositoryState.TrackedDirty:
                WriteText(Path.Combine(fixture.RepositoryPath, "tracked.txt"), "dirty tracked bytes\n");
                return;

            case RepositoryState.Staged:
                WriteText(Path.Combine(fixture.RepositoryPath, "tracked.txt"), "staged tracked bytes\n");
                RunGit(fixture.RepositoryPath, "add", "tracked.txt");
                return;

            case RepositoryState.Conflicted:
                WriteText(Path.Combine(fixture.RepositoryPath, "conflict.txt"), "local conflict bytes\n");
                RunGit(fixture.RepositoryPath, "add", "conflict.txt");
                RunGit(fixture.RepositoryPath, "commit", "-m", "local conflict side");
                WriteText(Path.Combine(fixture.SeedPath, "conflict.txt"), "remote conflict bytes\n");
                RunGit(fixture.SeedPath, "add", "conflict.txt");
                RunGit(fixture.SeedPath, "commit", "-m", "remote conflict side");
                RunGit(fixture.SeedPath, "push", "origin", "main");
                RunGit(fixture.RepositoryPath, "fetch", "origin");
                var merge = TryRunGit(fixture.RepositoryPath, "merge", "origin/main");
                Assert.NotEqual(0, merge.ExitCode);
                Assert.False(string.IsNullOrWhiteSpace(RunGit(fixture.RepositoryPath, "ls-files", "-u").StandardOutput));
                return;

            case RepositoryState.UntrackedAndIgnored:
                WriteText(Path.Combine(fixture.RepositoryPath, "loose.txt"), "untracked file\n");
                WriteText(Path.Combine(fixture.RepositoryPath, "loose-dir", "item.txt"), "untracked directory\n");
                WriteText(Path.Combine(fixture.RepositoryPath, "ignored-state.tmp"), "ignored file\n");
                WriteText(Path.Combine(fixture.RepositoryPath, "ignored-dir", "item.txt"), "ignored directory\n");
                return;

            case RepositoryState.UntrackedObstruction:
                WriteText(Path.Combine(fixture.SeedPath, "incoming", "tracked.txt"), "incoming remote path\n");
                RunGit(fixture.SeedPath, "add", "incoming/tracked.txt");
                RunGit(fixture.SeedPath, "commit", "-m", "add incoming tracked path");
                RunGit(fixture.SeedPath, "push", "origin", "main");
                RunGit(fixture.RepositoryPath, "fetch", "origin");
                WriteText(Path.Combine(fixture.RepositoryPath, "incoming"), "untracked obstruction\n");
                return;

            case RepositoryState.UntrackedDirectoryObstruction:
                WriteText(Path.Combine(fixture.SeedPath, "incoming-file.txt"), "incoming remote file\n");
                RunGit(fixture.SeedPath, "add", "incoming-file.txt");
                RunGit(fixture.SeedPath, "commit", "-m", "add incoming tracked file");
                RunGit(fixture.SeedPath, "push", "origin", "main");
                RunGit(fixture.RepositoryPath, "fetch", "origin");
                WriteText(Path.Combine(fixture.RepositoryPath, "incoming-file.txt", "obstruction.txt"), "untracked directory obstruction\n");
                return;

            case RepositoryState.WrongBranch:
                RunGit(fixture.RepositoryPath, "checkout", "-b", "wrong-branch");
                return;

            case RepositoryState.DetachedHead:
                RunGit(fixture.RepositoryPath, "checkout", "--detach", "HEAD");
                return;

            case RepositoryState.MissingTargetBranch:
                RunGit(fixture.RepositoryPath, "checkout", "--detach", "HEAD");
                RunGit(fixture.RepositoryPath, "branch", "-D", "main");
                return;

            case RepositoryState.DivergedTargetBranch:
                WriteText(Path.Combine(fixture.RepositoryPath, "local-diverged.txt"), "local-only commit\n");
                RunGit(fixture.RepositoryPath, "add", "local-diverged.txt");
                RunGit(fixture.RepositoryPath, "commit", "-m", "diverged local main");
                WriteText(Path.Combine(fixture.SeedPath, "remote-diverged.txt"), "remote-only commit\n");
                RunGit(fixture.SeedPath, "add", "remote-diverged.txt");
                RunGit(fixture.SeedPath, "commit", "-m", "diverged remote main");
                RunGit(fixture.SeedPath, "push", "origin", "main");
                RunGit(fixture.RepositoryPath, "fetch", "origin");
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, null);
        }
    }

    private void InstallAdversarialHookAndFilter(string repositoryPath)
    {
        var gitDirectory = Path.Combine(repositoryPath, ".git");
        var hook = Path.Combine(gitDirectory, "hooks", "post-checkout");
        WriteText(
            hook,
            "#!/bin/sh\n"
            + "printf 'hook mutation\\n' > tracked.txt\n"
            + "printf 'hook untracked\\n' > hook-untracked.tmp\n"
            + "printf 'hook ignored\\n' > ignored-hook.tmp\n"
            + "mkdir -p ignored-dir\n"
            + "printf 'hook ignored dir\\n' > ignored-dir/item.tmp\n"
            + "printf 'ran\\n' >> .git/post-checkout-ran\n"
            + "exit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                hook,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var filter = Path.Combine(gitDirectory, "filter-smudge.sh");
        WriteText(
            filter,
            "#!/bin/sh\n"
            + "cat\n"
            + "printf 'filter side effect\\n' > filter-side-effect.tmp\n"
            + "printf 'ran\\n' >> .git/smudge-filter-ran\n");
        RunGit(repositoryPath, "config", "filter.sideeffect.clean", "cat");
        RunGit(repositoryPath, "config", "filter.sideeffect.smudge", "sh .git/filter-smudge.sh");
        RunGit(repositoryPath, "config", "filter.sideeffect.required", "true");
    }

    private void AssertPrimaryWorktreeMatchesOrigin(string repositoryPath, bool expectWorktreeClean)
    {
        AssertPrimaryRefAndTrackedBytesMatchOrigin(repositoryPath);
        if (expectWorktreeClean)
        {
            var status = RunGit(repositoryPath, "status", "--porcelain=v1", "--untracked-files=all", "--ignored");
            Assert.True(string.IsNullOrWhiteSpace(status.StandardOutput), status.StandardOutput);
        }
    }

    private void AssertPrimaryRefAndTrackedBytesMatchOrigin(string repositoryPath)
    {
        Assert.Equal("main", RunGit(repositoryPath, "symbolic-ref", "--short", "HEAD").StandardOutput.Trim());
        Assert.Equal(
            RunGit(repositoryPath, "rev-parse", "origin/main").StandardOutput.Trim(),
            RunGit(repositoryPath, "rev-parse", "HEAD").StandardOutput.Trim());
        Assert.Equal(0, TryRunGit(repositoryPath, "diff", "--exit-code", "origin/main", "--", ".").ExitCode);
        Assert.Equal(0, TryRunGit(repositoryPath, "diff", "--cached", "--exit-code", "origin/main", "--", ".").ExitCode);
    }

    private static void AssertFiveCommandFloor(
        IEnumerable<GitCommandRequest> requests,
        string expectedBranch,
        string expectedRemoteRef)
    {
        Assert.Collection(
            WorktreeRequests(requests),
            request => Assert.Equal(OriginHeadCommand, request.RawArguments),
            request => Assert.True(ArgumentsEqual(request, "clean", "-fdx")),
            request => Assert.True(ArgumentsEqual(request, "checkout", "-f", "-B", expectedBranch, expectedRemoteRef)),
            request => Assert.True(ArgumentsEqual(request, "reset", "--hard", expectedRemoteRef)),
            request => Assert.True(ArgumentsEqual(request, "clean", "-fdx")));
    }

    private static void AssertThreeCommandFloorWithoutClean(
        IEnumerable<GitCommandRequest> requests,
        string expectedBranch,
        string expectedRemoteRef)
    {
        Assert.Collection(
            WorktreeRequests(requests),
            request => Assert.Equal(OriginHeadCommand, request.RawArguments),
            request => Assert.True(ArgumentsEqual(request, "checkout", "-f", "-B", expectedBranch, expectedRemoteRef)),
            request => Assert.True(ArgumentsEqual(request, "reset", "--hard", expectedRemoteRef)));
    }

    private static void AssertNoStatusShortcut(IEnumerable<GitCommandRequest> requests)
    {
        Assert.DoesNotContain(
            requests,
            request => request.Arguments?.FirstOrDefault()?.Equals("status", StringComparison.Ordinal) == true
                || request.RawArguments?.StartsWith("status ", StringComparison.Ordinal) == true
                || string.Equals(request.RawArguments, "status", StringComparison.Ordinal));
    }

    private static GitCommandRequest[] WorktreeRequests(IEnumerable<GitCommandRequest> requests)
    {
        return requests.Where(request => request.Category == GitCommandCategory.Worktree).ToArray();
    }

    private void ConfigureRepository(string repositoryPath)
    {
        RunGit(repositoryPath, "config", "user.name", "ForceSync Test User");
        RunGit(repositoryPath, "config", "user.email", "force-sync@example.invalid");
        RunGit(repositoryPath, "config", "commit.gpgSign", "false");
        RunGit(repositoryPath, "config", "core.autocrlf", "false");
        RunGit(repositoryPath, "config", "core.fileMode", "false");
        RunGit(repositoryPath, "config", "maintenance.auto", "false");
    }

    private GitProcessResult RunGit(string workingDirectory, params string[] arguments)
    {
        var result = TryRunGit(workingDirectory, arguments);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed ({result.ExitCode}) in {workingDirectory}\n{result.Output}");
        }

        return result;
    }

    private GitProcessResult TryRunGit(string workingDirectory, params string[] arguments)
    {
        return ExecuteGit(workingDirectory, arguments, rawArguments: null, timeoutMilliseconds: 30_000, isolatedGlobalConfig);
    }

    private static GitProcessResult ExecuteGit(
        string workingDirectory,
        IReadOnlyList<string>? arguments,
        string? rawArguments,
        int timeoutMilliseconds,
        string globalConfigPath)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = globalConfigPath;
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (arguments != null)
        {
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
        }
        else
        {
            startInfo.Arguments = rawArguments ?? string.Empty;
        }

        using var process = new Process { StartInfo = startInfo };
        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var exited = process.WaitForExit(timeoutMilliseconds);
        if (!exited)
        {
            process.Kill(entireProcessTree: true);
        }

        Task.WaitAll(stdout, stderr);
        stopwatch.Stop();
        var exitCode = exited ? process.ExitCode : -1;
        var standardOutput = stdout.Result;
        var standardError = stderr.Result;
        return new GitProcessResult(
            exitCode,
            standardOutput,
            standardError,
            (standardOutput + "\n" + standardError).Trim(),
            startedAt,
            stopwatch.Elapsed,
            TimedOut: !exited);
    }

    private static GitCommandExecutionResult SyntheticResult(
        GitCommandRequest request,
        int exitCode,
        string output)
    {
        var now = DateTimeOffset.UtcNow;
        return new GitCommandExecutionResult
        {
            ExitCode = exitCode,
            Output = output,
            StandardOutput = exitCode == 0 ? output : string.Empty,
            StandardError = exitCode == 0 ? string.Empty : output,
            StartedAt = now,
            CompletedAt = now,
            Elapsed = TimeSpan.Zero,
            ProcessStarted = true,
            ActiveCommandCount = 1,
            Outcome = exitCode == 0 ? GitCommandOutcome.Success : GitCommandOutcome.Failure
        };
    }

    private static bool ArgumentsEqual(GitCommandRequest request, params string[] expected)
    {
        return request.Arguments?.SequenceEqual(expected, StringComparer.Ordinal) == true;
    }

    private static void WriteText(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents, Utf8NoBom);
    }

    public enum RepositoryState
    {
        UnchangedClean,
        TrackedDirty,
        Staged,
        Conflicted,
        UntrackedAndIgnored,
        UntrackedObstruction,
        UntrackedDirectoryObstruction,
        WrongBranch,
        DetachedHead,
        MissingTargetBranch,
        DivergedTargetBranch
    }

    private sealed record RepositoryFixture(string RemotePath, string SeedPath, string RepositoryPath);
    private sealed record RunnerFixture(GitPullerRunner Runner, GitPullerRunRequest Request);
    private sealed record GitProcessResult(
        int ExitCode,
        string StandardOutput,
        string StandardError,
        string Output,
        DateTimeOffset StartedAt,
        TimeSpan Elapsed,
        bool TimedOut);

    private sealed class RecordingGitExecutor : IGitCommandExecutor
    {
        private readonly string globalConfigPath;
        private readonly Func<GitCommandRequest, GitCommandExecutionResult?>? intercept;
        private readonly Action<GitCommandRequest, GitCommandExecutionResult>? afterActualCommand;

        public RecordingGitExecutor(
            string globalConfigPath,
            Func<GitCommandRequest, GitCommandExecutionResult?>? intercept = null,
            Action<GitCommandRequest, GitCommandExecutionResult>? afterActualCommand = null)
        {
            this.globalConfigPath = globalConfigPath;
            this.intercept = intercept;
            this.afterActualCommand = afterActualCommand;
        }

        public ConcurrentQueue<GitCommandRequest> Requests { get; } = new();

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Enqueue(request);
            if (request.Category != GitCommandCategory.Worktree)
            {
                return SyntheticResult(request, 0, string.Empty);
            }

            if (intercept?.Invoke(request) is { } interceptedResult)
            {
                return interceptedResult;
            }

            var processResult = ExecuteGit(
                request.WorkingDirectory,
                request.Arguments,
                request.RawArguments,
                request.TimeoutMilliseconds,
                globalConfigPath);
            var completedAt = processResult.StartedAt + processResult.Elapsed;
            var executionResult = new GitCommandExecutionResult
            {
                ExitCode = processResult.ExitCode,
                Output = processResult.Output,
                StandardOutput = processResult.StandardOutput,
                StandardError = processResult.StandardError,
                StartedAt = processResult.StartedAt,
                CompletedAt = completedAt,
                Elapsed = processResult.Elapsed,
                TimedOut = processResult.TimedOut,
                ProcessStarted = true,
                ActiveCommandCount = 1,
                Outcome = processResult.TimedOut
                    ? GitCommandOutcome.Timeout
                    : processResult.ExitCode == 0
                        ? GitCommandOutcome.Success
                        : GitCommandOutcome.Failure
            };
            afterActualCommand?.Invoke(request, executionResult);
            return executionResult;
        }
    }
}
