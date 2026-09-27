using System.Collections.ObjectModel;
using System.Collections.Specialized;
using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.ViewModels;

[Flags]
internal enum RepositoryNavigationChanges
{
    None = 0,
    Categories = 1,
    TreeNodes = 2,
    AllRepositoriesItem = 4,
    SelectedCategory = 8,
    SelectedNavigationItem = 16,
    SelectedFolderNode = 32,
    SelectedTreeNode = 64,
    CategoryScope = 128,
    FolderScope = 256
}

internal sealed class RepositoryNavigationState
{
    private readonly RepositoryResultsState resultsState;
    private string libraryRoot;
    private GitPullerLibraryLoadResult? libraryLoadResult;
    private GitPullerRunRequest? runRequest;
    private bool deferRefresh;
    private bool refreshPending;
    private CategoryNavigationItemViewModel allRepositoriesNavigationItem;
    private CategoryNavigationItemViewModel? selectedCategory;
    private CategoryNavigationItemViewModel? selectedNavigationItem;
    private RepositoryTreeNodeViewModel? selectedFolderNode;
    private RepositoryTreeNodeViewModel? selectedTreeNode;

    public RepositoryNavigationState(
        string libraryRoot,
        IEnumerable<CategoryNavigationItemViewModel> categories,
        RepositoryResultsState resultsState)
    {
        this.libraryRoot = libraryRoot;
        this.resultsState = resultsState;
        Categories = new ObservableCollection<CategoryNavigationItemViewModel>(categories);
        RepositoryTreeNodes = new ObservableCollection<RepositoryTreeNodeViewModel>();
        allRepositoriesNavigationItem = CreateAllRepositoriesNavigationItem();
        selectedNavigationItem = allRepositoriesNavigationItem;
        Categories.CollectionChanged += OnCategoriesCollectionChanged;
        RefreshRepositoryTreeNodes();
    }

    public event EventHandler<RepositoryNavigationStateChangedEventArgs>? StateChanged;

    public ObservableCollection<CategoryNavigationItemViewModel> Categories { get; }
    public ObservableCollection<RepositoryTreeNodeViewModel> RepositoryTreeNodes { get; }
    public CategoryNavigationItemViewModel AllRepositoriesNavigationItem => allRepositoriesNavigationItem;
    public CategoryNavigationItemViewModel? SelectedCategory => selectedCategory;
    public CategoryNavigationItemViewModel? SelectedNavigationItem => selectedNavigationItem;
    public RepositoryTreeNodeViewModel? SelectedFolderNode => selectedFolderNode;
    public RepositoryTreeNodeViewModel? SelectedTreeNode => selectedTreeNode;
    public string SelectedCategoryName => SelectedFolderNode?.IsAllRepositories == false
        ? SelectedFolderNode.FullCategoryName
        : SelectedFolderNode?.Name
            ?? SelectedCategory?.Name
            ?? "All repositories";

    public void SetLibraryRoot(string value)
    {
        if (string.Equals(libraryRoot, value, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        libraryRoot = value;
        var wasAllSelected = selectedNavigationItem?.IsAllRepositories == true;
        allRepositoriesNavigationItem = CreateAllRepositoriesNavigationItem();
        var changes = RepositoryNavigationChanges.AllRepositoriesItem;
        if (wasAllSelected)
        {
            selectedNavigationItem = allRepositoriesNavigationItem;
            changes |= RepositoryNavigationChanges.SelectedNavigationItem;
        }

        Publish(changes);
    }

    public void SetLibraryLoadResult(GitPullerLibraryLoadResult? value) => libraryLoadResult = value;

    public void RefreshAllRepositoriesNavigationItem()
    {
        Publish(RefreshAllRepositoriesNavigationItemCore());
    }

    public IReadOnlyList<CategoryNavigationItemViewModel> GetCategoryNavigationItems() =>
        [AllRepositoriesNavigationItem, .. Categories];

    public void SetRefreshDeferred(bool value) => deferRefresh = value;

    public void SetRunRequest(GitPullerRunRequest? value) => runRequest = value;

    public void RefreshRepositoryNavigationForResults()
    {
        if (deferRefresh)
        {
            refreshPending = true;
            return;
        }

        RefreshCategoryNavigationItems();
    }

    public void FlushDeferredRefresh()
    {
        if (!refreshPending)
        {
            return;
        }

        refreshPending = false;
        var wasDeferred = deferRefresh;
        deferRefresh = false;
        try
        {
            RefreshCategoryNavigationItems();
        }
        finally
        {
            deferRefresh = wasDeferred;
        }
    }

    public void RefreshCategoryNavigationItems()
    {
        var changes = RepositoryNavigationChanges.Categories;
        var selectedName = SelectedCategory?.Name;
        var categoryNames = GetAvailableCategoryNames();

        Categories.CollectionChanged -= OnCategoriesCollectionChanged;
        try
        {
            Categories.Clear();
            foreach (var categoryName in categoryNames)
            {
                var repositoryCount = CountRepositoriesInExactCategory(categoryName);
                var attentionCount = resultsState.RepositoryResults.Count(result =>
                    string.Equals(NormalizeCategoryName(result.Category), categoryName, StringComparison.OrdinalIgnoreCase)
                    && RepositoryResultsState.RequiresAttention(result));
                Categories.Add(new CategoryNavigationItemViewModel(
                    categoryName,
                    GetCategoryFullPath(categoryName),
                    repositoryCount,
                    attentionCount));
            }
        }
        finally
        {
            Categories.CollectionChanged += OnCategoriesCollectionChanged;
        }

        changes |= RefreshAllRepositoriesNavigationItemCore();
        changes |= RefreshRepositoryTreeNodes();

        if (!string.IsNullOrWhiteSpace(selectedName))
        {
            changes |= SetSelectedCategoryCore(
                Categories.FirstOrDefault(category => string.Equals(category.Name, selectedName, StringComparison.OrdinalIgnoreCase)),
                updateNavigation: true);
        }

        Publish(changes);
    }

    public void SelectCategory(CategoryNavigationItemViewModel? value, bool updateNavigation)
    {
        Publish(SetSelectedCategoryCore(value, updateNavigation));
    }

    public void SelectNavigationItem(CategoryNavigationItemViewModel? value, bool updateCategory)
    {
        Publish(SetSelectedNavigationItemCore(value, updateCategory));
    }

    public void SelectFolderNode(RepositoryTreeNodeViewModel? value)
    {
        Publish(SetSelectedFolderNodeCore(value));
    }

    public void SelectTreeNode(RepositoryTreeNodeViewModel? value)
    {
        var changes = RepositoryNavigationChanges.None;
        RepositoryResultViewModel? repositoryResultToSelect = null;
        var normalizedValue = NormalizeSelectedTreeNode(value);
        if (!ReferenceEquals(selectedTreeNode, normalizedValue))
        {
            selectedTreeNode = normalizedValue;
            changes |= RepositoryNavigationChanges.SelectedTreeNode;
            if (normalizedValue?.IsRepository == true)
            {
                repositoryResultToSelect = SelectRepositoryTreeNodeCore(normalizedValue, ref changes);
            }
            else
            {
                changes |= SetSelectedFolderNodeCore(normalizedValue);
            }
        }

        Publish(changes, repositoryResultToSelect);
    }

    public RepositoryResultViewModel? SelectRepositoryTreeNode(RepositoryTreeNodeViewModel? node)
    {
        var changes = RepositoryNavigationChanges.None;
        var result = SelectRepositoryTreeNodeCore(node, ref changes);
        Publish(changes, result);
        return result;
    }

    public bool MatchesSelectedFolder(RepositoryResultViewModel result)
    {
        if (SelectedFolderNode is null || SelectedFolderNode.IsAllRepositories)
        {
            return true;
        }

        var categoryName = NormalizeCategoryName(result.Category);
        return string.Equals(categoryName, SelectedFolderNode.FullCategoryName, StringComparison.OrdinalIgnoreCase)
            || categoryName.StartsWith($"{SelectedFolderNode.FullCategoryName}/", StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeCategoryName(string? category) =>
        string.IsNullOrWhiteSpace(category) ? "(uncategorized)" : category.Trim();

    private void OnCategoriesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var changes = RepositoryNavigationChanges.Categories | RefreshRepositoryTreeNodes();
        if (SelectedCategory is not null && !Categories.Contains(SelectedCategory))
        {
            changes |= SetSelectedCategoryCore(null, updateNavigation: true);
        }

        Publish(changes);
    }

    private RepositoryNavigationChanges SetSelectedCategoryCore(
        CategoryNavigationItemViewModel? value,
        bool updateNavigation)
    {
        var changes = RepositoryNavigationChanges.None;
        var normalizedValue = value is null
            ? null
            : Categories.FirstOrDefault(category =>
                ReferenceEquals(category, value)
                || string.Equals(category.Name, value.Name, StringComparison.OrdinalIgnoreCase));
        var selectionChanged = !string.Equals(
            selectedCategory?.Name,
            normalizedValue?.Name,
            StringComparison.OrdinalIgnoreCase);

        if (!ReferenceEquals(selectedCategory, normalizedValue))
        {
            selectedCategory = normalizedValue;
            changes |= RepositoryNavigationChanges.SelectedCategory;
            if (selectionChanged)
            {
                changes |= RepositoryNavigationChanges.CategoryScope;
            }
        }

        if (updateNavigation)
        {
            changes |= SetSelectedNavigationItemCore(
                normalizedValue ?? AllRepositoriesNavigationItem,
                updateCategory: false);
        }

        return changes;
    }

    private RepositoryNavigationChanges SetSelectedNavigationItemCore(
        CategoryNavigationItemViewModel? value,
        bool updateCategory)
    {
        var changes = RepositoryNavigationChanges.None;
        var normalizedValue = value?.IsAllRepositories == true
            ? AllRepositoriesNavigationItem
            : value is null
                ? AllRepositoriesNavigationItem
                : Categories.FirstOrDefault(category =>
                    ReferenceEquals(category, value)
                    || string.Equals(category.Name, value.Name, StringComparison.OrdinalIgnoreCase))
                    ?? AllRepositoriesNavigationItem;

        if (!ReferenceEquals(selectedNavigationItem, normalizedValue))
        {
            selectedNavigationItem = normalizedValue;
            changes |= RepositoryNavigationChanges.SelectedNavigationItem;
            if (updateCategory)
            {
                changes |= SetSelectedCategoryCore(
                    normalizedValue.IsAllRepositories ? null : normalizedValue,
                    updateNavigation: false);
                changes |= SetSelectedFolderNodeCore(normalizedValue.IsAllRepositories
                    ? RepositoryTreeNodes.FirstOrDefault()
                    : FindFolderNodeByFullCategoryName(normalizedValue.Name));
            }
        }

        return changes;
    }

    private RepositoryNavigationChanges SetSelectedFolderNodeCore(RepositoryTreeNodeViewModel? value)
    {
        var changes = RepositoryNavigationChanges.None;
        var normalizedValue = NormalizeSelectedFolderNode(value);
        var selectionChanged = !AreEquivalentFolderSelections(selectedFolderNode, normalizedValue);
        if (ReferenceEquals(selectedFolderNode, normalizedValue))
        {
            return changes;
        }

        selectedFolderNode = normalizedValue;
        changes |= RepositoryNavigationChanges.SelectedFolderNode;
        if (normalizedValue is not null && !ReferenceEquals(selectedTreeNode, normalizedValue))
        {
            selectedTreeNode = normalizedValue;
            changes |= RepositoryNavigationChanges.SelectedTreeNode;
        }

        var categorySelectionChanged = UpdateSelectedCategoryFromFolderNode(normalizedValue, ref changes);
        if (selectionChanged && !categorySelectionChanged)
        {
            changes |= RepositoryNavigationChanges.FolderScope;
        }

        return changes;
    }

    private bool UpdateSelectedCategoryFromFolderNode(
        RepositoryTreeNodeViewModel? folderNode,
        ref RepositoryNavigationChanges changes)
    {
        if (folderNode is null || folderNode.IsAllRepositories)
        {
            var previousCategory = selectedCategory?.Name;
            changes |= SetSelectedCategoryCore(null, updateNavigation: false);
            return !string.Equals(previousCategory, selectedCategory?.Name, StringComparison.OrdinalIgnoreCase);
        }

        var oldName = selectedCategory?.Name;
        changes |= SetSelectedCategoryCore(
            Categories.FirstOrDefault(category =>
                string.Equals(category.Name, folderNode.FullCategoryName, StringComparison.OrdinalIgnoreCase)),
            updateNavigation: false);
        return !string.Equals(oldName, selectedCategory?.Name, StringComparison.OrdinalIgnoreCase);
    }

    private RepositoryResultViewModel? SelectRepositoryTreeNodeCore(
        RepositoryTreeNodeViewModel? node,
        ref RepositoryNavigationChanges changes)
    {
        if (node?.IsRepository != true)
        {
            return null;
        }

        if (!ReferenceEquals(selectedTreeNode, node))
        {
            selectedTreeNode = node;
            changes |= RepositoryNavigationChanges.SelectedTreeNode;
        }

        return node.RepositoryResult ?? resultsState.FindRepositoryResult(node.FullPath);
    }

    private RepositoryNavigationChanges RefreshRepositoryTreeNodes()
    {
        var changes = RepositoryNavigationChanges.TreeNodes;
        var selectedFolderCategoryName = SelectedFolderNode?.FullCategoryName;
        var selectedTreeNodePath = SelectedTreeNode?.IsRepository == true ? SelectedTreeNode.FullPath : null;
        var treeNodes = BuildRepositoryTreeNodes();

        RepositoryTreeNodes.Clear();
        foreach (var node in treeNodes)
        {
            RepositoryTreeNodes.Add(node);
        }

        changes |= SetSelectedFolderNodeCore(
            FindFolderNodeByFullCategoryName(selectedFolderCategoryName) ?? RepositoryTreeNodes.FirstOrDefault());
        if (!string.IsNullOrWhiteSpace(selectedTreeNodePath))
        {
            selectedTreeNode = FindRepositoryNodeByPath(selectedTreeNodePath) ?? SelectedFolderNode;
            changes |= RepositoryNavigationChanges.SelectedTreeNode;
        }

        return changes;
    }

    private RepositoryNavigationChanges RefreshAllRepositoriesNavigationItemCore()
    {
        var changes = RepositoryNavigationChanges.AllRepositoriesItem;
        var wasAllSelected = selectedNavigationItem?.IsAllRepositories == true;
        allRepositoriesNavigationItem = CreateAllRepositoriesNavigationItem();
        if (wasAllSelected)
        {
            selectedNavigationItem = allRepositoriesNavigationItem;
            changes |= RepositoryNavigationChanges.SelectedNavigationItem;
        }

        return changes;
    }

    private CategoryNavigationItemViewModel CreateAllRepositoriesNavigationItem() => new(
        "All repositories",
        libraryRoot,
        libraryLoadResult?.Inventory.Repositories.Count
            ?? runRequest?.Inventory.Repositories.Count
            ?? resultsState.TotalCount,
        resultsState.FailedCount + resultsState.WarningCount,
        IsAllRepositories: true);

    private string[] GetAvailableCategoryNames()
    {
        return Categories.Select(category => NormalizeCategoryName(category.Name))
            .Concat(libraryLoadResult?.ConfiguredCategories ?? [])
            .Concat((libraryLoadResult?.Inventory.Repositories ?? []).Select(repository => NormalizeCategoryName(repository.Category)))
            .Concat(resultsState.RepositoryResults.Select(result => NormalizeCategoryName(result.Category)))
            .Where(category => !string.IsNullOrWhiteSpace(category))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private int CountRepositoriesInExactCategory(string categoryName)
    {
        if (libraryLoadResult is not null)
        {
            return libraryLoadResult.Inventory.Repositories.Count(repository =>
                string.Equals(NormalizeCategoryName(repository.Category), categoryName, StringComparison.OrdinalIgnoreCase));
        }

        return resultsState.RepositoryResults.Count(result =>
            string.Equals(NormalizeCategoryName(result.Category), categoryName, StringComparison.OrdinalIgnoreCase));
    }

    private string GetCategoryFullPath(string categoryName)
    {
        if (string.Equals(categoryName, "(uncategorized)", StringComparison.OrdinalIgnoreCase))
        {
            return libraryRoot;
        }

        var pathParts = categoryName.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return pathParts.Length == 0
            ? libraryRoot
            : Path.Combine(new[] { libraryRoot }.Concat(pathParts).ToArray());
    }

    private IReadOnlyList<RepositoryTreeLeafSource> GetRepositoryTreeLeaves()
    {
        var leaves = new List<RepositoryTreeLeafSource>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (libraryLoadResult is not null)
        {
            foreach (var repository in libraryLoadResult.Inventory.Repositories)
            {
                var result = resultsState.FindRepositoryResult(repository.Path);
                leaves.Add(new RepositoryTreeLeafSource(
                    repository.Name,
                    NormalizeCategoryName(repository.Category),
                    repository.Path,
                    result));
                seenPaths.Add(RepositoryResultsState.NormalizePath(repository.Path));
            }
        }

        foreach (var result in resultsState.RepositoryResults)
        {
            var normalizedPath = RepositoryResultsState.NormalizePath(result.Path);
            if (seenPaths.Add(normalizedPath))
            {
                leaves.Add(new RepositoryTreeLeafSource(
                    result.Name,
                    NormalizeCategoryName(result.Category),
                    result.Path,
                    result));
            }
        }

        return leaves
            .OrderBy(leaf => leaf.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(leaf => leaf.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private RepositoryTreeNodeViewModel[] BuildRepositoryTreeNodes()
    {
        var availableCategoryNames = GetAvailableCategoryNames();
        var repositoryLeaves = GetRepositoryTreeLeaves();
        var repositoryCategoryNames = repositoryLeaves
            .Select(repository => NormalizeCategoryName(repository.Category))
            .ToArray();
        var attentionCategoryNames = repositoryLeaves
            .Select(repository => repository.Result)
            .OfType<RepositoryResultViewModel>()
            .Where(RepositoryResultsState.RequiresAttention)
            .Select(result => NormalizeCategoryName(result.Category))
            .ToArray();

        var lookup = new Dictionary<string, RepositoryFolderNodeBuilder>(StringComparer.OrdinalIgnoreCase);
        var rootNodes = new List<RepositoryFolderNodeBuilder>();
        foreach (var categoryName in availableCategoryNames)
        {
            AddCategoryPath(categoryName, lookup, rootNodes);
        }

        foreach (var categoryName in repositoryCategoryNames)
        {
            AddCategoryPath(categoryName, lookup, rootNodes);
            foreach (var path in EnumerateCategoryPath(categoryName))
            {
                if (lookup.TryGetValue(path, out var node))
                {
                    node.RepositoryCount++;
                }
            }
        }

        foreach (var categoryName in attentionCategoryNames)
        {
            foreach (var path in EnumerateCategoryPath(categoryName))
            {
                if (lookup.TryGetValue(path, out var node))
                {
                    node.AttentionCount++;
                }
            }
        }

        foreach (var repository in repositoryLeaves)
        {
            var categoryName = NormalizeCategoryName(repository.Category);
            if (lookup.TryGetValue(categoryName, out var node))
            {
                node.Repositories.Add(repository);
            }
        }

        var allRepositoriesNode = new RepositoryTreeNodeViewModel(
            RepositoryTreeNodeKind.Folder,
            "All repositories",
            string.Empty,
            libraryRoot,
            repositoryLeaves.Count,
            attentionCategoryNames.Length,
            isAllRepositories: true);
        return [allRepositoriesNode, .. rootNodes.Select(BuildRepositoryTreeNode)];
    }

    private void AddCategoryPath(
        string categoryName,
        IDictionary<string, RepositoryFolderNodeBuilder> lookup,
        ICollection<RepositoryFolderNodeBuilder> rootNodes)
    {
        var segments = categoryName
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return;
        }

        RepositoryFolderNodeBuilder? parent = null;
        for (var index = 0; index < segments.Length; index++)
        {
            var fullCategoryName = string.Join('/', segments.Take(index + 1));
            if (!lookup.TryGetValue(fullCategoryName, out var current))
            {
                current = new RepositoryFolderNodeBuilder(
                    segments[index],
                    fullCategoryName,
                    GetCategoryFullPath(fullCategoryName));
                lookup.Add(fullCategoryName, current);
                if (parent is null)
                {
                    rootNodes.Add(current);
                }
                else
                {
                    parent.Children.Add(current);
                }
            }

            parent = current;
        }
    }

    private static RepositoryTreeNodeViewModel BuildRepositoryTreeNode(RepositoryFolderNodeBuilder builder)
    {
        var childFolders = builder.Children
            .OrderBy(child => child.Name, StringComparer.OrdinalIgnoreCase)
            .Select(BuildRepositoryTreeNode);
        var repositoryLeaves = builder.Repositories
            .OrderBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)
            .Select(repository => new RepositoryTreeNodeViewModel(
                RepositoryTreeNodeKind.Repository,
                repository.Name,
                repository.Category,
                repository.Path,
                repositoryCount: 1,
                attentionCount: repository.Result is not null && RepositoryResultsState.RequiresAttention(repository.Result) ? 1 : 0,
                repositoryResult: repository.Result));

        return new RepositoryTreeNodeViewModel(
            RepositoryTreeNodeKind.Folder,
            builder.Name,
            builder.FullCategoryName,
            builder.FullPath,
            builder.RepositoryCount,
            builder.AttentionCount,
            children: childFolders.Concat(repositoryLeaves));
    }

    private RepositoryTreeNodeViewModel? NormalizeSelectedTreeNode(RepositoryTreeNodeViewModel? value) =>
        value?.IsRepository == true
            ? FindRepositoryNodeByPath(value.FullPath) ?? value
            : NormalizeSelectedFolderNode(value);

    private RepositoryTreeNodeViewModel? NormalizeSelectedFolderNode(RepositoryTreeNodeViewModel? value)
    {
        if (RepositoryTreeNodes.Count == 0)
        {
            return value;
        }

        if (value is null || value.IsAllRepositories)
        {
            return RepositoryTreeNodes.FirstOrDefault();
        }

        return FindFolderNodeByFullCategoryName(value.FullCategoryName) ?? RepositoryTreeNodes.FirstOrDefault();
    }

    private RepositoryTreeNodeViewModel? FindFolderNodeByFullCategoryName(string? fullCategoryName)
    {
        foreach (var rootNode in RepositoryTreeNodes)
        {
            var match = FindFolderNodeRecursive(rootNode, fullCategoryName);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static RepositoryTreeNodeViewModel? FindFolderNodeRecursive(
        RepositoryTreeNodeViewModel node,
        string? fullCategoryName)
    {
        if (node.IsFolder
            && (string.Equals(node.FullCategoryName, fullCategoryName, StringComparison.OrdinalIgnoreCase)
                || (node.IsAllRepositories && string.IsNullOrWhiteSpace(fullCategoryName))))
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            var match = FindFolderNodeRecursive(child, fullCategoryName);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private RepositoryTreeNodeViewModel? FindRepositoryNodeByPath(string? repositoryPath)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath))
        {
            return null;
        }

        foreach (var rootNode in RepositoryTreeNodes)
        {
            var match = FindRepositoryNodeByPathRecursive(rootNode, repositoryPath);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static RepositoryTreeNodeViewModel? FindRepositoryNodeByPathRecursive(
        RepositoryTreeNodeViewModel node,
        string repositoryPath)
    {
        if (node.IsRepository && RepositoryResultsState.PathsEqual(node.FullPath, repositoryPath))
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            var match = FindRepositoryNodeByPathRecursive(child, repositoryPath);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static bool AreEquivalentFolderSelections(
        RepositoryTreeNodeViewModel? left,
        RepositoryTreeNodeViewModel? right)
    {
        var leftCategory = left is null || left.IsAllRepositories ? string.Empty : left.FullCategoryName;
        var rightCategory = right is null || right.IsAllRepositories ? string.Empty : right.FullCategoryName;
        return string.Equals(leftCategory, rightCategory, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateCategoryPath(string categoryName)
    {
        var segments = categoryName
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < segments.Length; index++)
        {
            yield return string.Join('/', segments.Take(index + 1));
        }
    }

    private void Publish(
        RepositoryNavigationChanges changes,
        RepositoryResultViewModel? repositoryResultToSelect = null)
    {
        if (changes != RepositoryNavigationChanges.None || repositoryResultToSelect is not null)
        {
            StateChanged?.Invoke(this, new RepositoryNavigationStateChangedEventArgs(changes, repositoryResultToSelect));
        }
    }
}

internal sealed class RepositoryNavigationStateChangedEventArgs(
    RepositoryNavigationChanges changes,
    RepositoryResultViewModel? repositoryResultToSelect) : EventArgs
{
    public RepositoryNavigationChanges Changes { get; } = changes;
    public RepositoryResultViewModel? RepositoryResultToSelect { get; } = repositoryResultToSelect;
}

internal sealed class RepositoryFolderNodeBuilder(string name, string fullCategoryName, string fullPath)
{
    public string Name { get; } = name;
    public string FullCategoryName { get; } = fullCategoryName;
    public string FullPath { get; } = fullPath;
    public int RepositoryCount { get; set; }
    public int AttentionCount { get; set; }
    public List<RepositoryFolderNodeBuilder> Children { get; } = [];
    public List<RepositoryTreeLeafSource> Repositories { get; } = [];
}

internal sealed record RepositoryTreeLeafSource(
    string Name,
    string Category,
    string Path,
    RepositoryResultViewModel? Result);
