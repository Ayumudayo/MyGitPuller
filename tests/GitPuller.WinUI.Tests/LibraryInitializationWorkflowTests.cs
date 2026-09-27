using GitPuller;
using GitPuller_WinUI.Services;
using GitPuller_WinUI.ViewModels;

namespace GitPuller.WinUI.Tests;

public sealed class LibraryInitializationWorkflowTests
{
    [Fact]
    public async Task InitializeAsync_LoadsSavedRootAndRestoresPreparedRunStateInOrder()
    {
        var defaultRoot = TestPath("default");
        var savedRoot = TestPath("saved");
        var recentRoot = TestPath("recent");
        var events = new List<string>();
        var candidate = CreateLoadResult(savedRoot);
        var library = new FakeLibraryInitializationService(events, candidate);
        var settings = new FakeSettingsService(
            events,
            new AppSettings(savedRoot, [recentRoot, savedRoot, recentRoot]));
        var preparedRunState = new PreparedRunState(
            new PersistedRunState { LibraryRoot = savedRoot, Status = PersistedRunStatus.Completed },
            [],
            new PersistedRunState { LibraryRoot = savedRoot, Status = PersistedRunStatus.Interrupted });
        var runState = new FakeRunStateService(events) { PreparedRunState = preparedRunState };
        var host = new FakeHost(events, defaultRoot);
        var workflow = CreateWorkflow(library, settings, runState, host);

        await workflow.InitializeAsync();

        Assert.Equal(
            ["begin", "load-settings", "apply-settings", "load-library", "activate", "load-run-state", "persist-interrupted", "apply-library", "apply-run-state", "end"],
            events);
        Assert.Equal(savedRoot, host.LibraryRoot);
        Assert.Equal([savedRoot, recentRoot], host.RecentLibraryRoots);
        Assert.Same(candidate, host.AppliedLoadResult);
        Assert.Same(preparedRunState, host.AppliedRunState);
        Assert.Same(preparedRunState.InterruptedState, runState.PersistedInterruptedState);
        Assert.False(host.IsRunning);
        Assert.Empty(host.Errors);
    }

    [Fact]
    public async Task InitializeAsync_WhenActivationChanges_ForceRescansAndDiscardsOnlyStaleCandidate()
    {
        var root = TestPath("activation-race");
        var events = new List<string>();
        var staleCandidate = CreateLoadResult(root);
        var activeCandidate = CreateLoadResult(root);
        var library = new FakeLibraryInitializationService(events, staleCandidate, activeCandidate)
        {
            ActivationResults = [false, true]
        };
        var host = new FakeHost(events, root);
        var workflow = CreateWorkflow(library, appSettingsService: null, new FakeRunStateService(events), host);

        await workflow.InitializeAsync();

        Assert.Equal([root, root], library.LoadedRoots.Select(load => load.Root));
        Assert.Null(library.LoadedRoots[0].Freshness);
        Assert.Equal(RepositoryInventoryFreshness.ForceRescan, library.LoadedRoots[1].Freshness);
        Assert.Equal([staleCandidate], library.DiscardedCandidates);
        Assert.Same(activeCandidate, host.AppliedLoadResult);
        Assert.Equal(2, library.ActivationCalls);
        Assert.False(host.IsRunning);
    }

    [Fact]
    public async Task InitializeAsync_WhenInitialLoadFails_CanBeRetried()
    {
        var root = TestPath("retry-after-failure");
        var events = new List<string>();
        var candidate = CreateLoadResult(root);
        var library = new FakeLibraryInitializationService(events, candidate)
        {
            BeforeLoad = call =>
            {
                if (call == 1)
                {
                    throw new IOException("initial inventory failed");
                }
            }
        };
        var host = new FakeHost(events, root);
        var workflow = CreateWorkflow(library, appSettingsService: null, new FakeRunStateService(events), host);

        await workflow.InitializeAsync();

        Assert.Equal("initial inventory failed", Assert.Single(host.Errors));
        Assert.False(host.IsRunning);
        Assert.Null(host.AppliedLoadResult);

        await workflow.InitializeAsync();

        Assert.Equal(2, library.LoadedRoots.Count);
        Assert.Same(candidate, host.AppliedLoadResult);
        Assert.Equal(2, events.Count(item => item == "begin"));
        Assert.Equal(2, events.Count(item => item == "end"));
        Assert.Single(host.Errors);
        Assert.False(host.IsRunning);
    }

    [Fact]
    public async Task InitializeAsync_WhenCanceled_ReportsExistingCancellationTextAndClearsBusyState()
    {
        var root = TestPath("canceled-initialization");
        var events = new List<string>();
        var library = new FakeLibraryInitializationService(events, CreateLoadResult(root))
        {
            BeforeLoad = _ => throw new OperationCanceledException()
        };
        var host = new FakeHost(events, root);
        var workflow = CreateWorkflow(library, appSettingsService: null, new FakeRunStateService(events), host);

        await workflow.InitializeAsync();

        Assert.Equal("Library scan was canceled.", Assert.Single(host.Errors));
        Assert.False(host.IsRunning);
        Assert.Equal(1, events.Count(item => item == "begin"));
        Assert.Equal(1, events.Count(item => item == "end"));
    }

    [Fact]
    public async Task InitializeAsync_WhileFirstInitializationIsAwaitingSettingsDoesNotStartAnotherLoad()
    {
        var root = TestPath("concurrent-initialization");
        var events = new List<string>();
        var pendingSettingsLoad = new TaskCompletionSource<AppSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new FakeSettingsService(events, new AppSettings(root, [root]))
        {
            PendingLoad = pendingSettingsLoad
        };
        var library = new FakeLibraryInitializationService(events, CreateLoadResult(root));
        var host = new FakeHost(events, root);
        var workflow = CreateWorkflow(library, settings, new FakeRunStateService(events), host);

        var firstInitialization = workflow.InitializeAsync();
        Assert.True(host.IsRunning);
        await workflow.InitializeAsync();
        Assert.Empty(library.LoadedRoots);
        Assert.Equal(1, events.Count(item => item == "begin"));

        pendingSettingsLoad.SetResult(new AppSettings(root, [root]));
        await firstInitialization;

        Assert.Single(library.LoadedRoots);
        Assert.Equal(1, events.Count(item => item == "begin"));
        Assert.Equal(1, events.Count(item => item == "end"));
        Assert.False(host.IsRunning);
    }

    [Fact]
    public async Task InitializeAsync_AfterSuccessDoesNotLoadTheLibraryAgain()
    {
        var root = TestPath("one-time-initialization");
        var events = new List<string>();
        var library = new FakeLibraryInitializationService(events, CreateLoadResult(root));
        var host = new FakeHost(events, root);
        var workflow = CreateWorkflow(library, appSettingsService: null, new FakeRunStateService(events), host);

        await workflow.InitializeAsync();
        await workflow.InitializeAsync();

        Assert.Single(library.LoadedRoots);
        Assert.Equal(1, events.Count(item => item == "begin"));
        Assert.Equal(1, events.Count(item => item == "end"));
        Assert.False(host.IsRunning);
    }

    [Fact]
    public async Task LoadLibraryForCurrentRootAsync_UsesSharedActivationPathAndAppliesRunRefresh()
    {
        var root = TestPath("run-refresh");
        var events = new List<string>();
        var candidate = CreateLoadResult(root);
        var library = new FakeLibraryInitializationService(events, candidate);
        var host = new FakeHost(events, root);
        var workflow = CreateWorkflow(library, appSettingsService: null, new FakeRunStateService(events), host);

        var result = await workflow.LoadLibraryForCurrentRootAsync(resetResults: true, CancellationToken.None);

        Assert.Same(candidate, result);
        Assert.Same(candidate, host.AppliedLoadResult);
        Assert.Equal((true, true), host.LastLoadApplication);
        Assert.Equal(["load-library", "activate", "apply-library"], events);
    }

    private static LibraryInitializationWorkflow CreateWorkflow(
        ILibraryInitializationService library,
        IAppSettingsService? appSettingsService,
        ILibraryInitializationRunStateService runState,
        ILibraryInitializationWorkflowHost host) =>
        new(library, appSettingsService, runState, host);

    private static string TestPath(string name) => Path.GetFullPath(Path.Combine(
        Path.GetTempPath(),
        "MyGitPuller",
        "LibraryInitializationWorkflowTests",
        name));

    private static GitPullerLibraryLoadResult CreateLoadResult(string root) => new(
        root,
        new GitPullerOptions(),
        new RepositoryInventory(root, []),
        [],
        []);

    private sealed class FakeLibraryInitializationService(
        List<string> events,
        params GitPullerLibraryLoadResult[] candidates) : ILibraryInitializationService
    {
        private readonly Queue<GitPullerLibraryLoadResult> candidateQueue = new(candidates);

        public List<(string Root, RepositoryInventoryFreshness? Freshness)> LoadedRoots { get; } = [];
        public List<GitPullerLibraryLoadResult> DiscardedCandidates { get; } = [];
        public List<bool> ActivationResults { get; init; } = [];
        public Action<int>? BeforeLoad { get; init; }
        public int ActivationCalls { get; private set; }

        public Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
            string libraryRoot,
            CancellationToken cancellationToken)
        {
            events.Add("load-library");
            LoadedRoots.Add((libraryRoot, null));
            BeforeLoad?.Invoke(LoadedRoots.Count);
            return Task.FromResult(candidateQueue.Dequeue());
        }

        public Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
            string libraryRoot,
            RepositoryInventoryFreshness freshness,
            CancellationToken cancellationToken)
        {
            events.Add("load-library");
            LoadedRoots.Add((libraryRoot, freshness));
            BeforeLoad?.Invoke(LoadedRoots.Count);
            return Task.FromResult(candidateQueue.Dequeue());
        }

        public bool TryActivateLibrary(GitPullerLibraryLoadResult loadResult)
        {
            events.Add("activate");
            var call = ActivationCalls++;
            return call < ActivationResults.Count ? ActivationResults[call] : true;
        }

        public void DiscardLibraryCandidate(GitPullerLibraryLoadResult loadResult) =>
            DiscardedCandidates.Add(loadResult);
    }

    private sealed class FakeSettingsService(List<string> events, AppSettings settings) : IAppSettingsService
    {
        public TaskCompletionSource<AppSettings>? PendingLoad { get; init; }

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken)
        {
            events.Add("load-settings");
            return PendingLoad?.Task ?? Task.FromResult(settings);
        }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class FakeRunStateService(List<string> events) : ILibraryInitializationRunStateService
    {
        public PreparedRunState? PreparedRunState { get; init; }
        public PersistedRunState? PersistedInterruptedState { get; private set; }

        public Task<PreparedRunState?> LoadPersistedRunStateAsync(
            string libraryRoot,
            CancellationToken cancellationToken)
        {
            events.Add("load-run-state");
            return Task.FromResult(PreparedRunState);
        }

        public Task PersistInterruptedRunStateAsync(
            PreparedRunState? preparedRunState,
            CancellationToken cancellationToken)
        {
            events.Add("persist-interrupted");
            PersistedInterruptedState = preparedRunState?.InterruptedState;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHost(List<string> events, string libraryRoot) : ILibraryInitializationWorkflowHost
    {
        public string LibraryRoot { get; private set; } = libraryRoot;
        public bool IsRunning { get; private set; }
        public IReadOnlyList<string> RecentLibraryRoots { get; private set; } = [];
        public GitPullerLibraryLoadResult? AppliedLoadResult { get; private set; }
        public PreparedRunState? AppliedRunState { get; private set; }
        public List<string> Errors { get; } = [];
        public (bool ResetResults, bool RefreshNavigation)? LastLoadApplication { get; private set; }

        public void BeginInitialization()
        {
            events.Add("begin");
            IsRunning = true;
        }

        public void ApplyAppSettings(string selectedRoot, IReadOnlyList<string> recentRoots)
        {
            events.Add("apply-settings");
            LibraryRoot = selectedRoot;
            RecentLibraryRoots = recentRoots;
        }

        public void ReplaceRecentLibraryRoots(IEnumerable<string> roots)
        {
            events.Add("replace-recent-roots");
            RecentLibraryRoots = roots.ToArray();
        }

        public void ApplyLibraryLoadResult(
            GitPullerLibraryLoadResult loadResult,
            bool resetResults,
            bool refreshNavigation)
        {
            events.Add("apply-library");
            AppliedLoadResult = loadResult;
            LastLoadApplication = (resetResults, refreshNavigation);
        }

        public bool ApplyPersistedRunState(
            GitPullerLibraryLoadResult loadResult,
            PreparedRunState? persistedRunState)
        {
            events.Add("apply-run-state");
            AppliedRunState = persistedRunState;
            return persistedRunState is not null;
        }

        public void SetRunProgress(int completedRepositories, int totalRepositories, string message) =>
            events.Add("set-run-progress");

        public void SetInitializationError(string message) => Errors.Add(message);

        public void EndInitialization()
        {
            events.Add("end");
            IsRunning = false;
        }
    }
}
