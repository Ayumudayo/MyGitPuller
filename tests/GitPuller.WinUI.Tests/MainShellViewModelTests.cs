using System.ComponentModel;
using System.Reflection;
using GitPuller;
using GitPuller_WinUI.Services;
using GitPuller_WinUI.ViewModels;

namespace GitPuller.WinUI.Tests;

public sealed class MainShellViewModelTests
{
    private static readonly string TestRoot = Path.Combine(Path.GetTempPath(), "MyGitPullerWinUITests");
    private static readonly string RepositoryRoot = FindRepositoryRoot();

    [Fact]
    public void CreateDefault_RequiresUiDispatcher()
    {
        var exception = Assert.Throws<ArgumentNullException>(
            () => MainShellViewModel.CreateDefault(dispatcher: null!));

        Assert.Equal("dispatcher", exception.ParamName);
    }

    [Fact]
    public async Task CreateDefault_SharesOneInventoryCoordinatorBetweenSyncAndManagement()
    {
        var viewModel = MainShellViewModel.CreateDefault(ImmediateViewModelDispatcher.Instance);
        try
        {
            var syncService = Assert.IsType<CoreGitPullerSyncService>(GetPrivateField(viewModel, "syncService"));
            var managementService = Assert.IsType<CoreRepositoryManagementService>(
                GetPrivateField(viewModel, "repositoryManagementService"));
            var syncCoordinator = GetPrivateField(syncService, "inventoryCoordinator");
            var managementCoordinator = GetPrivateField(managementService, "inventoryCoordinator");

            Assert.Same(syncCoordinator, managementCoordinator);
        }
        finally
        {
            await viewModel.DisposeAsync();
        }
    }

    [Fact]
    public void VisibleResults_SortsFailedWarningUpdatedClean_WhenCleanRowsShown()
    {
        var viewModel = CreateViewModel(
            Result("clean", RepositoryResultStatus.Clean),
            Result("updated", RepositoryResultStatus.Updated),
            Result("warning", RepositoryResultStatus.Warning),
            Result("failed", RepositoryResultStatus.Failed));
        viewModel.ShowCleanRepositories = true;

        var orderedStatuses = viewModel.VisibleResults.Select(result => result.Status).ToArray();

        Assert.Equal(
            [
                RepositoryResultStatus.Failed,
                RepositoryResultStatus.Warning,
                RepositoryResultStatus.Updated,
                RepositoryResultStatus.Clean
            ],
            orderedStatuses);
    }

    [Fact]
    public void VisibleResults_AllFilterIncludesCleanRowsByDefault()
    {
        var viewModel = CreateViewModel(
            Result("clean", RepositoryResultStatus.Clean),
            Result("updated", RepositoryResultStatus.Updated));

        Assert.Equal(RepositoryResultFilter.All, viewModel.SelectedResultFilter);
        Assert.Contains(viewModel.VisibleResults, result => result.Status == RepositoryResultStatus.Updated);
        Assert.Contains(viewModel.VisibleResults, result => result.Status == RepositoryResultStatus.Clean);
    }

    [Fact]
    public void VisibleResults_FiltersBySelectedStatusFilter()
    {
        var viewModel = CreateViewModel(
            Result("failed", RepositoryResultStatus.Failed),
            Result("warning", RepositoryResultStatus.Warning),
            Result("updated", RepositoryResultStatus.Updated),
            Result("clean", RepositoryResultStatus.Clean));

        viewModel.SelectedResultFilter = RepositoryResultFilter.Warning;

        Assert.Equal(["warning"], viewModel.VisibleResults.Select(result => result.Name).ToArray());
    }

    [Fact]
    public void VisibleResults_RetryableFilterShowsOnlyRetryableFailedAndWarnings()
    {
        var viewModel = CreateViewModel(
            Result(
                "retry-failed",
                RepositoryResultStatus.Failed,
                Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)),
            Result(
                "blocked-failed",
                RepositoryResultStatus.Failed,
                Diagnostic(RetryPolicy.BlockedUntilAction, DiagnosticSeverity.Error)),
            Result(
                "retry-warning",
                RepositoryResultStatus.Warning,
                Diagnostic(RetryPolicy.PossibleAfterCheck, DiagnosticSeverity.Warning)),
            Result(
                "review-warning",
                RepositoryResultStatus.Warning,
                Diagnostic(RetryPolicy.NotApplicable, DiagnosticSeverity.Warning)),
            Result("updated", RepositoryResultStatus.Updated));

        viewModel.SelectedResultFilter = RepositoryResultFilter.Retryable;

        Assert.Equal(
            ["retry-failed", "retry-warning"],
            viewModel.VisibleResults.Select(result => result.Name).ToArray());
        Assert.Equal(2, viewModel.RetryableCount);
        Assert.Equal("Retryable 2", viewModel.RetryableFilterText);
        Assert.True(viewModel.IsRetryableFilterSelected);
    }

    [Fact]
    public void RepositoryResultsState_IncrementalReplacementKeepsIndexCountersAndRetrySelectionConsistent()
    {
        var retryable = Result(
            "Incremental",
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
        var state = new RepositoryResultsState([retryable]);
        state.RepositoryResults.CollectionChanged += (_, args) => state.OnCollectionChanged(args);

        Assert.Equal(1, state.FailedCount);
        Assert.Equal(1, state.RetryableCount);
        Assert.Equal(0, state.IndexOfResult(retryable.Path));
        Assert.True(state.SetRetryIssueSelected(retryable.Path, selected: true));

        var updated = Result("Incremental", RepositoryResultStatus.Updated);
        state.RepositoryResults[0] = updated;

        Assert.Same(updated, state.FindRepositoryResult(updated.Path));
        Assert.Equal(0, state.FailedCount);
        Assert.Equal(0, state.RetryableCount);
        Assert.Equal(1, state.UpdatedCount);
        Assert.Equal(0, state.SelectedRetryIssueCount);
        Assert.False(state.IsRetryIssueSelected(updated.Path));
    }

    [Fact]
    public void RepositoryNavigationState_FolderFilterAndRepositorySelectionUseCurrentTreeNodes()
    {
        var plugin = Result("CombatPlugin", RepositoryResultStatus.Clean, category: "Plugins/Combat");
        var tool = Result("BuildTool", RepositoryResultStatus.Clean, category: "Tools");
        var results = new RepositoryResultsState([plugin, tool]);
        var navigation = new RepositoryNavigationState(TestRoot, [], results);
        RepositoryResultViewModel? selectedResult = null;
        navigation.StateChanged += (_, args) => selectedResult = args.RepositoryResultToSelect;

        var pluginsFolder = navigation.RepositoryTreeNodes
            .SelectMany(FlattenTree)
            .Single(node => node.IsFolder && node.FullCategoryName == "Plugins");
        navigation.SelectFolderNode(pluginsFolder);
        Assert.True(navigation.MatchesSelectedFolder(plugin));
        Assert.False(navigation.MatchesSelectedFolder(tool));

        var pluginLeaf = navigation.RepositoryTreeNodes
            .SelectMany(FlattenTree)
            .Single(node => node.IsRepository && node.FullPath == plugin.Path);
        navigation.SelectTreeNode(pluginLeaf);

        Assert.Same(plugin, selectedResult);
        Assert.Same(pluginLeaf, navigation.SelectedTreeNode);

        static IEnumerable<RepositoryTreeNodeViewModel> FlattenTree(RepositoryTreeNodeViewModel node)
        {
            yield return node;
            foreach (var child in node.Children)
            {
                foreach (var descendant in FlattenTree(child))
                {
                    yield return descendant;
                }
            }
        }
    }

    [Fact]
    public void RepositoryNavigationState_AllRepositoriesCountFallsBackToCurrentRunRequest()
    {
        var results = new RepositoryResultsState([]);
        var navigation = new RepositoryNavigationState(TestRoot, [], results);
        navigation.SetRunRequest(new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(TestRoot, [Descriptor("Plugins", "FromRequest")])));

        navigation.RefreshAllRepositoriesNavigationItem();

        Assert.Equal(1, navigation.AllRepositoriesNavigationItem.RepositoryCount);
    }

    [Fact]
    public void RetryIssueSelection_DefaultsToRetryableResultsWhenRetryableFilterIsSelected()
    {
        var retryable = Result(
            "retryable",
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
        var blocked = Result(
            "blocked",
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.BlockedUntilAction, DiagnosticSeverity.Error));
        var viewModel = CreateViewModel(retryable, blocked);

        viewModel.SelectedResultFilter = RepositoryResultFilter.Retryable;

        Assert.True(viewModel.IsRetryIssueSelected(retryable.Path));
        Assert.False(viewModel.IsRetryIssueSelected(blocked.Path));
        Assert.Equal(1, viewModel.SelectedRetryIssueCount);
        Assert.Equal("Retry selected (1)", viewModel.RetrySelectedIssuesButtonText);
        Assert.True(viewModel.HasSelectedRetryIssues);
    }

    [Fact]
    public void RetryIssueSelection_CanClearAndSelectAllRetryableIssues()
    {
        var retryable = Result(
            "retryable",
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
        var viewModel = CreateViewModel(retryable);
        viewModel.SelectedResultFilter = RepositoryResultFilter.Retryable;

        viewModel.ClearSelectedRetryableIssues();

        Assert.False(viewModel.IsRetryIssueSelected(retryable.Path));
        Assert.Equal(0, viewModel.SelectedRetryIssueCount);
        Assert.Equal("Retry selected (0)", viewModel.RetrySelectedIssuesButtonText);
        Assert.False(viewModel.HasSelectedRetryIssues);

        viewModel.SelectAllRetryableIssues();

        Assert.True(viewModel.IsRetryIssueSelected(retryable.Path));
        Assert.Equal(1, viewModel.SelectedRetryIssueCount);
    }

    [Fact]
    public void VisibleResults_FiltersBySearchTextAcrossNamePathAndCategory()
    {
        var viewModel = CreateViewModel(
            Result("BossMod", RepositoryResultStatus.Failed, category: "Dalamud Plugins/CombatReborn"),
            Result("ChronoCore", RepositoryResultStatus.Updated, category: "FF14_CS/ProjectChronofoil"));

        viewModel.RepositorySearchText = "chrono";

        Assert.Equal(["ChronoCore"], viewModel.VisibleResults.Select(result => result.Name).ToArray());
    }

    [Fact]
    public async Task RepositoryProjection_CombinesTreeFilterSearchAndRetrySelection()
    {
        var retryRepository = Descriptor("Plugins/Group", "NeedleRetry");
        var warningRepository = Descriptor("Plugins/Group", "NeedleWarning");
        var otherCategoryRepository = Descriptor("Plugins/Other", "NeedleOtherCategory");
        var otherNameRepository = Descriptor("Plugins/Group", "OtherName");
        var syncService = new FakeGitPullerSyncService(LoadResult(
            new GitPullerOptions(),
            [retryRepository, warningRepository, otherCategoryRepository, otherNameRepository],
            ["Plugins", "Plugins/Group", "Plugins/Other"]));
        IReadOnlyCollection<string>? retriedPaths = null;
        syncService.RetryRepositoriesAsyncHandler = (_, paths, _, _) =>
        {
            retriedPaths = paths.ToArray();
            return Task.FromResult(new GitPullerRunResult { RepositoryResults = [] });
        };
        var viewModel = new MainShellViewModel(TestRoot, syncService);
        await viewModel.InitializeAsync();

        viewModel.RepositoryResults.Add(Result(
            retryRepository.Name,
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error),
            retryRepository.Category));
        viewModel.RepositoryResults.Add(Result(
            warningRepository.Name,
            RepositoryResultStatus.Warning,
            Diagnostic(RetryPolicy.BlockedUntilAction, DiagnosticSeverity.Warning),
            warningRepository.Category));
        viewModel.RepositoryResults.Add(Result(
            otherCategoryRepository.Name,
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error),
            otherCategoryRepository.Category));
        viewModel.RepositoryResults.Add(Result(
            otherNameRepository.Name,
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error),
            otherNameRepository.Category));

        SetRequiredPropertyValue(viewModel, "SelectedFolderNode", FindTreeNode(viewModel, "Plugins/Group"));
        viewModel.SelectedResultFilter = RepositoryResultFilter.Retryable;
        viewModel.RepositorySearchText = "needle";
        viewModel.ClearSelectedRetryableIssues();
        viewModel.SetRetryIssueSelected(retryRepository.Path, selected: true);

        Assert.Equal("Plugins/Group", viewModel.SelectedCategoryName);
        Assert.Equal([retryRepository.Name], viewModel.VisibleResults.Select(result => result.Name).ToArray());
        Assert.Equal(1, viewModel.SelectedRetryIssueCount);
        await viewModel.RetrySelectedIssuesAsync();

        Assert.Equal([retryRepository.Path], retriedPaths);
    }

    [Fact]
    public void VisibleResults_ReusesCachedProjectionUntilFiltersOrResultsChange()
    {
        var viewModel = CreateViewModel(
            Result("failed", RepositoryResultStatus.Failed),
            Result("updated", RepositoryResultStatus.Updated));

        var firstProjection = viewModel.VisibleResults;
        var secondProjection = viewModel.VisibleResults;

        Assert.Same(firstProjection, secondProjection);

        viewModel.SelectedResultFilter = RepositoryResultFilter.Updated;
        var afterFilterProjection = viewModel.VisibleResults;

        Assert.NotSame(firstProjection, afterFilterProjection);
        Assert.Equal(["updated"], afterFilterProjection.Select(result => result.Name).ToArray());

        viewModel.RepositoryResults.Add(Result("another-updated", RepositoryResultStatus.Updated));
        var afterMutationProjection = viewModel.VisibleResults;

        Assert.NotSame(afterFilterProjection, afterMutationProjection);
        Assert.Equal(["another-updated", "updated"], afterMutationProjection.Select(result => result.Name).ToArray());

        viewModel.RepositoryResults[0] = Result("replacement-updated", RepositoryResultStatus.Updated);
        var afterReplacementProjection = viewModel.VisibleResults;

        Assert.NotSame(afterMutationProjection, afterReplacementProjection);
        Assert.Equal(
            ["another-updated", "replacement-updated", "updated"],
            afterReplacementProjection.Select(result => result.Name).ToArray());
    }

    [Fact]
    public void RepositoryResult_ExposesRetryButtonStateFromRetryPolicy()
    {
        var retryable = Result(
            "retryable",
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
        var blocked = Result(
            "blocked",
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.BlockedUntilAction, DiagnosticSeverity.Error));

        Assert.Equal(RetryActionState.EnabledPrimary, retryable.RetryActionState);
        Assert.True(retryable.CanRetry);
        Assert.Equal(RetryActionState.Disabled, blocked.RetryActionState);
        Assert.False(blocked.CanRetry);
    }

    [Theory]
    [InlineData(RepositoryResultStatus.Failed, "\uE783")]
    [InlineData(RepositoryResultStatus.Warning, "\uE7BA")]
    [InlineData(RepositoryResultStatus.Updated, "\uE896")]
    [InlineData(RepositoryResultStatus.Clean, "\uE73E")]
    public void RepositoryResult_StatusIcon_ReturnsExpectedGlyph(
        RepositoryResultStatus status,
        string expectedGlyph)
    {
        var result = Result(status.ToString(), status);

        Assert.Equal(expectedGlyph, result.StatusIcon);
    }

    [Theory]
    [InlineData(RepositoryResultStatus.Failed, "GitPullerFailedBrush")]
    [InlineData(RepositoryResultStatus.Warning, "GitPullerWarningBrush")]
    [InlineData(RepositoryResultStatus.Updated, "GitPullerUpdatedBrush")]
    [InlineData(RepositoryResultStatus.Clean, "GitPullerCleanBrush")]
    public void RepositoryResult_StatusResourceKey_ReturnsExpectedBrushKey(
        RepositoryResultStatus status,
        string expectedResourceKey)
    {
        var result = Result(status.ToString(), status);

        Assert.Equal(expectedResourceKey, result.StatusResourceKey);
    }

    [Theory]
    [InlineData(RepositoryResultStatus.Failed)]
    [InlineData(RepositoryResultStatus.Warning)]
    [InlineData(RepositoryResultStatus.Updated)]
    [InlineData(RepositoryResultStatus.Clean)]
    public void RepositoryResult_StatusVisualMetadata_RemainsPureViewModelData(RepositoryResultStatus status)
    {
        var result = Result(status.ToString(), status);

        Assert.False(string.IsNullOrWhiteSpace(result.StatusIcon));
        Assert.False(string.IsNullOrWhiteSpace(result.StatusResourceKey));
        Assert.DoesNotContain("Brush", result.StatusIcon, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusVisual_MainPageUsesThemeResourceStatusBadgeTemplates()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");

        Assert.Contains("RepositoryResultStatusBadgeTemplateSelector", xaml, StringComparison.Ordinal);
        Assert.Contains("{ThemeResource GitPullerFailedBrush}", xaml, StringComparison.Ordinal);
        Assert.Contains("{ThemeResource GitPullerWarningBrush}", xaml, StringComparison.Ordinal);
        Assert.Contains("{ThemeResource GitPullerUpdatedBrush}", xaml, StringComparison.Ordinal);
        Assert.Contains("{ThemeResource GitPullerCleanBrush}", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ResourceKeyToBrushConverter", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusVisual_AppResourcesDoesNotRegisterBrushConverter()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Resources", "AppResources.xaml");

        Assert.DoesNotContain("ResourceKeyToBrushConverter", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("xmlns:converters", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void StatusVisual_AppResourcesUseAcceptedPastelDarkPalette()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Resources", "AppResources.xaml");

        Assert.Contains("Color=\"#FF9AA3\"", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Color=\"#F6CF79\"", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Color=\"#A7EC98\"", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Color=\"#A9CFF7\"", xaml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RunStatusVisual_MainPageUsesSemanticIndicatorTemplates()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");

        Assert.Contains("RunStatusIndicatorTemplateSelector", xaml, StringComparison.Ordinal);
        Assert.Contains("RunCompletionStatusIndicator", xaml, StringComparison.Ordinal);
        Assert.Contains("FooterRunStateIndicator", xaml, StringComparison.Ordinal);
        Assert.Contains("{ThemeResource GitPullerWarningBrush}", xaml, StringComparison.Ordinal);
        Assert.Contains("{ThemeResource GitPullerFailedBrush}", xaml, StringComparison.Ordinal);
        Assert.Contains("{ThemeResource GitPullerCanceledBrush}", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void RunStatusVisual_TopAndFooterDoNotHardcodeUpdatedBrush()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var syncBarStart = xaml.IndexOf("x:Name=\"SyncBar\"", StringComparison.Ordinal);
        var syncBarEnd = xaml.IndexOf("Command=\"{Binding RunSyncCommand}\"", syncBarStart, StringComparison.Ordinal);
        var footerStart = xaml.IndexOf("x:Name=\"FooterStatusBar\"", StringComparison.Ordinal);

        Assert.True(syncBarStart >= 0);
        Assert.True(syncBarEnd > syncBarStart);
        Assert.True(footerStart >= 0);

        var syncBarStatusArea = xaml[syncBarStart..syncBarEnd];
        var footerStatusArea = xaml[footerStart..];

        Assert.DoesNotContain("Fill=\"{ThemeResource GitPullerUpdatedBrush}\"", syncBarStatusArea, StringComparison.Ordinal);
        Assert.DoesNotContain("Foreground=\"{ThemeResource GitPullerUpdatedBrush}\"", syncBarStatusArea, StringComparison.Ordinal);
        Assert.DoesNotContain("Fill=\"{ThemeResource GitPullerUpdatedBrush}\"", footerStatusArea, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptedMockupShell_MainPageUsesCustomMockupRegions()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");

        Assert.Contains("x:Name=\"MockupShellRoot\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RepositorySidebar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SyncBar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"StatusFilterBar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ResultTable\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DetailsPane\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"FooterStatusBar\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void RetryableIssues_MainPageExposesFilterSelectionAndBulkRetryControls()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var codeBehind = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml.cs");
        var statusFilterBarStart = xaml.IndexOf("x:Name=\"StatusFilterBar\"", StringComparison.Ordinal);
        var resultTableStart = xaml.IndexOf("x:Name=\"ResultTable\"", StringComparison.Ordinal);
        var listViewStart = xaml.IndexOf("<ListView", resultTableStart, StringComparison.Ordinal);
        var retryCheckBoxStyleStart = xaml.IndexOf("x:Key=\"GitPullerRetryIssueCheckBoxStyle\"", StringComparison.Ordinal);

        Assert.True(statusFilterBarStart >= 0);
        Assert.True(resultTableStart > statusFilterBarStart);
        Assert.True(listViewStart > resultTableStart);
        Assert.True(retryCheckBoxStyleStart >= 0);

        var statusFilterBar = xaml[statusFilterBarStart..resultTableStart];
        var resultTableHeader = xaml[resultTableStart..listViewStart];
        var retryCheckBoxStyleEnd = xaml.IndexOf("</Style>", retryCheckBoxStyleStart, StringComparison.Ordinal);
        Assert.True(retryCheckBoxStyleEnd > retryCheckBoxStyleStart);
        var retryCheckBoxStyle = xaml[retryCheckBoxStyleStart..retryCheckBoxStyleEnd];

        Assert.Contains("RetryableFilterText", xaml, StringComparison.Ordinal);
        Assert.Contains("RetrySelectedIssuesCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("RetrySelectedIssuesButtonText", xaml, StringComparison.Ordinal);
        Assert.Contains("Select all", statusFilterBar, StringComparison.Ordinal);
        Assert.Contains("Clear", statusFilterBar, StringComparison.Ordinal);
        Assert.DoesNotContain("Select all", resultTableHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("Clear", resultTableHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Retry\"", resultTableHeader, StringComparison.Ordinal);
        Assert.DoesNotContain("<ColumnDefinition Width=\"48\" />", resultTableHeader, StringComparison.Ordinal);
        Assert.Contains("RetryIssueCheckBox", xaml, StringComparison.Ordinal);
        Assert.Contains("RetryIssueSelectorHost", xaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"6,0,0,0\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RetryIssueSelectionHighlight\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsHitTestVisible=\"False\"", xaml, StringComparison.Ordinal);
        Assert.Contains("GitPullerRetryIssueCheckBoxStyle", xaml, StringComparison.Ordinal);
        Assert.Contains("ControlTemplate TargetType=\"CheckBox\"", retryCheckBoxStyle, StringComparison.Ordinal);
        Assert.Contains("CheckedBox", retryCheckBoxStyle, StringComparison.Ordinal);
        Assert.Contains("CheckGlyph", retryCheckBoxStyle, StringComparison.Ordinal);
        Assert.Contains("IsRetryableFilterSelected", codeBehind, StringComparison.Ordinal);
        Assert.Contains("RetryableFilterButton_Click", codeBehind, StringComparison.Ordinal);
        Assert.Contains("RetryIssueCheckBox_Checked", codeBehind, StringComparison.Ordinal);
        Assert.Contains("SelectAllRetryableIssuesButton_Click", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ClearSelectedRetryableIssuesButton_Click", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void RepositoryResults_MainPageExposesRowContextMenuForSelectedRepositoryActions()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var codeBehind = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml.cs");
        var resultTableStart = xaml.IndexOf("x:Name=\"ResultTable\"", StringComparison.Ordinal);
        var detailsPaneStart = xaml.IndexOf("x:Name=\"DetailsPane\"", StringComparison.Ordinal);

        Assert.True(resultTableStart >= 0);
        Assert.True(detailsPaneStart > resultTableStart);

        var resultTable = xaml[resultTableStart..detailsPaneStart];

        Assert.DoesNotContain("ContextRequested=", resultTable, StringComparison.Ordinal);
        Assert.Contains("Background=\"Transparent\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("<Grid.ContextFlyout>", resultTable, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RepositoryResultContextFlyout\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("Opening=\"RepositoryResultContextFlyout_Opening\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RepositoryResultOpenFolderMenuItem\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("Text=\"Open folder\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("Click=\"OpenSelectedRepositoryFolderMenuItem_Click\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RepositoryResultOpenRemoteMenuItem\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("Text=\"Open remote\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("Click=\"OpenSelectedRemoteMenuItem_Click\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RepositoryResultRetryMenuItem\"", resultTable, StringComparison.Ordinal);
        Assert.Contains("Click=\"RetrySelectedRepositoryMenuItem_Click\"", resultTable, StringComparison.Ordinal);

        Assert.DoesNotContain("RepositoryResultRow_ContextRequested", codeBehind, StringComparison.Ordinal);
        Assert.Contains("RepositoryResultContextFlyout_Opening", codeBehind, StringComparison.Ordinal);
        Assert.Contains("flyout.Target is FrameworkElement { DataContext: RepositoryResultViewModel repositoryResult }", codeBehind, StringComparison.Ordinal);
        Assert.Contains("RepositoryResultsListView.SelectedItem = repositoryResult", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ViewModel.SelectedResult = repositoryResult", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ViewModel.OpenSelectedRepositoryFolderCommand", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ViewModel.OpenSelectedRemoteCommand", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ViewModel.RetrySelectedCommand", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptedMockupShell_DoesNotUseNavigationViewAsPrimaryShell()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");

        Assert.DoesNotContain("<NavigationView", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("PaneCustomContent", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("AddRepositoryGrid", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void FolderTree_MainPageUsesRuntimeBindingsForTreeViewNodeContent()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var treeTemplateStart = xaml.IndexOf("<TreeView.ItemTemplate>", StringComparison.Ordinal);
        var treeTemplateEnd = xaml.IndexOf("</TreeView.ItemTemplate>", StringComparison.Ordinal);

        Assert.True(treeTemplateStart >= 0);
        Assert.True(treeTemplateEnd > treeTemplateStart);

        var treeTemplate = xaml[treeTemplateStart..treeTemplateEnd];
        Assert.DoesNotContain("x:DataType=\"vm:RepositoryFolderNodeViewModel\"", treeTemplate, StringComparison.Ordinal);
        Assert.DoesNotContain("{x:Bind", treeTemplate, StringComparison.Ordinal);
        Assert.Contains("{Binding Content.Name}", treeTemplate, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptedMockupShell_ExposesSubtleResizablePaneBoundaries()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var codeBehind = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml.cs");

        Assert.Contains("x:Name=\"SidebarResizeHandle\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DetailsResizeHandle\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DetailsColumnResizeHandle\"", xaml, StringComparison.Ordinal);
        Assert.Contains("controls:PaneResizeHandle", xaml, StringComparison.Ordinal);
        Assert.Contains("CursorShape=\"SizeWestEast\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CursorShape=\"SizeNorthSouth\"", xaml, StringComparison.Ordinal);
        Assert.Contains("PointerPressed=\"PaneResizeHandle_PointerPressed\"", xaml, StringComparison.Ordinal);
        Assert.Contains("PointerMoved=\"PaneResizeHandle_PointerMoved\"", xaml, StringComparison.Ordinal);
        Assert.Contains("PointerReleased=\"PaneResizeHandle_PointerReleased\"", xaml, StringComparison.Ordinal);
        var handleCode = ReadRepositoryFile("GitPuller.WinUI", "Controls", "PaneResizeHandle.cs");
        Assert.Contains("ProtectedCursor", handleCode, StringComparison.Ordinal);
        Assert.Contains("InputSystemCursorShape.SizeWestEast", handleCode, StringComparison.Ordinal);
        Assert.Contains("Opacity = 0.35", handleCode, StringComparison.Ordinal);
        Assert.Contains("Opacity = 0.70", handleCode, StringComparison.Ordinal);
        Assert.Contains("ResizeSidebar", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ResizeDetails", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ResizeDetailsColumns", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void ResizeHandles_KeepTransparentHitTargetWithoutSeparateVisualBar()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");

        Assert.Contains("x:Key=\"VerticalPaneResizeHandleStyle\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"HorizontalPaneResizeHandleStyle\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Background=\"Transparent\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"6\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"6\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource VerticalPaneResizeHandleStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource HorizontalPaneResizeHandleStyle}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Border Background=\"{ThemeResource GitPullerAccentBrush}\" />", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ResizeHandles_DoNotRenderVisibleBarsInTheHandleTemplate()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var verticalStyleStart = xaml.IndexOf("x:Key=\"VerticalPaneResizeHandleStyle\"", StringComparison.Ordinal);
        var horizontalStyleStart = xaml.IndexOf("x:Key=\"HorizontalPaneResizeHandleStyle\"", StringComparison.Ordinal);
        Assert.True(verticalStyleStart >= 0);
        Assert.True(horizontalStyleStart > verticalStyleStart);

        var verticalStyle = xaml[verticalStyleStart..horizontalStyleStart];
        var horizontalStyleEnd = xaml.IndexOf("</Style>", horizontalStyleStart, StringComparison.Ordinal);
        Assert.True(horizontalStyleEnd > horizontalStyleStart);
        var horizontalStyle = xaml[horizontalStyleStart..horizontalStyleEnd];

        Assert.Contains("Background=\"Transparent\"", verticalStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("<Border", verticalStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("GitPullerAccentBrush", verticalStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("GitPullerBorderBrush", verticalStyle, StringComparison.Ordinal);

        Assert.Contains("Background=\"Transparent\"", horizontalStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("<Border", horizontalStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("GitPullerAccentBrush", horizontalStyle, StringComparison.Ordinal);
        Assert.DoesNotContain("GitPullerBorderBrush", horizontalStyle, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticsPane_ShowsRetryPolicyAndRecommendedAction()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");

        Assert.Contains("Recommended action", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SelectedResultRetryPolicyText}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SelectedResultRetryPolicyDescription}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SelectedResultSuggestedAction}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticsPane_PresentsRetryGuidanceBeforeLongEvidence()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");

        var retryPolicyIndex = xaml.IndexOf("SelectedResultRetryPolicyText", StringComparison.Ordinal);
        var suggestedActionIndex = xaml.IndexOf("SelectedResultSuggestedAction", StringComparison.Ordinal);
        var evidenceIndex = xaml.IndexOf("SelectedResultEvidence", StringComparison.Ordinal);

        Assert.True(retryPolicyIndex >= 0);
        Assert.True(suggestedActionIndex >= 0);
        Assert.True(evidenceIndex >= 0);
        Assert.True(retryPolicyIndex < evidenceIndex);
        Assert.True(suggestedActionIndex < evidenceIndex);
    }

    [Fact]
    public void DetailsPane_KeepsRetryButtonVisibleAndExplainsDisabledState()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var codeBehind = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml.cs");

        Assert.Contains("SelectedResultRetryToolTipText", xaml, StringComparison.Ordinal);
        Assert.Contains("PrimaryRetrySelectedDetailToolTipTarget", xaml, StringComparison.Ordinal);
        Assert.Contains("SecondaryRetrySelectedDetailToolTipTarget", xaml, StringComparison.Ordinal);
        Assert.Contains(
            "ToolTipService.ToolTip=\"{Binding SelectedResultRetryToolTipText}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains("SelectedResultCanRetry", codeBehind, StringComparison.Ordinal);
        Assert.Contains(".IsEnabled", codeBehind, StringComparison.Ordinal);
        Assert.Contains("PrimaryRetrySelectedDetailToolTipTarget.Visibility", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ViewModel.HasSelectedResult && ViewModel.SelectedResultCanRetry && ViewModel.IsSelectedResultRetryPrimary",
            codeBehind,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ViewModel.HasSelectedResult && ViewModel.SelectedResultCanRetry && ViewModel.IsSelectedResultRetrySecondary",
            codeBehind,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SelectedResultRetryToolTipText_ExplainsBlockedDiagnostic_WhenRetryIsDisabled()
    {
        var repository = Descriptor("Plugins", "BlockedRepo");
        var service = new FakeGitPullerSyncService(LoadResult(repository));
        var viewModel = new MainShellViewModel(TestRoot, service);
        await viewModel.InitializeAsync();
        var result = Result(
            "BlockedRepo",
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.BlockedUntilAction, DiagnosticSeverity.Error));
        viewModel.RepositoryResults.Add(result);
        viewModel.SelectedResult = result;

        Assert.False(viewModel.SelectedResultCanRetry);
        Assert.Contains("blocking", viewModel.SelectedResultRetryToolTipText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SelectedResultRetryToolTipText_ExplainsMissingRunRequest_ForRetryableResult()
    {
        var viewModel = CreateViewModel(
            Result(
                "RetryableWithoutRun",
                RepositoryResultStatus.Failed,
                Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)));

        Assert.False(viewModel.SelectedResultCanRetry);
        Assert.Contains("Run sync once", viewModel.SelectedResultRetryToolTipText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SelectedResultRetryToolTipText_ExplainsNoSelection()
    {
        var viewModel = CreateViewModel();
        viewModel.SelectedResult = null;

        Assert.Contains("Select a repository", viewModel.SelectedResultRetryToolTipText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SelectedResultRetryToolTipText_ExplainsRunningState()
    {
        var repository = Descriptor("Plugins", "RetryWhileRunning");
        var service = new FakeGitPullerSyncService(LoadResult(repository));
        var dispatcher = new QueuedViewModelDispatcher();
        var waitForRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.RetryRepositoryAsyncHandler = async (_, _, _, _) =>
        {
            waitForRun.SetResult();
            await releaseRun.Task;
            return RepoResultFor(
                repository,
                failed: false,
                newCommits: 0,
                diagnostic: null);
        };
        var viewModel = new MainShellViewModel(TestRoot, service, dispatcher);
        await viewModel.InitializeAsync();
        var result = Result(
            "RetryWhileRunning",
            RepositoryResultStatus.Failed,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
        viewModel.RepositoryResults.Add(result);
        viewModel.SelectedResult = result;

        var runTask = viewModel.RetrySelectedAsync();
        await waitForRun.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(viewModel.SelectedResultCanRetry);
        Assert.Contains("sync is running", viewModel.SelectedResultRetryToolTipText, StringComparison.OrdinalIgnoreCase);

        releaseRun.SetResult();
        await FlushUntilCompletedAsync(runTask, dispatcher);
    }

    [Theory]
    [InlineData(RetryPolicy.Recommended, "Retry this repository")]
    [InlineData(RetryPolicy.PossibleAfterCheck, "Review the evidence")]
    [InlineData(RetryPolicy.BlockedUntilAction, "blocking")]
    [InlineData(RetryPolicy.Unknown, "Review the evidence")]
    [InlineData(RetryPolicy.NotApplicable, "does not need")]
    public async Task SelectedResultRetryToolTipText_ProvidesReasonForEveryRetryPolicy(
        RetryPolicy retryPolicy,
        string expectedText)
    {
        var repository = Descriptor("Plugins", retryPolicy.ToString());
        var service = new FakeGitPullerSyncService(LoadResult(repository));
        var viewModel = new MainShellViewModel(TestRoot, service);
        await viewModel.InitializeAsync();
        var result = Result(
            retryPolicy.ToString(),
            retryPolicy == RetryPolicy.NotApplicable ? RepositoryResultStatus.Warning : RepositoryResultStatus.Failed,
            Diagnostic(
                retryPolicy,
                retryPolicy == RetryPolicy.NotApplicable ? DiagnosticSeverity.Warning : DiagnosticSeverity.Error));
        viewModel.RepositoryResults.Add(result);
        viewModel.SelectedResult = result;

        Assert.Contains(expectedText, viewModel.SelectedResultRetryToolTipText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DetailsPane_KeepsActionBarsOutsideScrollableContent()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");

        var diagnosticsScrollerStart = xaml.IndexOf("x:Name=\"DetailsDiagnosticsScroller\"", StringComparison.Ordinal);
        var diagnosticsScrollerEnd = diagnosticsScrollerStart < 0
            ? -1
            : xaml.IndexOf("</ScrollViewer>", diagnosticsScrollerStart, StringComparison.Ordinal);
        var diagnosticsActionBarStart = xaml.IndexOf("x:Name=\"DetailsDiagnosticsActionBar\"", StringComparison.Ordinal);
        var infoScrollerStart = xaml.IndexOf("x:Name=\"DetailsRepositoryInfoScroller\"", StringComparison.Ordinal);
        var infoScrollerEnd = infoScrollerStart < 0
            ? -1
            : xaml.IndexOf("</ScrollViewer>", infoScrollerStart, StringComparison.Ordinal);
        var infoActionBarStart = xaml.IndexOf("x:Name=\"DetailsRepositoryInfoActionBar\"", StringComparison.Ordinal);

        Assert.True(diagnosticsScrollerStart >= 0);
        Assert.True(diagnosticsScrollerEnd > diagnosticsScrollerStart);
        Assert.True(diagnosticsActionBarStart > diagnosticsScrollerEnd);
        Assert.Contains("Grid.Row=\"1\"", xaml[diagnosticsActionBarStart..Math.Min(xaml.Length, diagnosticsActionBarStart + 180)], StringComparison.Ordinal);
        Assert.DoesNotContain("Open folder", xaml[diagnosticsScrollerStart..diagnosticsScrollerEnd], StringComparison.Ordinal);

        Assert.True(infoScrollerStart >= 0);
        Assert.True(infoScrollerEnd > infoScrollerStart);
        Assert.True(infoActionBarStart > infoScrollerEnd);
        Assert.Contains("Grid.Row=\"1\"", xaml[infoActionBarStart..Math.Min(xaml.Length, infoActionBarStart + 180)], StringComparison.Ordinal);
        Assert.DoesNotContain("Open remote", xaml[infoScrollerStart..infoScrollerEnd], StringComparison.Ordinal);
    }

    [Fact]
    public void CanAddRepositoryFromUrl_RequiresSelectedCategory()
    {
        var viewModel = CreateViewModel();
        viewModel.RepositoryUrlToAdd = "https://github.com/example/very-long-repository-name.git";

        Assert.False(viewModel.CanAddRepositoryFromUrl);

        viewModel.SelectedCategory = viewModel.Categories.Single(category => category.Name == "Plugins");

        Assert.True(viewModel.CanAddRepositoryFromUrl);
    }

    [Fact]
    public async Task AppSettingsService_PersistsSelectedRootAndDeduplicatedRecentRoots()
    {
        var settingsPath = Path.Combine(TestRoot, "app-settings", Guid.NewGuid().ToString("N"), "appsettings.json");
        var rootA = Path.Combine(TestRoot, "libraries", "A");
        var rootB = Path.Combine(TestRoot, "libraries", "B");
        var service = new JsonAppSettingsService(settingsPath);

        await service.SaveAsync(
            new AppSettings(
                rootA,
                [rootA, rootB, rootA.ToUpperInvariant(), " "]),
            CancellationToken.None);

        var loaded = await service.LoadAsync(CancellationToken.None);

        Assert.Equal(Path.GetFullPath(rootA), loaded.SelectedLibraryRoot);
        Assert.Equal(
            [Path.GetFullPath(rootA), Path.GetFullPath(rootB)],
            loaded.RecentLibraryRoots);
    }

    [Fact]
    public void RunStateStore_RoundTripsReadableRunStateJson()
    {
        var libraryRoot = Path.Combine(TestRoot, "run-state", Guid.NewGuid().ToString("N"));
        var completedAt = new DateTimeOffset(2026, 5, 30, 11, 30, 0, TimeSpan.Zero);
        var store = new JsonRunStateStore();
        var state = new PersistedRunState
        {
            LibraryRoot = libraryRoot,
            Status = PersistedRunStatus.Completed,
            StartedAt = completedAt.AddMinutes(-2),
            CompletedAt = completedAt,
            CompletedRepositories = 1,
            TotalRepositories = 1,
            Message = "Sync completed.",
            LatestReportPath = Path.Combine(libraryRoot, GitPullerReportWriter.LatestReportFileName),
            RepositoryResults =
            [
                new PersistedRepositoryResult
                {
                    Name = "RoundTripRepo",
                    Category = "Plugins",
                    Path = Path.Combine(libraryRoot, "Plugins", "RoundTripRepo"),
                    RemoteUrl = "https://github.com/example/RoundTripRepo.git",
                    Status = RepositoryResultStatus.Updated,
                    NewCommitsCount = 4,
                    ElapsedMilliseconds = 1250,
                    CompletedAt = completedAt,
                    LogLines = ["git fetch --all"]
                }
            ]
        };

        store.Save(state);
        var loaded = store.Load(libraryRoot);
        var json = File.ReadAllText(JsonRunStateStore.GetRunStatePath(libraryRoot));

        Assert.NotNull(loaded);
        Assert.Equal(PersistedRunStatus.Completed, loaded.Status);
        Assert.Equal("RoundTripRepo", Assert.Single(loaded.RepositoryResults).Name);
        Assert.Contains("\"status\": \"completed\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void RunStateStore_NormalizesMalformedRepositoryResults()
    {
        var libraryRoot = Path.Combine(TestRoot, "run-state", Guid.NewGuid().ToString("N"));
        var runStatePath = JsonRunStateStore.GetRunStatePath(libraryRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(runStatePath)!);
        File.WriteAllText(
            runStatePath,
            $$"""
            {
              "libraryRoot": "{{libraryRoot.Replace("\\", "\\\\")}}",
              "status": "completed",
              "startedAt": "2026-05-30T11:28:00+00:00",
              "completedAt": "2026-05-30T11:30:00+00:00",
              "completedRepositories": 1,
              "totalRepositories": 1,
              "message": "Sync completed.",
              "repositoryResults": null
            }
            """);
        var store = new JsonRunStateStore();

        var loaded = store.Load(libraryRoot);

        Assert.NotNull(loaded);
        Assert.Empty(loaded.RepositoryResults);
    }

    [Fact]
    public async Task InitializeAsync_UsesSavedLibraryRootBeforeDefaultRoot()
    {
        var savedRoot = Path.Combine(TestRoot, "saved-root");
        var defaultRoot = Path.Combine(TestRoot, "default-root");
        var loadedRepository = new RepositoryDescriptor(
            Path.Combine(savedRoot, "Plugins", "LoadedRepo"),
            "LoadedRepo",
            "Plugins",
            "https://github.com/example/LoadedRepo.git");
        var loadResult = new GitPullerLibraryLoadResult(
            savedRoot,
            new GitPullerOptions(),
            new RepositoryInventory(savedRoot, [loadedRepository]),
            [],
            ["Plugins"]);
        var service = new FakeGitPullerSyncService(loadResult);
        var appSettings = new FakeAppSettingsService(
            new AppSettings(savedRoot, [defaultRoot, savedRoot]));
        string? requestedRoot = null;
        service.LoadLibraryAsyncHandler = (libraryRoot, _) =>
        {
            requestedRoot = libraryRoot;
            return Task.FromResult(loadResult);
        };
        var viewModel = new MainShellViewModel(defaultRoot, service, appSettingsService: appSettings);

        await viewModel.InitializeAsync();

        Assert.Equal(Path.GetFullPath(savedRoot), requestedRoot);
        Assert.Equal(Path.GetFullPath(savedRoot), viewModel.LibraryRoot);
        Assert.Equal(
            [Path.GetFullPath(savedRoot), Path.GetFullPath(defaultRoot)],
            viewModel.RecentLibraryRoots);
    }

    [Fact]
    public async Task InitializeAsync_WhenInitialLoadFails_AllowsRetry()
    {
        var root = Path.Combine(TestRoot, "retry-initialize-root");
        var loadedRepository = new RepositoryDescriptor(
            Path.Combine(root, "Plugins", "LoadedRepo"),
            "LoadedRepo",
            "Plugins",
            "https://github.com/example/LoadedRepo.git");
        var loadResult = new GitPullerLibraryLoadResult(
            root,
            new GitPullerOptions(),
            new RepositoryInventory(root, [loadedRepository]),
            [],
            ["Plugins"]);
        var service = new FakeGitPullerSyncService(loadResult);
        var loadAttempts = 0;
        service.LoadLibraryAsyncHandler = (_, _) =>
        {
            loadAttempts++;
            if (loadAttempts == 1)
            {
                throw new IOException("Initial load failed.");
            }

            return Task.FromResult(loadResult);
        };
        var viewModel = new MainShellViewModel(root, service);

        await viewModel.InitializeAsync();
        await viewModel.InitializeAsync();

        Assert.Equal(2, service.LoadCallCount);
        Assert.False(viewModel.HasRunError);
        Assert.Equal(["Plugins"], viewModel.Categories.Select(category => category.Name).ToArray());
        Assert.Contains("Ready to run 1 repositories", viewModel.CurrentProgressMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_LoadsNewRootClearsRunStateAndPersistsRecentRoots()
    {
        var initialRoot = Path.Combine(TestRoot, "root-a");
        var newRoot = Path.Combine(TestRoot, "root-b");
        var oldResult = Result("OldRepo", RepositoryResultStatus.Failed);
        var newRepository = new RepositoryDescriptor(
            Path.Combine(newRoot, "Tools", "NewRepo"),
            "NewRepo",
            "Tools",
            "https://github.com/example/NewRepo.git");
        var loadResult = new GitPullerLibraryLoadResult(
            newRoot,
            new GitPullerOptions(),
            new RepositoryInventory(newRoot, [newRepository]),
            [],
            ["Tools"]);
        var service = new FakeGitPullerSyncService(loadResult);
        var appSettings = new FakeAppSettingsService(new AppSettings(initialRoot, [initialRoot]));
        var viewModel = new MainShellViewModel(
            initialRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(initialRoot, "Plugins"), 1, 1)],
            [oldResult],
            [RemovedRepositoryViewModel.FromRecord(RemovedRecord("RemovedOld", initialRoot), _ => true, _ => false)],
            service,
            appSettingsService: appSettings);
        viewModel.SelectedResult = oldResult;

        await viewModel.ChangeLibraryRootAsync(newRoot);

        Assert.Equal(Path.GetFullPath(newRoot), viewModel.LibraryRoot);
        Assert.Empty(viewModel.RepositoryResults);
        Assert.Null(viewModel.SelectedResult);
        Assert.Empty(viewModel.RemovedRepositories);
        Assert.Equal(["Tools"], viewModel.Categories.Select(category => category.Name).ToArray());
        Assert.Equal(Path.GetFullPath(newRoot), appSettings.SavedSettings?.SelectedLibraryRoot);
        Assert.Equal(
            [Path.GetFullPath(newRoot), Path.GetFullPath(initialRoot)],
            appSettings.SavedSettings?.RecentLibraryRoots);
        Assert.Equal(1, service.LoadCallCount);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_RestoresPersistedRunStateForNewRoot()
    {
        var initialRoot = Path.Combine(TestRoot, "root-persisted-old");
        var newRoot = Path.Combine(TestRoot, "root-persisted-new");
        var repository = new RepositoryDescriptor(
            Path.Combine(newRoot, "Tools", "PersistedRepo"),
            "PersistedRepo",
            "Tools",
            "https://github.com/example/PersistedRepo.git");
        var loadResult = new GitPullerLibraryLoadResult(
            newRoot,
            new GitPullerOptions(),
            new RepositoryInventory(newRoot, [repository]),
            [],
            ["Tools"]);
        var completedAt = new DateTimeOffset(2026, 5, 30, 12, 0, 0, TimeSpan.Zero);
        var result = RepoResultFor(repository, failed: false, newCommits: 2, diagnostic: null);
        result.CompletedAt = completedAt;
        var runStateStore = new FakeRunStateStore
        {
            LoadedState = new PersistedRunState
            {
                LibraryRoot = newRoot,
                Status = PersistedRunStatus.Completed,
                StartedAt = completedAt.AddMinutes(-2),
                CompletedAt = completedAt,
                CompletedRepositories = 1,
                TotalRepositories = 1,
                Message = "Sync completed.",
                RepositoryResults = [PersistedRepositoryResult.FromViewModel(RepositoryResultViewModel.FromResult(result, repository))]
            }
        };
        var service = new FakeGitPullerSyncService(loadResult);
        var viewModel = new MainShellViewModel(
            initialRoot,
            service,
            appSettingsService: new FakeAppSettingsService(new AppSettings(initialRoot, [initialRoot])),
            runStateStore: runStateStore);

        await viewModel.ChangeLibraryRootAsync(newRoot);

        var restored = Assert.Single(viewModel.RepositoryResults);
        Assert.Equal("PersistedRepo", restored.Name);
        Assert.Equal("Sync completed.", viewModel.CurrentProgressMessage);
        Assert.Equal("Completed", viewModel.RunCompletionStatusText);
        Assert.Equal(RunStatusIndicatorKind.Completed, viewModel.RunCompletionStatusIndicator.Kind);
        Assert.Equal(RunStatusIndicatorKind.Completed, viewModel.FooterRunStateIndicator.Kind);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_WhenCandidateLoadFails_KeepsPreviousRootResultsAndDoesNotPersist()
    {
        var initialRoot = Path.Combine(TestRoot, "root-load-old");
        var newRoot = Path.Combine(TestRoot, "root-load-fail");
        var oldResult = Result("OldRepo", RepositoryResultStatus.Failed);
        var removed = RemovedRepositoryViewModel.FromRecord(
            RemovedRecord("RemovedOld", initialRoot),
            _ => true,
            _ => false);
        var service = new FakeGitPullerSyncService(new GitPullerLibraryLoadResult(
            initialRoot,
            new GitPullerOptions(),
            new RepositoryInventory(initialRoot, []),
            [],
            ["Plugins"]));
        service.LoadLibraryAsyncHandler = (_, _) =>
            throw new IOException("Candidate load failed.");
        var appSettings = new FakeAppSettingsService(new AppSettings(initialRoot, [initialRoot]));
        var viewModel = new MainShellViewModel(
            initialRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(initialRoot, "Plugins"), 1, 1)],
            [oldResult],
            [removed],
            service,
            appSettingsService: appSettings);
        viewModel.SelectedResult = oldResult;

        await viewModel.ChangeLibraryRootAsync(newRoot);

        Assert.Equal(Path.GetFullPath(initialRoot), viewModel.LibraryRoot);
        Assert.Same(oldResult, Assert.Single(viewModel.RepositoryResults));
        Assert.Same(oldResult, viewModel.SelectedResult);
        Assert.Same(removed, Assert.Single(viewModel.RemovedRepositories));
        Assert.Equal(["Plugins"], viewModel.Categories.Select(category => category.Name).ToArray());
        Assert.Equal([Path.GetFullPath(initialRoot)], viewModel.RecentLibraryRoots);
        Assert.Null(appSettings.SavedSettings);
        Assert.Equal(0, appSettings.SaveCallCount);
        Assert.Equal(1, service.LoadCallCount);
        Assert.True(viewModel.HasRunError);
        Assert.Contains("Candidate load failed", viewModel.RunErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_WhenSettingsSaveFails_KeepsPreviousRootResultsAndDoesNotMutateRecentRoots()
    {
        var initialRoot = Path.Combine(TestRoot, "root-save-old");
        var newRoot = Path.Combine(TestRoot, "root-save-fail");
        var oldResult = Result("OldRepo", RepositoryResultStatus.Failed);
        var newRepository = new RepositoryDescriptor(
            Path.Combine(newRoot, "Tools", "NewRepo"),
            "NewRepo",
            "Tools",
            "https://github.com/example/NewRepo.git");
        var loadResult = new GitPullerLibraryLoadResult(
            newRoot,
            new GitPullerOptions(),
            new RepositoryInventory(newRoot, [newRepository]),
            [],
            ["Tools"]);
        var service = new FakeGitPullerSyncService(loadResult);
        var appSettings = new FakeAppSettingsService(new AppSettings(initialRoot, [initialRoot]))
        {
            ThrowOnSave = true
        };
        var viewModel = new MainShellViewModel(
            initialRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(initialRoot, "Plugins"), 1, 1)],
            [oldResult],
            [],
            service,
            appSettingsService: appSettings);
        viewModel.SelectedResult = oldResult;

        await viewModel.ChangeLibraryRootAsync(newRoot);

        Assert.Equal(Path.GetFullPath(initialRoot), viewModel.LibraryRoot);
        Assert.Same(oldResult, Assert.Single(viewModel.RepositoryResults));
        Assert.Same(oldResult, viewModel.SelectedResult);
        Assert.Equal(["Plugins"], viewModel.Categories.Select(category => category.Name).ToArray());
        Assert.Equal([Path.GetFullPath(initialRoot)], viewModel.RecentLibraryRoots);
        Assert.Null(appSettings.SavedSettings);
        Assert.Equal(1, appSettings.SaveCallCount);
        Assert.Equal(1, service.LoadCallCount);
        Assert.True(viewModel.HasRunError);
        Assert.Contains("Injected app settings save failure", viewModel.RunErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_WhenActivationFailsTwice_CompensatesSettingsWithoutCanceledToken()
    {
        var initialRoot = Path.Combine(TestRoot, "root-activation-old");
        var newRoot = Path.Combine(TestRoot, "root-activation-fail");
        var oldResult = Result("OldRepo", RepositoryResultStatus.Failed);
        var candidate = new GitPullerLibraryLoadResult(
            newRoot,
            new GitPullerOptions(),
            new RepositoryInventory(newRoot, [Descriptor("Tools", "NewRepo")]),
            [],
            ["Tools"]);
        var service = new FakeGitPullerSyncService(candidate);
        var appSettings = new FakeAppSettingsService(new AppSettings(initialRoot, [initialRoot]));
        using var cancellationTokenSource = new CancellationTokenSource();
        service.TryActivateLibraryHandler = _ =>
        {
            if (service.ActivateCallCount == 2)
            {
                cancellationTokenSource.Cancel();
            }

            return false;
        };
        var viewModel = new MainShellViewModel(
            initialRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(initialRoot, "Plugins"), 1, 1)],
            [oldResult],
            [],
            service,
            appSettingsService: appSettings);

        await viewModel.ChangeLibraryRootAsync(newRoot, cancellationTokenSource.Token);

        Assert.Equal(2, service.LoadCallCount);
        Assert.Equal(2, service.ActivateCallCount);
        Assert.Equal(2, service.DiscardCandidateCallCount);
        Assert.Equal(2, appSettings.SaveCallCount);
        Assert.True(appSettings.SaveCancellationTokens[0].CanBeCanceled);
        Assert.False(appSettings.SaveCancellationTokens[1].CanBeCanceled);
        Assert.Equal(Path.GetFullPath(initialRoot), appSettings.Settings.SelectedLibraryRoot);
        Assert.Equal([Path.GetFullPath(initialRoot)], appSettings.Settings.RecentLibraryRoots);
        Assert.Equal(Path.GetFullPath(initialRoot), viewModel.LibraryRoot);
        Assert.Same(oldResult, Assert.Single(viewModel.RepositoryResults));
        Assert.Equal([Path.GetFullPath(initialRoot)], viewModel.RecentLibraryRoots);
        Assert.True(viewModel.HasRunError);
        Assert.Contains("changed while it was being activated", viewModel.RunErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_CancellationAfterActivation_CommitsPreparedStateWithoutAnotherAwait()
    {
        var initialRoot = Path.Combine(TestRoot, "root-post-activation-old");
        var newRoot = Path.Combine(TestRoot, "root-post-activation-new");
        var repository = new RepositoryDescriptor(
            Path.Combine(newRoot, "Tools", "NewRepo"),
            "NewRepo",
            "Tools",
            "https://github.com/example/NewRepo.git");
        var candidate = new GitPullerLibraryLoadResult(
            newRoot,
            new GitPullerOptions(),
            new RepositoryInventory(newRoot, [repository]),
            [],
            ["Tools"]);
        var service = new FakeGitPullerSyncService(candidate);
        var appSettings = new FakeAppSettingsService(new AppSettings(initialRoot, [initialRoot]));
        var runStateStore = new FakeRunStateStore();
        using var cancellationTokenSource = new CancellationTokenSource();
        service.TryActivateLibraryHandler = _ =>
        {
            Assert.NotEqual(0, runStateStore.LoadThreadId);
            Assert.Equal(1, appSettings.SaveCallCount);
            cancellationTokenSource.Cancel();
            return true;
        };
        var viewModel = new MainShellViewModel(
            initialRoot,
            service,
            appSettingsService: appSettings,
            runStateStore: runStateStore);

        await viewModel.ChangeLibraryRootAsync(newRoot, cancellationTokenSource.Token);

        Assert.True(cancellationTokenSource.IsCancellationRequested);
        Assert.Equal(1, service.ActivateCallCount);
        Assert.Equal(0, service.DiscardCandidateCallCount);
        Assert.Equal(Path.GetFullPath(newRoot), viewModel.LibraryRoot);
        Assert.Equal(["Tools"], viewModel.Categories.Select(category => category.Name).ToArray());
        Assert.Equal(Path.GetFullPath(newRoot), appSettings.Settings.SelectedLibraryRoot);
        Assert.Equal(
            [Path.GetFullPath(newRoot), Path.GetFullPath(initialRoot)],
            viewModel.RecentLibraryRoots);
        Assert.False(viewModel.HasRunError);
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_DoesNothingWhileSyncIsRunning()
    {
        var initialRoot = Path.Combine(TestRoot, "busy-root");
        var newRoot = Path.Combine(TestRoot, "ignored-root");
        var service = new FakeGitPullerSyncService(new GitPullerLibraryLoadResult(
            initialRoot,
            new GitPullerOptions(),
            new RepositoryInventory(initialRoot, []),
            [],
            ["Plugins"]));
        var appSettings = new FakeAppSettingsService(new AppSettings(initialRoot, [initialRoot]));
        var viewModel = new MainShellViewModel(initialRoot, service, appSettingsService: appSettings);
        var releaseRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.RunAllAsyncHandler = async (_, _, _) =>
        {
            await releaseRun.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return new GitPullerRunResult { RepositoryResults = [] };
        };

        var runTask = viewModel.RunSyncAsync();

        Assert.True(viewModel.IsRunning);
        await viewModel.ChangeLibraryRootAsync(newRoot);

        Assert.Equal(initialRoot, viewModel.LibraryRoot);
        Assert.Null(appSettings.SavedSettings);

        releaseRun.SetResult();
        await runTask;
    }

    [Fact]
    public async Task ChangeLibraryRootAsync_BlankRootReportsErrorAndDoesNotPersist()
    {
        var initialRoot = Path.Combine(TestRoot, "blank-root");
        var service = new FakeGitPullerSyncService(new GitPullerLibraryLoadResult(
            initialRoot,
            new GitPullerOptions(),
            new RepositoryInventory(initialRoot, []),
            [],
            ["Plugins"]));
        var appSettings = new FakeAppSettingsService(new AppSettings(initialRoot, [initialRoot]));
        var viewModel = new MainShellViewModel(initialRoot, service, appSettingsService: appSettings);

        await viewModel.ChangeLibraryRootAsync("   ");

        Assert.Equal(initialRoot, viewModel.LibraryRoot);
        Assert.True(viewModel.HasRunError);
        Assert.Contains("Library root is required", viewModel.RunErrorMessage, StringComparison.Ordinal);
        Assert.Null(appSettings.SavedSettings);
        Assert.Equal(0, service.LoadCallCount);
    }

    [Fact]
    public void LibraryRootChrome_MainPageShowsRootOnlyInSidebarAndProvidesChangeActions()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var codeBehind = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml.cs");

        Assert.Equal(1, CountOccurrences(xaml, "Text=\"Library root\""));
        Assert.Contains("x:Name=\"LibraryRootHeader\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ChangeLibraryRootButton_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanChangeLibraryRoot}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("OpenLibraryRootButton", xaml, StringComparison.Ordinal);
        Assert.True(xaml.IndexOf("Text=\"Last sync\"", StringComparison.Ordinal) < xaml.IndexOf("Command=\"{Binding RunSyncCommand}\"", StringComparison.Ordinal));
        Assert.Contains("FolderPicker", codeBehind, StringComparison.Ordinal);
        Assert.True(File.Exists(RepositoryPath("GitPuller.WinUI", "Views", "Dialogs", "ChangeLibraryRootDialog.xaml.cs")));
    }

    [Fact]
    public void AddRepositoryDialog_UsesCategoryDropdownOptionalFolderNameAndNoRootInput()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "Dialogs", "AddRepositoryDialog.xaml");
        var codeBehind = ReadRepositoryFile("GitPuller.WinUI", "Views", "Dialogs", "AddRepositoryDialog.xaml.cs");

        Assert.Contains("Title=\"Add repository\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Add repository from URL", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"Library root\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"UrlBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CategoryBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NewCategoryButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"FolderBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Optional", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"FolderHelpIcon\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Target path preview", xaml, StringComparison.Ordinal);
        Assert.Contains("Current library root", xaml, StringComparison.Ordinal);
        Assert.Contains("TextWrapping=\"Wrap\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CloneRepositoryAsync", codeBehind, StringComparison.Ordinal);
        Assert.Contains("UrlBox.Text = viewModel.AddRepositoryUrl", codeBehind, StringComparison.Ordinal);
        Assert.Contains("FolderBox.Text = viewModel.AddRepositoryFolderName", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CurrentRootText.Text = viewModel.LibraryRoot", codeBehind, StringComparison.Ordinal);
        Assert.Contains(nameof(MainShellViewModel.CanCloneRepository), codeBehind, StringComparison.Ordinal);
        Assert.Contains("PreviewText.Text = viewModel.AddRepositoryTargetPathPreview", codeBehind, StringComparison.Ordinal);
        Assert.Contains("DiagnosticTitleText.Text = viewModel.AddRepositoryDiagnosticTitle", codeBehind, StringComparison.Ordinal);
        Assert.Contains("DiagnosticExplanationText.Text = viewModel.AddRepositoryDiagnosticExplanation", codeBehind, StringComparison.Ordinal);
        Assert.Contains("DiagnosticEvidenceText.Text = viewModel.AddRepositoryDiagnosticEvidence", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ErrorBar.IsOpen = viewModel.HasAddRepositoryError", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ErrorBar.Message = viewModel.AddRepositoryErrorMessage", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void ChangeLibraryRootDialog_HasDedicatedViewFiles()
    {
        Assert.True(File.Exists(RepositoryPath("GitPuller.WinUI", "Views", "Dialogs", "ChangeLibraryRootDialog.xaml")));
        Assert.True(File.Exists(RepositoryPath("GitPuller.WinUI", "Views", "Dialogs", "ChangeLibraryRootDialog.xaml.cs")));
    }

    [Fact]
    public void LibraryRootDialogState_BlankRootDisablesSubmitAndShowsRequiredMessage()
    {
        var state = LibraryRootDialogState.Create(
            "   ",
            canChangeLibraryRoot: true,
            hasRunError: false,
            runErrorMessage: null);

        Assert.False(state.IsPrimaryButtonEnabled);
        Assert.True(state.IsErrorOpen);
        Assert.Equal("Library root is required.", state.ErrorMessage);
    }

    [Fact]
    public void LibraryRootDialogState_RunErrorShowsRunMessageWhenRootIsPresent()
    {
        var state = LibraryRootDialogState.Create(
            @"E:\Repos",
            canChangeLibraryRoot: true,
            hasRunError: true,
            runErrorMessage: "Candidate load failed");

        Assert.True(state.IsPrimaryButtonEnabled);
        Assert.True(state.IsErrorOpen);
        Assert.Equal("Candidate load failed", state.ErrorMessage);
    }

    [Fact]
    public void LibraryRootDialogState_LocalErrorShowsPickerFailureWithoutEnablingBlankRoot()
    {
        var state = LibraryRootDialogState.Create(
            string.Empty,
            canChangeLibraryRoot: true,
            hasRunError: false,
            runErrorMessage: null,
            localErrorMessage: "Folder picker failed");

        Assert.False(state.IsPrimaryButtonEnabled);
        Assert.True(state.IsErrorOpen);
        Assert.Equal("Folder picker failed", state.ErrorMessage);
    }

    [Fact]
    public void LibraryRootDialogState_RunErrorTakesPriorityOverStaleLocalError()
    {
        var state = LibraryRootDialogState.Create(
            @"E:\Repos",
            canChangeLibraryRoot: true,
            hasRunError: true,
            runErrorMessage: "Candidate load failed",
            localErrorMessage: "Folder picker failed");

        Assert.True(state.IsPrimaryButtonEnabled);
        Assert.True(state.IsErrorOpen);
        Assert.Equal("Candidate load failed", state.ErrorMessage);
    }

    [Fact]
    public void RemovedRepository_CanRestoreOnlyWhenRemovedPathExistsAndOriginalPathIsFree()
    {
        var record = new RemovedRepositoryRecord
        {
            Name = "DeletedRepo",
            Category = "Plugins",
            RemovedPath = Path.Combine(TestRoot, ".mygitpuller", "removed", "Plugins", "DeletedRepo"),
            OriginalPath = Path.Combine(TestRoot, "Plugins", "DeletedRepo"),
            RemoteUrl = "https://github.com/example/deleted-repo.git",
            RemovedAt = DateTimeOffset.UtcNow
        };

        var restorable = RemovedRepositoryViewModel.FromRecord(
            record,
            path => path == record.RemovedPath,
            path => path != record.OriginalPath);
        var missingRemovedFolder = RemovedRepositoryViewModel.FromRecord(
            record,
            _ => false,
            _ => false);
        var occupiedOriginalPath = RemovedRepositoryViewModel.FromRecord(
            record,
            path => path == record.RemovedPath,
            _ => true);

        Assert.True(restorable.CanRestore);
        Assert.False(missingRemovedFolder.CanRestore);
        Assert.False(occupiedOriginalPath.CanRestore);
    }

    [Fact]
    public void CategoryNavigationItems_ProjectsAllRepositoriesAndCategoriesFromSharedCollection()
    {
        var viewModel = CreateViewModel(
            Result("failed", RepositoryResultStatus.Failed),
            Result("updated", RepositoryResultStatus.Updated),
            Result("testing", RepositoryResultStatus.Updated, category: "Testing"));
        var addedCategory = new CategoryNavigationItemViewModel("Testing", @"E:\FF14\Repos\MyRepos\Testing", 0, 0);

        viewModel.Categories.Add(addedCategory);

        Assert.True(viewModel.CategoryNavigationItems[0].IsAllRepositories);
        Assert.Equal("All repositories", viewModel.CategoryNavigationItems[0].Name);
        Assert.Same(addedCategory, viewModel.CategoryNavigationItems.Single(item => item.Name == "Testing"));

        viewModel.SelectedNavigationItem = addedCategory;

        Assert.Same(addedCategory, viewModel.SelectedCategory);
        Assert.Equal(["testing"], viewModel.VisibleResults.Select(result => result.Name).ToArray());

        viewModel.SelectedNavigationItem = viewModel.CategoryNavigationItems[0];

        Assert.Null(viewModel.SelectedCategory);
        Assert.Equal(3, viewModel.VisibleResults.Count);
    }

    [Fact]
    public async Task RepositoryTree_BuildsNestedFoldersWithAggregateCounts()
    {
        var viewModel = await CreateHierarchicalTreeViewModelAsync();

        var treeNodes = GetRequiredListProperty(viewModel, "RepositoryTreeNodes");
        Assert.Equal(4, treeNodes.Count);

        var allRepositoriesNode = treeNodes[0];
        Assert.True(GetRequiredPropertyValue<bool>(allRepositoriesNode, "IsAllRepositories"));
        Assert.Equal("All repositories", GetRequiredPropertyValue<string>(allRepositoriesNode, "Name"));
        Assert.Equal(5, GetRequiredPropertyValue<int>(allRepositoriesNode, "RepositoryCount"));
        Assert.Equal(2, GetRequiredPropertyValue<int>(allRepositoriesNode, "AttentionCount"));

        var dalamudNode = treeNodes[1];
        Assert.Equal("Dalamud Plugins", GetRequiredPropertyValue<string>(dalamudNode, "Name"));
        Assert.Equal("Dalamud Plugins", GetRequiredPropertyValue<string>(dalamudNode, "FullCategoryName"));
        Assert.Equal(Path.Combine(TestRoot, "Dalamud Plugins"), GetRequiredPropertyValue<string>(dalamudNode, "FullPath"));
        Assert.Equal("Dalamud Plugins (2 repos)", GetRequiredPropertyValue<string>(dalamudNode, "DisplayName"));
        Assert.Equal("1 repository needs review", GetRequiredPropertyValue<string>(dalamudNode, "AttentionText"));

        var dalamudChildren = GetRequiredListProperty(dalamudNode, "Children");
        Assert.Equal(["CombatReborn", "Punish"], dalamudChildren.Select(child => GetRequiredPropertyValue<string>(child, "Name")).ToArray());
        Assert.All(dalamudChildren, child => Assert.Equal(1, GetRequiredPropertyValue<int>(child, "RepositoryCount")));

        var ff14Node = treeNodes[2];
        Assert.Equal("FF14_CS", GetRequiredPropertyValue<string>(ff14Node, "Name"));
        Assert.Equal(2, GetRequiredPropertyValue<int>(ff14Node, "RepositoryCount"));
        Assert.Equal(1, GetRequiredPropertyValue<int>(ff14Node, "AttentionCount"));
        var ff14Children = GetRequiredListProperty(ff14Node, "Children");
        var chronofoilNode = Assert.Single(ff14Children, child =>
            GetRequiredPropertyValue<bool>(child, "IsFolder"));
        Assert.Equal("ProjectChronofoil", GetRequiredPropertyValue<string>(chronofoilNode, "Name"));
        Assert.Equal("FF14_CS/ProjectChronofoil", GetRequiredPropertyValue<string>(chronofoilNode, "FullCategoryName"));

        var ff14RepositoryNode = Assert.Single(ff14Children, child =>
            GetRequiredPropertyValue<bool>(child, "IsRepository"));
        Assert.Equal("FF14_CS", GetRequiredPropertyValue<string>(ff14RepositoryNode, "Name"));
        Assert.Equal(Path.Combine(TestRoot, "FF14_CS", "FF14_CS"), GetRequiredPropertyValue<string>(ff14RepositoryNode, "FullPath"));
    }

    [Fact]
    public async Task RepositoryTree_AddsRepositoryLeavesBelowCategoryFolders()
    {
        var viewModel = await CreateHierarchicalTreeViewModelAsync();

        var combatNode = FindTreeNode(viewModel, "Dalamud Plugins/CombatReborn");
        var children = GetRequiredListProperty(combatNode, "Children");

        Assert.Contains(children, child =>
            GetRequiredPropertyValue<bool>(child, "IsRepository")
            && GetRequiredPropertyValue<string>(child, "Name") == "CombatReborn");
    }

    [Fact]
    public async Task SelectRepositoryTreeNode_SelectsMatchingResultWithoutChangingFolderFilter()
    {
        var viewModel = await CreateHierarchicalTreeViewModelAsync();
        var folderNode = FindTreeNode(viewModel, "Dalamud Plugins");
        SetRequiredPropertyValue(viewModel, "SelectedFolderNode", folderNode);
        var repoNode = FindRepositoryTreeNode(viewModel, "CombatReborn");

        viewModel.SelectRepositoryTreeNode(repoNode);

        Assert.Equal("Dalamud Plugins", viewModel.SelectedCategoryName);
        Assert.Equal(["CombatReborn", "Punish"], viewModel.VisibleResults.Select(result => result.Name).ToArray());
        Assert.Equal("CombatReborn", viewModel.SelectedResultName);
    }

    [Fact]
    public async Task SelectedFolderNode_WhenChildFolderSelected_FiltersExactSubtreeAndUpdatesSelectedCategoryName()
    {
        var viewModel = await CreateHierarchicalTreeViewModelAsync();

        var childNode = FindTreeNode(viewModel, "Dalamud Plugins/CombatReborn");
        SetRequiredPropertyValue(viewModel, "SelectedFolderNode", childNode);

        Assert.Equal("Dalamud Plugins/CombatReborn", viewModel.SelectedCategoryName);
        Assert.Equal(["CombatReborn"], viewModel.VisibleResults.Select(result => result.Name).ToArray());
    }

    [Fact]
    public async Task SelectedFolderNode_WhenChildFolderSelected_UpdatesAddRepositoryCategory()
    {
        var viewModel = await CreateHierarchicalTreeViewModelAsync();
        viewModel.RepositoryUrlToAdd = "https://github.com/example/new-plugin.git";

        var childNode = FindTreeNode(viewModel, "Dalamud Plugins/CombatReborn");
        SetRequiredPropertyValue(viewModel, "SelectedFolderNode", childNode);

        Assert.NotNull(viewModel.SelectedCategory);
        Assert.Equal("Dalamud Plugins/CombatReborn", viewModel.SelectedCategory.Name);
        Assert.True(viewModel.CanAddRepositoryFromUrl);

        viewModel.BeginAddRepository();

        Assert.Equal("Dalamud Plugins/CombatReborn", viewModel.AddRepositoryCategoryName);

        SetRequiredPropertyValue(viewModel, "SelectedFolderNode", viewModel.RepositoryTreeNodes[0]);

        Assert.Null(viewModel.SelectedCategory);
        Assert.False(viewModel.CanAddRepositoryFromUrl);
    }

    [Fact]
    public async Task SelectedFolderNode_WhenParentFolderSelected_FiltersDescendants()
    {
        var viewModel = await CreateHierarchicalTreeViewModelAsync();
        viewModel.ShowCleanRepositories = true;

        var parentNode = FindTreeNode(viewModel, "Dalamud Plugins");
        SetRequiredPropertyValue(viewModel, "SelectedFolderNode", parentNode);

        Assert.Equal(
            ["CombatReborn", "Punish"],
            viewModel.VisibleResults.Select(result => result.Name).ToArray());
    }

    [Fact]
    public void RepositoryResultCollectionMutation_RaisesDerivedPropertiesAndRefreshesVisibleResults()
    {
        var viewModel = CreateViewModel(Result("updated", RepositoryResultStatus.Updated));
        var changedProperties = new List<string>();
        viewModel.PropertyChanged += TrackChangedProperty(changedProperties);

        viewModel.RepositoryResults.Add(Result("failed", RepositoryResultStatus.Failed));

        Assert.Equal(1, viewModel.FailedCount);
        Assert.Equal("2 of 2 repositories shown", viewModel.ResultSummary);
        Assert.Equal(
            [RepositoryResultStatus.Failed, RepositoryResultStatus.Updated],
            viewModel.VisibleResults.Select(result => result.Status).ToArray());
        Assert.Contains(nameof(MainShellViewModel.VisibleResults), changedProperties);
        Assert.Contains(nameof(MainShellViewModel.FailedCount), changedProperties);
        Assert.Contains(nameof(MainShellViewModel.ResultSummary), changedProperties);
        Assert.Contains(nameof(MainShellViewModel.CategoryNavigationItems), changedProperties);
    }

    [Fact]
    public void RemovedRepositoryCollectionMutation_RaisesDerivedCount()
    {
        var viewModel = CreateViewModel();
        var changedProperties = new List<string>();
        viewModel.PropertyChanged += TrackChangedProperty(changedProperties);

        viewModel.RemovedRepositories.Add(RemovedRepositoryViewModel.FromRecord(
            new RemovedRepositoryRecord
            {
                Name = "Removed",
                Category = "Plugins",
                RemovedPath = Path.Combine(TestRoot, ".mygitpuller", "removed", "Plugins", "Removed"),
                OriginalPath = Path.Combine(TestRoot, "Plugins", "Removed"),
                RemovedAt = DateTimeOffset.UtcNow
            },
            _ => true,
            _ => false));

        Assert.Equal(1, viewModel.RemovedRepositoryCount);
        Assert.Contains(nameof(MainShellViewModel.RemovedRepositoryCount), changedProperties);
    }

    [Fact]
    public void RemovedRepositoriesDialog_UsesBoundLiveCollectionInsteadOfSnapshotRows()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var codeBehind = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml.cs");

        Assert.Contains("x:Key=\"RemovedRepositoryDialogItemTemplate\"", xaml, StringComparison.Ordinal);
        Assert.Contains("RestoreRemovedRepositoryButton_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("PermanentlyDeleteRemovedRepositoryButton_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("RemoveSelectedRepositoryButton_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("CanRemoveSelectedRepository", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource = ViewModel.RemovedRepositories", codeBehind, StringComparison.Ordinal);
        Assert.Contains("You can restore it later", codeBehind, StringComparison.Ordinal);
        Assert.Contains("RemovedRepositoryDialogList", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateRemovedRepositoryRow", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoveSelectedRepository_MovesItToRemovedAndClearsItsResultRow()
    {
        var repository = Descriptor("Plugins", "RemoveMe");
        var repositoryService = new FakeRepositoryManagementService();
        repositoryService.RemoveHandler = (libraryRoot, actualRepository, _) =>
        {
            Assert.Equal(TestRoot, libraryRoot);
            Assert.Equal(repository, actualRepository);
            var removed = new RemovedRepositoryRecord
            {
                Name = repository.Name,
                Category = repository.Category,
                OriginalPath = repository.Path,
                RemovedPath = Path.Combine(TestRoot, ".mygitpuller", "removed", "Plugins", repository.Name),
                RemoteUrl = repository.RemoteUrl,
                RemovedAt = DateTimeOffset.UtcNow
            };
            return Task.FromResult(LoadResult(
                new GitPullerOptions(),
                [],
                ["Plugins"],
                [removed]));
        };
        var syncService = new FakeGitPullerSyncService(LoadResult(repository));
        var viewModel = new MainShellViewModel(
            TestRoot,
            syncService,
            repositoryManagementService: repositoryService);
        await viewModel.InitializeAsync();
        viewModel.RepositoryResults.Add(Result(repository.Name, RepositoryResultStatus.Clean));

        Assert.True(viewModel.CanRemoveSelectedRepository);
        await viewModel.RemoveSelectedRepositoryAsync();

        Assert.Equal(1, repositoryService.RemoveCallCount);
        Assert.Equal(repository, repositoryService.LastRemovedRepository);
        Assert.Empty(viewModel.RepositoryResults);
        Assert.Equal(repository.Name, Assert.Single(viewModel.RemovedRepositories).Name);
        Assert.False(viewModel.CanRemoveSelectedRepository);
        Assert.Contains("moved", viewModel.RemovedRepositoryStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddRepositoryPreview_DisablesCloneUntilCorePreviewIsValid()
    {
        var repositoryService = new FakeRepositoryManagementService();
        repositoryService.PreviewHandler = request => request.RemoteUrl.Contains("valid", StringComparison.OrdinalIgnoreCase)
            ? ValidAddPreview(request)
            : InvalidAddPreview(request, "Clone URL is invalid");
        var viewModel = CreateViewModel(repositoryManagementService: repositoryService);

        viewModel.AddRepositoryUrl = "not a git url";
        viewModel.AddRepositoryCategoryName = "Plugins";
        viewModel.UpdateAddRepositoryPreview();

        Assert.False(viewModel.CanCloneRepository);
        Assert.Contains("invalid", viewModel.AddRepositoryDiagnosticTitle, StringComparison.OrdinalIgnoreCase);

        viewModel.AddRepositoryUrl = "https://github.com/example/valid.git";
        viewModel.AddRepositoryFolderName = "valid-local";
        viewModel.UpdateAddRepositoryPreview();

        Assert.True(viewModel.CanCloneRepository);
        Assert.Equal(Path.Combine(TestRoot, "Plugins", "valid-local"), viewModel.AddRepositoryTargetPathPreview);
        Assert.Equal("valid-local", repositoryService.LastPreviewRequest?.FolderNameOverride);
    }

    [Fact]
    public async Task CloneRepositoryAsync_WhenPreviewIsValid_RefreshesConfigAndListState()
    {
        var repositoryService = new FakeRepositoryManagementService();
        repositoryService.PreviewHandler = ValidAddPreview;
        repositoryService.CloneHandler = (request, options, _) =>
        {
            var preview = ValidAddPreview(request);
            var repository = preview.Repository!;
            var cloneResult = new RepositoryAddResult(
                preview,
                repository,
                Diagnostic: null,
                GitResult: new RepoResult
                {
                    Path = repository.Path,
                    Name = repository.Name,
                    Elapsed = TimeSpan.FromSeconds(1)
                });
            return Task.FromResult(new RepositoryAddWorkflowResult(
                cloneResult,
                LoadResult(
                    new GitPullerOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism },
                    [repository],
                    ["Plugins", "Tools"])));
        };
        var viewModel = CreateViewModel(repositoryManagementService: repositoryService);
        viewModel.AddRepositoryUrl = "https://github.com/example/new-repo.git";
        viewModel.AddRepositoryCategoryName = "Tools";
        viewModel.AddRepositoryFolderName = "new-repo-local";
        viewModel.UpdateAddRepositoryPreview();

        await viewModel.CloneRepositoryAsync();

        Assert.False(viewModel.HasAddRepositoryError);
        Assert.Equal("new-repo-local", repositoryService.LastCloneRequest?.FolderNameOverride);
        Assert.Contains(viewModel.Categories, category => category.Name == "Tools");
        var result = Assert.Single(viewModel.RepositoryResults, repository => repository.Name == "new-repo-local");
        Assert.Equal(RepositoryResultStatus.Clean, result.Status);
        Assert.Equal(string.Empty, viewModel.RepositoryUrlToAdd);
        Assert.Equal(string.Empty, viewModel.AddRepositoryUrl);
    }

    [Fact]
    public async Task RepositoryManagementBusy_DisablesSyncAndRootChange_AndRaisesNotifications()
    {
        var repositoryService = new FakeRepositoryManagementService
        {
            PreviewHandler = ValidAddPreview
        };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repositoryService.CloneHandler = async (request, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            var preview = ValidAddPreview(request);
            return new RepositoryAddWorkflowResult(
                new RepositoryAddResult(preview, preview.Repository, Diagnostic: null, GitResult: new RepoResult()),
                LoadResult(new GitPullerOptions(), [preview.Repository!], ["Plugins"]));
        };
        var syncService = new FakeGitPullerSyncService(LoadResult(new GitPullerOptions(), [], ["Plugins"]));
        var viewModel = new MainShellViewModel(
            TestRoot,
            syncService,
            repositoryManagementService: repositoryService);
        viewModel.AddRepositoryUrl = "https://github.com/example/busy.git";
        viewModel.AddRepositoryCategoryName = "Plugins";
        viewModel.UpdateAddRepositoryPreview();
        var notifications = new List<string?>();
        viewModel.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        var operation = viewModel.CloneRepositoryAsync();
        await entered.Task;

        Assert.True(viewModel.IsRepositoryManagementBusy);
        Assert.False(viewModel.CanRunSync);
        Assert.False(viewModel.CanChangeLibraryRoot);
        Assert.Contains(nameof(MainShellViewModel.CanRunSync), notifications);
        Assert.Contains(nameof(MainShellViewModel.CanChangeLibraryRoot), notifications);

        release.TrySetResult();
        await operation;
        Assert.False(viewModel.IsRepositoryManagementBusy);
        Assert.True(viewModel.CanRunSync);
        Assert.True(viewModel.CanChangeLibraryRoot);
    }

    [Fact]
    public async Task RepositoryManagementResult_WithDifferentRootGeneration_IsNotApplied()
    {
        var root = Path.GetFullPath(TestRoot);
        var initialStamp = new RepositoryInventoryStamp(root, RootGeneration: 7, SnapshotGeneration: 0);
        var initialLoad = new GitPullerLibraryLoadResult(
            root,
            new GitPullerOptions(),
            new RepositoryInventory(root, []),
            [],
            ["Initial"],
            initialStamp,
            new RepositoryScanMetrics());
        var syncService = new FakeGitPullerSyncService(initialLoad);
        var repositoryService = new FakeRepositoryManagementService
        {
            PreviewHandler = ValidAddPreview
        };
        repositoryService.CloneHandler = (request, _, _) =>
        {
            var preview = ValidAddPreview(request);
            var staleLoad = new GitPullerLibraryLoadResult(
                root,
                new GitPullerOptions(),
                new RepositoryInventory(root, [preview.Repository!]),
                [],
                ["Stale"],
                new RepositoryInventoryStamp(root, RootGeneration: 8, SnapshotGeneration: 0),
                new RepositoryScanMetrics());
            return Task.FromResult(new RepositoryAddWorkflowResult(
                new RepositoryAddResult(preview, preview.Repository, Diagnostic: null, GitResult: new RepoResult()),
                staleLoad));
        };
        var viewModel = new MainShellViewModel(
            root,
            syncService,
            repositoryManagementService: repositoryService);
        await viewModel.InitializeAsync();
        viewModel.AddRepositoryUrl = "https://github.com/example/stale.git";
        viewModel.AddRepositoryCategoryName = "Initial";
        viewModel.UpdateAddRepositoryPreview();

        await viewModel.CloneRepositoryAsync();

        Assert.Empty(viewModel.RepositoryResults);
        Assert.Contains(viewModel.Categories, category => category.Name == "Initial");
        Assert.DoesNotContain(viewModel.Categories, category => category.Name == "Stale");
        Assert.Contains("not applied", viewModel.AddRepositoryStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SaveAdvancedOptionsAsync_PersistsChangedDefaults()
    {
        var loadedOptions = new GitPullerOptions
        {
            MaxDegreeOfParallelism = 2,
            GitTimeoutMilliseconds = 90000,
            SyncAllBranches = false,
            StaleGitLockCleanup = false,
            StaleGitLockAge = TimeSpan.FromMinutes(25),
            VerboseReport = true,
            InitMissingSubmodules = false
        };
        var service = new FakeGitPullerSyncService(LoadResult(loadedOptions, [], ["Plugins"]));
        var repositoryService = new FakeRepositoryManagementService();
        GitPullerOptions? savedOptions = null;
        repositoryService.SaveOptionsHandler = (libraryRoot, options, _) =>
        {
            savedOptions = options;
            return Task.FromResult(LoadResult(options, [], ["Plugins"]));
        };
        var viewModel = new MainShellViewModel(
            TestRoot,
            service,
            repositoryManagementService: repositoryService);

        await viewModel.InitializeAsync();

        Assert.Equal(2, viewModel.AdvancedWorkers);
        Assert.Equal(90, viewModel.AdvancedTimeoutSeconds);
        Assert.False(viewModel.AdvancedSyncAllBranches);
        Assert.True(viewModel.AdvancedNoStaleLockCleanup);
        Assert.Equal(25, viewModel.AdvancedStaleLockMinutes);
        Assert.True(viewModel.AdvancedVerboseReport);
        Assert.False(viewModel.AdvancedInitMissingSubmodules);

        viewModel.AdvancedWorkers = 4;
        viewModel.AdvancedTimeoutSeconds = 45;
        viewModel.AdvancedSyncAllBranches = true;
        viewModel.AdvancedNoStaleLockCleanup = false;
        viewModel.AdvancedStaleLockMinutes = 7;
        viewModel.AdvancedVerboseReport = false;
        viewModel.AdvancedInitMissingSubmodules = true;

        await viewModel.SaveAdvancedOptionsAsync();

        Assert.NotNull(savedOptions);
        Assert.Equal(4, savedOptions.MaxDegreeOfParallelism);
        Assert.Equal(45000, savedOptions.GitTimeoutMilliseconds);
        Assert.True(savedOptions.SyncAllBranches);
        Assert.True(savedOptions.StaleGitLockCleanup);
        Assert.Equal(TimeSpan.FromMinutes(7), savedOptions.StaleGitLockAge);
        Assert.False(savedOptions.VerboseReport);
        Assert.True(savedOptions.InitMissingSubmodules);
        Assert.Contains("saved", viewModel.AdvancedOptionsStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AdvancedOptionsDialogState_NormalizesNumberBoxValues()
    {
        Assert.Equal(1, AdvancedOptionsDialogState.NormalizeNumberBoxValue(double.NaN));
        Assert.Equal(1, AdvancedOptionsDialogState.NormalizeNumberBoxValue(double.PositiveInfinity));
        Assert.Equal(1, AdvancedOptionsDialogState.NormalizeNumberBoxValue(0));
        Assert.Equal(2, AdvancedOptionsDialogState.NormalizeNumberBoxValue(1.5));
        Assert.Equal(9, AdvancedOptionsDialogState.NormalizeNumberBoxValue(9.4));
    }

    [Fact]
    public async Task RemovedRepositoryActions_CallManagementServiceAndRefreshState()
    {
        var restoreRecord = RemovedRecord("RestoreMe");
        var deleteRecord = RemovedRecord("DeleteMe");
        var repositoryService = new FakeRepositoryManagementService();
        repositoryService.RestoreHandler = (libraryRoot, record, _) =>
        {
            Assert.Equal(TestRoot, libraryRoot);
            Assert.Equal(restoreRecord.RemovedPath, record.RemovedPath);
            return Task.FromResult(LoadResult(new GitPullerOptions(), [], ["Plugins"]));
        };
        repositoryService.DeleteHandler = (_, record, _) =>
        {
            Assert.Equal(deleteRecord.RemovedPath, record.RemovedPath);
            return Task.FromResult(LoadResult(new GitPullerOptions(), [], ["Plugins"]));
        };
        var viewModel = new MainShellViewModel(
            TestRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(TestRoot, "Plugins"), 0, 0)],
            [],
            [
                RemovedRepositoryViewModel.FromRecord(restoreRecord, _ => true, _ => false),
                RemovedRepositoryViewModel.FromRecord(deleteRecord, _ => true, _ => false)
            ],
            repositoryManagementService: repositoryService);

        await viewModel.RestoreRemovedRepositoryAsync(viewModel.RemovedRepositories[0]);
        await viewModel.PermanentlyDeleteRemovedRepositoryAsync(RemovedRepositoryViewModel.FromRecord(deleteRecord, _ => true, _ => false));

        Assert.Equal(1, repositoryService.RestoreCallCount);
        Assert.Equal(1, repositoryService.DeleteCallCount);
        Assert.Empty(viewModel.RemovedRepositories);
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("restore-as")]
    [InlineData("delete")]
    [InlineData("remove")]
    public async Task RemovedRepositoryOperation_WhenGenerationChanges_DoesNotApplyStaleInventory(string operation)
    {
        var root = Path.GetFullPath(TestRoot);
        var removed = RemovedRecord($"Stale{operation}", root);
        var activeRepository = new RepositoryDescriptor(
            Path.Combine(root, "Current", "Active"),
            "Active",
            "Current",
            "https://github.com/example/Active.git");
        var initialLoad = new GitPullerLibraryLoadResult(
            root,
            new GitPullerOptions(),
            new RepositoryInventory(root, [activeRepository]),
            [removed],
            ["Current"],
            new RepositoryInventoryStamp(root, RootGeneration: 7, SnapshotGeneration: 0),
            new RepositoryScanMetrics());
        var staleLoad = new GitPullerLibraryLoadResult(
            root,
            new GitPullerOptions(),
            new RepositoryInventory(root, []),
            [],
            ["Stale"],
            new RepositoryInventoryStamp(root, RootGeneration: 8, SnapshotGeneration: 0),
            new RepositoryScanMetrics());
        var syncService = new FakeGitPullerSyncService(initialLoad);
        var repositoryService = new FakeRepositoryManagementService
        {
            RemoveHandler = (_, _, _) => Task.FromResult(staleLoad),
            RestoreHandler = (_, _, _) => Task.FromResult(staleLoad),
            RestoreAsHandler = (_, _, _, _, _) => Task.FromResult(staleLoad),
            DeleteHandler = (_, _, _) => Task.FromResult(staleLoad)
        };
        var viewModel = new MainShellViewModel(
            root,
            syncService,
            repositoryManagementService: repositoryService);
        await viewModel.InitializeAsync();

        var removedRepository = Assert.Single(viewModel.RemovedRepositories);
        if (operation == "remove")
        {
            viewModel.RepositoryResults.Add(Result(
                activeRepository.Name,
                RepositoryResultStatus.Clean,
                category: activeRepository.Category,
                remoteUrl: activeRepository.RemoteUrl));
        }

        switch (operation)
        {
            case "remove":
                await viewModel.RemoveSelectedRepositoryAsync();
                break;
            case "restore":
                await viewModel.RestoreRemovedRepositoryAsync(removedRepository);
                break;
            case "restore-as":
                await viewModel.RestoreRemovedRepositoryAsAsync(removedRepository, "Stale", "StaleRepo");
                break;
            case "delete":
                await viewModel.PermanentlyDeleteRemovedRepositoryAsync(removedRepository);
                break;
            default:
                throw new Xunit.Sdk.XunitException($"Unexpected operation: {operation}");
        }

        Assert.Contains(viewModel.Categories, category => category.Name == "Current");
        Assert.DoesNotContain(viewModel.Categories, category => category.Name == "Stale");
        Assert.Single(viewModel.RemovedRepositories);
        Assert.Contains("not applied", viewModel.RemovedRepositoryStatusMessage, StringComparison.OrdinalIgnoreCase);
        if (operation == "remove")
        {
            Assert.Contains(viewModel.RepositoryResults, result => result.Name == activeRepository.Name);
            Assert.Equal(1, repositoryService.RemoveCallCount);
        }
    }

    [Fact]
    public async Task RemovedRepositoryActions_ApplyCommittedResult_WhenCancellationArrivesAfterServiceCompletes()
    {
        var restoreRecord = RemovedRecord("RestoreAfterCancel");
        var restoredRepository = Descriptor("Plugins", "RestoreAfterCancel");
        var repositoryService = new FakeRepositoryManagementService();
        using var cancellationTokenSource = new CancellationTokenSource();
        repositoryService.RestoreHandler = (_, _, _) =>
        {
            cancellationTokenSource.Cancel();
            return Task.FromResult(LoadResult(new GitPullerOptions(), [restoredRepository], ["Plugins"]));
        };
        var viewModel = new MainShellViewModel(
            TestRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(TestRoot, "Plugins"), 0, 0)],
            [],
            [RemovedRepositoryViewModel.FromRecord(restoreRecord, _ => true, _ => false)],
            repositoryManagementService: repositoryService);

        await viewModel.RestoreRemovedRepositoryAsync(
            viewModel.RemovedRepositories[0],
            cancellationTokenSource.Token);

        Assert.True(cancellationTokenSource.IsCancellationRequested);
        Assert.False(viewModel.HasRemovedRepositoryError);
        Assert.Contains("Restored", viewModel.RemovedRepositoryStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(viewModel.RemovedRepositories);
        Assert.Equal(1, Assert.Single(viewModel.Categories, category => category.Name == "Plugins").RepositoryCount);
    }

    [Fact]
    public async Task RemovedRepositoryRestoreAs_CallsManagementServiceWithCategoryAndFolderName()
    {
        var restoreRecord = RemovedRecord("RestoreAsMe");
        var repositoryService = new FakeRepositoryManagementService();
        repositoryService.RestoreAsHandler = (libraryRoot, record, category, folderName, _) =>
        {
            Assert.Equal(TestRoot, libraryRoot);
            Assert.Equal(restoreRecord.RemovedPath, record.RemovedPath);
            Assert.Equal("Tools", category);
            Assert.Equal("RestoredLocalName", folderName);
            return Task.FromResult(LoadResult(new GitPullerOptions(), [], ["Plugins", "Tools"]));
        };
        var viewModel = new MainShellViewModel(
            TestRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(TestRoot, "Plugins"), 0, 0)],
            [],
            [RemovedRepositoryViewModel.FromRecord(restoreRecord, _ => true, _ => false)],
            repositoryManagementService: repositoryService);

        await viewModel.RestoreRemovedRepositoryAsAsync(viewModel.RemovedRepositories[0], "Tools", "RestoredLocalName");

        Assert.Equal(1, repositoryService.RestoreAsCallCount);
        Assert.Empty(viewModel.RemovedRepositories);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_RestoreAsRejectsBlankFolderName()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removedPath = Path.Combine(libraryRoot, ".mygitpuller", "removed", "Plugins", "BlankNameRepo");
        Directory.CreateDirectory(removedPath);
        var removed = new RemovedRepositoryRecord
        {
            Name = "BlankNameRepo",
            Category = "Plugins",
            OriginalPath = Path.Combine(libraryRoot, "Plugins", "BlankNameRepo"),
            RemovedPath = removedPath,
            RemoteUrl = "https://github.com/example/BlankNameRepo.git",
            RemovedAt = DateTimeOffset.UtcNow
        };
        var config = new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        };
        var configStore = new LibraryConfigStore();
        await configStore.SaveAsync(config, CancellationToken.None);
        using var service = CoreRepositoryManagementService.CreateIsolated(configStore);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestoreRepositoryAsAsync(libraryRoot, removed, "Plugins", " ", CancellationToken.None));

        Assert.Contains("folder name", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(removedPath));
        Assert.False(Directory.Exists(Path.Combine(libraryRoot, "Plugins", "restore")));
    }

    [Fact]
    public async Task CoreRepositoryManagementService_SaveDefaultOptionsAsync_PropagatesCancellationBeforeCommittedSave()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        CreateRepositoryDirectory(Path.Combine(libraryRoot, "Plugins", "RepoA"));
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"]
        })
        {
            RespectCancellationOnSave = true
        };
        using var service = CoreRepositoryManagementService.CreateIsolated(store);
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.SaveDefaultOptionsAsync(libraryRoot, new GitPullerOptions(), cancellationTokenSource.Token));

        Assert.Equal(cancellationTokenSource.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_SaveDefaultOptionsAsync_CompletesCommittedSaveWithoutPostCommitScan_WhenCancellationArrivesAfterSave()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        CreateRepositoryDirectory(Path.Combine(libraryRoot, "Plugins", "RepoA"));
        using var cancellationTokenSource = new CancellationTokenSource();
        var options = new GitPullerOptions
        {
            GitTimeoutMilliseconds = 12345
        };
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"]
        })
        {
            AfterSuccessfulSave = cancellationTokenSource.Cancel
        };
        using var inventoryCoordinator = new RepositoryInventoryCoordinator();
        var initialInventory = await inventoryCoordinator.GetCandidateAsync(
            store.PersistedConfig,
            RepositoryInventoryFreshness.PreferFresh,
            CancellationToken.None);
        Assert.True(inventoryCoordinator.TryActivate(initialInventory));
        var service = new CoreRepositoryManagementService(inventoryCoordinator, store);

        var result = await service.SaveDefaultOptionsAsync(libraryRoot, options, cancellationTokenSource.Token);

        Assert.True(cancellationTokenSource.IsCancellationRequested);
        Assert.Equal(12345, result.Options.GitTimeoutMilliseconds);
        var repository = Assert.Single(result.Inventory.Repositories);
        Assert.Equal("RepoA", repository.Name);
        Assert.Equal(12345, store.PersistedConfig.DefaultOptions.GitTimeoutMilliseconds);
        Assert.Equal(1, store.LoadCallCount);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_CloneRollsBackRepositoryFolder_WhenConfigSaveFails()
    {
        var scenarioRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Combine(scenarioRoot, "Library");
        var remotePath = CreateBareRemoteRepository(scenarioRoot, "RepoA");
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"]
        })
        {
            ThrowOnSave = true
        };
        using var service = CoreRepositoryManagementService.CreateIsolated(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CloneRepositoryAsync(
            new RepositoryAddRequest(libraryRoot, "Plugins", remotePath),
            new GitPullerOptions(),
            CancellationToken.None));

        Assert.False(Directory.Exists(Path.Combine(libraryRoot, "Plugins", "RepoA")));
        Assert.Empty(store.PersistedConfig.Repositories);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_CloneReportsRollbackCleanupFailure_WhenConfigSaveAndCleanupFail()
    {
        var scenarioRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Combine(scenarioRoot, "Library");
        var targetPath = Path.Combine(libraryRoot, "Plugins", "RepoA");
        var remotePath = CreateBareRemoteRepository(scenarioRoot, "RepoA");
        FileStream? lockHandle = null;
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"]
        })
        {
            ThrowOnSave = true,
            BeforeSaveFailure = () =>
            {
                var lockPath = Path.Combine(targetPath, ".cleanup-lock");
                lockHandle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
        };
        using var service = CoreRepositoryManagementService.CreateIsolated(store);

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CloneRepositoryAsync(
                new RepositoryAddRequest(libraryRoot, "Plugins", remotePath),
                new GitPullerOptions(),
                CancellationToken.None));

            Assert.True(Directory.Exists(targetPath));
            Assert.Empty(store.PersistedConfig.Repositories);
            Assert.Contains("rollback cleanup also failed", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Injected config save failure", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("manual recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
            var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
            Assert.Equal(2, aggregate.InnerExceptions.Count);
            Assert.IsType<InvalidOperationException>(aggregate.InnerExceptions[0]);
        }
        finally
        {
            lockHandle?.Dispose();
        }
    }

    [Fact]
    public async Task CoreRepositoryManagementService_RestoreRollsBackMovedFolder_WhenConfigSaveFails()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("RestoreRollback", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        })
        {
            ThrowOnSave = true
        };
        using var service = CoreRepositoryManagementService.CreateIsolated(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestoreRepositoryAsync(libraryRoot, removed, CancellationToken.None));

        Assert.True(Directory.Exists(removed.RemovedPath));
        Assert.False(Directory.Exists(removed.OriginalPath));
        Assert.Single(store.PersistedConfig.RemovedRepositories);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_RemoveMovesFolderAndUpdatesInventory()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var repository = new RepositoryDescriptor(
            Path.Combine(libraryRoot, "Plugins", "RemoveMe"),
            "RemoveMe",
            "Plugins",
            "https://github.com/example/RemoveMe.git");
        CreateRepositoryDirectory(repository.Path);
        var configStore = new LibraryConfigStore();
        await configStore.SaveAsync(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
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
        }, CancellationToken.None);
        using var service = CoreRepositoryManagementService.CreateIsolated(configStore);

        var result = await service.RemoveRepositoryAsync(libraryRoot, repository, CancellationToken.None);

        Assert.False(Directory.Exists(repository.Path));
        Assert.True(Directory.Exists(Path.Combine(libraryRoot, ".mygitpuller", "removed", "Plugins", "RemoveMe")));
        Assert.Empty(result.Inventory.Repositories);
        Assert.Equal(repository.Name, Assert.Single(result.RemovedRepositories).Name);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_RemoveRollsBackMove_WhenConfigSaveFails()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var repository = new RepositoryDescriptor(
            Path.Combine(libraryRoot, "Plugins", "RemoveRollback"),
            "RemoveRollback",
            "Plugins",
            "https://github.com/example/RemoveRollback.git");
        CreateRepositoryDirectory(repository.Path);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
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
        })
        {
            ThrowOnSave = true
        };
        using var service = CoreRepositoryManagementService.CreateIsolated(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RemoveRepositoryAsync(libraryRoot, repository, CancellationToken.None));

        Assert.True(Directory.Exists(repository.Path));
        Assert.False(Directory.Exists(Path.Combine(libraryRoot, ".mygitpuller", "removed", "Plugins", repository.Name)));
        Assert.Single(store.PersistedConfig.Repositories);
        Assert.Empty(store.PersistedConfig.RemovedRepositories);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_RestoreReportsRollbackMoveFailure_WhenConfigSaveAndRollbackMoveFail()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("RestoreRollbackFailure", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        })
        {
            ThrowOnSave = true,
            BeforeSaveFailure = () => Directory.CreateDirectory(removed.RemovedPath)
        };
        using var service = CoreRepositoryManagementService.CreateIsolated(store);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestoreRepositoryAsync(libraryRoot, removed, CancellationToken.None));

        Assert.True(Directory.Exists(removed.OriginalPath));
        Assert.True(Directory.Exists(removed.RemovedPath));
        Assert.Single(store.PersistedConfig.RemovedRepositories);
        Assert.Contains("rollback move also failed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Injected config save failure", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("manual recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.IsType<InvalidOperationException>(aggregate.InnerExceptions[0]);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_RestoreAsRollsBackMovedFolder_WhenConfigSaveFails()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("RestoreAsRollback", libraryRoot);
        var alternatePath = Path.Combine(libraryRoot, "Tools", "RestoreAsLocal");
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins", "Tools"],
            RemovedRepositories = [removed]
        })
        {
            ThrowOnSave = true
        };
        using var service = CoreRepositoryManagementService.CreateIsolated(store);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestoreRepositoryAsAsync(libraryRoot, removed, "Tools", "RestoreAsLocal", CancellationToken.None));

        Assert.True(Directory.Exists(removed.RemovedPath));
        Assert.False(Directory.Exists(alternatePath));
        Assert.Single(store.PersistedConfig.RemovedRepositories);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_RestoreAsReportsRollbackMoveFailure_WhenConfigSaveAndRollbackMoveFail()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("RestoreAsRollbackFailure", libraryRoot);
        var alternatePath = Path.Combine(libraryRoot, "Tools", "RestoreAsLocal");
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins", "Tools"],
            RemovedRepositories = [removed]
        })
        {
            ThrowOnSave = true,
            BeforeSaveFailure = () => Directory.CreateDirectory(removed.RemovedPath)
        };
        using var service = CoreRepositoryManagementService.CreateIsolated(store);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestoreRepositoryAsAsync(libraryRoot, removed, "Tools", "RestoreAsLocal", CancellationToken.None));

        Assert.True(Directory.Exists(alternatePath));
        Assert.True(Directory.Exists(removed.RemovedPath));
        Assert.Single(store.PersistedConfig.RemovedRepositories);
        Assert.Contains("rollback move also failed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Injected config save failure", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("manual recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.IsType<InvalidOperationException>(aggregate.InnerExceptions[0]);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_PermanentDeleteDoesNotDeleteFolder_WhenConfigSaveFails()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("DeleteRollback", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        })
        {
            ThrowOnSave = true
        };
        var deleter = new RecordingRemovedRepositoryDirectoryDeleter();
        using var service = CoreRepositoryManagementService.CreateIsolated(
            store,
            removedRepositoryDirectoryDeleter: deleter);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PermanentlyDeleteRepositoryAsync(libraryRoot, removed, CancellationToken.None));

        Assert.True(Directory.Exists(removed.RemovedPath));
        Assert.Single(store.PersistedConfig.RemovedRepositories);
        Assert.Equal(1, store.SaveCallCount);
        Assert.Equal(0, deleter.DeleteCallCount);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_PermanentDeleteDoesNotStart_WhenRollbackManifestPreservationFails()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("DeleteManifestFailure", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        Directory.CreateDirectory(Path.Combine(libraryRoot, "Archive"));
        var configStore = new LibraryConfigStore();
        await configStore.SaveAsync(
            new LibraryConfig
            {
                LibraryRoot = libraryRoot,
                Categories = ["Plugins"],
                RemovedRepositories = [removed],
                ExcludedPaths = ["Archive"]
            },
            CancellationToken.None);
        var deleter = new RecordingRemovedRepositoryDirectoryDeleter();
        using var service = CoreRepositoryManagementService.CreateIsolated(
            configStore,
            removedRepositoryDirectoryDeleter: deleter);
        var manifestPath = RollbackExclusionManifestStore.GetManifestPath(libraryRoot);
        using var manifestLock = new FileStream(
            manifestPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PermanentlyDeleteRepositoryAsync(
                libraryRoot,
                removed,
                CancellationToken.None));

        Assert.Contains(manifestPath, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(removed.RemovedPath));
        Assert.Equal(0, deleter.DeleteCallCount);
        var persistedConfig = await configStore.LoadAsync(libraryRoot, CancellationToken.None);
        Assert.Single(persistedConfig.RemovedRepositories);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_PermanentDeleteRestoresMetadata_WhenPhysicalDeleteFailsAfterSave()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("DeletePhysicalFailure", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        });
        var deleter = new ThrowingRemovedRepositoryDirectoryDeleter();
        using var service = CoreRepositoryManagementService.CreateIsolated(
            store,
            removedRepositoryDirectoryDeleter: deleter);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PermanentlyDeleteRepositoryAsync(libraryRoot, removed, CancellationToken.None));

        Assert.True(Directory.Exists(removed.RemovedPath));
        var persistedRemoved = Assert.Single(store.PersistedConfig.RemovedRepositories);
        Assert.Equal(removed.RemovedPath, persistedRemoved.RemovedPath);
        Assert.Equal(1, deleter.DeleteCallCount);
        Assert.Equal(2, store.SaveCallCount);
        Assert.Contains("metadata was restored", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_PermanentDeleteRestoresMetadata_WhenCancellationIsRequestedAfterPhysicalDeleteFails()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("DeleteCancellationFailure", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        })
        {
            RespectCancellationOnSave = true
        };
        using var cts = new CancellationTokenSource();
        var deleter = new CancellingThrowingRemovedRepositoryDirectoryDeleter(cts);
        using var service = CoreRepositoryManagementService.CreateIsolated(
            store,
            removedRepositoryDirectoryDeleter: deleter);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PermanentlyDeleteRepositoryAsync(libraryRoot, removed, cts.Token));

        Assert.True(Directory.Exists(removed.RemovedPath));
        var persistedRemoved = Assert.Single(store.PersistedConfig.RemovedRepositories);
        Assert.Equal(removed.RemovedPath, persistedRemoved.RemovedPath);
        Assert.Equal(1, deleter.DeleteCallCount);
        Assert.Equal(2, store.SaveCallCount);
        Assert.Contains("metadata was restored", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_PermanentDeleteDoesNotDeleteFolder_WhenMetadataSaveFails()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("DeleteFinalSaveFailure", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        })
        {
            ThrowOnSave = true
        };
        var deleter = new RecordingRemovedRepositoryDirectoryDeleter();
        using var service = CoreRepositoryManagementService.CreateIsolated(
            store,
            removedRepositoryDirectoryDeleter: deleter);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PermanentlyDeleteRepositoryAsync(libraryRoot, removed, CancellationToken.None));

        Assert.True(Directory.Exists(removed.RemovedPath));
        var persistedRemoved = Assert.Single(store.PersistedConfig.RemovedRepositories);
        Assert.Equal(removed.RemovedPath, persistedRemoved.RemovedPath);
        Assert.Equal(0, deleter.DeleteCallCount);
        Assert.Equal(1, store.SaveCallCount);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_PermanentDeleteReportsRollbackFailure_WhenPhysicalDeleteAndRollbackSaveFail()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("DeleteRollbackSaveFailure", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        })
        {
            ThrowOnSaveCall = 2
        };
        var deleter = new ThrowingRemovedRepositoryDirectoryDeleter();
        using var service = CoreRepositoryManagementService.CreateIsolated(
            store,
            removedRepositoryDirectoryDeleter: deleter);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PermanentlyDeleteRepositoryAsync(libraryRoot, removed, CancellationToken.None));

        Assert.True(Directory.Exists(removed.RemovedPath));
        Assert.Empty(store.PersistedConfig.RemovedRepositories);
        Assert.Equal(1, deleter.DeleteCallCount);
        Assert.Equal(2, store.SaveCallCount);
        Assert.Contains("rollback also failed", exception.Message, StringComparison.OrdinalIgnoreCase);
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
    }

    [Fact]
    public async Task CoreRepositoryManagementService_PermanentDeleteRemovesFolderAndMetadata_WhenDeleteAndFinalSaveSucceed()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        var removed = RemovedRecord("DeleteSuccess", libraryRoot);
        CreateRepositoryDirectory(removed.RemovedPath);
        var store = new FailingRepositoryManagementConfigStore(new LibraryConfig
        {
            LibraryRoot = libraryRoot,
            Categories = ["Plugins"],
            RemovedRepositories = [removed]
        });
        var deleter = new RecordingRemovedRepositoryDirectoryDeleter();
        using var service = CoreRepositoryManagementService.CreateIsolated(
            store,
            removedRepositoryDirectoryDeleter: deleter);

        await service.PermanentlyDeleteRepositoryAsync(libraryRoot, removed, CancellationToken.None);

        Assert.False(Directory.Exists(removed.RemovedPath));
        Assert.Empty(store.PersistedConfig.RemovedRepositories);
        Assert.Equal(1, deleter.DeleteCallCount);
        Assert.Equal(1, store.SaveCallCount);
    }

    [Fact]
    public async Task LauncherActions_InvokeInjectedLauncherForRepositoryAndRemovedTargets()
    {
        var launcher = new FakeFileSystemLauncher();
        var removedRecord = RemovedRecord("RemovedRepo");
        var viewModel = new MainShellViewModel(
            TestRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(TestRoot, "Plugins"), 1, 0)],
            [Result("OpenMe", RepositoryResultStatus.Updated)],
            [RemovedRepositoryViewModel.FromRecord(removedRecord, _ => true, _ => false)],
            launcher: launcher);

        await viewModel.OpenSelectedRepositoryFolderAsync();
        await viewModel.OpenSelectedRemoteAsync();
        await viewModel.OpenLibraryFolderAsync();
        await viewModel.OpenRemovedFolderAsync(viewModel.RemovedRepositories[0]);
        await viewModel.OpenRemovedOriginalFolderAsync(viewModel.RemovedRepositories[0]);
        await viewModel.OpenRemovedRemoteAsync(viewModel.RemovedRepositories[0]);

        Assert.Contains(Path.Combine(TestRoot, "Plugins", "OpenMe"), launcher.LaunchedPaths);
        Assert.Contains(TestRoot, launcher.LaunchedPaths);
        Assert.Contains(removedRecord.RemovedPath, launcher.LaunchedPaths);
        Assert.Contains(removedRecord.OriginalPath, launcher.LaunchedPaths);
        Assert.Contains("https://github.com/example/OpenMe.git", launcher.LaunchedUris);
        Assert.Contains(removedRecord.RemoteUrl, launcher.LaunchedUris);
    }

    [Fact]
    public async Task OpenLatestReport_UsesActiveLibraryRootReport()
    {
        var libraryRoot = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(libraryRoot);
        var reportPath = Path.Combine(libraryRoot, GitPullerReportWriter.LatestReportFileName);
        await File.WriteAllTextAsync(reportPath, "report");
        var launcher = new FakeFileSystemLauncher();
        var viewModel = new MainShellViewModel(
            libraryRoot,
            [],
            [],
            [],
            launcher: launcher);

        Assert.Equal(reportPath, viewModel.LatestReportPath);
        Assert.True(viewModel.CanOpenLatestReport);

        await viewModel.OpenLatestReportAsync();

        Assert.Contains(reportPath, launcher.LaunchedPaths);
    }

    [Fact]
    public async Task RunSyncAsync_ExposesFreshLatestReportPathAndStatusMessage()
    {
        var libraryRoot = Path.Combine(TestRoot, "libraries", Guid.NewGuid().ToString("N"));
        var repository = new RepositoryDescriptor(
            Path.Combine(libraryRoot, "Plugins", "ReportRepo"),
            "ReportRepo",
            "Plugins",
            "https://github.com/example/ReportRepo.git");
        var loadResult = new GitPullerLibraryLoadResult(
            libraryRoot,
            new GitPullerOptions(),
            new RepositoryInventory(libraryRoot, [repository]),
            [],
            ["Plugins"]);
        var latestReportRoot = Path.Combine(TestRoot, "reports", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(latestReportRoot);
        var latestReportPath = Path.Combine(latestReportRoot, GitPullerReportWriter.LatestReportFileName);
        await File.WriteAllTextAsync(latestReportPath, "# Git Update Report");

        var service = new FakeGitPullerSyncService(loadResult);
        service.RunAllAsyncHandler = (_, _, _) => Task.FromResult(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults = [RepoResultFor(repository, failed: false, newCommits: 2, diagnostic: null)],
            LatestReportPath = latestReportPath,
            RunReportPath = Path.Combine(latestReportRoot, "git_update_report-20260529-120000-000.md")
        });

        var launcher = new FakeFileSystemLauncher();
        var viewModel = new MainShellViewModel(libraryRoot, service, launcher: launcher);

        await viewModel.RunSyncAsync();

        Assert.Equal(latestReportPath, viewModel.LatestReportPath);
        Assert.True(viewModel.CanOpenLatestReport);
        Assert.Contains(GitPullerReportWriter.LatestReportFileName, viewModel.RunStatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitializeAsync_RestoresCompletedRunStateFromStore()
    {
        var repository = Descriptor("Plugins", "PersistedRepo");
        var completedAt = new DateTimeOffset(2026, 5, 30, 10, 15, 0, TimeSpan.Zero);
        var result = RepoResultFor(repository, failed: false, newCommits: 3, diagnostic: null);
        result.CompletedAt = completedAt;
        var runStateStore = new FakeRunStateStore
        {
            LoadedState = new PersistedRunState
            {
                LibraryRoot = TestRoot,
                Status = PersistedRunStatus.Completed,
                StartedAt = completedAt.AddMinutes(-1),
                CompletedAt = completedAt,
                CompletedRepositories = 1,
                TotalRepositories = 0,
                Message = "Sync completed.",
                RepositoryResults = [PersistedRepositoryResult.FromViewModel(RepositoryResultViewModel.FromResult(result, repository))]
            }
        };
        var service = new FakeGitPullerSyncService(LoadResult(new GitPullerOptions(), [repository], ["Plugins"]));
        var viewModel = new MainShellViewModel(
            TestRoot,
            service,
            runStateStore: runStateStore);

        await viewModel.InitializeAsync();

        var restored = Assert.Single(viewModel.RepositoryResults);
        Assert.Equal("PersistedRepo", restored.Name);
        Assert.Equal(RepositoryResultStatus.Updated, restored.Status);
        Assert.Equal(1, viewModel.RunProgressCompleted);
        Assert.Equal(1, viewModel.RunProgressTotal);
        Assert.Equal("Sync completed.", viewModel.CurrentProgressMessage);
        Assert.Equal("Completed", viewModel.RunCompletionStatusText);
        Assert.NotEqual("-", viewModel.LastSyncCompletedText);
        Assert.Equal(RunStatusIndicatorKind.Completed, viewModel.RunCompletionStatusIndicator.Kind);
        Assert.Equal(RunStatusIndicatorKind.Completed, viewModel.FooterRunStateIndicator.Kind);
    }

    [Fact]
    public async Task InitializeAsync_RestoresCompletedRunStateWithAttentionIndicator()
    {
        var repository = Descriptor("Plugins", "WarningRepo");
        var completedAt = new DateTimeOffset(2026, 5, 30, 10, 45, 0, TimeSpan.Zero);
        var result = RepoResultFor(
            repository,
            failed: false,
            newCommits: 0,
            diagnostic: Diagnostic(RetryPolicy.NotApplicable, DiagnosticSeverity.Warning));
        result.CompletedAt = completedAt;
        var runStateStore = new FakeRunStateStore
        {
            LoadedState = new PersistedRunState
            {
                LibraryRoot = TestRoot,
                Status = PersistedRunStatus.Completed,
                StartedAt = completedAt.AddMinutes(-1),
                CompletedAt = completedAt,
                CompletedRepositories = 1,
                TotalRepositories = 1,
                Message = "Sync completed with items to review.",
                RepositoryResults = [PersistedRepositoryResult.FromViewModel(RepositoryResultViewModel.FromResult(result, repository))]
            }
        };
        var service = new FakeGitPullerSyncService(LoadResult(new GitPullerOptions(), [repository], ["Plugins"]));
        var viewModel = new MainShellViewModel(
            TestRoot,
            service,
            runStateStore: runStateStore);

        await viewModel.InitializeAsync();

        Assert.True(viewModel.HasAttentionItems);
        Assert.Equal("Completed", viewModel.RunCompletionStatusIndicator.Text);
        Assert.Equal(RunStatusIndicatorKind.ReviewRequired, viewModel.RunCompletionStatusIndicator.Kind);
        Assert.Equal("Review required", viewModel.FooterRunStateIndicator.Text);
        Assert.Equal(RunStatusIndicatorKind.ReviewRequired, viewModel.FooterRunStateIndicator.Kind);
    }

    [Fact]
    public async Task InitializeAsync_MarksPreviouslyRunningStateAsInterrupted()
    {
        var repository = Descriptor("Plugins", "PartialRepo");
        var completedResult = RepoResultFor(repository, failed: false, newCommits: 1, diagnostic: null);
        var runStateStore = new FakeRunStateStore
        {
            LoadedState = new PersistedRunState
            {
                LibraryRoot = TestRoot,
                Status = PersistedRunStatus.Running,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
                CompletedRepositories = 1,
                TotalRepositories = 2,
                Message = "Completed PartialRepo.",
                RepositoryResults = [PersistedRepositoryResult.FromViewModel(RepositoryResultViewModel.FromResult(completedResult, repository))]
            }
        };
        var service = new FakeGitPullerSyncService(LoadResult(new GitPullerOptions(), [repository], ["Plugins"]));
        var viewModel = new MainShellViewModel(
            TestRoot,
            service,
            runStateStore: runStateStore);

        await viewModel.InitializeAsync();

        Assert.Single(viewModel.RepositoryResults);
        Assert.Equal(1, viewModel.RunProgressCompleted);
        Assert.Equal(2, viewModel.RunProgressTotal);
        Assert.Contains("interrupted", viewModel.RunStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Interrupted", viewModel.RunCompletionStatusText);
        Assert.Equal(RunStatusIndicatorKind.Interrupted, viewModel.RunCompletionStatusIndicator.Kind);
        Assert.Equal("Interrupted", viewModel.RunCompletionStatusIndicator.Text);
        Assert.Equal(RunStatusIndicatorKind.Interrupted, viewModel.FooterRunStateIndicator.Kind);
        Assert.Equal(PersistedRunStatus.Interrupted, Assert.Single(runStateStore.SavedStates).Status);
    }

    [Fact]
    public async Task InitializeAsync_Interrupts1000ResultRunWithAwaitedBackgroundPhysicalSave()
    {
        const int repositoryCount = 1000;
        var completedAt = new DateTimeOffset(2026, 7, 13, 9, 30, 0, TimeSpan.Zero);
        var repositories = Enumerable.Range(0, repositoryCount)
            .Select(index => Descriptor("Plugins", $"Interrupted-{index:D4}"))
            .ToArray();
        var persistedResults = repositories
            .Select(repository => new PersistedRepositoryResult
            {
                Name = repository.Name,
                Category = repository.Category,
                Path = repository.Path,
                RemoteUrl = repository.RemoteUrl ?? string.Empty,
                Status = RepositoryResultStatus.Updated,
                NewCommitsCount = 1,
                ElapsedMilliseconds = 125,
                CompletedAt = completedAt,
                LogLines = ["persisted background checkpoint"]
            })
            .ToList();
        var store = new FakeRunStateStore
        {
            LoadedState = new PersistedRunState
            {
                LibraryRoot = TestRoot,
                Status = PersistedRunStatus.Running,
                StartedAt = completedAt.AddMinutes(-2),
                CompletedRepositories = repositoryCount,
                TotalRepositories = repositoryCount,
                Message = "Completed persisted repositories.",
                RepositoryResults = persistedResults
            }
        };
        var service = new FakeGitPullerSyncService(
            LoadResult(new GitPullerOptions(), repositories, ["Plugins"]));
        var viewModel = new MainShellViewModel(TestRoot, service, runStateStore: store);
        Task? initializeTask = null;
        var callingThreadId = 0;
        var callingThread = new Thread(() =>
        {
            callingThreadId = Environment.CurrentManagedThreadId;
            initializeTask = viewModel.InitializeAsync();
        });

        callingThread.Start();
        Assert.True(callingThread.Join(TimeSpan.FromSeconds(5)));
        await Assert.IsAssignableFrom<Task>(initializeTask).WaitAsync(TimeSpan.FromSeconds(10));

        var interrupted = Assert.Single(store.SavedStates);
        Assert.Equal(PersistedRunStatus.Interrupted, interrupted.Status);
        Assert.Equal(repositoryCount, interrupted.RepositoryResults.Count);
        Assert.Equal(repositoryCount, viewModel.RepositoryResults.Count);
        Assert.NotEqual(0, store.SaveThreadId);
        Assert.NotEqual(callingThreadId, store.SaveThreadId);
    }

    [Fact]
    public async Task InitializeAsync_RestoresCanceledRunStateAsCanceled()
    {
        var canceledAt = new DateTimeOffset(2026, 5, 30, 11, 20, 0, TimeSpan.Zero);
        var runStateStore = new FakeRunStateStore
        {
            LoadedState = new PersistedRunState
            {
                LibraryRoot = TestRoot,
                Status = PersistedRunStatus.Canceled,
                StartedAt = canceledAt.AddMinutes(-1),
                CompletedAt = canceledAt,
                CompletedRepositories = 2,
                TotalRepositories = 5,
                Message = "Sync was canceled.",
                ErrorMessage = "Sync was canceled."
            }
        };
        var service = new FakeGitPullerSyncService(LoadResult(new GitPullerOptions(), [], []));
        var viewModel = new MainShellViewModel(
            TestRoot,
            service,
            runStateStore: runStateStore);

        await viewModel.InitializeAsync();

        Assert.Equal("Sync canceled", viewModel.RunStatusTitle);
        Assert.Equal("Canceled", viewModel.RunCompletionStatusText);
        Assert.Equal("Canceled", viewModel.FooterRunStateText);
        Assert.Equal(RunStatusIndicatorKind.Canceled, viewModel.RunCompletionStatusIndicator.Kind);
        Assert.Equal(RunStatusIndicatorKind.Canceled, viewModel.FooterRunStateIndicator.Kind);
        Assert.Contains("canceled", viewModel.RunStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunSyncAsync_PersistsRunStateProgressAndCompletion()
    {
        var repository = Descriptor("Plugins", "StatefulRepo");
        var result = RepoResultFor(repository, failed: false, newCommits: 2, diagnostic: null);
        var completedAt = DateTimeOffset.UtcNow;
        var service = new FakeGitPullerSyncService(LoadResult(new GitPullerOptions(), [repository], ["Plugins"]));
        service.RunAllAsyncHandler = (request, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RunStarted(request.Inventory.Repositories.Count));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(repository, result, 1, 1));
            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = completedAt.AddMinutes(-1),
                CompletedAt = completedAt,
                RepositoryResults = [result],
                LatestReportPath = Path.Combine(TestRoot, GitPullerReportWriter.LatestReportFileName)
            });
        };
        var runStateStore = new FakeRunStateStore();
        var viewModel = new MainShellViewModel(
            TestRoot,
            service,
            runStateStore: runStateStore);

        await viewModel.RunSyncAsync();

        Assert.Contains(runStateStore.SavedStates, state => state.Status == PersistedRunStatus.Running);
        var finalState = Assert.Single(runStateStore.SavedStates, state => state.Status == PersistedRunStatus.Completed);
        Assert.Equal(1, finalState.CompletedRepositories);
        Assert.Equal(1, finalState.TotalRepositories);
        Assert.Equal("StatefulRepo", Assert.Single(finalState.RepositoryResults).Name);
        Assert.Equal(RunStatusIndicatorKind.Completed, viewModel.RunCompletionStatusIndicator.Kind);
    }

    [Fact]
    public async Task RunSyncAsync_UsesOneRunStateStoreForRestoreAndCheckpoints()
    {
        var repository = Descriptor("Plugins", "SharedStateRepo");
        var result = RepoResultFor(repository, failed: false, newCommits: 1, diagnostic: null);
        var store = new FakeRunStateStore
        {
            LoadedState = new PersistedRunState
            {
                LibraryRoot = TestRoot,
                Status = PersistedRunStatus.Completed,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                CompletedRepositories = 1,
                TotalRepositories = 1,
                Message = "Restored state"
            }
        };
        var service = new FakeGitPullerSyncService(LoadResult(repository));
        service.RunAllAsyncHandler = (_, _, _) => Task.FromResult(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults = [result]
        });
        var viewModel = new MainShellViewModel(TestRoot, service, runStateStore: store);

        await viewModel.InitializeAsync();
        Assert.Equal("Restored state", viewModel.CurrentProgressMessage);

        await viewModel.RunSyncAsync();

        Assert.Contains(store.SavedStates, state => state.Status == PersistedRunStatus.Running);
        var finalState = Assert.Single(store.SavedStates, state => state.Status == PersistedRunStatus.Completed);
        Assert.Equal(TestRoot, finalState.LibraryRoot);
        Assert.Equal("SharedStateRepo", Assert.Single(finalState.RepositoryResults).Name);
    }

    [Fact]
    public async Task RunSyncAsync_KeepsRepositoryRowsAndShowsWarning_WhenRunCompletesWithWarning()
    {
        var libraryRoot = Path.Combine(TestRoot, "libraries", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(libraryRoot);
        await File.WriteAllTextAsync(
            Path.Combine(libraryRoot, GitPullerReportWriter.LatestReportFileName),
            "stale report");
        var repository = new RepositoryDescriptor(
            Path.Combine(libraryRoot, "Plugins", "WarningRepo"),
            "WarningRepo",
            "Plugins",
            "https://github.com/example/WarningRepo.git");
        var result = RepoResultFor(repository, failed: false, newCommits: 2, diagnostic: null);
        var loadResult = new GitPullerLibraryLoadResult(
            libraryRoot,
            new GitPullerOptions(),
            new RepositoryInventory(libraryRoot, [repository]),
            [],
            ["Plugins"]);
        var service = new FakeGitPullerSyncService(loadResult);
        service.RunAllAsyncHandler = (_, _, _) => Task.FromResult(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults = [result],
            WarningMessage = "Report writing failed: disk is full."
        });
        var viewModel = new MainShellViewModel(libraryRoot, service);

        await viewModel.RunSyncAsync();

        var row = Assert.Single(viewModel.RepositoryResults);
        Assert.Equal("WarningRepo", row.Name);
        Assert.Equal(RepositoryResultStatus.Updated, row.Status);
        Assert.False(viewModel.HasRunError);
        Assert.Contains("Report writing failed", viewModel.RunStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Completed", viewModel.RunCompletionStatusText);
        Assert.Equal(string.Empty, viewModel.LatestReportPath);
        Assert.False(viewModel.CanOpenLatestReport);
    }

    [Fact]
    public async Task RunSyncAsync_ShowsWarningAlongsideFailureSummary_WhenRunHasFailuresAndWarning()
    {
        var libraryRoot = Path.Combine(TestRoot, "libraries", Guid.NewGuid().ToString("N"));
        var repository = new RepositoryDescriptor(
            Path.Combine(libraryRoot, "Plugins", "FailedWarningRepo"),
            "FailedWarningRepo",
            "Plugins",
            "https://github.com/example/FailedWarningRepo.git");
        var result = RepoResultFor(
            repository,
            failed: true,
            newCommits: 0,
            Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
        var loadResult = new GitPullerLibraryLoadResult(
            libraryRoot,
            new GitPullerOptions(),
            new RepositoryInventory(libraryRoot, [repository]),
            [],
            ["Plugins"]);
        var service = new FakeGitPullerSyncService(loadResult);
        service.RunAllAsyncHandler = (_, _, _) => Task.FromResult(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults = [result],
            WarningMessage = "Report writing failed: disk is full."
        });
        var viewModel = new MainShellViewModel(libraryRoot, service);

        await viewModel.RunSyncAsync();

        Assert.False(viewModel.HasRunError);
        Assert.Contains("items to review", viewModel.RunStatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Report writing failed", viewModel.RunStatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunSyncAsync_QueuedProgressDoesNotOverwriteFinalReportStatus_AndRetryStillUpdatesProgress()
    {
        var libraryRoot = Path.Combine(TestRoot, "libraries", Guid.NewGuid().ToString("N"));
        var repository = new RepositoryDescriptor(
            Path.Combine(libraryRoot, "Plugins", "QueuedRepo"),
            "QueuedRepo",
            "Plugins",
            "https://github.com/example/QueuedRepo.git");
        var loadResult = new GitPullerLibraryLoadResult(
            libraryRoot,
            new GitPullerOptions(),
            new RepositoryInventory(libraryRoot, [repository]),
            [],
            ["Plugins"]);
        var latestReportRoot = Path.Combine(TestRoot, "reports", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(latestReportRoot);
        var latestReportPath = Path.Combine(latestReportRoot, GitPullerReportWriter.LatestReportFileName);
        await File.WriteAllTextAsync(latestReportPath, "# Git Update Report");

        var service = new FakeGitPullerSyncService(loadResult);
        service.RunAllAsyncHandler = (_, progress, _) =>
        {
            var failedResult = RepoResultFor(
                repository,
                failed: true,
                newCommits: 0,
                Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
            progress?.Report(GitPullerProgressEvent.RunStarted(1));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(repository, failedResult, 1, 1));

            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [failedResult],
                LatestReportPath = latestReportPath,
                RunReportPath = Path.Combine(latestReportRoot, "git_update_report-20260529-120000-000.md")
            });
        };
        service.RetryRepositoryAsyncHandler = (_, _, progress, _) =>
        {
            var retryResult = RepoResultFor(repository, failed: false, newCommits: 3, diagnostic: null);
            progress?.Report(GitPullerProgressEvent.RepositoryStarted(repository, 1, 0));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(repository, retryResult, 1, 1));

            return Task.FromResult(retryResult);
        };

        var dispatcher = new QueuedViewModelDispatcher();
        var viewModel = new MainShellViewModel(
            libraryRoot,
            service,
            dispatcher,
            launcher: new FakeFileSystemLauncher());

        var runTask = viewModel.RunSyncAsync();
        await FlushUntilCompletedAsync(runTask, dispatcher);

        Assert.Contains(GitPullerReportWriter.LatestReportFileName, viewModel.RunStatusMessage, StringComparison.Ordinal);
        Assert.Equal(latestReportPath, viewModel.LatestReportPath);
        Assert.True(viewModel.CanOpenLatestReport);
        Assert.True(viewModel.RetrySelectedCommand.CanExecute(null));

        var retryTask = viewModel.RetrySelectedAsync();
        await FlushUntilCompletedAsync(retryTask, dispatcher);

        Assert.Contains("Retry completed: QueuedRepo", viewModel.RunStatusMessage, StringComparison.Ordinal);
        Assert.Equal("1 of 1 repositories completed", viewModel.RunProgressText);
        Assert.Equal(RepositoryResultStatus.Updated, Assert.Single(viewModel.RepositoryResults).Status);
    }

    [Fact]
    public async Task CoreGitPullerSyncService_RunAllAsync_WritesReportsAndReturnsPaths()
    {
        var scenarioRoot = Path.Combine(TestRoot, "sync-service", Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Combine(scenarioRoot, "library");
        var repositoryPath = Path.Combine(libraryRoot, "Plugins", "ReportRepo");
        Directory.CreateDirectory(Path.GetDirectoryName(repositoryPath)!);

        var remotePath = CreateBareRemoteRepository(scenarioRoot, "report-repo");
        RunGit(scenarioRoot, "clone", "--branch", "main", remotePath, repositoryPath);

        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(
                libraryRoot,
                [
                    new RepositoryDescriptor(
                        repositoryPath,
                        "ReportRepo",
                        "Plugins",
                        remotePath)
                ]));

        using var service = CoreGitPullerSyncService.CreateIsolated();
        var result = await service.RunAllAsync(request, progress: null, CancellationToken.None);

        Assert.Equal(Path.Combine(libraryRoot, GitPullerReportWriter.LatestReportFileName), result.LatestReportPath);
        Assert.NotNull(result.RunReportPath);
        Assert.True(File.Exists(result.LatestReportPath));
        Assert.True(File.Exists(result.RunReportPath));
        Assert.Contains("# Git Update Report", await File.ReadAllTextAsync(result.LatestReportPath));
    }

    [Fact]
    public async Task CoreGitPullerSyncService_LoadLibraryAsync_PropagatesCancellation()
    {
        var libraryRoot = Path.Combine(TestRoot, "sync-service", Guid.NewGuid().ToString("N"), "library");
        CreateRepositoryDirectory(Path.Combine(libraryRoot, "Plugins", "RepoA"));
        using var service = CoreGitPullerSyncService.CreateIsolated();
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.LoadLibraryAsync(libraryRoot, cancellationTokenSource.Token));

        Assert.Equal(cancellationTokenSource.Token, exception.CancellationToken);
    }

    [Fact]
    public async Task CoreGitPullerSyncService_RunAllAsync_ReturnsResultsAndWarning_WhenReportWritingFails()
    {
        var scenarioRoot = Path.Combine(TestRoot, "sync-service", Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Combine(scenarioRoot, "library");
        var repositoryPath = Path.Combine(libraryRoot, "Plugins", "WarningReportRepo");
        Directory.CreateDirectory(Path.GetDirectoryName(repositoryPath)!);

        var remotePath = CreateBareRemoteRepository(scenarioRoot, "warning-report-repo");
        RunGit(scenarioRoot, "clone", "--branch", "main", remotePath, repositoryPath);
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(
                libraryRoot,
                [
                    new RepositoryDescriptor(
                        repositoryPath,
                        "WarningReportRepo",
                        "Plugins",
                        remotePath)
                ]));
        var progress = new CapturingProgress();
        using var service = CoreGitPullerSyncService.CreateIsolated(
            reportService: new ThrowingGitPullerReportService(new IOException("Report target is unavailable.")));

        var result = await service.RunAllAsync(request, progress, CancellationToken.None);

        Assert.Single(result.RepositoryResults);
        Assert.False(result.HasFailures);
        Assert.Null(result.ErrorMessage);
        Assert.Null(result.LatestReportPath);
        Assert.Null(result.RunReportPath);
        Assert.Contains("Report writing failed", result.WarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Report target is unavailable", result.WarningMessage, StringComparison.OrdinalIgnoreCase);

        var completed = Assert.Single(progress.Events, progressEvent =>
            progressEvent.Kind == GitPullerProgressEventKind.RunCompleted);
        Assert.False(completed.IsError);
        Assert.True(completed.IsWarning);
        Assert.Equal(result.WarningMessage, completed.Message);
        Assert.Same(result, completed.RunResult);
    }

    [Fact]
    public void GitPullerProgressEvent_RunCompleted_MarksFailedRepositoryRunAsErrorEvenWithWarning()
    {
        var runResult = new GitPullerRunResult
        {
            RepositoryResults =
            [
                new RepoResult
                {
                    Name = "FailedRepo",
                    Path = Path.Combine(TestRoot, "Plugins", "FailedRepo"),
                    Failed = true
                }
            ],
            WarningMessage = "Report writing failed."
        };

        var completed = GitPullerProgressEvent.RunCompleted(runResult);

        Assert.True(completed.IsError);
        Assert.False(completed.IsWarning);
    }

    [Fact]
    public async Task CoreGitPullerSyncService_RunAllAsync_PropagatesCancellation_WhenReportWritingIsCanceled()
    {
        var scenarioRoot = Path.Combine(TestRoot, "sync-service", Guid.NewGuid().ToString("N"));
        var libraryRoot = Path.Combine(scenarioRoot, "library");
        var repositoryPath = Path.Combine(libraryRoot, "Plugins", "CancelReportRepo");
        Directory.CreateDirectory(Path.GetDirectoryName(repositoryPath)!);

        var remotePath = CreateBareRemoteRepository(scenarioRoot, "cancel-report-repo");
        RunGit(scenarioRoot, "clone", "--branch", "main", remotePath, repositoryPath);
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(
                libraryRoot,
                [
                    new RepositoryDescriptor(
                        repositoryPath,
                        "CancelReportRepo",
                        "Plugins",
                        remotePath)
                ]));
        using var cts = new CancellationTokenSource();
        var progress = new CapturingProgress();
        using var service = CoreGitPullerSyncService.CreateIsolated(
            reportService: new ThrowingGitPullerReportService(new OperationCanceledException(cts.Token)));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.RunAllAsync(request, progress, cts.Token));

        Assert.DoesNotContain(progress.Events, progressEvent =>
            progressEvent.Kind == GitPullerProgressEventKind.RunCompleted);
    }

    [Fact]
    public async Task CoreGitPullerSyncService_RunAllAsync_PreservesRunnerReportPaths_WhenReportWritingFails()
    {
        var runnerReportRoot = Path.Combine(TestRoot, "runner-reports", Guid.NewGuid().ToString("N"));
        var runnerLatestReportPath = Path.Combine(runnerReportRoot, GitPullerReportWriter.LatestReportFileName);
        var runnerRunReportPath = Path.Combine(runnerReportRoot, "git_update_report-runner.md");
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(TestRoot, []));
        var runner = new FakeGitPullerRunner(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults = [],
            LatestReportPath = runnerLatestReportPath,
            RunReportPath = runnerRunReportPath
        });
        using var service = CoreGitPullerSyncService.CreateIsolated(
            gitPullerRunner: runner,
            reportService: new ThrowingGitPullerReportService(new IOException("Report writer failed.")));

        var result = await service.RunAllAsync(request, progress: null, CancellationToken.None);

        Assert.Equal(runnerLatestReportPath, result.LatestReportPath);
        Assert.Equal(runnerRunReportPath, result.RunReportPath);
        Assert.Contains("Report writer failed", result.WarningMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CoreGitPullerSyncService_RetryRepositoriesAsync_ForwardsBatchContractUnchanged()
    {
        var request = new GitPullerRunRequest(
            new GitPullerOptions(),
            new RepositoryInventory(TestRoot, []));
        var expected = new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            WasCanceled = true,
            RepositoryResults = []
        };
        var runner = new FakeGitPullerRunner(expected);
        using var service = CoreGitPullerSyncService.CreateIsolated(gitPullerRunner: runner);
        var progress = new CapturingProgress();
        using var cancellationTokenSource = new CancellationTokenSource();
        var repositoryPaths = new[]
        {
            Path.Combine(TestRoot, "First"),
            Path.Combine(TestRoot, "Second")
        };

        var actual = await service.RetryRepositoriesAsync(
            request,
            repositoryPaths,
            progress,
            cancellationTokenSource.Token);

        Assert.Same(expected, actual);
        Assert.Same(request, runner.RetryRequest);
        Assert.Equal(repositoryPaths, runner.RetryRepositoryPaths);
        Assert.Same(progress, runner.RetryProgress);
        Assert.Equal(cancellationTokenSource.Token, runner.RetryCancellationToken);
    }

    [Theory]
    [InlineData("https://github.com/owner/repo.git", "https://github.com/owner/repo.git")]
    [InlineData("git@github.com:owner/repo.git", "https://github.com/owner/repo")]
    [InlineData("git@github-bf:bloooowfish/MyGitPuller.git", "https://github.com/bloooowfish/MyGitPuller")]
    [InlineData("ssh://git@github.com/owner/repo.git", "https://github.com/owner/repo")]
    public void RemoteLinkBuilder_BuildsBrowserUrlsForSupportedRemotes(string remoteUrl, string expectedBrowserUrl)
    {
        var builder = new RemoteLinkBuilder();

        var succeeded = builder.TryBuildBrowserUrl(remoteUrl, out var browserUrl);

        Assert.True(succeeded);
        Assert.Equal(expectedBrowserUrl, browserUrl);
    }

    [Fact]
    public void RemoteLinkBuilder_ReturnsFalseForUnsupportedRemotes()
    {
        var builder = new RemoteLinkBuilder();

        var succeeded = builder.TryBuildBrowserUrl("git@internal:owner/repo.git", out var browserUrl);

        Assert.False(succeeded);
        Assert.Equal(string.Empty, browserUrl);
    }

    [Theory]
    [InlineData("git@github.com:owner/repo.git", "https://github.com/owner/repo")]
    [InlineData("git@github-bf:bloooowfish/MyGitPuller.git", "https://github.com/bloooowfish/MyGitPuller")]
    [InlineData("ssh://git@github.com/owner/repo.git", "https://github.com/owner/repo")]
    public async Task LauncherActions_NormalizesBrowserableGitRemotes(string remoteUrl, string expectedBrowserUrl)
    {
        var launcher = new FakeFileSystemLauncher();
        var viewModel = new MainShellViewModel(
            TestRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(TestRoot, "Plugins"), 1, 0)],
            [Result("RemoteRepo", RepositoryResultStatus.Updated, remoteUrl: remoteUrl)],
            [],
            launcher: launcher);

        Assert.True(viewModel.CanOpenSelectedRemote);

        await viewModel.OpenSelectedRemoteAsync();

        Assert.Contains(expectedBrowserUrl, launcher.LaunchedUris);
    }

    [Fact]
    public async Task LauncherActions_HidesRemoteAction_WhenGitRemoteHasNoBrowserMapping()
    {
        var launcher = new FakeFileSystemLauncher();
        var viewModel = new MainShellViewModel(
            TestRoot,
            [new CategoryNavigationItemViewModel("Plugins", Path.Combine(TestRoot, "Plugins"), 1, 0)],
            [Result("RemoteRepo", RepositoryResultStatus.Updated, remoteUrl: "git@internal:owner/repo.git")],
            [],
            launcher: launcher);

        Assert.False(viewModel.CanOpenSelectedRemote);

        await viewModel.OpenSelectedRemoteAsync();

        Assert.Empty(launcher.LaunchedUris);
    }

    [Fact]
    public async Task RunSyncAsync_LoadsLibraryUsesRootScopedRequestAndAppendsCompletedResults()
    {
        var failedRepository = Descriptor("Plugins", "FailedRepo");
        var updatedRepository = Descriptor("Tools", "UpdatedRepo");
        var loadResult = LoadResult(failedRepository, updatedRepository);
        var service = new FakeGitPullerSyncService(loadResult);
        var releaseRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GitPullerRunRequest? capturedRequest = null;
        service.RunAllAsyncHandler = async (request, progress, cancellationToken) =>
        {
            capturedRequest = request;
            progress?.Report(GitPullerProgressEvent.RunStarted(request.Inventory.Repositories.Count));
            progress?.Report(GitPullerProgressEvent.RepositoryStarted(failedRepository, 2, 0));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(
                failedRepository,
                RepoResultFor(failedRepository, failed: true, newCommits: 0, Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)),
                totalRepositories: 2,
                completedRepositories: 1));

            await releaseRun.Task.WaitAsync(cancellationToken);

            progress?.Report(GitPullerProgressEvent.RepositoryStarted(updatedRepository, 2, 1));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(
                updatedRepository,
                RepoResultFor(updatedRepository, failed: false, newCommits: 3, diagnostic: null),
                totalRepositories: 2,
                completedRepositories: 2));

            return new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults =
                [
                    RepoResultFor(failedRepository, failed: true, newCommits: 0, Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)),
                    RepoResultFor(updatedRepository, failed: false, newCommits: 3, diagnostic: null)
                ]
            };
        };

        var viewModel = new MainShellViewModel(TestRoot, service);
        var runTask = viewModel.RunSyncAsync();

        await service.WaitForFirstRepositoryCompletionAsync();

        Assert.True(viewModel.IsRunning);
        Assert.False(viewModel.RunSyncCommand.CanExecute(null));
        Assert.Equal(1, viewModel.RunProgressCompleted);
        Assert.Equal(2, viewModel.RunProgressTotal);
        Assert.Equal("1 of 2 repositories completed", viewModel.RunProgressText);
        Assert.Equal(["FailedRepo"], viewModel.RepositoryResults.Select(result => result.Name).ToArray());
        Assert.Equal(0, Assert.Single(viewModel.Categories, category => category.Name == "Plugins").AttentionCount);
        Assert.Equal(0, GetRequiredPropertyValue<int>(viewModel.RepositoryTreeNodes[0], "AttentionCount"));

        releaseRun.SetResult();
        await runTask;

        Assert.False(viewModel.IsRunning);
        Assert.True(viewModel.RunSyncCommand.CanExecute(null));
        Assert.Same(loadResult.CreateRunRequest().Inventory, capturedRequest?.Inventory);
        Assert.Equal(TestRoot, capturedRequest?.Inventory.LibraryRoot);
        Assert.Equal(
            [RepositoryResultStatus.Failed, RepositoryResultStatus.Updated],
            viewModel.VisibleResults.Select(result => result.Status).ToArray());
        Assert.Equal(1, Assert.Single(viewModel.Categories, category => category.Name == "Plugins").AttentionCount);
        Assert.Equal(1, GetRequiredPropertyValue<int>(viewModel.RepositoryTreeNodes[0], "AttentionCount"));
        Assert.Equal(failedRepository.Path, viewModel.SelectedResult?.Path);
        Assert.Equal("2 of 2 repositories completed", viewModel.RunProgressText);
    }

    [Fact]
    public async Task RunSyncAsync_PreservesSelectedPath_WhenSelectionTemporarilyClearsDuringLiveSortUpdate()
    {
        var selectedRepository = Descriptor("Tools", "UpdatedRepo");
        var laterFailedRepository = Descriptor("Plugins", "FailedRepo");
        var service = new FakeGitPullerSyncService(LoadResult(selectedRepository, laterFailedRepository));
        var releaseRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.RunAllAsyncHandler = async (_, progress, cancellationToken) =>
        {
            var selectedResult = RepoResultFor(selectedRepository, failed: false, newCommits: 2, diagnostic: null);
            var laterFailedResult = RepoResultFor(
                laterFailedRepository,
                failed: true,
                newCommits: 0,
                Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));

            progress?.Report(GitPullerProgressEvent.RunStarted(2));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(selectedRepository, selectedResult, 2, 1));

            await releaseRun.Task.WaitAsync(cancellationToken);

            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(laterFailedRepository, laterFailedResult, 2, 2));

            return new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = []
            };
        };

        var viewModel = new MainShellViewModel(TestRoot, service);
        var runTask = viewModel.RunSyncAsync();

        await service.WaitForFirstRepositoryCompletionAsync();

        var initiallySelected = Assert.Single(viewModel.RepositoryResults);
        Assert.Same(initiallySelected, viewModel.SelectedResult);

        viewModel.SelectedResult = null;

        releaseRun.SetResult();
        await runTask;

        Assert.Equal(selectedRepository.Path, viewModel.SelectedResult?.Path);
        Assert.Equal(
            [RepositoryResultStatus.Failed, RepositoryResultStatus.Updated],
            viewModel.VisibleResults.Select(result => result.Status).ToArray());
    }

    [Fact]
    public async Task RunSyncAsync_FlushesDeferredNavigationRefresh_WhenRunFailsAfterPartialProgress()
    {
        var failedRepository = Descriptor("Plugins", "FailedRepo");
        var service = new FakeGitPullerSyncService(LoadResult(failedRepository));
        service.RunAllAsyncHandler = (_, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RunStarted(1));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(
                failedRepository,
                RepoResultFor(
                    failedRepository,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)),
                totalRepositories: 1,
                completedRepositories: 1));
            throw new InvalidOperationException("Injected run failure after progress.");
        };
        var viewModel = new MainShellViewModel(TestRoot, service);

        await viewModel.RunSyncAsync();

        Assert.True(viewModel.HasRunError);
        Assert.Contains("Injected run failure after progress", viewModel.RunErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(viewModel.Categories, category => category.Name == "Plugins").AttentionCount);
        Assert.Equal(1, GetRequiredPropertyValue<int>(viewModel.RepositoryTreeNodes[0], "AttentionCount"));
        Assert.Equal(failedRepository.Path, Assert.Single(viewModel.RepositoryResults).Path);
    }

    [Fact]
    public async Task RunSyncAsync_SelectsReplacementInstanceForTrackedPath_WhenSelectedResultIsReplaced()
    {
        var selectedRepository = Descriptor("Tools", "UpdatedRepo");
        var laterFailedRepository = Descriptor("Plugins", "FailedRepo");
        var service = new FakeGitPullerSyncService(LoadResult(selectedRepository, laterFailedRepository));
        var releaseRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.RunAllAsyncHandler = async (_, progress, cancellationToken) =>
        {
            var initialSelectedResult = RepoResultFor(selectedRepository, failed: false, newCommits: 1, diagnostic: null);
            var replacementSelectedResult = RepoResultFor(selectedRepository, failed: false, newCommits: 4, diagnostic: null);
            var laterFailedResult = RepoResultFor(
                laterFailedRepository,
                failed: true,
                newCommits: 0,
                Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));

            progress?.Report(GitPullerProgressEvent.RunStarted(2));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(selectedRepository, initialSelectedResult, 2, 1));

            await releaseRun.Task.WaitAsync(cancellationToken);

            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(laterFailedRepository, laterFailedResult, 2, 2));

            return new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults =
                [
                    replacementSelectedResult,
                    laterFailedResult
                ]
            };
        };

        var viewModel = new MainShellViewModel(TestRoot, service);
        var runTask = viewModel.RunSyncAsync();

        await service.WaitForFirstRepositoryCompletionAsync();

        var initiallySelected = Assert.Single(viewModel.RepositoryResults);
        Assert.Same(initiallySelected, viewModel.SelectedResult);

        viewModel.SelectedResult = null;

        releaseRun.SetResult();
        await runTask;

        var replacement = Assert.Single(viewModel.RepositoryResults, result => result.Path == selectedRepository.Path);
        Assert.NotSame(initiallySelected, replacement);
        Assert.Equal(4, replacement.NewCommitsCount);
        Assert.Same(replacement, viewModel.SelectedResult);
    }

    [Fact]
    public async Task RetrySelectedAsync_UsesPreviousRunRequestAndReplacesSelectedRepositoryResult()
    {
        var repository = Descriptor("Plugins", "RetryMe");
        var loadResult = LoadResult(repository);
        var service = new FakeGitPullerSyncService(loadResult);
        service.RunAllAsyncHandler = (request, progress, _) =>
        {
            var failedResult = RepoResultFor(
                repository,
                failed: true,
                newCommits: 0,
                Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
            progress?.Report(GitPullerProgressEvent.RunStarted(1));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(repository, failedResult, 1, 1));
            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [failedResult]
            });
        };

        GitPullerRunRequest? retryRequest = null;
        service.RetryRepositoryAsyncHandler = (request, repoPath, progress, _) =>
        {
            retryRequest = request;
            var retryResult = RepoResultFor(repository, failed: false, newCommits: 2, diagnostic: null);
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(repository, retryResult, 1, 1));
            return Task.FromResult(retryResult);
        };

        var runStateStore = new FakeRunStateStore();
        var viewModel = new MainShellViewModel(
            TestRoot,
            service,
            runStateStore: runStateStore);
        await viewModel.RunSyncAsync();
        var failedViewModel = Assert.Single(viewModel.RepositoryResults);
        Assert.Equal(RepositoryResultStatus.Failed, failedViewModel.Status);
        Assert.True(viewModel.RetrySelectedCommand.CanExecute(null));
        runStateStore.SavedStates.Clear();

        await viewModel.RetrySelectedAsync();

        var replacement = Assert.Single(viewModel.RepositoryResults);
        Assert.Same(loadResult.CreateRunRequest().Inventory, retryRequest?.Inventory);
        Assert.Equal(repository.Path, replacement.Path);
        Assert.Equal(RepositoryResultStatus.Updated, replacement.Status);
        Assert.Same(replacement, viewModel.SelectedResult);
        Assert.Contains(runStateStore.SavedStates, state => state.Status == PersistedRunStatus.Running);
        Assert.Equal(PersistedRunStatus.Completed, runStateStore.SavedStates[^1].Status);
        Assert.Equal("Retry completed: RetryMe", runStateStore.SavedStates[^1].Message);
    }

    [Fact]
    public async Task RetrySelectedIssuesAsync_UsesOneInventoryOrderedBatchAndPersistsAllResults()
    {
        var first = Descriptor("Plugins", "First");
        var second = Descriptor("Plugins", "Second");
        var service = new FakeGitPullerSyncService(LoadResult(second, first));
        service.RunAllAsyncHandler = (_, _, _) => Task.FromResult(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults =
            [
                RepoResultFor(
                    first,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)),
                RepoResultFor(
                    second,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error))
            ]
        });

        IReadOnlyList<string>? requestedPaths = null;
        service.RetryRepositoriesAsyncHandler = (_, repositoryPaths, progress, _) =>
        {
            requestedPaths = repositoryPaths.ToArray();
            var firstResult = RepoResultFor(first, failed: false, newCommits: 1, diagnostic: null);
            var secondResult = RepoResultFor(second, failed: false, newCommits: 1, diagnostic: null);
            var result = new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [secondResult, firstResult]
            };
            progress?.Report(GitPullerProgressEvent.RunStarted(2));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(first, firstResult, 2, 1));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(second, secondResult, 2, 2));
            progress?.Report(GitPullerProgressEvent.RunCompleted(result));
            return Task.FromResult(result);
        };

        var runStateStore = new FakeRunStateStore();
        var viewModel = new MainShellViewModel(TestRoot, service, runStateStore: runStateStore);
        await viewModel.RunSyncAsync();
        viewModel.SelectedResultFilter = RepositoryResultFilter.Retryable;

        Assert.True(viewModel.RetrySelectedIssuesCommand.CanExecute(null));

        await viewModel.RetrySelectedIssuesAsync();

        Assert.Equal(1, service.RetryRepositoriesCallCount);
        Assert.Equal(0, service.RetryCallCount);
        Assert.Equal([second.Path, first.Path], requestedPaths);
        Assert.All(viewModel.RepositoryResults, result => Assert.Equal(RepositoryResultStatus.Updated, result.Status));
        Assert.Contains("Retried 2 repositories", viewModel.RunStatusMessage, StringComparison.Ordinal);
        Assert.Equal(0, viewModel.SelectedRetryIssueCount);
        Assert.Equal(PersistedRunStatus.Completed, runStateStore.SavedStates[^1].Status);
        Assert.All(
            runStateStore.SavedStates[^1].RepositoryResults,
            result => Assert.Equal(RepositoryResultStatus.Updated, result.Status));
    }

    [Fact]
    public async Task RetrySelectedIssuesAsync_RetriesOnlySelectedRetryableResults()
    {
        var first = Descriptor("Plugins", "First");
        var second = Descriptor("Plugins", "Second");
        var service = new FakeGitPullerSyncService(LoadResult(first, second));
        service.RunAllAsyncHandler = (_, _, _) => Task.FromResult(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults =
            [
                RepoResultFor(
                    first,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)),
                RepoResultFor(
                    second,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error))
            ]
        });

        IReadOnlyList<string>? requestedPaths = null;
        service.RetryRepositoriesAsyncHandler = (_, repositoryPaths, progress, _) =>
        {
            requestedPaths = repositoryPaths.ToArray();
            var retryResult = RepoResultFor(second, failed: false, newCommits: 1, diagnostic: null);
            var result = new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [retryResult]
            };
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(second, retryResult, 1, 1));
            return Task.FromResult(result);
        };

        var viewModel = new MainShellViewModel(TestRoot, service);
        await viewModel.RunSyncAsync();
        viewModel.SelectedResultFilter = RepositoryResultFilter.Retryable;
        viewModel.SetRetryIssueSelected(first.Path, selected: false);

        await viewModel.RetrySelectedIssuesAsync();

        Assert.Equal([second.Path], requestedPaths);
        Assert.Equal(1, service.RetryRepositoriesCallCount);
        Assert.Equal(0, service.RetryCallCount);
        Assert.Equal(RepositoryResultStatus.Failed, viewModel.RepositoryResults.Single(result => result.Path == first.Path).Status);
        Assert.Equal(RepositoryResultStatus.Updated, viewModel.RepositoryResults.Single(result => result.Path == second.Path).Status);
        Assert.Equal(1, viewModel.RetryableCount);
        Assert.Equal(0, viewModel.SelectedRetryIssueCount);
        Assert.Contains("1 retryable issue", viewModel.RunStatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetrySelectedIssuesAsync_IsolatesRepositoryFailureAndPersistsSiblingSuccess()
    {
        var first = Descriptor("Plugins", "First");
        var second = Descriptor("Plugins", "Second");
        var service = new FakeGitPullerSyncService(LoadResult(first, second));
        service.RunAllAsyncHandler = (_, _, _) => Task.FromResult(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults =
            [
                RepoResultFor(
                    first,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)),
                RepoResultFor(
                    second,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error))
            ]
        });
        service.RetryRepositoriesAsyncHandler = (_, repositoryPaths, progress, _) =>
        {
            Assert.Equal(2, repositoryPaths.Count);
            var succeeded = RepoResultFor(first, failed: false, newCommits: 1, diagnostic: null);
            var failed = RepoResultFor(
                second,
                failed: true,
                newCommits: 0,
                Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
            var result = new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [succeeded, failed]
            };
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(first, succeeded, 2, 1));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(second, failed, 2, 2));
            return Task.FromResult(result);
        };

        var runStateStore = new FakeRunStateStore();
        var viewModel = new MainShellViewModel(TestRoot, service, runStateStore: runStateStore);
        await viewModel.RunSyncAsync();
        viewModel.SelectedResultFilter = RepositoryResultFilter.Retryable;
        runStateStore.SavedStates.Clear();

        await viewModel.RetrySelectedIssuesAsync();

        Assert.Equal(1, service.RetryRepositoriesCallCount);
        Assert.Equal(RepositoryResultStatus.Updated, viewModel.RepositoryResults.Single(result => result.Path == first.Path).Status);
        Assert.Equal(RepositoryResultStatus.Failed, viewModel.RepositoryResults.Single(result => result.Path == second.Path).Status);
        Assert.Equal(1, viewModel.SelectedRetryIssueCount);
        Assert.Contains("1 retryable issue", viewModel.RunStatusMessage, StringComparison.Ordinal);
        var finalState = runStateStore.SavedStates[^1];
        Assert.Equal(PersistedRunStatus.Completed, finalState.Status);
        Assert.Equal(RepositoryResultStatus.Updated, finalState.RepositoryResults.Single(result => result.Path == first.Path).Status);
        Assert.Equal(RepositoryResultStatus.Failed, finalState.RepositoryResults.Single(result => result.Path == second.Path).Status);
    }

    [Fact]
    public async Task RetrySelectedIssuesAsync_CanceledBatchPreservesCompletedResultAndPersistsPartialState()
    {
        var first = Descriptor("Plugins", "First");
        var second = Descriptor("Plugins", "Second");
        var service = new FakeGitPullerSyncService(LoadResult(first, second));
        service.RunAllAsyncHandler = (_, _, _) => Task.FromResult(new GitPullerRunResult
        {
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            RepositoryResults =
            [
                RepoResultFor(
                    first,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error)),
                RepoResultFor(
                    second,
                    failed: true,
                    newCommits: 0,
                    Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error))
            ]
        });
        service.RetryRepositoriesAsyncHandler = (_, repositoryPaths, progress, _) =>
        {
            Assert.Equal(2, repositoryPaths.Count);
            var completed = RepoResultFor(first, failed: false, newCommits: 1, diagnostic: null);
            progress?.Report(GitPullerProgressEvent.RunStarted(2));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(first, completed, 2, 1));
            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                WasCanceled = true,
                RepositoryResults = [completed]
            });
        };

        var runStateStore = new FakeRunStateStore();
        var viewModel = new MainShellViewModel(TestRoot, service, runStateStore: runStateStore);
        await viewModel.RunSyncAsync();
        viewModel.SelectedResultFilter = RepositoryResultFilter.Retryable;
        runStateStore.SavedStates.Clear();

        await viewModel.RetrySelectedIssuesAsync();

        Assert.Equal(1, service.RetryRepositoriesCallCount);
        Assert.False(viewModel.IsRunning);
        Assert.True(viewModel.HasRunError);
        Assert.Contains("canceled", viewModel.RunErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(RepositoryResultStatus.Updated, viewModel.RepositoryResults.Single(result => result.Path == first.Path).Status);
        Assert.Equal(RepositoryResultStatus.Failed, viewModel.RepositoryResults.Single(result => result.Path == second.Path).Status);
        Assert.Equal(1, viewModel.SelectedRetryIssueCount);
        var finalState = runStateStore.SavedStates[^1];
        Assert.Equal(PersistedRunStatus.Canceled, finalState.Status);
        Assert.Equal(1, finalState.CompletedRepositories);
        Assert.Equal(2, finalState.TotalRepositories);
        Assert.Equal(2, finalState.RepositoryResults.Count);
        Assert.Equal(RepositoryResultStatus.Updated, finalState.RepositoryResults.Single(result => result.Path == first.Path).Status);
        Assert.Equal(RepositoryResultStatus.Failed, finalState.RepositoryResults.Single(result => result.Path == second.Path).Status);
    }

    [Fact]
    public async Task RunSyncAsync_ExposesLoadFailureAsStatusInsteadOfThrowing()
    {
        var service = new FakeGitPullerSyncService(LoadResult());
        service.LoadLibraryAsyncHandler = (_, _) => throw new InvalidOperationException("Config file is invalid.");
        var viewModel = new MainShellViewModel(TestRoot, service);

        await viewModel.RunSyncAsync();

        Assert.False(viewModel.IsRunning);
        Assert.True(viewModel.HasRunError);
        Assert.Contains("Config file is invalid.", viewModel.RunErrorMessage);
        Assert.Empty(viewModel.RepositoryResults);
    }

    [Fact]
    public async Task InitializeAsync_MarksBusyAndPreventsRunSyncOverlapDuringSlowLoad()
    {
        var repository = Descriptor("Plugins", "SlowInitRepo");
        var service = new FakeGitPullerSyncService(LoadResult(repository));
        var firstLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.LoadLibraryAsyncHandler = async (_, cancellationToken) =>
        {
            if (service.LoadCallCount == 1)
            {
                firstLoadStarted.SetResult();
                await releaseFirstLoad.Task.WaitAsync(cancellationToken);
            }

            return LoadResult(repository);
        };

        var viewModel = new MainShellViewModel(TestRoot, service);
        var initializeTask = viewModel.InitializeAsync();
        await firstLoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsRunning);
        Assert.False(viewModel.RunSyncCommand.CanExecute(null));

        await viewModel.RunSyncAsync();

        Assert.Equal(1, service.LoadCallCount);
        Assert.Equal(0, service.RunAllCallCount);

        releaseFirstLoad.SetResult();
        await initializeTask;

        Assert.False(viewModel.IsRunning);
        Assert.True(viewModel.RunSyncCommand.CanExecute(null));
    }

    [Fact]
    public async Task RunSyncAsync_LoadFailureAfterSuccessfulRunClearsStaleResultsAndRetryState()
    {
        var repository = Descriptor("Plugins", "PreviouslyFailedRepo");
        var loadResult = LoadResult(repository);
        var service = new FakeGitPullerSyncService(loadResult);
        var failReload = false;
        service.LoadLibraryAsyncHandler = (_, _) => failReload
            ? throw new InvalidOperationException("Reload failed.")
            : Task.FromResult(loadResult);
        service.RunAllAsyncHandler = (request, progress, _) =>
        {
            var failedResult = RepoResultFor(
                repository,
                failed: true,
                newCommits: 0,
                Diagnostic(RetryPolicy.Recommended, DiagnosticSeverity.Error));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(repository, failedResult, 1, 1));
            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [failedResult]
            });
        };

        var viewModel = new MainShellViewModel(TestRoot, service);
        await viewModel.RunSyncAsync();

        Assert.Single(viewModel.RepositoryResults);
        Assert.True(viewModel.RetrySelectedCommand.CanExecute(null));

        failReload = true;
        await viewModel.RunSyncAsync();

        Assert.True(viewModel.HasRunError);
        Assert.Empty(viewModel.RepositoryResults);
        Assert.Null(viewModel.SelectedResult);
        Assert.False(viewModel.RetrySelectedCommand.CanExecute(null));
    }

    [Fact]
    public async Task RunSyncAsync_RunCompletedProgressEventIsSingleFinalizationSource()
    {
        var repository = Descriptor("Tools", "ProgressCompletedRepo");
        var progressResult = RepoResultFor(repository, failed: false, newCommits: 4, diagnostic: null);
        var service = new FakeGitPullerSyncService(LoadResult(repository));
        service.RunAllAsyncHandler = (_, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RunCompleted(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [progressResult]
            }));

            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = []
            });
        };

        var viewModel = new MainShellViewModel(TestRoot, service);
        await viewModel.RunSyncAsync();

        var result = Assert.Single(viewModel.RepositoryResults);
        Assert.Equal(repository.Path, result.Path);
        Assert.Equal(1, viewModel.RunProgressCompleted);
        Assert.Equal(1, viewModel.RunProgressTotal);
        Assert.Equal("1 of 1 repositories completed", viewModel.RunProgressText);
    }

    [Theory]
    [InlineData(108)]
    [InlineData(1000)]
    public async Task InitializeAsync_BulkRestoresPersistedRowsWithOneProjectionAndTreeRefresh(int repositoryCount)
    {
        var completedAt = new DateTimeOffset(2026, 7, 13, 9, 30, 0, TimeSpan.Zero);
        var repositories = Enumerable.Range(0, repositoryCount)
            .Select(index => Descriptor("Plugins", $"Restore-{index:D4}"))
            .ToArray();
        var persistedResults = repositories
            .Select(repository => new PersistedRepositoryResult
            {
                Name = repository.Name,
                Category = repository.Category,
                Path = repository.Path,
                RemoteUrl = repository.RemoteUrl ?? string.Empty,
                Status = RepositoryResultStatus.Updated,
                NewCommitsCount = 1,
                ElapsedMilliseconds = 125,
                CompletedAt = completedAt,
                LogLines = ["fast-forwarded simulated repository"]
            })
            .ToList();
        var store = new FakeRunStateStore
        {
            LoadedState = new PersistedRunState
            {
                LibraryRoot = TestRoot,
                Status = PersistedRunStatus.Completed,
                StartedAt = completedAt.AddMinutes(-1),
                CompletedAt = completedAt,
                CompletedRepositories = repositoryCount,
                TotalRepositories = repositoryCount,
                Message = "Sync completed.",
                RepositoryResults = persistedResults
            }
        };
        var service = new FakeGitPullerSyncService(
            LoadResult(new GitPullerOptions(), repositories, ["Plugins"]));
        var viewModel = new MainShellViewModel(TestRoot, service, runStateStore: store);
        var collectionActions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        var changedProperties = new List<string>();
        viewModel.RepositoryResults.CollectionChanged += (_, args) => collectionActions.Add(args.Action);
        viewModel.PropertyChanged += TrackChangedProperty(changedProperties);

        await viewModel.InitializeAsync();

        Assert.Equal(repositoryCount, viewModel.RepositoryResults.Count);
        Assert.Equal(
            [System.Collections.Specialized.NotifyCollectionChangedAction.Reset],
            collectionActions);
        Assert.Equal(1, changedProperties.Count(name => name == nameof(MainShellViewModel.VisibleResults)));
        Assert.Equal(1, changedProperties.Count(name => name == nameof(MainShellViewModel.VisibleResultCount)));
        Assert.Equal(1, changedProperties.Count(name => name == nameof(MainShellViewModel.ResultSummary)));
        Assert.Equal(1, changedProperties.Count(name => name == nameof(MainShellViewModel.CategoryNavigationItems)));
        Assert.Equal(1, changedProperties.Count(name => name == nameof(MainShellViewModel.RepositoryTreeNodes)));
    }

    [Fact]
    public async Task RunStateStore_LoadAsync_ExecutesLegacyLoadOffCallingThread()
    {
        var store = new FakeRunStateStore();
        Task<PersistedRunState?>? loadTask = null;
        var callingThreadId = 0;
        var callingThread = new Thread(() =>
        {
            callingThreadId = Environment.CurrentManagedThreadId;
            loadTask = ((IRunStateStore)store).LoadAsync(TestRoot);
        });

        callingThread.Start();
        Assert.True(callingThread.Join(TimeSpan.FromSeconds(5)));
        await Assert.IsAssignableFrom<Task<PersistedRunState?>>(loadTask);

        Assert.NotEqual(0, store.LoadThreadId);
        Assert.NotEqual(callingThreadId, store.LoadThreadId);
    }

    [Fact]
    public async Task RunSyncAsync_CompleteProgress_DoesNotReplayIdenticalFinalRows()
    {
        var repositories = new[]
        {
            Descriptor("Plugins", "FirstComplete"),
            Descriptor("Tools", "SecondComplete")
        };
        var progressResults = repositories
            .Select(repository => RepoResultFor(repository, failed: false, newCommits: 2, diagnostic: null))
            .ToArray();
        var finalResults = repositories
            .Select(repository => RepoResultFor(repository, failed: false, newCommits: 2, diagnostic: null))
            .ToArray();
        var service = new FakeGitPullerSyncService(LoadResult(repositories));
        RepositoryResultViewModel[] progressRows = [];
        MainShellViewModel? viewModel = null;
        service.RunAllAsyncHandler = (_, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RunStarted(repositories.Length));
            for (var index = 0; index < repositories.Length; index++)
            {
                progress?.Report(GitPullerProgressEvent.RepositoryCompleted(
                    repositories[index],
                    progressResults[index],
                    repositories.Length,
                    index + 1));
            }

            progressRows = viewModel!.RepositoryResults.ToArray();
            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = finalResults
            });
        };
        viewModel = new MainShellViewModel(TestRoot, service);
        var collectionActions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        viewModel.RepositoryResults.CollectionChanged += (_, args) => collectionActions.Add(args.Action);

        await viewModel.RunSyncAsync();

        Assert.Equal(
            [
                System.Collections.Specialized.NotifyCollectionChangedAction.Add,
                System.Collections.Specialized.NotifyCollectionChangedAction.Add
            ],
            collectionActions);
        Assert.Same(progressRows[0], viewModel.RepositoryResults[0]);
        Assert.Same(progressRows[1], viewModel.RepositoryResults[1]);
    }

    [Fact]
    public async Task RunSyncAsync_PartialProgress_BulkFillsMissingRowsAndPreservesViewState()
    {
        var completedRepository = Descriptor("Plugins", "KeepSelected");
        var finalOnlyRepository = Descriptor("Plugins", "FinalOnly");
        var progressResult = RepoResultFor(completedRepository, failed: false, newCommits: 2, diagnostic: null);
        var matchingFinalResult = RepoResultFor(completedRepository, failed: false, newCommits: 2, diagnostic: null);
        var finalOnlyResult = RepoResultFor(finalOnlyRepository, failed: false, newCommits: 0, diagnostic: null);
        var service = new FakeGitPullerSyncService(LoadResult(completedRepository, finalOnlyRepository));
        MainShellViewModel? viewModel = null;
        RepositoryResultViewModel? progressRow = null;
        service.RunAllAsyncHandler = (_, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RunStarted(2));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(
                completedRepository,
                progressResult,
                totalRepositories: 2,
                completedRepositories: 1));
            progressRow = Assert.Single(viewModel!.RepositoryResults);
            viewModel.SelectedFolderNode = Assert.Single(
                viewModel.RepositoryTreeNodes,
                node => string.Equals(node.FullCategoryName, "Plugins", StringComparison.Ordinal));
            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [matchingFinalResult, finalOnlyResult]
            });
        };
        viewModel = new MainShellViewModel(TestRoot, service)
        {
            SelectedResultFilter = RepositoryResultFilter.Updated,
            RepositorySearchText = "KeepSelected"
        };
        var collectionActions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        viewModel.RepositoryResults.CollectionChanged += (_, args) => collectionActions.Add(args.Action);

        await viewModel.RunSyncAsync();

        Assert.Equal(
            [
                System.Collections.Specialized.NotifyCollectionChangedAction.Add,
                System.Collections.Specialized.NotifyCollectionChangedAction.Reset
            ],
            collectionActions);
        Assert.Equal(2, viewModel.RepositoryResults.Count);
        Assert.Same(progressRow, viewModel.RepositoryResults.Single(result => result.Path == completedRepository.Path));
        Assert.Same(progressRow, viewModel.SelectedResult);
        Assert.Equal(RepositoryResultFilter.Updated, viewModel.SelectedResultFilter);
        Assert.Equal("KeepSelected", viewModel.RepositorySearchText);
        Assert.Equal("Plugins", viewModel.SelectedFolderNode?.FullCategoryName);
        Assert.Same(progressRow, Assert.Single(viewModel.VisibleResults));
    }

    [Fact]
    public async Task RunSyncAsync_FinalOnly_UsesOneBatchAndOneDerivedRefresh()
    {
        var repositories = new[]
        {
            Descriptor("Plugins", "FinalFirst"),
            Descriptor("Tools", "FinalSecond")
        };
        var finalResults = repositories
            .Select(repository => RepoResultFor(repository, failed: false, newCommits: 1, diagnostic: null))
            .ToArray();
        var service = new FakeGitPullerSyncService(LoadResult(repositories));
        var changedProperties = new List<string>();
        service.RunAllAsyncHandler = (_, _, _) =>
        {
            changedProperties.Clear();
            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = finalResults
            });
        };
        var viewModel = new MainShellViewModel(TestRoot, service);
        var collectionActions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        viewModel.RepositoryResults.CollectionChanged += (_, args) => collectionActions.Add(args.Action);
        viewModel.PropertyChanged += TrackChangedProperty(changedProperties);

        await viewModel.RunSyncAsync();

        Assert.Equal(
            [System.Collections.Specialized.NotifyCollectionChangedAction.Reset],
            collectionActions);
        Assert.Equal(1, changedProperties.Count(name => name == nameof(MainShellViewModel.VisibleResults)));
        Assert.Equal(1, changedProperties.Count(name => name == nameof(MainShellViewModel.CategoryNavigationItems)));
        Assert.Equal(1, changedProperties.Count(name => name == nameof(MainShellViewModel.RepositoryTreeNodes)));
    }

    [Fact]
    public async Task RunSyncAsync_FinalBatch_ReplacesOnlyChangedImmutableRows()
    {
        var unchangedRepository = Descriptor("Plugins", "Unchanged");
        var changedRepository = Descriptor("Tools", "Changed");
        var initialUnchanged = RepoResultFor(unchangedRepository, failed: false, newCommits: 1, diagnostic: null);
        var initialChanged = RepoResultFor(changedRepository, failed: false, newCommits: 1, diagnostic: null);
        var finalUnchanged = RepoResultFor(unchangedRepository, failed: false, newCommits: 1, diagnostic: null);
        var finalChanged = RepoResultFor(changedRepository, failed: false, newCommits: 4, diagnostic: null);
        var service = new FakeGitPullerSyncService(LoadResult(unchangedRepository, changedRepository));
        RepositoryResultViewModel[] progressRows = [];
        MainShellViewModel? viewModel = null;
        service.RunAllAsyncHandler = (_, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(unchangedRepository, initialUnchanged, 2, 1));
            progress?.Report(GitPullerProgressEvent.RepositoryCompleted(changedRepository, initialChanged, 2, 2));
            progressRows = viewModel!.RepositoryResults.ToArray();
            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = [finalUnchanged, finalChanged]
            });
        };
        viewModel = new MainShellViewModel(TestRoot, service);

        await viewModel.RunSyncAsync();

        Assert.Same(progressRows[0], viewModel.RepositoryResults.Single(result => result.Path == unchangedRepository.Path));
        var replacement = viewModel.RepositoryResults.Single(result => result.Path == changedRepository.Path);
        Assert.NotSame(progressRows[1], replacement);
        Assert.Equal(4, replacement.NewCommitsCount);
    }

    [Fact]
    public void RepositoryResults_KeepNativeListViewVirtualizationAndFolderExpansionRestoration()
    {
        var xaml = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml");
        var codeBehind = ReadRepositoryFile("GitPuller.WinUI", "Views", "MainPage.xaml.cs");

        Assert.Contains("<ListView", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"RepositoryResultsListView\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding VisibleResults}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"RepositoryResultsItemsControl\"", xaml, StringComparison.Ordinal);
        Assert.Contains("var expandedFolderNames = GetExpandedFolderNames();", codeBehind, StringComparison.Ordinal);
        Assert.Contains("expandedFolderNames.Contains(folderNode.FullCategoryName)", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunSyncAsync_SameTick108Events_CoalescesUiDrainAndCheckpointsFinalState()
    {
        const int repositoryCount = 108;
        var repositories = Enumerable.Range(0, repositoryCount)
            .Select(index => Descriptor("Plugins", $"Burst-{index:D3}"))
            .ToArray();
        var progressResults = repositories
            .Select(repository => RepoResultFor(repository, failed: false, newCommits: 1, diagnostic: null))
            .ToArray();
        var finalResults = repositories
            .Select(repository => RepoResultFor(repository, failed: false, newCommits: 1, diagnostic: null))
            .ToArray();
        var service = new FakeGitPullerSyncService(
            LoadResult(new GitPullerOptions(), repositories, ["Plugins"]));
        var burstReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.RunAllAsyncHandler = (_, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RunStarted(repositoryCount));
            for (var index = 0; index < repositoryCount; index++)
            {
                progress?.Report(GitPullerProgressEvent.RepositoryStarted(
                    repositories[index],
                    repositoryCount,
                    index));
                progress?.Report(GitPullerProgressEvent.RepositoryCompleted(
                    repositories[index],
                    progressResults[index],
                    repositoryCount,
                    index + 1));
            }

            burstReported.TrySetResult();

            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = finalResults
            });
        };
        var store = new FakeRunStateStore();
        var dispatcher = new QueuedViewModelDispatcher();
        var viewModel = new MainShellViewModel(
            TestRoot,
            service,
            dispatcher,
            runStateStore: store);
        var changedProperties = new List<string>();
        var collectionActions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        viewModel.PropertyChanged += TrackChangedProperty(changedProperties);
        viewModel.RepositoryResults.CollectionChanged += (_, args) => collectionActions.Add(args.Action);

        var runTask = viewModel.RunSyncAsync();
        await burstReported.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await FlushUntilCompletedAsync(runTask, dispatcher);

        Assert.Equal(repositoryCount, viewModel.RepositoryResults.Count);
        Assert.Equal(1, collectionActions.Count(action => action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        Assert.True(dispatcher.EnqueueCallCount <= 2, $"Expected at most two dispatcher enqueues, got {dispatcher.EnqueueCallCount}.");
        Assert.True(
            changedProperties.Count(name => name == nameof(MainShellViewModel.VisibleResults)) <= 3,
            "VisibleResults notifications were not coalesced.");
        Assert.True(
            changedProperties.Count(name => name == nameof(MainShellViewModel.RunProgressCompleted)) <= 3,
            "Progress notifications were not reduced by at least 80%.");
        Assert.InRange(store.SavedStates.Count, 2, 25);
        Assert.Equal(PersistedRunStatus.Running, store.SavedStates[0].Status);
        var finalState = store.SavedStates[^1];
        Assert.Equal(PersistedRunStatus.Completed, finalState.Status);
        Assert.Equal(repositoryCount, finalState.RepositoryResults.Count);

        await viewModel.DisposeAsync();
    }

    [Fact]
    public async Task RunSyncAsync_RepositoryStartedBurst_PerformsNoExtraPhysicalRunningSave()
    {
        var repository = Descriptor("Plugins", "StartedOnly");
        var service = new FakeGitPullerSyncService(LoadResult(repository));
        service.RunAllAsyncHandler = (_, progress, _) =>
        {
            progress?.Report(GitPullerProgressEvent.RunStarted(108));
            for (var index = 0; index < 108; index++)
            {
                progress?.Report(GitPullerProgressEvent.RepositoryStarted(repository, 108, 0));
            }

            return Task.FromResult(new GitPullerRunResult
            {
                StartedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                RepositoryResults = []
            });
        };
        var store = new FakeRunStateStore();
        var dispatcher = new QueuedViewModelDispatcher();
        var viewModel = new MainShellViewModel(TestRoot, service, dispatcher, runStateStore: store);

        var runTask = viewModel.RunSyncAsync();
        await FlushUntilCompletedAsync(runTask, dispatcher);

        Assert.Single(store.SavedStates, state => state.Status == PersistedRunStatus.Running);
        Assert.Equal(PersistedRunStatus.Completed, store.SavedStates[^1].Status);

        await viewModel.DisposeAsync();
    }

    private static MainShellViewModel CreateViewModel(
        params RepositoryResultViewModel[] results)
    {
        return CreateViewModel(
            repositoryManagementService: null,
            launcher: null,
            results);
    }

    private static MainShellViewModel CreateViewModel(
        IRepositoryManagementService? repositoryManagementService,
        IFileSystemLauncher? launcher = null,
        params RepositoryResultViewModel[] results)
    {
        return new MainShellViewModel(
            TestRoot,
            [
                new CategoryNavigationItemViewModel("Plugins", Path.Combine(TestRoot, "Plugins"), 2, 1),
                new CategoryNavigationItemViewModel("Tools", Path.Combine(TestRoot, "Tools"), 1, 0)
            ],
            results,
            [],
            repositoryManagementService: repositoryManagementService,
            launcher: launcher);
    }

    private static async Task<MainShellViewModel> CreateHierarchicalTreeViewModelAsync()
    {
        var repositories = new[]
        {
            Descriptor("Dalamud Plugins/CombatReborn", "CombatReborn"),
            Descriptor("Dalamud Plugins/Punish", "Punish"),
            Descriptor("FF14_CS", "FF14_CS"),
            Descriptor("FF14_CS/ProjectChronofoil", "ProjectChronofoil"),
            Descriptor("Utils", "Utils")
        };
        var categories = new[]
        {
            "Dalamud Plugins",
            "Dalamud Plugins/CombatReborn",
            "Dalamud Plugins/Punish",
            "FF14_CS",
            "FF14_CS/ProjectChronofoil",
            "Utils"
        };
        var syncService = new FakeGitPullerSyncService(LoadResult(new GitPullerOptions(), repositories, categories));
        var viewModel = new MainShellViewModel(TestRoot, syncService);
        await viewModel.InitializeAsync();

        viewModel.RepositoryResults.Add(Result(
            "CombatReborn",
            RepositoryResultStatus.Failed,
            category: "Dalamud Plugins/CombatReborn"));
        viewModel.RepositoryResults.Add(Result(
            "Punish",
            RepositoryResultStatus.Clean,
            category: "Dalamud Plugins/Punish"));
        viewModel.RepositoryResults.Add(Result(
            "FF14_CS",
            RepositoryResultStatus.Updated,
            category: "FF14_CS"));
        viewModel.RepositoryResults.Add(Result(
            "ProjectChronofoil",
            RepositoryResultStatus.Warning,
            category: "FF14_CS/ProjectChronofoil"));
        viewModel.RepositoryResults.Add(Result(
            "Utils",
            RepositoryResultStatus.Updated,
            category: "Utils"));

        return viewModel;
    }

    private static RepositoryResultViewModel Result(
        string name,
        RepositoryResultStatus status,
        FailureDiagnostic? diagnostic = null,
        string category = "Plugins",
        string? remoteUrl = null)
    {
        return new RepositoryResultViewModel(
            name,
            category,
            Path.Combine(TestRoot, category, name),
            remoteUrl ?? $"https://github.com/example/{name}.git",
            status,
            newCommitsCount: status == RepositoryResultStatus.Updated ? 3 : 0,
            elapsed: TimeSpan.FromSeconds(2),
            diagnostic,
            [$"{name} diagnostic text that should remain available for wrapping in the shell."]);
    }

    private static FailureDiagnostic Diagnostic(RetryPolicy retryPolicy, DiagnosticSeverity severity)
    {
        return new FailureDiagnostic(
            FailureCategory.NetworkTimeout,
            retryPolicy,
            severity,
            "Diagnostic title",
            "Diagnostic explanation",
            "Diagnostic suggested action",
            "Diagnostic evidence",
            RelatedPath: null,
            RelatedCommand: "git fetch --all --prune");
    }

    private static FailureDiagnostic InvalidAddDiagnostic(string title)
    {
        return new FailureDiagnostic(
            FailureCategory.InvalidCloneRequest,
            RetryPolicy.BlockedUntilAction,
            DiagnosticSeverity.Error,
            title,
            "The add request is invalid.",
            "Fix the clone input and preview it again.",
            title,
            RelatedPath: null,
            RelatedCommand: null);
    }

    private static RepositoryDescriptor Descriptor(string category, string name)
    {
        return new RepositoryDescriptor(
            Path.Combine(TestRoot, category, name),
            name,
            category,
            $"https://github.com/example/{name}.git");
    }

    private static RepositoryAddPreview ValidAddPreview(RepositoryAddRequest request)
    {
        var repositoryName = string.IsNullOrWhiteSpace(request.FolderNameOverride)
            ? Path.GetFileNameWithoutExtension(new Uri(request.RemoteUrl).AbsolutePath)
            : request.FolderNameOverride;
        var targetPath = Path.Combine(TestRoot, request.Category, repositoryName);
        var repository = new RepositoryDescriptor(
            targetPath,
            repositoryName,
            request.Category,
            request.RemoteUrl);

        return new RepositoryAddPreview(
            TestRoot,
            request.Category,
            request.RemoteUrl,
            repositoryName,
            targetPath,
            repository,
            Diagnostic: null);
    }

    private static RepositoryAddPreview InvalidAddPreview(RepositoryAddRequest request, string title)
    {
        return new RepositoryAddPreview(
            TestRoot,
            request.Category,
            request.RemoteUrl,
            request.FolderNameOverride ?? string.Empty,
            TargetPath: string.Empty,
            Repository: null,
            Diagnostic: InvalidAddDiagnostic(title));
    }

    private static RemovedRepositoryRecord RemovedRecord(string name)
    {
        return RemovedRecord(name, TestRoot);
    }

    private static RemovedRepositoryRecord RemovedRecord(string name, string libraryRoot)
    {
        return new RemovedRepositoryRecord
        {
            Name = name,
            Category = "Plugins",
            OriginalPath = Path.Combine(libraryRoot, "Plugins", name),
            RemovedPath = Path.Combine(libraryRoot, ".mygitpuller", "removed", "Plugins", name),
            RemoteUrl = $"https://github.com/example/{name}.git",
            RemovedAt = DateTimeOffset.UtcNow
        };
    }

    private static void CreateRepositoryDirectory(string repositoryPath)
    {
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        File.WriteAllText(Path.Combine(repositoryPath, "README.md"), Path.GetFileName(repositoryPath));
    }

    private static string CreateBareRemoteRepository(string scenarioRoot, string repositoryName)
    {
        var remotePath = Path.Combine(scenarioRoot, $"{repositoryName}.git");
        var seedPath = Path.Combine(scenarioRoot, "seed");

        Directory.CreateDirectory(scenarioRoot);

        RunGit(scenarioRoot, "init", "--bare", remotePath);
        RunGit(scenarioRoot, "clone", remotePath, seedPath);
        RunGit(seedPath, "config", "user.name", "Test User");
        RunGit(seedPath, "config", "user.email", "test@example.invalid");
        RunGit(seedPath, "checkout", "-b", "main");
        File.WriteAllText(Path.Combine(seedPath, "README.md"), "seed");
        RunGit(seedPath, "add", "README.md");
        RunGit(seedPath, "commit", "-m", "Initial commit");
        RunGit(seedPath, "push", "-u", "origin", "main");
        RunGit(remotePath, "symbolic-ref", "HEAD", "refs/heads/main");

        return Path.GetFullPath(remotePath);
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var processStartInfo = new System.Diagnostics.ProcessStartInfo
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
            processStartInfo.ArgumentList.Add(argument);
        }

        processStartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        processStartInfo.Environment["GCM_INTERACTIVE"] = "never";

        using var process = System.Diagnostics.Process.Start(processStartInfo);
        Assert.NotNull(process);

        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(30000), $"git command timed out: git {string.Join(' ', arguments)}");
        Task.WaitAll(standardOutput, standardError);

        var output = (standardOutput.Result + Environment.NewLine + standardError.Result).Trim();
        Assert.True(
            process.ExitCode == 0,
            $"git command failed ({process.ExitCode}): git {string.Join(' ', arguments)}{Environment.NewLine}{output}");
    }

    private static GitPullerLibraryLoadResult LoadResult(params RepositoryDescriptor[] repositories)
    {
        return LoadResult(new GitPullerOptions(), repositories, ["Plugins", "Tools"]);
    }

    private static GitPullerLibraryLoadResult LoadResult(
        GitPullerOptions options,
        IReadOnlyList<RepositoryDescriptor> repositories,
        IReadOnlyList<string> configuredCategories,
        IReadOnlyList<RemovedRepositoryRecord>? removedRepositories = null)
    {
        return new GitPullerLibraryLoadResult(
            TestRoot,
            options,
            new RepositoryInventory(TestRoot, repositories),
            removedRepositories ?? [],
            configuredCategories);
    }

    private static RepoResult RepoResultFor(
        RepositoryDescriptor repository,
        bool failed,
        int newCommits,
        FailureDiagnostic? diagnostic)
    {
        var result = new RepoResult
        {
            Path = repository.Path,
            Name = repository.Name,
            Failed = failed,
            NewCommitsCount = newCommits,
            Elapsed = TimeSpan.FromSeconds(1),
            Diagnostic = diagnostic
        };
        result.Logs.Add(new LogItem
        {
            Text = failed ? "fatal: simulated failure" : "fast-forwarded simulated repository",
            IsError = failed,
            IsCommit = newCommits > 0
        });
        return result;
    }

    private static PropertyChangedEventHandler TrackChangedProperty(List<string> changedProperties)
    {
        return (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.PropertyName))
            {
                changedProperties.Add(args.PropertyName);
            }
        };
    }

    private static async Task FlushUntilCompletedAsync(
        Task operation,
        QueuedViewModelDispatcher dispatcher)
    {
        var timeoutAt = DateTime.UtcNow.AddSeconds(5);
        while (!operation.IsCompleted && DateTime.UtcNow < timeoutAt)
        {
            dispatcher.FlushAll();
            await Task.Delay(1);
        }

        dispatcher.FlushAll();
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static string ReadRepositoryFile(params string[] relativeSegments)
    {
        return File.ReadAllText(RepositoryPath(relativeSegments));
    }

    private static string RepositoryPath(params string[] relativeSegments)
    {
        return Path.Combine([RepositoryRoot, .. relativeSegments]);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "GitPuller.sln")) &&
                Directory.Exists(Path.Combine(directory.FullName, "GitPuller.WinUI")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not find repository root from '{AppContext.BaseDirectory}'.");
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static object FindTreeNode(MainShellViewModel viewModel, string fullCategoryName)
    {
        foreach (var rootNode in GetRequiredListProperty(viewModel, "RepositoryTreeNodes"))
        {
            var match = FindTreeNodeRecursive(rootNode, fullCategoryName);
            if (match is not null)
            {
                return match;
            }
        }

        throw new Xunit.Sdk.XunitException($"Tree node '{fullCategoryName}' was not found.");
    }

    private static object? FindTreeNodeRecursive(object node, string fullCategoryName)
    {
        if (GetRequiredPropertyValue<bool>(node, "IsFolder")
            && string.Equals(
            GetRequiredPropertyValue<string>(node, "FullCategoryName"),
            fullCategoryName,
            StringComparison.OrdinalIgnoreCase))
        {
            return node;
        }

        foreach (var child in GetRequiredListProperty(node, "Children"))
        {
            var match = FindTreeNodeRecursive(child, fullCategoryName);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static RepositoryTreeNodeViewModel FindRepositoryTreeNode(
        MainShellViewModel viewModel,
        string repositoryName)
    {
        foreach (var rootNode in viewModel.RepositoryTreeNodes)
        {
            var match = FindRepositoryTreeNodeRecursive(rootNode, repositoryName);
            if (match is not null)
            {
                return match;
            }
        }

        throw new Xunit.Sdk.XunitException($"Repository tree node '{repositoryName}' was not found.");
    }

    private static RepositoryTreeNodeViewModel? FindRepositoryTreeNodeRecursive(
        RepositoryTreeNodeViewModel node,
        string repositoryName)
    {
        if (node.IsRepository
            && string.Equals(node.Name, repositoryName, StringComparison.OrdinalIgnoreCase))
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            var match = FindRepositoryTreeNodeRecursive(child, repositoryName);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static IReadOnlyList<object> GetRequiredListProperty(object instance, string propertyName)
    {
        var value = GetRequiredPropertyValue<object>(instance, propertyName);
        return Assert.IsAssignableFrom<System.Collections.IEnumerable>(value)
            .Cast<object>()
            .ToArray();
    }

    private static object GetPrivateField(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var value = field.GetValue(instance);
        Assert.NotNull(value);
        return value;
    }

    private static T GetRequiredPropertyValue<T>(object instance, string propertyName)
    {
        var property = instance.GetType().GetProperty(propertyName);
        Assert.NotNull(property);
        var value = property.GetValue(instance);
        Assert.NotNull(value);
        return Assert.IsAssignableFrom<T>(value);
    }

    private static void SetRequiredPropertyValue(object instance, string propertyName, object value)
    {
        var property = instance.GetType().GetProperty(propertyName);
        Assert.NotNull(property);
        property.SetValue(instance, value);
    }

    private sealed class FailingRepositoryManagementConfigStore : IRepositoryManagementConfigStore
    {
        public FailingRepositoryManagementConfigStore(LibraryConfig persistedConfig)
        {
            PersistedConfig = CloneConfig(persistedConfig);
        }

        public LibraryConfig PersistedConfig { get; private set; }
        public bool ThrowOnSave { get; set; }
        public int? ThrowOnSaveCall { get; set; }
        public int SaveCallCount { get; private set; }
        public int LoadCallCount { get; private set; }
        public bool RespectCancellationOnSave { get; set; }
        public Action? BeforeSaveFailure { get; set; }
        public Action? AfterSuccessfulSave { get; set; }

        public Task<LibraryConfig> LoadAsync(string libraryRoot, CancellationToken cancellationToken)
        {
            LoadCallCount++;
            return Task.FromResult(CloneConfig(PersistedConfig));
        }

        public Task<LibraryConfig> SaveAsync(LibraryConfig config, CancellationToken cancellationToken)
        {
            if (RespectCancellationOnSave)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            SaveCallCount++;
            if (ThrowOnSave || ThrowOnSaveCall == SaveCallCount)
            {
                BeforeSaveFailure?.Invoke();
                throw new InvalidOperationException("Injected config save failure.");
            }

            PersistedConfig = CloneConfig(config);
            AfterSuccessfulSave?.Invoke();
            return Task.FromResult(CloneConfig(PersistedConfig));
        }

        private static LibraryConfig CloneConfig(LibraryConfig config)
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
                DefaultOptions = config.DefaultOptions
            };
        }
    }

    private sealed class RecordingRemovedRepositoryDirectoryDeleter : IRemovedRepositoryDirectoryDeleter
    {
        private int deleteCallCount;

        public int DeleteCallCount => deleteCallCount;

        public void Delete(string removedPath)
        {
            Interlocked.Increment(ref deleteCallCount);
            Directory.Delete(removedPath, recursive: true);
        }
    }

    private sealed class ThrowingRemovedRepositoryDirectoryDeleter : IRemovedRepositoryDirectoryDeleter
    {
        private int deleteCallCount;

        public int DeleteCallCount => deleteCallCount;

        public void Delete(string removedPath)
        {
            Interlocked.Increment(ref deleteCallCount);
            throw new IOException("Injected physical delete failure.");
        }
    }

    private sealed class CancellingThrowingRemovedRepositoryDirectoryDeleter : IRemovedRepositoryDirectoryDeleter
    {
        private readonly CancellationTokenSource cancellationTokenSource;
        private int deleteCallCount;

        public CancellingThrowingRemovedRepositoryDirectoryDeleter(CancellationTokenSource cancellationTokenSource)
        {
            this.cancellationTokenSource = cancellationTokenSource;
        }

        public int DeleteCallCount => deleteCallCount;

        public void Delete(string removedPath)
        {
            Interlocked.Increment(ref deleteCallCount);
            cancellationTokenSource.Cancel();
            throw new IOException("Injected physical delete failure after cancellation.");
        }
    }

    private sealed class FakeRepositoryManagementService : IRepositoryManagementService
    {
        private int restoreCallCount;
        private int restoreAsCallCount;
        private int deleteCallCount;
        private int removeCallCount;

        public Func<RepositoryAddRequest, RepositoryAddPreview>? PreviewHandler { get; set; }
        public Func<RepositoryAddRequest, GitPullerOptions, CancellationToken, Task<RepositoryAddWorkflowResult>>? CloneHandler { get; set; }
        public Func<string, GitPullerOptions, CancellationToken, Task<GitPullerLibraryLoadResult>>? SaveOptionsHandler { get; set; }
        public Func<string, RepositoryDescriptor, CancellationToken, Task<GitPullerLibraryLoadResult>>? RemoveHandler { get; set; }
        public Func<string, RemovedRepositoryRecord, CancellationToken, Task<GitPullerLibraryLoadResult>>? RestoreHandler { get; set; }
        public Func<string, RemovedRepositoryRecord, string, string, CancellationToken, Task<GitPullerLibraryLoadResult>>? RestoreAsHandler { get; set; }
        public Func<string, RemovedRepositoryRecord, CancellationToken, Task<GitPullerLibraryLoadResult>>? DeleteHandler { get; set; }
        public RepositoryAddRequest? LastPreviewRequest { get; private set; }
        public RepositoryAddRequest? LastCloneRequest { get; private set; }
        public int RestoreCallCount => restoreCallCount;
        public int RestoreAsCallCount => restoreAsCallCount;
        public int DeleteCallCount => deleteCallCount;
        public int RemoveCallCount => removeCallCount;
        public RepositoryDescriptor? LastRemovedRepository { get; private set; }

        public RepositoryAddPreview PreviewAddRepository(RepositoryAddRequest request)
        {
            LastPreviewRequest = request;
            return PreviewHandler?.Invoke(request)
                ?? InvalidAddPreview(request, "Preview handler was not configured");
        }

        public Task<RepositoryAddWorkflowResult> CloneRepositoryAsync(
            RepositoryAddRequest request,
            GitPullerOptions options,
            CancellationToken cancellationToken)
        {
            LastCloneRequest = request;
            return CloneHandler?.Invoke(request, options, cancellationToken)
                ?? Task.FromResult(new RepositoryAddWorkflowResult(
                    new RepositoryAddResult(
                        InvalidAddPreview(request, "Clone handler was not configured"),
                        Repository: null,
                        Diagnostic: InvalidAddDiagnostic("Clone handler was not configured"),
                        GitResult: null),
                    LibraryLoadResult: null));
        }

        public Task<GitPullerLibraryLoadResult> SaveDefaultOptionsAsync(
            string libraryRoot,
            GitPullerOptions options,
            CancellationToken cancellationToken)
        {
            return SaveOptionsHandler?.Invoke(libraryRoot, options, cancellationToken)
                ?? Task.FromResult(LoadResult(options, [], ["Plugins", "Tools"]));
        }

        public Task<GitPullerLibraryLoadResult> RemoveRepositoryAsync(
            string libraryRoot,
            RepositoryDescriptor repository,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref removeCallCount);
            LastRemovedRepository = repository;
            return RemoveHandler?.Invoke(libraryRoot, repository, cancellationToken)
                ?? Task.FromResult(LoadResult(new GitPullerOptions(), [], ["Plugins", "Tools"]));
        }

        public Task<GitPullerLibraryLoadResult> RestoreRepositoryAsync(
            string libraryRoot,
            RemovedRepositoryRecord removedRepository,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref restoreCallCount);
            return RestoreHandler?.Invoke(libraryRoot, removedRepository, cancellationToken)
                ?? Task.FromResult(LoadResult(new GitPullerOptions(), [], ["Plugins", "Tools"]));
        }

        public Task<GitPullerLibraryLoadResult> RestoreRepositoryAsAsync(
            string libraryRoot,
            RemovedRepositoryRecord removedRepository,
            string category,
            string folderName,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref restoreAsCallCount);
            return RestoreAsHandler?.Invoke(libraryRoot, removedRepository, category, folderName, cancellationToken)
                ?? Task.FromResult(LoadResult(new GitPullerOptions(), [], ["Plugins", "Tools"]));
        }

        public Task<GitPullerLibraryLoadResult> PermanentlyDeleteRepositoryAsync(
            string libraryRoot,
            RemovedRepositoryRecord removedRepository,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref deleteCallCount);
            return DeleteHandler?.Invoke(libraryRoot, removedRepository, cancellationToken)
                ?? Task.FromResult(LoadResult(new GitPullerOptions(), [], ["Plugins", "Tools"]));
        }
    }

    private sealed class FakeAppSettingsService : IAppSettingsService
    {
        public FakeAppSettingsService(AppSettings settings)
        {
            Settings = JsonAppSettingsService.Normalize(settings);
        }

        public AppSettings Settings { get; set; }
        public AppSettings? SavedSettings { get; private set; }
        public int LoadCallCount { get; private set; }
        public int SaveCallCount { get; private set; }
        public bool ThrowOnSave { get; set; }
        public List<CancellationToken> SaveCancellationTokens { get; } = [];
        public Action<AppSettings, CancellationToken>? BeforeSave { get; set; }

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken)
        {
            LoadCallCount++;
            return Task.FromResult(Settings);
        }

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken)
        {
            SaveCallCount++;
            SaveCancellationTokens.Add(cancellationToken);
            BeforeSave?.Invoke(settings, cancellationToken);
            if (ThrowOnSave)
            {
                throw new InvalidOperationException("Injected app settings save failure.");
            }

            SavedSettings = JsonAppSettingsService.Normalize(settings);
            Settings = SavedSettings;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRunStateStore : IRunStateStore
    {
        public PersistedRunState? LoadedState { get; set; }
        public List<PersistedRunState> SavedStates { get; } = [];
        public int LoadThreadId { get; private set; }
        public int SaveThreadId { get; private set; }

        public PersistedRunState? Load(string libraryRoot)
        {
            LoadThreadId = Environment.CurrentManagedThreadId;
            return LoadedState;
        }

        public void Save(PersistedRunState state)
        {
            SaveThreadId = Environment.CurrentManagedThreadId;
            SavedStates.Add(state);
        }
    }

    private sealed class ThrowingGitPullerReportService : IGitPullerReportService
    {
        private readonly Exception exception;

        public ThrowingGitPullerReportService(Exception exception)
        {
            this.exception = exception;
        }

        public GitPullerReportWriteResult WriteReports(
            string libraryRoot,
            GitPullerRunResult runResult,
            GitPullerOptions options,
            CancellationToken cancellationToken)
        {
            throw exception;
        }
    }

    private sealed class FakeGitPullerRunner : IGitPullerRunner
    {
        private readonly GitPullerRunResult runResult;

        public FakeGitPullerRunner(GitPullerRunResult runResult)
        {
            this.runResult = runResult;
        }

        public GitPullerRunRequest? RetryRequest { get; private set; }
        public IReadOnlyList<string>? RetryRepositoryPaths { get; private set; }
        public IProgress<GitPullerProgressEvent>? RetryProgress { get; private set; }
        public CancellationToken RetryCancellationToken { get; private set; }

        public Task<GitPullerRunResult> RunAllAsync(
            GitPullerRunRequest request,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(runResult);
        }

        public Task<RepoResult> RetryRepositoryAsync(
            GitPullerRunRequest previousRunRequest,
            string repoPath,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<GitPullerRunResult> RetryRepositoriesAsync(
            GitPullerRunRequest previousRunRequest,
            IReadOnlyCollection<string> repositoryPaths,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            RetryRequest = previousRunRequest;
            RetryRepositoryPaths = repositoryPaths.ToArray();
            RetryProgress = progress;
            RetryCancellationToken = cancellationToken;
            return Task.FromResult(runResult);
        }
    }

    private sealed class CapturingProgress : IProgress<GitPullerProgressEvent>
    {
        public List<GitPullerProgressEvent> Events { get; } = [];

        public void Report(GitPullerProgressEvent value)
        {
            Events.Add(value);
        }
    }

    private sealed class FakeFileSystemLauncher : IFileSystemLauncher
    {
        public List<string> LaunchedPaths { get; } = [];
        public List<string?> LaunchedUris { get; } = [];

        public Task<bool> LaunchPathAsync(string path)
        {
            LaunchedPaths.Add(path);
            return Task.FromResult(true);
        }

        public Task<bool> LaunchUriAsync(string uri)
        {
            LaunchedUris.Add(uri);
            return Task.FromResult(true);
        }
    }

    private sealed class QueuedViewModelDispatcher : IViewModelDispatcher
    {
        private readonly object gate = new();
        private readonly Queue<Action> actions = new();
        private int enqueueCallCount;
        public int EnqueueCallCount => Volatile.Read(ref enqueueCallCount);

        public bool TryEnqueue(Action action)
        {
            Interlocked.Increment(ref enqueueCallCount);
            lock (gate)
            {
                actions.Enqueue(action);
            }

            return true;
        }

        public Task EnqueueAsync(Action action)
        {
            Interlocked.Increment(ref enqueueCallCount);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                actions.Enqueue(() =>
                {
                    try
                    {
                        action();
                        completion.SetResult();
                    }
                    catch (Exception ex)
                    {
                        completion.SetException(ex);
                    }
                });
            }

            return completion.Task;
        }

        public void FlushAll()
        {
            while (true)
            {
                Action? action;
                lock (gate)
                {
                    action = actions.Count == 0 ? null : actions.Dequeue();
                }

                if (action is null)
                {
                    return;
                }

                action();
            }
        }
    }

    private sealed class FakeGitPullerSyncService : IGitPullerSyncService
    {
        private readonly GitPullerLibraryLoadResult loadResult;
        private readonly TaskCompletionSource firstRepositoryCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int loadCallCount;
        private int runAllCallCount;
        private int retryCallCount;
        private int retryRepositoriesCallCount;
        private int activateCallCount;
        private int discardCandidateCallCount;

        public FakeGitPullerSyncService(GitPullerLibraryLoadResult loadResult)
        {
            this.loadResult = loadResult;
        }

        public Func<string, CancellationToken, Task<GitPullerLibraryLoadResult>>? LoadLibraryAsyncHandler { get; set; }
        public Func<GitPullerRunRequest, IProgress<GitPullerProgressEvent>?, CancellationToken, Task<GitPullerRunResult>>? RunAllAsyncHandler { get; set; }
        public Func<GitPullerRunRequest, string, IProgress<GitPullerProgressEvent>?, CancellationToken, Task<RepoResult>>? RetryRepositoryAsyncHandler { get; set; }
        public Func<GitPullerRunRequest, IReadOnlyCollection<string>, IProgress<GitPullerProgressEvent>?, CancellationToken, Task<GitPullerRunResult>>? RetryRepositoriesAsyncHandler { get; set; }
        public Func<GitPullerLibraryLoadResult, bool>? TryActivateLibraryHandler { get; set; }
        public int LoadCallCount => loadCallCount;
        public int RunAllCallCount => runAllCallCount;
        public int RetryCallCount => retryCallCount;
        public int RetryRepositoriesCallCount => retryRepositoriesCallCount;
        public int ActivateCallCount => activateCallCount;
        public int DiscardCandidateCallCount => discardCandidateCallCount;

        public string GetDefaultLibraryRoot()
        {
            return loadResult.LibraryRoot;
        }

        public Task<GitPullerLibraryLoadResult> LoadLibraryAsync(string libraryRoot, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref loadCallCount);
            return LoadLibraryAsyncHandler?.Invoke(libraryRoot, cancellationToken)
                ?? Task.FromResult(loadResult);
        }

        public bool TryActivateLibrary(GitPullerLibraryLoadResult candidate)
        {
            Interlocked.Increment(ref activateCallCount);
            return TryActivateLibraryHandler?.Invoke(candidate) ?? true;
        }

        public void DiscardLibraryCandidate(GitPullerLibraryLoadResult candidate)
        {
            Interlocked.Increment(ref discardCandidateCallCount);
        }

        public Task<GitPullerRunResult> RunAllAsync(
            GitPullerRunRequest request,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref runAllCallCount);
            var trackingProgress = progress is null
                ? null
                : new TrackingProgress(progress, firstRepositoryCompletion);
            return RunAllAsyncHandler?.Invoke(request, trackingProgress, cancellationToken)
                ?? Task.FromResult(new GitPullerRunResult { RepositoryResults = [] });
        }

        public Task<RepoResult> RetryRepositoryAsync(
            GitPullerRunRequest previousRunRequest,
            string repoPath,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref retryCallCount);
            return RetryRepositoryAsyncHandler?.Invoke(previousRunRequest, repoPath, progress, cancellationToken)
                ?? Task.FromResult(new RepoResult { Path = repoPath, Name = Path.GetFileName(repoPath) });
        }

        public Task<GitPullerRunResult> RetryRepositoriesAsync(
            GitPullerRunRequest previousRunRequest,
            IReadOnlyCollection<string> repositoryPaths,
            IProgress<GitPullerProgressEvent>? progress,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref retryRepositoriesCallCount);
            return RetryRepositoriesAsyncHandler?.Invoke(
                    previousRunRequest,
                    repositoryPaths,
                    progress,
                    cancellationToken)
                ?? Task.FromResult(new GitPullerRunResult { RepositoryResults = [] });
        }

        public Task WaitForFirstRepositoryCompletionAsync()
        {
            return firstRepositoryCompletion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private sealed class TrackingProgress : IProgress<GitPullerProgressEvent>
        {
            private readonly IProgress<GitPullerProgressEvent> inner;
            private readonly TaskCompletionSource firstRepositoryCompletion;

            public TrackingProgress(
                IProgress<GitPullerProgressEvent> inner,
                TaskCompletionSource firstRepositoryCompletion)
            {
                this.inner = inner;
                this.firstRepositoryCompletion = firstRepositoryCompletion;
            }

            public void Report(GitPullerProgressEvent value)
            {
                inner.Report(value);
                if (value.Kind == GitPullerProgressEventKind.RepositoryCompleted)
                {
                    firstRepositoryCompletion.TrySetResult();
                }
            }
        }
    }
}
