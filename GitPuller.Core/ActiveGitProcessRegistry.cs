using System.Collections.Concurrent;

namespace GitPuller;

internal static class ActiveGitProcessRegistry
{
    private static readonly ConcurrentDictionary<Guid, ActiveGitProcess> ActiveProcesses = new();

    public static IDisposable Register(string workingDirectory, int processId)
    {
        var id = Guid.NewGuid();
        ActiveProcesses[id] = new ActiveGitProcess(Normalize(workingDirectory), processId);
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

    private static bool PathsOverlap(string left, string right)
    {
        return IsSameOrChild(left, right) || IsSameOrChild(right, left);
    }

    private static bool IsSameOrChild(string root, string candidate)
    {
        return string.Equals(root, candidate, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record ActiveGitProcess(string WorkingDirectory, int ProcessId);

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
