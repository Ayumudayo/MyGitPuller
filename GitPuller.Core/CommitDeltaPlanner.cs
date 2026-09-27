using System.Collections.ObjectModel;

namespace GitPuller;

internal enum CommitDeltaEntryKind
{
    NewRefTip,
    ChangedRefRange
}

internal enum CommitDeltaBatchFailure
{
    None,
    MalformedOutput,
    UnexpectedTip,
    DuplicateRecord,
    MissingExpectedTip
}

internal sealed record CommitDeltaEntry(
    CommitDeltaEntryKind Kind,
    string RefName,
    string? OldSha,
    string NewSha);

internal sealed record CommitDeltaRangeQuery(
    string RefName,
    string OldSha,
    string NewSha);

internal sealed record CommitDeltaBatchCommand(
    IReadOnlyList<string> Arguments,
    string StandardInput);

internal sealed record CommitLogRecord(
    string FullHash,
    string ShortHash,
    string Subject,
    string Author)
{
    public string DisplayText => $"{ShortHash} {Subject} ({Author})";
}

internal sealed class CommitDeltaNewRefBatch
{
    public CommitDeltaNewRefBatch(IReadOnlyList<CommitDeltaEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0 || entries.Any(entry => entry.Kind != CommitDeltaEntryKind.NewRefTip))
        {
            throw new ArgumentException("A new-ref batch must contain at least one new-ref entry.", nameof(entries));
        }

        Entries = Array.AsReadOnly(entries.ToArray());
    }

    public IReadOnlyList<CommitDeltaEntry> Entries { get; }
}

internal sealed class CommitDeltaPlan
{
    public CommitDeltaPlan(
        IReadOnlyList<CommitDeltaEntry> entries,
        CommitDeltaNewRefBatch? newRefBatch,
        IReadOnlyList<CommitDeltaRangeQuery> changedRefQueries)
    {
        Entries = Array.AsReadOnly(entries.ToArray());
        NewRefBatch = newRefBatch;
        ChangedRefQueries = Array.AsReadOnly(changedRefQueries.ToArray());
    }

    public IReadOnlyList<CommitDeltaEntry> Entries { get; }
    public CommitDeltaNewRefBatch? NewRefBatch { get; }
    public IReadOnlyList<CommitDeltaRangeQuery> ChangedRefQueries { get; }
}

internal sealed class CommitDeltaBatchParseResult
{
    private static readonly IReadOnlyDictionary<string, CommitLogRecord> EmptyRecords =
        new ReadOnlyDictionary<string, CommitLogRecord>(
            new Dictionary<string, CommitLogRecord>(StringComparer.OrdinalIgnoreCase));

    private CommitDeltaBatchParseResult(
        bool succeeded,
        CommitDeltaBatchFailure failure,
        IReadOnlyDictionary<string, CommitLogRecord> recordsByFullHash)
    {
        Succeeded = succeeded;
        Failure = failure;
        RecordsByFullHash = recordsByFullHash;
    }

    public bool Succeeded { get; }
    public CommitDeltaBatchFailure Failure { get; }
    public IReadOnlyDictionary<string, CommitLogRecord> RecordsByFullHash { get; }

    public static CommitDeltaBatchParseResult Success(Dictionary<string, CommitLogRecord> records)
    {
        return new CommitDeltaBatchParseResult(
            succeeded: true,
            CommitDeltaBatchFailure.None,
            new ReadOnlyDictionary<string, CommitLogRecord>(records));
    }

    public static CommitDeltaBatchParseResult Failed(CommitDeltaBatchFailure failure)
    {
        if (failure == CommitDeltaBatchFailure.None)
        {
            throw new ArgumentOutOfRangeException(nameof(failure));
        }

        return new CommitDeltaBatchParseResult(
            succeeded: false,
            failure,
            EmptyRecords);
    }
}

internal static class CommitDeltaPlanner
{
    internal const string MachineReadableFormat = "%H%x00%h%x00%s%x00%an%x1e";

    public static CommitDeltaPlan Create(
        IReadOnlyDictionary<string, string> beforeRefs,
        IReadOnlyDictionary<string, string> afterRefs)
    {
        ArgumentNullException.ThrowIfNull(beforeRefs);
        ArgumentNullException.ThrowIfNull(afterRefs);

        var entries = new List<CommitDeltaEntry>();
        var newRefEntries = new List<CommitDeltaEntry>();
        var changedRefQueries = new List<CommitDeltaRangeQuery>();

        foreach (var (refName, newSha) in afterRefs)
        {
            if (refName.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            if (!beforeRefs.TryGetValue(refName, out var oldSha))
            {
                var entry = new CommitDeltaEntry(
                    CommitDeltaEntryKind.NewRefTip,
                    refName,
                    OldSha: null,
                    newSha);
                entries.Add(entry);
                newRefEntries.Add(entry);
                continue;
            }

            if (string.Equals(oldSha, newSha, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            entries.Add(new CommitDeltaEntry(
                CommitDeltaEntryKind.ChangedRefRange,
                refName,
                oldSha,
                newSha));
            changedRefQueries.Add(new CommitDeltaRangeQuery(refName, oldSha, newSha));
        }

        // One invalid tip must not cause a partial batch. The caller can retain the
        // current per-ref path for every new ref when the complete batch is unsafe.
        var canBatchAllNewRefs = newRefEntries.Count > 0
            && newRefEntries.All(entry => IsFullObjectId(entry.NewSha));
        var newRefBatch = canBatchAllNewRefs
            ? new CommitDeltaNewRefBatch(newRefEntries)
            : null;

        return new CommitDeltaPlan(entries, newRefBatch, changedRefQueries);
    }

    public static CommitDeltaBatchCommand BuildNewRefBatchCommand(CommitDeltaNewRefBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        var arguments = Array.AsReadOnly(
            new[]
            {
                "log",
                "--no-walk=unsorted",
                $"--format={MachineReadableFormat}",
                "--stdin"
            });
        var standardInput = string.Join('\n', batch.Entries.Select(entry => entry.NewSha)) + '\n';
        return new CommitDeltaBatchCommand(arguments, standardInput);
    }

    public static CommitDeltaBatchParseResult ParseAndValidateNewRefBatch(
        string output,
        CommitDeltaNewRefBatch batch)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(batch);

        var expectedTips = new HashSet<string>(
            batch.Entries.Select(entry => entry.NewSha),
            StringComparer.OrdinalIgnoreCase);
        var records = new Dictionary<string, CommitLogRecord>(StringComparer.OrdinalIgnoreCase);
        if (output.Length == 0)
        {
            return ValidateCompleteness(expectedTips, records);
        }

        var offset = 0;

        while (offset < output.Length)
        {
            var terminator = output.IndexOf('\x1e', offset);
            if (terminator < 0)
            {
                return ContainsOnlyLineEndings(output.AsSpan(offset))
                    ? ValidateCompleteness(expectedTips, records)
                    : CommitDeltaBatchParseResult.Failed(CommitDeltaBatchFailure.MalformedOutput);
            }

            var recordText = TrimLineEndings(output.AsSpan(offset, terminator - offset));
            offset = terminator + 1;
            if (recordText.Length == 0)
            {
                return CommitDeltaBatchParseResult.Failed(CommitDeltaBatchFailure.MalformedOutput);
            }

            var fields = recordText.ToString().Split('\0');
            if (fields.Length != 4
                || !IsFullObjectId(fields[0])
                || !IsValidShortObjectId(fields[1], fields[0]))
            {
                return CommitDeltaBatchParseResult.Failed(CommitDeltaBatchFailure.MalformedOutput);
            }

            var record = new CommitLogRecord(fields[0], fields[1], fields[2], fields[3]);
            if (!expectedTips.Contains(record.FullHash))
            {
                return CommitDeltaBatchParseResult.Failed(CommitDeltaBatchFailure.UnexpectedTip);
            }

            if (!records.TryAdd(record.FullHash, record))
            {
                return CommitDeltaBatchParseResult.Failed(CommitDeltaBatchFailure.DuplicateRecord);
            }
        }

        return ValidateCompleteness(expectedTips, records);
    }

    public static IReadOnlyList<string> RenderNewRefBatchInOriginalOrder(
        CommitDeltaNewRefBatch batch,
        CommitDeltaBatchParseResult parsed,
        HashSet<string> seenShortHashes)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(seenShortHashes);
        if (!parsed.Succeeded)
        {
            throw new InvalidOperationException("An invalid or incomplete new-ref batch cannot be rendered.");
        }

        var rendered = new List<string>(batch.Entries.Count);
        foreach (var entry in batch.Entries)
        {
            if (TryRenderNewRefEntry(entry, parsed, seenShortHashes, out var displayLine))
            {
                rendered.Add(displayLine!);
            }
        }

        return rendered.AsReadOnly();
    }

    public static bool TryRenderNewRefEntry(
        CommitDeltaEntry entry,
        CommitDeltaBatchParseResult parsed,
        HashSet<string> seenShortHashes,
        out string? displayLine)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(seenShortHashes);
        if (entry.Kind != CommitDeltaEntryKind.NewRefTip)
        {
            throw new ArgumentException("Only a new-ref entry can be rendered from the new-ref batch.", nameof(entry));
        }

        if (!parsed.Succeeded)
        {
            throw new InvalidOperationException("An invalid or incomplete new-ref batch cannot be rendered.");
        }

        if (!parsed.RecordsByFullHash.TryGetValue(entry.NewSha, out var record))
        {
            throw new InvalidOperationException("A validated new-ref batch is missing an expected record.");
        }

        return TryRenderWithCurrentDedup(record, seenShortHashes, out displayLine);
    }

    public static bool TryRenderWithCurrentDedup(
        CommitLogRecord record,
        HashSet<string> seenShortHashes,
        out string? displayLine)
    {
        ArgumentNullException.ThrowIfNull(record);
        return TryAddDisplayLineWithCurrentDedup(record.DisplayText, seenShortHashes, out displayLine);
    }

    public static bool TryAddDisplayLineWithCurrentDedup(
        string candidateDisplayLine,
        HashSet<string> seenShortHashes,
        out string? displayLine)
    {
        ArgumentNullException.ThrowIfNull(candidateDisplayLine);
        ArgumentNullException.ThrowIfNull(seenShortHashes);

        // Keep this exactly aligned with GitPullerRunner.ParseAndAddCommits:
        // split once on ASCII space and use the displayed short hash as the key.
        var parts = candidateDisplayLine.Split(new[] { ' ' }, 2);
        if (parts.Length < 2 || !seenShortHashes.Add(parts[0]))
        {
            displayLine = null;
            return false;
        }

        displayLine = candidateDisplayLine;
        return true;
    }

    private static CommitDeltaBatchParseResult ValidateCompleteness(
        HashSet<string> expectedTips,
        Dictionary<string, CommitLogRecord> records)
    {
        if (records.Count != expectedTips.Count
            || expectedTips.Any(expectedTip => !records.ContainsKey(expectedTip)))
        {
            return CommitDeltaBatchParseResult.Failed(CommitDeltaBatchFailure.MissingExpectedTip);
        }

        return CommitDeltaBatchParseResult.Success(records);
    }

    private static bool IsFullObjectId(string value)
    {
        return value != null
            && (value.Length == 40 || value.Length == 64)
            && value.All(IsAsciiHexDigit);
    }

    private static bool IsValidShortObjectId(string shortHash, string fullHash)
    {
        return shortHash.Length is >= 4 and <= 64
            && shortHash.Length <= fullHash.Length
            && shortHash.All(IsAsciiHexDigit)
            && fullHash.StartsWith(shortHash, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAsciiHexDigit(char character)
    {
        return character is >= '0' and <= '9'
            or >= 'a' and <= 'f'
            or >= 'A' and <= 'F';
    }

    private static ReadOnlySpan<char> TrimLineEndings(ReadOnlySpan<char> value)
    {
        while (value.Length > 0 && value[0] is '\r' or '\n')
        {
            value = value[1..];
        }

        while (value.Length > 0 && value[^1] is '\r' or '\n')
        {
            value = value[..^1];
        }

        return value;
    }

    private static bool ContainsOnlyLineEndings(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (character is not ('\r' or '\n'))
            {
                return false;
            }
        }

        return true;
    }
}
