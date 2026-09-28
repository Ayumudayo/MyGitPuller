using System.Collections.Concurrent;
using GitPuller;

namespace GitPuller_WinUI.ViewModels;

internal interface IViewModelDispatcherWithLifecycle : IViewModelDispatcher
{
    event Action? ShutdownStarting;
}

internal readonly record struct CoalescingProgressSnapshot(
    long ReportCalls,
    long AcceptedEvents,
    long AppliedBatches,
    long CoalescedEvents,
    long DroppedEvents,
    long DispatcherRejections,
    long Drains);

internal sealed class CoalescingProgress : IProgress<GitPullerProgressEvent>, IDisposable
{
    private readonly object gate = new();
    private readonly ConcurrentQueue<QueueItem> queue = new();
    private readonly IViewModelDispatcher dispatcher;
    private readonly IViewModelDispatcherWithLifecycle? lifecycleDispatcher;
    private readonly Action<IReadOnlyList<GitPullerProgressEvent>> applyBatch;
    private int drainScheduled;
    private long reportCalls;
    private long acceptedEvents;
    private long appliedBatches;
    private long coalescedEvents;
    private long droppedEvents;
    private long dispatcherRejections;
    private long drainCount;
    private bool terminalQueued;
    private Exception? dispatcherUnavailable;
    private Task? stopTask;

    public CoalescingProgress(
        IViewModelDispatcher dispatcher,
        Action<IReadOnlyList<GitPullerProgressEvent>> applyBatch)
    {
        this.dispatcher = dispatcher;
        this.applyBatch = applyBatch;
        lifecycleDispatcher = dispatcher as IViewModelDispatcherWithLifecycle;
        if (lifecycleDispatcher is not null)
        {
            lifecycleDispatcher.ShutdownStarting += OnDispatcherShutdownStarting;
        }
    }

    internal CoalescingProgressSnapshot MetricsSnapshot => new(
        Interlocked.Read(ref reportCalls),
        Interlocked.Read(ref acceptedEvents),
        Interlocked.Read(ref appliedBatches),
        Interlocked.Read(ref coalescedEvents),
        Interlocked.Read(ref droppedEvents),
        Interlocked.Read(ref dispatcherRejections),
        Interlocked.Read(ref drainCount));

    public void Report(GitPullerProgressEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Interlocked.Increment(ref reportCalls);

        lock (gate)
        {
            if (terminalQueued || dispatcherUnavailable is not null)
            {
                Interlocked.Increment(ref droppedEvents);
                return;
            }

            if (value.Kind == GitPullerProgressEventKind.RunCompleted)
            {
                terminalQueued = true;
            }

            queue.Enqueue(new ProgressItem(value));
            Interlocked.Increment(ref acceptedEvents);
        }

        ScheduleDrain();
    }

    public Task CompleteAsync(GitPullerRunResult runResult)
    {
        ArgumentNullException.ThrowIfNull(runResult);

        TaskCompletionSource completion;
        lock (gate)
        {
            if (dispatcherUnavailable is not null)
            {
                return Task.FromException(dispatcherUnavailable);
            }

            if (!terminalQueued)
            {
                terminalQueued = true;
                queue.Enqueue(new ProgressItem(GitPullerProgressEvent.RunCompleted(runResult)));
                Interlocked.Increment(ref acceptedEvents);
            }

            completion = NewCompletionSource();
            queue.Enqueue(new BarrierItem(completion, FailOnDispatcherUnavailable: true));
        }

        ScheduleDrain();
        return completion.Task;
    }

    public Task StopAsync()
    {
        TaskCompletionSource completion;
        lock (gate)
        {
            if (stopTask is not null)
            {
                return stopTask;
            }

            terminalQueued = true;
            if (dispatcherUnavailable is not null)
            {
                stopTask = Task.CompletedTask;
                return stopTask;
            }

            completion = NewCompletionSource();
            stopTask = completion.Task;
            queue.Enqueue(new BarrierItem(completion, FailOnDispatcherUnavailable: false));
        }

        ScheduleDrain();
        return completion.Task;
    }

    public void Dispose()
    {
        MarkDispatcherUnavailable(new OperationCanceledException("The run workflow was disposed."));
    }

    private void ScheduleDrain()
    {
        if (Interlocked.CompareExchange(ref drainScheduled, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var accepted = dispatcher.TryEnqueue(Drain);
            if (!accepted)
            {
                Interlocked.Increment(ref dispatcherRejections);
                MarkDispatcherUnavailable(new InvalidOperationException("The UI dispatcher rejected a progress update."));
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref dispatcherRejections);
            MarkDispatcherUnavailable(ex);
        }
    }

    private void OnDispatcherShutdownStarting()
    {
        MarkDispatcherUnavailable(new InvalidOperationException("The UI dispatcher is shutting down."));
    }

    private void MarkDispatcherUnavailable(Exception reason)
    {
        lock (gate)
        {
            dispatcherUnavailable ??= reason;
            terminalQueued = true;

            while (queue.TryDequeue(out var item))
            {
                if (item is ProgressItem)
                {
                    Interlocked.Increment(ref droppedEvents);
                    continue;
                }

                if (item is not BarrierItem barrier)
                {
                    continue;
                }

                if (barrier.FailOnDispatcherUnavailable)
                {
                    barrier.Completion.TrySetException(dispatcherUnavailable);
                }
                else
                {
                    barrier.Completion.TrySetResult();
                }
            }

            Volatile.Write(ref drainScheduled, 0);
        }

        UnsubscribeFromShutdown();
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
                UnsubscribeFromShutdown();
            }

            ApplyPendingEvents(events);
        }
        catch (Exception ex)
        {
            if (events.Count > 0)
            {
                Interlocked.Add(ref droppedEvents, events.Count);
                events.Clear();
            }

            currentBarrier?.Completion.TrySetException(ex);
            while (queue.TryDequeue(out var item))
            {
                if (item is ProgressItem)
                {
                    Interlocked.Increment(ref droppedEvents);
                    continue;
                }

                if (item is BarrierItem barrier)
                {
                    barrier.Completion.TrySetException(ex);
                }
            }
            UnsubscribeFromShutdown();
        }
        finally
        {
            bool hasPendingItems;
            lock (gate)
            {
                Volatile.Write(ref drainScheduled, 0);
                hasPendingItems = !queue.IsEmpty;
            }

            if (hasPendingItems)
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

        var eventCount = events.Count;
        try
        {
            applyBatch(events);
        }
        catch
        {
            Interlocked.Add(ref droppedEvents, eventCount);
            events.Clear();
            throw;
        }

        Interlocked.Increment(ref appliedBatches);
        if (eventCount > 1)
        {
            Interlocked.Add(ref coalescedEvents, eventCount - 1);
        }

        events.Clear();
    }

    private static TaskCompletionSource NewCompletionSource()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void UnsubscribeFromShutdown()
    {
        if (lifecycleDispatcher is not null)
        {
            lifecycleDispatcher.ShutdownStarting -= OnDispatcherShutdownStarting;
        }
    }

    private abstract record QueueItem;

    private sealed record ProgressItem(GitPullerProgressEvent Event) : QueueItem;

    private sealed record BarrierItem(TaskCompletionSource Completion, bool FailOnDispatcherUnavailable) : QueueItem;
}
