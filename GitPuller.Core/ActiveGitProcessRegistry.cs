using System.Collections.Concurrent;
using System.Diagnostics;

namespace GitPuller;

internal static class ActiveGitProcessRegistry
{
    private static readonly ConcurrentDictionary<Guid, ActiveGitProcess> ActiveProcesses = new();

    public static IDisposable Register(string workingDirectory, int processId)
    {
        var id = Guid.NewGuid();
        ActiveProcesses[id] = new ActiveGitProcess(
            Normalize(workingDirectory),
            processId,
            TryGetProcessCreationTimeUtcFileTime(processId));
        return new Registration(id);
    }

    public static IReadOnlyCollection<ActiveGitProcess> Snapshot() => ActiveProcesses.Values.ToArray();

    public static bool HasProcessForRepository(string repositoryPath)
    {
        var root = Normalize(repositoryPath);
        return ActiveProcesses.Values.Any(process => PathsOverlap(root, process.WorkingDirectory));
    }

    private static string Normalize(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return path;
        }
    }

    private static long? TryGetProcessCreationTimeUtcFileTime(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime.ToUniversalTime().ToFileTimeUtc();
        }
        catch
        {
            // An unknown creation identity must not be used to exclude a process tree.
            return null;
        }
    }

    internal static bool PathsOverlap(string left, string right)
    {
        return IsSameOrChild(left, right) || IsSameOrChild(right, left);
    }

    internal static bool IsRepositoryAncestorOfWorkingDirectory(string repositoryPath, string workingDirectory)
    {
        // The repository can contain the process working directory (for example, a submodule).
        // A process working directory that is merely an ancestor/container of the repository
        // does not identify which sibling checkout the command will access (for example, clone).
        return IsSameOrChild(Normalize(repositoryPath), Normalize(workingDirectory));
    }

    private static bool IsSameOrChild(string root, string candidate)
    {
        return string.Equals(root, candidate, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record ActiveGitProcess(
        string WorkingDirectory,
        int ProcessId,
        long? ProcessCreationTimeUtcFileTime);

    private sealed class Registration(Guid id) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                ActiveProcesses.TryRemove(id, out _);
            }
        }
    }
}
