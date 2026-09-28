using GitPuller;
using GitPuller_WinUI.ViewModels;

namespace GitPuller.WinUI.Tests;

public sealed class CoalescingProgressTests
{
    [Fact]
    public async Task CompleteAsync_WhenDispatcherRejectsEnqueue_FaultsCompletionAndStopCompletes()
    {
        var dispatcher = new ControlledDispatcher { AcceptEnqueues = false };
        var applied = new List<GitPullerProgressEvent>();
        var progress = new CoalescingProgress(dispatcher, batch => applied.AddRange(batch));

        var completion = progress.CompleteAsync(new GitPullerRunResult());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await completion.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("rejected", exception.Message, StringComparison.OrdinalIgnoreCase);
        await progress.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(applied);
        Assert.Equal(
            new CoalescingProgressSnapshot(
                ReportCalls: 0,
                AcceptedEvents: 1,
                AppliedBatches: 0,
                CoalescedEvents: 0,
                DroppedEvents: 1,
                DispatcherRejections: 1,
                Drains: 0),
            progress.MetricsSnapshot);
    }

    [Fact]
    public async Task StopAsync_WhenDispatcherRejectsEnqueue_CompletesWithoutPendingBarrier()
    {
        var dispatcher = new ControlledDispatcher { AcceptEnqueues = false };
        var progress = new CoalescingProgress(dispatcher, _ => { });

        await progress.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await progress.CompleteAsync(new GitPullerRunResult()).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(
            new CoalescingProgressSnapshot(0, 0, 0, 0, 0, 1, 0),
            progress.MetricsSnapshot);
    }

    [Fact]
    public async Task ShutdownStarting_CompletesQueuedStopBarrierAndFailsRunCompletion()
    {
        var dispatcher = new ControlledDispatcher { AcceptEnqueues = true };
        var applied = new List<GitPullerProgressEvent>();
        var progress = new CoalescingProgress(dispatcher, batch => applied.AddRange(batch));

        progress.Report(GitPullerProgressEvent.RunStarted(1));
        var completion = progress.CompleteAsync(new GitPullerRunResult());
        dispatcher.RaiseShutdownStarting();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await completion.WaitAsync(TimeSpan.FromSeconds(2)));
        await progress.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));

        dispatcher.DrainAll();
        Assert.Empty(applied);
        Assert.Equal(
            new CoalescingProgressSnapshot(
                ReportCalls: 1,
                AcceptedEvents: 2,
                AppliedBatches: 0,
                CoalescedEvents: 0,
                DroppedEvents: 2,
                DispatcherRejections: 0,
                Drains: 1),
            progress.MetricsSnapshot);
    }

    [Fact]
    public async Task Dispose_FailsPendingCompletionAndCompletesStopBarrier()
    {
        var dispatcher = new ControlledDispatcher { AcceptEnqueues = true };
        var applied = new List<GitPullerProgressEvent>();
        var progress = new CoalescingProgress(dispatcher, batch => applied.AddRange(batch));
        progress.Report(GitPullerProgressEvent.RunStarted(1));
        var completion = progress.CompleteAsync(new GitPullerRunResult());
        var stop = progress.StopAsync();

        progress.Dispose();
        progress.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await completion.WaitAsync(TimeSpan.FromSeconds(2)));
        await stop.WaitAsync(TimeSpan.FromSeconds(2));
        await progress.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        dispatcher.DrainAll();

        Assert.Empty(applied);
        Assert.Equal(
            new CoalescingProgressSnapshot(1, 2, 0, 0, 2, 0, 1),
            progress.MetricsSnapshot);
    }

    [Fact]
    public async Task CompleteAsync_PreservesProgressEventOrderingWhenDispatcherAccepts()
    {
        var dispatcher = new ControlledDispatcher { AcceptEnqueues = true };
        var applied = new List<GitPullerProgressEvent>();
        var progress = new CoalescingProgress(dispatcher, batch => applied.AddRange(batch));
        progress.Report(GitPullerProgressEvent.RunStarted(1));

        var completion = progress.CompleteAsync(new GitPullerRunResult());

        Assert.False(completion.IsCompleted);
        dispatcher.DrainAll();
        await completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Collection(
            applied,
            item => Assert.Equal(GitPullerProgressEventKind.RunStarted, item.Kind),
            item => Assert.Equal(GitPullerProgressEventKind.RunCompleted, item.Kind));
        Assert.Equal(
            new CoalescingProgressSnapshot(1, 2, 1, 1, 0, 0, 1),
            progress.MetricsSnapshot);
    }

    [Fact]
    public void Report_AfterTerminalEvent_IsCountedAsDropped()
    {
        var dispatcher = new ControlledDispatcher { AcceptEnqueues = true };
        var progress = new CoalescingProgress(dispatcher, _ => { });
        progress.Report(GitPullerProgressEvent.RunCompleted(new GitPullerRunResult()));

        progress.Report(GitPullerProgressEvent.RunStarted(2));
        dispatcher.DrainAll();

        Assert.Equal(
            new CoalescingProgressSnapshot(2, 1, 1, 0, 1, 0, 1),
            progress.MetricsSnapshot);
    }

    [Fact]
    public async Task ApplyBatchFailure_CountsEventsAsDroppedAndDoesNotCountAppliedBatch()
    {
        var dispatcher = new ControlledDispatcher { AcceptEnqueues = true };
        var progress = new CoalescingProgress(
            dispatcher,
            _ => throw new InvalidOperationException("apply failed"));
        progress.Report(GitPullerProgressEvent.RunStarted(1));
        var completion = progress.CompleteAsync(new GitPullerRunResult());

        dispatcher.DrainAll();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await completion.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(
            new CoalescingProgressSnapshot(1, 2, 0, 0, 2, 0, 1),
            progress.MetricsSnapshot);
    }

    private sealed class ControlledDispatcher : IViewModelDispatcherWithLifecycle
    {
        private readonly Queue<Action> pending = new();

        public bool AcceptEnqueues { get; set; }

        public event Action? ShutdownStarting;

        public bool TryEnqueue(Action action)
        {
            if (!AcceptEnqueues)
            {
                return false;
            }

            pending.Enqueue(action);
            return true;
        }

        public Task EnqueueAsync(Action action)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!TryEnqueue(() =>
            {
                try
                {
                    action();
                    completion.SetResult();
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            }))
            {
                completion.SetException(new InvalidOperationException("The test dispatcher rejected an action."));
            }

            return completion.Task;
        }

        public void RaiseShutdownStarting() => ShutdownStarting?.Invoke();

        public void DrainAll()
        {
            while (pending.TryDequeue(out var action))
            {
                action();
            }
        }
    }
}
