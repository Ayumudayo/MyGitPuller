using System.Collections.Concurrent;
using GitPuller;

namespace GitPuller_WinUI.ViewModels;

internal sealed class CoalescingProgress : IProgress<GitPullerProgressEvent>
{
    private readonly object gate = new();
    private readonly ConcurrentQueue<QueueItem> queue = new();
    private readonly IViewModelDispatcher dispatcher;
    private readonly Action<IReadOnlyList<GitPullerProgressEvent>> applyBatch;
    private int drainScheduled;
    private int drainCount;
    private bool terminalQueued;

    public CoalescingProgress(
        IViewModelDispatcher dispatcher,
        Action<IReadOnlyList<GitPullerProgressEvent>> applyBatch)
    {
        this.dispatcher = dispatcher;
        this.applyBatch = applyBatch;
    }

    internal int DrainCount => Volatile.Read(ref drainCount);

    public void Report(GitPullerProgressEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);

        lock (gate)
        {
            if (terminalQueued)
            {
                return;
            }

            if (value.Kind == GitPullerProgressEventKind.RunCompleted)
            {
                terminalQueued = true;
            }

            queue.Enqueue(new ProgressItem(value));
        }

        ScheduleDrain();
    }

    public Task CompleteAsync(GitPullerRunResult runResult)
    {
        ArgumentNullException.ThrowIfNull(runResult);

        TaskCompletionSource completion;
        lock (gate)
        {
            if (!terminalQueued)
            {
                terminalQueued = true;
                queue.Enqueue(new ProgressItem(GitPullerProgressEvent.RunCompleted(runResult)));
            }

            completion = NewCompletionSource();
            queue.Enqueue(new BarrierItem(completion));
        }

        ScheduleDrain();
        return completion.Task;
    }

    public Task StopAsync()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            terminalQueued = true;
            completion = NewCompletionSource();
            queue.Enqueue(new BarrierItem(completion));
        }

        ScheduleDrain();
        return completion.Task;
    }

    private void ScheduleDrain()
    {
        if (Interlocked.CompareExchange(ref drainScheduled, 1, 0) == 0)
        {
            dispatcher.Enqueue(Drain);
        }
    }

    private void Drain()
    {
        Interlocked.Increment(ref drainCount);
        var events = new List<GitPullerProgressEvent>();
        BarrierItem? currentBarrier = null;
        try
        {
            while (queue.TryDequeue(out var item))
            {
                if (item is ProgressItem progress)
                {
                    events.Add(progress.Event);
                    continue;
                }

                currentBarrier = (BarrierItem)item;
                ApplyPendingEvents(events);
                currentBarrier.Completion.TrySetResult();
                currentBarrier = null;
            }

            ApplyPendingEvents(events);
        }
        catch (Exception ex)
        {
            currentBarrier?.Completion.TrySetException(ex);
            while (queue.TryDequeue(out var item))
            {
                if (item is BarrierItem barrier)
                {
                    barrier.Completion.TrySetException(ex);
                }
            }

        }
        finally
        {
            Volatile.Write(ref drainScheduled, 0);
            if (!queue.IsEmpty)
            {
                ScheduleDrain();
            }
        }
    }

    private void ApplyPendingEvents(List<GitPullerProgressEvent> events)
    {
        if (events.Count == 0)
        {
            return;
        }

        applyBatch(events);
        events.Clear();
    }

    private static TaskCompletionSource NewCompletionSource()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private abstract record QueueItem;

    private sealed record ProgressItem(GitPullerProgressEvent Event) : QueueItem;

    private sealed record BarrierItem(TaskCompletionSource Completion) : QueueItem;
}
