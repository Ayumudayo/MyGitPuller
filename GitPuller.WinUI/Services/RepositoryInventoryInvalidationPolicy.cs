using GitPuller;

namespace GitPuller_WinUI.Services;

internal readonly record struct RepositoryInventoryInvalidationDecision(
    RepositoryInventoryDirtyKind DirtyKind,
    RepositoryInventoryInvalidationReason? Reason)
{
    public bool ShouldInvalidate => DirtyKind != RepositoryInventoryDirtyKind.None;

    public static RepositoryInventoryInvalidationDecision None { get; } =
        new(RepositoryInventoryDirtyKind.None, null);
}

internal readonly record struct RepositoryInventoryScanPolicyEvaluation(
    string Fingerprint,
    RepositoryInventoryInvalidationDecision Invalidation);

/// <summary>
/// Computes inventory invalidation and cache-reuse decisions without owning coordinator state.
/// The coordinator remains responsible for applying these decisions under its gate.
/// </summary>
internal static class RepositoryInventoryInvalidationPolicy
{
    public static RepositoryInventoryScanPolicyEvaluation EvaluateScanPolicy(
        string currentFingerprint,
        LibraryConfig config)
    {
        ArgumentNullException.ThrowIfNull(currentFingerprint);
        ArgumentNullException.ThrowIfNull(config);

        var fingerprint = CreateScanPolicyFingerprint(config);
        var invalidation = string.Equals(currentFingerprint, fingerprint, StringComparison.Ordinal)
            ? RepositoryInventoryInvalidationDecision.None
            : new RepositoryInventoryInvalidationDecision(
                RepositoryInventoryDirtyKind.Topology,
                RepositoryInventoryInvalidationReason.ScanPolicyChanged);

        return new RepositoryInventoryScanPolicyEvaluation(fingerprint, invalidation);
    }

    public static bool CanReuseSnapshot(
        bool hasSnapshot,
        RepositoryInventoryDirtyKind dirtyKind,
        bool watcherAvailable,
        DateTimeOffset scannedAt,
        DateTimeOffset now,
        TimeSpan sessionMaximumAge)
    {
        return hasSnapshot
            && dirtyKind == RepositoryInventoryDirtyKind.None
            && watcherAvailable
            && now - scannedAt <= sessionMaximumAge;
    }

    public static bool HasExceededSessionMaximumAge(
        bool hasSnapshot,
        DateTimeOffset scannedAt,
        DateTimeOffset now,
        TimeSpan sessionMaximumAge)
    {
        return hasSnapshot && now - scannedAt > sessionMaximumAge;
    }

    public static string CreateScanPolicyFingerprint(LibraryConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return string.Join(
            "\n",
            GitRepositoryScanPolicy.FromConfig(config).ExcludedRelativePaths);
    }

    public static RepositoryInventoryInvalidationDecision ClassifyWatcherChange(
        string libraryRoot,
        RepositoryInventory? inventory,
        RepositoryWatcherChange change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(change);

        if (change.Kind == RepositoryWatcherChangeKind.Error)
        {
            return new RepositoryInventoryInvalidationDecision(
                RepositoryInventoryDirtyKind.Topology,
                RepositoryInventoryInvalidationReason.WatcherOverflow);
        }

        var paths = new[] { change.Path, change.OldPath }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => NormalizePath(path!))
            .ToArray();

        foreach (var path in paths)
        {
            if (PathsEqual(path, LibraryConfigStore.GetDefaultConfigPath(libraryRoot)))
            {
                return TopologyChange(RepositoryInventoryInvalidationReason.WatcherTopologyChanged);
            }

            foreach (var repository in inventory?.Repositories ?? [])
            {
                var repoPath = NormalizePath(repository.Path);
                if (PathsEqual(path, repoPath))
                {
                    return TopologyChange(RepositoryInventoryInvalidationReason.WatcherTopologyChanged);
                }

                if (!IsBelow(path, repoPath))
                {
                    continue;
                }

                var gitAdminPath = Path.Combine(repoPath, ".git");
                if (PathsEqual(path, gitAdminPath))
                {
                    // The .git entry can be either an admin directory or a gitdir
                    // pointer file for linked worktrees. Its replacement/removal
                    // changes repository topology in either representation.
                    return TopologyChange(RepositoryInventoryInvalidationReason.WatcherTopologyChanged);
                }

                if (PathsEqual(path, Path.Combine(gitAdminPath, "config")))
                {
                    return new RepositoryInventoryInvalidationDecision(
                        RepositoryInventoryDirtyKind.Metadata,
                        RepositoryInventoryInvalidationReason.WatcherMetadataChanged);
                }

                if (PathsEqual(path, Path.Combine(gitAdminPath, "commondir"))
                    || IsGitAdministrativeTopologyPath(gitAdminPath, path))
                {
                    return TopologyChange(RepositoryInventoryInvalidationReason.WatcherTopologyChanged);
                }

                // Ordinary Git data churn below a known repository does not change inventory.
                goto NextPath;
            }

            if (Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)
                || change.IsDirectory
                || change.Kind is RepositoryWatcherChangeKind.Deleted or RepositoryWatcherChangeKind.Renamed)
            {
                return TopologyChange(RepositoryInventoryInvalidationReason.WatcherTopologyChanged);
            }

        NextPath:
            ;
        }

        return RepositoryInventoryInvalidationDecision.None;
    }

    private static RepositoryInventoryInvalidationDecision TopologyChange(
        RepositoryInventoryInvalidationReason reason)
    {
        return new RepositoryInventoryInvalidationDecision(RepositoryInventoryDirtyKind.Topology, reason);
    }

    private static bool IsGitAdministrativeTopologyPath(string gitAdminPath, string path)
    {
        var worktreesPath = Path.Combine(gitAdminPath, "worktrees");
        var modulesPath = Path.Combine(gitAdminPath, "modules");
        return PathsEqual(path, worktreesPath)
            || IsBelow(path, worktreesPath)
            || PathsEqual(path, modulesPath)
            || IsBelow(path, modulesPath);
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
