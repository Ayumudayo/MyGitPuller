using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GitPuller;

internal interface IGitProcessSession : IDisposable
{
    Task<string> StandardOutput { get; }
    Task<string> StandardError { get; }
    void WriteStandardInput(string value);
    void CloseStandardInput();
    bool WaitForExit(int timeoutMilliseconds);
    bool WaitForTreeExit(TimeSpan timeout, out string? failureReason);
    bool SupportsProcessTreeConfirmation { get; }
    int ExitCode { get; }
    ProcessTerminationResult TerminateAndConfirm(TimeSpan waitTimeout);
}

internal interface IGitProcessLauncher
{
    IGitProcessSession Start(ProcessStartInfo startInfo);
}

internal static class GitProcessOutputDrain
{
    public static readonly TimeSpan PostExitGracePeriod = TimeSpan.FromSeconds(2);

    public static bool WaitForCompletion(Task<string> standardOutput, Task<string> standardError)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        ArgumentNullException.ThrowIfNull(standardError);
        return Task.WaitAll([standardOutput, standardError], PostExitGracePeriod);
    }
}

internal static class GitProcessLaunchers
{
    public static IGitProcessLauncher CreateDefault()
    {
        return OperatingSystem.IsWindows()
            ? new WindowsJobGitProcessLauncher()
            : new ManagedGitProcessLauncher();
    }
}

internal sealed class ManagedGitProcessLauncher : IGitProcessLauncher
{
    public IGitProcessSession Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The Git process could not be started.");
        return new ManagedGitProcessSession(process);
    }

    private sealed class ManagedGitProcessSession : IGitProcessSession
    {
        private readonly Process process;
        private readonly Task<string> standardOutput;
        private readonly Task<string> standardError;
        private readonly IDisposable processRegistration;

        public ManagedGitProcessSession(Process process)
        {
            this.process = process;
            processRegistration = ActiveGitProcessRegistry.Register(process.StartInfo.WorkingDirectory, process.Id);
            standardOutput = process.StandardOutput.ReadToEndAsync();
            standardError = process.StandardError.ReadToEndAsync();
        }

        public Task<string> StandardOutput => standardOutput;
        public Task<string> StandardError => standardError;
        public int ExitCode => process.ExitCode;

        public void WriteStandardInput(string value) => process.StandardInput.Write(value);
        public void CloseStandardInput() => process.StandardInput.Close();
        public bool WaitForExit(int timeoutMilliseconds) => process.WaitForExit(timeoutMilliseconds);

        public bool WaitForTreeExit(TimeSpan timeout, out string? failureReason)
        {
            failureReason = "This platform has no validated full process-tree exit confirmation.";
            return false;
        }

        public bool SupportsProcessTreeConfirmation => false;

        public ProcessTerminationResult TerminateAndConfirm(TimeSpan waitTimeout)
        {
            var requested = false;
            string? reason = null;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    requested = true;
                }
            }
            catch (Exception ex)
            {
                reason = $"Could not request process-tree termination: {ex.Message}";
            }

            var rootExited = false;
            try
            {
                rootExited = process.HasExited || process.WaitForExit(ToWaitMilliseconds(waitTimeout));
            }
            catch (Exception ex)
            {
                reason = AppendReason(reason, $"Could not confirm root-process exit: {ex.Message}");
            }

            reason = AppendReason(reason, "This platform has no validated full process-tree exit confirmation.");
            return new ProcessTerminationResult(requested, rootExited, ProcessTreeExitConfirmed: false, reason)
            {
                ConfirmationAttempted = true
            };
        }

        public void Dispose()
        {
            process.Dispose();
            processRegistration.Dispose();
        }
    }

    private static int ToWaitMilliseconds(TimeSpan timeout) => (int)Math.Clamp(timeout.TotalMilliseconds, 0, int.MaxValue);

    private static string AppendReason(string? current, string addition) =>
        string.IsNullOrWhiteSpace(current) ? addition : $"{current} {addition}";
}

/// <summary>
/// Starts Git suspended, places it in a non-breakaway Job Object, then resumes it. The
/// process and every descendant are therefore tracked before Git code can create children.
/// </summary>
internal sealed class WindowsJobGitProcessLauncher : IGitProcessLauncher
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private const int JobObjectBasicAccountingInformationClass = 1;
    private const int FileDispositionInfo = 4;
    private const int ErrorNoMoreFiles = 18;
    private static readonly nuint ProcThreadAttributeHandleList = (nuint)0x00020002;

    public IGitProcessSession Start(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Job Objects are available only on Windows.");
        }

        if (startInfo.UseShellExecute)
        {
            throw new ArgumentException("Git must be launched without a shell.", nameof(startInfo));
        }

        return StartInJob(startInfo);
    }

    private static IGitProcessSession StartInJob(ProcessStartInfo startInfo)
    {
        SafeFileHandle? job = null;
        SafeFileHandle? stdoutRead = null;
        SafeFileHandle? stdoutWrite = null;
        SafeFileHandle? stderrRead = null;
        SafeFileHandle? stderrWrite = null;
        SafeFileHandle? stdinRead = null;
        SafeFileHandle? stdinWrite = null;
        SafeFileHandle? nullInput = null;
        SafeFileHandle? processHandle = null;
        SafeFileHandle? threadHandle = null;
        StreamReader? stdoutReader = null;
        StreamReader? stderrReader = null;
        StreamWriter? stdinWriter = null;
        try
        {
            job = CreateConfiguredJob();
            stdoutRead = CreateAnonymousPipe(out stdoutWrite, childReads: false);
            stderrRead = CreateAnonymousPipe(out stderrWrite, childReads: false);
            if (startInfo.RedirectStandardInput)
            {
                stdinWrite = CreateAnonymousPipe(out stdinRead, childReads: true);
            }
            else
            {
                nullInput = CreateNullInputHandle();
            }

            var childStdin = stdinRead ?? nullInput!;
            var environmentPointer = Marshal.StringToHGlobalUni(CreateEnvironmentBlock(startInfo.Environment));
            ProcessInformation processInformation;
            try
            {
                processInformation = CreateSuspendedProcess(startInfo, environmentPointer, childStdin, stdoutWrite!, stderrWrite!);
            }
            finally
            {
                Marshal.FreeHGlobal(environmentPointer);
            }

            processHandle = new SafeFileHandle(processInformation.hProcess, ownsHandle: true);
            threadHandle = new SafeFileHandle(processInformation.hThread, ownsHandle: true);
            if (!AssignProcessToJobObject(job!, processHandle))
            {
                var error = Marshal.GetLastWin32Error();
                TerminateAndWait(processHandle);
                throw new Win32Exception(error, "Could not assign the suspended Git process to its Job Object.");
            }

            // The child owns inherited copies now. Keep only the parent ends until the stream wrappers take ownership.
            stdoutWrite.Dispose();
            stdoutWrite = null;
            stderrWrite.Dispose();
            stderrWrite = null;
            stdinRead?.Dispose();
            stdinRead = null;
            nullInput?.Dispose();
            nullInput = null;

            stdoutReader = new StreamReader(
                new FileStream(stdoutRead!, FileAccess.Read, 4096, isAsync: false),
                startInfo.StandardOutputEncoding ?? new UTF8Encoding(false));
            stdoutRead = null;
            stderrReader = new StreamReader(
                new FileStream(stderrRead!, FileAccess.Read, 4096, isAsync: false),
                startInfo.StandardErrorEncoding ?? new UTF8Encoding(false));
            stderrRead = null;
            if (stdinWrite != null)
            {
                stdinWriter = new StreamWriter(
                    new FileStream(stdinWrite!, FileAccess.Write, 4096, isAsync: false),
                    startInfo.StandardInputEncoding ?? new UTF8Encoding(false));
                stdinWrite = null;
            }

            var session = new WindowsJobGitProcessSession(
                processHandle,
                job,
                stdoutReader,
                stderrReader,
                stdinWriter,
                startInfo.WorkingDirectory,
                processInformation.dwProcessId);
            processHandle = null;
            job = null;
            stdoutReader = null;
            stderrReader = null;
            stdinWriter = null;

            var resumeResult = ResumeThread(threadHandle);
            if (resumeResult == uint.MaxValue)
            {
                var error = Marshal.GetLastWin32Error();
                session.TerminateAndConfirm(TimeSpan.FromSeconds(5));
                session.Dispose();
                throw new Win32Exception(error, "Could not resume the Git process after Job Object assignment.");
            }

            return session;
        }
        catch
        {
            if (processHandle is { IsInvalid: false, IsClosed: false })
            {
                if (job is { IsInvalid: false, IsClosed: false })
                {
                    TerminateJobObject(job, 1);
                    WaitForSingleObject(processHandle, 5000);
                }
                else
                {
                    TerminateAndWait(processHandle);
                }
            }

            processHandle?.Dispose();
            job?.Dispose();
            stdoutRead?.Dispose();
            stdoutWrite?.Dispose();
            stderrRead?.Dispose();
            stderrWrite?.Dispose();
            stdinRead?.Dispose();
            stdinWrite?.Dispose();
            nullInput?.Dispose();
            stdoutReader?.Dispose();
            stderrReader?.Dispose();
            stdinWriter?.Dispose();
            throw;
        }
        finally
        {
            threadHandle?.Dispose();
        }
    }

    private static SafeFileHandle CreateConfiguredJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            job.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create a Git process Job Object.");
        }

        var limits = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref limits, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error, "Could not configure the Git process Job Object.");
        }

        return job;
    }

    private static SafeFileHandle CreateAnonymousPipe(out SafeFileHandle childHandle, bool childReads)
    {
        var security = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true
        };
        if (!CreatePipe(out var readHandle, out var writeHandle, ref security, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create redirected Git process pipes.");
        }

        var parentHandle = childReads ? writeHandle : readHandle;
        childHandle = childReads ? readHandle : writeHandle;
        if (!SetHandleInformation(parentHandle, HandleFlagInherit, 0))
        {
            var error = Marshal.GetLastWin32Error();
            parentHandle.Dispose();
            childHandle.Dispose();
            throw new Win32Exception(error, "Could not restrict inherited Git process pipe handles.");
        }

        return parentHandle;
    }

    private static SafeFileHandle CreateNullInputHandle()
    {
        var security = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true
        };
        var handle = CreateFileW("NUL", GenericRead, FileShareRead | FileShareWrite, ref security, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open NUL for Git standard input.");
        }

        return handle;
    }

    private static ProcessInformation CreateSuspendedProcess(
        ProcessStartInfo startInfo,
        IntPtr environment,
        SafeFileHandle stdin,
        SafeFileHandle stdout,
        SafeFileHandle stderr)
    {
        IntPtr attributeList = IntPtr.Zero;
        IntPtr handleList = IntPtr.Zero;
        var attributeListInitialized = false;
        try
        {
            var attributeListSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeListSize);
            if (attributeListSize == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not size the Git process handle list.");
            }

            attributeList = Marshal.AllocHGlobal(attributeListSize);
            if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeListSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not initialize the Git process handle list.");
            }

            attributeListInitialized = true;

            handleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handleList, 0, stdin.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size, stdout.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size * 2, stderr.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(
                attributeList,
                0,
                ProcThreadAttributeHandleList,
                handleList,
                (nuint)(IntPtr.Size * 3),
                IntPtr.Zero,
                IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not set the Git process handle inheritance list.");
            }

            var startupInfo = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Cb = (uint)Marshal.SizeOf<StartupInfoEx>(),
                    Flags = StartfUseStdHandles,
                    StandardInput = stdin.DangerousGetHandle(),
                    StandardOutput = stdout.DangerousGetHandle(),
                    StandardError = stderr.DangerousGetHandle()
                },
                AttributeList = attributeList
            };

            var commandLine = new StringBuilder(BuildCommandLine(startInfo));
            var flags = CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow | ExtendedStartupInfoPresent;
            if (!CreateProcessW(
                applicationName: null,
                commandLine,
                processSecurityAttributes: IntPtr.Zero,
                threadSecurityAttributes: IntPtr.Zero,
                inheritHandles: true,
                creationFlags: flags,
                environment,
                currentDirectory: string.IsNullOrWhiteSpace(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory,
                ref startupInfo,
                out var processInformation))
            {
                var error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error,
                    $"Could not start the Git process suspended (Win32 error {error}: {new Win32Exception(error).Message}).");
            }

            return processInformation;
        }
        finally
        {
            if (attributeListInitialized)
            {
                DeleteProcThreadAttributeList(attributeList);
            }

            if (attributeList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(attributeList);
            }

            if (handleList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(handleList);
            }
        }
    }

    private static string BuildCommandLine(ProcessStartInfo startInfo)
    {
        var builder = new StringBuilder(QuoteWindowsArgument(startInfo.FileName));
        if (startInfo.ArgumentList.Count > 0)
        {
            foreach (var argument in startInfo.ArgumentList)
            {
                builder.Append(' ').Append(QuoteWindowsArgument(argument));
            }
        }
        else if (!string.IsNullOrWhiteSpace(startInfo.Arguments))
        {
            builder.Append(' ').Append(startInfo.Arguments);
        }

        return builder.ToString();
    }

    private static string QuoteWindowsArgument(string value)
    {
        if (value.Length > 0 && !value.Any(character => char.IsWhiteSpace(character) || character == '"'))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length + 2).Append('"');
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', slashes * 2 + 1).Append('"');
                slashes = 0;
                continue;
            }

            builder.Append('\\', slashes).Append(character);
            slashes = 0;
        }

        builder.Append('\\', slashes * 2).Append('"');
        return builder.ToString();
    }

    private static string CreateEnvironmentBlock(IDictionary<string, string?> overrides)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
        {
            if (item.Key is string key && item.Value is string value)
            {
                environment[key] = value;
            }
        }

        foreach (var (key, value) in overrides)
        {
            if (value == null)
            {
                environment.Remove(key);
            }
            else
            {
                environment[key] = value;
            }
        }

        return string.Join('\0', environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
    }

    private static void TerminateAndWait(SafeFileHandle process)
    {
        TerminateProcess(process, 1);
        WaitForSingleObject(process, 5000);
    }

    private sealed class WindowsJobGitProcessSession : IGitProcessSession
    {
        private readonly SafeFileHandle process;
        private readonly SafeFileHandle job;
        private readonly StreamReader stdoutReader;
        private readonly StreamReader stderrReader;
        private readonly StreamWriter? stdinWriter;
        private readonly IDisposable processRegistration;

        public WindowsJobGitProcessSession(
            SafeFileHandle process,
            SafeFileHandle job,
            StreamReader stdoutReader,
            StreamReader stderrReader,
            StreamWriter? stdinWriter,
            string workingDirectory,
            uint processId)
        {
            this.process = process;
            this.job = job;
            this.stdoutReader = stdoutReader;
            this.stderrReader = stderrReader;
            this.stdinWriter = stdinWriter;
            processRegistration = ActiveGitProcessRegistry.Register(workingDirectory, unchecked((int)processId));
            StandardOutput = stdoutReader.ReadToEndAsync();
            StandardError = stderrReader.ReadToEndAsync();
        }

        public Task<string> StandardOutput { get; }
        public Task<string> StandardError { get; }
        public int ExitCode
        {
            get
            {
                if (!GetExitCodeProcess(process, out var exitCode))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the Git process exit code.");
                }

                return unchecked((int)exitCode);
            }
        }

        public void WriteStandardInput(string value)
        {
            if (stdinWriter == null)
            {
                throw new InvalidOperationException("Standard input was not redirected for this Git process.");
            }

            stdinWriter.Write(value);
            stdinWriter.Flush();
        }

        public void CloseStandardInput() => stdinWriter?.Close();

        public bool WaitForExit(int timeoutMilliseconds)
        {
            var waitResult = WaitForSingleObject(process, (uint)ToWaitMilliseconds(timeoutMilliseconds));
            return waitResult == WaitObject0;
        }

        public bool WaitForTreeExit(TimeSpan timeout, out string? failureReason)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                if (!QueryActiveProcessCount(job, out var activeProcesses, out failureReason))
                {
                    return false;
                }

                if (activeProcesses == 0)
                {
                    failureReason = null;
                    return true;
                }

                if (DateTime.UtcNow >= deadline)
                {
                    failureReason = $"Job Object still reports {activeProcesses} active process(es).";
                    return false;
                }

                Thread.Sleep(25);
            }
        }

        public bool SupportsProcessTreeConfirmation => true;

        public ProcessTerminationResult TerminateAndConfirm(TimeSpan waitTimeout)
        {
            var requested = TerminateJobObject(job, 1);
            string? reason = requested ? null : new Win32Exception(Marshal.GetLastWin32Error()).Message;
            var deadline = DateTime.UtcNow + waitTimeout;
            var rootExited = false;
            var treeExited = false;

            while (true)
            {
                rootExited = WaitForSingleObject(process, 0) == WaitObject0;
                if (!QueryActiveProcessCount(job, out var activeProcesses, out var queryError))
                {
                    reason = AppendReason(reason, $"Could not query Job Object process count: {queryError}");
                    break;
                }

                if (activeProcesses == 0)
                {
                    var remainingWait = Math.Max(0, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                    rootExited = WaitForSingleObject(process, (uint)remainingWait) == WaitObject0;
                    treeExited = rootExited;
                    if (!rootExited)
                    {
                        reason = AppendReason(reason, "The root process did not exit before the confirmation timeout.");
                    }
                    break;
                }

                if (DateTime.UtcNow >= deadline)
                {
                    reason = AppendReason(reason, $"Job Object still reports {activeProcesses} active process(es) after the confirmation timeout.");
                    break;
                }

                Thread.Sleep(25);
            }

            if (!rootExited)
            {
                reason = AppendReason(reason, "The root process did not exit before the confirmation timeout.");
            }

            return new ProcessTerminationResult(requested, rootExited, treeExited, reason)
            {
                ConfirmationAttempted = true
            };
        }

        public void Dispose()
        {
            try
            {
                stdinWriter?.Dispose();
                stdoutReader.Dispose();
                stderrReader.Dispose();
            }
            finally
            {
                process.Dispose();
                job.Dispose();
                processRegistration.Dispose();
            }
        }
    }

    private static bool QueryActiveProcessCount(SafeFileHandle job, out uint activeProcesses, out string? failureReason)
    {
        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<JobObjectBasicAccountingInformation>());
        try
        {
            if (!QueryInformationJobObject(job, JobObjectBasicAccountingInformationClass, buffer,
                (uint)Marshal.SizeOf<JobObjectBasicAccountingInformation>(), out _))
            {
                activeProcesses = 0;
                failureReason = new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            var info = Marshal.PtrToStructure<JobObjectBasicAccountingInformation>(buffer);
            activeProcesses = info.ActiveProcesses;
            failureReason = null;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int ToWaitMilliseconds(int timeoutMilliseconds) => Math.Clamp(timeoutMilliseconds, 0, int.MaxValue);

    private static uint ToWaitMilliseconds(TimeSpan timeout) => (uint)Math.Clamp(timeout.TotalMilliseconds, 0, uint.MaxValue - 1d);

    private static string AppendReason(string? current, string addition) =>
        string.IsNullOrWhiteSpace(current) ? addition : $"{current} {addition}";

    private const uint WaitObject0 = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Cb;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2Length;
        public IntPtr Reserved2;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicAccountingInformation
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaults;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobObjectExtendedLimitInformation info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, uint infoLength, out uint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle readPipe, out SafeFileHandle writePipe, ref SecurityAttributes securityAttributes, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, ref SecurityAttributes securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributeList, int attributeCount, uint flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributeList, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string? applicationName, StringBuilder commandLine, IntPtr processSecurityAttributes,
        IntPtr threadSecurityAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment,
        string? currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation processInformation);
}
