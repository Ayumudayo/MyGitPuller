using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GitPuller;

/// <summary>
/// Obtains a deletion lease only after checking app-managed Git processes for this repository
/// and enumerating external Git process trees. Descendants are excluded only when their tracked
/// root is registered for this same repository; an external Git tree remains a conservative
/// blocker because Windows does not expose a supported current-working-directory query for arbitrary processes.
/// </summary>
internal sealed class WindowsGitLockOwnerProbe : IGitLockOwnerProbe
{
    private const uint SnapshotProcess = 0x00000002;
    private const int ErrorNoMoreFiles = 18;
    private const uint FileReadAttributes = 0x00000080;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const int FileDispositionInfo = 4;

    private readonly Func<string, GitProcessScan> processSnapshot;

    public WindowsGitLockOwnerProbe()
        : this(EnumerateUntrackedGitProcesses)
    {
    }

    internal WindowsGitLockOwnerProbe(Func<string, GitProcessScan> processSnapshot)
    {
        this.processSnapshot = processSnapshot ?? throw new ArgumentNullException(nameof(processSnapshot));
    }

    public GitLockOwnerAssessment AcquireDeletionLease(string repoPath, string lockPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Unknown("Safe Git lock ownership inspection is implemented only on Windows.");
        }

        var cleanupSnapshot = CaptureCleanupSnapshot(repoPath, [lockPath]);
        try
        {
            var assessment = AcquireDeletionLease(repoPath, lockPath, cleanupSnapshot);
            if (assessment.State != GitLockOwnerState.ExclusiveDeletionLeaseAcquired
                || assessment.DeletionLease == null)
            {
                return assessment;
            }

            var processIdentityLeases = cleanupSnapshot.ProcessScan.DetachProcessIdentityLeases();
            if (processIdentityLeases.Count == 0)
            {
                return assessment;
            }

            return assessment with
            {
                DeletionLease = new RetainedProcessGitLockDeletionLease(
                    assessment.DeletionLease,
                    processIdentityLeases)
            };
        }
        finally
        {
            cleanupSnapshot.Dispose();
        }
    }

    internal GitLockCleanupSnapshot CaptureCleanupSnapshot(string repoPath, IReadOnlyCollection<string> lockPaths)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new GitLockCleanupSnapshot(
                new GitProcessScan(false, [], "Safe Git lock ownership inspection is implemented only on Windows."),
                new Dictionary<string, GitLockCandidateSnapshot>(StringComparer.OrdinalIgnoreCase));
        }

        var candidateSnapshots = new Dictionary<string, GitLockCandidateSnapshot>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var lockPath in lockPaths)
            {
                candidateSnapshots[lockPath] = CapturePathSnapshot(lockPath);
            }

            // Keep each candidate handle open until its deletion lease is acquired or the pass
            // ends. This prevents file-ID reuse if a candidate is unlinked and replaced while
            // the process snapshot is being collected.
            return new GitLockCleanupSnapshot(FindUntrackedGitProcesses(repoPath), candidateSnapshots);
        }
        catch
        {
            foreach (var candidate in candidateSnapshots.Values)
            {
                candidate.Dispose();
            }

            throw;
        }
    }

    internal GitLockOwnerAssessment AcquireDeletionLease(string repoPath, string lockPath, GitLockCleanupSnapshot cleanupSnapshot)
    {
        var processScan = cleanupSnapshot.ProcessScan;
        if (!OperatingSystem.IsWindows())
        {
            return Unknown("Safe Git lock ownership inspection is implemented only on Windows.");
        }

        if (ActiveGitProcessRegistry.HasProcessForRepository(repoPath))
        {
            return Active("This process still has an app-managed Git command in the repository.");
        }

        if (!processScan.Succeeded)
        {
            return Unknown(processScan.FailureReason ?? "Could not inspect active Git processes.");
        }

        if (processScan.Processes.Count > 0)
        {
            return Active("An active Git process outside this app's tracked process trees may own the lock; its repository could not be confirmed: "
                + string.Join(", ", processScan.Processes.Select(process => $"{process.Name} (PID {process.ProcessId})")));
        }

        if (!cleanupSnapshot.CandidateFiles.TryGetValue(lockPath, out var candidateSnapshot)
            || candidateSnapshot.FileSnapshot == null)
        {
            return Unknown($"Could not capture lock-file identity before the process snapshot: {candidateSnapshot?.FailureReason ?? "The lock path was not included in the snapshot."}");
        }

        if (!TryReadPathSnapshot(lockPath, out var pathSnapshot, out var pathSnapshotError)
            || pathSnapshot == null)
        {
            return Unknown($"Could not capture lock-file identity before acquiring the deletion lease: {pathSnapshotError}");
        }

        if (candidateSnapshot.FileSnapshot != pathSnapshot)
        {
            return Unknown("The lock path was replaced after its identity was captured and before the process snapshot completed.");
        }

        if (!TryAcquireExclusiveFileLease(lockPath, out var deletionLease, out var leaseFailureReason))
        {
            return Unknown($"Could not prove the lock file is safe to delete because an exclusive delete handle was unavailable: {leaseFailureReason}");
        }

        if (!deletionLease!.TryGetSnapshot(out var heldSnapshot, out var heldSnapshotError)
            || heldSnapshot == null)
        {
            deletionLease.Dispose();
            return Unknown($"Could not read lock-file identity through the exclusive handle: {heldSnapshotError}");
        }

        if (pathSnapshot != heldSnapshot || candidateSnapshot.FileSnapshot != heldSnapshot)
        {
            deletionLease.Dispose();
            return Unknown("The lock path was replaced while its deletion lease was being acquired.");
        }

        if (ActiveGitProcessRegistry.HasProcessForRepository(repoPath))
        {
            deletionLease!.Dispose();
            return Active("An app-managed Git command became active during the ownership check.");
        }

        return new GitLockOwnerAssessment(
            GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
            deletionLease,
            "No app-managed Git command overlaps this repository, no external Git process tree was active in the cleanup snapshot, and an exclusive handle pins this lock file until deletion completes.");
    }

    internal static bool TryAcquireExclusiveFileLease(string lockPath, out IGitLockDeletionLease? lease, out string? failureReason)
    {
        lease = null;
        var handle = CreateFileW(
            lockPath,
            DeleteAccess | FileReadAttributes,
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            handle.Dispose();
            return false;
        }

        if (!GetFileInformationByHandle(handle, out var fileInformation))
        {
            failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            handle.Dispose();
            return false;
        }

        if ((fileInformation.FileAttributes & FileAttributeReparsePoint) != 0)
        {
            failureReason = "The lock path is a reparse point and will not be followed or deleted.";
            handle.Dispose();
            return false;
        }

        lease = new WindowsDeletionLease(handle);
        failureReason = null;
        return true;
    }

    private static bool TryReadPathSnapshot(string lockPath, out GitLockFileSnapshot? snapshot, out string? failureReason)
    {
        using var candidate = CapturePathSnapshot(lockPath);
        snapshot = candidate.FileSnapshot;
        failureReason = candidate.FailureReason;
        return snapshot != null;
    }

    private static GitLockCandidateSnapshot CapturePathSnapshot(string lockPath)
    {
        var handle = CreateFileW(
            lockPath,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            handle.Dispose();
            return new GitLockCandidateSnapshot(null, failureReason);
        }

        if (!GetFileInformationByHandle(handle, out var information))
        {
            var failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            handle.Dispose();
            return new GitLockCandidateSnapshot(null, failureReason);
        }

        if ((information.FileAttributes & FileAttributeReparsePoint) != 0)
        {
            handle.Dispose();
            return new GitLockCandidateSnapshot(null, "The lock path is a reparse point and will not be followed or deleted.");
        }

        return new GitLockCandidateSnapshot(CreateSnapshot(information), handle);
    }

    private static GitLockFileSnapshot CreateSnapshot(ByHandleFileInformation information)
    {
        return new GitLockFileSnapshot(
            FromFileTime(information.CreationTime),
            FromFileTime(information.LastWriteTime),
            ((long)information.FileSizeHigh << 32) | information.FileSizeLow,
            information.VolumeSerialNumber,
            ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow);
    }

    private GitProcessScan FindUntrackedGitProcesses(string repoPath)
    {
        try
        {
            return processSnapshot(repoPath);
        }
        catch (Exception ex)
        {
            return new GitProcessScan(false, [], $"Could not inspect active Git processes: {ex.Message}");
        }
    }

    // Concurrent workers may run Git in unrelated checkouts while this repository's locks are
    // being inspected. Their registered trees should not globally block lock recovery. Keep a
    // tracked root whose working directory is a parent/container of the target (for example,
    // a clone started from the target's parent) conservative, because that command may still
    // be operating on this repository. Same-repository activity is checked separately, and the
    // deletion lease pins the candidate file identity through removal; it does not replace the
    // process-owner check for an already open Git lock.
    internal static GitProcessScan EnumerateUntrackedGitProcesses(string repoPath)
    {
        SafeFileHandle snapshot;
        try
        {
            snapshot = CreateToolhelp32Snapshot(SnapshotProcess, 0);
        }
        catch (Exception ex)
        {
            return new GitProcessScan(false, [], $"Could not create a process snapshot: {ex.Message}");
        }

        using (snapshot)
        {
            if (snapshot.IsInvalid)
            {
                return new GitProcessScan(false, [], new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            var trackedRootProcesses = ActiveGitProcessRegistry.Snapshot();
            var processEntries = new List<GitProcessIdentity>();
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };

            if (!Process32FirstW(snapshot, ref entry))
            {
                return new GitProcessScan(false, [], new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            do
            {
                processEntries.Add(new GitProcessIdentity(
                    entry.ProcessId,
                    entry.ParentProcessId,
                    entry.ExecutableFile,
                    CreationTimeUtcFileTime: null));
                entry.Size = (uint)Marshal.SizeOf<ProcessEntry32>();
            }
            while (Process32NextW(snapshot, ref entry));

            var finalError = Marshal.GetLastWin32Error();
            if (finalError != ErrorNoMoreFiles)
            {
                return new GitProcessScan(false, [], new Win32Exception(finalError).Message);
            }

            var relevantProcessIds = CollectGitProcessAndAncestorIds(processEntries);
            IReadOnlyList<GitProcessIdentity> relevantProcesses = processEntries
                .Where(process => relevantProcessIds.Contains(process.ProcessId))
                .Select(process => process with
                {
                    CreationTimeUtcFileTime = TryGetProcessCreationTimeUtcFileTime(process.ProcessId)
                })
                .ToArray();

            var gitProcessIds = relevantProcesses
                .Where(process => IsGitExecutable(process.Name))
                .Select(process => process.ProcessId)
                .ToArray();
            var commandLineSnapshot = WindowsGitProcessCommandLineReader.Read(gitProcessIds);
            var retainedProcessLeases = new List<IDisposable>();
            try
            {
                relevantProcesses = AttachVerifiedCommandLines(
                    relevantProcesses,
                    commandLineSnapshot,
                    WindowsGitProcessIdentityLease.TryOpen,
                    imagePath => GitExecutablePathPolicy.IsTrustedImagePath(imagePath),
                    retainedProcessLeases);
                return new GitProcessScan(
                    true,
                    FindUntrackedGitProcesses(relevantProcesses, trackedRootProcesses, repoPath),
                    null,
                    retainedProcessLeases);
            }
            catch
            {
                DisposeProcessLeases(retainedProcessLeases);
                throw;
            }
        }
    }

    internal static IReadOnlyList<GitProcessIdentity> AttachVerifiedCommandLines(
        IReadOnlyCollection<GitProcessIdentity> processes,
        GitProcessCommandLineSnapshot commandLineSnapshot,
        Func<uint, IGitProcessIdentityLease?> acquireProcessIdentityLease,
        Func<string, bool> isTrustedImagePath,
        List<IDisposable> retainedProcessLeases)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(commandLineSnapshot);
        ArgumentNullException.ThrowIfNull(acquireProcessIdentityLease);
        ArgumentNullException.ThrowIfNull(isTrustedImagePath);
        ArgumentNullException.ThrowIfNull(retainedProcessLeases);

        if (!commandLineSnapshot.Succeeded)
        {
            return processes.ToArray();
        }

        var attachedProcesses = new List<GitProcessIdentity>(processes.Count);
        foreach (var process in processes)
        {
            if (!IsGitExecutable(process.Name)
                || process.CreationTimeUtcFileTime is not { } capturedCreationTime
                || !commandLineSnapshot.CommandLines.TryGetValue(process.ProcessId, out var commandLine))
            {
                attachedProcesses.Add(process);
                continue;
            }

            IGitProcessIdentityLease? processLease = null;
            try
            {
                processLease = acquireProcessIdentityLease(process.ProcessId);
                if (processLease == null
                    || processLease.CreationTimeUtcFileTime != capturedCreationTime
                    || !PathsEqual(processLease.ImagePath, commandLine.ExecutablePath)
                    || !isTrustedImagePath(processLease.ImagePath)
                    || !ReadOnlyGitDiffProcessPolicy.IsKnownReadOnlyNoIndexDiff(process.Name, commandLine.CommandLine))
                {
                    processLease?.Dispose();
                    attachedProcesses.Add(process);
                    continue;
                }

                retainedProcessLeases.Add(processLease);
                processLease = null;
                attachedProcesses.Add(process with { IsKnownReadOnlyNoIndexDiff = true });
            }
            catch
            {
                processLease?.Dispose();
                attachedProcesses.Add(process);
            }
        }

        return attachedProcesses;
    }

    private static bool PathsEqual(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(first),
                Path.GetFullPath(second),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void DisposeProcessLeases(IEnumerable<IDisposable> leases)
    {
        foreach (var lease in leases)
        {
            try
            {
                lease.Dispose();
            }
            catch
            {
            }
        }
    }

    internal static IReadOnlyList<GitProcessIdentity> FindUntrackedGitProcesses(
        IReadOnlyCollection<GitProcessIdentity> processes,
        IReadOnlyCollection<ActiveGitProcessRegistry.ActiveGitProcess> trackedRootProcesses,
        string repoPath)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(trackedRootProcesses);

        var byProcessId = processes
            .GroupBy(process => process.ProcessId)
            .ToDictionary(group => group.Key, group => group.First());
        var trackedRoots = trackedRootProcesses
            .Where(root =>
                ActiveGitProcessRegistry.IsRepositoryAncestorOfWorkingDirectory(repoPath, root.WorkingDirectory)
                || !ActiveGitProcessRegistry.PathsOverlap(repoPath, root.WorkingDirectory))
            .GroupBy(process => unchecked((uint)process.ProcessId))
            .ToDictionary(group => group.Key, group => group.First());
        var untracked = new List<GitProcessIdentity>();

        foreach (var process in processes)
        {
            if (!IsGitExecutable(process.Name)
                || HasTrackedAncestor(process, byProcessId, trackedRoots)
                || process.IsKnownReadOnlyNoIndexDiff)
            {
                continue;
            }

            untracked.Add(process);
        }

        return untracked;
    }

    private static HashSet<uint> CollectGitProcessAndAncestorIds(IReadOnlyCollection<GitProcessIdentity> processes)
    {
        var byProcessId = processes
            .GroupBy(process => process.ProcessId)
            .ToDictionary(group => group.Key, group => group.First());
        var relevant = new HashSet<uint>();

        foreach (var gitProcess in processes.Where(process => IsGitExecutable(process.Name)))
        {
            var current = gitProcess;
            while (relevant.Add(current.ProcessId)
                && current.ParentProcessId != 0
                && byProcessId.TryGetValue(current.ParentProcessId, out var parent))
            {
                current = parent;
            }
        }

        return relevant;
    }

    private static bool HasTrackedAncestor(
        GitProcessIdentity process,
        IReadOnlyDictionary<uint, GitProcessIdentity> byProcessId,
        IReadOnlyDictionary<uint, ActiveGitProcessRegistry.ActiveGitProcess> trackedRoots)
    {
        if (trackedRoots.TryGetValue(process.ProcessId, out var trackedProcess))
        {
            return HasMatchingCreationTime(process, trackedProcess.ProcessCreationTimeUtcFileTime);
        }

        var visited = new HashSet<uint>();
        var child = process;
        var parentProcessId = process.ParentProcessId;
        while (parentProcessId != 0 && visited.Add(parentProcessId))
        {
            if (!byProcessId.TryGetValue(parentProcessId, out var parent))
            {
                return false;
            }

            if (!IsProvenParent(child, parent))
            {
                return false;
            }

            if (trackedRoots.TryGetValue(parentProcessId, out trackedProcess))
            {
                return HasMatchingCreationTime(parent, trackedProcess.ProcessCreationTimeUtcFileTime);
            }

            child = parent;
            parentProcessId = parent.ParentProcessId;
        }

        return false;
    }

    private static bool IsProvenParent(GitProcessIdentity child, GitProcessIdentity parent) =>
        child.CreationTimeUtcFileTime is { } childCreationTime
        && parent.CreationTimeUtcFileTime is { } parentCreationTime
        && childCreationTime > parentCreationTime;

    private static bool HasMatchingCreationTime(
        GitProcessIdentity process,
        long? trackedCreationTimeUtcFileTime) =>
        process.CreationTimeUtcFileTime is { } processCreationTime
        && trackedCreationTimeUtcFileTime is { } trackedCreationTime
        && processCreationTime == trackedCreationTime;

    private static long? TryGetProcessCreationTimeUtcFileTime(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById(checked((int)processId));
            return process.StartTime.ToUniversalTime().ToFileTimeUtc();
        }
        catch
        {
            // Unknown process identity is kept as an untracked owner for fail-closed behavior.
            return null;
        }
    }

    private static bool IsGitExecutable(string name)
    {
        var executableName = Path.GetFileName(name);
        return string.Equals(executableName, "git.exe", StringComparison.OrdinalIgnoreCase)
            || executableName.StartsWith("git-", StringComparison.OrdinalIgnoreCase)
            || string.Equals(executableName, "git", StringComparison.OrdinalIgnoreCase);
    }

    private static DateTime FromFileTime(FileTime fileTime)
    {
        var value = ((long)fileTime.HighDateTime << 32) | fileTime.LowDateTime;
        return DateTime.FromFileTimeUtc(value);
    }

    private static GitLockOwnerAssessment Active(string reason) =>
        new(GitLockOwnerState.Active, DeletionLease: null, reason);

    private static GitLockOwnerAssessment Unknown(string reason) =>
        new(GitLockOwnerState.Unknown, DeletionLease: null, reason);

    private sealed class WindowsDeletionLease(SafeFileHandle lockHandle) : IGitLockDeletionLease
    {
        private SafeFileHandle? heldLockHandle = lockHandle;

        public bool TryGetSnapshot(out GitLockFileSnapshot? snapshot, out string? failureReason)
        {
            var handle = heldLockHandle;
            if (handle == null || handle.IsClosed || handle.IsInvalid)
            {
                snapshot = null;
                failureReason = "The exclusive file handle was no longer valid.";
                return false;
            }

            if (!GetFileInformationByHandle(handle, out var information))
            {
                snapshot = null;
                failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            snapshot = CreateSnapshot(information);
            failureReason = null;
            return true;
        }

        public bool TryDelete(string lockPath, out string? failureReason)
        {
            var handle = heldLockHandle;
            if (handle == null || handle.IsClosed || handle.IsInvalid)
            {
                failureReason = "The exclusive file handle was no longer valid.";
                return false;
            }

            var disposition = new FileDispositionInformation { DeleteFile = true };
            if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref disposition, (uint)Marshal.SizeOf<FileDispositionInformation>()))
            {
                failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            failureReason = null;
            return true;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref heldLockHandle, null)?.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint UsageCount;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint ThreadCount;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExecutableFile = string.Empty;

        public ProcessEntry32()
        {
            Size = (uint)Marshal.SizeOf<ProcessEntry32>();
            ExecutableFile = string.Empty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInformation
    {
        [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
        ref FileDispositionInformation information, uint bufferSize);
}

internal sealed class GitProcessScan : IDisposable
{
    private IReadOnlyList<IDisposable>? processIdentityLeases;

    public GitProcessScan(
        bool succeeded,
        IReadOnlyList<GitProcessIdentity> processes,
        string? failureReason,
        IReadOnlyList<IDisposable>? processIdentityLeases = null)
    {
        Succeeded = succeeded;
        Processes = processes ?? throw new ArgumentNullException(nameof(processes));
        FailureReason = failureReason;
        this.processIdentityLeases = processIdentityLeases;
    }

    public bool Succeeded { get; }
    public IReadOnlyList<GitProcessIdentity> Processes { get; }
    public string? FailureReason { get; }

    internal IReadOnlyList<IDisposable> DetachProcessIdentityLeases()
    {
        return Interlocked.Exchange(ref processIdentityLeases, null) ?? Array.Empty<IDisposable>();
    }

    public void Dispose()
    {
        var leases = Interlocked.Exchange(ref processIdentityLeases, null);
        if (leases != null)
        {
            foreach (var lease in leases)
            {
                try
                {
                    lease.Dispose();
                }
                catch
                {
                }
            }
        }
    }
}

internal sealed class GitLockCleanupSnapshot(
    GitProcessScan processScan,
    IReadOnlyDictionary<string, GitLockCandidateSnapshot> candidateFiles) : IDisposable
{
    public GitProcessScan ProcessScan { get; } = processScan;
    public IReadOnlyDictionary<string, GitLockCandidateSnapshot> CandidateFiles { get; } = candidateFiles;

    public void Dispose()
    {
        try
        {
            foreach (var candidate in CandidateFiles.Values)
            {
                candidate.Dispose();
            }
        }
        finally
        {
            ProcessScan.Dispose();
        }
    }
}

internal sealed class GitLockCandidateSnapshot : IDisposable
{
    private SafeFileHandle? handle;

    public GitLockCandidateSnapshot(GitLockFileSnapshot? fileSnapshot, string? failureReason)
    {
        FileSnapshot = fileSnapshot;
        FailureReason = failureReason;
    }

    public GitLockCandidateSnapshot(GitLockFileSnapshot fileSnapshot, SafeFileHandle handle)
    {
        FileSnapshot = fileSnapshot;
        this.handle = handle;
    }

    public GitLockFileSnapshot? FileSnapshot { get; }
    public string? FailureReason { get; }

    public void Dispose()
    {
        Interlocked.Exchange(ref handle, null)?.Dispose();
    }
}
internal sealed record GitProcessIdentity(
    uint ProcessId,
    uint ParentProcessId,
    string Name,
    long? CreationTimeUtcFileTime,
    bool IsKnownReadOnlyNoIndexDiff = false);
