using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.ViewModels;

/// <summary>
/// Builds the application's production services and their shared lifetime.
/// </summary>
internal static class MainShellCompositionRoot
{
    public static MainShellViewModel CreateDefault(IViewModelDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);

        var appSettingsService = new JsonAppSettingsService();
        var runStateStore = new JsonRunStateStore();
        var configStore = new LibraryConfigStore();
        var inventoryCoordinator = new RepositoryInventoryCoordinator();
        var syncService = new CoreGitPullerSyncService(
            configStore: configStore,
            inventoryCoordinator: inventoryCoordinator);
        var repositoryManagementService = new CoreRepositoryManagementService(
            configStore: configStore,
            inventoryCoordinator: inventoryCoordinator);

        return new MainShellViewModel(
            syncService.GetDefaultLibraryRoot(),
            syncService,
            dispatcher,
            repositoryManagementService,
            new WinUiFileSystemLauncher(),
            appSettingsService,
            runStateStore,
            ownedLifetime: inventoryCoordinator);
    }
}
