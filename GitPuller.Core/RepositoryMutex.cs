using System.Security.Cryptography;
using System.Text;

namespace GitPuller;

/// <summary>
/// Coordinates repository operations across GitPuller processes.
/// This process-level mutex is separate from the in-run repository scheduling gate.
/// </summary>
internal sealed class RepositoryMutex
{
    private const string AbandonedMutexWarning =
        "Recovered an abandoned GitPuller repository mutex; continuing after previous process exit.";

    public IDisposable? TryAcquire(string repoPath, GitPullerOptions options, RepoResult result)
    {
        var mutex = new Mutex(false, GetMutexName(repoPath));

        try
        {
            if (!mutex.WaitOne(options.GitTimeoutMilliseconds))
            {
                mutex.Dispose();
                result.Failed = true;
                result.Logs.Add(new LogItem
                {
                    Text = $"Timed out waiting for another GitPuller worker using this repository: {repoPath}",
                    IsError = true
                });
                return null;
            }
        }
        catch (AbandonedMutexException)
        {
            result.Logs.Add(new LogItem
            {
                Text = AbandonedMutexWarning,
                IsWarning = true
            });
        }
        catch (Exception ex)
        {
            mutex.Dispose();
            result.Failed = true;
            result.Logs.Add(new LogItem
            {
                Text = $"Could not acquire repository mutex: {ex.Message}",
                IsError = true
            });
            return null;
        }

        // Mutex ownership belongs to the acquiring thread. Callers must keep this
        // synchronous lease on that same thread until it is disposed.
        return new Lease(mutex);
    }

    internal static string GetMutexName(string repoPath)
    {
        string normalized;
        try
        {
            normalized = GitRepositorySupport.GetRepoMutexIdentityPath(repoPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }
        catch
        {
            normalized = repoPath.ToUpperInvariant();
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return $"MyGitPuller_{hash}";
    }

    private sealed class Lease : IDisposable
    {
        private readonly Mutex mutex;
        private bool disposed;

        public Lease(Mutex mutex)
        {
            this.mutex = mutex;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            try
            {
                mutex.ReleaseMutex();
            }
            finally
            {
                mutex.Dispose();
            }
        }
    }
}
