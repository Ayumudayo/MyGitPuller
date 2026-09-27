using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GitPuller;

public sealed class RollbackExclusionManifestStore
{
    public const string FileName = "rollback-exclusions-v1.json";
    public const string LockFileName = FileName + ".lock";

    private const int SchemaVersion = 1;
    private const int FileLockRetryDelayMilliseconds = 25;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int LinuxTryAgain = 11;
    private const int MacOsWouldBlock = 35;
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static string GetManifestPath(string libraryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        return Path.Combine(Path.GetFullPath(libraryRoot), ".mygitpuller", FileName);
    }

    internal static string GetLockPath(string libraryRoot)
    {
        var manifestPath = GetManifestPath(libraryRoot);
        return Path.Combine(Path.GetDirectoryName(manifestPath)!, LockFileName);
    }

    public Task PreserveCurrentExclusionsAsync(
        string libraryRoot,
        IEnumerable<string>? currentExcludedRelativePaths,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        var exclusions = currentExcludedRelativePaths?.ToArray();
        return Task.Run(
            () => PreserveCurrentExclusionsCore(libraryRoot, exclusions, cancellationToken),
            cancellationToken);
    }

    public void PreserveCurrentExclusions(
        string libraryRoot,
        IEnumerable<string>? currentExcludedRelativePaths)
    {
        PreserveCurrentExclusionsCore(
            libraryRoot,
            currentExcludedRelativePaths,
            CancellationToken.None);
    }

    internal static string GetCoordinationMutexName(string libraryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        var normalizedRoot = Path.GetFullPath(libraryRoot)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var rootLength = Path.GetPathRoot(normalizedRoot)?.Length ?? 0;
        while (normalizedRoot.Length > rootLength
               && Path.EndsInDirectorySeparator(normalizedRoot))
        {
            normalizedRoot = normalizedRoot[..^1];
        }

        if (OperatingSystem.IsWindows())
        {
            normalizedRoot = normalizedRoot.ToUpperInvariant();
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRoot)));
        var namespacePrefix = OperatingSystem.IsWindows() ? @"Local\" : string.Empty;
        return $"{namespacePrefix}MyGitPuller_RollbackExclusions_v1_{hash}";
    }

    private static void PreserveCurrentExclusionsCore(
        string libraryRoot,
        IEnumerable<string>? currentExcludedRelativePaths,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedRoot = Path.GetFullPath(libraryRoot);
        var currentExclusions = GitRepositoryScanPolicy.NormalizeExcludedRelativePaths(
            normalizedRoot,
            currentExcludedRelativePaths);
        if (currentExclusions.Count == 0)
        {
            return;
        }

        var manifestPath = GetManifestPath(normalizedRoot);
        using var coordinationLease = AcquireCoordinationMutex(
            normalizedRoot,
            manifestPath,
            cancellationToken);
        using var fileLock = AcquireManifestFileLock(manifestPath, cancellationToken);
        var existingExclusions = ReadExistingManifest(
            normalizedRoot,
            manifestPath,
            out var manifestExists);
        var union = GitRepositoryScanPolicy.NormalizeExcludedRelativePaths(
            normalizedRoot,
            existingExclusions.Concat(currentExclusions));
        var manifest = new RollbackExclusionManifest
        {
            SchemaVersion = SchemaVersion,
            ExcludedPaths = union.ToList()
        };
        var json = JsonSerializer.Serialize(manifest, SerializerOptions);

        WriteManifestAtomically(manifestPath, json, manifestExists);
    }

    private static FileStream AcquireManifestFileLock(
        string manifestPath,
        CancellationToken cancellationToken)
    {
        var manifestDirectory = Path.GetDirectoryName(manifestPath)!;
        var lockPath = Path.Combine(manifestDirectory, LockFileName);
        try
        {
            Directory.CreateDirectory(manifestDirectory);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            throw ManifestFailure(lockPath, "lock directory could not be created", ex);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException ex) when (IsFileLockContention(ex))
            {
                if (cancellationToken.WaitHandle.WaitOne(FileLockRetryDelayMilliseconds))
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
            {
                throw ManifestFailure(lockPath, "could not be acquired", ex);
            }
        }
    }

    private static bool IsFileLockContention(IOException exception)
    {
        var nativeErrorCode = exception.HResult & 0xFFFF;
        if (OperatingSystem.IsWindows())
        {
            return nativeErrorCode is ErrorSharingViolation or ErrorLockViolation;
        }

        return (OperatingSystem.IsLinux() && nativeErrorCode == LinuxTryAgain)
               || (OperatingSystem.IsMacOS() && nativeErrorCode == MacOsWouldBlock);
    }

    private static CoordinationMutexLease AcquireCoordinationMutex(
        string libraryRoot,
        string manifestPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Mutex mutex;
        try
        {
            mutex = new Mutex(
                initiallyOwned: false,
                GetCoordinationMutexName(libraryRoot));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
                                   or IOException
                                   or SecurityException
                                   or WaitHandleCannotBeOpenedException)
        {
            throw ManifestFailure(manifestPath, "could not establish cross-process coordination", ex);
        }

        var acquired = false;
        try
        {
            try
            {
                if (cancellationToken.CanBeCanceled)
                {
                    var signaledHandle = WaitHandle.WaitAny(
                        [cancellationToken.WaitHandle, mutex]);
                    if (signaledHandle == 0)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                }
                else
                {
                    mutex.WaitOne();
                }

                acquired = true;
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException
                                       or IOException
                                       or SecurityException
                                       or WaitHandleCannotBeOpenedException)
            {
                throw ManifestFailure(manifestPath, "could not acquire cross-process coordination", ex);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new CoordinationMutexLease(mutex);
        }
        catch
        {
            try
            {
                if (acquired)
                {
                    mutex.ReleaseMutex();
                }
            }
            finally
            {
                mutex.Dispose();
            }

            throw;
        }
    }

    private static IReadOnlyList<string> ReadExistingManifest(
        string libraryRoot,
        string manifestPath,
        out bool manifestExists)
    {
        string json;
        try
        {
            json = File.ReadAllText(manifestPath, Encoding.UTF8);
            manifestExists = true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            manifestExists = false;
            return [];
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            throw ManifestFailure(manifestPath, "could not be read", ex);
        }

        RollbackExclusionManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<RollbackExclusionManifest>(json, SerializerOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw ManifestFailure(manifestPath, "is malformed", ex);
        }

        if (manifest is null
            || manifest.SchemaVersion != SchemaVersion
            || manifest.ExcludedPaths is null
            || manifest.ExcludedPaths.Count == 0
            || manifest.ExcludedPaths.Any(string.IsNullOrWhiteSpace))
        {
            throw ManifestFailure(manifestPath, "does not match schema version 1");
        }

        IReadOnlyList<string> normalized;
        try
        {
            normalized = GitRepositoryScanPolicy.NormalizeExcludedRelativePaths(
                libraryRoot,
                manifest.ExcludedPaths);
        }
        catch (ArgumentException ex)
        {
            throw ManifestFailure(manifestPath, "contains an invalid relative path", ex);
        }

        if (normalized.Count != manifest.ExcludedPaths.Count
            || !normalized.SequenceEqual(manifest.ExcludedPaths, StringComparer.Ordinal))
        {
            throw ManifestFailure(manifestPath, "contains paths that are not normalized and deterministic");
        }

        return normalized;
    }

    private static void WriteManifestAtomically(
        string manifestPath,
        string json,
        bool replaceExisting)
    {
        var manifestDirectory = Path.GetDirectoryName(manifestPath)!;
        var tempPath = Path.Combine(
            manifestDirectory,
            $".{FileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            Directory.CreateDirectory(manifestDirectory);
            using (var stream = new FileStream(
                       tempPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                using (var writer = new StreamWriter(
                           stream,
                           new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                           bufferSize: 1024,
                           leaveOpen: true))
                {
                    writer.Write(json);
                    writer.Flush();
                }

                stream.Flush(flushToDisk: true);
            }

            if (replaceExisting)
            {
                File.Replace(
                    tempPath,
                    manifestPath,
                    destinationBackupFileName: null,
                    ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tempPath, manifestPath);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            throw ManifestFailure(manifestPath, "could not be preserved atomically", ex);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    private static InvalidOperationException ManifestFailure(
        string manifestPath,
        string reason,
        Exception? innerException = null)
    {
        return new InvalidOperationException(
            $"Rollback exclusion manifest {reason}: {manifestPath}",
            innerException);
    }

    private sealed class RollbackExclusionManifest
    {
        public int SchemaVersion { get; set; }

        public List<string>? ExcludedPaths { get; set; }
    }

    private sealed class CoordinationMutexLease : IDisposable
    {
        private readonly Mutex mutex;
        private bool disposed;

        public CoordinationMutexLease(Mutex mutex)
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
