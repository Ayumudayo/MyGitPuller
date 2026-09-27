using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GitPuller;

internal enum GitCommandCategory
{
    Inventory,
    Fetch,
    RefSnapshot,
    BranchUpdate,
    CommitLog,
    Worktree,
    SubmoduleSync,
    SubmoduleUpdate,
    SubmoduleStatus,
    SubmoduleFetch,
    LockCleanup,
    MaintenanceFallback
}

internal static class GitCommandCategoryExtensions
{
    public static string ToPurposeDescription(this GitCommandCategory category, string commandLabel)
    {
        if (category == GitCommandCategory.Worktree)
        {
            if (commandLabel.Contains("symbolic-ref -q --short refs/remotes/origin/HEAD", StringComparison.Ordinal))
            {
                return "Resolve the default branch through origin/HEAD.";
            }

            if (commandLabel.Contains("checkout -f -B", StringComparison.Ordinal))
            {
                return "Force checkout the selected remote branch.";
            }

            if (commandLabel.Contains("reset --hard", StringComparison.Ordinal))
            {
                return "Make the index and tracked worktree match the selected remote branch.";
            }

            if (commandLabel.Contains("clean -fdx", StringComparison.Ordinal))
            {
                return "Remove untracked and ignored files after force sync.";
            }

            if (commandLabel.Contains("pull --ff-only", StringComparison.Ordinal))
            {
                return "Advance the checked-out branch with a fast-forward-only pull.";
            }
        }

        return category switch
        {
            GitCommandCategory.Inventory => "Inspect repository state needed to choose the update actions.",
            GitCommandCategory.Fetch => "Fetch remote branches and tags and prune deleted remote refs.",
            GitCommandCategory.RefSnapshot => "Read local or remote refs in one batch for branch and change planning.",
            GitCommandCategory.BranchUpdate => "Create or update local branch refs to match remote branches.",
            GitCommandCategory.CommitLog => "Read commit history to report incoming changes.",
            GitCommandCategory.Worktree => "Update or inspect the checked-out worktree.",
            GitCommandCategory.SubmoduleSync => "Synchronize configured submodule URLs.",
            GitCommandCategory.SubmoduleUpdate => "Initialize or update submodules recursively.",
            GitCommandCategory.SubmoduleStatus => "Inspect recursive submodule state and commit IDs.",
            GitCommandCategory.SubmoduleFetch => "Fetch remote data needed by submodule synchronization.",
            GitCommandCategory.LockCleanup => "Remove stale Git lock files before retrying an operation.",
            GitCommandCategory.MaintenanceFallback => "Run fallback repository maintenance after the primary operation failed.",
            _ => "Run a Git operation required by the repository update."
        };
    }

    public static string ToMetricName(this GitCommandCategory category)
    {
        return category switch
        {
            GitCommandCategory.Inventory => "inventory",
            GitCommandCategory.Fetch => "fetch",
            GitCommandCategory.RefSnapshot => "ref-snapshot",
            GitCommandCategory.BranchUpdate => "branch-update",
            GitCommandCategory.CommitLog => "commit-log",
            GitCommandCategory.Worktree => "worktree",
            GitCommandCategory.SubmoduleSync => "submodule-sync",
            GitCommandCategory.SubmoduleUpdate => "submodule-update",
            GitCommandCategory.SubmoduleStatus => "submodule-status",
            GitCommandCategory.SubmoduleFetch => "submodule-fetch",
            GitCommandCategory.LockCleanup => "lock-cleanup",
            GitCommandCategory.MaintenanceFallback => "maintenance-fallback",
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, null)
        };
    }
}

internal enum GitCommandOutcome
{
    Success,
    Failure,
    Timeout,
    Canceled,
    StartFailure
}

internal static class GitCommandOutcomeExtensions
{
    public static string ToMetricName(this GitCommandOutcome outcome)
    {
        return outcome switch
        {
            GitCommandOutcome.Success => "success",
            GitCommandOutcome.Failure => "failure",
            GitCommandOutcome.Timeout => "timeout",
            GitCommandOutcome.Canceled => "canceled",
            GitCommandOutcome.StartFailure => "start-failure",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
        };
    }
}

internal sealed record GitCommandRequest
{
    private GitCommandRequest()
    {
    }

    public required string WorkingDirectory { get; init; }
    public IReadOnlyList<string>? Arguments { get; init; }
    public string? RawArguments { get; init; }
    public string? StandardInput { get; init; }
    public required int TimeoutMilliseconds { get; init; }
    public required GitCommandCategory Category { get; init; }
    public required string LogicalOperationId { get; init; }
    public required string CommandAttemptId { get; init; }
    public required int AttemptNumber { get; init; }
    public required CancellationToken CancellationToken { get; init; }

    public string CommandLabel => RawArguments != null
        ? $"git {RawArguments}"
        : $"git {FormatArgsForLog(Arguments ?? Array.Empty<string>())}";

    public static GitCommandRequest Structured(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        string? standardInput,
        int timeoutMilliseconds,
        GitCommandCategory category,
        string logicalOperationId,
        string commandAttemptId,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return Create(
            workingDirectory,
            arguments.ToArray(),
            rawArguments: null,
            standardInput,
            timeoutMilliseconds,
            category,
            logicalOperationId,
            commandAttemptId,
            attemptNumber,
            cancellationToken);
    }

    public static GitCommandRequest Raw(
        string workingDirectory,
        string rawArguments,
        int timeoutMilliseconds,
        GitCommandCategory category,
        string logicalOperationId,
        string commandAttemptId,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rawArguments);
        return Create(
            workingDirectory,
            arguments: null,
            rawArguments,
            standardInput: null,
            timeoutMilliseconds,
            category,
            logicalOperationId,
            commandAttemptId,
            attemptNumber,
            cancellationToken);
    }

    private static GitCommandRequest Create(
        string workingDirectory,
        IReadOnlyList<string>? arguments,
        string? rawArguments,
        string? standardInput,
        int timeoutMilliseconds,
        GitCommandCategory category,
        string logicalOperationId,
        string commandAttemptId,
        int attemptNumber,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalOperationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(commandAttemptId);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeoutMilliseconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptNumber, 1);

        return new GitCommandRequest
        {
            WorkingDirectory = workingDirectory,
            Arguments = arguments,
            RawArguments = rawArguments,
            StandardInput = standardInput,
            TimeoutMilliseconds = timeoutMilliseconds,
            Category = category,
            LogicalOperationId = logicalOperationId,
            CommandAttemptId = commandAttemptId,
            AttemptNumber = attemptNumber,
            CancellationToken = cancellationToken
        };
    }

    internal static string FormatArgsForLog(IEnumerable<string> arguments)
    {
        return string.Join(" ", arguments.Select(argument =>
        {
            if (argument.Length == 0)
            {
                return "\"\"";
            }

            if (argument.Any(char.IsWhiteSpace) || argument.Contains('"'))
            {
                return "\"" + argument.Replace("\"", "\\\"") + "\"";
            }

            return argument;
        }));
    }
}

internal sealed record GitCommandExecutionResult
{
    public int ExitCode { get; init; }
    public string Output { get; init; } = string.Empty;
    public string StandardOutput { get; init; } = string.Empty;
    public string StandardError { get; init; } = string.Empty;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public TimeSpan Elapsed { get; init; }
    public bool TimedOut { get; init; }
    public bool Canceled { get; init; }
    public bool ProcessStarted { get; init; }
    public int ActiveCommandCount { get; init; }
    public GitCommandOutcome Outcome { get; init; }
}

internal sealed record GitCommandAttemptStarted(
    string WorkingDirectory,
    IReadOnlyList<string>? Arguments,
    string? RawArguments,
    string? StandardInput,
    int TimeoutMilliseconds,
    GitCommandCategory Category,
    string LogicalOperationId,
    string CommandAttemptId,
    int AttemptNumber,
    DateTimeOffset StartedAt,
    int ActiveCommandCount,
    string CommandLabel);

internal sealed record GitCommandAttemptCompleted(
    string WorkingDirectory,
    GitCommandCategory Category,
    string LogicalOperationId,
    string CommandAttemptId,
    int AttemptNumber,
    bool ProcessStarted,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    TimeSpan Elapsed,
    int ExitCode,
    bool TimedOut,
    bool Canceled,
    GitCommandOutcome Outcome,
    int ActiveCommandCount,
    string CommandLabel);

internal interface IGitCommandObserver
{
    void OnAttemptStarted(GitCommandAttemptStarted attempt);
    void OnAttemptCompleted(GitCommandAttemptCompleted attempt);
}

internal interface IGitCommandExecutor
{
    GitCommandExecutionResult Execute(GitCommandRequest request);
}

internal sealed class GitCommandExecutionCanceledException : OperationCanceledException
{
    public GitCommandExecutionCanceledException(GitCommandExecutionResult executionResult, CancellationToken cancellationToken)
        : base("The Git command was canceled.", innerException: null, cancellationToken)
    {
        ExecutionResult = executionResult;
    }

    public GitCommandExecutionResult ExecutionResult { get; }
}

internal static class GitCommandIds
{
    public static string CreateLogicalOperationId() => $"logical-{Guid.NewGuid():N}";
    public static string CreateCommandAttemptId() => $"attempt-{Guid.NewGuid():N}";
}

internal sealed class GitCommandExecutor : IGitCommandExecutor
{
    private readonly IGitCommandObserver? observer;
    private int activeCommandCount;

    public GitCommandExecutor(IGitCommandObserver? observer = null)
    {
        this.observer = observer;
    }

    public GitCommandExecutionResult Execute(GitCommandRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.CancellationToken.ThrowIfCancellationRequested();

        var processStartInfo = CreateProcessStartInfo(request);
        request.CancellationToken.ThrowIfCancellationRequested();

        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        var activeAtStart = 0;
        var activeCountIncremented = false;
        var processStarted = false;
        Process? process = null;

        NotifyStarted(new GitCommandAttemptStarted(
            request.WorkingDirectory,
            request.Arguments,
            request.RawArguments,
            request.StandardInput,
            request.TimeoutMilliseconds,
            request.Category,
            request.LogicalOperationId,
            request.CommandAttemptId,
            request.AttemptNumber,
            startedAt,
            activeAtStart,
            request.CommandLabel));

        try
        {
            // This is the app-invocation counter boundary. Cancellation observed above it is not an attempt.
            process = Process.Start(processStartInfo);
            if (process == null)
            {
                return Complete(
                    request,
                    startedAt,
                    stopwatch,
                    activeAtStart,
                    processStarted: false,
                    exitCode: -1,
                    output: $"Failed to start git process. Command: {request.CommandLabel}\nRepository: {request.WorkingDirectory}",
                    timedOut: false,
                    canceled: false,
                    GitCommandOutcome.StartFailure);
            }

            processStarted = true;
            activeAtStart = Interlocked.Increment(ref activeCommandCount);
            activeCountIncremented = true;
            using (process)
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();

                if (request.StandardInput != null)
                {
                    process.StandardInput.Write(request.StandardInput);
                    process.StandardInput.Close();
                }

                if (!WaitForExit(process, request.TimeoutMilliseconds, request.CancellationToken))
                {
                    var timeoutDetails = BuildTimeoutDetails(
                        process,
                        stdout,
                        stderr,
                        request.TimeoutMilliseconds,
                        request.CommandLabel,
                        request.WorkingDirectory);
                    return Complete(
                        request,
                        startedAt,
                        stopwatch,
                        activeAtStart,
                        processStarted: true,
                        exitCode: -1,
                        timeoutDetails,
                        timedOut: true,
                        canceled: false,
                        GitCommandOutcome.Timeout);
                }

                Task.WaitAll(stdout, stderr);
                var output = (stdout.Result + "\n" + stderr.Result).Trim();
                var outcome = process.ExitCode == 0 ? GitCommandOutcome.Success : GitCommandOutcome.Failure;
                return Complete(
                    request,
                    startedAt,
                    stopwatch,
                    activeAtStart,
                    processStarted: true,
                    process.ExitCode,
                    output,
                    timedOut: false,
                    canceled: false,
                    outcome,
                    stdout.Result,
                    stderr.Result);
            }
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
            TryTerminateProcess(process);
            var result = Complete(
                request,
                startedAt,
                stopwatch,
                activeAtStart,
                processStarted,
                exitCode: -1,
                output: string.Empty,
                timedOut: false,
                canceled: true,
                GitCommandOutcome.Canceled);
            throw new GitCommandExecutionCanceledException(result, request.CancellationToken);
        }
        catch (Exception ex)
        {
            TryTerminateProcess(process);
            return Complete(
                request,
                startedAt,
                stopwatch,
                activeAtStart,
                processStarted,
                exitCode: -1,
                output: $"{ex.Message}\nCommand: {request.CommandLabel}\nRepository: {request.WorkingDirectory}",
                timedOut: false,
                canceled: false,
                processStarted ? GitCommandOutcome.Failure : GitCommandOutcome.StartFailure);
        }
        finally
        {
            if (activeCountIncremented)
            {
                Interlocked.Decrement(ref activeCommandCount);
            }
        }
    }

    private static ProcessStartInfo CreateProcessStartInfo(GitCommandRequest request)
    {
        var processStartInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = request.StandardInput != null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (request.RawArguments != null)
        {
            processStartInfo.Arguments = request.RawArguments;
        }
        else
        {
            foreach (var argument in request.Arguments ?? Array.Empty<string>())
            {
                processStartInfo.ArgumentList.Add(argument);
            }
        }

        processStartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        processStartInfo.Environment["GCM_INTERACTIVE"] = "never";
        return processStartInfo;
    }

    private GitCommandExecutionResult Complete(
        GitCommandRequest request,
        DateTimeOffset startedAt,
        Stopwatch stopwatch,
        int activeCommandCount,
        bool processStarted,
        int exitCode,
        string output,
        bool timedOut,
        bool canceled,
        GitCommandOutcome outcome,
        string standardOutput = "",
        string standardError = "")
    {
        stopwatch.Stop();
        var result = new GitCommandExecutionResult
        {
            ExitCode = exitCode,
            Output = output,
            StandardOutput = standardOutput,
            StandardError = standardError,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.Now,
            Elapsed = stopwatch.Elapsed,
            TimedOut = timedOut,
            Canceled = canceled,
            ProcessStarted = processStarted,
            ActiveCommandCount = activeCommandCount,
            Outcome = outcome
        };

        NotifyCompleted(new GitCommandAttemptCompleted(
            request.WorkingDirectory,
            request.Category,
            request.LogicalOperationId,
            request.CommandAttemptId,
            request.AttemptNumber,
            result.ProcessStarted,
            result.StartedAt,
            result.CompletedAt,
            result.Elapsed,
            result.ExitCode,
            result.TimedOut,
            result.Canceled,
            result.Outcome,
            result.ActiveCommandCount,
            request.CommandLabel));

        return result;
    }

    private void NotifyStarted(GitCommandAttemptStarted attempt)
    {
        try
        {
            observer?.OnAttemptStarted(attempt);
        }
        catch
        {
            // Observability must not change Git behavior.
        }
    }

    private void NotifyCompleted(GitCommandAttemptCompleted attempt)
    {
        try
        {
            observer?.OnAttemptCompleted(attempt);
        }
        catch
        {
            // Observability must not change Git behavior.
        }
    }

    private static bool WaitForExit(Process process, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        var waitedMilliseconds = 0;
        const int pollMilliseconds = 200;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.WaitForExit(pollMilliseconds))
            {
                return true;
            }

            waitedMilliseconds += pollMilliseconds;
            if (waitedMilliseconds >= timeoutMilliseconds)
            {
                TryTerminateProcess(process);
                return false;
            }
        }
    }

    private static string BuildTimeoutDetails(
        Process process,
        Task<string> stdout,
        Task<string> stderr,
        int timeoutMilliseconds,
        string commandLabel,
        string workingDirectory)
    {
        var timeoutDetails = new StringBuilder();
        timeoutDetails.AppendLine($"Timeout ({timeoutMilliseconds / 1000}s)");
        timeoutDetails.AppendLine($"Command: {commandLabel}");
        timeoutDetails.AppendLine($"Repository: {workingDirectory}");

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            if (!process.WaitForExit(5000))
            {
                timeoutDetails.AppendLine("Warning: Process did not exit within 5s after kill request.");
            }
        }
        catch (Exception killException)
        {
            timeoutDetails.AppendLine($"Warning: Failed to terminate process tree: {killException.Message}");
        }

        try
        {
            Task.WaitAll([stdout, stderr], 2000);
        }
        catch
        {
        }

        var partialStdout = stdout.Status == TaskStatus.RanToCompletion ? stdout.Result : string.Empty;
        var partialStderr = stderr.Status == TaskStatus.RanToCompletion ? stderr.Result : string.Empty;
        var partialOutput = (partialStdout + "\n" + partialStderr).Trim();
        if (!string.IsNullOrWhiteSpace(partialOutput))
        {
            timeoutDetails.AppendLine();
            timeoutDetails.AppendLine("Partial output:");
            timeoutDetails.AppendLine(partialOutput);
        }

        return timeoutDetails.ToString().Trim();
    }

    private static void TryTerminateProcess(Process? process)
    {
        if (process == null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
        }
    }
}

internal sealed class GitCommandRunObserver : IGitCommandObserver, IDisposable
{
    internal const string SummaryPathEnvironmentVariable = "MYGITPULLER_COMMAND_SUMMARY_PATH";
    internal const string TracePathEnvironmentVariable = "MYGITPULLER_COMMAND_TRACE_PATH";

    private readonly string? summaryPath;
    private readonly string? tracePath;
    private readonly string metricScope;
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<string, int> categories = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> outcomes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> logicalOperations = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<GitCommandAttemptCompleted>? trace;
    private int appGitInvocationCount;
    private int processStartedCount;
    private int peakActiveCommandCount;
    private int disposed;

    public GitCommandRunObserver(string? summaryPath, string? tracePath, string metricScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metricScope);
        this.summaryPath = NormalizeOptionalPath(summaryPath);
        this.tracePath = NormalizeOptionalPath(tracePath);
        this.metricScope = metricScope;
        trace = this.tracePath == null ? null : new ConcurrentQueue<GitCommandAttemptCompleted>();
    }

    public static GitCommandRunObserver? CreateFromEnvironment(string metricScope = "runner")
    {
        var summaryPath = Environment.GetEnvironmentVariable(SummaryPathEnvironmentVariable);
        var tracePath = Environment.GetEnvironmentVariable(TracePathEnvironmentVariable);
        return string.IsNullOrWhiteSpace(summaryPath) && string.IsNullOrWhiteSpace(tracePath)
            ? null
            : new GitCommandRunObserver(summaryPath, tracePath, metricScope);
    }

    public void OnAttemptStarted(GitCommandAttemptStarted attempt)
    {
        Interlocked.Increment(ref appGitInvocationCount);
        categories.AddOrUpdate(attempt.Category.ToMetricName(), 1, static (_, count) => count + 1);
        logicalOperations.TryAdd(attempt.LogicalOperationId, 0);
    }

    public void OnAttemptCompleted(GitCommandAttemptCompleted attempt)
    {
        if (attempt.ProcessStarted)
        {
            Interlocked.Increment(ref processStartedCount);
            ObservePeakActiveCommandCount(attempt.ActiveCommandCount);
        }

        outcomes.AddOrUpdate(attempt.Outcome.ToMetricName(), 1, static (_, count) => count + 1);
        trace?.Enqueue(attempt);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        var completedAt = DateTimeOffset.UtcNow;
        if (summaryPath != null)
        {
            var summary = new
            {
                SchemaVersion = 1,
                MetricScope = metricScope,
                StartedAt = startedAt,
                CompletedAt = completedAt,
                AppGitInvocationCount = Volatile.Read(ref appGitInvocationCount),
                LogicalOperationCount = logicalOperations.Count,
                ProcessStartedCount = Volatile.Read(ref processStartedCount),
                PeakActiveCommandCount = Volatile.Read(ref peakActiveCommandCount),
                Outcomes = Snapshot(outcomes),
                Categories = Snapshot(categories)
            };
            TryWriteAtomic(summaryPath, JsonSerializer.Serialize(summary, JsonOptions));
        }

        if (tracePath != null && trace != null)
        {
            var lines = trace.Select(attempt => JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                MetricScope = metricScope,
                Category = attempt.Category.ToMetricName(),
                attempt.LogicalOperationId,
                attempt.CommandAttemptId,
                attempt.AttemptNumber,
                attempt.ProcessStarted,
                attempt.StartedAt,
                attempt.CompletedAt,
                ElapsedMilliseconds = attempt.Elapsed.TotalMilliseconds,
                attempt.ExitCode,
                attempt.TimedOut,
                attempt.Canceled,
                Outcome = attempt.Outcome.ToMetricName(),
                attempt.ActiveCommandCount,
                Command = Sanitize(attempt.CommandLabel),
                WorkingDirectory = Sanitize(attempt.WorkingDirectory)
            }, TraceJsonOptions));
            TryWriteAtomic(tracePath, string.Join(Environment.NewLine, lines) + (trace.IsEmpty ? string.Empty : Environment.NewLine));
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions TraceJsonOptions = new()
    {
        WriteIndented = false
    };

    private static SortedDictionary<string, int> Snapshot(ConcurrentDictionary<string, int> values)
    {
        return new SortedDictionary<string, int>(values, StringComparer.Ordinal);
    }

    private void ObservePeakActiveCommandCount(int activeCommandCount)
    {
        var observedPeak = Volatile.Read(ref peakActiveCommandCount);
        while (activeCommandCount > observedPeak)
        {
            var original = Interlocked.CompareExchange(
                ref peakActiveCommandCount,
                activeCommandCount,
                observedPeak);
            if (original == observedPeak)
            {
                return;
            }

            observedPeak = original;
        }
    }

    private static string? NormalizeOptionalPath(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
    }

    private static void TryWriteAtomic(string path, string content)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch
        {
            // Metrics are opt-in diagnostics and must never change the refresh result.
        }
    }

    private static string Sanitize(string value)
    {
        var sanitized = Regex.Replace(
            value,
            @"(?i)([a-z][a-z0-9+.-]*://)[^\s/@]+@",
            "$1***@");
        sanitized = Regex.Replace(
            sanitized,
            @"(?i)((?:^|[\s?&])(?:access[_-]?token|oauth[_-]?token|refresh[_-]?token|id[_-]?token|token|api[_-]?key|password|client[_-]?secret|secret|credential|signature|x-amz-signature)=)[^\s&""']+",
            "$1***");
        sanitized = Regex.Replace(sanitized, @"(?i)(authorization\s*[:=]\s*)[^\r\n""']+", "$1***");
        sanitized = Regex.Replace(sanitized, @"(?i)\b(?:gh[pousr]_[A-Za-z0-9]{10,}|github_pat_[A-Za-z0-9_]{10,}|sk-[A-Za-z0-9_-]{12,})\b", "***");
        return sanitized;
    }
}
