using GitPuller;
using GitPuller_WinUI.Services;
using GitPuller_WinUI.ViewModels;

namespace GitPuller.WinUI.Tests;

public sealed class LibraryRootActivationWorkflowTests
{
    [Fact]
    public async Task ChangeLibraryRootAsync_NormalizesAndCommitsOnlyAfterActivation()
    {
        var previousRoot = TestPath("previous");
        var requestedRoot = Path.Combine(TestPath("new"), ".", "child", "..");
        var normalizedRoot = Path.GetFullPath(requestedRoot.Trim());
        var events = new List<string>();
        var candidate = CreateLoadResult(normalizedRoot);
        var service = new FakeActivationService(events, candidate);
        var settings = new FakeSettingsService(events);
        var host = new FakeHost(events, previousRoot, [previousRoot]);
        var persistedRunState = new PreparedRunState(
            new PersistedRunState { LibraryRoot = normalizedRoot, Status = PersistedRunStatus.Running },
            [],
            new PersistedRunState { LibraryRoot = normalizedRoot, Status = PersistedRunStatus.Interrupted });
        host.PreparedRunState = persistedRunState;
        var workflow = new LibraryRootActivationWorkflow(service, settings, host);

        await workflow.ChangeLibraryRootAsync(requestedRoot);

        Assert.Equal(normalizedRoot, Assert.Single(service.LoadedRoots).Root);
        Assert.Equal(
            ["begin", "load", "load-run-state", "persist-interrupted", "save-settings", "activate", "apply", "end"],
            events);
        Assert.Same(candidate, host.AppliedLoadResult);
        Assert.Same(persistedRunState, host.AppliedRunState);
        Assert.Same(persistedRunState.InterruptedState, host.PersistedInterruptedState);
        Assert.Equal(normalizedRoot, host.LibraryRoot);
        Assert.Equal(normalizedRoot, settings.Settings?.SelectedLibraryRoot);
        Assert.Equal([normalizedRoot, previousRoot], settings.Settings?.RecentLibraryRoots);
        Assert.Empty(service.DiscardedCandidates);
        Assert.False(host.IsBusy);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_WhenActivationRaces_RescansAndCompensatesOnSecondFailure()
    {
        var previousRoot = TestPath("race-previous");
        var requestedRoot = TestPath("race-new");
        var events = new List<string>();
        var firstCandidate = CreateLoadResult(requestedRoot);
        var fallbackCandidate = CreateLoadResult(requestedRoot);
        var service = new FakeActivationService(events, firstCandidate, fallbackCandidate)
        {
            ActivationResult = false
        };
        using var cancellationTokenSource = new CancellationTokenSource();
        service.BeforeActivation = activationCall =>
        {
            if (activationCall == 2)
            {
                cancellationTokenSource.Cancel();
            }
        };
        var settings = new FakeSettingsService(events);
        var host = new FakeHost(events, previousRoot, [previousRoot]);
        var workflow = new LibraryRootActivationWorkflow(service, settings, host);

        await workflow.ChangeLibraryRootAsync(requestedRoot, cancellationTokenSource.Token);

        Assert.Equal(2, service.LoadedRoots.Count);
        Assert.Null(service.LoadedRoots[0].Freshness);
        Assert.Equal(RepositoryInventoryFreshness.ForceRescan, service.LoadedRoots[1].Freshness);
        Assert.Equal([firstCandidate, fallbackCandidate], service.DiscardedCandidates);
        Assert.Equal(2, settings.SaveCalls.Count);
        Assert.True(settings.SaveCalls[0].CancellationToken.CanBeCanceled);
        Assert.False(settings.SaveCalls[1].CancellationToken.CanBeCanceled);
        Assert.Equal(previousRoot, settings.Settings?.SelectedLibraryRoot);
        Assert.Equal([previousRoot], host.RecentLibraryRoots);
        Assert.Null(host.AppliedLoadResult);
        Assert.Contains("changed while it was being activated", host.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("replace-recent-roots", events[^2]);
        Assert.Equal("end", events[^1]);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_WhenSettingsSaveFails_DoesNotActivateOrReplaceShellState()
    {
        var previousRoot = TestPath("save-previous");
        var requestedRoot = TestPath("save-new");
        var events = new List<string>();
        var candidate = CreateLoadResult(requestedRoot);
        var service = new FakeActivationService(events, candidate);
        var settings = new FakeSettingsService(events) { ThrowOnSave = true };
        var host = new FakeHost(events, previousRoot, [previousRoot]);
        var workflow = new LibraryRootActivationWorkflow(service, settings, host);

        await workflow.ChangeLibraryRootAsync(requestedRoot);

        Assert.Equal(0, service.ActivationCalls);
        Assert.Equal([candidate], service.DiscardedCandidates);
        Assert.Equal([previousRoot], host.RecentLibraryRoots);
        Assert.Null(host.AppliedLoadResult);
        Assert.Contains("settings save failed", host.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal("end", events[^1]);
    }

    private static string TestPath(string name) => Path.Combine(Path.GetTempPath(), "MyGitPuller", name);

    private static GitPullerLibraryLoadResult CreateLoadResult(string root) => new(
        root,
        new GitPullerOptions(),
        new RepositoryInventory(root, []),
        [],
        []);

    private sealed class FakeActivationService(List<string> events, params GitPullerLibraryLoadResult[] candidates)
        : ILibraryRootActivationService
    {
        private readonly Queue<GitPullerLibraryLoadResult> candidateQueue = new(candidates);

        public List<(string Root, RepositoryInventoryFreshness? Freshness)> LoadedRoots { get; } = [];
        public List<GitPullerLibraryLoadResult> DiscardedCandidates { get; } = [];
        public int ActivationCalls { get; private set; }
        public bool ActivationResult { get; init; } = true;
        public Action<int>? BeforeActivation { get; set; }

        public Task<GitPullerLibraryLoadResult> LoadLibraryAsync(string libraryRoot, CancellationToken cancellationToken)
        {
            events.Add("load");
            LoadedRoots.Add((libraryRoot, null));
            return Task.FromResult(candidateQueue.Dequeue());
        }

        public Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
            string libraryRoot,
            RepositoryInventoryFreshness freshness,
            CancellationToken cancellationToken)
        {
            events.Add("load");
            LoadedRoots.Add((libraryRoot, freshness));
            return Task.FromResult(candidateQueue.Dequeue());
        }

        public bool TryActivateLibrary(GitPullerLibraryLoadResult loadResult)
        {
            events.Add("activate");
            ActivationCalls++;
            BeforeActivation?.Invoke(ActivationCalls);
            return ActivationResult;
        }

        public void DiscardLibraryCandidate(GitPullerLibraryLoadResult loadResult)
        {
            DiscardedCandidates.Add(loadResult);
        }
    }

    private sealed class FakeSettingsService(List<string> events) : IAppSettingsService
    {
        public AppSettings? Settings { get; private set; }
        public List<(AppSettings Settings, CancellationToken CancellationToken)> SaveCalls { get; } = [];
        public bool ThrowOnSave { get; init; }

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Settings ?? AppSettings.Empty);

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            events.Add("save-settings");
            SaveCalls.Add((settings, cancellationToken));
            if (ThrowOnSave && SaveCalls.Count == 1)
            {
                throw new IOException("settings save failed");
            }

            Settings = JsonAppSettingsService.Normalize(settings);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHost(
        List<string> events,
        string libraryRoot,
        IReadOnlyList<string> recentLibraryRoots) : ILibraryRootActivationWorkflowHost
    {
        public bool CanChangeLibraryRoot { get; init; } = true;
        public string LibraryRoot { get; private set; } = libraryRoot;
        public IReadOnlyList<string> RecentLibraryRoots { get; private set; } = recentLibraryRoots;
        public bool IsBusy { get; private set; }
        public string ErrorMessage { get; private set; } = string.Empty;
        public GitPullerLibraryLoadResult? AppliedLoadResult { get; private set; }
        public PreparedRunState? PreparedRunState { get; set; }
        public PreparedRunState? AppliedRunState { get; private set; }
        public PersistedRunState? PersistedInterruptedState { get; private set; }

        public void BeginLibraryRootChange()
        {
            events.Add("begin");
            IsBusy = true;
            ErrorMessage = string.Empty;
        }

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

        public void ApplyActivatedLibrary(
            GitPullerLibraryLoadResult loadResult,
            AppSettings settings,
            PreparedRunState? persistedRunState)
        {
            events.Add("apply");
            AppliedLoadResult = loadResult;
            AppliedRunState = persistedRunState;
            LibraryRoot = loadResult.LibraryRoot;
            RecentLibraryRoots = settings.RecentLibraryRoots;
        }

        public void ReplaceRecentLibraryRoots(IEnumerable<string> roots)
        {
            events.Add("replace-recent-roots");
            RecentLibraryRoots = roots.ToArray();
        }

        public void SetLibraryRootChangeError(string message) => ErrorMessage = message;

        public void EndLibraryRootChange()
        {
            events.Add("end");
            IsBusy = false;
        }
    }
}
