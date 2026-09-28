using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.ViewModels;

/// <summary>
/// Coordinates repository-management service calls and applies their results
/// through the shell's binding-facing host.
/// </summary>
internal sealed class RepositoryManagementWorkflow
{
    private readonly IRepositoryManagementService? managementService;
    private readonly IRepositoryManagementWorkflowHost host;
    private readonly IViewModelDispatcher dispatcher;
    private int operationInProgress;

    public RepositoryManagementWorkflow(
        IRepositoryManagementService? managementService,
        IRepositoryManagementWorkflowHost host,
        IViewModelDispatcher dispatcher)
    {
        this.managementService = managementService;
        this.host = host;
        this.dispatcher = dispatcher;
    }

    public RepositoryAddPreviewState PreviewAddRepository(RepositoryAddRequest request)
    {
        if (managementService is null)
        {
            return new RepositoryAddPreviewState(
                null,
                "Repository management is unavailable",
                "The WinUI repository-management service is not configured.",
                string.Empty);
        }

        try
        {
            var preview = managementService.PreviewAddRepository(request);
            var diagnostic = preview.Diagnostic;
            return new RepositoryAddPreviewState(
                preview,
                diagnostic?.Title ?? "Clone target is valid",
                diagnostic?.Explanation ?? "The repository can be cloned to the previewed target path.",
                diagnostic?.Evidence ?? preview.TargetPath);
        }
        catch (Exception ex)
        {
            return new RepositoryAddPreviewState(
                null,
                "Clone preview failed",
                ex.Message,
                string.Empty);
        }
    }

    public async Task CloneRepositoryAsync(
        RepositoryAddRequest request,
        GitPullerOptions options,
        CancellationToken cancellationToken)
    {
        if (managementService is null || !host.CanCloneRepository || !TryBeginOperation())
        {
            return;
        }

        try
        {
            var operationContext = host.CaptureManagementOperationContext();
            await DispatchAsync(host.BeginClone).ConfigureAwait(false);

            try
            {
                var result = await managementService.CloneRepositoryAsync(
                    request,
                    options,
                    cancellationToken).ConfigureAwait(false);

                if (!result.Succeeded)
                {
                    var diagnostic = result.CloneResult.Diagnostic ?? result.CloneResult.Preview.Diagnostic;
                    var errorMessage = diagnostic is null
                        ? "Clone failed without a diagnostic."
                        : $"{diagnostic.Title}: {diagnostic.Explanation} {diagnostic.Evidence}".Trim();
                    await DispatchAsync(() => host.ApplyCloneFailure(result, errorMessage)).ConfigureAwait(false);
                    return;
                }

                await DispatchAsync(() => host.ApplyCloneSuccess(
                    result,
                    result.LibraryLoadResult is not null
                        && host.IsCurrentManagementResult(operationContext, result.LibraryLoadResult))).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await DispatchAsync(() => host.SetCloneError("Clone was canceled.")).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await DispatchAsync(() => host.SetCloneError(ex.Message)).ConfigureAwait(false);
            }
            finally
            {
                await DispatchAsync(host.EndManagementOperation).ConfigureAwait(false);
            }
        }
        finally
        {
            EndOperation();
        }
    }

    public async Task SaveAdvancedOptionsAsync(
        GitPullerOptions options,
        CancellationToken cancellationToken)
    {
        if (managementService is null || !host.CanSaveAdvancedOptions || !TryBeginOperation())
        {
            return;
        }

        try
        {
            var operationContext = host.CaptureManagementOperationContext();
            await DispatchAsync(host.BeginSaveAdvancedOptions).ConfigureAwait(false);

            try
            {
                var loadResult = await managementService.SaveDefaultOptionsAsync(
                    operationContext.LibraryRoot,
                    options,
                    cancellationToken).ConfigureAwait(false);
                await DispatchAsync(() => host.ApplyAdvancedOptionsSaved(
                    loadResult,
                    host.IsCurrentManagementResult(operationContext, loadResult))).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await DispatchAsync(() => host.SetAdvancedOptionsError("Saving advanced options was canceled.")).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await DispatchAsync(() => host.SetAdvancedOptionsError(ex.Message)).ConfigureAwait(false);
            }
            finally
            {
                await DispatchAsync(host.EndManagementOperation).ConfigureAwait(false);
            }
        }
        finally
        {
            EndOperation();
        }
    }

    public Task RestoreRepositoryAsync(
        RemovedRepositoryRecord removedRepository,
        string repositoryName,
        CancellationToken cancellationToken)
    {
        return RunRemovedRepositoryOperationAsync(
            (root, token) => managementService!.RestoreRepositoryAsync(root, removedRepository, token),
            $"Restored {repositoryName}.",
            cancellationToken);
    }

    public Task RemoveRepositoryAsync(
        RepositoryDescriptor repository,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return RunRemovedRepositoryOperationAsync(
            (root, token) => managementService!.RemoveRepositoryAsync(root, repository, token),
            $"Moved {repository.Name} to removed repositories.",
            cancellationToken,
            repository.Path);
    }

    public Task RestoreRepositoryAsAsync(
        RemovedRepositoryRecord removedRepository,
        string repositoryName,
        string category,
        string folderName,
        CancellationToken cancellationToken)
    {
        return RunRemovedRepositoryOperationAsync(
            (root, token) => managementService!.RestoreRepositoryAsAsync(
                root,
                removedRepository,
                category,
                folderName,
                token),
            $"Restored {repositoryName}.",
            cancellationToken);
    }

    public Task PermanentlyDeleteRepositoryAsync(
        RemovedRepositoryRecord removedRepository,
        string repositoryName,
        CancellationToken cancellationToken)
    {
        return RunRemovedRepositoryOperationAsync(
            (root, token) => managementService!.PermanentlyDeleteRepositoryAsync(root, removedRepository, token),
            $"Permanently deleted {repositoryName}.",
            cancellationToken);
    }

    private async Task RunRemovedRepositoryOperationAsync(
        Func<string, CancellationToken, Task<GitPullerLibraryLoadResult>> operation,
        string successMessage,
        CancellationToken cancellationToken,
        string? removedRepositoryPath = null)
    {
        if (managementService is null || host.IsRepositoryManagementBusy || !TryBeginOperation())
        {
            return;
        }

        try
        {
            var operationContext = host.CaptureManagementOperationContext();
            await DispatchAsync(host.BeginRemovedRepositoryOperation).ConfigureAwait(false);

            try
            {
                var loadResult = await operation(operationContext.LibraryRoot, cancellationToken).ConfigureAwait(false);
                var isCurrent = host.IsCurrentManagementResult(operationContext, loadResult);
                if (removedRepositoryPath is null)
                {
                    await DispatchAsync(() => host.ApplyRemovedRepositoryResult(
                        loadResult,
                        successMessage,
                        isCurrent)).ConfigureAwait(false);
                }
                else
                {
                    await DispatchAsync(() => host.ApplyActiveRepositoryRemovedResult(
                        loadResult,
                        removedRepositoryPath,
                        successMessage,
                        isCurrent)).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                await DispatchAsync(() => host.SetRemovedRepositoryError("Removed repository operation was canceled.")).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await DispatchAsync(() => host.SetRemovedRepositoryError(ex.Message)).ConfigureAwait(false);
            }
            finally
            {
                await DispatchAsync(host.EndManagementOperation).ConfigureAwait(false);
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private Task DispatchAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (!dispatcher.TryEnqueue(() =>
            {
                try
                {
                    action();
                    completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            }))
            {
                completion.TrySetException(new InvalidOperationException("Failed to enqueue view-model action."));
            }
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }

        return completion.Task;
    }

    private bool TryBeginOperation() =>
        Interlocked.CompareExchange(ref operationInProgress, 1, 0) == 0;

    private void EndOperation() => Interlocked.Exchange(ref operationInProgress, 0);
}

internal sealed record RepositoryAddPreviewState(
    RepositoryAddPreview? Preview,
    string Title,
    string Explanation,
    string Evidence);

internal readonly record struct RepositoryManagementOperationContext(
    string LibraryRoot,
    long? RootGeneration);

internal interface IRepositoryManagementWorkflowHost
{
    bool CanCloneRepository { get; }
    bool CanSaveAdvancedOptions { get; }
    bool IsRepositoryManagementBusy { get; }

    RepositoryManagementOperationContext CaptureManagementOperationContext();
    bool IsCurrentManagementResult(
        RepositoryManagementOperationContext operationContext,
        GitPullerLibraryLoadResult loadResult);

    void BeginClone();
    void ApplyCloneFailure(RepositoryAddWorkflowResult result, string errorMessage);
    void ApplyCloneSuccess(RepositoryAddWorkflowResult result, bool canApplyResult);
    void SetCloneError(string message);
    void BeginSaveAdvancedOptions();
    void ApplyAdvancedOptionsSaved(GitPullerLibraryLoadResult loadResult, bool isCurrent);
    void SetAdvancedOptionsError(string message);
    void BeginRemovedRepositoryOperation();
    void ApplyRemovedRepositoryResult(
        GitPullerLibraryLoadResult loadResult,
        string successMessage,
        bool isCurrent);
    void ApplyActiveRepositoryRemovedResult(
        GitPullerLibraryLoadResult loadResult,
        string repositoryPath,
        string successMessage,
        bool isCurrent);
    void SetRemovedRepositoryError(string message);
    void EndManagementOperation();
}
