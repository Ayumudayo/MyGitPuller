using System.Diagnostics;
using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.Tests;

public sealed class RepositoryInventoryCoordinatorTests
{
    [Fact]
    public async Task ManagementOptionsAndPermanentDelete_UseNormalizedSaveResultWithoutScanningOrReloading()
    {
        var root = UniquePhysicalRoot("options-delete");
        var removedPath = Path.Combine(root, ".mygitpuller", "removed", "Plugins", "Removed");
        Directory.CreateDirectory(removedPath);
        var removed = new RemovedRepositoryRecord
        {
            Name = "Removed",
            OriginalPath = Path.Combine(root, "Plugins", "Removed"),
            RemovedPath = removedPath,
            Category = "Plugins",
            RemovedAt = DateTimeOffset.UtcNow
        };
        var config = new LibraryConfig
        {
            LibraryRoot = root,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        };
        var store = new RecordingConfigStore(config)
        {
            NormalizeOnSave = saved =>
            {
                saved.Categories = ["Normalized"];
                return saved;
            }
        };
        var scanner = new FakeInventoryScanner((loaded, _) => EmptyResult(loaded.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var initial = await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.True(coordinator.TryActivate(initial));
        var service = new CoreRepositoryManagementService(coordinator, store);

        var optionsResult = await service.SaveDefaultOptionsAsync(
            root,
            new GitPullerOptions { GitTimeoutMilliseconds = 4321 },
            CancellationToken.None);
        var deleteResult = await service.PermanentlyDeleteRepositoryAsync(root, removed, CancellationToken.None);

        Assert.Equal(1, scanner.CallCount);
        Assert.Equal(2, store.LoadCount);
        Assert.Equal(2, store.SaveCount);
        Assert.Equal(["Normalized"], optionsResult.ConfiguredCategories);
        Assert.Equal(["Normalized"], deleteResult.ConfiguredCategories);
        Assert.False(Directory.Exists(removedPath));
        TryDelete(root);
    }

    [Fact]
    public async Task ManagementRestore_AppliesCommittedDescriptorDeltaWithoutScanningOrReloading()
    {
        var root = UniquePhysicalRoot("restore-delta");
        var existing = new RepositoryDescriptor(
            Path.Combine(root, "Plugins", "Existing"),
            "Existing",
            "Plugins",
            null);
        var removedPath = Path.Combine(root, ".mygitpuller", "removed", "Plugins", "Restored");
        Directory.CreateDirectory(Path.Combine(removedPath, ".git"));
        var removed = new RemovedRepositoryRecord
        {
            Name = "Restored",
            OriginalPath = Path.Combine(root, "Plugins", "Restored"),
            RemovedPath = removedPath,
            Category = "Plugins",
            RemoteUrl = "https://example.invalid/restored.git",
            RemovedAt = DateTimeOffset.UtcNow
        };
        var config = new LibraryConfig
        {
            LibraryRoot = root,
            Categories = ["Plugins"],
            Repositories =
            [
                new LibraryRepositoryConfig
                {
                    Name = existing.Name,
                    Path = existing.Path,
                    Category = existing.Category
                }
            ],
            RemovedRepositories = [removed]
        };
        var watcherFactory = new FakeWatcherFactory();
        var store = new RecordingConfigStore(config)
        {
            NormalizeOnSave = saved =>
            {
                var watcher = watcherFactory.WatcherFor(root);
                watcher.Raise(new RepositoryWatcherChange(
                    RepositoryWatcherChangeKind.Deleted,
                    removedPath,
                    IsDirectory: true));
                watcher.Raise(new RepositoryWatcherChange(
                    RepositoryWatcherChangeKind.Created,
                    removed.OriginalPath,
                    IsDirectory: true));
                watcher.Raise(new RepositoryWatcherChange(
                    RepositoryWatcherChangeKind.Changed,
                    LibraryConfigStore.GetDefaultConfigPath(root)));
                return saved;
            }
        };
        var scanner = new FakeInventoryScanner((loaded, _) => new RepositoryScanResult(
            new RepositoryInventory(loaded.LibraryRoot, [existing]),
            new RepositoryScanMetrics { RepositoriesFound = 1 }));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var initial = await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.True(coordinator.TryActivate(initial));
        var service = new CoreRepositoryManagementService(coordinator, store);

        var result = await service.RestoreRepositoryAsync(root, removed, CancellationToken.None);

        Assert.Equal(1, scanner.CallCount);
        Assert.Equal(1, store.LoadCount);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal(2, result.Inventory.Repositories.Count);
        Assert.Contains(result.Inventory.Repositories, repository => repository.Name == "Restored");
        Assert.Equal("winui-management-delta", result.ScanMetrics?.InventorySource);
        Assert.True(Directory.Exists(removed.OriginalPath));
        TryDelete(root);
    }

    [Fact]
    public async Task ManagementRestore_WhenDeltaCannotApply_KeepsCommitAndForcesNextReconciliation()
    {
        var root = UniquePhysicalRoot("restore-delta-failure");
        var removedPath = Path.Combine(root, ".mygitpuller", "removed", "Plugins", "Restored");
        Directory.CreateDirectory(Path.Combine(removedPath, ".git"));
        var removed = new RemovedRepositoryRecord
        {
            Name = "Restored",
            OriginalPath = Path.Combine(root, "Plugins", "Restored"),
            RemovedPath = removedPath,
            Category = "Plugins",
            RemovedAt = DateTimeOffset.UtcNow
        };
        var config = new LibraryConfig
        {
            LibraryRoot = root,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        };
        var store = new RecordingConfigStore(config);
        var scanner = new FakeInventoryScanner((loaded, _) => EmptyResult(loaded.LibraryRoot));
        var watcherFactory = new FakeWatcherFactory();
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var initial = await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.True(coordinator.TryActivate(initial));
        watcherFactory.WatcherFor(root).Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Created,
            Path.Combine(root, "unrelated"),
            IsDirectory: true));
        var service = new CoreRepositoryManagementService(coordinator, store);

        var committed = await service.RestoreRepositoryAsync(root, removed, CancellationToken.None);

        Assert.True(Directory.Exists(removed.OriginalPath));
        Assert.False(Directory.Exists(removedPath));
        Assert.Contains(committed.Inventory.Repositories, repository => repository.Name == "Restored");
        Assert.Equal(1, store.SaveCount);
        Assert.Equal(1, scanner.CallCount);

        await coordinator.GetCandidateAsync(
            store.Persisted,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.Equal(2, scanner.CallCount);
        TryDelete(root);
    }

    [Fact]
    public async Task ManagementClone_AppliesCommittedDescriptorDeltaWithoutScanningOrReloading()
    {
        var testRoot = UniquePhysicalRoot("clone-delta");
        var remote = Path.Combine(testRoot, "source.git");
        var libraryRoot = Path.Combine(testRoot, "library");
        Directory.CreateDirectory(libraryRoot);
        RunGit(testRoot, "init", "--bare", remote);
        var config = new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"]
        };
        var store = new RecordingConfigStore(config);
        var scanner = new FakeInventoryScanner((loaded, _) => EmptyResult(loaded.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var initial = await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.True(coordinator.TryActivate(initial));
        var service = new CoreRepositoryManagementService(coordinator, store);

        var result = await service.CloneRepositoryAsync(
            new RepositoryAddRequest(libraryRoot, "Plugins", remote, "Cloned"),
            new GitPullerOptions { GitTimeoutMilliseconds = 30_000 },
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(1, scanner.CallCount);
        Assert.Equal(1, store.LoadCount);
        Assert.Equal(1, store.SaveCount);
        Assert.Equal("Cloned", Assert.Single(result.LibraryLoadResult!.Inventory.Repositories).Name);
        Assert.Equal("winui-management-delta", result.LibraryLoadResult.ScanMetrics?.InventorySource);
        TryDelete(testRoot);
    }

    [Fact]
    public async Task CoreSyncService_InitializeThenImmediateSyncLoad_ScansOnce()
    {
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var root = TestRoot("sync-service-reuse");
        var service = new CoreGitPullerSyncService(
            coordinator,
            configStore: new LibraryConfigStore(),
            defaultLibraryRoot: root);

        var initialized = await service.LoadLibraryAsync(root, CancellationToken.None);
        Assert.True(service.TryActivateLibrary(initialized));
        var immediateSyncLoad = await service.LoadLibraryAsync(root, CancellationToken.None);

        Assert.Equal(1, scanner.CallCount);
        Assert.Equal(initialized.InventoryStamp, immediateSyncLoad.InventoryStamp);
    }

    [Fact]
    public async Task SyncAndManagementServices_UseTheSameInjectedCoordinator()
    {
        var root = UniquePhysicalRoot("shared-service-coordinator");
        Directory.CreateDirectory(root);
        var configStore = new LibraryConfigStore();
        await configStore.SaveAsync(new LibraryConfig
        {
            LibraryRoot = root,
            Categories = ["Plugins"]
        }, CancellationToken.None);

        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot, "scanned"));
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var syncService = new CoreGitPullerSyncService(
            coordinator,
            configStore: configStore,
            defaultLibraryRoot: root);
        var managementService = new CoreRepositoryManagementService(coordinator, configStore);

        var initial = await syncService.LoadLibraryAsync(root, CancellationToken.None);
        Assert.True(syncService.TryActivateLibrary(initial));
        var updated = await managementService.SaveDefaultOptionsAsync(
            root,
            new GitPullerOptions { GitTimeoutMilliseconds = 4321 },
            CancellationToken.None);

        Assert.Equal(1, scanner.CallCount);
        Assert.Equal(initial.InventoryStamp?.RootGeneration, updated.InventoryStamp?.RootGeneration);
        Assert.Equal("winui-full-scan", updated.ScanMetrics?.InventorySource);
        TryDelete(root);
    }

    [Fact]
    public async Task RemoveRepository_UpdatesSharedInventoryWithoutRescanning()
    {
        var root = UniquePhysicalRoot("remove-service-delta");
        var repository = new RepositoryDescriptor(
            Path.Combine(root, "Plugins", "RemoveMe"),
            "RemoveMe",
            "Plugins",
            "https://example.invalid/RemoveMe.git");
        Directory.CreateDirectory(repository.Path);
        var config = new LibraryConfig
        {
            LibraryRoot = root,
            Categories = ["Plugins"],
            Repositories =
            [
                new LibraryRepositoryConfig
                {
                    Name = repository.Name,
                    Path = repository.Path,
                    Category = repository.Category,
                    RemoteUrl = repository.RemoteUrl
                }
            ]
        };
        var store = new RecordingConfigStore(config);
        var scanner = new FakeInventoryScanner((loaded, _) => new RepositoryScanResult(
            new RepositoryInventory(loaded.LibraryRoot, [repository]),
            new RepositoryScanMetrics { RepositoriesFound = 1 }));
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var initial = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(coordinator.TryActivate(initial));
        var service = new CoreRepositoryManagementService(coordinator, store);

        var removed = await service.RemoveRepositoryAsync(root, repository, CancellationToken.None);
        var cached = await coordinator.GetCandidateAsync(
            store.Persisted,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        Assert.False(Directory.Exists(repository.Path));
        Assert.Empty(removed.Inventory.Repositories);
        Assert.Equal("winui-management-delta", removed.ScanMetrics?.InventorySource);
        Assert.Empty(cached.Inventory.Repositories);
        Assert.Equal(1, scanner.CallCount);
        TryDelete(root);
    }

    [Fact]
    public async Task GetCandidateAsync_RunsScannerOnWorkerThread_AndReusesFreshSnapshot()
    {
        var callerThread = Environment.CurrentManagedThreadId;
        var scannerThread = -1;
        var scanner = new FakeInventoryScanner((config, _) =>
        {
            scannerThread = Environment.CurrentManagedThreadId;
            return Result(config.LibraryRoot);
        });
        var watcherFactory = new FakeWatcherFactory();
        using var coordinator = CreateCoordinator(scanner, watcherFactory);

        var config = Config(TestRoot("worker"));
        var first = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        var second = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        Assert.NotEqual(callerThread, scannerThread);
        Assert.Equal(1, scanner.CallCount);
        Assert.Equal("winui-full-scan", first.Metrics.InventorySource);
        Assert.Equal("winui-memory-cache", second.Metrics.InventorySource);
        Assert.NotSame(first.Metrics, second.Metrics);
        Assert.Equal("winui-full-scan", coordinator.TryGetSnapshot(config.LibraryRoot)?.Metrics.InventorySource);
        Assert.Equal(RepositoryInventoryResolutionOutcome.ScanStarted, first.InventoryResolutionMetrics?.Outcome);
        Assert.Equal(RepositoryInventoryResolutionOutcome.CacheHit, second.InventoryResolutionMetrics?.Outcome);
    }

    [Fact]
    public async Task ConcurrentCallers_ClassifyTheStarterAndJoinerSeparately()
    {
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = new FakeInventoryScanner((config, _) =>
        {
            scanStarted.TrySetResult();
            releaseScan.Task.GetAwaiter().GetResult();
            return Result(config.LibraryRoot);
        });
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var config = Config(TestRoot("resolution-join"));

        var starterTask = coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        await scanStarted.Task;
        var joinerTask = coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        releaseScan.TrySetResult();

        var starter = await starterTask;
        var joiner = await joinerTask;

        Assert.Equal(1, scanner.CallCount);
        Assert.Equal(RepositoryInventoryResolutionOutcome.ScanStarted, starter.InventoryResolutionMetrics?.Outcome);
        Assert.Equal(RepositoryInventoryResolutionOutcome.JoinedInFlightScan, joiner.InventoryResolutionMetrics?.Outcome);
        Assert.Equal(1, joiner.InventoryResolutionMetrics?.CacheMissCount);
        Assert.Equal(1, joiner.InventoryResolutionMetrics?.JoinedInFlightScanCount);
    }

    [Fact]
    public async Task ConcurrentCallers_ShareOneScan_AndCallerCancellationDoesNotCancelIt()
    {
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scannerTokenCanceled = false;
        var scanner = new FakeInventoryScanner((config, cancellationToken) =>
        {
            scanStarted.TrySetResult();
            releaseScan.Task.GetAwaiter().GetResult();
            scannerTokenCanceled = cancellationToken.IsCancellationRequested;
            return Result(config.LibraryRoot);
        });
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        using var canceledCaller = new CancellationTokenSource();
        var config = Config(TestRoot("single-flight"));

        var first = coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            canceledCaller.Token);
        await scanStarted.Task;
        var second = coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        canceledCaller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        releaseScan.TrySetResult();
        var candidate = await second;

        Assert.Equal(config.LibraryRoot, candidate.Inventory.LibraryRoot);
        Assert.Equal(1, scanner.CallCount);
        Assert.False(scannerTokenCanceled);
    }

    [Fact]
    public async Task WatcherEventDuringScan_PreventsStalePublication_AndForcesReconciliation()
    {
        var watcherFactory = new FakeWatcherFactory();
        var scanNumber = 0;
        var scanner = new FakeInventoryScanner((config, _) =>
        {
            var currentScan = Interlocked.Increment(ref scanNumber);
            if (currentScan == 1)
            {
                watcherFactory.WatcherFor(config.LibraryRoot).Raise(new RepositoryWatcherChange(
                    RepositoryWatcherChangeKind.Created,
                    Path.Combine(config.LibraryRoot, "new-repository"),
                    IsDirectory: true));
            }

            return Result(config.LibraryRoot, $"repo-{currentScan}");
        });
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var config = Config(TestRoot("scan-race"));

        var candidate = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        Assert.Equal(2, scanner.CallCount);
        Assert.Equal("repo-2", Assert.Single(candidate.Inventory.Repositories).Name);
        Assert.Equal(RepositoryInventoryResolutionOutcome.ScanStarted, candidate.InventoryResolutionMetrics?.Outcome);
    }

    [Fact]
    public async Task DirtyRaceRetry_ReportsTheFinalCandidateProducingAttempt()
    {
        var watcherFactory = new FakeWatcherFactory();
        var firstScanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanNumber = 0;
        var scanner = new FakeInventoryScanner((config, _) =>
        {
            var currentScan = Interlocked.Increment(ref scanNumber);
            if (currentScan == 1)
            {
                firstScanStarted.TrySetResult();
                releaseFirstScan.Task.GetAwaiter().GetResult();
            }

            return Result(config.LibraryRoot, $"repo-{currentScan}");
        });
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        using var starterCancellation = new CancellationTokenSource();
        var root = TestRoot("dirty-race-resolution");
        var config = Config(root);

        var starter = coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            starterCancellation.Token);
        await firstScanStarted.Task;
        var joiner = coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        watcherFactory.WatcherFor(root).Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Created,
            Path.Combine(root, "new-repository"),
            IsDirectory: true));
        starterCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starter);

        releaseFirstScan.TrySetResult();
        var candidate = await joiner;

        Assert.Equal(2, scanner.CallCount);
        Assert.Equal("repo-2", Assert.Single(candidate.Inventory.Repositories).Name);
        Assert.Equal(RepositoryInventoryResolutionOutcome.ScanStarted, candidate.InventoryResolutionMetrics?.Outcome);
    }

    [Fact]
    public async Task CandidateActivation_PreservesPreviousRootUntilCommit_AndRejectsLateOldCandidate()
    {
        var watcherFactory = new FakeWatcherFactory();
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var rootA = TestRoot("root-a");
        var rootB = TestRoot("root-b");

        var candidateA = await coordinator.GetCandidateAsync(
            Config(rootA),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(coordinator.TryActivate(candidateA));
        var watcherA = watcherFactory.WatcherFor(rootA);

        var candidateB = await coordinator.GetCandidateAsync(
            Config(rootB),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        Assert.False(watcherA.IsDisposed);
        Assert.Equal(candidateA.Stamp, coordinator.ActiveStamp);
        Assert.True(coordinator.TryActivate(candidateB));
        Assert.True(watcherA.IsDisposed);
        Assert.Equal(candidateB.Stamp, coordinator.ActiveStamp);
        Assert.False(coordinator.TryActivate(candidateA));
    }

    [Fact]
    public async Task RecreatedRoot_AdvancesGenerationAndRejectsDiscardedCandidate()
    {
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var config = Config(TestRoot("recreated-generation"));

        var discarded = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        coordinator.DiscardCandidate(discarded);

        var current = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        Assert.NotEqual(discarded.Stamp.RootGeneration, current.Stamp.RootGeneration);
        Assert.False(coordinator.TryActivate(discarded));
        Assert.True(coordinator.TryActivate(current));
    }

    [Fact]
    public async Task InFlightOldRootScan_CompletingAfterNewRootActivation_RemainsRetired()
    {
        var watcherFactory = new FakeWatcherFactory();
        var rootA = TestRoot("in-flight-retired-a");
        var rootB = TestRoot("in-flight-retired-b");
        var rootAScanCount = 0;
        var rescanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRescan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = new FakeInventoryScanner((config, _) =>
        {
            if (string.Equals(
                Path.GetFullPath(config.LibraryRoot),
                Path.GetFullPath(rootA),
                StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref rootAScanCount) == 2)
            {
                rescanStarted.TrySetResult();
                releaseRescan.Task.GetAwaiter().GetResult();
                return Result(config.LibraryRoot, "late-a");
            }

            return Result(config.LibraryRoot);
        });
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var candidateA = await coordinator.GetCandidateAsync(
            Config(rootA),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(coordinator.TryActivate(candidateA));

        var lateRootA = coordinator.GetCandidateAsync(
            Config(rootA),
            RepositoryInventoryFreshness.ForceRescan,
            CancellationToken.None);
        await rescanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var candidateB = await coordinator.GetCandidateAsync(
            Config(rootB),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(coordinator.TryActivate(candidateB));
        Assert.True(watcherFactory.WatcherFor(rootA).IsDisposed);

        releaseRescan.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lateRootA);

        Assert.Equal(candidateB.Stamp, coordinator.ActiveStamp);
        Assert.Null(coordinator.TryGetSnapshot(rootA));
        Assert.False(coordinator.TryActivate(candidateA));
        Assert.Equal(3, scanner.CallCount);
    }

    [Fact]
    public async Task DiscardCandidate_KeepsActiveRootAndDisposesOnlyCandidateWatcher()
    {
        var watcherFactory = new FakeWatcherFactory();
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var active = await coordinator.GetCandidateAsync(
            Config(TestRoot("active")),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(coordinator.TryActivate(active));
        var candidate = await coordinator.GetCandidateAsync(
            Config(TestRoot("discard")),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        coordinator.DiscardCandidate(candidate);

        Assert.Equal(active.Stamp, coordinator.ActiveStamp);
        Assert.False(watcherFactory.WatcherFor(active.Inventory.LibraryRoot).IsDisposed);
        Assert.True(watcherFactory.WatcherFor(candidate.Inventory.LibraryRoot).IsDisposed);
    }

    [Fact]
    public async Task ForceRescan_MaximumAge_AndUnavailableWatcher_AllRequireFullScan()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-07-13T00:00:00Z"));
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using (var coordinator = CreateCoordinator(
            scanner,
            new FakeWatcherFactory(),
            time,
            TimeSpan.FromMinutes(5)))
        {
            var config = Config(TestRoot("freshness"));
            await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
            await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.ForceRescan, CancellationToken.None);
            time.Advance(TimeSpan.FromMinutes(6));
            await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
            Assert.Equal(3, scanner.CallCount);
        }

        var unavailableScanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var unavailableCoordinator = CreateCoordinator(
            unavailableScanner,
            new FakeWatcherFactory(watcherAvailable: false));
        var unavailableConfig = Config(TestRoot("unavailable"));
        await unavailableCoordinator.GetCandidateAsync(unavailableConfig, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        await unavailableCoordinator.GetCandidateAsync(unavailableConfig, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(2, unavailableScanner.CallCount);
    }

    [Fact]
    public async Task Watcher_DistinguishesRepositoryChurn_Metadata_AndTopology()
    {
        var watcherFactory = new FakeWatcherFactory();
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot, "repo"));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var root = TestRoot("watcher-classification");
        var config = Config(root);
        var first = await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        var repoPath = Assert.Single(first.Inventory.Repositories).Path;
        var watcher = watcherFactory.WatcherFor(root);

        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Changed,
            Path.Combine(repoPath, ".git", "objects", "pack", "pack.tmp")));
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(1, scanner.CallCount);

        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Changed,
            Path.Combine(repoPath, ".git", "config")));
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(2, scanner.CallCount);

        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Created,
            Path.Combine(root, "new-worktree", ".git")));
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(3, scanner.CallCount);

        watcher.Raise(new RepositoryWatcherChange(RepositoryWatcherChangeKind.Error, Path: null));
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(4, scanner.CallCount);
    }

    [Theory]
    [InlineData(nameof(RepositoryWatcherChangeKind.Created))]
    [InlineData(nameof(RepositoryWatcherChangeKind.Deleted))]
    [InlineData(nameof(RepositoryWatcherChangeKind.Renamed))]
    public async Task Watcher_InvalidatesKnownRepositoryGitPointerChanges(string kindName)
    {
        var kind = Enum.Parse<RepositoryWatcherChangeKind>(kindName);
        var watcherFactory = new FakeWatcherFactory();
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var root = TestRoot($"git-pointer-{kind}");
        var config = Config(root);
        var candidate = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        var repoPath = Assert.Single(candidate.Inventory.Repositories).Path;
        var gitPath = Path.Combine(repoPath, ".git");
        var watcher = watcherFactory.WatcherFor(root);
        var change = kind == RepositoryWatcherChangeKind.Renamed
            ? new RepositoryWatcherChange(kind, gitPath + ".replacement", gitPath, IsDirectory: false)
            : new RepositoryWatcherChange(kind, gitPath, IsDirectory: false);

        watcher.Raise(change);
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);

        Assert.Equal(2, scanner.CallCount);
    }

    [Theory]
    [InlineData("worktrees", nameof(RepositoryWatcherChangeKind.Created))]
    [InlineData("worktrees", nameof(RepositoryWatcherChangeKind.Deleted))]
    [InlineData("worktrees", nameof(RepositoryWatcherChangeKind.Renamed))]
    [InlineData("modules", nameof(RepositoryWatcherChangeKind.Created))]
    [InlineData("modules", nameof(RepositoryWatcherChangeKind.Deleted))]
    [InlineData("modules", nameof(RepositoryWatcherChangeKind.Renamed))]
    public async Task Watcher_InvalidatesKnownRepositoryAdministrativeTopologyChanges(
        string administrativeDirectory,
        string kindName)
    {
        var kind = Enum.Parse<RepositoryWatcherChangeKind>(kindName);
        var watcherFactory = new FakeWatcherFactory();
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var root = TestRoot($"git-admin-{administrativeDirectory}-{kind}");
        var config = Config(root);
        var candidate = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        var repoPath = Assert.Single(candidate.Inventory.Repositories).Path;
        var adminEntry = Path.Combine(repoPath, ".git", administrativeDirectory, "linked-entry");
        var watcher = watcherFactory.WatcherFor(root);
        var change = kind == RepositoryWatcherChangeKind.Renamed
            ? new RepositoryWatcherChange(kind, adminEntry + ".replacement", adminEntry, IsDirectory: true)
            : new RepositoryWatcherChange(kind, adminEntry, IsDirectory: true);

        watcher.Raise(change);
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);

        Assert.Equal(2, scanner.CallCount);
    }

    [Fact]
    public async Task WatcherError_RearmsAfterTransientRecreationFailure()
    {
        var watcherFactory = new FakeWatcherFactory();
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var root = TestRoot("watcher-error-recovery");
        var config = Config(root);
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        var firstWatcher = watcherFactory.WatcherFor(root);

        firstWatcher.Raise(new RepositoryWatcherChange(RepositoryWatcherChangeKind.Error, Path: null));
        watcherFactory.FailedCreationsRemaining = 1;
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.True(firstWatcher.IsDisposed);
        Assert.Equal(2, scanner.CallCount);
        Assert.Equal(2, watcherFactory.CreateAttempts);

        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(3, scanner.CallCount);
        Assert.Equal(3, watcherFactory.CreateAttempts);

        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(3, scanner.CallCount);
        Assert.Equal(3, watcherFactory.CreateAttempts);
    }

    [Fact]
    public async Task InitialWatcherCreationFailure_RearmsWithFullRescan()
    {
        var repositoryAppearedAfterInitialScan = false;
        var scanner = new FakeInventoryScanner((config, _) => repositoryAppearedAfterInitialScan
            ? Result(config.LibraryRoot, "appeared-during-watcher-outage")
            : EmptyResult(config.LibraryRoot));
        var watcherFactory = new FakeWatcherFactory { FailedCreationsRemaining = 1 };
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var root = TestRoot("initial-watcher-recovery");
        var config = Config(root);

        var initial = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.Empty(initial.Inventory.Repositories);

        repositoryAppearedAfterInitialScan = true;
        var recovered = await coordinator.GetCandidateAsync(
            config,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        Assert.Equal("appeared-during-watcher-outage", Assert.Single(recovered.Inventory.Repositories).Name);
        Assert.Equal(2, scanner.CallCount);
        Assert.Equal(2, watcherFactory.CreateAttempts);
    }

    [Fact]
    public async Task FileSystemWatcherAdapter_TranslatesCreatedFileEvent_AndStopsAfterDispose()
    {
        var root = UniquePhysicalRoot("filesystem-watcher-adapter");
        Directory.CreateDirectory(root);
        var createdPath = Path.Combine(root, "created.txt");
        var changeReceived = new TaskCompletionSource<RepositoryWatcherChange>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = FileSystemRepositoryInventoryWatcherFactory.Instance.TryCreate(
            root,
            change =>
            {
                if (change.Kind == RepositoryWatcherChangeKind.Created
                    && string.Equals(change.Path, createdPath, StringComparison.OrdinalIgnoreCase))
                {
                    changeReceived.TrySetResult(change);
                }
            });

        Assert.NotNull(watcher);
        try
        {
            watcher.Start();
            File.WriteAllText(createdPath, "created");

            var change = await changeReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(RepositoryWatcherChangeKind.Created, change.Kind);
            Assert.Equal(createdPath, change.Path, ignoreCase: true);
            Assert.False(change.IsDirectory);
        }
        finally
        {
            watcher.Dispose();
            TryDelete(root);
        }

        Assert.Throws<ObjectDisposedException>(watcher.Start);
    }

    [Fact]
    public void FileSystemWatcherFactory_ReturnsNull_WhenRootDoesNotExist()
    {
        var root = UniquePhysicalRoot("filesystem-watcher-missing");

        var watcher = FileSystemRepositoryInventoryWatcherFactory.Instance.TryCreate(root, _ => { });

        Assert.Null(watcher);
    }

    [Fact]
    public async Task ScanPolicyChange_InvalidatesSnapshot()
    {
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var root = TestRoot("policy");

        await coordinator.GetCandidateAsync(Config(root), RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        await coordinator.GetCandidateAsync(
            Config(root, excludedPaths: ["archive"]),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        Assert.Equal(2, scanner.CallCount);
    }

    [Fact]
    public async Task MutationDelta_CorrelatesExpectedEvents_ButUnrelatedEventRemainsDirty()
    {
        var watcherFactory = new FakeWatcherFactory();
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot, "existing"));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var root = TestRoot("mutation");
        var config = Config(root);
        var initial = await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.True(coordinator.TryActivate(initial));
        var addedPath = Path.Combine(root, "category", "added");
        var mutation = coordinator.BeginMutation(root, addedPath);
        var watcher = watcherFactory.WatcherFor(root);
        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Created,
            addedPath,
            IsDirectory: true));
        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Changed,
            LibraryConfigStore.GetDefaultConfigPath(root)));

        Assert.True(coordinator.TryApplyAddedRepository(
            mutation,
            new RepositoryDescriptor(addedPath, "added", "category", "https://example.invalid/added.git"),
            out var updated));
        Assert.Equal(2, updated!.Inventory.Repositories.Count);
        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Created,
            Path.Combine(addedPath, ".git"),
            IsDirectory: true));
        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Changed,
            LibraryConfigStore.GetDefaultConfigPath(root)));
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(1, scanner.CallCount);

        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Created,
            Path.Combine(root, "unrelated"),
            IsDirectory: true));
        await coordinator.GetCandidateAsync(config, RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(2, scanner.CallCount);
    }

    [Fact]
    public async Task RemoveMutationDelta_RemovesRepositoryAndCorrelatesWatcherEvents()
    {
        var watcherFactory = new FakeWatcherFactory();
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot, "removed"));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var root = UniquePhysicalRoot("remove-mutation");
        var initial = await coordinator.GetCandidateAsync(
            Config(root),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(coordinator.TryActivate(initial));
        var repositoryPath = Path.Combine(root, "removed");
        var mutation = coordinator.BeginMutation(root, repositoryPath);
        var watcher = watcherFactory.WatcherFor(root);

        Assert.True(coordinator.TryApplyRemovedRepository(mutation, repositoryPath, out var updated));
        Assert.Empty(updated!.Inventory.Repositories);
        Assert.Equal("winui-management-delta", updated.Metrics.InventorySource);

        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Deleted,
            repositoryPath,
            IsDirectory: true));
        var cached = await coordinator.GetCandidateAsync(
            Config(root),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);

        Assert.Empty(cached.Inventory.Repositories);
        Assert.Equal(1, scanner.CallCount);
        Assert.Equal(updated.Stamp, cached.Stamp);
        TryDelete(root);
    }

    [Fact]
    public async Task DuplicateAndOutOfOrderWatcherEvents_RefreshToOneCurrentSnapshotGeneration()
    {
        var watcherFactory = new FakeWatcherFactory();
        var scanNumber = 0;
        var scanner = new FakeInventoryScanner((config, _) =>
            Result(config.LibraryRoot, $"snapshot-{Interlocked.Increment(ref scanNumber)}"));
        using var coordinator = CreateCoordinator(scanner, watcherFactory);
        var root = UniquePhysicalRoot("watcher-event-order");
        var initial = await coordinator.GetCandidateAsync(
            Config(root),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(coordinator.TryActivate(initial));
        var watcher = watcherFactory.WatcherFor(root);
        var earlierPath = Path.Combine(root, "earlier-name");
        var laterPath = Path.Combine(root, "later-name");

        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Renamed,
            laterPath,
            earlierPath,
            IsDirectory: true));
        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Created,
            laterPath,
            IsDirectory: true));
        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Deleted,
            earlierPath,
            IsDirectory: true));
        watcher.Raise(new RepositoryWatcherChange(
            RepositoryWatcherChangeKind.Created,
            laterPath,
            IsDirectory: true));

        var refreshed = await coordinator.GetCandidateAsync(
            Config(root),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(coordinator.TryActivate(refreshed));

        Assert.Equal(2, scanner.CallCount);
        Assert.Equal("snapshot-2", Assert.Single(refreshed.Inventory.Repositories).Name);
        Assert.Equal(initial.Stamp.RootGeneration, refreshed.Stamp.RootGeneration);
        Assert.True(refreshed.Stamp.SnapshotGeneration > initial.Stamp.SnapshotGeneration);
        Assert.Equal(refreshed.Stamp, coordinator.ActiveStamp);
        TryDelete(root);
    }

    [Fact]
    public async Task DeltaFailure_MarksOperationRootDirty_WithoutChangingOtherActiveRoot()
    {
        var scanner = new FakeInventoryScanner((config, _) => Result(config.LibraryRoot));
        using var coordinator = CreateCoordinator(scanner, new FakeWatcherFactory());
        var rootA = TestRoot("delta-a");
        var rootB = TestRoot("delta-b");
        var candidateA = await coordinator.GetCandidateAsync(Config(rootA), RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.True(coordinator.TryActivate(candidateA));
        var mutationA = coordinator.BeginMutation(rootA, Path.Combine(rootA, "added"));
        var candidateB = await coordinator.GetCandidateAsync(Config(rootB), RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.True(coordinator.TryActivate(candidateB));

        Assert.False(coordinator.TryApplyAddedRepository(
            mutationA,
            new RepositoryDescriptor(Path.Combine(rootA, "added"), "added", string.Empty, null),
            out _));

        Assert.Equal(candidateB.Stamp, coordinator.ActiveStamp);
        await coordinator.GetCandidateAsync(Config(rootB), RepositoryInventoryFreshness.PreferFresh, CancellationToken.None);
        Assert.Equal(2, scanner.CallCount);
    }

    [Fact]
    public async Task Dispose_CancelsSharedScanAndDisposesWatcher()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = new FakeInventoryScanner((config, cancellationToken) =>
        {
            started.TrySetResult();
            cancellationToken.WaitHandle.WaitOne();
            cancellationToken.ThrowIfCancellationRequested();
            return Result(config.LibraryRoot);
        });
        var watchers = new FakeWatcherFactory();
        var coordinator = CreateCoordinator(scanner, watchers);
        var root = TestRoot("dispose");
        var scan = coordinator.GetCandidateAsync(
            Config(root),
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        await started.Task;

        coordinator.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        Assert.True(watchers.WatcherFor(root).IsDisposed);
    }

    private static RepositoryInventoryCoordinator CreateCoordinator(
        IRepositoryInventoryScanner scanner,
        IRepositoryInventoryWatcherFactory watcherFactory,
        TimeProvider? timeProvider = null,
        TimeSpan? maximumAge = null)
    {
        return new RepositoryInventoryCoordinator(
            scanner,
            watcherFactory,
            timeProvider ?? TimeProvider.System,
            maximumAge ?? TimeSpan.FromMinutes(5));
    }

    private static LibraryConfig Config(string root, IReadOnlyList<string>? excludedPaths = null)
    {
        return new LibraryConfig
        {
            LibraryRoot = Path.GetFullPath(root),
            ExcludedPaths = excludedPaths?.ToList() ?? []
        };
    }

    private static RepositoryScanResult Result(string root, string repositoryName = "repo")
    {
        var repoPath = Path.Combine(root, repositoryName);
        return new RepositoryScanResult(
            new RepositoryInventory(
                Path.GetFullPath(root),
                [new RepositoryDescriptor(repoPath, repositoryName, string.Empty, null)]),
            new RepositoryScanMetrics { RepositoriesFound = 1 });
    }

    private static RepositoryScanResult EmptyResult(string root)
    {
        return new RepositoryScanResult(
            new RepositoryInventory(Path.GetFullPath(root), []),
            new RepositoryScanMetrics());
    }

    private static string TestRoot(string name)
    {
        return Path.Combine(Path.GetTempPath(), "MyGitPuller.Inventory.Tests", name);
    }

    private static string UniquePhysicalRoot(string name)
    {
        return Path.Combine(
            Path.GetTempPath(),
            "MyGitPuller.Inventory.Tests",
            $"{name}-{Guid.NewGuid():N}");
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start git.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {stdout} {stderr}");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class RecordingConfigStore : IRepositoryManagementConfigStore
    {
        public RecordingConfigStore(LibraryConfig config)
        {
            Persisted = Clone(config);
        }

        public LibraryConfig Persisted { get; private set; }
        public int LoadCount { get; private set; }
        public int SaveCount { get; private set; }
        public Func<LibraryConfig, LibraryConfig>? NormalizeOnSave { get; init; }

        public Task<LibraryConfig> LoadAsync(string libraryRoot, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LoadCount++;
            return Task.FromResult(Clone(Persisted));
        }

        public Task<LibraryConfig> SaveAsync(LibraryConfig config, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SaveCount++;
            var saved = Clone(config);
            Persisted = NormalizeOnSave?.Invoke(saved) ?? saved;
            return Task.FromResult(Clone(Persisted));
        }

        private static LibraryConfig Clone(LibraryConfig config)
        {
            return new LibraryConfig
            {
                LibraryRoot = config.LibraryRoot,
                Categories = [.. config.Categories],
                Repositories = config.Repositories.Select(repository => new LibraryRepositoryConfig
                {
                    Name = repository.Name,
                    Path = repository.Path,
                    Category = repository.Category,
                    RemoteUrl = repository.RemoteUrl
                }).ToList(),
                RemovedRepositories = config.RemovedRepositories.Select(removed => new RemovedRepositoryRecord
                {
                    Name = removed.Name,
                    OriginalPath = removed.OriginalPath,
                    RemovedPath = removed.RemovedPath,
                    Category = removed.Category,
                    RemoteUrl = removed.RemoteUrl,
                    RemovedAt = removed.RemovedAt
                }).ToList(),
                ExcludedPaths = [.. config.ExcludedPaths],
                DefaultOptions = config.DefaultOptions
            };
        }
    }

    private sealed class FakeInventoryScanner : IRepositoryInventoryScanner
    {
        private readonly Func<LibraryConfig, CancellationToken, RepositoryScanResult> scan;
        private int callCount;

        public FakeInventoryScanner(Func<LibraryConfig, CancellationToken, RepositoryScanResult> scan)
        {
            this.scan = scan;
        }

        public int CallCount => Volatile.Read(ref callCount);

        public RepositoryScanResult Scan(LibraryConfig config, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref callCount);
            return scan(config, cancellationToken);
        }
    }

    private sealed class FakeWatcherFactory : IRepositoryInventoryWatcherFactory
    {
        private readonly bool watcherAvailable;
        private readonly Dictionary<string, FakeWatcher> watchers = new(StringComparer.OrdinalIgnoreCase);

        public FakeWatcherFactory(bool watcherAvailable = true)
        {
            this.watcherAvailable = watcherAvailable;
        }

        public int FailedCreationsRemaining { get; set; }
        public int CreateAttempts { get; private set; }

        public IRepositoryInventoryWatcher? TryCreate(
            string libraryRoot,
            Action<RepositoryWatcherChange> onChanged)
        {
            CreateAttempts++;
            if (!watcherAvailable || FailedCreationsRemaining > 0)
            {
                if (FailedCreationsRemaining > 0)
                {
                    FailedCreationsRemaining--;
                }

                return null;
            }

            var watcher = new FakeWatcher(onChanged);
            watchers[Path.GetFullPath(libraryRoot)] = watcher;
            return watcher;
        }

        public FakeWatcher WatcherFor(string libraryRoot)
        {
            return watchers[Path.GetFullPath(libraryRoot)];
        }
    }

    private sealed class FakeWatcher : IRepositoryInventoryWatcher
    {
        private readonly Action<RepositoryWatcherChange> onChanged;

        public FakeWatcher(Action<RepositoryWatcherChange> onChanged)
        {
            this.onChanged = onChanged;
        }

        public bool IsStarted { get; private set; }
        public bool IsDisposed { get; private set; }

        public void Start()
        {
            IsStarted = true;
        }

        public void Raise(RepositoryWatcherChange change)
        {
            Assert.True(IsStarted);
            Assert.False(IsDisposed);
            onChanged(change);
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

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

        public void Advance(TimeSpan elapsed)
        {
            utcNow += elapsed;
        }
    }
}
