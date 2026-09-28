using System.Globalization;
using System.Management;

namespace GitPuller;

internal sealed record GitProcessCommandLineSnapshot(
    bool Succeeded,
    IReadOnlyDictionary<uint, GitProcessCommandLine> CommandLines,
    string? FailureReason);

internal sealed record GitProcessCommandLine(string CommandLine, string ExecutablePath);

internal static class WindowsGitProcessCommandLineReader
{
    private static readonly TimeSpan EnumerationTimeout = TimeSpan.FromSeconds(5);

    internal static GitProcessCommandLineSnapshot Read(IReadOnlyCollection<uint> processIds)
    {
        ArgumentNullException.ThrowIfNull(processIds);
        if (!OperatingSystem.IsWindows())
        {
            return new GitProcessCommandLineSnapshot(
                false,
                new Dictionary<uint, GitProcessCommandLine>(),
                "Process command-line inspection is available only on Windows.");
        }

        var uniqueProcessIds = processIds.Distinct().Order().ToArray();
        if (uniqueProcessIds.Length == 0)
        {
            return new GitProcessCommandLineSnapshot(true, new Dictionary<uint, GitProcessCommandLine>(), null);
        }

        try
        {
            // Process IDs are unsigned integers captured from Toolhelp32; no user-controlled
            // text is interpolated into the WQL query.
            var processIdPredicate = string.Join(
                " OR ",
                uniqueProcessIds.Select(processId => $"ProcessId = {processId.ToString(CultureInfo.InvariantCulture)}"));
            var query = $"SELECT ProcessId, CommandLine, ExecutablePath FROM Win32_Process WHERE {processIdPredicate}";
            var options = new System.Management.EnumerationOptions
            {
                Rewindable = false,
                ReturnImmediately = true,
                Timeout = EnumerationTimeout
            };
            var scope = new ManagementScope(@"\\.\root\CIMV2");
            var objectQuery = new ObjectQuery(query);
            using var searcher = new ManagementObjectSearcher(scope, objectQuery, options);
            using var results = searcher.Get();
            var commandLines = new Dictionary<uint, GitProcessCommandLine>();

            foreach (ManagementBaseObject result in results)
            {
                using (result)
                {
                    if (result["ProcessId"] is not { } processIdValue)
                    {
                        continue;
                    }

                    var processId = Convert.ToUInt32(processIdValue, CultureInfo.InvariantCulture);
                    if (result["CommandLine"] is string commandLine
                        && !string.IsNullOrWhiteSpace(commandLine)
                        && result["ExecutablePath"] is string executablePath
                        && !string.IsNullOrWhiteSpace(executablePath))
                    {
                        commandLines[processId] = new GitProcessCommandLine(commandLine, executablePath);
                    }
                }
            }

            return new GitProcessCommandLineSnapshot(true, commandLines, null);
        }
        catch (Exception exception)
        {
            // A failed or partial WMI read must never turn a process into a proven non-owner.
            return new GitProcessCommandLineSnapshot(false, new Dictionary<uint, GitProcessCommandLine>(), exception.Message);
        }
    }
}
