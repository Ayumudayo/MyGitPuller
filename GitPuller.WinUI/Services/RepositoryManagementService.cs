using GitPuller;

namespace GitPuller_WinUI.Services;

public interface IRepositoryManagementService
{
    RepositoryAddPreview PreviewAddRepository(RepositoryAddRequest request);

    Task<RepositoryAddWorkflowResult> CloneRepositoryAsync(
        RepositoryAddRequest request,
        GitPullerOptions options,
        CancellationToken cancellationToken);

    Task<GitPullerLibraryLoadResult> SaveDefaultOptionsAsync(
        string libraryRoot,
        GitPullerOptions options,
        CancellationToken cancellationToken);

    Task<GitPullerLibraryLoadResult> RemoveRepositoryAsync(
        string libraryRoot,
        RepositoryDescriptor repository,
        CancellationToken cancellationToken);

    Task<GitPullerLibraryLoadResult> RestoreRepositoryAsync(
        string libraryRoot,
        RemovedRepositoryRecord removedRepository,
        CancellationToken cancellationToken);

    Task<GitPullerLibraryLoadResult> RestoreRepositoryAsAsync(
        string libraryRoot,
        RemovedRepositoryRecord removedRepository,
        string category,
        string folderName,
        CancellationToken cancellationToken);

    Task<GitPullerLibraryLoadResult> PermanentlyDeleteRepositoryAsync(
        string libraryRoot,
        RemovedRepositoryRecord removedRepository,
        CancellationToken cancellationToken);
}

public sealed record RepositoryAddWorkflowResult(
    RepositoryAddResult CloneResult,
    GitPullerLibraryLoadResult? LibraryLoadResult)
{
    public bool Succeeded => CloneResult.Succeeded && LibraryLoadResult is not null;
}

public interface IRepositoryManagementConfigStore
{
    Task<LibraryConfig> LoadAsync(string libraryRoot, CancellationToken cancellationToken);

    Task<LibraryConfig> SaveAsync(LibraryConfig config, CancellationToken cancellationToken);
}

public interface IRemovedRepositoryDirectoryDeleter
{
    void Delete(string removedPath);
}

public sealed class CoreRepositoryManagementService : IRepositoryManagementService, IDisposable
{
    private const string RestoreValidationRemoteUrl = "https://example.invalid/restore.git";

    private readonly IRepositoryManagementConfigStore configStore;
    private readonly GitRepositoryScanner scanner;
    private readonly RepositoryCloneService cloneService;
    private readonly RepositoryRemovalService removalService;
    private readonly IRemovedRepositoryDirectoryDeleter removedRepositoryDirectoryDeleter;
    private readonly RepositoryInventoryCoordinator inventoryCoordinator;
    private RepositoryInventoryCoordinator? ownedInventoryCoordinator;

    public CoreRepositoryManagementService(
        RepositoryInventoryCoordinator inventoryCoordinator,
        LibraryConfigStore? configStore = null,
        GitRepositoryScanner? scanner = null,
        RepositoryCloneService? cloneService = null,
        RepositoryRemovalService? removalService = null,
        IRemovedRepositoryDirectoryDeleter? removedRepositoryDirectoryDeleter = null)
        : this(
            inventoryCoordinator,
            new LibraryConfigStoreAdapter(configStore ?? new LibraryConfigStore()),
            scanner,
            cloneService,
            removalService,
            removedRepositoryDirectoryDeleter)
    {
    }

    public CoreRepositoryManagementService(
        RepositoryInventoryCoordinator inventoryCoordinator,
        IRepositoryManagementConfigStore configStore,
        GitRepositoryScanner? scanner = null,
        RepositoryCloneService? cloneService = null,
        RepositoryRemovalService? removalService = null,
        IRemovedRepositoryDirectoryDeleter? removedRepositoryDirectoryDeleter = null)
    {
        this.configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        this.scanner = scanner ?? new GitRepositoryScanner();
        this.cloneService = cloneService ?? new RepositoryCloneService();
        this.removalService = removalService ?? new RepositoryRemovalService();
        this.removedRepositoryDirectoryDeleter = removedRepositoryDirectoryDeleter ?? RemovedRepositoryDirectoryDeleter.Instance;
        this.inventoryCoordinator = inventoryCoordinator
            ?? throw new ArgumentNullException(nameof(inventoryCoordinator));
    }

    /// <summary>
    /// Creates an isolated inventory owner for tests and samples that do not share state with sync.
    /// Production composition should pass the same coordinator to sync and repository management.
    /// </summary>
    internal static CoreRepositoryManagementService CreateIsolated(
        LibraryConfigStore? configStore = null,
        GitRepositoryScanner? scanner = null,
        RepositoryCloneService? cloneService = null,
        RepositoryRemovalService? removalService = null,
        IRemovedRepositoryDirectoryDeleter? removedRepositoryDirectoryDeleter = null)
    {
        var effectiveScanner = scanner ?? new GitRepositoryScanner();
        var inventoryCoordinator = new RepositoryInventoryCoordinator(effectiveScanner);
        var service = new CoreRepositoryManagementService(
            inventoryCoordinator,
            configStore,
            effectiveScanner,
            cloneService,
            removalService,
            removedRepositoryDirectoryDeleter);
        service.ownedInventoryCoordinator = inventoryCoordinator;
        return service;
    }

    internal static CoreRepositoryManagementService CreateIsolated(
        IRepositoryManagementConfigStore configStore,
        GitRepositoryScanner? scanner = null,
        RepositoryCloneService? cloneService = null,
        RepositoryRemovalService? removalService = null,
        IRemovedRepositoryDirectoryDeleter? removedRepositoryDirectoryDeleter = null)
    {
        var effectiveScanner = scanner ?? new GitRepositoryScanner();
        var inventoryCoordinator = new RepositoryInventoryCoordinator(effectiveScanner);
        var service = new CoreRepositoryManagementService(
            inventoryCoordinator,
            configStore,
            effectiveScanner,
            cloneService,
            removalService,
            removedRepositoryDirectoryDeleter);
        service.ownedInventoryCoordinator = inventoryCoordinator;
        return service;
    }

    public void Dispose() => Interlocked.Exchange(ref ownedInventoryCoordinator, null)?.Dispose();

    public RepositoryAddPreview PreviewAddRepository(RepositoryAddRequest request)
    {
        return cloneService.Preview(request);
    }

    public async Task<RepositoryAddWorkflowResult> CloneRepositoryAsync(
        RepositoryAddRequest request,
        GitPullerOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        var config = await configStore.LoadAsync(request.LibraryRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedRequest = request with { LibraryRoot = config.LibraryRoot };
        var preview = cloneService.Preview(normalizedRequest);
        var mutation = inventoryCoordinator.BeginMutation(config.LibraryRoot, preview.TargetPath);
        RepositoryAddResult cloneResult;
        try
        {
            cloneResult = await Task.Run(
                () => cloneService.Clone(normalizedRequest, options, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            inventoryCoordinator.AbortMutation(mutation);
            throw;
        }

        if (!cloneResult.Succeeded || cloneResult.Repository is null)
        {
            inventoryCoordinator.AbortMutation(mutation);
            return new RepositoryAddWorkflowResult(cloneResult, LibraryLoadResult: null);
        }

        EnsureMutableCollections(config);
        AddRepositoryMetadata(config, cloneResult.Repository);
        try
        {
            config = await configStore.SaveAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception saveException)
        {
            var rollbackException = TryDeleteDirectory(cloneResult.Repository.Path);
            inventoryCoordinator.AbortMutation(mutation, markDirty: rollbackException is not null);
            ThrowIfCompensationFailed(
                "Repository clone metadata save failed and rollback cleanup also failed.",
                saveException,
                rollbackException);
            throw;
        }

        var inventory = inventoryCoordinator.TryApplyAddedRepository(
            mutation,
            cloneResult.Repository,
            out var candidate)
            ? candidate
            : null;
        return new RepositoryAddWorkflowResult(cloneResult, CreateLoadResult(config, inventory));
    }

    public async Task<GitPullerLibraryLoadResult> SaveDefaultOptionsAsync(
        string libraryRoot,
        GitPullerOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(options);

        var config = await configStore.LoadAsync(libraryRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var mutation = inventoryCoordinator.BeginMutation(config.LibraryRoot);
        config.DefaultOptions = options;
        try
        {
            config = await configStore.SaveAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            inventoryCoordinator.AbortMutation(mutation);
            throw;
        }

        return CreateLoadResult(config, inventoryCoordinator.CompleteMutation(mutation));
    }

    public async Task<GitPullerLibraryLoadResult> RemoveRepositoryAsync(
        string libraryRoot,
        RepositoryDescriptor repository,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(repository);

        var config = await configStore.LoadAsync(libraryRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var mutation = inventoryCoordinator.BeginMutation(config.LibraryRoot, repository.Path);
        RemovedRepositoryRecord removed;
        try
        {
            removed = removalService.RemoveRepository(config, repository);
        }
        catch
        {
            inventoryCoordinator.AbortMutation(mutation);
            throw;
        }

        try
        {
            config = await configStore.SaveAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception saveException)
        {
            Exception? rollbackException = null;
            try
            {
                removalService.RestoreRepository(config, removed);
            }
            catch (Exception ex)
            {
                rollbackException = ex;
            }

            inventoryCoordinator.AbortMutation(mutation, markDirty: rollbackException is not null);
            ThrowIfCompensationFailed(
                "Repository remove metadata save failed and rollback move also failed.",
                saveException,
                rollbackException);
            throw;
        }

        var inventory = inventoryCoordinator.TryApplyRemovedRepository(
            mutation,
            repository.Path,
            out var candidate)
            ? candidate
            : null;
        return CreateLoadResult(config, inventory);
    }

    public async Task<GitPullerLibraryLoadResult> RestoreRepositoryAsync(
        string libraryRoot,
        RemovedRepositoryRecord removedRepository,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(removedRepository);

        var config = await configStore.LoadAsync(libraryRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var mutation = inventoryCoordinator.BeginMutation(
            config.LibraryRoot,
            removedRepository.RemovedPath,
            removedRepository.OriginalPath);
        RepositoryDescriptor restored;
        try
        {
            restored = removalService.RestoreRepository(config, removedRepository);
        }
        catch
        {
            inventoryCoordinator.AbortMutation(mutation);
            throw;
        }
        try
        {
            config = await configStore.SaveAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception saveException)
        {
            var rollbackException = TryMoveDirectory(restored.Path, removedRepository.RemovedPath);
            inventoryCoordinator.AbortMutation(mutation, markDirty: rollbackException is not null);
            ThrowIfCompensationFailed(
                "Repository restore metadata save failed and rollback move also failed.",
                saveException,
                rollbackException);
            throw;
        }

        var inventory = inventoryCoordinator.TryApplyAddedRepository(mutation, restored, out var candidate)
            ? candidate
            : null;
        return CreateLoadResult(config, inventory);
    }

    public async Task<GitPullerLibraryLoadResult> RestoreRepositoryAsAsync(
        string libraryRoot,
        RemovedRepositoryRecord removedRepository,
        string category,
        string folderName,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(removedRepository);
        if (string.IsNullOrWhiteSpace(folderName))
        {
            throw new InvalidOperationException("Restore-as folder name is required.");
        }

        var config = await configStore.LoadAsync(libraryRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var validationPreview = cloneService.Preview(new RepositoryAddRequest(
            config.LibraryRoot,
            category,
            RestoreValidationRemoteUrl,
            folderName));
        if (!validationPreview.IsValid)
        {
            throw new InvalidOperationException(BuildDiagnosticMessage(validationPreview.Diagnostic));
        }

        var mutation = inventoryCoordinator.BeginMutation(
            config.LibraryRoot,
            removedRepository.RemovedPath,
            validationPreview.TargetPath);
        RepositoryDescriptor restored;
        try
        {
            restored = removalService.RestoreRepositoryAs(
                config,
                removedRepository,
                validationPreview.Category,
                validationPreview.TargetPath);
        }
        catch
        {
            inventoryCoordinator.AbortMutation(mutation);
            throw;
        }
        try
        {
            config = await configStore.SaveAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception saveException)
        {
            var rollbackException = TryMoveDirectory(restored.Path, removedRepository.RemovedPath);
            inventoryCoordinator.AbortMutation(mutation, markDirty: rollbackException is not null);
            ThrowIfCompensationFailed(
                "Repository restore-as metadata save failed and rollback move also failed.",
                saveException,
                rollbackException);
            throw;
        }

        var inventory = inventoryCoordinator.TryApplyAddedRepository(mutation, restored, out var candidate)
            ? candidate
            : null;
        return CreateLoadResult(config, inventory);
    }

    public async Task<GitPullerLibraryLoadResult> PermanentlyDeleteRepositoryAsync(
        string libraryRoot,
        RemovedRepositoryRecord removedRepository,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        ArgumentNullException.ThrowIfNull(removedRepository);

        var config = await configStore.LoadAsync(libraryRoot, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var mutation = inventoryCoordinator.BeginMutation(config.LibraryRoot, removedRepository.RemovedPath);
        string removedPath;
        try
        {
            removedPath = removalService.PreparePermanentDelete(config, removedRepository);
        }
        catch
        {
            inventoryCoordinator.AbortMutation(mutation);
            throw;
        }
        try
        {
            config = await configStore.SaveAsync(config, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            inventoryCoordinator.AbortMutation(mutation);
            throw;
        }

        if (Directory.Exists(removedPath))
        {
            try
            {
                removedRepositoryDirectoryDeleter.Delete(removedPath);
            }
            catch (Exception deleteException)
            {
                var rollbackException = await TryRestorePermanentDeleteMetadataAsync(
                    config,
                    removedRepository).ConfigureAwait(false);
                if (rollbackException is null)
                {
                    inventoryCoordinator.AbortMutation(mutation);
                    throw new InvalidOperationException(
                        "Permanent delete failed after metadata was saved; removed repository metadata was restored.",
                        deleteException);
                }

                inventoryCoordinator.AbortMutation(mutation, markDirty: true);
                throw new InvalidOperationException(
                    "Permanent delete failed after metadata was saved, and metadata rollback also failed.",
                    new AggregateException(deleteException, rollbackException));
            }
        }

        return CreateLoadResult(config, inventoryCoordinator.CompleteMutation(mutation));
    }

    private async Task<Exception?> TryRestorePermanentDeleteMetadataAsync(
        LibraryConfig config,
        RemovedRepositoryRecord removedRepository)
    {
        try
        {
            AddRemovedRepositoryMetadata(config, removedRepository);
            await configStore.SaveAsync(config, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static GitPullerLibraryLoadResult CreateLoadResult(
        LibraryConfig config,
        RepositoryInventoryCandidate? candidate)
    {
        var inventory = candidate?.Inventory ?? CreateConfigInventory(config);
        return new GitPullerLibraryLoadResult(
            config.LibraryRoot,
            config.DefaultOptions,
            inventory,
            config.RemovedRepositories.ToArray(),
            config.Categories.ToArray(),
            candidate?.Stamp,
            candidate?.InventoryResolutionMetrics?.Outcome == RepositoryInventoryResolutionOutcome.CacheHit
                ? null
                : candidate?.Metrics ?? new RepositoryScanMetrics
                {
                    RepositoriesFound = inventory.Repositories.Count,
                    InventorySource = "winui-config-fallback"
                },
            candidate?.InventoryResolutionMetrics)
        {
            CandidateMetrics = candidate?.Metrics
        };
    }

    private static RepositoryInventory CreateConfigInventory(LibraryConfig config)
    {
        var repositories = (config.Repositories ?? [])
            .Where(repository => !string.IsNullOrWhiteSpace(repository.Path))
            .Select(repository => new RepositoryDescriptor(
                repository.Path,
                repository.Name,
                repository.Category,
                repository.RemoteUrl))
            .OrderBy(repository => repository.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new RepositoryInventory(config.LibraryRoot, repositories);
    }

    private static void AddRepositoryMetadata(LibraryConfig config, RepositoryDescriptor repository)
    {
        config.Repositories.RemoveAll(existing =>
            PathsEqual(existing.Path, repository.Path));
        config.Repositories.Add(new LibraryRepositoryConfig
        {
            Name = repository.Name,
            Path = repository.Path,
            Category = repository.Category,
            RemoteUrl = repository.RemoteUrl
        });

        if (!string.IsNullOrWhiteSpace(repository.Category)
            && !config.Categories.Contains(repository.Category, StringComparer.OrdinalIgnoreCase))
        {
            config.Categories.Add(repository.Category);
        }
    }

    private static void AddRemovedRepositoryMetadata(LibraryConfig config, RemovedRepositoryRecord removedRepository)
    {
        EnsureMutableCollections(config);
        config.RemovedRepositories.RemoveAll(existing =>
            PathsEqual(existing.RemovedPath, removedRepository.RemovedPath));
        config.RemovedRepositories.Add(new RemovedRepositoryRecord
        {
            Name = removedRepository.Name,
            OriginalPath = removedRepository.OriginalPath,
            RemovedPath = removedRepository.RemovedPath,
            Category = removedRepository.Category,
            RemoteUrl = removedRepository.RemoteUrl,
            RemovedAt = removedRepository.RemovedAt
        });

        if (!string.IsNullOrWhiteSpace(removedRepository.Category)
            && !config.Categories.Contains(removedRepository.Category, StringComparer.OrdinalIgnoreCase))
        {
            config.Categories.Add(removedRepository.Category);
        }
    }

    private static void EnsureMutableCollections(LibraryConfig config)
    {
        config.Categories ??= [];
        config.Repositories ??= [];
        config.RemovedRepositories ??= [];
    }

    private static bool PathsEqual(string? left, string? right)
    {
        return string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static Exception? TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                ClearReadOnlyAttributes(path);
                Directory.Delete(path, recursive: true);
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static Exception? TryMoveDirectory(string sourcePath, string destinationPath)
    {
        try
        {
            if (!Directory.Exists(sourcePath))
            {
                return new DirectoryNotFoundException($"Rollback source directory was not found: {sourcePath}");
            }

            if (Directory.Exists(destinationPath) || File.Exists(destinationPath))
            {
                return new IOException($"Rollback destination already exists: {destinationPath}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            Directory.Move(sourcePath, destinationPath);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static void ThrowIfCompensationFailed(
        string message,
        Exception originalException,
        Exception? compensationException)
    {
        if (compensationException is null)
        {
            return;
        }

        throw new InvalidOperationException(
            BuildCompensationFailureMessage(message, originalException, compensationException),
            new AggregateException(originalException, compensationException));
    }

    private static string BuildCompensationFailureMessage(
        string message,
        Exception originalException,
        Exception compensationException)
    {
        return $"{message} Original failure: {originalException.Message} Rollback failure: {compensationException.Message} Manual recovery may be required.";
    }

    private static void ClearReadOnlyAttributes(string directoryPath)
    {
        foreach (var fileSystemPath in Directory.EnumerateFileSystemEntries(
            directoryPath,
            "*",
            SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(fileSystemPath, File.GetAttributes(fileSystemPath) & ~FileAttributes.ReadOnly);
            }
            catch
            {
            }
        }

        try
        {
            File.SetAttributes(directoryPath, File.GetAttributes(directoryPath) & ~FileAttributes.ReadOnly);
        }
        catch
        {
        }
    }

    private static string BuildDiagnosticMessage(FailureDiagnostic? diagnostic)
    {
        if (diagnostic is null)
        {
            return "The restore target is invalid.";
        }

        return $"{diagnostic.Title}: {diagnostic.Explanation} {diagnostic.Evidence}".Trim();
    }

    private sealed class LibraryConfigStoreAdapter : IRepositoryManagementConfigStore
    {
        private readonly LibraryConfigStore inner;

        public LibraryConfigStoreAdapter(LibraryConfigStore inner)
        {
            this.inner = inner;
        }

        public Task<LibraryConfig> LoadAsync(string libraryRoot, CancellationToken cancellationToken)
        {
            return inner.LoadAsync(libraryRoot, cancellationToken);
        }

        public Task<LibraryConfig> SaveAsync(LibraryConfig config, CancellationToken cancellationToken)
        {
            return inner.SaveAsync(config, cancellationToken);
        }
    }

    private sealed class RemovedRepositoryDirectoryDeleter : IRemovedRepositoryDirectoryDeleter
    {
        public static RemovedRepositoryDirectoryDeleter Instance { get; } = new();

        private RemovedRepositoryDirectoryDeleter()
        {
        }

        public void Delete(string removedPath)
        {
            ClearReadOnlyAttributes(removedPath);
            Directory.Delete(removedPath, recursive: true);
        }
    }
}
