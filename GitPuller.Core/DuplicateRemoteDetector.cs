using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GitPuller;

internal sealed class RepositoryRemoteObservation
{
    public RepositoryRemoteObservation(string repositoryPath, string? remoteUrl, TimeSpan elapsed)
    {
        RepositoryPath = repositoryPath;
        RemoteUrl = remoteUrl;
        Elapsed = elapsed;
    }

    public string RepositoryPath { get; }
    public string? RemoteUrl { get; }
    public TimeSpan Elapsed { get; }

    public override string ToString()
    {
        var remoteState = string.IsNullOrWhiteSpace(RemoteUrl) ? "none" : "configured";
        return $"RepositoryPath = {RepositoryPath}, Remote = {remoteState}, Elapsed = {Elapsed}";
    }
}

internal sealed record DuplicateRemoteRepository(string RepositoryPath, TimeSpan Elapsed);

internal sealed class DuplicateRemoteGroup
{
    public DuplicateRemoteGroup(
        string remoteFingerprint,
        IReadOnlyList<DuplicateRemoteRepository> repositories,
        TimeSpan aggregateElapsed)
    {
        RemoteFingerprint = remoteFingerprint;
        Repositories = repositories;
        AggregateElapsed = aggregateElapsed;
    }

    public string RemoteFingerprint { get; }
    public IReadOnlyList<DuplicateRemoteRepository> Repositories { get; }
    public TimeSpan AggregateElapsed { get; }
    public int RepositoryCount => Repositories.Count;

    public override string ToString()
    {
        return $"RemoteFingerprint = {RemoteFingerprint}, Repositories = {RepositoryCount}, AggregateElapsed = {AggregateElapsed}";
    }
}

internal static class DuplicateRemoteDetector
{
    private static readonly StringComparer RepositoryPathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static IReadOnlyList<DuplicateRemoteGroup> FindDuplicateGroups(
        IEnumerable<RepositoryRemoteObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);

        var seenRepositoryPaths = new HashSet<string>(RepositoryPathComparer);
        var repositoriesByRemote = new Dictionary<string, List<DuplicateRemoteRepository>>(StringComparer.Ordinal);

        foreach (var observation in observations)
        {
            if (observation == null)
            {
                throw new ArgumentException("Repository observations cannot contain null entries.", nameof(observations));
            }

            var repositoryPath = NormalizeRepositoryPath(observation.RepositoryPath);
            if (!seenRepositoryPaths.Add(repositoryPath))
            {
                throw new ArgumentException("Repository observations must have unique paths.", nameof(observations));
            }

            if (observation.Elapsed < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(observations), "Repository elapsed time cannot be negative.");
            }

            if (!TryCreateCanonicalRemote(observation.RemoteUrl, out var canonicalRemote))
            {
                continue;
            }

            if (!repositoriesByRemote.TryGetValue(canonicalRemote, out var repositories))
            {
                repositories = new List<DuplicateRemoteRepository>();
                repositoriesByRemote.Add(canonicalRemote, repositories);
            }

            repositories.Add(new DuplicateRemoteRepository(observation.RepositoryPath, observation.Elapsed));
        }

        var groups = new List<DuplicateRemoteGroup>();
        foreach (var (canonicalRemote, repositories) in repositoriesByRemote)
        {
            if (repositories.Count < 2)
            {
                continue;
            }

            repositories.Sort((left, right) =>
            {
                var caseInsensitive = StringComparer.OrdinalIgnoreCase.Compare(left.RepositoryPath, right.RepositoryPath);
                return caseInsensitive != 0
                    ? caseInsensitive
                    : StringComparer.Ordinal.Compare(left.RepositoryPath, right.RepositoryPath);
            });

            long aggregateTicks = 0;
            foreach (var repository in repositories)
            {
                aggregateTicks = checked(aggregateTicks + repository.Elapsed.Ticks);
            }

            groups.Add(new DuplicateRemoteGroup(
                CreateFingerprint(canonicalRemote),
                new ReadOnlyCollection<DuplicateRemoteRepository>(repositories),
                TimeSpan.FromTicks(aggregateTicks)));
        }

        groups.Sort((left, right) =>
        {
            var aggregateElapsed = right.AggregateElapsed.CompareTo(left.AggregateElapsed);
            return aggregateElapsed != 0
                ? aggregateElapsed
                : StringComparer.Ordinal.Compare(left.RemoteFingerprint, right.RemoteFingerprint);
        });

        return new ReadOnlyCollection<DuplicateRemoteGroup>(groups);
    }

    private static string NormalizeRepositoryPath(string repositoryPath)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath))
        {
            throw new ArgumentException("A repository observation must have a path.", nameof(repositoryPath));
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("A repository observation contains an invalid path.", nameof(repositoryPath), exception);
        }
    }

    private static bool TryCreateCanonicalRemote(string? remoteUrl, out string canonicalRemote)
    {
        canonicalRemote = string.Empty;
        var remote = remoteUrl?.Trim();
        if (string.IsNullOrWhiteSpace(remote) || remote.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            return false;
        }

        if (Path.IsPathFullyQualified(remote))
        {
            return TryCreateCanonicalLocalPath(remote, out canonicalRemote);
        }

        if (remote.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || remote.Contains("://", StringComparison.Ordinal))
        {
            return TryCreateCanonicalUri(remote, out canonicalRemote);
        }

        return TryCreateCanonicalScpRemote(remote, out canonicalRemote);
    }

    private static bool TryCreateCanonicalUri(string remote, out string canonicalRemote)
    {
        canonicalRemote = string.Empty;
        if (!Uri.TryCreate(remote, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.IsFile)
        {
            return TryCreateCanonicalLocalPath(uri.LocalPath, out canonicalRemote);
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "ssh" or "git"))
        {
            return false;
        }

        var host = NormalizeHost(uri.IdnHost);
        var path = NormalizeNetworkPath(uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped));
        if (host == null || path == null)
        {
            return false;
        }

        var port = NormalizePort(scheme, uri.Port, uri.IsDefaultPort);
        canonicalRemote = SerializeCanonical("network", host, port, path);
        return true;
    }

    private static bool TryCreateCanonicalScpRemote(string remote, out string canonicalRemote)
    {
        canonicalRemote = string.Empty;
        var colonIndex = FindScpSeparator(remote);
        if (colonIndex <= 0 || colonIndex >= remote.Length - 1)
        {
            return false;
        }

        var authority = remote[..colonIndex];
        var pathText = remote[(colonIndex + 1)..];
        if (pathText.Contains('@', StringComparison.Ordinal) || pathText.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        var userSeparator = authority.LastIndexOf('@');
        var hostText = userSeparator >= 0 ? authority[(userSeparator + 1)..] : authority;
        if (hostText.Length >= 2 && hostText[0] == '[' && hostText[^1] == ']')
        {
            hostText = hostText[1..^1];
        }

        var host = NormalizeHost(hostText);
        var path = NormalizeNetworkPath(pathText);
        if (host == null || path == null)
        {
            return false;
        }

        canonicalRemote = SerializeCanonical("network", host, string.Empty, path);
        return true;
    }

    private static int FindScpSeparator(string remote)
    {
        if (remote.StartsWith("[", StringComparison.Ordinal))
        {
            var closingBracket = remote.IndexOf(']');
            return closingBracket >= 0 && closingBracket + 1 < remote.Length && remote[closingBracket + 1] == ':'
                ? closingBracket + 1
                : -1;
        }

        return remote.IndexOf(':');
    }

    private static bool TryCreateCanonicalLocalPath(string localPath, out string canonicalRemote)
    {
        canonicalRemote = string.Empty;
        try
        {
            var normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath));
            if (normalizedPath.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = normalizedPath[..^4];
            }

            if (normalizedPath.Length == 0)
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                normalizedPath = normalizedPath.ToUpperInvariant();
            }

            canonicalRemote = SerializeCanonical("local", normalizedPath);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string? NormalizeHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.');
        if (normalized.Length == 0
            || normalized.Any(character => char.IsControl(character)
                || char.IsWhiteSpace(character)
                || character is '/' or '\\' or '@'))
        {
            return null;
        }

        try
        {
            return new IdnMapping().GetAscii(normalized).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? NormalizeNetworkPath(string path)
    {
        var normalized = path.Trim('/');
        if (normalized.Length == 0)
        {
            return null;
        }

        if (normalized.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized[..^4];
        }

        return normalized.Length == 0 ? null : normalized;
    }

    private static string NormalizePort(string scheme, int port, bool isDefaultPort)
    {
        if (port < 0 || isDefaultPort || IsKnownDefaultPort(scheme, port))
        {
            return string.Empty;
        }

        return port.ToString(CultureInfo.InvariantCulture);
    }

    private static bool IsKnownDefaultPort(string scheme, int port)
    {
        return (scheme == "http" && port == 80)
            || (scheme == "https" && port == 443)
            || (scheme == "ssh" && port == 22)
            || (scheme == "git" && port == 9418);
    }

    private static string SerializeCanonical(params string[] fields)
    {
        var builder = new StringBuilder();
        foreach (var field in fields)
        {
            builder.Append(field.Length.ToString(CultureInfo.InvariantCulture));
            builder.Append(':');
            builder.Append(field);
        }

        return builder.ToString();
    }

    private static string CreateFingerprint(string canonicalRemote)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRemote));
        return $"sha256:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }
}
