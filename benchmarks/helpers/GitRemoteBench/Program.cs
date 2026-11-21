using System.Diagnostics;
using System.Globalization;

namespace GitRemoteBench;

internal static class Program
{
    private const string ChildArgument = "--blocking-child";

    public static int Main(string[] args)
    {
        var delayMilliseconds = ReadNonNegativeInt("MYGITPULLER_BENCH_HELPER_DELAY_MS", 60_000);
        var exitCode = ReadNonNegativeInt("MYGITPULLER_BENCH_HELPER_EXIT_CODE", 1);
        var mode = Environment.GetEnvironmentVariable("MYGITPULLER_BENCH_HELPER_MODE")?.Trim().ToLowerInvariant() ?? "hang";
        var pidDirectory = Environment.GetEnvironmentVariable("MYGITPULLER_BENCH_HELPER_PID_DIRECTORY");

        if (args.Contains(ChildArgument, StringComparer.Ordinal))
        {
            WritePid(pidDirectory, $"child-{Environment.ProcessId}.pid");
            Thread.Sleep(delayMilliseconds);
            return exitCode;
        }

        WritePid(pidDirectory, $"helper-{Environment.ProcessId}.pid");
        var controlledError = Environment.GetEnvironmentVariable("MYGITPULLER_BENCH_HELPER_STDERR");
        if (!string.IsNullOrEmpty(controlledError))
        {
            Console.Error.WriteLine(controlledError);
            Console.Error.Flush();
        }

        Process? child = null;
        if (ReadBoolean("MYGITPULLER_BENCH_HELPER_SPAWN_CHILD"))
        {
            child = SpawnBlockingChild(delayMilliseconds, exitCode, pidDirectory);
        }

        try
        {
            return mode switch
            {
                "exit" => ExitAfterDelay(delayMilliseconds, exitCode),
                "protocol" => ServeMinimalRemoteHelperProtocol(delayMilliseconds, exitCode),
                "hang" => Hang(delayMilliseconds, exitCode),
                _ => throw new ArgumentException(
                    $"Unknown MYGITPULLER_BENCH_HELPER_MODE '{mode}'. Expected hang, exit, or protocol.")
            };
        }
        finally
        {
            if (child is not null)
            {
                try
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                }

                child.Dispose();
            }
        }
    }

    private static Process SpawnBlockingChild(int delayMilliseconds, int exitCode, string? pidDirectory)
    {
        var executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not resolve the helper executable path.");
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(ChildArgument);
        startInfo.Environment["MYGITPULLER_BENCH_HELPER_DELAY_MS"] = delayMilliseconds.ToString(CultureInfo.InvariantCulture);
        startInfo.Environment["MYGITPULLER_BENCH_HELPER_EXIT_CODE"] = exitCode.ToString(CultureInfo.InvariantCulture);
        startInfo.Environment["MYGITPULLER_BENCH_HELPER_PID_DIRECTORY"] = pidDirectory ?? string.Empty;
        startInfo.Environment["MYGITPULLER_BENCH_HELPER_SPAWN_CHILD"] = "0";
        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the blocking helper child.");
    }

    private static int ServeMinimalRemoteHelperProtocol(int delayMilliseconds, int exitCode)
    {
        string? line;
        while ((line = Console.ReadLine()) is not null)
        {
            if (line.Equals("capabilities", StringComparison.Ordinal))
            {
                Console.WriteLine();
                Console.Out.Flush();
                continue;
            }

            if (line.StartsWith("list", StringComparison.Ordinal))
            {
                Console.WriteLine();
                Console.Out.Flush();
                continue;
            }

            if (line.Length == 0)
            {
                break;
            }
        }

        return ExitAfterDelay(delayMilliseconds, exitCode);
    }

    private static int ExitAfterDelay(int delayMilliseconds, int exitCode)
    {
        Thread.Sleep(delayMilliseconds);
        return exitCode;
    }

    private static int Hang(int delayMilliseconds, int exitCode)
    {
        Thread.Sleep(delayMilliseconds);
        return exitCode;
    }

    private static void WritePid(string? directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, fileName), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }

    private static bool ReadBoolean(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return value is not null
            && (value.Equals("1", StringComparison.Ordinal)
                || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                || value.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private static int ReadNonNegativeInt(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : fallback;
    }
}
