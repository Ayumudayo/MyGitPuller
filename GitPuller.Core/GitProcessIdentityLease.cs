using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GitPuller;

internal interface IGitProcessIdentityLease : IDisposable
{
    long CreationTimeUtcFileTime { get; }
    string ImagePath { get; }
}

internal sealed class WindowsGitProcessIdentityLease : IGitProcessIdentityLease
{
    private const uint ProcessQueryLimitedInformation = 0x00001000;

    private SafeProcessHandle? processHandle;

    private WindowsGitProcessIdentityLease(SafeProcessHandle processHandle, long creationTimeUtcFileTime, string imagePath)
    {
        this.processHandle = processHandle;
        CreationTimeUtcFileTime = creationTimeUtcFileTime;
        ImagePath = imagePath;
    }

    public long CreationTimeUtcFileTime { get; }
    public string ImagePath { get; }

    internal static IGitProcessIdentityLease? TryOpen(uint processId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        SafeProcessHandle? handle = null;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, processId);
            if (handle.IsInvalid
                || !GetProcessTimes(handle, out var creationTime, out _, out _, out _)
                || !TryGetImagePath(handle, out var imagePath))
            {
                handle.Dispose();
                return null;
            }

            var creationFileTime = ((long)creationTime.HighDateTime << 32) | creationTime.LowDateTime;
            return new WindowsGitProcessIdentityLease(handle, creationFileTime, imagePath);
        }
        catch
        {
            handle?.Dispose();
            return null;
        }
    }

    private static bool TryGetImagePath(SafeProcessHandle handle, out string imagePath)
    {
        var buffer = new StringBuilder(32_768);
        var characterCount = buffer.Capacity;
        if (!QueryFullProcessImageNameW(handle, 0, buffer, ref characterCount))
        {
            imagePath = string.Empty;
            return false;
        }

        try
        {
            imagePath = Path.GetFullPath(buffer.ToString(0, characterCount));
            return !string.IsNullOrWhiteSpace(imagePath);
        }
        catch
        {
            imagePath = string.Empty;
            return false;
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref processHandle, null)?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        SafeProcessHandle process,
        out FileTime creationTime,
        out FileTime exitTime,
        out FileTime kernelTime,
        out FileTime userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle process,
        uint flags,
        StringBuilder imagePath,
        ref int imagePathLength);
}
