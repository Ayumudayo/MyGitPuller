using GitPuller;

namespace GitPuller_WinUI.Services;

/// <summary>
/// Tracks management mutations and correlates their filesystem watcher events
/// for one normalized library root. The coordinator gate serializes all calls.
/// </summary>
internal sealed class RepositoryInventoryMutationTracker
{
    private static readonly TimeSpan EventGracePeriod = TimeSpan.FromSeconds(5);

    private readonly string libraryRoot;
    private readonly TimeProvider timeProvider;
    private readonly Dictionary<Guid, RepositoryInventoryMutation> activeMutations = [];
    private readonly List<RepositoryInventoryCompletedMutationLease> completedMutationLeases = [];

    public RepositoryInventoryMutationTracker(string libraryRoot, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        this.libraryRoot = NormalizePath(libraryRoot);
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public RepositoryInventoryMutation Begin(
        RepositoryInventoryStamp stamp,
        IEnumerable<string>? expectedPaths)
    {
        return new RepositoryInventoryMutation(
            Guid.NewGuid(),
            libraryRoot,
            (expectedPaths ?? [])
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(NormalizePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            stamp);
    }

    public void Track(RepositoryInventoryMutation mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        activeMutations.Add(mutation.Id, mutation);
    }

    public bool TryConsumeActive(Guid mutationId)
    {
        return activeMutations.Remove(mutationId);
    }

    public bool Abort(Guid mutationId)
    {
        return activeMutations.Remove(mutationId);
    }

    public void AddCompletedLease(RepositoryInventoryMutation mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        completedMutationLeases.Add(new RepositoryInventoryCompletedMutationLease(
            mutation,
            timeProvider.GetUtcNow() + EventGracePeriod));
    }

    public void RemoveExpiredLeases()
    {
        var now = timeProvider.GetUtcNow();
        completedMutationLeases.RemoveAll(lease => lease.ExpiresAt <= now);
    }

    public bool IsCorrelatedMutationEvent(RepositoryWatcherChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        foreach (var mutation in activeMutations.Values.Concat(completedMutationLeases.Select(lease => lease.Mutation)))
        {
            if (IsMutationMatch(mutation, change.Path)
                || IsMutationMatch(mutation, change.OldPath))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsMutationMatch(RepositoryInventoryMutation mutation, string? eventPath)
    {
        if (string.IsNullOrWhiteSpace(eventPath))
        {
            return false;
        }

        var normalizedEventPath = NormalizePath(eventPath);
        var configPath = LibraryConfigStore.GetDefaultConfigPath(libraryRoot);
        var configDirectory = Path.GetDirectoryName(configPath)!;
        if (PathsEqual(normalizedEventPath, configPath)
            || PathsEqual(normalizedEventPath, configDirectory)
            || PathsEqual(Path.GetDirectoryName(normalizedEventPath), configDirectory))
        {
            return true;
        }

        return mutation.ExpectedPaths.Any(expectedPath =>
            PathsEqual(normalizedEventPath, expectedPath)
            || IsBelow(normalizedEventPath, expectedPath)
            || (!PathsEqual(normalizedEventPath, libraryRoot)
                && IsBelow(expectedPath, normalizedEventPath)
                && IsBelow(normalizedEventPath, libraryRoot)));
    }

    private static bool IsBelow(string path, string parent)
    {
        return path.StartsWith(
            parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathsEqual(string? left, string? right)
    {
        return !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        return string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

internal sealed record RepositoryInventoryCompletedMutationLease(
    RepositoryInventoryMutation Mutation,
    DateTimeOffset ExpiresAt);
