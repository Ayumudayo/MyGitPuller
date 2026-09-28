using System.Runtime.InteropServices;

namespace GitPuller;

internal static class ReadOnlyGitDiffProcessPolicy
{
    private static readonly HashSet<string> AllowedGlobalConfig = new(StringComparer.Ordinal)
    {
        "diff.mnemonicPrefix=false",
        "diff.noprefix=false",
        "core.quotePath=false",
        "safe.bareRepository=explicit",
        "core.hooksPath=NUL",
        "core.fsmonitor="
    };

    private static readonly string[] ExpectedDiffArguments =
    [
        "diff",
        "--no-ext-diff",
        "--no-textconv",
        "--color=never",
        "--src-prefix=a/",
        "--dst-prefix=b/",
        "--no-index",
        "--raw",
        "--numstat",
        "-z",
        "--",
        "/dev/null",
        "-"
    ];

    internal static bool IsKnownReadOnlyNoIndexDiff(string imageName, string? commandLine)
    {
        if (!string.Equals(Path.GetFileName(imageName), "git.exe", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(commandLine)
            || !TryParseWindowsCommandLine(commandLine, out var arguments)
            || arguments.Count == 0
            || !(string.Equals(Path.GetFileName(arguments[0]), "git.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(arguments[0]), "git", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var index = 1;
        var seenConfig = new HashSet<string>(StringComparer.Ordinal);
        while (index < arguments.Count && string.Equals(arguments[index], "-c", StringComparison.Ordinal))
        {
            if (index + 1 >= arguments.Count
                || !AllowedGlobalConfig.Contains(arguments[index + 1])
                || !seenConfig.Add(arguments[index + 1]))
            {
                return false;
            }

            index += 2;
        }

        if (arguments.Count - index != ExpectedDiffArguments.Length)
        {
            return false;
        }

        for (var offset = 0; offset < ExpectedDiffArguments.Length; offset++)
        {
            if (!string.Equals(arguments[index + offset], ExpectedDiffArguments[offset], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseWindowsCommandLine(string commandLine, out IReadOnlyList<string> arguments)
    {
        arguments = Array.Empty<string>();
        IntPtr argumentPointers = IntPtr.Zero;
        try
        {
            argumentPointers = CommandLineToArgvW(commandLine, out var argumentCount);
            if (argumentPointers == IntPtr.Zero || argumentCount <= 0)
            {
                return false;
            }

            var parsedArguments = new string[argumentCount];
            for (var index = 0; index < argumentCount; index++)
            {
                var argumentPointer = Marshal.ReadIntPtr(argumentPointers, index * IntPtr.Size);
                var argument = Marshal.PtrToStringUni(argumentPointer);
                if (argument == null)
                {
                    return false;
                }

                parsedArguments[index] = argument;
            }

            arguments = parsedArguments;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (argumentPointers != IntPtr.Zero)
            {
                _ = LocalFree(argumentPointers);
            }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
