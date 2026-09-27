using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.ViewModels;

/// <summary>
/// Coordinates the transactional transition from one repository library root to another.
/// UI-facing state changes are delegated to a small host so the activation sequence can be
/// tested independently of the shell view model.
/// </summary>
internal sealed class LibraryRootActivationWorkflow
{
    private readonly ILibraryRootActivationService? libraryService;
    private readonly IAppSettingsService? appSettingsService;
    private readonly ILibraryRootActivationWorkflowHost host;

    public LibraryRootActivationWorkflow(
        ILibraryRootActivationService? libraryService,
        IAppSettingsService? appSettingsService,
        ILibraryRootActivationWorkflowHost host)
    {
        this.libraryService = libraryService;
        this.appSettingsService = appSettingsService;
        this.host = host;
    }

    public async Task ChangeLibraryRootAsync(
        string newRoot,
        CancellationToken cancellationToken = default)
    {
        if (!host.CanChangeLibraryRoot || libraryService is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(newRoot))
        {
            host.SetLibraryRootChangeError("Library root is required.");
            return;
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = Path.GetFullPath(newRoot.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            host.SetLibraryRootChangeError(ex.Message);
            return;
        }

        host.BeginLibraryRootChange();

        var previousRecentRoots = host.RecentLibraryRoots.ToArray();
        var previousSettings = JsonAppSettingsService.Normalize(new AppSettings(
            host.LibraryRoot,
            previousRecentRoots));
        GitPullerLibraryLoadResult? candidate = null;
        PreparedRunState? persistedRunState = null;
        var activated = false;
        var candidateSettingsPersisted = false;

        try
        {
            candidate = await libraryService.LoadLibraryAsync(normalizedRoot, cancellationToken);
            var candidateSettings = JsonAppSettingsService.Normalize(new AppSettings(
                candidate.LibraryRoot,
                CreateRecentLibraryRootList(candidate.LibraryRoot, previousRecentRoots)));
            persistedRunState = await host.LoadPersistedRunStateAsync(candidate.LibraryRoot, cancellationToken);
            await host.PersistInterruptedRunStateAsync(persistedRunState, cancellationToken);
            if (appSettingsService is not null)
            {
                await appSettingsService.SaveAsync(candidateSettings, cancellationToken);
                candidateSettingsPersisted = true;
            }

            if (!libraryService.TryActivateLibrary(candidate))
            {
                libraryService.DiscardLibraryCandidate(candidate);
                candidate = await libraryService.LoadLibraryAsync(
                    normalizedRoot,
                    RepositoryInventoryFreshness.ForceRescan,
                    cancellationToken);
                if (!libraryService.TryActivateLibrary(candidate))
                {
                    throw new InvalidOperationException("The selected library changed while it was being activated. Try again.");
                }
            }

            // Activation is the transaction's commit point. Keep the UI-state application
            // synchronous after it so cancellation cannot leave service and shell on different roots.
            activated = true;
            host.ApplyActivatedLibrary(candidate, candidateSettings, persistedRunState);
        }
        catch (OperationCanceledException)
        {
            if (candidateSettingsPersisted && !activated)
            {
                await RestoreAppSettingsAfterFailedActivationAsync(previousSettings);
                host.ReplaceRecentLibraryRoots(previousRecentRoots);
            }

            host.SetLibraryRootChangeError("Library root change was canceled.");
        }
        catch (Exception ex)
        {
            if (candidateSettingsPersisted && !activated)
            {
                await RestoreAppSettingsAfterFailedActivationAsync(previousSettings);
                host.ReplaceRecentLibraryRoots(previousRecentRoots);
            }

            host.SetLibraryRootChangeError(ex.Message);
        }
        finally
        {
            if (!activated && candidate is not null)
            {
                libraryService.DiscardLibraryCandidate(candidate);
            }

            host.EndLibraryRootChange();
        }
    }

    internal static IReadOnlyList<string> CreateRecentLibraryRootList(params string?[] roots) =>
        CreateRecentLibraryRootList(roots.AsEnumerable());

    internal static IReadOnlyList<string> CreateRecentLibraryRootList(
        string? selectedRoot,
        IEnumerable<string> roots) =>
        CreateRecentLibraryRootList([selectedRoot, .. roots]);

    private static IReadOnlyList<string> CreateRecentLibraryRootList(IEnumerable<string?> roots)
    {
        var recentRoots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string normalizedRoot;
            try
            {
                normalizedRoot = Path.GetFullPath(root.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (seen.Add(normalizedRoot))
            {
                recentRoots.Add(normalizedRoot);
            }
        }

        return recentRoots;
    }

    private async Task RestoreAppSettingsAfterFailedActivationAsync(AppSettings previousSettings)
    {
        if (appSettingsService is null)
        {
            return;
        }

        try
        {
            await appSettingsService
                .SaveAsync(previousSettings, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            // Preserve the original activation failure; compensation is best effort.
        }
    }
}

/// <summary>
/// Narrow service surface used by root activation, excluding unrelated sync and retry operations.
/// </summary>
internal interface ILibraryRootActivationService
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

/// <summary>
/// Binding-facing and run-state operations needed by the activation transaction.
/// </summary>
internal interface ILibraryRootActivationWorkflowHost
{
    bool CanChangeLibraryRoot { get; }
    string LibraryRoot { get; }
    IReadOnlyList<string> RecentLibraryRoots { get; }

    void BeginLibraryRootChange();

    Task<PreparedRunState?> LoadPersistedRunStateAsync(
        string libraryRoot,
        CancellationToken cancellationToken);

    Task PersistInterruptedRunStateAsync(
        PreparedRunState? preparedRunState,
        CancellationToken cancellationToken);

    void ApplyActivatedLibrary(
        GitPullerLibraryLoadResult loadResult,
        AppSettings settings,
        PreparedRunState? persistedRunState);

    void ReplaceRecentLibraryRoots(IEnumerable<string> roots);
    void SetLibraryRootChangeError(string message);
    void EndLibraryRootChange();
}

/// <summary>
/// Adapts the broader sync service to the root-activation-only contract.
/// </summary>
internal sealed class GitPullerLibraryRootActivationService(IGitPullerSyncService syncService)
    : ILibraryRootActivationService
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
