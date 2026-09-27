using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class RemoteRefsSnapshotWorkflowTests
{
    private const string ExpectedArguments = "for-each-ref --format=\"%(refname) %(objectname)\" refs/remotes";

    [Fact]
    public void Read_UsesExpectedCommandCategoryPathAndTimeout()
    {
        const string repositoryPath = "C:\\repositories\\sample";
        var executor = new ScriptedExecutor(_ => CreateResult(0, string.Empty));
        var workflow = CreateWorkflow(executor);
        var options = new GitPullerOptions { GitTimeoutMilliseconds = 4321 };

        var snapshot = workflow.Read(repositoryPath, options, new RepoResult(), CancellationToken.None);

        Assert.True(snapshot.Succeeded);
        var request = Assert.Single(executor.Requests);
        Assert.Equal(repositoryPath, request.WorkingDirectory);
        Assert.Equal(ExpectedArguments, request.RawArguments);
        Assert.Null(request.Arguments);
        Assert.Equal(GitCommandCategory.RefSnapshot, request.Category);
        Assert.Equal(4321, request.TimeoutMilliseconds);
    }

    [Fact]
    public void Read_ParsesRemoteRefLines()
    {
        const string output = "refs/remotes/origin/main abc123\nrefs/remotes/origin/feature def456\n";
        var workflow = CreateWorkflow(new ScriptedExecutor(_ => CreateResult(0, output)));

        var snapshot = workflow.Read("repo", new GitPullerOptions(), repositoryResult: null, CancellationToken.None);

        Assert.True(snapshot.Succeeded);
        Assert.Equal(output, snapshot.Output);
        Assert.Equal("abc123", snapshot.Refs["refs/remotes/origin/main"]);
        Assert.Equal("def456", snapshot.Refs["refs/remotes/origin/feature"]);
    }

    [Fact]
    public void Read_IgnoresEmptyAndMalformedLinesAndUsesLastDuplicateWithOrdinalKeys()
    {
        const string output = "\nmalformed\nrefs/remotes/origin/main old\nrefs/remotes/origin/main new extra\nRefs/remotes/origin/main upper\n";
        var workflow = CreateWorkflow(new ScriptedExecutor(_ => CreateResult(0, output)));

        var snapshot = workflow.Read("repo", new GitPullerOptions(), repositoryResult: null, CancellationToken.None);

        Assert.True(snapshot.Succeeded);
        Assert.Equal(2, snapshot.Refs.Count);
        Assert.Equal("new", snapshot.Refs["refs/remotes/origin/main"]);
        Assert.Equal("upper", snapshot.Refs["Refs/remotes/origin/main"]);
        Assert.Equal(StringComparer.Ordinal, snapshot.Refs.Comparer);
    }

    [Fact]
    public void Read_NonzeroExitReturnsFailedSnapshotAndPreservesOutput()
    {
        const string output = "fatal: unable to read refs";
        var workflow = CreateWorkflow(new ScriptedExecutor(_ => CreateResult(128, output)));

        var snapshot = workflow.Read("repo", new GitPullerOptions(), repositoryResult: null, CancellationToken.None);

        Assert.False(snapshot.Succeeded);
        Assert.Empty(snapshot.Refs);
        Assert.Equal(output, snapshot.Output);
    }

    [Fact]
    public void Read_ChecksCancellationWhileParsing()
    {
        using var cancellationSource = new CancellationTokenSource();
        var executor = new ScriptedExecutor(_ =>
        {
            cancellationSource.Cancel();
            return CreateResult(0, "refs/remotes/origin/main abc123\n");
        });
        var workflow = CreateWorkflow(executor);

        Assert.ThrowsAny<OperationCanceledException>(() =>
            workflow.Read("repo", new GitPullerOptions(), repositoryResult: null, cancellationSource.Token));
    }

    private static RemoteRefsSnapshotWorkflow CreateWorkflow(ScriptedExecutor executor) =>
        new(new GitCommandGateway(executor, new GitLockRecoveryService()));

    private static GitCommandExecutionResult CreateResult(int exitCode, string output)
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
            ProcessStarted = true,
            ActiveCommandCount = 1,
            Outcome = exitCode == 0 ? GitCommandOutcome.Success : GitCommandOutcome.Failure
        };
    }

    private sealed class ScriptedExecutor(Func<GitCommandRequest, GitCommandExecutionResult> execute) : IGitCommandExecutor
    {
        public List<GitCommandRequest> Requests { get; } = [];

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Add(request);
            return execute(request);
        }
    }
}
