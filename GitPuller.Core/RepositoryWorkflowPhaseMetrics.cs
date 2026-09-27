using System.Diagnostics;

namespace GitPuller;

internal enum RepositoryWorkflowPhase
{
    RemoteRefSnapshots,
    FetchRetryWorkflow,
    CommitDeltaWorkflow,
    LocalRefSnapshot,
    BranchSynchronization,
    WorktreeSynchronization,
    SubmoduleWorkflow
}

internal readonly record struct RepositoryWorkflowPhaseMetric(int InvocationCount, TimeSpan Elapsed);

/// <summary>
/// Accumulates monotonic elapsed time and invocation counts for repository workflow phases.
/// </summary>
internal sealed class RepositoryWorkflowPhaseMetrics
{
    private readonly Dictionary<RepositoryWorkflowPhase, RepositoryWorkflowPhaseMetric> metrics = new();

    public void Measure(RepositoryWorkflowPhase phase, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            action();
        }
        finally
        {
            Record(phase, Stopwatch.GetElapsedTime(startedAt));
        }
    }

    public T Measure<T>(RepositoryWorkflowPhase phase, Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            return action();
        }
        finally
        {
            Record(phase, Stopwatch.GetElapsedTime(startedAt));
        }
    }

    public void Record(RepositoryWorkflowPhase phase, TimeSpan elapsed)
    {
        metrics.TryGetValue(phase, out var current);
        metrics[phase] = new RepositoryWorkflowPhaseMetric(
            current.InvocationCount + 1,
            current.Elapsed + elapsed);
    }

    public bool HasAny => metrics.Count > 0;

    public bool TryGet(RepositoryWorkflowPhase phase, out RepositoryWorkflowPhaseMetric metric) =>
        metrics.TryGetValue(phase, out metric);
}
