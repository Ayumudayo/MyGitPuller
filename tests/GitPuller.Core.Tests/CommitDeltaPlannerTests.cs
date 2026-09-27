using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class CommitDeltaPlannerTests
{
    private const string ShaA = "1111111111111111111111111111111111111111";
    private const string ShaB = "2222222222222222222222222222222222222222";
    private const string ShaC = "3333333333333333333333333333333333333333";
    private const string ShaD = "4444444444444444444444444444444444444444";
    private const string ShaE = "5555555555555555555555555555555555555555";

    [Fact]
    public void Create_PreservesAfterRefOrder_AndSeparatesOnlyNewTipsFromChangedRanges()
    {
        var before = Refs(
            ("refs/remotes/origin/main", ShaA),
            ("refs/remotes/origin/stable", ShaB),
            ("refs/remotes/origin/deleted", ShaC));
        var after = Refs(
            ("refs/remotes/origin/new-first", ShaD),
            ("refs/remotes/origin/main", ShaE),
            ("refs/remotes/origin/HEAD", ShaE),
            ("refs/remotes/origin/new-last", ShaC),
            ("refs/remotes/origin/stable", ShaB));

        var plan = CommitDeltaPlanner.Create(before, after);

        Assert.Collection(
            plan.Entries,
            entry => AssertEntry(entry, CommitDeltaEntryKind.NewRefTip, "refs/remotes/origin/new-first", null, ShaD),
            entry => AssertEntry(entry, CommitDeltaEntryKind.ChangedRefRange, "refs/remotes/origin/main", ShaA, ShaE),
            entry => AssertEntry(entry, CommitDeltaEntryKind.NewRefTip, "refs/remotes/origin/new-last", null, ShaC));

        var batch = Assert.IsType<CommitDeltaNewRefBatch>(plan.NewRefBatch);
        Assert.Equal(
            new[] { "refs/remotes/origin/new-first", "refs/remotes/origin/new-last" },
            batch.Entries.Select(entry => entry.RefName));

        var changed = Assert.Single(plan.ChangedRefQueries);
        Assert.Equal("refs/remotes/origin/main", changed.RefName);
        Assert.Equal(ShaA, changed.OldSha);
        Assert.Equal(ShaE, changed.NewSha);
    }

    [Fact]
    public void Create_DoesNotGroupChangedRefs_WhenOldShaIsShared()
    {
        var before = Refs(
            ("refs/remotes/origin/slow-old-date", ShaA),
            ("refs/remotes/origin/fast-new-date", ShaA),
            ("refs/remotes/upstream/force-pushed", ShaA));
        var after = Refs(
            ("refs/remotes/origin/slow-old-date", ShaB),
            ("refs/remotes/origin/fast-new-date", ShaC),
            ("refs/remotes/upstream/force-pushed", ShaD));

        var plan = CommitDeltaPlanner.Create(before, after);

        Assert.Null(plan.NewRefBatch);
        Assert.Equal(3, plan.ChangedRefQueries.Count);
        Assert.Collection(
            plan.ChangedRefQueries,
            query => AssertRange(query, "refs/remotes/origin/slow-old-date", ShaA, ShaB),
            query => AssertRange(query, "refs/remotes/origin/fast-new-date", ShaA, ShaC),
            query => AssertRange(query, "refs/remotes/upstream/force-pushed", ShaA, ShaD));
    }

    [Fact]
    public void Create_KeepsInvalidChangedRangeIndependent_SoAValidNeighborStillHasItsPerRefPlan()
    {
        var before = Refs(
            ("refs/remotes/origin/invalid", "not-an-object"),
            ("refs/remotes/origin/valid", ShaA));
        var after = Refs(
            ("refs/remotes/origin/invalid", "also-not-an-object"),
            ("refs/remotes/origin/valid", ShaB));

        var plan = CommitDeltaPlanner.Create(before, after);

        Assert.Collection(
            plan.ChangedRefQueries,
            query => AssertRange(query, "refs/remotes/origin/invalid", "not-an-object", "also-not-an-object"),
            query => AssertRange(query, "refs/remotes/origin/valid", ShaA, ShaB));
    }

    [Fact]
    public void BuildNewRefBatchCommand_UsesNoWalkUnsortedAndStdin_WithoutCrossReachabilityRanges()
    {
        var before = Refs(("refs/remotes/origin/existing", ShaA));
        var after = Refs(
            ("refs/remotes/origin/ancestor-tip", ShaB),
            ("refs/remotes/origin/existing", ShaC),
            ("refs/remotes/origin/descendant-tip", ShaD));
        var plan = CommitDeltaPlanner.Create(before, after);
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(plan.NewRefBatch);

        var command = CommitDeltaPlanner.BuildNewRefBatchCommand(batch);

        Assert.Equal(
            new[]
            {
                "log",
                "--no-walk=unsorted",
                $"--format={CommitDeltaPlanner.MachineReadableFormat}",
                "--stdin"
            },
            command.Arguments);
        Assert.Equal($"{ShaB}\n{ShaD}\n", command.StandardInput);
        Assert.DoesNotContain("..", command.StandardInput, StringComparison.Ordinal);

        var changed = Assert.Single(plan.ChangedRefQueries);
        AssertRange(changed, "refs/remotes/origin/existing", ShaA, ShaC);
    }

    [Fact]
    public void DuplicateNewTips_AreKeptInOriginalBatchInput_ButCompletenessIsDistinct()
    {
        var after = Refs(
            ("refs/remotes/origin/first", ShaA),
            ("refs/remotes/upstream/same-tip", ShaA),
            ("refs/remotes/origin/last", ShaB));
        var plan = CommitDeltaPlanner.Create(Refs(), after);
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(plan.NewRefBatch);

        var command = CommitDeltaPlanner.BuildNewRefBatchCommand(batch);
        var output = Record(ShaB, "2222222", "last", "Later Author")
            + Record(ShaA, "1111111", "shared", "Earlier Author");

        var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(output, batch);

        Assert.Equal($"{ShaA}\n{ShaA}\n{ShaB}\n", command.StandardInput);
        Assert.True(parsed.Succeeded);
        Assert.Equal(2, parsed.RecordsByFullHash.Count);
    }

    [Fact]
    public void ParseAndRender_IgnoresGitDateOrTopologyOrder_AndRendersOriginalRefOrder()
    {
        var after = Refs(
            ("refs/remotes/origin/oldest-by-date", ShaA),
            ("refs/remotes/origin/newest-by-date", ShaB),
            ("refs/remotes/origin/topological-middle", ShaC));
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(Refs(), after).NewRefBatch);
        var gitOutputInDifferentOrder = Record(ShaB, "2222222", "newest", "New Author")
            + Record(ShaC, "3333333", "middle", "Middle Author")
            + Record(ShaA, "1111111", "oldest", "Old Author");

        var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(gitOutputInDifferentOrder, batch);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rendered = CommitDeltaPlanner.RenderNewRefBatchInOriginalOrder(batch, parsed, seen);

        Assert.True(parsed.Succeeded);
        Assert.Equal(
            new[]
            {
                "1111111 oldest (Old Author)",
                "2222222 newest (New Author)",
                "3333333 middle (Middle Author)"
            },
            rendered);
    }

    [Fact]
    public void ParseAndRender_PreservesDisplayFieldsIncludingUnicodeAndWhitespace()
    {
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(Refs(), Refs(("refs/remotes/origin/main", ShaA))).NewRefBatch);
        var output = Record(ShaA, "1111111", "기능: keep  inner spaces", "홍 길동");

        var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(output, batch);
        var rendered = CommitDeltaPlanner.RenderNewRefBatchInOriginalOrder(
            batch,
            parsed,
            new HashSet<string>(StringComparer.Ordinal));

        Assert.True(parsed.Succeeded);
        Assert.Equal("1111111 기능: keep  inner spaces (홍 길동)", Assert.Single(rendered));
    }

    [Fact]
    public void ParseAndValidateNewRefBatch_AcceptsSha256ObjectIds()
    {
        var sha256 = new string('a', 64);
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(Refs(), Refs(("refs/remotes/origin/main", sha256))).NewRefBatch);

        var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(
            Record(sha256, "aaaaaaaaaaaa", "sha256", "Author"),
            batch);

        Assert.True(parsed.Succeeded);
        Assert.Equal(CommitDeltaBatchFailure.None, parsed.Failure);
    }

    [Fact]
    public void ParseAndValidateNewRefBatch_ClassifiesIncompleteOutput()
    {
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(
                Refs(),
                Refs(
                    ("refs/remotes/origin/first", ShaA),
                    ("refs/remotes/origin/second", ShaB)))
            .NewRefBatch);

        var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(
            Record(ShaA, "1111111", "first", "Author"),
            batch);

        Assert.False(parsed.Succeeded);
        Assert.Equal(CommitDeltaBatchFailure.MissingExpectedTip, parsed.Failure);
        Assert.Empty(parsed.RecordsByFullHash);
    }

    [Fact]
    public void ParseAndValidateNewRefBatch_ClassifiesEmptySuccessfulCommandOutputAsIncomplete()
    {
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(Refs(), Refs(("refs/remotes/origin/main", ShaA))).NewRefBatch);

        var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(string.Empty, batch);

        Assert.False(parsed.Succeeded);
        Assert.Equal(CommitDeltaBatchFailure.MissingExpectedTip, parsed.Failure);
    }

    [Fact]
    public void ParseAndValidateNewRefBatch_ClassifiesUnexpectedAndDuplicateFullHashes()
    {
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(Refs(), Refs(("refs/remotes/origin/main", ShaA))).NewRefBatch);

        var unexpected = CommitDeltaPlanner.ParseAndValidateNewRefBatch(
            Record(ShaB, "2222222", "unexpected", "Author"),
            batch);
        var duplicate = CommitDeltaPlanner.ParseAndValidateNewRefBatch(
            Record(ShaA, "1111111", "first", "Author")
                + Record(ShaA, "1111111", "again", "Author"),
            batch);

        Assert.False(unexpected.Succeeded);
        Assert.Equal(CommitDeltaBatchFailure.UnexpectedTip, unexpected.Failure);
        Assert.False(duplicate.Succeeded);
        Assert.Equal(CommitDeltaBatchFailure.DuplicateRecord, duplicate.Failure);
    }

    [Fact]
    public void ParseAndValidateNewRefBatch_RejectsMalformedMachineOutput()
    {
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(Refs(), Refs(("refs/remotes/origin/main", ShaA))).NewRefBatch);
        var malformedOutputs = new[]
        {
            $"{ShaA}\0short\0subject\0author", // No record terminator.
            $"{ShaA}\0short\0subject\x1e", // Missing field.
            $"not-a-full-hash\0deadbee\0subject\0author\x1e",
            $"{ShaA}\0not-hex!\0subject\0author\x1e",
            $"{ShaA}\0fffffff\0subject\0author\x1e",
            $"{ShaA}\0\0subject\0author\x1e",
            $"{ShaA}\0{ShaA}\0subject\0author\0extra\x1e",
            $"{Record(ShaA, "1111111", "subject", "author")}garbage"
        };

        foreach (var output in malformedOutputs)
        {
            var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(output, batch);

            Assert.False(parsed.Succeeded);
            Assert.Equal(CommitDeltaBatchFailure.MalformedOutput, parsed.Failure);
            Assert.Empty(parsed.RecordsByFullHash);
        }
    }

    [Fact]
    public void InvalidNewTip_DisablesWholeBatch_AndKeepsPerRefEntriesForFallback()
    {
        var after = Refs(
            ("refs/remotes/origin/valid", ShaA),
            ("refs/remotes/origin/invalid", "not-an-object"));

        var plan = CommitDeltaPlanner.Create(Refs(), after);

        Assert.Null(plan.NewRefBatch);
        Assert.Equal(2, plan.Entries.Count);
        Assert.All(plan.Entries, entry => Assert.Equal(CommitDeltaEntryKind.NewRefTip, entry.Kind));
    }

    [Fact]
    public void CurrentDedupHelper_UsesDisplayedShortHashGloballyAndCaseSensitively()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var first = new CommitLogRecord(ShaA, "abc1234", "first", "Author");
        var sameShortDifferentFull = new CommitLogRecord(ShaB, "abc1234", "second", "Author");
        var differentCase = new CommitLogRecord(ShaC, "ABC1234", "third", "Author");

        Assert.True(CommitDeltaPlanner.TryRenderWithCurrentDedup(first, seen, out var firstLine));
        Assert.Equal("abc1234 first (Author)", firstLine);
        Assert.False(CommitDeltaPlanner.TryRenderWithCurrentDedup(sameShortDifferentFull, seen, out var duplicateLine));
        Assert.Null(duplicateLine);
        Assert.True(CommitDeltaPlanner.TryRenderWithCurrentDedup(differentCase, seen, out var caseDistinctLine));
        Assert.Equal("ABC1234 third (Author)", caseDistinctLine);
    }

    [Fact]
    public void CurrentDedupDisplayLineHelper_MatchesLegacySplitOnceBehavior()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        Assert.False(CommitDeltaPlanner.TryAddDisplayLineWithCurrentDedup("hash-only", seen, out var malformed));
        Assert.Null(malformed);
        Assert.True(CommitDeltaPlanner.TryAddDisplayLineWithCurrentDedup("abc1234 subject (Author)", seen, out var first));
        Assert.Equal("abc1234 subject (Author)", first);
        Assert.False(CommitDeltaPlanner.TryAddDisplayLineWithCurrentDedup("abc1234 other (Author)", seen, out var duplicate));
        Assert.Null(duplicate);
    }

    [Fact]
    public void ParseSucceedsForDistinctFullHashesWithSameDisplayedShortHash_AndRenderKeepsLegacyCollisionDedup()
    {
        const string collisionA = "abcdef0111111111111111111111111111111111";
        const string collisionB = "abcdef0222222222222222222222222222222222";
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(
                Refs(),
                Refs(
                    ("refs/remotes/origin/first", collisionA),
                    ("refs/remotes/origin/second", collisionB)))
            .NewRefBatch);
        var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(
            Record(collisionB, "abcdef0", "second", "Author")
                + Record(collisionA, "abcdef0", "first", "Author"),
            batch);

        var rendered = CommitDeltaPlanner.RenderNewRefBatchInOriginalOrder(
            batch,
            parsed,
            new HashSet<string>(StringComparer.Ordinal));

        Assert.True(parsed.Succeeded);
        Assert.Equal(2, parsed.RecordsByFullHash.Count);
        Assert.Equal(new[] { "abcdef0 first (Author)" }, rendered);
    }

    [Fact]
    public void RenderNewRefBatch_UsesTheSameGlobalShortHashSetAsEarlierRangeOutput()
    {
        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(
                Refs(),
                Refs(
                    ("refs/remotes/origin/first", ShaA),
                    ("refs/remotes/origin/second", ShaB)))
            .NewRefBatch);
        var parsed = CommitDeltaPlanner.ParseAndValidateNewRefBatch(
            Record(ShaA, "1111111", "hidden by earlier range", "Author")
                + Record(ShaB, "2222222", "visible", "Author"),
            batch);
        var seen = new HashSet<string>(StringComparer.Ordinal) { "1111111" };

        var rendered = CommitDeltaPlanner.RenderNewRefBatchInOriginalOrder(batch, parsed, seen);

        Assert.Equal(new[] { "2222222 visible (Author)" }, rendered);
    }

    [Fact]
    public void LargeBatch_KeepsArgumentsBoundedAndAllTipsInOrderedStdin()
    {
        const int refCount = 10_000;
        var after = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < refCount; index++)
        {
            after.Add(
                $"refs/remotes/origin/branch-{index:D5}",
                index.ToString("x40", System.Globalization.CultureInfo.InvariantCulture));
        }

        var batch = Assert.IsType<CommitDeltaNewRefBatch>(
            CommitDeltaPlanner.Create(Refs(), after).NewRefBatch);
        var command = CommitDeltaPlanner.BuildNewRefBatchCommand(batch);
        var stdinLines = command.StandardInput.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(4, command.Arguments.Count);
        Assert.Equal(refCount, stdinLines.Length);
        Assert.Equal(new string('0', 40), stdinLines[0]);
        Assert.Equal((refCount - 1).ToString("x40", System.Globalization.CultureInfo.InvariantCulture), stdinLines[^1]);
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

    private static string Record(string fullHash, string shortHash, string subject, string author)
    {
        return $"{fullHash}\0{shortHash}\0{subject}\0{author}\x1e\n";
    }

    private static void AssertEntry(
        CommitDeltaEntry entry,
        CommitDeltaEntryKind kind,
        string refName,
        string? oldSha,
        string newSha)
    {
        Assert.Equal(kind, entry.Kind);
        Assert.Equal(refName, entry.RefName);
        Assert.Equal(oldSha, entry.OldSha);
        Assert.Equal(newSha, entry.NewSha);
    }

    private static void AssertRange(CommitDeltaRangeQuery query, string refName, string oldSha, string newSha)
    {
        Assert.Equal(refName, query.RefName);
        Assert.Equal(oldSha, query.OldSha);
        Assert.Equal(newSha, query.NewSha);
    }
}
