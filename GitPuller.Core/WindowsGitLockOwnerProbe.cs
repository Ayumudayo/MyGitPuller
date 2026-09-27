using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GitPuller;

/// <summary>
/// Obtains a deletion lease only after checking that no app-owned Git process for this
/// repository and no untracked Git executable is active, then opens the exact lock file
/// with exclusive sharing and rechecks before returning the lease. A new Git invocation
/// cannot claim the existing .lock path while that handle is held.
///
/// Windows exposes no supported current-working-directory query for arbitrary processes.
/// Therefore any untracked Git executable conservatively defers deletion, even if it may
/// belong to another repository; the next retry can inspect again after it exits.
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

    private readonly Func<GitProcessScan> processSnapshot;

    public WindowsGitLockOwnerProbe()
        : this(EnumerateUntrackedGitProcesses)
    {
    }

    // Internal so tests can isolate a real Git process from unrelated processes on the
    // desktop while still exercising the production ownership and deletion-lease path.
    internal WindowsGitLockOwnerProbe(Func<GitProcessScan> processSnapshot)
    {
        this.processSnapshot = processSnapshot ?? throw new ArgumentNullException(nameof(processSnapshot));
    }

    public GitLockOwnerAssessment AcquireDeletionLease(string repoPath, string lockPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Unknown("Safe Git lock ownership inspection is implemented only on Windows.");
        }

        if (ActiveGitProcessRegistry.HasProcessForRepository(repoPath))
        {
            return Active("This process still has an app-managed Git command in the repository.");
        }

        var processScan = FindUntrackedGitProcesses();
        if (!processScan.Succeeded)
        {
            return Unknown(processScan.FailureReason ?? "Could not inspect active Git processes.");
        }

        if (processScan.Processes.Count > 0)
        {
            return Active("An active Git process outside this app's tracked commands prevents proving lock ownership is idle: "
                + string.Join(", ", processScan.Processes.Select(process => $"{process.Name} (PID {process.ProcessId})")));
        }

        if (!TryReadPathSnapshot(lockPath, out var pathSnapshot, out var pathSnapshotError)
            || pathSnapshot == null)
        {
            return Unknown($"Could not capture lock-file identity before acquiring the deletion lease: {pathSnapshotError}");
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

        if (pathSnapshot != heldSnapshot)
        {
            deletionLease.Dispose();
            return Unknown("The lock path was replaced while its deletion lease was being acquired.");
        }

        if (ActiveGitProcessRegistry.HasProcessForRepository(repoPath))
        {
            deletionLease!.Dispose();
            return Active("An app-managed Git command became active during the ownership check.");
        }

        processScan = FindUntrackedGitProcesses();
        if (!processScan.Succeeded)
        {
            deletionLease!.Dispose();
            return Unknown(processScan.FailureReason ?? "Could not recheck active Git processes.");
        }

        if (processScan.Processes.Count > 0)
        {
            deletionLease!.Dispose();
            return Active("A Git process became active during the ownership check: "
                + string.Join(", ", processScan.Processes.Select(process => $"{process.Name} (PID {process.ProcessId})")));
        }

        return new GitLockOwnerAssessment(
            GitLockOwnerState.ExclusiveDeletionLeaseAcquired,
            deletionLease,
            "No active Git process could own this existing lock, and an exclusive handle prevents a new Git process from replacing it until deletion completes.");
    }

    internal static bool TryAcquireExclusiveFileLease(string lockPath, out IGitLockDeletionLease? lease, out string? failureReason)
    {
        lease = null;
        var handle = CreateFileW(
            lockPath,
            DeleteAccess | FileReadAttributes,
            0,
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
        snapshot = null;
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
            failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            handle.Dispose();
            return false;
        }

        using (handle)
        {
            if (!GetFileInformationByHandle(handle, out var information))
            {
                failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            if ((information.FileAttributes & FileAttributeReparsePoint) != 0)
            {
                failureReason = "The lock path is a reparse point and will not be followed or deleted.";
                return false;
            }

            snapshot = CreateSnapshot(information);
            failureReason = null;
            return true;
        }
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

    private GitProcessScan FindUntrackedGitProcesses()
    {
        try
        {
            return processSnapshot();
        }
        catch (Exception ex)
        {
            return new GitProcessScan(false, [], $"Could not inspect active Git processes: {ex.Message}");
        }
    }

    // This is the production Toolhelp32 global process enumeration, including the same
    // app-managed PID exclusion used by the owner check. Keep incomplete snapshots fail-closed.
    internal static GitProcessScan EnumerateUntrackedGitProcesses()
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

            var knownAppProcessIds = ActiveGitProcessRegistry.Snapshot()
                .Select(process => unchecked((uint)process.ProcessId))
                .ToHashSet();
            var found = new List<GitProcessIdentity>();
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };

            if (!Process32FirstW(snapshot, ref entry))
            {
                return new GitProcessScan(false, [], new Win32Exception(Marshal.GetLastWin32Error()).Message);
            }

            do
            {
                if (IsGitExecutable(entry.ExecutableFile) && !knownAppProcessIds.Contains(entry.ProcessId))
                {
                    found.Add(new GitProcessIdentity(entry.ProcessId, entry.ExecutableFile));
                }

                entry.Size = (uint)Marshal.SizeOf<ProcessEntry32>();
            }
            while (Process32NextW(snapshot, ref entry));

            var finalError = Marshal.GetLastWin32Error();
            if (finalError != ErrorNoMoreFiles)
            {
                return new GitProcessScan(false, [], new Win32Exception(finalError).Message);
            }

            return new GitProcessScan(true, found, null);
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

internal sealed record GitProcessScan(bool Succeeded, IReadOnlyList<GitProcessIdentity> Processes, string? FailureReason);
internal sealed record GitProcessIdentity(uint ProcessId, string Name);
