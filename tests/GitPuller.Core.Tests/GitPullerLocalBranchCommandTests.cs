using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitPullerLocalBranchCommandTests : IDisposable
{
    private const string LocalSnapshotFormat = "--format=%(refname)%00%(objectname)%00%(upstream:short)%00%(HEAD)";
    private const string ShaMain = "1111111111111111111111111111111111111111";
    private const string ShaOld = "2222222222222222222222222222222222222222";
    private const string ShaNew = "3333333333333333333333333333333333333333";
    private const string ShaOther = "4444444444444444444444444444444444444444";

    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "MyGitPuller.LocalBranch.Tests", Guid.NewGuid().ToString("N"));

    public GitPullerLocalBranchCommandTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task BranchSync_UsesOneLocalSnapshot_RegardlessOfBranchCount(int branchCount)
    {
        var remoteRefs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["refs/remotes/origin/main"] = ShaMain
        };
        var localLines = new List<string>
        {
            LocalLine("main", ShaMain, "origin/main", isCurrent: true)
        };

        for (var index = 1; index < branchCount; index++)
        {
            var branchName = $"feature/topic.{index}";
            var sha = index.ToString("x40");
            remoteRefs[$"refs/remotes/origin/{branchName}"] = sha;
            localLines.Add(LocalLine(branchName, sha, $"origin/{branchName}", isCurrent: false));
        }

        var executor = new ScriptedExecutor(request => DefaultResult(request, string.Join('\n', localLines)));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: true, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        Assert.Single(executor.Requests, IsLocalSnapshot);
        Assert.DoesNotContain(executor.Requests, IsPerBranchLocalRevParse);
        Assert.DoesNotContain(executor.Requests, IsCurrentHeadQuery);
        Assert.DoesNotContain(executor.Requests, IsLegacyLocalEnumeration);
        Assert.DoesNotContain(executor.Requests, IsSetUpstream);
    }

    [Fact]
    public async Task ForceSync_CapturesLocalSnapshotAfterCheckoutResetAndPostClean()
    {
        var remoteRefs = RemoteRefs(("main", ShaMain));
        var executor = new ScriptedExecutor(request => DefaultResult(request, LocalLine("main", ShaMain, "origin/main", isCurrent: true)));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: true, cleanUntracked: true);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var snapshotIndex = executor.Requests.FindIndex(IsLocalSnapshot);
        var checkoutIndex = executor.Requests.FindIndex(request => ArgumentsStartWith(request, "checkout", "-f", "-B"));
        var resetIndex = executor.Requests.FindIndex(request => ArgumentsStartWith(request, "reset", "--hard"));
        var cleanIndices = executor.Requests
            .Select((request, index) => (request, index))
            .Where(item => ArgumentsEqual(item.request, "clean", "-fdx"))
            .Select(item => item.index)
            .ToArray();

        Assert.True(checkoutIndex >= 0 && checkoutIndex < resetIndex);
        Assert.Equal(2, cleanIndices.Length);
        Assert.True(resetIndex < cleanIndices[^1]);
        Assert.True(cleanIndices[^1] < snapshotIndex);
    }

    [Fact]
    public async Task SafeSync_CapturesLocalSnapshotBeforePull()
    {
        var remoteRefs = RemoteRefs(("main", ShaMain));
        var executor = new ScriptedExecutor(request => DefaultResult(request, LocalLine("main", ShaMain, "origin/main", isCurrent: true)));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: false, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var snapshotIndex = executor.Requests.FindIndex(IsLocalSnapshot);
        var pullIndex = executor.Requests.FindIndex(request => request.RawArguments?.StartsWith("pull --ff-only", StringComparison.Ordinal) == true);
        Assert.True(snapshotIndex >= 0 && snapshotIndex < pullIndex);
    }

    [Fact]
    public async Task ForceSync_WorktreeFailureStillCapturesSnapshotAtTheExistingBranchSyncCallSite()
    {
        var remoteRefs = RemoteRefs(("main", ShaMain));
        var executor = new ScriptedExecutor(request =>
        {
            if (request.RawArguments == "symbolic-ref -q --short refs/remotes/origin/HEAD")
            {
                return CommandResult(request, 1, "origin/HEAD unavailable");
            }

            return DefaultResult(request, LocalLine("main", ShaMain, "origin/main", isCurrent: true));
        });
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: true, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        var worktreeFailureIndex = executor.Requests.FindIndex(request => request.RawArguments == "symbolic-ref -q --short refs/remotes/origin/HEAD");
        var snapshotIndex = executor.Requests.FindIndex(IsLocalSnapshot);
        Assert.True(worktreeFailureIndex >= 0 && worktreeFailureIndex < snapshotIndex);
    }

    [Fact]
    public async Task LocalSnapshotFailure_SkipsAllLocalBranchMutationFailClosed()
    {
        var remoteRefs = RemoteRefs(("main", ShaMain), ("missing", ShaNew));
        var executor = new ScriptedExecutor(request =>
            IsLocalSnapshot(request)
                ? CommandResult(request, 1, "injected local for-each-ref failure")
                : DefaultResult(request, string.Empty));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: true, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        Assert.True(result.WorkflowPhaseMetrics.TryGet(RepositoryWorkflowPhase.LocalRefSnapshot, out var localSnapshotMetric));
        Assert.Equal(1, localSnapshotMetric.InvocationCount);
        Assert.False(result.WorkflowPhaseMetrics.TryGet(RepositoryWorkflowPhase.BranchSynchronization, out _));
        Assert.Contains(
            result.Logs,
            log => log.IsWarning
                && log.Text.Contains("snapshot local branches", StringComparison.OrdinalIgnoreCase)
                && log.Text.Contains("local branch sync will be skipped", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(executor.Requests, request => request.Arguments?.FirstOrDefault() == "update-ref");
        Assert.DoesNotContain(executor.Requests, IsSetUpstream);
        Assert.DoesNotContain(executor.Requests, IsPerBranchLocalRevParse);
    }

    [Fact]
    public async Task ForceSync_ReusesSnapshotForCreateUpdateDeleteAndCurrentUpstream()
    {
        var remoteRefs = RemoteRefs(
            ("main", ShaMain),
            ("equal", ShaOther),
            ("updated", ShaNew),
            ("created", ShaNew));
        var localOutput = string.Join(
            '\n',
            LocalLine("main", ShaMain, "origin/main", isCurrent: true),
            LocalLine("equal", ShaOther, "origin/equal", isCurrent: false),
            LocalLine("updated", ShaOld, "origin/updated", isCurrent: false),
            LocalLine("local-only", ShaOld, null, isCurrent: false));
        var executor = new ScriptedExecutor(request => DefaultResult(request, localOutput));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: true, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var updateRequest = Assert.Single(executor.Requests, request => ArgumentsEqual(request, "update-ref", "--stdin"));
        Assert.Contains($"create refs/heads/created {ShaNew}", updateRequest.StandardInput, StringComparison.Ordinal);
        Assert.Contains($"update refs/heads/updated {ShaNew}", updateRequest.StandardInput, StringComparison.Ordinal);
        Assert.Contains("delete refs/heads/local-only", updateRequest.StandardInput, StringComparison.Ordinal);
        Assert.DoesNotContain("refs/heads/equal", updateRequest.StandardInput, StringComparison.Ordinal);
        Assert.DoesNotContain("refs/heads/main", updateRequest.StandardInput, StringComparison.Ordinal);
        var upstream = Assert.Single(executor.Requests, IsSetUpstream);
        Assert.Equal(["branch", "--set-upstream-to", "origin/created", "created"], upstream.Arguments);
        Assert.DoesNotContain(executor.Requests, IsPerBranchLocalRevParse);
        Assert.DoesNotContain(executor.Requests, IsLegacyLocalEnumeration);
    }

    [Fact]
    public async Task SafeSync_ReusesSnapshotForFastForwardDivergedMissingAndLocalOnlyBranches()
    {
        var remoteRefs = RemoteRefs(
            ("main", ShaMain),
            ("fast-forward", ShaNew),
            ("diverged", ShaOther),
            ("created", ShaNew));
        var localOutput = string.Join(
            '\n',
            LocalLine("main", ShaMain, "origin/main", isCurrent: true),
            LocalLine("fast-forward", ShaOld, "origin/fast-forward", isCurrent: false),
            LocalLine("diverged", ShaOld, "origin/diverged", isCurrent: false),
            LocalLine("local-only", ShaOld, null, isCurrent: false));
        var executor = new ScriptedExecutor(request =>
        {
            if (request.RawArguments?.StartsWith("merge-base --is-ancestor", StringComparison.Ordinal) == true)
            {
                return CommandResult(
                    request,
                    request.RawArguments.EndsWith(ShaNew, StringComparison.Ordinal) ? 0 : 1,
                    string.Empty);
            }

            return DefaultResult(request, localOutput);
        });
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: false, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        Assert.Contains(
            executor.Requests,
            request => request.RawArguments == $"update-ref refs/heads/fast-forward {ShaNew} {ShaOld}");
        var createBatch = Assert.Single(executor.Requests, request => ArgumentsEqual(request, "update-ref", "--stdin"));
        Assert.Equal($"create refs/heads/created {ShaNew}\n", createBatch.StandardInput);
        Assert.Contains(result.Logs, log => log.IsWarning && log.Text.Contains("diverged", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("local-only", createBatch.StandardInput!, StringComparison.Ordinal);
        Assert.DoesNotContain(executor.Requests, IsPerBranchLocalRevParse);
    }

    [Fact]
    public async Task RemoteLocalNameCollision_PreservesDuplicateCreateBatchBehavior()
    {
        var remoteRefs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["refs/remotes/origin/main"] = ShaMain,
            ["refs/remotes/origin/upstream/topic"] = ShaNew,
            ["refs/remotes/upstream/topic"] = ShaOther
        };
        var localOutput = LocalLine("main", ShaMain, "origin/main", isCurrent: true);
        var executor = new ScriptedExecutor(request =>
            ArgumentsEqual(request, "update-ref", "--stdin")
                ? CommandResult(request, 1, "multiple updates for ref are not allowed")
                : DefaultResult(request, localOutput));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: true, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.True(result.Failed);
        var batch = Assert.Single(executor.Requests, request => ArgumentsEqual(request, "update-ref", "--stdin"));
        Assert.Equal(2, batch.StandardInput!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(line => line.StartsWith("create refs/heads/upstream/topic ", StringComparison.Ordinal)));
        Assert.Equal(2, executor.Requests.Count(IsSetUpstream));
    }

    [Fact]
    public async Task CurrentBranchWithWrongUpstream_PerformsExactlyOneUpstreamWrite()
    {
        var remoteRefs = RemoteRefs(("main", ShaMain));
        var localOutput = LocalLine("main", ShaMain, "legacy/main", isCurrent: true);
        var executor = new ScriptedExecutor(request => DefaultResult(request, localOutput));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: true, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var upstream = Assert.Single(executor.Requests, IsSetUpstream);
        Assert.Equal(["branch", "--set-upstream-to", "origin/main", "main"], upstream.Arguments);
    }

    [Fact]
    public async Task SecondaryRemoteBranch_UsesFullRemoteRefForUnambiguousUpstreamWrite()
    {
        var remoteRefs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["refs/remotes/origin/main"] = ShaMain,
            ["refs/remotes/upstream/release/secondary"] = ShaNew
        };
        var localOutput = LocalLine("main", ShaMain, "origin/main", isCurrent: true);
        var executor = new ScriptedExecutor(request => DefaultResult(request, localOutput));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: true, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        var upstream = Assert.Single(executor.Requests, IsSetUpstream);
        Assert.Equal(
            ["branch", "--set-upstream-to", "refs/remotes/upstream/release/secondary", "upstream/release/secondary"],
            upstream.Arguments);
    }

    [Fact]
    public async Task CurrentSecondaryRemoteBranch_AcceptsRemotesQualifiedShortNameAsNoOpUpstream()
    {
        var remoteRefs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["refs/remotes/origin/main"] = ShaMain,
            ["refs/remotes/upstream/release/secondary"] = ShaNew
        };
        var localOutput = string.Join(
            '\n',
            LocalLine("main", ShaMain, "origin/main", isCurrent: false),
            LocalLine("upstream/release/secondary", ShaNew, "remotes/upstream/release/secondary", isCurrent: true));
        var executor = new ScriptedExecutor(request => DefaultResult(request, localOutput));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: false, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        Assert.DoesNotContain(executor.Requests, IsSetUpstream);
    }

    [Fact]
    public async Task SafeSync_DetachedHeadUsesSnapshotShaWithoutAHeadFallbackQuery()
    {
        var remoteRefs = RemoteRefs(("main", ShaNew));
        var localOutput = LocalLine("main", ShaOld, "origin/main", isCurrent: false);
        var executor = new ScriptedExecutor(request =>
            request.RawArguments?.StartsWith("merge-base --is-ancestor", StringComparison.Ordinal) == true
                ? CommandResult(request, 0, string.Empty)
                : DefaultResult(request, localOutput));
        var (runner, runRequest, repositoryPath) = CreateRunner(executor, remoteRefs, forceSync: false, cleanUntracked: false);

        var result = await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.False(result.Failed);
        Assert.Contains(
            executor.Requests,
            request => request.RawArguments == $"update-ref refs/heads/main {ShaNew} {ShaOld}");
        Assert.DoesNotContain(executor.Requests, IsCurrentHeadQuery);
        Assert.Single(executor.Requests, IsLocalSnapshot);
    }

    [Fact]
    public async Task BranchSyncDisabled_DoesNotCaptureLocalSnapshot()
    {
        var remoteRefs = RemoteRefs(("main", ShaMain));
        var executor = new ScriptedExecutor(request => DefaultResult(request, string.Empty));
        var (runner, runRequest, repositoryPath) = CreateRunner(
            executor,
            remoteRefs,
            forceSync: true,
            cleanUntracked: false,
            syncAllBranches: false);

        await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.DoesNotContain(executor.Requests, IsLocalSnapshot);
    }

    [Fact]
    public async Task PullDisabled_DoesNotCaptureLocalSnapshot()
    {
        var remoteRefs = RemoteRefs(("main", ShaMain));
        var executor = new ScriptedExecutor(request => DefaultResult(request, string.Empty));
        var (runner, runRequest, repositoryPath) = CreateRunner(
            executor,
            remoteRefs,
            forceSync: true,
            cleanUntracked: false,
            pullFfOnly: false);

        await runner.RunRepositoryAsync(runRequest, repositoryPath, progress: null, CancellationToken.None);

        Assert.DoesNotContain(executor.Requests, IsLocalSnapshot);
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

    private (GitPullerRunner Runner, GitPullerRunRequest Request, string RepositoryPath) CreateRunner(
        ScriptedExecutor executor,
        Dictionary<string, string> remoteRefs,
        bool forceSync,
        bool cleanUntracked,
        bool syncAllBranches = true,
        bool pullFfOnly = true)
    {
        var repositoryPath = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"), "repo");
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        var repository = new RepositoryDescriptor(repositoryPath, "repo", string.Empty, RemoteUrl: null);
        var options = new GitPullerOptions
        {
            ForceSync = forceSync,
            CleanUntracked = cleanUntracked,
            PullFfOnly = pullFfOnly,
            SyncAllBranches = syncAllBranches,
            InitMissingSubmodules = false
        };
        var runRequest = new GitPullerRunRequest(
            options,
            new RepositoryInventory(Path.GetDirectoryName(repositoryPath)!, [repository]));
        var runner = new GitPullerRunner(
            executor,
            (_, _, _, _) => new GitPullerRunner.RemoteRefsSnapshot(
                Succeeded: true,
                new Dictionary<string, string>(remoteRefs, StringComparer.Ordinal),
                string.Empty));
        return (runner, runRequest, repositoryPath);
    }

    private static GitCommandExecutionResult DefaultResult(GitCommandRequest request, string localSnapshotOutput)
    {
        if (IsLocalSnapshot(request))
        {
            return CommandResult(request, 0, localSnapshotOutput);
        }

        if (request.RawArguments == "symbolic-ref -q --short refs/remotes/origin/HEAD")
        {
            return CommandResult(request, 0, "origin/main");
        }

        return CommandResult(request, 0, string.Empty);
    }

    private static GitCommandExecutionResult CommandResult(GitCommandRequest request, int exitCode, string output)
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

    private static Dictionary<string, string> RemoteRefs(params (string BranchName, string Sha)[] branches)
    {
        return branches.ToDictionary(
            branch => $"refs/remotes/origin/{branch.BranchName}",
            branch => branch.Sha,
            StringComparer.Ordinal);
    }

    private static string LocalLine(string branchName, string sha, string? upstream, bool isCurrent)
    {
        return $"refs/heads/{branchName}\0{sha}\0{upstream ?? string.Empty}\0{(isCurrent ? "*" : " ")}";
    }

    private static bool IsLocalSnapshot(GitCommandRequest request)
    {
        return ArgumentsEqual(request, "for-each-ref", LocalSnapshotFormat, "refs/heads");
    }

    private static bool IsPerBranchLocalRevParse(GitCommandRequest request)
    {
        return request.RawArguments?.StartsWith("rev-parse --verify --quiet refs/heads/", StringComparison.Ordinal) == true
            || request.Arguments is ["rev-parse", "--verify", "--quiet", var refName]
                && refName.StartsWith("refs/heads/", StringComparison.Ordinal);
    }

    private static bool IsCurrentHeadQuery(GitCommandRequest request)
    {
        return request.RawArguments == "symbolic-ref --quiet --short HEAD"
            || ArgumentsEqual(request, "symbolic-ref", "--quiet", "--short", "HEAD");
    }

    private static bool IsLegacyLocalEnumeration(GitCommandRequest request)
    {
        return request.RawArguments?.Contains("%(refname:short)", StringComparison.Ordinal) == true
            && request.RawArguments.Contains("refs/heads", StringComparison.Ordinal);
    }

    private static bool IsSetUpstream(GitCommandRequest request)
    {
        return request.Arguments is ["branch", "--set-upstream-to", _, _];
    }

    private static bool ArgumentsEqual(GitCommandRequest request, params string[] expected)
    {
        return request.Arguments?.SequenceEqual(expected, StringComparer.Ordinal) == true;
    }

    private static bool ArgumentsStartWith(GitCommandRequest request, params string[] expected)
    {
        return request.Arguments != null
            && request.Arguments.Count >= expected.Length
            && request.Arguments.Take(expected.Length).SequenceEqual(expected, StringComparer.Ordinal);
    }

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
