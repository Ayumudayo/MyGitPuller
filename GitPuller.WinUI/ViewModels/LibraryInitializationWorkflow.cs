using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.ViewModels;

/// <summary>
/// Owns the first library load and the library-load/activation path shared by startup and Run Sync.
/// Binding-facing result projection remains on the shell host.
/// </summary>
internal sealed class LibraryInitializationWorkflow
{
    private readonly ILibraryInitializationService? libraryService;
    private readonly IAppSettingsService? appSettingsService;
    private readonly ILibraryInitializationRunStateService runStateService;
    private readonly ILibraryInitializationWorkflowHost host;
    private bool hasInitialized;

    public LibraryInitializationWorkflow(
        ILibraryInitializationService? libraryService,
        IAppSettingsService? appSettingsService,
        ILibraryInitializationRunStateService runStateService,
        ILibraryInitializationWorkflowHost host)
    {
        this.libraryService = libraryService;
        this.appSettingsService = appSettingsService;
        this.runStateService = runStateService;
        this.host = host;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (hasInitialized || host.IsRunning || libraryService is null)
        {
            return;
        }

        host.BeginInitialization();
        try
        {
            await LoadAppSettingsAsync(cancellationToken);
            var loadResult = await LoadLibraryForCurrentRootAsync(
                resetResults: false,
                cancellationToken,
                applyLibraryResult: false);
            var persistedRunState = await runStateService.LoadPersistedRunStateAsync(
                loadResult.LibraryRoot,
                cancellationToken);
            await runStateService.PersistInterruptedRunStateAsync(persistedRunState, cancellationToken);

            host.ApplyLibraryLoadResult(
                loadResult,
                resetResults: false,
                refreshNavigation: persistedRunState is null);
            if (!host.ApplyPersistedRunState(loadResult, persistedRunState))
            {
                host.SetRunProgress(
                    0,
                    loadResult.Inventory.Repositories.Count,
                    loadResult.Inventory.Repositories.Count == 0
                        ? "No repositories found in the selected library root."
                        : $"Ready to run {loadResult.Inventory.Repositories.Count} repositories.");
            }

            hasInitialized = true;
        }
        catch (OperationCanceledException)
        {
            hasInitialized = false;
            host.SetInitializationError("Library scan was canceled.");
        }
        catch (Exception ex)
        {
            hasInitialized = false;
            host.SetInitializationError(ex.Message);
        }
        finally
        {
            host.EndInitialization();
        }
    }

    /// <summary>
    /// Loads and activates the current root. Run Sync uses this same path so initial loading and
    /// later refreshes keep the same ForceRescan fallback and candidate-discard behavior.
    /// </summary>
    public async Task<GitPullerLibraryLoadResult> LoadLibraryForCurrentRootAsync(
        bool resetResults,
        CancellationToken cancellationToken,
        bool applyLibraryResult = true)
    {
        var service = libraryService
            ?? throw new InvalidOperationException("Sync service is not configured.");
        var loadResult = await service.LoadLibraryAsync(host.LibraryRoot, cancellationToken);

        if (!service.TryActivateLibrary(loadResult))
        {
            service.DiscardLibraryCandidate(loadResult);
            loadResult = await service.LoadLibraryAsync(
                host.LibraryRoot,
                RepositoryInventoryFreshness.ForceRescan,
                cancellationToken);
            if (!service.TryActivateLibrary(loadResult))
            {
                service.DiscardLibraryCandidate(loadResult);
                throw new InvalidOperationException("The library changed while it was being loaded. Try again.");
            }
        }

        if (applyLibraryResult)
        {
            host.ApplyLibraryLoadResult(loadResult, resetResults, refreshNavigation: true);
        }

        return loadResult;
    }

    private async Task LoadAppSettingsAsync(CancellationToken cancellationToken)
    {
        if (appSettingsService is null)
        {
            host.ReplaceRecentLibraryRoots(LibraryRootActivationWorkflow.CreateRecentLibraryRootList(host.LibraryRoot));
            return;
        }

        var settings = await appSettingsService.LoadAsync(cancellationToken);
        var normalized = JsonAppSettingsService.Normalize(settings);
        var selectedRoot = string.IsNullOrWhiteSpace(normalized.SelectedLibraryRoot)
            ? host.LibraryRoot
            : normalized.SelectedLibraryRoot;

        host.ApplyAppSettings(
            selectedRoot,
            LibraryRootActivationWorkflow.CreateRecentLibraryRootList(
                selectedRoot,
                normalized.RecentLibraryRoots));
    }
}

internal interface ILibraryInitializationService
{
    Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
        string libraryRoot,
        CancellationToken cancellationToken);

    Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
        string libraryRoot,
        RepositoryInventoryFreshness freshness,
        CancellationToken cancellationToken);

    bool TryActivateLibrary(GitPullerLibraryLoadResult loadResult);

    void DiscardLibraryCandidate(GitPullerLibraryLoadResult loadResult);
}

internal interface ILibraryInitializationRunStateService
{
    Task<PreparedRunState?> LoadPersistedRunStateAsync(
        string libraryRoot,
        CancellationToken cancellationToken);

    Task PersistInterruptedRunStateAsync(
        PreparedRunState? preparedRunState,
        CancellationToken cancellationToken);
}

internal interface ILibraryInitializationWorkflowHost
{
    string LibraryRoot { get; }
    bool IsRunning { get; }

    void BeginInitialization();
    void ApplyAppSettings(string selectedRoot, IReadOnlyList<string> recentRoots);
    void ReplaceRecentLibraryRoots(IEnumerable<string> roots);
    void ApplyLibraryLoadResult(
        GitPullerLibraryLoadResult loadResult,
        bool resetResults,
        bool refreshNavigation);
    bool ApplyPersistedRunState(
        GitPullerLibraryLoadResult loadResult,
        PreparedRunState? persistedRunState);
    void SetRunProgress(int completedRepositories, int totalRepositories, string message);
    void SetInitializationError(string message);
    void EndInitialization();
}

internal sealed class GitPullerLibraryInitializationService(IGitPullerSyncService syncService)
    : ILibraryInitializationService
{
    public Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
        string libraryRoot,
        CancellationToken cancellationToken) =>
        syncService.LoadLibraryAsync(libraryRoot, cancellationToken);

    public Task<GitPullerLibraryLoadResult> LoadLibraryAsync(
        string libraryRoot,
        RepositoryInventoryFreshness freshness,
        CancellationToken cancellationToken) =>
        syncService.LoadLibraryAsync(libraryRoot, freshness, cancellationToken);

    public bool TryActivateLibrary(GitPullerLibraryLoadResult loadResult) =>
        syncService.TryActivateLibrary(loadResult);

    public void DiscardLibraryCandidate(GitPullerLibraryLoadResult loadResult) =>
        syncService.DiscardLibraryCandidate(loadResult);
}

internal sealed class RunWorkflowLibraryInitializationStateService(RunWorkflow runWorkflow)
    : ILibraryInitializationRunStateService
{
    public Task<PreparedRunState?> LoadPersistedRunStateAsync(
        string libraryRoot,
        CancellationToken cancellationToken) =>
        runWorkflow.LoadPersistedRunStateAsync(libraryRoot, cancellationToken);

    public Task PersistInterruptedRunStateAsync(
        PreparedRunState? preparedRunState,
        CancellationToken cancellationToken) =>
        runWorkflow.PersistInterruptedRunStateAsync(preparedRunState, cancellationToken);
}
