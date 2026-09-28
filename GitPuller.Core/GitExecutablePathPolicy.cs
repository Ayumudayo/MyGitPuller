using System.Diagnostics;

namespace GitPuller;

internal static class GitExecutablePathPolicy
{
    private static readonly string[] GitExecutableRelativePaths =
    [
        Path.Combine("cmd", "git.exe"),
        Path.Combine("mingw64", "bin", "git.exe"),
        Path.Combine("usr", "bin", "git.exe")
    ];

    internal static bool IsTrustedImagePath(string imagePath, string? pathEnvironment = null)
    {
        // This identifies the narrow Git for Windows helper allowlist using local
        // version resources and PATH metadata; it is not a cryptographic authenticity check.
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        try
        {
            var normalizedImagePath = Path.GetFullPath(imagePath);
            var imageRoot = GetGitInstallationRoot(normalizedImagePath);
            if (imageRoot == null)
            {
                return false;
            }

            var versionInfo = FileVersionInfo.GetVersionInfo(normalizedImagePath);
            if (!string.Equals(versionInfo.ProductName, "Git", StringComparison.Ordinal)
                || !string.Equals(versionInfo.FileDescription, "Git for Windows", StringComparison.Ordinal)
                || !string.Equals(versionInfo.CompanyName, "The Git Development Community", StringComparison.Ordinal))
            {
                return false;
            }

            return GetGitInstallationRootsOnPath(pathEnvironment)
                .Contains(imageRoot, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlySet<string> GetGitInstallationRootsOnPath(string? pathEnvironment)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var roots = new HashSet<string>(comparer);
        var environmentPath = pathEnvironment ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var pathEntry in environmentPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var directory = pathEntry.Trim('"');
            var executablePath = Path.Combine(directory, "git.exe");
            var root = GetGitInstallationRoot(executablePath);
            if (root != null && File.Exists(executablePath))
            {
                roots.Add(root);
            }
        }

        return roots;
    }

    private static string? GetGitInstallationRoot(string executablePath)
    {
        if (!string.Equals(Path.GetFileName(executablePath), "git.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalizedPath = Path.GetFullPath(executablePath);
        foreach (var relativePath in GitExecutableRelativePaths)
        {
            var suffix = Path.DirectorySeparatorChar + relativePath;
            if (normalizedPath.EndsWith(suffix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return Path.GetFullPath(normalizedPath[..^suffix.Length]);
            }
        }

        return null;
    }
}
