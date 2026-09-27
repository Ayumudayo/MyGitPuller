namespace GitPuller;

internal sealed record LocalBranchState(
    string FullRefName,
    string BranchName,
    string Sha,
    string? UpstreamShortName,
    bool IsCurrent);

internal sealed record LocalRefsSnapshot(
    bool Succeeded,
    IReadOnlyDictionary<string, LocalBranchState> Branches,
    string? CurrentBranchName,
    string Output)
{
    private const string LocalRefPrefix = "refs/heads/";

    public static LocalRefsSnapshot Failed(string output)
    {
        return new LocalRefsSnapshot(
            Succeeded: false,
            new Dictionary<string, LocalBranchState>(StringComparer.Ordinal),
            CurrentBranchName: null,
            output);
    }

    public static bool TryParse(string output, out LocalRefsSnapshot snapshot)
    {
        output ??= string.Empty;
        var branches = new Dictionary<string, LocalBranchState>(StringComparer.Ordinal);
        string? currentBranchName = null;

        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length == 0)
            {
                continue;
            }

            var fields = line.Split('\0');
            if (fields.Length != 4
                || !fields[0].StartsWith(LocalRefPrefix, StringComparison.Ordinal)
                || fields[0].Length == LocalRefPrefix.Length
                || string.IsNullOrEmpty(fields[1])
                || !IsValidHeadMarker(fields[3]))
            {
                snapshot = Failed(output);
                return false;
            }

            var branchName = fields[0][LocalRefPrefix.Length..];
            var isCurrent = string.Equals(fields[3], "*", StringComparison.Ordinal);
            if (isCurrent && currentBranchName != null)
            {
                snapshot = Failed(output);
                return false;
            }

            var branch = new LocalBranchState(
                fields[0],
                branchName,
                fields[1],
                string.IsNullOrEmpty(fields[2]) ? null : fields[2],
                isCurrent);

            if (!branches.TryAdd(branch.FullRefName, branch))
            {
                snapshot = Failed(output);
                return false;
            }

            if (isCurrent)
            {
                currentBranchName = branchName;
            }
        }

        snapshot = new LocalRefsSnapshot(
            Succeeded: true,
            branches,
            currentBranchName,
            output);
        return true;
    }

    private static bool IsValidHeadMarker(string marker)
    {
        return string.Equals(marker, "*", StringComparison.Ordinal)
            || marker.Length == 0
            || marker.All(character => character == ' ');
    }
}
