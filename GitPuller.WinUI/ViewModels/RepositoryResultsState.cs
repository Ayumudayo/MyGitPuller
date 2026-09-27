using System.Collections.Specialized;
using GitPuller;

namespace GitPuller_WinUI.ViewModels;

/// <summary>
/// Owns repository result rows and the indexes, filters, counters, and retry
/// selection derived from them. The ViewModel remains responsible for binding
/// notifications and navigation effects.
/// </summary>
internal sealed class RepositoryResultsState
{
    private readonly Dictionary<string, int> resultIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RepositoryDescriptor> repositoryByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> selectedRetryIssuePaths = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<RepositoryResultViewModel>? visibleResultsCache;
    private string selectedResultPath = string.Empty;
    private int failedCount;
    private int warningCount;
    private int retryableCount;
    private int updatedCount;
    private int cleanCount;
    private int totalCount;
    private bool isInternalMutation;

    public RepositoryResultsState(IEnumerable<RepositoryResultViewModel> results)
    {
        RepositoryResults = new BulkObservableCollection<RepositoryResultViewModel>(results);
        RecalculateCounters();
        RebuildResultIndex();
    }

    public BulkObservableCollection<RepositoryResultViewModel> RepositoryResults { get; }
    public bool ReplaceResults(IEnumerable<RepositoryResultViewModel> results) => RepositoryResults.ReplaceAll(results);
    public RepositoryResultViewModel? SelectedResult { get; set; }
    public RepositoryResultFilter SelectedResultFilter { get; set; }
    public string RepositorySearchText { get; set; } = string.Empty;
    public bool ShowCleanRepositories { get; set; }
    public int FailedCount => failedCount;
    public int WarningCount => warningCount;
    public int RetryableCount => retryableCount;
    public int UpdatedCount => updatedCount;
    public int CleanCount => cleanCount;
    public int TotalCount => totalCount;
    public int SelectedRetryIssueCount => GetRetryableResults().Count(result =>
        selectedRetryIssuePaths.Contains(NormalizePath(result.Path)));

    public IReadOnlyList<RepositoryResultViewModel> GetVisibleResults(
        Func<RepositoryResultViewModel, bool> matchesSelectedFolder)
    {
        return visibleResultsCache ??= RepositoryResults
            .Where(matchesSelectedFolder)
            .Where(ResultMatchesSelectedStatusFilter)
            .Where(ResultMatchesRepositorySearchText)
            .OrderBy(result => GetStatusSortOrder(result.Status))
            .ThenBy(result => result.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void InvalidateVisibleResults() => visibleResultsCache = null;

    public RepositoryResultViewModel? FindRepositoryResult(string path)
    {
        var index = IndexOfResult(path);
        return index >= 0 && index < RepositoryResults.Count ? RepositoryResults[index] : null;
    }

    public int IndexOfResult(string path)
    {
        var normalizedPath = NormalizePath(path);
        return !string.IsNullOrWhiteSpace(normalizedPath)
            && resultIndex.TryGetValue(normalizedPath, out var index)
                ? index
                : -1;
    }

    public RepositoryDescriptor? FindRepositoryDescriptor(string path)
    {
        var normalizedPath = NormalizePath(path);
        return !string.IsNullOrWhiteSpace(normalizedPath)
            && repositoryByPath.TryGetValue(normalizedPath, out var repository)
                ? repository
                : null;
    }

    public void RebuildRepositoryDescriptorIndex(IEnumerable<RepositoryDescriptor> repositories)
    {
        repositoryByPath.Clear();
        foreach (var repository in repositories)
        {
            var normalizedPath = NormalizePath(repository.Path);
            if (!string.IsNullOrWhiteSpace(normalizedPath))
            {
                repositoryByPath.TryAdd(normalizedPath, repository);
            }
        }
    }

    public void ClearForNewRun(bool isRunning)
    {
        repositoryByPath.Clear();
        selectedRetryIssuePaths.Clear();
        if (!isRunning)
        {
            selectedResultPath = string.Empty;
        }

        RepositoryResults.ReplaceAll([]);
    }

    public bool IsTrackedSelectedResultPath(string path) =>
        !string.IsNullOrWhiteSpace(selectedResultPath) && PathsEqual(selectedResultPath, path);

    public void UpdateSelectedResultPath(RepositoryResultViewModel? result, bool isRunning)
    {
        if (result is not null)
        {
            selectedResultPath = NormalizePath(result.Path);
        }
        else if (!isRunning)
        {
            selectedResultPath = string.Empty;
        }
    }

    public RepositoryResultUpsertResult Upsert(RepoResult result, RepositoryDescriptor? repository)
    {
        var viewModel = RepositoryResultViewModel.FromResult(result, repository);
        var existingIndex = IndexOfResult(viewModel.Path);
        var shouldSelect = IsTrackedSelectedResultPath(viewModel.Path)
            || (SelectedResult is null && string.IsNullOrWhiteSpace(selectedResultPath));

        if (existingIndex >= 0)
        {
            if (AreEquivalentRepositoryResults(RepositoryResults[existingIndex], viewModel))
            {
                var existing = RepositoryResults[existingIndex];
                return new RepositoryResultUpsertResult(existing, shouldSelect);
            }

            SetResultAtIndex(existingIndex, viewModel);
        }
        else
        {
            var normalizedPath = NormalizePath(viewModel.Path);
            var newIndex = RepositoryResults.Count;
            if (!string.IsNullOrWhiteSpace(normalizedPath))
            {
                resultIndex[normalizedPath] = newIndex;
            }

            isInternalMutation = true;
            try
            {
                RepositoryResults.Add(viewModel);
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(normalizedPath))
                {
                    resultIndex.Remove(normalizedPath);
                }

                throw;
            }
            finally
            {
                isInternalMutation = false;
            }
        }

        return new RepositoryResultUpsertResult(viewModel, shouldSelect);
    }

    public bool ReconcileFinalResults(IEnumerable<RepoResult> finalResults)
    {
        var reconciled = RepositoryResults.ToList();
        var reconciledIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < reconciled.Count; index++)
        {
            var normalizedPath = NormalizePath(reconciled[index].Path);
            if (!string.IsNullOrWhiteSpace(normalizedPath))
            {
                reconciledIndex.TryAdd(normalizedPath, index);
            }
        }

        var changed = false;
        foreach (var result in finalResults)
        {
            var viewModel = RepositoryResultViewModel.FromResult(
                result,
                FindRepositoryDescriptor(result.Path));
            var normalizedPath = NormalizePath(viewModel.Path);
            if (!string.IsNullOrWhiteSpace(normalizedPath)
                && reconciledIndex.TryGetValue(normalizedPath, out var existingIndex))
            {
                if (!AreEquivalentRepositoryResults(reconciled[existingIndex], viewModel))
                {
                    reconciled[existingIndex] = viewModel;
                    changed = true;
                }

                continue;
            }

            var newIndex = reconciled.Count;
            reconciled.Add(viewModel);
            if (!string.IsNullOrWhiteSpace(normalizedPath))
            {
                reconciledIndex.TryAdd(normalizedPath, newIndex);
            }

            changed = true;
        }

        if (changed)
        {
            RepositoryResults.ReplaceAll(reconciled);
        }

        return changed;
    }

    public bool ReconcileCompletionBatch(IReadOnlyList<GitPullerProgressEvent> completionEvents)
    {
        var reconciled = RepositoryResults.ToList();
        var reconciledIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < reconciled.Count; index++)
        {
            var normalizedPath = NormalizePath(reconciled[index].Path);
            if (!string.IsNullOrWhiteSpace(normalizedPath))
            {
                reconciledIndex.TryAdd(normalizedPath, index);
            }
        }

        var changed = false;
        foreach (var progressEvent in completionEvents)
        {
            if (progressEvent.RepositoryResult is not { } result)
            {
                continue;
            }

            var viewModel = RepositoryResultViewModel.FromResult(
                result,
                progressEvent.Repository ?? FindRepositoryDescriptor(result.Path));
            var normalizedPath = NormalizePath(viewModel.Path);
            if (!string.IsNullOrWhiteSpace(normalizedPath)
                && reconciledIndex.TryGetValue(normalizedPath, out var existingIndex))
            {
                if (!AreEquivalentRepositoryResults(reconciled[existingIndex], viewModel))
                {
                    reconciled[existingIndex] = viewModel;
                    changed = true;
                }

                continue;
            }

            reconciledIndex[normalizedPath] = reconciled.Count;
            reconciled.Add(viewModel);
            changed = true;
        }

        if (changed)
        {
            RepositoryResults.ReplaceAll(reconciled);
        }

        return changed;
    }

    public ResultCountSnapshot OnCollectionChanged(NotifyCollectionChangedEventArgs args)
    {
        var previous = CaptureCounters();
        UpdateCounters(args);
        if (!isInternalMutation)
        {
            RebuildResultIndex();
        }

        return previous with { RetrySelectionChanged = PruneSelectedRetryIssuePaths() };
    }

    public bool IsRetryIssueSelected(string path)
    {
        var normalizedPath = NormalizePath(path);
        return selectedRetryIssuePaths.Contains(normalizedPath) && IsRetryableIssuePath(normalizedPath);
    }

    public bool SetRetryIssueSelected(string path, bool selected)
    {
        var normalizedPath = NormalizePath(path);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return false;
        }

        return selected
            ? IsRetryableIssuePath(normalizedPath) && selectedRetryIssuePaths.Add(normalizedPath)
            : selectedRetryIssuePaths.Remove(normalizedPath);
    }

    public bool SelectAllRetryableIssues()
    {
        var changed = false;
        foreach (var result in GetRetryableResults())
        {
            changed |= selectedRetryIssuePaths.Add(NormalizePath(result.Path));
        }

        return changed;
    }

    public bool ClearSelectedRetryableIssues()
    {
        if (selectedRetryIssuePaths.Count == 0)
        {
            return false;
        }

        selectedRetryIssuePaths.Clear();
        return true;
    }

    public IReadOnlyList<RepositoryResultViewModel> GetRetryableResults() =>
        RepositoryResults.Where(IsRetryableIssue).ToArray();

    public IReadOnlyList<string> GetSelectedRetryRepositoryPaths(GitPullerRunRequest request)
    {
        var selectedPaths = GetRetryableResults()
            .Select(result => NormalizePath(result.Path))
            .Where(path => !string.IsNullOrWhiteSpace(path) && selectedRetryIssuePaths.Contains(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selectedPaths.Count == 0)
        {
            return [];
        }

        var repositoryPaths = new List<string>(selectedPaths.Count);
        foreach (var repository in request.Inventory.Repositories)
        {
            var normalizedPath = NormalizePath(repository.Path);
            if (!string.IsNullOrWhiteSpace(normalizedPath) && selectedPaths.Remove(normalizedPath))
            {
                repositoryPaths.Add(repository.Path);
            }
        }

        return repositoryPaths;
    }

    public bool EnsureRetryableIssueSelection()
    {
        var changed = PruneSelectedRetryIssuePaths();
        if (SelectedRetryIssueCount == 0)
        {
            foreach (var result in GetRetryableResults())
            {
                changed |= selectedRetryIssuePaths.Add(NormalizePath(result.Path));
            }
        }

        return changed;
    }

    public bool PruneSelectedRetryIssuePaths()
    {
        if (selectedRetryIssuePaths.Count == 0)
        {
            return false;
        }

        var retryablePaths = GetRetryableResults()
            .Select(result => NormalizePath(result.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stalePaths = selectedRetryIssuePaths
            .Where(path => !retryablePaths.Contains(path))
            .ToArray();
        foreach (var path in stalePaths)
        {
            selectedRetryIssuePaths.Remove(path);
        }

        return stalePaths.Length > 0;
    }

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim()
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public static bool PathsEqual(string left, string right) =>
        string.Equals(NormalizePath(left), NormalizePath(right), StringComparison.OrdinalIgnoreCase);

    public static bool RequiresAttention(RepositoryResultViewModel result) =>
        result.Status is RepositoryResultStatus.Failed or RepositoryResultStatus.Warning;

    public static bool IsRetryableIssue(RepositoryResultViewModel result) =>
        RequiresAttention(result) && result.CanRetry;

    private bool ResultMatchesSelectedStatusFilter(RepositoryResultViewModel result) =>
        SelectedResultFilter switch
        {
            RepositoryResultFilter.Failed => result.Status == RepositoryResultStatus.Failed,
            RepositoryResultFilter.Warning => result.Status == RepositoryResultStatus.Warning,
            RepositoryResultFilter.Retryable => IsRetryableIssue(result),
            RepositoryResultFilter.Updated => result.Status == RepositoryResultStatus.Updated,
            RepositoryResultFilter.Clean => result.Status == RepositoryResultStatus.Clean,
            _ => true
        };

    private bool ResultMatchesRepositorySearchText(RepositoryResultViewModel result) =>
        string.IsNullOrWhiteSpace(RepositorySearchText)
        || result.SearchText.Contains(RepositorySearchText.Trim(), StringComparison.OrdinalIgnoreCase);

    private static int GetStatusSortOrder(RepositoryResultStatus status) => status switch
    {
        RepositoryResultStatus.Failed => 0,
        RepositoryResultStatus.Warning => 1,
        RepositoryResultStatus.Updated => 2,
        _ => 3
    };

    private bool IsRetryableIssuePath(string normalizedPath) =>
        GetRetryableResults().Any(result =>
            string.Equals(NormalizePath(result.Path), normalizedPath, StringComparison.OrdinalIgnoreCase));

    private void SetResultAtIndex(int index, RepositoryResultViewModel result)
    {
        isInternalMutation = true;
        try
        {
            RepositoryResults[index] = result;
        }
        finally
        {
            isInternalMutation = false;
        }
    }

    private ResultCountSnapshot CaptureCounters() =>
        new(failedCount, warningCount, retryableCount, updatedCount, cleanCount, totalCount);

    private void UpdateCounters(NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            RecalculateCounters();
            return;
        }

        if (args.OldItems is not null)
        {
            foreach (var result in args.OldItems.OfType<RepositoryResultViewModel>())
            {
                AdjustCounters(result, -1);
            }

            totalCount -= args.OldItems.Count;
        }

        if (args.NewItems is not null)
        {
            foreach (var result in args.NewItems.OfType<RepositoryResultViewModel>())
            {
                AdjustCounters(result, 1);
            }

            totalCount += args.NewItems.Count;
        }
    }

    private void RecalculateCounters()
    {
        failedCount = 0;
        warningCount = 0;
        retryableCount = 0;
        updatedCount = 0;
        cleanCount = 0;
        totalCount = RepositoryResults.Count;
        foreach (var result in RepositoryResults)
        {
            AdjustCounters(result, 1);
        }
    }

    private void AdjustCounters(RepositoryResultViewModel result, int delta)
    {
        switch (result.Status)
        {
            case RepositoryResultStatus.Failed:
                failedCount += delta;
                break;
            case RepositoryResultStatus.Warning:
                warningCount += delta;
                break;
            case RepositoryResultStatus.Updated:
                updatedCount += delta;
                break;
            case RepositoryResultStatus.Clean:
                cleanCount += delta;
                break;
        }

        if (IsRetryableIssue(result))
        {
            retryableCount += delta;
        }
    }

    private void RebuildResultIndex()
    {
        resultIndex.Clear();
        for (var index = 0; index < RepositoryResults.Count; index++)
        {
            var normalizedPath = NormalizePath(RepositoryResults[index].Path);
            if (!string.IsNullOrWhiteSpace(normalizedPath))
            {
                resultIndex.TryAdd(normalizedPath, index);
            }
        }
    }

    private static bool AreEquivalentRepositoryResults(
        RepositoryResultViewModel left,
        RepositoryResultViewModel right)
    {
        return string.Equals(left.Name, right.Name, StringComparison.Ordinal)
            && string.Equals(left.Category, right.Category, StringComparison.Ordinal)
            && PathsEqual(left.Path, right.Path)
            && string.Equals(left.RemoteUrl, right.RemoteUrl, StringComparison.Ordinal)
            && left.Status == right.Status
            && left.NewCommitsCount == right.NewCommitsCount
            && left.Elapsed == right.Elapsed
            && left.CompletedAt == right.CompletedAt
            && Equals(left.Diagnostic, right.Diagnostic)
            && left.LogLines.SequenceEqual(right.LogLines, StringComparer.Ordinal);
    }
}

internal sealed record RepositoryResultUpsertResult(
    RepositoryResultViewModel Result,
    bool ShouldSelect);

internal readonly record struct ResultCountSnapshot(
    int Failed,
    int Warning,
    int Retryable,
    int Updated,
    int Clean,
    int Total,
    bool RetrySelectionChanged = false);
