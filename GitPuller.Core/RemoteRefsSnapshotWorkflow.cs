namespace GitPuller;

internal sealed record RemoteRefsSnapshot(
    bool Succeeded,
    Dictionary<string, string> Refs,
    string Output);

/// <summary>
/// Reads and parses the remote refs used by the repository update workflow.
/// The runner decides when to take snapshots and what to do when one fails.
/// </summary>
internal sealed class RemoteRefsSnapshotWorkflow
{
    private const string SnapshotArguments = "for-each-ref --format=\"%(refname) %(objectname)\" refs/remotes";

    private readonly GitCommandGateway commandGateway;

    public RemoteRefsSnapshotWorkflow(GitCommandGateway commandGateway)
    {
        this.commandGateway = commandGateway ?? throw new ArgumentNullException(nameof(commandGateway));
    }

    public RemoteRefsSnapshot Read(
        string repositoryPath,
        GitPullerOptions options,
        RepoResult? repositoryResult,
        CancellationToken cancellationToken)
    {
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        var (exitCode, output) = commandGateway.RunGit(
            repositoryPath,
            SnapshotArguments,
            GitCommandCategory.RefSnapshot,
            options,
            repositoryResult,
            cancellationToken);
        if (exitCode != 0)
        {
            return new RemoteRefsSnapshot(Succeeded: false, refs, output);
        }

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = line.Split(' ');
            if (parts.Length >= 2)
            {
                refs[parts[0]] = parts[1];
            }
        }

        return new RemoteRefsSnapshot(Succeeded: true, refs, output);
    }
}
