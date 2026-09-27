using System.Diagnostics;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitPullerCommitDeltaCommandTests : IDisposable
{
    private const string ShaA = "1111111111111111111111111111111111111111";
    private const string ShaB = "2222222222222222222222222222222222222222";
    private const string ShaC = "3333333333333333333333333333333333333333";
    private const string ShaD = "4444444444444444444444444444444444444444";
    private const string ShaE = "5555555555555555555555555555555555555555";

    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "MyGitPuller.CommitDelta.Tests",
        Guid.NewGuid().ToString("N"));

    public GitPullerCommitDeltaCommandTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public async Task NewRefs_UseOneStructuredBatch_AndRenderOriginalRefOrder()
    {
        var before = Refs();
        var after = Refs(
            ("refs/remotes/origin/first", ShaA),
            ("refs/remotes/origin/HEAD", ShaC),
            ("refs/remotes/upstream/second", ShaB));
        var executor = new ScriptedExecutor(request =>
        {
            if (IsNewRefBatch(request))
            {
                return CommandResult(
                    request,
                    0,
                    Record(ShaB, "2222222", "second", "Second Author")
                        + Record(ShaA, "1111111", "first", "First Author"));
            }

            return DefaultResult(request);
        });

        var result = await RunAsync(executor, before, after);

        var commitRequests = CommitRequests(executor);
        var batch = Assert.Single(commitRequests);
        Assert.Equal(
            new[]
            {
                "log",
                "--no-walk=unsorted",
                $"--format={CommitDeltaPlanner.MachineReadableFormat}",
                "--stdin"
            },
            batch.Arguments);
        Assert.Equal($"{ShaA}\n{ShaB}\n", batch.StandardInput);
        Assert.Equal(2, result.NewCommitsCount);
        Assert.Equal(
            new[]
            {
                "1111111 first (First Author)",
                "2222222 second (Second Author)"
            },
            result.Logs.Where(log => log.IsCommit).Select(log => log.Text));
    }

    [Fact]
    public async Task MixedNewAndChangedRefs_PreserveLegacyOutputOrder_AndKeepSharedOldRangesIndependent()
    {
        var before = Refs(
            ("refs/remotes/origin/changed-first", ShaA),
            ("refs/remotes/origin/changed-last", ShaA));
        var after = Refs(
            ("refs/remotes/origin/new-first", ShaD),
            ("refs/remotes/origin/changed-first", ShaB),
            ("refs/remotes/origin/new-middle", ShaE),
            ("refs/remotes/origin/changed-last", ShaC));
        var executor = new ScriptedExecutor(request =>
        {
            if (IsNewRefBatch(request))
            {
                return CommandResult(
                    request,
                    0,
                    Record(ShaE, "5555555", "new middle", "New Author")
                        + Record(ShaD, "4444444", "new first", "New Author"));
            }

            if (request.RawArguments == $"log --format=\"%h %s (%an)\" {ShaA}..{ShaB}")
            {
                return CommandResult(
                    request,
                    0,
                    "2222222 changed first (Range Author)\n"
                        + "5555555 shared with new middle (Range Author)");
            }

            if (request.RawArguments == $"log --format=\"%h %s (%an)\" {ShaA}..{ShaC}")
            {
                return CommandResult(
                    request,
                    0,
                    "3333333 changed last (Range Author)\n"
                        + "2222222 duplicate from first range (Range Author)");
            }

            return DefaultResult(request);
        });

        var result = await RunAsync(executor, before, after);

        var commitRequests = CommitRequests(executor);
        Assert.Equal(3, commitRequests.Count);
        Assert.True(IsNewRefBatch(commitRequests[0]));
        Assert.Equal($"log --format=\"%h %s (%an)\" {ShaA}..{ShaB}", commitRequests[1].RawArguments);
        Assert.Equal($"log --format=\"%h %s (%an)\" {ShaA}..{ShaC}", commitRequests[2].RawArguments);
        Assert.Equal(
            new[]
            {
                "4444444 new first (New Author)",
                "2222222 changed first (Range Author)",
                "5555555 shared with new middle (Range Author)",
                "3333333 changed last (Range Author)"
            },
            result.Logs.Where(log => log.IsCommit).Select(log => log.Text));
        Assert.Equal(4, result.NewCommitsCount);
    }

    [Theory]
    [InlineData(0)] // Batch command failure.
    [InlineData(1)] // Incomplete output.
    [InlineData(2)] // Malformed output.
    [InlineData(3)] // Unexpected full hash.
    public async Task InvalidBatch_FallsBackToOriginalPerNewRefQueriesInOriginalOrder(int failureMode)
    {
        var before = Refs();
        var after = Refs(
            ("refs/remotes/origin/first", ShaA),
            ("refs/remotes/origin/second", ShaB));
        var executor = new ScriptedExecutor(request =>
        {
            if (IsNewRefBatch(request))
            {
                return failureMode switch
                {
                    0 => CommandResult(request, 1, "fatal: injected batch failure"),
                    1 => CommandResult(request, 0, Record(ShaA, "1111111", "incomplete", "Author")),
                    2 => CommandResult(request, 0, "malformed machine output"),
                    3 => CommandResult(request, 0, Record(ShaC, "3333333", "unexpected", "Author")),
                    _ => throw new ArgumentOutOfRangeException(nameof(failureMode))
                };
            }

            if (IsNewTipQuery(request, ShaA))
            {
                return CommandResult(request, 0, "1111111 first fallback (Author)");
            }

            if (IsNewTipQuery(request, ShaB))
            {
                return CommandResult(request, 0, "2222222 second fallback (Author)");
            }

            return DefaultResult(request);
        });

        var result = await RunAsync(executor, before, after);

        var commitRequests = CommitRequests(executor);
        Assert.Equal(3, commitRequests.Count);
        Assert.True(IsNewRefBatch(commitRequests[0]));
        Assert.True(IsNewTipQuery(commitRequests[1], ShaA));
        Assert.True(IsNewTipQuery(commitRequests[2], ShaB));
        Assert.Equal(
            new[]
            {
                "1111111 first fallback (Author)",
                "2222222 second fallback (Author)"
            },
            result.Logs.Where(log => log.IsCommit).Select(log => log.Text));
        Assert.Equal(2, result.NewCommitsCount);
    }

    [Fact]
    public async Task BatchFallback_PreservesLegacySilentPerRefFailureBehavior()
    {
        var before = Refs();
        var after = Refs(
            ("refs/remotes/origin/missing", ShaA),
            ("refs/remotes/origin/valid", ShaB));
        var executor = new ScriptedExecutor(request =>
        {
            if (IsNewRefBatch(request))
            {
                return CommandResult(request, 1, "fatal: injected batch failure");
            }

            if (IsNewTipQuery(request, ShaA))
            {
                return CommandResult(request, 1, "fatal: bad object");
            }

            if (IsNewTipQuery(request, ShaB))
            {
                return CommandResult(request, 0, "2222222 valid fallback (Author)");
            }

            return DefaultResult(request);
        });

        var result = await RunAsync(executor, before, after);

        Assert.False(result.Failed);
        Assert.Equal(1, result.NewCommitsCount);
        Assert.Equal("2222222 valid fallback (Author)", Assert.Single(result.Logs, log => log.IsCommit).Text);
        Assert.DoesNotContain(result.Logs, log => log.IsError || log.IsWarning);
        Assert.Contains(
            result.Operations,
            operation => operation.ExitCode == 1
                && operation.Command.Contains(ShaA, StringComparison.Ordinal));
    }

    [Fact]
    public async Task BatchFallback_InterleavesNewTipsAndChangedRangesInOriginalRefOrder()
    {
        var before = Refs(("refs/remotes/origin/changed", ShaA));
        var after = Refs(
            ("refs/remotes/origin/new-first", ShaC),
            ("refs/remotes/origin/changed", ShaB),
            ("refs/remotes/origin/new-last", ShaD));
        var executor = new ScriptedExecutor(request =>
        {
            if (IsNewRefBatch(request))
            {
                return CommandResult(request, 0, "malformed machine output");
            }

            if (IsNewTipQuery(request, ShaC))
            {
                return CommandResult(request, 0, "3333333 new first (Author)");
            }

            if (request.RawArguments == $"log --format=\"%h %s (%an)\" {ShaA}..{ShaB}")
            {
                return CommandResult(request, 0, "2222222 changed middle (Author)");
            }

            if (IsNewTipQuery(request, ShaD))
            {
                return CommandResult(request, 0, "4444444 new last (Author)");
            }

            return DefaultResult(request);
        });

        var result = await RunAsync(executor, before, after);

        var commitRequests = CommitRequests(executor);
        Assert.Equal(4, commitRequests.Count);
        Assert.True(IsNewRefBatch(commitRequests[0]));
        Assert.True(IsNewTipQuery(commitRequests[1], ShaC));
        Assert.Equal($"log --format=\"%h %s (%an)\" {ShaA}..{ShaB}", commitRequests[2].RawArguments);
        Assert.True(IsNewTipQuery(commitRequests[3], ShaD));
        Assert.Equal(
            new[]
            {
                "3333333 new first (Author)",
                "2222222 changed middle (Author)",
                "4444444 new last (Author)"
            },
            result.Logs.Where(log => log.IsCommit).Select(log => log.Text));
    }

    [Fact]
    public async Task InvalidNewTip_DisablesBatchAndUsesEveryOriginalPerRefQuery()
    {
        const string invalidTip = "not-an-object";
        var before = Refs();
        var after = Refs(
            ("refs/remotes/origin/valid", ShaA),
            ("refs/remotes/origin/invalid", invalidTip));
        var executor = new ScriptedExecutor(request =>
        {
            if (IsNewTipQuery(request, ShaA))
            {
                return CommandResult(request, 0, "1111111 valid (Author)");
            }

            if (IsNewTipQuery(request, invalidTip))
            {
                return CommandResult(request, 1, "fatal: bad object");
            }

            return DefaultResult(request);
        });

        var result = await RunAsync(executor, before, after);

        var commitRequests = CommitRequests(executor);
        Assert.Equal(2, commitRequests.Count);
        Assert.DoesNotContain(commitRequests, IsNewRefBatch);
        Assert.True(IsNewTipQuery(commitRequests[0], ShaA));
        Assert.True(IsNewTipQuery(commitRequests[1], invalidTip));
        Assert.Equal(1, result.NewCommitsCount);
    }

    [Fact]
    public async Task RealGit_CrossReachableNewRefs_RecordBothTipsWithOneBatch()
    {
        var repository = CreateTrackedRepository();
        var ancestorSha = RunGitOutput(repository.SeedPath, "rev-parse", "HEAD");

        RunGit(repository.SeedPath, "branch", "batch-ancestor", ancestorSha);
        RunGit(repository.SeedPath, "push", "origin", "batch-ancestor");
        RunGit(repository.SeedPath, "checkout", "-b", "batch-descendant", "main");
        File.AppendAllText(
            Path.Combine(repository.SeedPath, "README.md"),
            $"{Environment.NewLine}descendant");
        RunGit(repository.SeedPath, "add", "README.md");
        RunGit(repository.SeedPath, "commit", "-m", "Descendant tip");
        var descendantSha = RunGitOutput(repository.SeedPath, "rev-parse", "HEAD");
        RunGit(repository.SeedPath, "push", "origin", "batch-descendant");
        var ancestorShortHash = RunGitOutput(repository.SeedPath, "rev-parse", "--short", ancestorSha);
        var descendantShortHash = RunGitOutput(repository.SeedPath, "rev-parse", "--short", descendantSha);

        var request = new GitPullerRunRequest(
            new GitPullerOptions
            {
                PullFfOnly = false,
                SyncAllBranches = false,
                ForceSync = false,
                InitMissingSubmodules = false
            },
            new RepositoryInventory(repository.LibraryRoot, [repository.Descriptor]));

        var result = await new GitPullerRunner().RunRepositoryAsync(
            request,
            repository.Descriptor.Path,
            progress: null,
            CancellationToken.None);

        var commits = result.Logs.Where(log => log.IsCommit).ToList();
        Assert.False(result.Failed);
        Assert.Equal(2, result.NewCommitsCount);
        Assert.Equal(2, commits.Count);
        Assert.StartsWith(ancestorShortHash + " Initial commit", commits[0].Text, StringComparison.Ordinal);
        Assert.StartsWith(descendantShortHash + " Descendant tip", commits[1].Text, StringComparison.Ordinal);
        Assert.Single(
            result.Operations,
            operation => operation.Command.Contains("--no-walk=unsorted", StringComparison.Ordinal));
        Assert.DoesNotContain(
            result.Operations,
            operation => operation.Command.Contains("log -1", StringComparison.Ordinal));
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

    private async Task<RepoResult> RunAsync(
        ScriptedExecutor executor,
        Dictionary<string, string> before,
        Dictionary<string, string> after)
    {
        var libraryRoot = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
        var repositoryPath = Path.Combine(libraryRoot, "repo");
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        var descriptor = new RepositoryDescriptor(repositoryPath, "repo", string.Empty, RemoteUrl: null);
        var request = new GitPullerRunRequest(
            new GitPullerOptions
            {
                PullFfOnly = false,
                SyncAllBranches = false,
                ForceSync = false,
                InitMissingSubmodules = false
            },
            new RepositoryInventory(libraryRoot, [descriptor]));
        var snapshotCall = 0;
        var runner = new GitPullerRunner(
            executor,
            (_, _, _, _) => new GitPullerRunner.RemoteRefsSnapshot(
                Succeeded: true,
                new Dictionary<string, string>(
                    Interlocked.Increment(ref snapshotCall) == 1 ? before : after,
                    StringComparer.Ordinal),
                string.Empty));

        return await runner.RunRepositoryAsync(request, repositoryPath, progress: null, CancellationToken.None);
    }

    private TrackedRepository CreateTrackedRepository()
    {
        var scenarioRoot = Path.Combine(tempRoot, "real-git");
        var remotePath = Path.Combine(scenarioRoot, "remote.git");
        var seedPath = Path.Combine(scenarioRoot, "seed");
        var libraryRoot = Path.Combine(scenarioRoot, "library");
        var repositoryPath = Path.Combine(libraryRoot, "repo");
        Directory.CreateDirectory(scenarioRoot);
        Directory.CreateDirectory(libraryRoot);

        RunGit(scenarioRoot, "init", "--bare", remotePath);
        RunGit(scenarioRoot, "clone", remotePath, seedPath);
        RunGit(seedPath, "config", "user.name", "Commit Delta Author");
        RunGit(seedPath, "config", "user.email", "commit-delta@example.invalid");
        RunGit(seedPath, "checkout", "-b", "main");
        File.WriteAllText(Path.Combine(seedPath, "README.md"), "seed");
        RunGit(seedPath, "add", "README.md");
        RunGit(seedPath, "commit", "-m", "Initial commit");
        RunGit(seedPath, "push", "-u", "origin", "main");
        RunGit(remotePath, "symbolic-ref", "HEAD", "refs/heads/main");
        RunGit(scenarioRoot, "clone", "--branch", "main", remotePath, repositoryPath);

        return new TrackedRepository(
            libraryRoot,
            new RepositoryDescriptor(repositoryPath, "repo", string.Empty, remotePath),
            seedPath);
    }

    private static Dictionary<string, string> Refs(params (string RefName, string Sha)[] refs)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (refName, sha) in refs)
        {
            result.Add(refName, sha);
        }

        return result;
    }

    private static List<GitCommandRequest> CommitRequests(ScriptedExecutor executor)
    {
        return executor.Requests
            .Where(request => request.Category == GitCommandCategory.CommitLog)
            .ToList();
    }

    private static bool IsNewRefBatch(GitCommandRequest request)
    {
        return request.Arguments?.SequenceEqual(
            new[]
            {
                "log",
                "--no-walk=unsorted",
                $"--format={CommitDeltaPlanner.MachineReadableFormat}",
                "--stdin"
            },
            StringComparer.Ordinal) == true;
    }

    private static bool IsNewTipQuery(GitCommandRequest request, string sha)
    {
        return request.RawArguments == $"log -1 --format=\"%h %s (%an)\" {sha}";
    }

    private static GitCommandExecutionResult DefaultResult(GitCommandRequest request)
    {
        return CommandResult(request, 0, string.Empty);
    }

    private static GitCommandExecutionResult CommandResult(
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

    private static string Record(string fullHash, string shortHash, string subject, string author)
    {
        return $"{fullHash}\0{shortHash}\0{subject}\0{author}\x1e\n";
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        _ = RunGitCore(workingDirectory, arguments);
    }

    private static string RunGitOutput(string workingDirectory, params string[] arguments)
    {
        return RunGitCore(workingDirectory, arguments).Trim();
    }

    private static string RunGitCore(string workingDirectory, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "never";
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(30_000), $"git {string.Join(' ', arguments)} timed out.");
        Task.WaitAll(stdout, stderr);
        Assert.True(
            process.ExitCode == 0,
            $"git {string.Join(' ', arguments)} failed with {process.ExitCode}: {stderr.Result}");
        return stdout.Result;
    }

    private sealed record TrackedRepository(
        string LibraryRoot,
        RepositoryDescriptor Descriptor,
        string SeedPath);

    private sealed class ScriptedExecutor : IGitCommandExecutor
    {
        private readonly Func<GitCommandRequest, GitCommandExecutionResult> execute;

        public ScriptedExecutor(Func<GitCommandRequest, GitCommandExecutionResult> execute)
        {
            this.execute = execute;
        }

        public List<GitCommandRequest> Requests { get; } = [];

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Add(request);
            return execute(request);
        }
    }
}
