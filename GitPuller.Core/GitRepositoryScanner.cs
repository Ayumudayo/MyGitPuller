using System.Diagnostics;
using System.Security;
using System.Text;

namespace GitPuller;

public sealed class GitRepositoryScanner
{
    private const int GitFallbackTimeoutMilliseconds = 10_000;

    private readonly IRepositoryDirectoryEnumerator directoryEnumerator;
    private readonly IGitCommandExecutor commandExecutor;

    public GitRepositoryScanner()
        : this(PhysicalRepositoryDirectoryEnumerator.Instance, new GitCommandExecutor())
    {
    }

    internal GitRepositoryScanner(IRepositoryDirectoryEnumerator directoryEnumerator)
        : this(directoryEnumerator, new GitCommandExecutor())
    {
    }

    internal GitRepositoryScanner(IGitCommandExecutor commandExecutor)
        : this(PhysicalRepositoryDirectoryEnumerator.Instance, commandExecutor)
    {
    }

    internal GitRepositoryScanner(
        IRepositoryDirectoryEnumerator directoryEnumerator,
        IGitCommandExecutor commandExecutor)
    {
        this.directoryEnumerator = directoryEnumerator ?? throw new ArgumentNullException(nameof(directoryEnumerator));
        this.commandExecutor = commandExecutor ?? throw new ArgumentNullException(nameof(commandExecutor));
    }

    public RepositoryInventory ScanLibraryRoot(string libraryRoot)
    {
        return ScanLibraryRoot(libraryRoot, CancellationToken.None);
    }

    public RepositoryInventory ScanLibraryRoot(string libraryRoot, CancellationToken cancellationToken)
    {
        var policy = GitRepositoryScanPolicy.Create(libraryRoot, excludedRelativePaths: []);
        return ScanLibraryRoot(libraryRoot, policy, cancellationToken).Inventory;
    }

    public RepositoryScanResult ScanLibraryRoot(
        string libraryRoot,
        GitRepositoryScanPolicy policy,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(libraryRoot))
        {
            throw new ArgumentException("Library root is required.", nameof(libraryRoot));
        }

        ArgumentNullException.ThrowIfNull(policy);
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedRoot = Path.GetFullPath(libraryRoot);
        policy.EnsureMatchesRoot(normalizedRoot);

        var totalStopwatch = Stopwatch.StartNew();
        var metrics = new RepositoryScanMetricsBuilder();
        var discoveryStopwatch = Stopwatch.StartNew();
        var repoPaths = GitRepositorySupport.FindGitRepos(
            normalizedRoot,
            policy,
            directoryEnumerator,
            metrics,
            cancellationToken);
        discoveryStopwatch.Stop();
        metrics.DirectoryDiscoveryElapsed = discoveryStopwatch.Elapsed;

        var metadataStopwatch = Stopwatch.StartNew();
        var repositories = new List<RepositoryDescriptor>(repoPaths.Count);
        foreach (var repoPath in repoPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            repositories.Add(GitRepositorySupport.CreateRepositoryDescriptor(
                normalizedRoot,
                repoPath,
                TryGetOriginRemoteUrl(repoPath, metrics, cancellationToken)));
        }

        metadataStopwatch.Stop();
        totalStopwatch.Stop();
        metrics.MetadataReadElapsed = metadataStopwatch.Elapsed;
        metrics.TotalElapsed = totalStopwatch.Elapsed;
        metrics.RepositoriesFound = repositories.Count;

        return new RepositoryScanResult(
            new RepositoryInventory(normalizedRoot, repositories),
            metrics.Build());
    }

    private string? TryGetOriginRemoteUrl(
        string repoPath,
        RepositoryScanMetricsBuilder metrics,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configRemoteUrl = TryReadOriginRemoteUrlFromGitConfig(repoPath, metrics);
        if (!string.IsNullOrWhiteSpace(configRemoteUrl))
        {
            return configRemoteUrl;
        }

        metrics.GitFallbackAttempts++;
        var gitRemoteUrl = TryGetOriginRemoteUrlFromGit(
            repoPath,
            cancellationToken,
            out var timedOut);
        if (timedOut)
        {
            metrics.GitFallbackTimeouts++;
        }

        return gitRemoteUrl;
    }

    internal static string? TryReadOriginRemoteUrlFromGitConfig(string repoPath)
    {
        return TryReadOriginRemoteUrlFromGitConfig(repoPath, metrics: null);
    }

    private static string? TryReadOriginRemoteUrlFromGitConfig(
        string repoPath,
        RepositoryScanMetricsBuilder? metrics)
    {
        foreach (var configPath in GetCandidateGitConfigPaths(repoPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(configPath))
                {
                    continue;
                }

                var configText = File.ReadAllText(configPath, Encoding.UTF8);
                if (metrics is not null)
                {
                    metrics.ConfigurationFilesRead++;
                    metrics.ConfigurationBytesRead += Encoding.UTF8.GetByteCount(configText);
                }

                var remoteUrl = TryParseOriginRemoteUrl(configText);
                if (!string.IsNullOrWhiteSpace(remoteUrl))
                {
                    return remoteUrl;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    internal static string? TryParseOriginRemoteUrl(string gitConfigText)
    {
        if (string.IsNullOrWhiteSpace(gitConfigText))
        {
            return null;
        }

        var inOriginRemoteSection = false;
        string? originRemoteUrl = null;
        foreach (var line in EnumerateLogicalLines(gitConfigText))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
            {
                continue;
            }

            var sectionLine = StripInlineComment(trimmed).Trim();
            if (sectionLine.StartsWith('['))
            {
                if (!sectionLine.EndsWith(']'))
                {
                    return null;
                }

                inOriginRemoteSection = IsOriginRemoteSection(sectionLine[1..^1]);
                continue;
            }

            var separatorIndex = trimmed.IndexOf('=');
            if (separatorIndex < 0)
            {
                continue;
            }

            if (HasMalformedQuotedValue(trimmed[(separatorIndex + 1)..]))
            {
                return null;
            }

            if (!inOriginRemoteSection)
            {
                continue;
            }

            var key = trimmed[..separatorIndex].Trim();
            if (!key.Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = NormalizeConfigValue(trimmed[(separatorIndex + 1)..]);
            if (originRemoteUrl is null)
            {
                originRemoteUrl = value;
            }
        }

        return originRemoteUrl;
    }

    private static IEnumerable<string> EnumerateLogicalLines(string gitConfigText)
    {
        using var reader = new StringReader(gitConfigText);
        var builder = new StringBuilder();
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.EndsWith('\\'))
            {
                builder.Append(line[..^1]);
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(line);
                yield return builder.ToString();
                builder.Clear();
                continue;
            }

            yield return line;
        }

        if (builder.Length > 0)
        {
            yield return builder.ToString();
        }
    }

    private static bool HasMalformedQuotedValue(string value)
    {
        var uncommented = StripInlineComment(value).Trim();
        return uncommented.StartsWith('"') && NormalizeConfigValue(value) is null;
    }

    private static string? NormalizeConfigValue(string value)
    {
        var uncommented = StripInlineComment(value).Trim();
        if (uncommented.Length == 0)
        {
            return null;
        }

        if (uncommented.StartsWith('"'))
        {
            if (uncommented.Length < 2 || !uncommented.EndsWith('"'))
            {
                return null;
            }

            uncommented = UnescapeQuotedConfigValue(uncommented[1..^1]);
        }

        return string.IsNullOrWhiteSpace(uncommented) ? null : uncommented;
    }

    private static string StripInlineComment(string value)
    {
        var inQuotes = false;
        var escaped = false;
        for (var i = 0; i < value.Length; i++)
        {
            var current = value[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (inQuotes && current == '\\')
            {
                escaped = true;
                continue;
            }

            if (current == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes
                && (current == '#' || current == ';'))
            {
                return value[..i];
            }
        }

        return value;
    }

    private static string? UnescapeQuotedConfigValue(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var current = value[i];
            if (current != '\\' || i == value.Length - 1)
            {
                builder.Append(current);
                continue;
            }

            var next = value[++i];
            var unescaped = next switch
            {
                'n' => '\n',
                't' => '\t',
                'b' => '\b',
                '"' => '"',
                '\\' => '\\',
                _ => (char?)null
            };
            if (unescaped is null)
            {
                return null;
            }

            builder.Append(unescaped.Value);
        }

        return builder.ToString();
    }

    private static IEnumerable<string> GetCandidateGitConfigPaths(string repoPath)
    {
        string resolvedGitDir;
        try
        {
            resolvedGitDir = GitRepositorySupport.ResolveGitDirPath(repoPath);
        }
        catch
        {
            yield break;
        }

        yield return Path.Combine(resolvedGitDir, "config");

        string identityGitDir;
        try
        {
            identityGitDir = GitRepositorySupport.GetRepoMutexIdentityPath(repoPath);
        }
        catch
        {
            yield break;
        }

        yield return Path.Combine(identityGitDir, "config");
    }

    private static bool IsOriginRemoteSection(string section)
    {
        var trimmed = section.Trim();
        const string remotePrefix = "remote";
        if (!trimmed.StartsWith(remotePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.StartsWith("remote.", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["remote.".Length..].Equals("origin", StringComparison.OrdinalIgnoreCase);
        }

        var remainder = trimmed[remotePrefix.Length..].Trim();
        return remainder.Equals("\"origin\"", StringComparison.Ordinal);
    }

    private string? TryGetOriginRemoteUrlFromGit(
        string repoPath,
        CancellationToken cancellationToken,
        out bool timedOut)
    {
        timedOut = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var executionResult = commandExecutor.Execute(GitCommandRequest.Structured(
                repoPath,
                ["remote", "get-url", "origin"],
                standardInput: null,
                GitFallbackTimeoutMilliseconds,
                GitCommandCategory.Inventory,
                GitCommandIds.CreateLogicalOperationId(),
                GitCommandIds.CreateCommandAttemptId(),
                attemptNumber: 1,
                cancellationToken));
            timedOut = executionResult.TimedOut;
            if (executionResult.ExitCode != 0
                || executionResult.TimedOut
                || executionResult.Canceled)
            {
                return null;
            }

            var remoteUrl = executionResult.StandardOutput.Trim();
            return string.IsNullOrWhiteSpace(remoteUrl) ? null : remoteUrl;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

}

internal static class GitRepositorySupport
{
    public static List<string> FindGitRepos(string root)
    {
        return FindGitRepos(root, CancellationToken.None);
    }

    public static List<string> FindGitRepos(string root, CancellationToken cancellationToken)
    {
        var policy = GitRepositoryScanPolicy.Create(root, excludedRelativePaths: []);
        return FindGitRepos(
            root,
            policy,
            PhysicalRepositoryDirectoryEnumerator.Instance,
            new RepositoryScanMetricsBuilder(),
            cancellationToken);
    }

    internal static List<string> FindGitRepos(
        string root,
        GitRepositoryScanPolicy policy,
        IRepositoryDirectoryEnumerator directoryEnumerator,
        RepositoryScanMetricsBuilder metrics,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        policy.EnsureMatchesRoot(root);
        var normalizedRoot = policy.LibraryRoot;
        var repositories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(normalizedRoot);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            var name = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            if (IsIgnoredDirName(name))
            {
                metrics.DirectoriesSkippedByBuiltInPolicy++;
                continue;
            }

            if (policy.IsExcluded(directory))
            {
                metrics.DirectoriesSkippedByExplicitPolicy++;
                continue;
            }

            metrics.DirectoriesVisited++;
            if (!TryInspectGitRepoRoot(
                    directory,
                    out var isRepository,
                    out var isSubmoduleRepo,
                    out var inspectionError))
            {
                metrics.RecordDirectoryError(directory, inspectionError!);
                continue;
            }

            if (isRepository && !isSubmoduleRepo)
            {
                if (!string.Equals(directory, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    repositories.Add(directory);
                    continue;
                }
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var childDirectories = directoryEnumerator.EnumerateDirectories(directory);
                metrics.EntriesVisited += childDirectories.Count;
                foreach (var child in childDirectories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var childName = child.Name;
                    if (childName.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        metrics.DirectoriesSkippedByBuiltInPolicy++;
                        continue;
                    }

                    if (IsIgnoredDirName(childName))
                    {
                        metrics.DirectoriesSkippedByBuiltInPolicy++;
                        continue;
                    }

                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (policy.IsExcluded(child.FullPath))
                    {
                        metrics.DirectoriesSkippedByExplicitPolicy++;
                        continue;
                    }

                    pending.Push(child.FullPath);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
            {
                metrics.RecordDirectoryError(directory, ex);
            }
        }

        repositories.Sort(StringComparer.OrdinalIgnoreCase);
        return repositories;
    }

    public static List<string> NormalizeRepoList(IEnumerable<string> repoPaths)
    {
        var repositories = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var repoPath in repoPaths)
        {
            if (string.IsNullOrWhiteSpace(repoPath))
            {
                continue;
            }

            var normalized = NormalizeRepoPath(repoPath);
            if (seen.Add(normalized))
            {
                repositories.Add(normalized);
            }
        }

        repositories.Sort(StringComparer.OrdinalIgnoreCase);
        return repositories;
    }

    public static RepositoryDescriptor CreateRepositoryDescriptor(string libraryRoot, string repoPath, string? remoteUrl)
    {
        var normalizedRoot = Path.GetFullPath(libraryRoot);
        var normalizedRepoPath = NormalizeRepoPath(repoPath);
        var relativePath = Path.GetRelativePath(normalizedRoot, normalizedRepoPath);
        var category = Path.GetDirectoryName(relativePath) ?? string.Empty;
        if (string.Equals(category, ".", StringComparison.Ordinal))
        {
            category = string.Empty;
        }

        category = category.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
        return new RepositoryDescriptor(
            normalizedRepoPath,
            Path.GetFileName(normalizedRepoPath),
            category,
            remoteUrl);
    }

    public static string NormalizeRepoPath(string repoPath)
    {
        try
        {
            return Path.GetFullPath(repoPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return repoPath.Trim()
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public static bool IsGitRepoRoot(string path, out bool isSubmoduleWorkingTree)
    {
        return TryInspectGitRepoRoot(
                path,
                out var isRepository,
                out isSubmoduleWorkingTree,
                out _)
            && isRepository;
    }

    internal static bool TryInspectGitRepoRoot(
        string path,
        out bool isRepository,
        out bool isSubmoduleWorkingTree,
        out Exception? error)
    {
        isRepository = false;
        isSubmoduleWorkingTree = false;
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        var gitPath = Path.Combine(path, ".git");
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(gitPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            error = ex;
            return false;
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            isRepository = true;
            return true;
        }

        try
        {
            var text = File.ReadAllText(gitPath, Encoding.UTF8);
            var firstLine = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (firstLine == null)
            {
                return true;
            }

            const string prefix = "gitdir:";
            if (!firstLine.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var gitdir = firstLine[(firstLine.IndexOf(':') + 1)..].Trim();
            var normalized = gitdir
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            var marker = string.Join(Path.DirectorySeparatorChar.ToString(), new[] { ".git", "modules" });
            isSubmoduleWorkingTree = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0;
            isRepository = true;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            error = ex;
            return false;
        }
    }

    public static string ResolveGitDirPath(string repoPath)
    {
        var gitPath = Path.Combine(repoPath, ".git");
        if (Directory.Exists(gitPath))
        {
            return Path.GetFullPath(gitPath);
        }

        if (!File.Exists(gitPath))
        {
            return Path.GetFullPath(repoPath);
        }

        var text = File.ReadAllText(gitPath, Encoding.UTF8);
        var firstLine = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        const string prefix = "gitdir:";
        if (firstLine == null || !firstLine.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(repoPath);
        }

        var gitdir = firstLine[(firstLine.IndexOf(':') + 1)..].Trim();
        return Path.IsPathRooted(gitdir)
            ? Path.GetFullPath(gitdir)
            : Path.GetFullPath(Path.Combine(repoPath, gitdir));
    }

    public static string GetRepoMutexIdentityPath(string repoPath)
    {
        var resolvedGitDir = ResolveGitDirPath(repoPath);
        var normalized = resolvedGitDir.Replace('/', Path.DirectorySeparatorChar);
        var worktreesMarker = string.Join(Path.DirectorySeparatorChar.ToString(), new[] { ".git", "worktrees" });
        var worktreesIndex = normalized.IndexOf(worktreesMarker, StringComparison.OrdinalIgnoreCase);
        if (worktreesIndex >= 0)
        {
            return normalized[..(worktreesIndex + ".git".Length)];
        }

        return normalized;
    }

    private static bool IsIgnoredDirName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return name.Equals(".git", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".mygitpuller", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".vs", StringComparison.OrdinalIgnoreCase)
            || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase);
    }
}
