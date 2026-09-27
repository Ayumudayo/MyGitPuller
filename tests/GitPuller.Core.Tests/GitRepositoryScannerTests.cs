using System.Security;
using GitPuller;

namespace GitPuller.Core.Tests;

public sealed class GitRepositoryScannerTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "MyGitPuller.Scanner.Tests",
        Guid.NewGuid().ToString("N"));

    public GitRepositoryScannerTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    [Fact]
    public void ScanLibraryRoot_WithExplicitExclusion_SkipsOnlyThatPathAndItsDescendants()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library");
        CreateRepository(libraryRoot, "Excluded", "RepoA");
        CreateRepository(libraryRoot, "Excluded", "Nested", "RepoB");
        var sibling = CreateRepository(libraryRoot, "ExcludedSibling", "RepoC");
        var included = CreateRepository(libraryRoot, "Included", "RepoD");
        var policy = GitRepositoryScanPolicy.Create(libraryRoot, ["Excluded"]);
        var scanner = new GitRepositoryScanner();

        var result = scanner.ScanLibraryRoot(libraryRoot, policy, CancellationToken.None);

        Assert.Equal(
            [Normalize(sibling), Normalize(included)],
            result.Inventory.Repositories.Select(repository => Normalize(repository.Path)).ToArray());
        Assert.Equal(["Excluded"], policy.ExcludedRelativePaths);
        Assert.Equal(1, result.Metrics.DirectoriesSkippedByExplicitPolicy);
        Assert.Equal(2, result.Metrics.RepositoriesFound);
        Assert.Equal("strict-full-scan", result.Metrics.InventorySource);
        Assert.Empty(result.Metrics.Warnings);
    }

    [Theory]
    [InlineData("unauthorized")]
    [InlineData("io")]
    [InlineData("security")]
    public void ScanLibraryRoot_WhenOneDirectoryCannotBeEnumerated_ContinuesAndRecordsOneError(string errorKind)
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", errorKind);
        var brokenPath = Path.Combine(libraryRoot, "Broken");
        var repositoryPath = CreateRepository(libraryRoot, "GoodRepo");
        Directory.CreateDirectory(brokenPath);
        var enumerator = new ScriptedDirectoryEnumerator();
        enumerator.AddEntries(
            libraryRoot,
            new RepositoryDirectoryEntry(brokenPath, "Broken", FileAttributes.Directory),
            new RepositoryDirectoryEntry(repositoryPath, "GoodRepo", FileAttributes.Directory));
        enumerator.AddFailure(brokenPath, errorKind switch
        {
            "unauthorized" => new UnauthorizedAccessException("denied"),
            "io" => new IOException("unavailable"),
            "security" => new SecurityException("blocked"),
            _ => throw new ArgumentOutOfRangeException(nameof(errorKind))
        });
        var scanner = new GitRepositoryScanner(enumerator);
        var policy = GitRepositoryScanPolicy.Create(libraryRoot, []);

        var result = scanner.ScanLibraryRoot(libraryRoot, policy, CancellationToken.None);

        var repository = Assert.Single(result.Inventory.Repositories);
        Assert.Equal(Normalize(repositoryPath), Normalize(repository.Path));
        Assert.Equal(1, result.Metrics.DirectoryErrorCount);
        var warning = Assert.Single(result.Metrics.Warnings);
        Assert.Equal(Normalize(brokenPath), Normalize(warning.DirectoryPath));
        Assert.Equal(enumerator.Failures[Normalize(brokenPath)].GetType().Name, warning.ErrorType);
    }

    [Fact]
    public void ScanLibraryRoot_WhenGitMarkerCannotBeRead_RecordsDirectoryErrorInsteadOfSilentlyOmittingRepository()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var libraryRoot = Path.Combine(tempRoot, "Library", "LockedGitMarker");
        var repositoryPath = Path.Combine(libraryRoot, "RepoA");
        Directory.CreateDirectory(repositoryPath);
        var gitMarkerPath = Path.Combine(repositoryPath, ".git");
        File.WriteAllText(gitMarkerPath, "gitdir: ../metadata/RepoA.git");
        using var markerLock = new FileStream(
            gitMarkerPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);
        var scanner = new GitRepositoryScanner();

        var result = scanner.ScanLibraryRoot(
            libraryRoot,
            GitRepositoryScanPolicy.Create(libraryRoot, []),
            CancellationToken.None);

        Assert.Empty(result.Inventory.Repositories);
        Assert.Equal(1, result.Metrics.DirectoryErrorCount);
        var warning = Assert.Single(result.Metrics.Warnings);
        Assert.Equal(Normalize(repositoryPath), Normalize(warning.DirectoryPath));
        Assert.Equal(nameof(IOException), warning.ErrorType);
    }

    [Fact]
    public void ScanLibraryRoot_WhenEnumerationThrowsUnexpectedError_DoesNotSilentlyOmitRepositories()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", "Unexpected");
        Directory.CreateDirectory(libraryRoot);
        var enumerator = new ScriptedDirectoryEnumerator();
        enumerator.AddFailure(libraryRoot, new InvalidOperationException("unexpected"));
        var scanner = new GitRepositoryScanner(enumerator);

        var exception = Assert.Throws<InvalidOperationException>(() => scanner.ScanLibraryRoot(
            libraryRoot,
            GitRepositoryScanPolicy.Create(libraryRoot, []),
            CancellationToken.None));

        Assert.Equal("unexpected", exception.Message);
    }

    [Fact]
    public void ScanLibraryRoot_WhenManyDirectoriesFail_BoundsWarningEvidenceButCountsEveryError()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", "ManyErrors");
        Directory.CreateDirectory(libraryRoot);
        var enumerator = new ScriptedDirectoryEnumerator();
        var brokenEntries = Enumerable.Range(0, 12)
            .Select(index =>
            {
                var path = Path.Combine(libraryRoot, $"Broken{index:D2}");
                Directory.CreateDirectory(path);
                enumerator.AddFailure(path, new IOException($"failure-{index:D2}"));
                return new RepositoryDirectoryEntry(path, Path.GetFileName(path), FileAttributes.Directory);
            })
            .ToArray();
        enumerator.AddEntries(libraryRoot, brokenEntries);
        var scanner = new GitRepositoryScanner(enumerator);

        var result = scanner.ScanLibraryRoot(
            libraryRoot,
            GitRepositoryScanPolicy.Create(libraryRoot, []),
            CancellationToken.None);

        Assert.Empty(result.Inventory.Repositories);
        Assert.Equal(12, result.Metrics.DirectoryErrorCount);
        Assert.Equal(10, result.Metrics.Warnings.Count);
        Assert.Equal(13, result.Metrics.DirectoriesVisited);
        Assert.Equal(12, result.Metrics.EntriesVisited);
    }

    [Fact]
    public void ScanLibraryRoot_SkipsReparsePointEntriesWithoutReadingTheirRepositories()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", "Reparse");
        var linkedRepository = CreateRepository(libraryRoot, "LinkedRepo");
        var normalRepository = CreateRepository(libraryRoot, "NormalRepo");
        var enumerator = new ScriptedDirectoryEnumerator();
        enumerator.AddEntries(
            libraryRoot,
            new RepositoryDirectoryEntry(
                linkedRepository,
                "LinkedRepo",
                FileAttributes.Directory | FileAttributes.ReparsePoint),
            new RepositoryDirectoryEntry(normalRepository, "NormalRepo", FileAttributes.Directory));
        var scanner = new GitRepositoryScanner(enumerator);

        var result = scanner.ScanLibraryRoot(
            libraryRoot,
            GitRepositoryScanPolicy.Create(libraryRoot, []),
            CancellationToken.None);

        var repository = Assert.Single(result.Inventory.Repositories);
        Assert.Equal(Normalize(normalRepository), Normalize(repository.Path));
    }

    [Fact]
    public void ScanLibraryRoot_WhenOriginIsReadableFromConfig_DoesNotRunGitFallback()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", "ConfigFirst");
        var expectedRemote = "https://example.invalid/config-first.git";
        var repositoryPath = CreateRepositoryWithRemote(libraryRoot, "RepoA", expectedRemote);
        var executor = new ScriptedGitCommandExecutor(_ => throw new InvalidOperationException("fallback should not run"));
        var scanner = new GitRepositoryScanner(executor);

        var result = scanner.ScanLibraryRoot(
            libraryRoot,
            GitRepositoryScanPolicy.Create(libraryRoot, []),
            CancellationToken.None);

        var repository = Assert.Single(result.Inventory.Repositories);
        Assert.Equal(Normalize(repositoryPath), Normalize(repository.Path));
        Assert.Equal(expectedRemote, repository.RemoteUrl);
        Assert.Equal(1, result.Metrics.ConfigurationFilesRead);
        Assert.True(result.Metrics.ConfigurationBytesRead > 0);
        Assert.Equal(0, result.Metrics.GitFallbackAttempts);
        Assert.Empty(executor.Requests);
    }

    [Fact]
    public void ScanLibraryRoot_WhenConfigCannotProvideOrigin_UsesOneInventoryExecutorAttempt()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", "Fallback");
        var repositoryPath = CreateRepository(libraryRoot, "RepoA");
        File.WriteAllText(Path.Combine(repositoryPath, ".git", "config"), "[remote \"upstream\"]\n");
        var expectedRemote = "https://example.invalid/from-git.git";
        var executor = new ScriptedGitCommandExecutor(_ => new GitCommandExecutionResult
        {
            ExitCode = 0,
            StandardOutput = expectedRemote + Environment.NewLine,
            Outcome = GitCommandOutcome.Success,
            ProcessStarted = true
        });
        var scanner = new GitRepositoryScanner(executor);

        var result = scanner.ScanLibraryRoot(
            libraryRoot,
            GitRepositoryScanPolicy.Create(libraryRoot, []),
            CancellationToken.None);

        var repository = Assert.Single(result.Inventory.Repositories);
        Assert.Equal(expectedRemote, repository.RemoteUrl);
        Assert.Equal(1, result.Metrics.GitFallbackAttempts);
        var request = Assert.Single(executor.Requests);
        Assert.Equal(Normalize(repositoryPath), Normalize(request.WorkingDirectory));
        Assert.Equal(["remote", "get-url", "origin"], request.Arguments);
        Assert.Null(request.RawArguments);
        Assert.Null(request.StandardInput);
        Assert.Equal(10_000, request.TimeoutMilliseconds);
        Assert.Equal(GitCommandCategory.Inventory, request.Category);
        Assert.Equal(1, request.AttemptNumber);
        Assert.False(string.IsNullOrWhiteSpace(request.LogicalOperationId));
        Assert.False(string.IsNullOrWhiteSpace(request.CommandAttemptId));
    }

    [Fact]
    public void ScanLibraryRoot_WhenGitFallbackTimesOut_ReturnsNullWithoutRetryAndRecordsTimeout()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", "FallbackTimeout");
        var repositoryPath = CreateRepository(libraryRoot, "RepoA");
        File.WriteAllText(Path.Combine(repositoryPath, ".git", "config"), "[remote \"upstream\"]\n");
        var executor = new ScriptedGitCommandExecutor(_ => new GitCommandExecutionResult
        {
            ExitCode = -1,
            TimedOut = true,
            Outcome = GitCommandOutcome.Timeout,
            ProcessStarted = true
        });
        var scanner = new GitRepositoryScanner(executor);

        var result = scanner.ScanLibraryRoot(
            libraryRoot,
            GitRepositoryScanPolicy.Create(libraryRoot, []),
            CancellationToken.None);

        Assert.Null(Assert.Single(result.Inventory.Repositories).RemoteUrl);
        Assert.Single(executor.Requests);
        Assert.Equal(1, result.Metrics.GitFallbackAttempts);
        Assert.Equal(1, result.Metrics.GitFallbackTimeouts);
    }

    [Fact]
    public void ScanLibraryRoot_WhenGitFallbackIsCanceled_PropagatesCancellationWithoutRetry()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", "FallbackCancellation");
        var repositoryPath = CreateRepository(libraryRoot, "RepoA");
        File.WriteAllText(Path.Combine(repositoryPath, ".git", "config"), "[remote \"upstream\"]\n");
        using var cancellationTokenSource = new CancellationTokenSource();
        var executor = new ScriptedGitCommandExecutor(request =>
        {
            cancellationTokenSource.Cancel();
            throw new OperationCanceledException(request.CancellationToken);
        });
        var scanner = new GitRepositoryScanner(executor);

        var exception = Assert.Throws<OperationCanceledException>(() => scanner.ScanLibraryRoot(
            libraryRoot,
            GitRepositoryScanPolicy.Create(libraryRoot, []),
            cancellationTokenSource.Token));

        Assert.Equal(cancellationTokenSource.Token, exception.CancellationToken);
        Assert.Single(executor.Requests);
    }

    [Fact]
    public void ScanLibraryRoot_WithPolicyForAnotherRoot_RejectsTheMismatch()
    {
        var libraryRoot = Path.Combine(tempRoot, "Library", "RootA");
        var anotherRoot = Path.Combine(tempRoot, "Library", "RootB");
        Directory.CreateDirectory(libraryRoot);
        Directory.CreateDirectory(anotherRoot);
        var policy = GitRepositoryScanPolicy.Create(anotherRoot, []);

        Assert.Throws<ArgumentException>(() => new GitRepositoryScanner().ScanLibraryRoot(
            libraryRoot,
            policy,
            CancellationToken.None));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static string CreateRepository(string root, params string[] relativeParts)
    {
        return CreateRepository(root, relativeParts, remoteUrl: "https://example.invalid/repository.git");
    }

    private static string CreateRepositoryWithRemote(string root, string relativePart, string remoteUrl)
    {
        return CreateRepository(root, [relativePart], remoteUrl);
    }

    private static string CreateRepository(string root, string[] relativeParts, string? remoteUrl)
    {
        var repositoryPath = relativeParts.Aggregate(root, Path.Combine);
        var gitDirectory = Path.Combine(repositoryPath, ".git");
        Directory.CreateDirectory(gitDirectory);
        if (remoteUrl is not null)
        {
            File.WriteAllText(
                Path.Combine(gitDirectory, "config"),
                $"[remote \"origin\"]{Environment.NewLine}    url = {remoteUrl}{Environment.NewLine}");
        }

        return repositoryPath;
    }

    private static string Normalize(string path)
    {
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private sealed class ScriptedDirectoryEnumerator : IRepositoryDirectoryEnumerator
    {
        private readonly Dictionary<string, IReadOnlyList<RepositoryDirectoryEntry>> entries =
            new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, Exception> Failures { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AddEntries(string path, params RepositoryDirectoryEntry[] directoryEntries)
        {
            entries[Normalize(path)] = directoryEntries;
        }

        public void AddFailure(string path, Exception exception)
        {
            Failures[Normalize(path)] = exception;
        }

        public IReadOnlyList<RepositoryDirectoryEntry> EnumerateDirectories(string directoryPath)
        {
            var normalizedPath = Normalize(directoryPath);
            if (Failures.TryGetValue(normalizedPath, out var exception))
            {
                throw exception;
            }

            return entries.TryGetValue(normalizedPath, out var result)
                ? result
                : [];
        }
    }

    private sealed class ScriptedGitCommandExecutor : IGitCommandExecutor
    {
        private readonly Func<GitCommandRequest, GitCommandExecutionResult> execute;

        public ScriptedGitCommandExecutor(Func<GitCommandRequest, GitCommandExecutionResult> execute)
        {
            this.execute = execute;
        }

        public List<GitCommandRequest> Requests { get; } = [];

        public GitCommandExecutionResult Execute(GitCommandRequest request)
        {
            Requests.Add(request);
            return execute(request);
        }
    }
}
