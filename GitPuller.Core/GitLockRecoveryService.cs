using System.Diagnostics;
using System.Text;

namespace GitPuller;

internal enum GitLockOwnerState
{
    Active,
    Unknown,
    ExclusiveDeletionLeaseAcquired
}

internal enum GitLockCleanupContext
{
    Proactive,
    ObservedGitLockFailure,
    TimedOutGitProcessTreeExited
}

internal sealed record GitLockOwnerAssessment(
    GitLockOwnerState State,
    IGitLockDeletionLease? DeletionLease,
    string Explanation);

internal sealed record GitLockFileSnapshot(
    DateTime CreationTimeUtc,
    DateTime LastWriteTimeUtc,
    long Length,
    uint VolumeSerialNumber,
    ulong FileIndex);

/// <summary>
/// A lease must both establish that no Git operation can still publish the lock and keep
/// that guarantee valid until deletion has completed. A point-in-time process or file probe
/// is not sufficient.
/// </summary>
internal interface IGitLockDeletionLease : IDisposable
{
    bool TryGetSnapshot(out GitLockFileSnapshot? snapshot, out string? failureReason);
    bool TryDelete(string lockPath, out string? failureReason);
}

internal interface IGitLockOwnerProbe
{
    GitLockOwnerAssessment AcquireDeletionLease(string repoPath, string lockPath);
}

internal sealed class FailClosedGitLockOwnerProbe : IGitLockOwnerProbe
{
    public GitLockOwnerAssessment AcquireDeletionLease(string repoPath, string lockPath)
    {
        return new GitLockOwnerAssessment(
            GitLockOwnerState.Unknown,
            DeletionLease: null,
            "No reliable, race-free Git lock owner lease is available on this platform.");
    }
}

internal sealed class GitLockRecoveryService
{
    private readonly IGitLockOwnerProbe ownerProbe;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly bool supportsRecentOrphanCleanup;

    public GitLockRecoveryService()
        : this(OperatingSystem.IsWindows() ? new WindowsGitLockOwnerProbe() : new FailClosedGitLockOwnerProbe(), () => DateTimeOffset.UtcNow)
    {
    }

    internal GitLockRecoveryService(
        IGitLockOwnerProbe ownerProbe,
        Func<DateTimeOffset>? utcNow = null,
        bool? supportsRecentOrphanCleanup = null)
    {
        this.ownerProbe = ownerProbe ?? throw new ArgumentNullException(nameof(ownerProbe));
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        // Default construction only enables recent-lock inspection for the validated Windows owner probe.
        // The override is an internal seam for exercising the lease/metadata contract deterministically.
        this.supportsRecentOrphanCleanup = supportsRecentOrphanCleanup
            ?? (OperatingSystem.IsWindows() && ownerProbe is WindowsGitLockOwnerProbe);
    }

    public void Cleanup(
        string repoPath,
        GitPullerOptions options,
        RepoResult? result,
        GitLockCleanupContext context = GitLockCleanupContext.Proactive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoPath);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.StaleGitLockCleanup)
        {
            return;
        }

        var scan = ScanGitLockFiles(repoPath);
        result?.LockRecoveryMetrics.AddScan(
            scan.Elapsed,
            scan.GitAdminDirectoriesVisited,
            scan.NestedDirectoriesVisited,
            scan.LockFiles.Count,
            scan.Diagnostics.Count);
        foreach (var diagnostic in scan.Diagnostics)
        {
            AddWarning(result, $"Git lock scan was incomplete: {diagnostic}");
        }

        var windowsOwnerProbe = ownerProbe as WindowsGitLockOwnerProbe;
        GitLockCleanupSnapshot? windowsCleanupSnapshot = null;
        try
        {
            foreach (var lockPath in scan.LockFiles)
            {
                var retained = true;
                try
                {
                    var before = TryReadLockMetadata(lockPath, out var metadataError);
                    if (before == null)
                    {
                        if (!string.IsNullOrWhiteSpace(metadataError))
                        {
                            AddWarning(result, $"Git lock scan could not inspect '{lockPath}': {metadataError}");
                        }
                        else
                        {
                            // The candidate disappeared after enumeration, so it was not retained.
                            retained = false;
                        }

                        continue;
                    }

                    var age = utcNow() - new DateTimeOffset(before.LastWriteTimeUtc, TimeSpan.Zero);
                    var mayInspectRecentOrphan = (context is GitLockCleanupContext.ObservedGitLockFailure
                        or GitLockCleanupContext.TimedOutGitProcessTreeExited)
                        && supportsRecentOrphanCleanup;
                    if (age < options.StaleGitLockAge && !mayInspectRecentOrphan)
                    {
                        result?.LockRecoveryMetrics.RecordAgeGatedSkip();
                        var recentLockExplanation = context switch
                        {
                            GitLockCleanupContext.ObservedGitLockFailure => "Recent-lock recovery after an observed Git lock failure requires a validated Windows owner probe and exclusive deletion lease. No owner check was performed.",
                            GitLockCleanupContext.TimedOutGitProcessTreeExited => "Recent-lock recovery after a timed out Git command requires confirmed process-tree exit, a validated Windows owner probe, and an exclusive deletion lease. No owner check was performed.",
                            _ => "No owner check was performed."
                        };
                        AddWarning(result,
                            $"Retained recent Git lock file ({FormatAge(age)} old; configured minimum age {FormatAge(options.StaleGitLockAge)}): {lockPath}. {recentLockExplanation}");
                        continue;
                    }

                    GitLockOwnerAssessment assessment;
                    try
                    {
                        if (windowsOwnerProbe != null)
                        {
                            // Capture each candidate's file identity before the one process scan.
                            // The identity check prevents a lock created after that scan from
                            // inheriting its owner-free result, while avoiding a full process scan
                            // for every nested lock file.
                            windowsCleanupSnapshot ??= windowsOwnerProbe.CaptureCleanupSnapshot(repoPath, scan.LockFiles);
                            assessment = windowsOwnerProbe.AcquireDeletionLease(repoPath, lockPath, windowsCleanupSnapshot);
                        }
                        else
                        {
                            assessment = ownerProbe.AcquireDeletionLease(repoPath, lockPath);
                        }
                    }
                    catch
                    {
                        result?.LockRecoveryMetrics.RecordUnknownOwnerProbe();
                        throw;
                    }

                    result?.LockRecoveryMetrics.RecordOwnerProbe(
                        assessment.State == GitLockOwnerState.ExclusiveDeletionLeaseAcquired && assessment.DeletionLease == null
                            ? GitLockOwnerState.Unknown
                            : assessment.State);
                    if (assessment.State != GitLockOwnerState.ExclusiveDeletionLeaseAcquired
                        || assessment.DeletionLease == null)
                    {
                        var state = assessment.State == GitLockOwnerState.Active
                            ? "an active Git process may own the lock"
                            : "the owner state is unknown";
                        AddWarning(result,
                            $"Retained Git lock file ({FormatAge(age)} old; {state}): {lockPath}. {assessment.Explanation}");
                        continue;
                    }

                    using (assessment.DeletionLease)
                    {
                        if (!assessment.DeletionLease.TryGetSnapshot(out var heldSnapshot, out var snapshotFailure)
                            || heldSnapshot == null)
                        {
                            AddWarning(result,
                                $"Retained Git lock file because metadata could not be read through the exclusive handle: {lockPath}. {snapshotFailure}");
                            continue;
                        }

                        // Compare the initial path metadata with metadata read through the pinned
                        // handle. This prevents a fresh file substituted between the age check
                        // and owner probe from inheriting an older lock's age decision.
                        if (before.CreationTimeUtc != heldSnapshot.CreationTimeUtc
                            || before.LastWriteTimeUtc != heldSnapshot.LastWriteTimeUtc
                            || before.Length != heldSnapshot.Length)
                        {
                            AddWarning(result,
                                $"Retained Git lock file because its identity metadata changed during the ownership check: {lockPath}");
                            continue;
                        }

                        // The exclusive share mode prevents path replacement while held; this
                        // second path read also detects unexpected filesystem behavior.
                        var after = TryReadLockMetadata(lockPath, out metadataError);
                        if (after == null)
                        {
                            AddWarning(result,
                                $"Retained Git lock file because it disappeared or became inaccessible during the ownership check: {lockPath}. {metadataError}");
                            continue;
                        }

                        if (heldSnapshot.CreationTimeUtc != after.CreationTimeUtc
                            || heldSnapshot.LastWriteTimeUtc != after.LastWriteTimeUtc
                            || heldSnapshot.Length != after.Length)
                        {
                            AddWarning(result,
                                $"Retained Git lock file because its identity metadata changed during the ownership check: {lockPath}");
                            continue;
                        }

                        age = utcNow() - new DateTimeOffset(heldSnapshot.LastWriteTimeUtc, TimeSpan.Zero);
                        if (age < options.StaleGitLockAge && !mayInspectRecentOrphan)
                        {
                            result?.LockRecoveryMetrics.RecordAgeGatedSkip();
                            AddWarning(result,
                                $"Retained recent Git lock file ({FormatAge(age)} old; configured minimum age {FormatAge(options.StaleGitLockAge)}): {lockPath}. The held-handle metadata was newer than the initial scan.");
                            continue;
                        }

                        if (assessment.DeletionLease.TryDelete(lockPath, out var failureReason))
                        {
                            result?.LockRecoveryMetrics.RecordDeleteSuccess();
                            retained = false;
                            AddWarning(result,
                                $"Removed Git lock file ({FormatAge(age)} old; a race-free deletion lease was held): {lockPath}");
                        }
                        else
                        {
                            AddWarning(result,
                                $"Retained Git lock file ({FormatAge(age)} old; deletion lease could not remove it): {lockPath}. {failureReason ?? "Deletion failed."}");
                        }
                    }
                }
                catch (FileNotFoundException)
                {
                    retained = false;
                }
                catch (DirectoryNotFoundException)
                {
                    retained = false;
                }
                catch (Exception ex)
                {
                    AddWarning(result, $"Retained Git lock file after an inspection error: {lockPath}. {ex.Message}");
                }
                finally
                {
                    if (retained)
                    {
                        result?.LockRecoveryMetrics.RecordRetainedFile();
                    }
                }
            }
        }
        finally
        {
            windowsCleanupSnapshot?.Dispose();
        }
    }

    internal static IReadOnlyList<string> EnumerateGitLockFiles(string repoPath)
    {
        return ScanGitLockFiles(repoPath).LockFiles;
    }

    internal static GitLockScanResult ScanGitLockFiles(string repoPath)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var counters = new GitLockScanCounters();
        var diagnostics = new List<string>();
        var gitDirectories = EnumerateGitAdminDirectories(repoPath, diagnostics, counters);
        var lockFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var gitDirectory in gitDirectories)
        {
            foreach (var file in SafeEnumerateFiles(gitDirectory, "*.lock", diagnostics))
            {
                AddNormalized(lockFiles, file);
            }

            foreach (var refsRelativePath in new[] { "refs", "logs" })
            {
                var refsDirectory = Path.Combine(gitDirectory, refsRelativePath);
                foreach (var file in EnumerateFilesRecursivelyWithoutReparsePoints(refsDirectory, "*.lock", diagnostics, counters))
                {
                    AddNormalized(lockFiles, file);
                }
            }
        }

        return new GitLockScanResult(
            lockFiles.ToArray(),
            diagnostics.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Stopwatch.GetElapsedTime(startedAt),
            counters.GitAdminDirectoriesVisited,
            counters.NestedDirectoriesVisited);
    }

    private static IReadOnlyList<string> EnumerateGitAdminDirectories(string repoPath, List<string> diagnostics, GitLockScanCounters counters)
    {
        string rootGitDirectory;
        try
        {
            rootGitDirectory = GitRepositorySupport.ResolveGitDirPath(repoPath);
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Could not resolve the repository gitdir for '{repoPath}': {ex.Message}");
            return Array.Empty<string>();
        }

        var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(rootGitDirectory);
        if (!string.Equals(rootGitDirectory, repoPath, StringComparison.OrdinalIgnoreCase)
            && !TryDirectoryExists(rootGitDirectory, diagnostics))
        {
            diagnostics.Add($"Resolved gitdir does not exist or is inaccessible: '{rootGitDirectory}'.");
        }

        while (pending.Count > 0)
        {
            var current = NormalizePath(pending.Pop());
            if (current == null)
            {
                diagnostics.Add("A gitdir or commondir path could not be normalized.");
                continue;
            }

            if (!discovered.Add(current))
            {
                continue;
            }

            counters.GitAdminDirectoriesVisited++;

            if (!TryDirectoryExists(current, diagnostics))
            {
                diagnostics.Add($"Git admin directory is missing or inaccessible: '{current}'.");
                continue;
            }

            var commonDirectoryFile = Path.Combine(current, "commondir");
            if (TryFileExists(commonDirectoryFile, diagnostics, reportMissing: false))
            {
                try
                {
                    var commonDirectoryValue = File.ReadAllText(commonDirectoryFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(commonDirectoryValue))
                    {
                        var commonDirectory = Path.IsPathRooted(commonDirectoryValue)
                            ? commonDirectoryValue
                            : Path.Combine(current, commonDirectoryValue);
                        if (NormalizePath(commonDirectory) == null)
                        {
                            diagnostics.Add($"commondir contains an invalid path in '{commonDirectoryFile}'.");
                            continue;
                        }

                        pending.Push(commonDirectory);
                    }
                    else
                    {
                        diagnostics.Add($"commondir is empty: '{commonDirectoryFile}'.");
                    }
                }
                catch (Exception ex)
                {
                    diagnostics.Add($"Could not read commondir '{commonDirectoryFile}': {ex.Message}");
                }
            }

            var modulesDirectory = Path.Combine(current, "modules");
            foreach (var submoduleGitDirectory in EnumerateSubmoduleGitDirectories(modulesDirectory, diagnostics, counters))
            {
                pending.Push(submoduleGitDirectory);
            }
        }

        return discovered.ToArray();
    }

    private static IEnumerable<string> EnumerateSubmoduleGitDirectories(string modulesDirectory, List<string> diagnostics, GitLockScanCounters counters)
    {
        if (!TryDirectoryExists(modulesDirectory, diagnostics, reportMissing: false))
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(modulesDirectory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            counters.NestedDirectoriesVisited++;
            foreach (var candidate in SafeEnumerateDirectories(current, diagnostics))
            {
                if (TryFileExists(Path.Combine(candidate, "HEAD"), diagnostics, reportMissing: false)
                    && TryDirectoryExists(Path.Combine(candidate, "objects"), diagnostics, reportMissing: false))
                {
                    yield return candidate;
                    var nestedModules = Path.Combine(candidate, "modules");
                    if (TryDirectoryExists(nestedModules, diagnostics, reportMissing: false))
                    {
                        pending.Push(nestedModules);
                    }
                }
                else
                {
                    pending.Push(candidate);
                }
            }
        }
    }

    private static IEnumerable<string> EnumerateFilesRecursivelyWithoutReparsePoints(string root, string pattern, List<string> diagnostics, GitLockScanCounters counters)
    {
        if (!TryDirectoryExists(root, diagnostics, reportMissing: false))
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            counters.NestedDirectoriesVisited++;
            foreach (var file in SafeEnumerateFiles(current, pattern, diagnostics))
            {
                yield return file;
            }

            foreach (var child in SafeEnumerateDirectories(current, diagnostics))
            {
                pending.Push(child);
            }
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string path, string pattern, List<string> diagnostics)
    {
        try
        {
            return Directory.GetFiles(path, pattern, SearchOption.TopDirectoryOnly);
        }
        catch (FileNotFoundException)
        {
            return Array.Empty<string>();
        }
        catch (DirectoryNotFoundException)
        {
            return Array.Empty<string>();
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Could not enumerate files in '{path}': {ex.Message}");
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path, List<string> diagnostics)
    {
        string[] directories;
        try
        {
            directories = Directory.GetDirectories(path);
        }
        catch (DirectoryNotFoundException)
        {
            return Array.Empty<string>();
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Could not enumerate directories in '{path}': {ex.Message}");
            return Array.Empty<string>();
        }

        return directories.Where(directory =>
        {
            try
            {
                var isReparsePoint = (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0;
                if (isReparsePoint)
                {
                    diagnostics.Add($"Skipped reparse directory while scanning git admin paths: '{directory}'.");
                }

                return !isReparsePoint;
            }
            catch (Exception ex)
            {
                diagnostics.Add($"Could not inspect directory attributes for '{directory}': {ex.Message}");
                return false;
            }
        });
    }

    private static bool TryDirectoryExists(string path, List<string> diagnostics, bool reportMissing = true)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) == 0)
            {
                diagnostics.Add($"Expected a directory but found a file while scanning git admin paths: '{path}'.");
                return false;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                diagnostics.Add($"Skipped reparse directory while scanning git admin paths: '{path}'.");
                return false;
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            if (reportMissing)
            {
                diagnostics.Add($"Directory is missing: '{path}'.");
            }

            return false;
        }
        catch (DirectoryNotFoundException)
        {
            if (reportMissing)
            {
                diagnostics.Add($"Directory is missing: '{path}'.");
            }

            return false;
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Could not inspect directory '{path}': {ex.Message}");
            return false;
        }
    }

    private static bool TryFileExists(string path, List<string> diagnostics, bool reportMissing = true)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                diagnostics.Add($"Expected a file but found a directory while scanning git admin paths: '{path}'.");
                return false;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                diagnostics.Add($"Skipped reparse file while scanning git admin paths: '{path}'.");
                return false;
            }

            return true;
        }
        catch (FileNotFoundException)
        {
            if (reportMissing)
            {
                diagnostics.Add($"File is missing: '{path}'.");
            }

            return false;
        }
        catch (DirectoryNotFoundException)
        {
            if (reportMissing)
            {
                diagnostics.Add($"File is missing: '{path}'.");
            }

            return false;
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Could not inspect file '{path}': {ex.Message}");
            return false;
        }
    }

    private static string? NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return null;
        }
    }

    private static LockFileMetadata? TryReadLockMetadata(string path, out string? error)
    {
        error = null;
        try
        {
            var info = new FileInfo(path);
            info.Refresh();
            if (!info.Exists)
            {
                return null;
            }

            return new LockFileMetadata(info.CreationTimeUtc, info.LastWriteTimeUtc, info.Length);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static void AddNormalized(HashSet<string> paths, string path)
    {
        var normalized = NormalizePath(path);
        if (normalized != null)
        {
            paths.Add(normalized);
        }
    }

    private static string FormatAge(TimeSpan age)
    {
        return age.TotalMinutes < 1
            ? $"{Math.Max(0, age.TotalSeconds):F0} sec"
            : $"{Math.Max(0, age.TotalMinutes):F1} min";
    }

    private static void AddWarning(RepoResult? result, string text)
    {
        result?.Logs.Add(new LogItem { Text = text, IsWarning = true });
    }

    private sealed record LockFileMetadata(DateTime CreationTimeUtc, DateTime LastWriteTimeUtc, long Length);
}

internal sealed record GitLockScanResult(
    IReadOnlyList<string> LockFiles,
    IReadOnlyList<string> Diagnostics,
    TimeSpan Elapsed,
    int GitAdminDirectoriesVisited,
    int NestedDirectoriesVisited);

internal sealed class GitLockScanCounters
{
    public int GitAdminDirectoriesVisited { get; set; }
    public int NestedDirectoriesVisited { get; set; }
}
