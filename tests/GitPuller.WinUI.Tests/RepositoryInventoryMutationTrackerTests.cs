using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller.WinUI.Tests;

public sealed class RepositoryInventoryMutationTrackerTests
{
    [Fact]
    public void BeginMutation_NormalizesAndDeduplicatesExpectedPaths()
    {
        var root = TestRoot();
        var time = new ManualTimeProvider(Epoch);
        var tracker = new RepositoryInventoryMutationTracker(root, time);
        var expectedPath = Path.Combine(root, "category", "repository");
        var nonNormalizedPath = Path.Combine(root, "category", "..", "category", "repository");

        var mutation = tracker.Begin(
            new RepositoryInventoryStamp(root, RootGeneration: 4, SnapshotGeneration: 7),
            [expectedPath, nonNormalizedPath, expectedPath.ToUpperInvariant(), " "]);

        Assert.Equal(Path.GetFullPath(root), mutation.LibraryRoot);
        Assert.Equal(Path.GetFullPath(expectedPath), Assert.Single(mutation.ExpectedPaths));
        Assert.Equal(4L, mutation.Stamp.RootGeneration);
        Assert.Equal(7L, mutation.Stamp.SnapshotGeneration);
    }

    [Fact]
    public void ActiveMutation_CorrelatesExpectedPathDescendantsAndAncestors()
    {
        var root = TestRoot();
        var tracker = new RepositoryInventoryMutationTracker(root, new ManualTimeProvider(Epoch));
        var expectedPath = Path.Combine(root, "category", "repository");
        BeginAndTrack(tracker, root, expectedPath);

        Assert.True(tracker.IsCorrelatedMutationEvent(Change(Path.Combine(expectedPath, ".git", "config"))));
        Assert.True(tracker.IsCorrelatedMutationEvent(Change(Path.Combine(root, "category"))));
        Assert.False(tracker.IsCorrelatedMutationEvent(Change(Path.Combine(root, "unrelated"))));
    }

    [Fact]
    public void ConfigDirectoryEvents_AreCorrelatedDuringActiveMutation()
    {
        var root = TestRoot();
        var tracker = new RepositoryInventoryMutationTracker(root, new ManualTimeProvider(Epoch));
        BeginAndTrack(tracker, root, Path.Combine(root, "category", "repository"));
        var configPath = LibraryConfigStore.GetDefaultConfigPath(root);
        var configDirectory = Path.GetDirectoryName(configPath)!;

        Assert.True(tracker.IsCorrelatedMutationEvent(Change(configPath)));
        Assert.True(tracker.IsCorrelatedMutationEvent(Change(configDirectory)));
        Assert.True(tracker.IsCorrelatedMutationEvent(Change(Path.Combine(configDirectory, "temporary.json"))));
    }

    [Fact]
    public void CompletedMutation_RemainsCorrelatedForFiveSecondsThenExpires()
    {
        var root = TestRoot();
        var time = new ManualTimeProvider(Epoch);
        var tracker = new RepositoryInventoryMutationTracker(root, time);
        var expectedPath = Path.Combine(root, "category", "repository");
        var mutation = BeginAndTrack(tracker, root, expectedPath);
        var change = Change(Path.Combine(expectedPath, ".git"));

        Assert.True(tracker.TryConsumeActive(mutation.Id));
        tracker.AddCompletedLease(mutation);
        Assert.True(tracker.IsCorrelatedMutationEvent(change));

        time.Advance(TimeSpan.FromMilliseconds(4_999));
        tracker.RemoveExpiredLeases();
        Assert.True(tracker.IsCorrelatedMutationEvent(change));

        time.Advance(TimeSpan.FromMilliseconds(1));
        tracker.RemoveExpiredLeases();
        Assert.False(tracker.IsCorrelatedMutationEvent(change));
    }

    [Fact]
    public void AbortMutation_RemovesCorrelationWithoutCreatingGraceLease()
    {
        var root = TestRoot();
        var tracker = new RepositoryInventoryMutationTracker(root, new ManualTimeProvider(Epoch));
        var expectedPath = Path.Combine(root, "category", "repository");
        var mutation = BeginAndTrack(tracker, root, expectedPath);
        var change = Change(Path.Combine(expectedPath, ".git"));

        Assert.True(tracker.IsCorrelatedMutationEvent(change));
        Assert.True(tracker.Abort(mutation.Id));
        Assert.False(tracker.IsCorrelatedMutationEvent(change));
        Assert.False(tracker.Abort(mutation.Id));
    }

    private static RepositoryInventoryMutation BeginAndTrack(
        RepositoryInventoryMutationTracker tracker,
        string root,
        string expectedPath)
    {
        var mutation = tracker.Begin(
            new RepositoryInventoryStamp(Path.GetFullPath(root), RootGeneration: 1, SnapshotGeneration: 2),
            [expectedPath]);
        tracker.Track(mutation);
        return mutation;
    }

    private static RepositoryWatcherChange Change(string path)
    {
        return new RepositoryWatcherChange(RepositoryWatcherChangeKind.Changed, path);
    }

    private static string TestRoot()
    {
        return Path.Combine(Path.GetTempPath(), "repository-inventory-mutation", Guid.NewGuid().ToString("N"));
    }

    private static readonly DateTimeOffset Epoch = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset utcNow;

        public ManualTimeProvider(DateTimeOffset utcNow)
        {
            this.utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return utcNow;
        }

        public void Advance(TimeSpan duration)
        {
            utcNow += duration;
        }
    }
}
