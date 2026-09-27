using System.Security.Cryptography;
using System.Text;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class RepositoryMutexTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "MyGitPuller.RepositoryMutex.Tests",
        Guid.NewGuid().ToString("N"));

    public RepositoryMutexTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public void GetMutexName_PreservesSharedGitDirectoryHashForLinkedWorktrees()
    {
        var mainRepository = Path.Combine(tempRoot, "main");
        var commonGitDirectory = Path.Combine(mainRepository, ".git");
        var linkedWorktree = Path.Combine(tempRoot, "linked");
        var linkedGitDirectory = Path.Combine(commonGitDirectory, "worktrees", "linked");
        Directory.CreateDirectory(commonGitDirectory);
        Directory.CreateDirectory(linkedWorktree);
        File.WriteAllText(
            Path.Combine(linkedWorktree, ".git"),
            $"gitdir: {Path.GetRelativePath(linkedWorktree, linkedGitDirectory)}{Environment.NewLine}");

        var normalizedIdentity = Path.GetFullPath(commonGitDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        var expectedName = "MyGitPuller_" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(normalizedIdentity)));

        Assert.Equal(expectedName, RepositoryMutex.GetMutexName(mainRepository));
        Assert.Equal(expectedName, RepositoryMutex.GetMutexName(linkedWorktree));
    }

    [Fact]
    public void TryAcquire_TimeoutForLinkedWorktreeReportsFailureAndLeaseReleasesMutex()
    {
        var mainRepository = CreateRepository("main");
        var linkedWorktree = Path.Combine(tempRoot, "linked");
        Directory.CreateDirectory(linkedWorktree);
        var linkedGitDirectory = Path.Combine(mainRepository, ".git", "worktrees", "linked");
        File.WriteAllText(
            Path.Combine(linkedWorktree, ".git"),
            $"gitdir: {Path.GetRelativePath(linkedWorktree, linkedGitDirectory)}{Environment.NewLine}");
        var repositoryMutex = new RepositoryMutex();
        var firstResult = new RepoResult();
        var firstLease = repositoryMutex.TryAcquire(mainRepository, CreateOptions(timeoutMilliseconds: 1_000), firstResult);
        Assert.NotNull(firstLease);

        try
        {
            var competingResult = new RepoResult();
            var acquiredOnOtherThread = false;
            Exception? competingException = null;
            using var competingAttemptCompleted = new ManualResetEventSlim();
            var competingThread = new Thread(() =>
            {
                try
                {
                    using var competingLease = repositoryMutex.TryAcquire(
                        linkedWorktree,
                        CreateOptions(timeoutMilliseconds: 0),
                        competingResult);
                    acquiredOnOtherThread = competingLease != null;
                }
                catch (Exception ex)
                {
                    competingException = ex;
                }
                finally
                {
                    competingAttemptCompleted.Set();
                }
            });
            competingThread.Start();

            Assert.True(
                competingAttemptCompleted.Wait(TimeSpan.FromSeconds(5)),
                "The competing repository mutex attempt did not complete.");
            Assert.True(competingThread.Join(TimeSpan.FromSeconds(5)), "The competing mutex thread did not terminate.");
            Assert.Null(competingException);
            Assert.False(acquiredOnOtherThread);
            Assert.True(competingResult.Failed);
            var timeoutLog = Assert.Single(competingResult.Logs);
            Assert.True(timeoutLog.IsError);
            Assert.Equal(
                $"Timed out waiting for another GitPuller worker using this repository: {linkedWorktree}",
                timeoutLog.Text);
        }
        finally
        {
            firstLease.Dispose();
        }

        var resultAfterRelease = new RepoResult();
        using var reacquiredLease = repositoryMutex.TryAcquire(
            linkedWorktree,
            CreateOptions(timeoutMilliseconds: 1_000),
            resultAfterRelease);
        Assert.NotNull(reacquiredLease);
        Assert.False(resultAfterRelease.Failed);
        Assert.Empty(resultAfterRelease.Logs);
    }

    [Fact]
    public void TryAcquire_AbandonedMutexAddsExistingRecoveryWarningAndContinues()
    {
        var repositoryPath = CreateRepository("abandoned");
        var mutexName = RepositoryMutex.GetMutexName(repositoryPath);
        Mutex? abandonedMutex = null;
        Exception? ownerException = null;
        using var acquired = new ManualResetEventSlim();
        var ownerThread = new Thread(() =>
        {
            try
            {
                abandonedMutex = new Mutex(false, mutexName);
                abandonedMutex.WaitOne();
            }
            catch (Exception ex)
            {
                ownerException = ex;
            }
            finally
            {
                acquired.Set();
            }
        });

        ownerThread.Start();
        Assert.True(acquired.Wait(TimeSpan.FromSeconds(5)), "The mutex owner thread did not acquire the test mutex.");
        Assert.True(ownerThread.Join(TimeSpan.FromSeconds(5)), "The mutex owner thread did not terminate.");
        Assert.Null(ownerException);

        try
        {
            var result = new RepoResult();
            using var lease = new RepositoryMutex().TryAcquire(
                repositoryPath,
                CreateOptions(timeoutMilliseconds: 1_000),
                result);

            Assert.NotNull(lease);
            Assert.False(result.Failed);
            var warning = Assert.Single(result.Logs);
            Assert.True(warning.IsWarning);
            Assert.False(warning.IsError);
            Assert.Equal(
                "Recovered an abandoned GitPuller repository mutex; continuing after previous process exit.",
                warning.Text);
        }
        finally
        {
            abandonedMutex?.Dispose();
        }
    }

    [Fact]
    public void TryAcquire_InvalidTimeoutPreservesFailureResultAndErrorLog()
    {
        var repositoryPath = CreateRepository("invalid-timeout");
        var result = new RepoResult();

        var lease = new RepositoryMutex().TryAcquire(
            repositoryPath,
            CreateOptions(timeoutMilliseconds: -2),
            result);

        Assert.Null(lease);
        Assert.True(result.Failed);
        var error = Assert.Single(result.Logs);
        Assert.True(error.IsError);
        Assert.StartsWith("Could not acquire repository mutex: ", error.Text);
    }

    public void Dispose()
    {
        if (Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private string CreateRepository(string name)
    {
        var repositoryPath = Path.Combine(tempRoot, name);
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        return repositoryPath;
    }

    private static GitPullerOptions CreateOptions(int timeoutMilliseconds) => new()
    {
        GitTimeoutMilliseconds = timeoutMilliseconds
    };
}
