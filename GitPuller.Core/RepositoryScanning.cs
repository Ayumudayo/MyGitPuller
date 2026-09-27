namespace GitPuller;

public sealed class GitRepositoryScanPolicy
{
    private static readonly char[] WindowsInvalidFileNameCharacters = ['<', '>', ':', '"', '|', '?', '*'];
    private static readonly char[] PlatformInvalidFileNameCharacters = Path.GetInvalidFileNameChars();

    private readonly string[] excludedFullPaths;

    private GitRepositoryScanPolicy(
        string libraryRoot,
        IReadOnlyList<string> excludedRelativePaths)
    {
        LibraryRoot = NormalizeFullPath(libraryRoot);
        var exclusions = excludedRelativePaths.ToArray();
        ExcludedRelativePaths = Array.AsReadOnly(exclusions);
        excludedFullPaths = exclusions
            .Select(path => NormalizeFullPath(Path.Combine(
                LibraryRoot,
                path.Replace('/', Path.DirectorySeparatorChar))))
            .ToArray();
    }

    public string LibraryRoot { get; }

    public IReadOnlyList<string> ExcludedRelativePaths { get; }

    public static GitRepositoryScanPolicy Create(
        string libraryRoot,
        IEnumerable<string>? excludedRelativePaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        var normalizedRoot = NormalizeFullPath(libraryRoot);
        var normalizedExclusions = NormalizeExcludedRelativePaths(
            normalizedRoot,
            excludedRelativePaths);
        return new GitRepositoryScanPolicy(normalizedRoot, normalizedExclusions);
    }

    public static GitRepositoryScanPolicy FromConfig(LibraryConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Create(config.LibraryRoot, config.ExcludedPaths);
    }

    internal static IReadOnlyList<string> NormalizeExcludedRelativePaths(
        string libraryRoot,
        IEnumerable<string>? excludedRelativePaths)
    {
        var normalizedRoot = NormalizeFullPath(libraryRoot);
        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in excludedRelativePaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            ValidateExcludedRelativePathSyntax(candidate, nameof(excludedRelativePaths));
            if (Path.IsPathRooted(candidate) || LooksLikeWindowsRootedPath(candidate))
            {
                throw new ArgumentException(
                    $"Excluded path must be relative to the library root: {candidate}",
                    nameof(excludedRelativePaths));
            }

            string fullPath;
            try
            {
                fullPath = NormalizeFullPath(Path.Combine(
                    normalizedRoot,
                    NormalizeDirectorySeparators(candidate)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException(
                    $"Excluded path is invalid: {candidate}",
                    nameof(excludedRelativePaths),
                    ex);
            }

            var relativePath = Path.GetRelativePath(normalizedRoot, fullPath);
            if (relativePath.Equals(".", StringComparison.Ordinal)
                || Path.IsPathRooted(relativePath)
                || IsParentRelativePath(relativePath))
            {
                throw new ArgumentException(
                    $"Excluded path must identify a directory below the library root: {candidate}",
                    nameof(excludedRelativePaths));
            }

            normalized.Add(relativePath
                .Replace(Path.DirectorySeparatorChar, '/')
                .Replace(Path.AltDirectorySeparatorChar, '/')
                .TrimEnd('/'));
        }

        return normalized
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal void EnsureMatchesRoot(string libraryRoot)
    {
        var normalizedRoot = NormalizeFullPath(libraryRoot);
        if (!string.Equals(LibraryRoot, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Scan policy root '{LibraryRoot}' does not match scan root '{normalizedRoot}'.",
                nameof(libraryRoot));
        }
    }

    internal bool IsExcluded(string path)
    {
        var normalizedPath = NormalizeFullPath(path);
        foreach (var excludedPath in excludedFullPaths)
        {
            if (string.Equals(normalizedPath, excludedPath, StringComparison.OrdinalIgnoreCase)
                || normalizedPath.StartsWith(
                    excludedPath + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)
                || (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar
                    && normalizedPath.StartsWith(
                        excludedPath + Path.AltDirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsParentRelativePath(string path)
    {
        return path.Equals("..", StringComparison.Ordinal)
            || path.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || path.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static void ValidateExcludedRelativePathSyntax(string path, string parameterName)
    {
        var normalizedSeparators = path.Replace('\\', '/');
        foreach (var segment in normalizedSeparators.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                continue;
            }

            if (segment.EndsWith(' ') || segment.EndsWith('.'))
            {
                throw InvalidExcludedPath(path, parameterName);
            }

            if (segment.Any(character =>
                    character < ' '
                    || Array.IndexOf(WindowsInvalidFileNameCharacters, character) >= 0)
                || segment.IndexOfAny(PlatformInvalidFileNameCharacters) >= 0
                || IsWindowsReservedFileName(segment))
            {
                throw InvalidExcludedPath(path, parameterName);
            }
        }
    }

    private static bool IsWindowsReservedFileName(string segment)
    {
        var name = segment.Split('.', 2)[0];
        if (name.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || name.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase)
            || name.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (name.Length != 4
            || (!name.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return name[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3';
    }

    private static bool LooksLikeWindowsRootedPath(string path)
    {
        return (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            || path.StartsWith("\\\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal);
    }

    private static string NormalizeDirectorySeparators(string path)
    {
        return path
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
    }

    private static ArgumentException InvalidExcludedPath(string path, string parameterName)
    {
        return new ArgumentException($"Excluded path is invalid: {path}", parameterName);
    }

    private static string NormalizeFullPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var pathRoot = Path.GetPathRoot(fullPath);
        return string.Equals(fullPath, pathRoot, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

public sealed record RepositoryScanWarning(
    string DirectoryPath,
    string ErrorType,
    string Message);

public sealed record RepositoryScanMetrics
{
    public TimeSpan DirectoryDiscoveryElapsed { get; init; }
    public TimeSpan MetadataReadElapsed { get; init; }
    public TimeSpan TotalElapsed { get; init; }
    public int DirectoriesVisited { get; init; }
    public int EntriesVisited { get; init; }
    public int DirectoriesSkippedByBuiltInPolicy { get; init; }
    public int DirectoriesSkippedByExplicitPolicy { get; init; }
    public int DirectoryErrorCount { get; init; }
    public int RepositoriesFound { get; init; }
    public int ConfigurationFilesRead { get; init; }
    public long ConfigurationBytesRead { get; init; }
    public int GitFallbackAttempts { get; init; }
    public int GitFallbackTimeouts { get; init; }
    public string InventorySource { get; init; } = "strict-full-scan";
    public IReadOnlyList<RepositoryScanWarning> Warnings { get; init; } = [];
}

public sealed record RepositoryScanResult(
    RepositoryInventory Inventory,
    RepositoryScanMetrics Metrics);

internal sealed class RepositoryScanMetricsBuilder
{
    private const int WarningLimit = 10;
    private readonly List<RepositoryScanWarning> warnings = [];

    public TimeSpan DirectoryDiscoveryElapsed { get; set; }
    public TimeSpan MetadataReadElapsed { get; set; }
    public TimeSpan TotalElapsed { get; set; }
    public int DirectoriesVisited { get; set; }
    public int EntriesVisited { get; set; }
    public int DirectoriesSkippedByBuiltInPolicy { get; set; }
    public int DirectoriesSkippedByExplicitPolicy { get; set; }
    public int DirectoryErrorCount { get; private set; }
    public int RepositoriesFound { get; set; }
    public int ConfigurationFilesRead { get; set; }
    public long ConfigurationBytesRead { get; set; }
    public int GitFallbackAttempts { get; set; }
    public int GitFallbackTimeouts { get; set; }

    public void RecordDirectoryError(string directoryPath, Exception exception)
    {
        DirectoryErrorCount++;
        if (warnings.Count >= WarningLimit)
        {
            return;
        }

        warnings.Add(new RepositoryScanWarning(
            directoryPath,
            exception.GetType().Name,
            exception.Message));
    }

    public RepositoryScanMetrics Build()
    {
        return new RepositoryScanMetrics
        {
            DirectoryDiscoveryElapsed = DirectoryDiscoveryElapsed,
            MetadataReadElapsed = MetadataReadElapsed,
            TotalElapsed = TotalElapsed,
            DirectoriesVisited = DirectoriesVisited,
            EntriesVisited = EntriesVisited,
            DirectoriesSkippedByBuiltInPolicy = DirectoriesSkippedByBuiltInPolicy,
            DirectoriesSkippedByExplicitPolicy = DirectoriesSkippedByExplicitPolicy,
            DirectoryErrorCount = DirectoryErrorCount,
            RepositoriesFound = RepositoriesFound,
            ConfigurationFilesRead = ConfigurationFilesRead,
            ConfigurationBytesRead = ConfigurationBytesRead,
            GitFallbackAttempts = GitFallbackAttempts,
            GitFallbackTimeouts = GitFallbackTimeouts,
            Warnings = warnings.ToArray()
        };
    }
}

internal sealed record RepositoryDirectoryEntry(
    string FullPath,
    string Name,
    FileAttributes Attributes);

internal interface IRepositoryDirectoryEnumerator
{
    IReadOnlyList<RepositoryDirectoryEntry> EnumerateDirectories(string directoryPath);
}

internal sealed class PhysicalRepositoryDirectoryEnumerator : IRepositoryDirectoryEnumerator
{
    private static readonly EnumerationOptions EnumerationOptions = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false
    };

    public static PhysicalRepositoryDirectoryEnumerator Instance { get; } = new();

    private PhysicalRepositoryDirectoryEnumerator()
    {
    }

    public IReadOnlyList<RepositoryDirectoryEntry> EnumerateDirectories(string directoryPath)
    {
        return new DirectoryInfo(directoryPath)
            .EnumerateDirectories("*", EnumerationOptions)
            .Select(directory => new RepositoryDirectoryEntry(
                directory.FullName,
                directory.Name,
                FileAttributes.Directory))
            .ToArray();
    }
}
