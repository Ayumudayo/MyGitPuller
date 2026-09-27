using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller.WinUI.Tests;

public sealed class RepositoryInventoryInvalidationPolicyTests
{
    [Fact]
    public void EvaluateScanPolicy_ChangesFingerprintAndRequestsTopologyInvalidation()
    {
        var unchangedConfig = CreateConfig("ignored-one");
        var changedConfig = CreateConfig("ignored-two");
        var currentFingerprint = RepositoryInventoryInvalidationPolicy.CreateScanPolicyFingerprint(unchangedConfig);

        var changed = RepositoryInventoryInvalidationPolicy.EvaluateScanPolicy(currentFingerprint, changedConfig);
        var unchanged = RepositoryInventoryInvalidationPolicy.EvaluateScanPolicy(changed.Fingerprint, changedConfig);

        Assert.NotEqual(currentFingerprint, changed.Fingerprint);
        Assert.Equal(RepositoryInventoryDirtyKind.Topology, changed.Invalidation.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.ScanPolicyChanged, changed.Invalidation.Reason);
        Assert.False(unchanged.Invalidation.ShouldInvalidate);
    }

    [Fact]
    public void CacheReuse_RequiresFreshSnapshotAndAvailableWatcher()
    {
        var now = DateTimeOffset.UtcNow;
        var scannedAt = now - TimeSpan.FromMinutes(5);
        var maximumAge = TimeSpan.FromMinutes(5);

        Assert.True(RepositoryInventoryInvalidationPolicy.CanReuseSnapshot(
            hasSnapshot: true,
            dirtyKind: RepositoryInventoryDirtyKind.None,
            watcherAvailable: true,
            scannedAt: scannedAt,
            now: now,
            sessionMaximumAge: maximumAge));
        Assert.False(RepositoryInventoryInvalidationPolicy.CanReuseSnapshot(
            hasSnapshot: false,
            dirtyKind: RepositoryInventoryDirtyKind.None,
            watcherAvailable: true,
            scannedAt: scannedAt,
            now: now,
            sessionMaximumAge: maximumAge));
        Assert.False(RepositoryInventoryInvalidationPolicy.CanReuseSnapshot(
            hasSnapshot: true,
            dirtyKind: RepositoryInventoryDirtyKind.Metadata,
            watcherAvailable: true,
            scannedAt: scannedAt,
            now: now,
            sessionMaximumAge: maximumAge));
        Assert.False(RepositoryInventoryInvalidationPolicy.CanReuseSnapshot(
            hasSnapshot: true,
            dirtyKind: RepositoryInventoryDirtyKind.None,
            watcherAvailable: false,
            scannedAt: scannedAt,
            now: now,
            sessionMaximumAge: maximumAge));
        Assert.False(RepositoryInventoryInvalidationPolicy.CanReuseSnapshot(
            hasSnapshot: true,
            dirtyKind: RepositoryInventoryDirtyKind.None,
            watcherAvailable: true,
            scannedAt: scannedAt,
            now: now + TimeSpan.FromTicks(1),
            sessionMaximumAge: maximumAge));
        Assert.True(RepositoryInventoryInvalidationPolicy.HasExceededSessionMaximumAge(
            hasSnapshot: true,
            scannedAt: scannedAt,
            now: now + TimeSpan.FromTicks(1),
            sessionMaximumAge: maximumAge));
        Assert.False(RepositoryInventoryInvalidationPolicy.HasExceededSessionMaximumAge(
            hasSnapshot: true,
            scannedAt: scannedAt,
            now: now,
            sessionMaximumAge: maximumAge));
    }

    [Fact]
    public void ClassifyWatcherChange_DistinguishesMetadataFromOrdinaryGitDataChurn()
    {
        var (root, inventory) = CreateInventory();
        var repoPath = inventory.Repositories[0].Path;

        var metadata = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
            root,
            inventory,
            new RepositoryWatcherChange(
                RepositoryWatcherChangeKind.Changed,
                Path.Combine(repoPath, ".git", "config")));
        var ordinaryGitData = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
            root,
            inventory,
            new RepositoryWatcherChange(
                RepositoryWatcherChangeKind.Changed,
                Path.Combine(repoPath, ".git", "logs", "HEAD")));

        Assert.Equal(RepositoryInventoryDirtyKind.Metadata, metadata.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherMetadataChanged, metadata.Reason);
        Assert.False(ordinaryGitData.ShouldInvalidate);
    }

    [Theory]
    [InlineData(nameof(RepositoryWatcherChangeKind.Created))]
    [InlineData(nameof(RepositoryWatcherChangeKind.Deleted))]
    [InlineData(nameof(RepositoryWatcherChangeKind.Renamed))]
    public void ClassifyWatcherChange_TreatsGitConfigCreateDeleteAndRenameAsMetadata(
        string kindName)
    {
        var kind = Enum.Parse<RepositoryWatcherChangeKind>(kindName);
        var (root, inventory) = CreateInventory();
        var configPath = Path.Combine(inventory.Repositories[0].Path, ".git", "config");
        var change = kind == RepositoryWatcherChangeKind.Renamed
            ? new RepositoryWatcherChange(kind, configPath + ".backup", configPath)
            : new RepositoryWatcherChange(kind, configPath);

        var decision = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(root, inventory, change);

        Assert.Equal(RepositoryInventoryDirtyKind.Metadata, decision.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherMetadataChanged, decision.Reason);
    }

    [Fact]
    public void ClassifyWatcherChange_UsesOldPathWhenRenameDestinationIsOrdinaryGitData()
    {
        var (root, inventory) = CreateInventory();
        var gitPath = Path.Combine(inventory.Repositories[0].Path, ".git");
        var change = new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Renamed,
            Path.Combine(gitPath, "config.backup"),
            Path.Combine(gitPath, "config"));

        var decision = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(root, inventory, change);

        Assert.Equal(RepositoryInventoryDirtyKind.Metadata, decision.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherMetadataChanged, decision.Reason);
    }

    [Theory]
    [InlineData(".git/commondir", false)]
    [InlineData(".git/worktrees", true)]
    [InlineData(".git/worktrees/linked/HEAD", false)]
    [InlineData(".git/modules", true)]
    [InlineData(".git/modules/submodule/config", false)]
    public void ClassifyWatcherChange_RecognizesExactGitAdministrativeTopologyPaths(
        string relativePath,
        bool isDirectory)
    {
        var (root, inventory) = CreateInventory();
        var path = Path.Combine(
            inventory.Repositories[0].Path,
            relativePath.Replace('/', Path.DirectorySeparatorChar));

        var decision = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
            root,
            inventory,
            new RepositoryWatcherChange(RepositoryWatcherChangeKind.Created, path, IsDirectory: isDirectory));

        Assert.Equal(RepositoryInventoryDirtyKind.Topology, decision.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherTopologyChanged, decision.Reason);
    }

    [Theory]
    [InlineData(nameof(RepositoryWatcherChangeKind.Created), true)]
    [InlineData(nameof(RepositoryWatcherChangeKind.Deleted), false)]
    [InlineData(nameof(RepositoryWatcherChangeKind.Renamed), false)]
    public void ClassifyWatcherChange_InvalidatesUnknownDirectoriesDeletesAndRenames(
        string kindName,
        bool isDirectory)
    {
        var kind = Enum.Parse<RepositoryWatcherChangeKind>(kindName);
        var (root, inventory) = CreateInventory();
        var path = Path.Combine(root, "untracked-entry");

        var decision = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
            root,
            inventory,
            new RepositoryWatcherChange(kind, path, IsDirectory: isDirectory));

        Assert.Equal(RepositoryInventoryDirtyKind.Topology, decision.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherTopologyChanged, decision.Reason);
    }

    [Theory]
    [InlineData("worktrees", "linked", "HEAD")]
    [InlineData("modules", "submodule", "config")]
    public void ClassifyWatcherChange_RecognizesWorktreeAndModuleTopology(
        string administrativeDirectory,
        string childDirectory,
        string fileName)
    {
        var (root, inventory) = CreateInventory();
        var path = Path.Combine(
            inventory.Repositories[0].Path,
            ".git",
            administrativeDirectory,
            childDirectory,
            fileName);

        var decision = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
            root,
            inventory,
            new RepositoryWatcherChange(RepositoryWatcherChangeKind.Created, path));

        Assert.Equal(RepositoryInventoryDirtyKind.Topology, decision.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherTopologyChanged, decision.Reason);
    }

    [Fact]
    public void ClassifyWatcherChange_MapsWatcherErrorToOverflowInvalidation()
    {
        var (root, inventory) = CreateInventory();

        var decision = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
            root,
            inventory,
            new RepositoryWatcherChange(RepositoryWatcherChangeKind.Error, Path: null));

        Assert.Equal(RepositoryInventoryDirtyKind.Topology, decision.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherOverflow, decision.Reason);
    }

    [Fact]
    public void ClassifyWatcherChange_RecognizesRootConfigAndRepositoryTopology()
    {
        var (root, inventory) = CreateInventory();

        var rootConfig = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
            root,
            inventory,
            new RepositoryWatcherChange(
                RepositoryWatcherChangeKind.Changed,
                LibraryConfigStore.GetDefaultConfigPath(root)));
        var gitEntry = RepositoryInventoryInvalidationPolicy.ClassifyWatcherChange(
            root,
            inventory,
            new RepositoryWatcherChange(
                RepositoryWatcherChangeKind.Deleted,
                Path.Combine(inventory.Repositories[0].Path, ".git")));

        Assert.Equal(RepositoryInventoryDirtyKind.Topology, rootConfig.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherTopologyChanged, rootConfig.Reason);
        Assert.Equal(RepositoryInventoryDirtyKind.Topology, gitEntry.DirtyKind);
        Assert.Equal(RepositoryInventoryInvalidationReason.WatcherTopologyChanged, gitEntry.Reason);
    }

    private static LibraryConfig CreateConfig(string excludedPath)
    {
        return new LibraryConfig
        {
            LibraryRoot = Path.Combine(Path.GetTempPath(), "inventory-policy-root"),
            ExcludedPaths = [excludedPath]
        };
    }

    private static (string Root, RepositoryInventory Inventory) CreateInventory()
    {
        var root = Path.Combine(Path.GetTempPath(), "inventory-policy-root");
        var repoPath = Path.Combine(root, "repository");
        var inventory = new RepositoryInventory(
            root,
            [new RepositoryDescriptor(repoPath, "repository", "default", null)]);
        return (root, inventory);
    }
}
