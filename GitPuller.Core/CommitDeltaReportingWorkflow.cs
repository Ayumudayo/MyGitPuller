namespace GitPuller;

/// <summary>
/// Reports newly introduced commits between two remote-ref snapshots.
/// </summary>
internal sealed class CommitDeltaReportingWorkflow
{
    private readonly GitCommandGateway gitCommandGateway;

    public CommitDeltaReportingWorkflow(GitCommandGateway gitCommandGateway)
    {
        this.gitCommandGateway = gitCommandGateway ?? throw new ArgumentNullException(nameof(gitCommandGateway));
    }

    public void Process(
        string repoPath,
        IReadOnlyDictionary<string, string> beforeRefs,
        IReadOnlyDictionary<string, string> afterRefs,
        GitPullerOptions options,
        RepoResult result,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = CommitDeltaPlanner.Create(beforeRefs, afterRefs);
        var seenCommits = new HashSet<string>(StringComparer.Ordinal);
        CommitDeltaBatchParseResult? parsedNewRefBatch = null;

        if (plan.NewRefBatch != null)
        {
            var command = CommitDeltaPlanner.BuildNewRefBatchCommand(plan.NewRefBatch);
            var (rcBatch, batchOutput) = gitCommandGateway.RunGitWithInput(
                repoPath,
                command.Arguments,
                command.StandardInput,
                GitCommandCategory.CommitLog,
                options,
                result,
                cancellationToken);
            if (rcBatch == 0)
            {
                var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(batchOutput, plan.NewRefBatch);
                if (parsed.Succeeded)
                {
                    parsedNewRefBatch = parsed;
                }
            }
        }

        foreach (var entry in plan.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Kind == CommitDeltaEntryKind.NewRefTip)
            {
                if (parsedNewRefBatch != null)
                {
                    if (CommitDeltaPlanner.TryRenderNewRefEntry(
                        entry,
                        parsedNewRefBatch,
                        seenCommits,
                        out var displayLine))
                    {
                        AddCommit(result, displayLine!);
                    }

                    continue;
                }

                var (rcLog, logOutput) = gitCommandGateway.RunGit(
                    repoPath,
                    $"log -1 --format=\"%h %s (%an)\" {entry.NewSha}",
                    GitCommandCategory.CommitLog,
                    options,
                    result,
                    cancellationToken);
                if (rcLog == 0 && !string.IsNullOrWhiteSpace(logOutput))
                {
                    ParseAndAddCommits(result, logOutput, seenCommits);
                }

                continue;
            }

            var (rcRange, rangeOutput) = gitCommandGateway.RunGit(
                repoPath,
                $"log --format=\"%h %s (%an)\" {entry.OldSha}..{entry.NewSha}",
                GitCommandCategory.CommitLog,
                options,
                result,
                cancellationToken);
            if (rcRange == 0 && !string.IsNullOrWhiteSpace(rangeOutput))
            {
                ParseAndAddCommits(result, rangeOutput, seenCommits);
            }
        }
    }

    private static void ParseAndAddCommits(RepoResult result, string logOutput, HashSet<string> seenCommits)
    {
        foreach (var line in logOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (CommitDeltaPlanner.TryAddDisplayLineWithCurrentDedup(line, seenCommits, out var displayLine))
            {
                AddCommit(result, displayLine!);
            }
        }
    }

    private static void AddCommit(RepoResult result, string displayLine)
    {
        result.NewCommitsCount++;
        result.Logs.Add(new LogItem { Text = displayLine, IsCommit = true });
    }
}
