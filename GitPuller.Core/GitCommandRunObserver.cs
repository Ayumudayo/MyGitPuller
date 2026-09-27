using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GitPuller;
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
