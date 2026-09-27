using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows.Input;
using GitPuller;
using GitPuller_WinUI.Services;

namespace GitPuller_WinUI.ViewModels;

/// <summary>
/// View model for the application shell. Production composition uses <see cref="CreateDefault(IViewModelDispatcher)"/>
/// with the UI-thread dispatcher; direct construction without one is retained for sample and test seams.
/// </summary>
public sealed class MainShellViewModel : ObservableObject, IDisposable, IAsyncDisposable
{
    private readonly IGitPullerSyncService? syncService;
    private readonly IRepositoryManagementService? repositoryManagementService;
    private readonly IFileSystemLauncher? launcher;
    private readonly IAppSettingsService? appSettingsService;
    private readonly RunWorkflow runWorkflow;
    private readonly RepositoryManagementWorkflow repositoryManagementWorkflow;
    private readonly RepositoryResultsState repositoryResultsState;
    private readonly RepositoryNavigationState repositoryNavigationState;
    private readonly IRemoteLinkBuilder remoteLinkBuilder;
    private readonly IDisposable? ownedLifetime;
    private bool isRunning;
    private bool isRepositoryManagementBusy;
    private bool hasInitialized;
    private string repositoryUrlToAdd = string.Empty;
    private string libraryRoot;
    private string? latestReportPath;
    private bool latestReportPathResolved;
    private int runProgressCompleted;
    private int runProgressTotal;
    private DateTimeOffset lastSyncCompletedAt;
    private bool lastRunWasInterrupted;
    private bool lastRunWasCanceled;
    private string currentProgressMessage = "Ready";
    private string runErrorMessage = string.Empty;
    private GitPullerLibraryLoadResult? currentLibraryLoad;
    private GitPullerRunRequest? currentRunRequest;
    private RepositoryAddPreview? addRepositoryPreview;
    private string addRepositoryUrl = string.Empty;
    private string addRepositoryCategoryName = string.Empty;
    private string addRepositoryFolderName = string.Empty;
    private string addRepositoryTargetPathPreview = string.Empty;
    private string addRepositoryDiagnosticTitle = "Enter a repository URL to preview the target path.";
    private string addRepositoryDiagnosticExplanation = string.Empty;
    private string addRepositoryDiagnosticEvidence = string.Empty;
    private string addRepositoryStatusMessage = string.Empty;
    private string addRepositoryErrorMessage = string.Empty;
    private string advancedOptionsStatusMessage = string.Empty;
    private string advancedOptionsErrorMessage = string.Empty;
    private string removedRepositoryStatusMessage = string.Empty;
    private string removedRepositoryErrorMessage = string.Empty;
    private string launchStatusMessage = string.Empty;
    private string launchErrorMessage = string.Empty;
    private GitPullerOptions advancedOptionsBase = new();
    private int advancedWorkers = new GitPullerOptions().MaxDegreeOfParallelism;
    private int advancedTimeoutSeconds = new GitPullerOptions().GitTimeoutMilliseconds / 1000;
    private bool advancedSyncAllBranches = new GitPullerOptions().SyncAllBranches;
    private int advancedStaleLockMinutes = (int)new GitPullerOptions().StaleGitLockAge.TotalMinutes;
    private bool advancedNoStaleLockCleanup = !new GitPullerOptions().StaleGitLockCleanup;
    private bool advancedVerboseReport = new GitPullerOptions().VerboseReport;
    private bool advancedInitMissingSubmodules = new GitPullerOptions().InitMissingSubmodules;
    private bool disposed;

    /// <summary>
    /// Creates a view model for a directly composed sample or test instance.
    /// Production application instances should use <see cref="CreateDefault(IViewModelDispatcher)"/>
    /// and provide the UI dispatcher.
    /// </summary>
    /// <param name="libraryRoot">The repository library root.</param>
    /// <param name="syncService">The synchronization service.</param>
    /// <param name="dispatcher">
    /// The UI dispatcher. When omitted, the sample/test-only immediate dispatcher is used.
    /// </param>
    public MainShellViewModel(
        string libraryRoot,
        IGitPullerSyncService syncService,
        IViewModelDispatcher? dispatcher = null,
        IRepositoryManagementService? repositoryManagementService = null,
        IFileSystemLauncher? launcher = null,
        IAppSettingsService? appSettingsService = null,
        IRunStateStore? runStateStore = null,
        IRemoteLinkBuilder? remoteLinkBuilder = null,
        IDisposable? ownedLifetime = null)
        : this(
            libraryRoot,
            categories: [],
            repositoryResults: [],
            removedRepositories: [],
            syncService,
            dispatcher,
            repositoryManagementService,
            launcher,
            appSettingsService,
            runStateStore,
            remoteLinkBuilder,
            ownedLifetime)
    {
    }

    public MainShellViewModel(
        string libraryRoot,
        IEnumerable<CategoryNavigationItemViewModel> categories,
        IEnumerable<RepositoryResultViewModel> repositoryResults,
        IEnumerable<RemovedRepositoryViewModel> removedRepositories,
        IGitPullerSyncService? syncService = null,
        IViewModelDispatcher? dispatcher = null,
        IRepositoryManagementService? repositoryManagementService = null,
        IFileSystemLauncher? launcher = null,
        IAppSettingsService? appSettingsService = null,
        IRunStateStore? runStateStore = null,
        IRemoteLinkBuilder? remoteLinkBuilder = null,
        IDisposable? ownedLifetime = null)
    {
        this.libraryRoot = string.IsNullOrWhiteSpace(libraryRoot) ? string.Empty : libraryRoot;
        this.syncService = syncService;
        this.repositoryManagementService = repositoryManagementService;
        this.launcher = launcher;
        this.appSettingsService = appSettingsService;
        this.remoteLinkBuilder = remoteLinkBuilder ?? RemoteLinkBuilder.Instance;
        // Direct constructor composition remains convenient for samples and tests. The production
        // CreateDefault factory requires the UI dispatcher and never takes this fallback.
        var viewModelDispatcher = dispatcher ?? ImmediateViewModelDispatcher.Instance;
        runWorkflow = new RunWorkflow(new RunWorkflowHost(this), syncService, viewModelDispatcher, runStateStore);
        this.ownedLifetime = ownedLifetime;

        repositoryResultsState = new RepositoryResultsState(repositoryResults);
        repositoryNavigationState = new RepositoryNavigationState(this.libraryRoot, categories, repositoryResultsState);
        repositoryManagementWorkflow = new RepositoryManagementWorkflow(
            repositoryManagementService,
            new RepositoryManagementWorkflowHost(this),
            viewModelDispatcher);
        repositoryNavigationState.StateChanged += OnRepositoryNavigationStateChanged;
        Categories = repositoryNavigationState.Categories;
        RepositoryTreeNodes = repositoryNavigationState.RepositoryTreeNodes;
        RepositoryResults = repositoryResultsState.RepositoryResults;
        RemovedRepositories = new ObservableCollection<RemovedRepositoryViewModel>(removedRepositories);
        RecentLibraryRoots = new ObservableCollection<string>(CreateRecentLibraryRootList(this.libraryRoot));
        repositoryResultsState.SelectedResult = VisibleResults.FirstOrDefault();
        repositoryResultsState.UpdateSelectedResultPath(repositoryResultsState.SelectedResult, isRunning: false);

        RepositoryResults.CollectionChanged += RepositoryResults_CollectionChanged;
        RemovedRepositories.CollectionChanged += RemovedRepositories_CollectionChanged;

        AddRepositoryCommand = new RelayCommand(
            execute: () => { },
            canExecute: () => CanAddRepositoryFromUrl);
        CloneRepositoryCommand = new AsyncRelayCommand(
            execute: () => CloneRepositoryAsync(),
            canExecute: () => CanCloneRepository);
        SaveAdvancedOptionsCommand = new AsyncRelayCommand(
            execute: () => SaveAdvancedOptionsAsync(),
            canExecute: () => CanSaveAdvancedOptions);
        OpenSelectedRepositoryFolderCommand = new AsyncRelayCommand(
            execute: () => OpenSelectedRepositoryFolderAsync(),
            canExecute: () => CanOpenSelectedRepositoryFolder);
        OpenSelectedRemoteCommand = new AsyncRelayCommand(
            execute: () => OpenSelectedRemoteAsync(),
            canExecute: () => CanOpenSelectedRemote);
        OpenLibraryFolderCommand = new AsyncRelayCommand(
            execute: () => OpenLibraryFolderAsync(),
            canExecute: () => CanOpenLibraryFolder);
        OpenLatestReportCommand = new AsyncRelayCommand(
            execute: () => OpenLatestReportAsync(),
            canExecute: () => CanOpenLatestReport);
        RunSyncCommand = new AsyncRelayCommand(
            execute: () => RunSyncAsync(),
            canExecute: () => CanRunSync);
        RefreshCommand = RunSyncCommand;
        RetrySelectedCommand = new AsyncRelayCommand(
            execute: () => RetrySelectedAsync(),
            canExecute: () => CanRetrySelected);
        RetrySelectedIssuesCommand = new AsyncRelayCommand(
            execute: () => RetrySelectedIssuesAsync(),
            canExecute: () => CanRetrySelectedIssues);
    }

    public string LibraryRoot
    {
        get => libraryRoot;
        private set
        {
            if (SetProperty(ref libraryRoot, value))
            {
                runWorkflow.NotifyLibraryRootChanged();
                repositoryNavigationState.SetLibraryRoot(value);
                OnPropertyChanged(nameof(CanOpenLibraryFolder));
                OnPropertyChanged(nameof(LatestReportPath));
                OnPropertyChanged(nameof(CanOpenLatestReport));
            }
        }
    }

    public ObservableCollection<CategoryNavigationItemViewModel> Categories { get; }
    public ObservableCollection<RepositoryTreeNodeViewModel> RepositoryTreeNodes { get; }
    public ObservableCollection<RepositoryResultViewModel> RepositoryResults { get; }
    public ObservableCollection<RemovedRepositoryViewModel> RemovedRepositories { get; }
    public ObservableCollection<string> RecentLibraryRoots { get; }
    public ICommand AddRepositoryCommand { get; }
    public ICommand CloneRepositoryCommand { get; }
    public ICommand SaveAdvancedOptionsCommand { get; }
    public ICommand OpenSelectedRepositoryFolderCommand { get; }
    public ICommand OpenSelectedRemoteCommand { get; }
    public ICommand OpenLibraryFolderCommand { get; }
    public ICommand OpenLatestReportCommand { get; }
    public ICommand RunSyncCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand RetrySelectedCommand { get; }
    public ICommand RetrySelectedIssuesCommand { get; }
    public CategoryNavigationItemViewModel AllRepositoriesNavigationItem =>
        repositoryNavigationState.AllRepositoriesNavigationItem;
    public IReadOnlyList<CategoryNavigationItemViewModel> CategoryNavigationItems =>
        repositoryNavigationState.GetCategoryNavigationItems();

    public bool IsRunning
    {
        get => isRunning;
        private set
        {
            if (SetProperty(ref isRunning, value))
            {
                if (!value && repositoryResultsState.SelectedResult is null)
                {
                    repositoryResultsState.UpdateSelectedResultPath(null, isRunning: false);
                }

                OnPropertyChanged(nameof(CanRunSync));
                OnPropertyChanged(nameof(RunSyncButtonText));
                OnPropertyChanged(nameof(RunStatusTitle));
                OnPropertyChanged(nameof(IsRunProgressIndeterminate));
                OnPropertyChanged(nameof(RunCompletionStatusText));
                OnPropertyChanged(nameof(FooterRunStateText));
                RaiseRunStatusIndicatorPropertiesChanged();
                OnPropertyChanged(nameof(CanAddRepositoryFromUrl));
                OnPropertyChanged(nameof(CanCloneRepository));
                OnPropertyChanged(nameof(CanSaveAdvancedOptions));
                OnPropertyChanged(nameof(CanChangeLibraryRoot));
                RaiseRetryIssueSelectionPropertiesChanged();
                RaiseCommandCanExecuteChanged();
            }
        }
    }

    public bool IsRepositoryManagementBusy
    {
        get => isRepositoryManagementBusy;
        private set
        {
            if (SetProperty(ref isRepositoryManagementBusy, value))
            {
                OnPropertyChanged(nameof(CanCloneRepository));
                OnPropertyChanged(nameof(CanSaveAdvancedOptions));
                OnPropertyChanged(nameof(CanRunSync));
                OnPropertyChanged(nameof(CanChangeLibraryRoot));
                RaiseCommandCanExecuteChanged();
            }
        }
    }

    public bool CanRunSync =>
        !IsRunning
        && !IsRepositoryManagementBusy
        && syncService is not null
        && !string.IsNullOrWhiteSpace(LibraryRoot);

    public string RunSyncButtonText => IsRunning ? "Running" : "Run sync";

    public int RunProgressCompleted => runProgressCompleted;
    public int RunProgressTotal => runProgressTotal;
    public string CurrentProgressMessage => currentProgressMessage;
    public string RunErrorMessage => runErrorMessage;
    public bool HasRunError => !string.IsNullOrWhiteSpace(RunErrorMessage);
    public bool HasRunStatus => !string.IsNullOrWhiteSpace(RunStatusMessage);
    public bool HasRunInfoStatus => HasRunStatus && !HasRunError;
    public string RunStatusTitle => HasRunError
        ? lastRunWasCanceled
            ? "Sync canceled"
            : lastRunWasInterrupted
            ? "Sync interrupted"
            : "Sync failed"
        : IsRunning
            ? "Sync running"
            : "Sync status";
    public string RunStatusMessage => HasRunError ? RunErrorMessage : CurrentProgressMessage;
    public string RunProgressText => RunProgressTotal > 0
        ? $"{RunProgressCompleted} of {RunProgressTotal} repositories completed"
        : IsRunning
            ? "Scanning library"
            : "No repositories loaded";
    public bool IsRunProgressIndeterminate => IsRunning && RunProgressTotal == 0;
    public RunStatusIndicatorKind CurrentRunStatusIndicatorKind
    {
        get
        {
            if (HasRunError)
            {
                if (lastRunWasCanceled)
                {
                    return RunStatusIndicatorKind.Canceled;
                }

                return lastRunWasInterrupted
                    ? RunStatusIndicatorKind.Interrupted
                    : RunStatusIndicatorKind.Failed;
            }

            if (IsRunning)
            {
                return RunStatusIndicatorKind.Running;
            }

            if (lastSyncCompletedAt == default)
            {
                return RunStatusIndicatorKind.Ready;
            }

            return HasAttentionItems
                ? RunStatusIndicatorKind.ReviewRequired
                : RunStatusIndicatorKind.Completed;
        }
    }

    public RunStatusIndicatorViewModel RunCompletionStatusIndicator =>
        new(RunCompletionStatusText, CurrentRunStatusIndicatorKind);
    public RunStatusIndicatorViewModel FooterRunStateIndicator =>
        new(FooterRunStateText, CurrentRunStatusIndicatorKind);

    public bool ShowCleanRepositories
    {
        get => repositoryResultsState.ShowCleanRepositories;
        set
        {
            if (repositoryResultsState.ShowCleanRepositories != value)
            {
                repositoryResultsState.ShowCleanRepositories = value;
                OnPropertyChanged();
                InvalidateVisibleResults();
                EnsureSelectedResultIsVisible();
            }
        }
    }

    public RepositoryResultViewModel? SelectedResult
    {
        get => repositoryResultsState.SelectedResult;
        set
        {
            if (!ReferenceEquals(repositoryResultsState.SelectedResult, value))
            {
                repositoryResultsState.SelectedResult = value;
                repositoryResultsState.UpdateSelectedResultPath(value, IsRunning);
                OnPropertyChanged();
                RaiseSelectedResultPropertiesChanged();
                RaiseCommandCanExecuteChanged();
            }
        }
    }

    public CategoryNavigationItemViewModel? SelectedCategory
    {
        get => repositoryNavigationState.SelectedCategory;
        set => repositoryNavigationState.SelectCategory(value, updateNavigation: true);
    }

    public CategoryNavigationItemViewModel? SelectedNavigationItem
    {
        get => repositoryNavigationState.SelectedNavigationItem;
        set => repositoryNavigationState.SelectNavigationItem(value, updateCategory: true);
    }

    public RepositoryTreeNodeViewModel? SelectedFolderNode
    {
        get => repositoryNavigationState.SelectedFolderNode;
        set => repositoryNavigationState.SelectFolderNode(value);
    }

    public RepositoryTreeNodeViewModel? SelectedTreeNode
    {
        get => repositoryNavigationState.SelectedTreeNode;
        set => repositoryNavigationState.SelectTreeNode(value);
    }

    public RepositoryResultFilter SelectedResultFilter
    {
        get => repositoryResultsState.SelectedResultFilter;
        set
        {
            if (repositoryResultsState.SelectedResultFilter != value)
            {
                repositoryResultsState.SelectedResultFilter = value;
                repositoryResultsState.InvalidateVisibleResults();
                OnPropertyChanged();
                if (value == RepositoryResultFilter.Retryable)
                {
                    if (repositoryResultsState.EnsureRetryableIssueSelection())
                    {
                        RaiseRetryIssueSelectionPropertiesChanged();
                    }
                }

                RaiseResultFilterDerivedPropertiesChanged();
            }
        }
    }

    public string RepositorySearchText
    {
        get => repositoryResultsState.RepositorySearchText;
        set
        {
            var normalizedValue = value ?? string.Empty;
            if (!string.Equals(repositoryResultsState.RepositorySearchText, normalizedValue, StringComparison.Ordinal))
            {
                repositoryResultsState.RepositorySearchText = normalizedValue;
                repositoryResultsState.InvalidateVisibleResults();
                OnPropertyChanged();
                RaiseResultFilterDerivedPropertiesChanged();
            }
        }
    }

    public string RepositoryUrlToAdd
    {
        get => repositoryUrlToAdd;
        set
        {
            if (SetProperty(ref repositoryUrlToAdd, value))
            {
                OnPropertyChanged(nameof(CanAddRepositoryFromUrl));
                RaiseCommandCanExecuteChanged();
            }
        }
    }

    public string AddRepositoryUrl
    {
        get => addRepositoryUrl;
        set
        {
            if (SetProperty(ref addRepositoryUrl, value))
            {
                UpdateAddRepositoryPreview();
            }
        }
    }

    public string AddRepositoryCategoryName
    {
        get => addRepositoryCategoryName;
        set
        {
            if (SetProperty(ref addRepositoryCategoryName, value))
            {
                UpdateAddRepositoryPreview();
            }
        }
    }

    public string AddRepositoryFolderName
    {
        get => addRepositoryFolderName;
        set
        {
            if (SetProperty(ref addRepositoryFolderName, value))
            {
                UpdateAddRepositoryPreview();
            }
        }
    }

    public string AddRepositoryTargetPathPreview => addRepositoryTargetPathPreview;
    public string AddRepositoryDiagnosticTitle => addRepositoryDiagnosticTitle;
    public string AddRepositoryDiagnosticExplanation => addRepositoryDiagnosticExplanation;
    public string AddRepositoryDiagnosticEvidence => addRepositoryDiagnosticEvidence;
    public string AddRepositoryStatusMessage => addRepositoryStatusMessage;
    public string AddRepositoryErrorMessage => addRepositoryErrorMessage;
    public bool HasAddRepositoryStatus => !string.IsNullOrWhiteSpace(AddRepositoryStatusMessage);
    public bool HasAddRepositoryError => !string.IsNullOrWhiteSpace(AddRepositoryErrorMessage);
    public bool HasAddRepositoryDiagnostic => !string.IsNullOrWhiteSpace(AddRepositoryDiagnosticTitle)
        || !string.IsNullOrWhiteSpace(AddRepositoryDiagnosticExplanation)
        || !string.IsNullOrWhiteSpace(AddRepositoryDiagnosticEvidence);
    public bool CanCloneRepository =>
        !IsRunning
        && !IsRepositoryManagementBusy
        && repositoryManagementService is not null
        && addRepositoryPreview?.IsValid == true;

    public int AdvancedWorkers
    {
        get => advancedWorkers;
        set
        {
            var normalized = Math.Max(1, value);
            if (SetProperty(ref advancedWorkers, normalized))
            {
                OnAdvancedOptionChanged();
            }
        }
    }

    public int AdvancedTimeoutSeconds
    {
        get => advancedTimeoutSeconds;
        set
        {
            var normalized = Math.Max(1, value);
            if (SetProperty(ref advancedTimeoutSeconds, normalized))
            {
                OnAdvancedOptionChanged();
            }
        }
    }

    public bool AdvancedSyncAllBranches
    {
        get => advancedSyncAllBranches;
        set
        {
            if (SetProperty(ref advancedSyncAllBranches, value))
            {
                OnAdvancedOptionChanged();
            }
        }
    }

    public int AdvancedStaleLockMinutes
    {
        get => advancedStaleLockMinutes;
        set
        {
            var normalized = Math.Max(1, value);
            if (SetProperty(ref advancedStaleLockMinutes, normalized))
            {
                OnAdvancedOptionChanged();
            }
        }
    }

    public bool AdvancedNoStaleLockCleanup
    {
        get => advancedNoStaleLockCleanup;
        set
        {
            if (SetProperty(ref advancedNoStaleLockCleanup, value))
            {
                OnAdvancedOptionChanged();
            }
        }
    }

    public bool AdvancedVerboseReport
    {
        get => advancedVerboseReport;
        set
        {
            if (SetProperty(ref advancedVerboseReport, value))
            {
                OnAdvancedOptionChanged();
            }
        }
    }

    public bool AdvancedInitMissingSubmodules
    {
        get => advancedInitMissingSubmodules;
        set
        {
            if (SetProperty(ref advancedInitMissingSubmodules, value))
            {
                OnAdvancedOptionChanged();
            }
        }
    }

    public string AdvancedOptionsStatusMessage => advancedOptionsStatusMessage;
    public string AdvancedOptionsErrorMessage => advancedOptionsErrorMessage;
    public bool HasAdvancedOptionsStatus => !string.IsNullOrWhiteSpace(AdvancedOptionsStatusMessage);
    public bool HasAdvancedOptionsError => !string.IsNullOrWhiteSpace(AdvancedOptionsErrorMessage);
    public bool CanSaveAdvancedOptions =>
        !IsRunning
        && !IsRepositoryManagementBusy
        && repositoryManagementService is not null
        && !string.IsNullOrWhiteSpace(LibraryRoot);
    public bool CanChangeLibraryRoot =>
        !IsRunning
        && !IsRepositoryManagementBusy
        && syncService is not null;

    public string RemovedRepositoryStatusMessage => removedRepositoryStatusMessage;
    public string RemovedRepositoryErrorMessage => removedRepositoryErrorMessage;
    public bool HasRemovedRepositoryStatus => !string.IsNullOrWhiteSpace(RemovedRepositoryStatusMessage);
    public bool HasRemovedRepositoryError => !string.IsNullOrWhiteSpace(RemovedRepositoryErrorMessage);

    public string LaunchStatusMessage => launchStatusMessage;
    public string LaunchErrorMessage => launchErrorMessage;
    public bool HasLaunchStatus => !string.IsNullOrWhiteSpace(LaunchStatusMessage);
    public bool HasLaunchError => !string.IsNullOrWhiteSpace(LaunchErrorMessage);
    public string LatestReportPath => !latestReportPathResolved
        ? Path.Combine(LibraryRoot, GitPullerReportWriter.LatestReportFileName)
        : string.IsNullOrWhiteSpace(latestReportPath)
            ? string.Empty
            : latestReportPath;

    private string? OpenableLatestReportPath => !latestReportPathResolved
        ? Path.Combine(LibraryRoot, GitPullerReportWriter.LatestReportFileName)
        : latestReportPath;
    public bool CanOpenSelectedRepositoryFolder =>
        launcher is not null
        && !string.IsNullOrWhiteSpace(SelectedResult?.Path);
    public bool CanOpenSelectedRemote =>
        launcher is not null
        && remoteLinkBuilder.TryBuildBrowserUrl(SelectedResult?.RemoteUrl, out _);
    public bool CanOpenLibraryFolder =>
        launcher is not null
        && !string.IsNullOrWhiteSpace(LibraryRoot);
    public bool CanOpenLatestReport =>
        launcher is not null
        && !string.IsNullOrWhiteSpace(OpenableLatestReportPath)
        && File.Exists(OpenableLatestReportPath);

    public IReadOnlyList<RepositoryResultViewModel> VisibleResults =>
        repositoryResultsState.GetVisibleResults(repositoryNavigationState.MatchesSelectedFolder);

    public string SelectedCategoryName => repositoryNavigationState.SelectedCategoryName;
    public bool CanAddRepositoryFromUrl =>
        !IsRunning
        && SelectedCategory is not null
        && !string.IsNullOrWhiteSpace(RepositoryUrlToAdd);

    public int FailedCount => repositoryResultsState.FailedCount;
    public int WarningCount => repositoryResultsState.WarningCount;
    public int RetryableCount => repositoryResultsState.RetryableCount;
    public int UpdatedCount => repositoryResultsState.UpdatedCount;
    public int CleanCount => repositoryResultsState.CleanCount;
    public int VisibleResultCount => VisibleResults.Count;
    public int TotalResultCount => repositoryResultsState.TotalCount;
    public int RemovedRepositoryCount => RemovedRepositories.Count;
    public double RunProgress => RunProgressTotal == 0
        ? 0
        : Math.Clamp((double)RunProgressCompleted / RunProgressTotal * 100, 0, 100);
    public bool HasAttentionItems => FailedCount > 0 || WarningCount > 0;
    public string AttentionSummary => $"{FailedCount} failed, {WarningCount} warning, {UpdatedCount} updated, {CleanCount} clean.";
    public string ResultSummary => $"{VisibleResultCount} of {TotalResultCount} repositories shown";
    public string AllFilterText => $"All {TotalResultCount}";
    public string FailedFilterText => $"Failed {FailedCount}";
    public string WarningFilterText => $"Warning {WarningCount}";
    public string RetryableFilterText => $"Retryable {RetryableCount}";
    public string UpdatedFilterText => $"Updated {UpdatedCount}";
    public string CleanFilterText => $"Clean {CleanCount}";
    public bool IsAllFilterSelected => SelectedResultFilter == RepositoryResultFilter.All;
    public bool IsFailedFilterSelected => SelectedResultFilter == RepositoryResultFilter.Failed;
    public bool IsWarningFilterSelected => SelectedResultFilter == RepositoryResultFilter.Warning;
    public bool IsRetryableFilterSelected => SelectedResultFilter == RepositoryResultFilter.Retryable;
    public bool IsUpdatedFilterSelected => SelectedResultFilter == RepositoryResultFilter.Updated;
    public bool IsCleanFilterSelected => SelectedResultFilter == RepositoryResultFilter.Clean;
    public string LastSyncCompletedText => lastSyncCompletedAt == default
        ? "-"
        : lastSyncCompletedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    public string RunCompletionStatusText => HasRunError
        ? lastRunWasCanceled
            ? "Canceled"
            : lastRunWasInterrupted
            ? "Interrupted"
            : "Failed"
        : IsRunning
            ? "Running"
            : lastSyncCompletedAt == default
                ? "Ready"
                : "Completed";
    public string FooterSummaryText => TotalResultCount == 1
        ? "1 repository"
        : $"{TotalResultCount} repositories";
    public string UpdatedFooterText => $"{UpdatedCount} updated";
    public string CleanFooterText => $"{CleanCount} clean";
    public string WarningFooterText => $"{WarningCount} warning";
    public string FailedFooterText => $"{FailedCount} failed";
    public string FooterRunStateText => HasRunError
        ? lastRunWasCanceled
            ? "Canceled"
            : lastRunWasInterrupted
            ? "Interrupted"
            : "Needs review"
        : IsRunning
            ? RunProgressText
            : HasAttentionItems
                ? "Review required"
                : "All up to date";
    public string SelectedResultName => SelectedResult?.Name ?? "No repository selected";
    public string SelectedResultStatus => SelectedResult?.StatusText ?? string.Empty;
    public string SelectedResultCategory => SelectedResult?.Category ?? string.Empty;
    public string SelectedResultPath => SelectedResult?.Path ?? string.Empty;
    public string SelectedResultRemoteUrl => SelectedResult?.RemoteUrl ?? string.Empty;
    public string SelectedResultCurrentText => SelectedResult?.CurrentText ?? "-";
    public string SelectedResultLastUpdatedText => SelectedResult?.LastUpdatedText ?? "-";
    public string SelectedResultTrackingText => "origin/main";
    public string SelectedResultSummary => SelectedResult?.Summary ?? "Select a repository to review its result.";
    public string SelectedResultDiagnosticTitle => SelectedResult?.DiagnosticTitle ?? "No diagnostic selected";
    public string SelectedResultDiagnosticExplanation => SelectedResult?.DiagnosticExplanation ?? string.Empty;
    public string SelectedResultSuggestedAction => SelectedResult?.SuggestedAction ?? string.Empty;
    public string SelectedResultRetryPolicyText => SelectedResult?.RetryPolicyText ?? "No retry information";
    public string SelectedResultRetryPolicyDescription => SelectedResult?.RetryPolicyDescription ?? string.Empty;
    public string SelectedResultRetryButtonText => SelectedResult?.RetryButtonText ?? "Retry";
    public string SelectedResultRetryToolTipText => GetSelectedResultRetryToolTipText();
    public bool SelectedResultCanRetry => CanRetrySelected;
    public int SelectedRetryIssueCount => repositoryResultsState.SelectedRetryIssueCount;
    public string SelectedRetryIssueSummary => SelectedRetryIssueCount switch
    {
        0 => "No repositories selected for retry",
        1 => "1 repository selected for retry",
        _ => $"{SelectedRetryIssueCount} repositories selected for retry"
    };
    public bool HasSelectedRetryIssues => SelectedRetryIssueCount > 0;
    public string RetrySelectedIssuesButtonText => $"Retry selected ({SelectedRetryIssueCount})";
    public string RetrySelectedIssuesToolTipText => GetRetrySelectedIssuesToolTipText();
    public bool CanRetrySelectedIssues =>
        !IsRunning
        && currentRunRequest is not null
        && SelectedRetryIssueCount > 0;
    public bool IsSelectedResultRetryPrimary => SelectedResult?.IsRetryPrimary == true;
    public bool IsSelectedResultRetrySecondary => SelectedResult?.IsRetrySecondary == true;
    public string SelectedResultEvidence => SelectedResult?.Evidence ?? string.Empty;
    public string SelectedResultRelatedCommand => SelectedResult?.RelatedCommand ?? string.Empty;
    public IReadOnlyList<string> SelectedResultLogLines => SelectedResult?.LogLines ?? Array.Empty<string>();
    public bool HasSelectedResult => SelectedResult is not null;

    private bool CanRetrySelected =>
        !IsRunning
        && currentRunRequest is not null
        && SelectedResult?.CanRetry == true;

    public bool IsRetryIssueSelected(string path)
    {
        return repositoryResultsState.IsRetryIssueSelected(path);
    }

    public void SetRetryIssueSelected(string path, bool selected)
    {
        if (repositoryResultsState.SetRetryIssueSelected(path, selected))
        {
            RaiseRetryIssueSelectionPropertiesChanged();
        }
    }

    public void SelectAllRetryableIssues()
    {
        if (repositoryResultsState.SelectAllRetryableIssues())
        {
            RaiseRetryIssueSelectionPropertiesChanged();
        }
    }

    public void ClearSelectedRetryableIssues()
    {
        if (repositoryResultsState.ClearSelectedRetryableIssues())
        {
            RaiseRetryIssueSelectionPropertiesChanged();
        }
    }

    private string GetSelectedResultRetryToolTipText()
    {
        if (SelectedResult is null)
        {
            return "Select a repository result to review retry options.";
        }

        if (IsRunning)
        {
            return "Retry is disabled while a sync is running.";
        }

        if (currentRunRequest is null)
        {
            return "Run sync once before retrying a repository.";
        }

        return SelectedResult.Diagnostic?.RetryPolicy switch
        {
            RetryPolicy.Recommended => "Retry this repository only.",
            RetryPolicy.PossibleAfterCheck => "Review the evidence, then retry this repository if the condition looks resolved.",
            RetryPolicy.BlockedUntilAction => "Fix the blocking repository or remote condition before retrying.",
            RetryPolicy.Unknown => "Review the evidence before retrying this repository.",
            RetryPolicy.NotApplicable => "This result does not need a retry action.",
            _ => "No retry guidance was recorded."
        };
    }

    private string GetRetrySelectedIssuesToolTipText()
    {
        if (IsRunning)
        {
            return "Retry selected is disabled while a sync is running.";
        }

        if (currentRunRequest is null)
        {
            return "Run sync once before retrying failed or warning repositories.";
        }

        return SelectedRetryIssueCount == 0
            ? "Select one or more retryable failed or warning repositories."
            : $"Retry {SelectedRetryIssueCount} selected repositories.";
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (hasInitialized || IsRunning || syncService is null)
        {
            return;
        }

        IsRunning = true;
        ClearRunError();
        SetRunProgress(0, 0, "Scanning library...");

        try
        {
            await LoadAppSettingsAsync(cancellationToken);
            var loadResult = await LoadLibraryForCurrentRootAsync(
                resetResults: false,
                cancellationToken,
                applyLibraryResult: false);
            var persistedRunState = await runWorkflow.LoadPersistedRunStateAsync(loadResult.LibraryRoot, cancellationToken);
            await runWorkflow.PersistInterruptedRunStateAsync(persistedRunState, cancellationToken);
            ApplyLibraryLoadResult(
                loadResult,
                resetResults: false,
                refreshNavigation: persistedRunState is null);
            if (!ApplyPersistedRunState(loadResult, persistedRunState))
            {
                SetRunProgress(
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
            SetRunError("Library scan was canceled.");
        }
        catch (Exception ex)
        {
            hasInitialized = false;
            SetRunError(ex.Message);
        }
        finally
        {
            IsRunning = false;
        }
    }

    public async Task ChangeLibraryRootAsync(string newRoot, CancellationToken cancellationToken = default)
    {
        if (!CanChangeLibraryRoot || syncService is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(newRoot))
        {
            SetRunError("Library root is required.");
            return;
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = Path.GetFullPath(newRoot.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            SetRunError(ex.Message);
            return;
        }

        IsRunning = true;
        ClearRunError();
        SetRunProgress(0, 0, "Scanning library...");

        var previousRecentRoots = RecentLibraryRoots.ToArray();
        var previousSettings = JsonAppSettingsService.Normalize(new AppSettings(
            LibraryRoot,
            previousRecentRoots));
        AppSettings? candidateSettings = null;
        GitPullerLibraryLoadResult? candidate = null;
        PreparedRunState? persistedRunState = null;
        var activated = false;
        var candidateSettingsPersisted = false;
        try
        {
            candidate = await LoadLibraryForRootAsync(normalizedRoot, cancellationToken);
            candidateSettings = JsonAppSettingsService.Normalize(new AppSettings(
                candidate.LibraryRoot,
                CreateRecentLibraryRootList(candidate.LibraryRoot, previousRecentRoots)));
            persistedRunState = await runWorkflow.LoadPersistedRunStateAsync(candidate.LibraryRoot, cancellationToken);
            await runWorkflow.PersistInterruptedRunStateAsync(persistedRunState, cancellationToken);
            if (appSettingsService is not null)
            {
                await appSettingsService.SaveAsync(candidateSettings, cancellationToken);
                candidateSettingsPersisted = true;
            }

            if (!syncService.TryActivateLibrary(candidate))
            {
                syncService.DiscardLibraryCandidate(candidate);
                candidate = await syncService.LoadLibraryAsync(
                    normalizedRoot,
                    RepositoryInventoryFreshness.ForceRescan,
                    cancellationToken);
                if (!syncService.TryActivateLibrary(candidate))
                {
                    throw new InvalidOperationException("The selected library changed while it was being activated. Try again.");
                }
            }

            activated = true;
            ReplaceRecentLibraryRoots(candidateSettings.RecentLibraryRoots);
            ClearLoadedRunState();
            ClearAddRepositoryMessages();
            ApplyLibraryLoadResult(
                candidate,
                resetResults: true,
                refreshNavigation: persistedRunState is null);
            if (!ApplyPersistedRunState(candidate, persistedRunState))
            {
                SetRunProgress(
                    0,
                    candidate.Inventory.Repositories.Count,
                    candidate.Inventory.Repositories.Count == 0
                        ? "No repositories found in the selected library root."
                        : $"Ready to run {candidate.Inventory.Repositories.Count} repositories.");
            }
        }
        catch (OperationCanceledException)
        {
            if (candidateSettingsPersisted && !activated)
            {
                await RestoreAppSettingsAfterFailedActivationAsync(previousSettings);
                ReplaceRecentLibraryRoots(previousRecentRoots);
            }

            SetRunError("Library root change was canceled.");
        }
        catch (Exception ex)
        {
            if (candidateSettingsPersisted && !activated)
            {
                await RestoreAppSettingsAfterFailedActivationAsync(previousSettings);
                ReplaceRecentLibraryRoots(previousRecentRoots);
            }

            SetRunError(ex.Message);
        }
        finally
        {
            if (!activated && candidate is not null)
            {
                syncService.DiscardLibraryCandidate(candidate);
            }

            IsRunning = false;
        }
    }

    public async Task RunSyncAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRunSync || syncService is null)
        {
            return;
        }

        await runWorkflow.RunSyncAsync(
            async token =>
            {
                var loadResult = await LoadLibraryForCurrentRootAsync(resetResults: true, token);
                var request = loadResult.CreateRunRequest();
                currentRunRequest = request;
                repositoryNavigationState.SetRunRequest(request);
                return request;
            },
            cancellationToken);
    }

    public async Task RetrySelectedAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRetrySelected || syncService is null || currentRunRequest is null || SelectedResult is null)
        {
            return;
        }

        var resultToRetry = SelectedResult;
        await runWorkflow.RetrySelectedAsync(
            currentRunRequest,
            resultToRetry.Path,
            resultToRetry.Name,
            cancellationToken);
    }

    public async Task RetrySelectedIssuesAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRetrySelectedIssues || syncService is null || currentRunRequest is null)
        {
            return;
        }

        var request = currentRunRequest;
        var targetPaths = repositoryResultsState.GetSelectedRetryRepositoryPaths(request);
        if (targetPaths.Count == 0)
        {
            RaiseRetryIssueSelectionPropertiesChanged();
            return;
        }

        await runWorkflow.RetrySelectedIssuesAsync(request, targetPaths, cancellationToken);
    }

    public void BeginAddRepository(string? remoteUrl = null, string? categoryName = null)
    {
        AddRepositoryUrl = remoteUrl ?? RepositoryUrlToAdd;
        AddRepositoryCategoryName = categoryName
            ?? SelectedCategory?.Name
            ?? string.Empty;
        AddRepositoryFolderName = string.Empty;
        ClearAddRepositoryMessages();
        UpdateAddRepositoryPreview();
    }

    public void UpdateAddRepositoryPreview()
    {
        var previewState = repositoryManagementWorkflow.PreviewAddRepository(CreateAddRepositoryRequest());
        SetAddRepositoryPreview(
            previewState.Preview,
            previewState.Preview?.TargetPath ?? string.Empty,
            previewState.Title,
            previewState.Explanation,
            previewState.Evidence);
    }

    public async Task CloneRepositoryAsync(CancellationToken cancellationToken = default)
    {
        if (!CanCloneRepository || repositoryManagementService is null)
        {
            return;
        }

        await repositoryManagementWorkflow.CloneRepositoryAsync(
            CreateAddRepositoryRequest(),
            BuildAdvancedOptions(),
            cancellationToken);
    }

    public async Task SaveAdvancedOptionsAsync(CancellationToken cancellationToken = default)
    {
        if (!CanSaveAdvancedOptions || repositoryManagementService is null)
        {
            return;
        }

        await repositoryManagementWorkflow.SaveAdvancedOptionsAsync(
            BuildAdvancedOptions(),
            cancellationToken);
    }

    public async Task RestoreRemovedRepositoryAsync(
        RemovedRepositoryViewModel? removedRepository,
        CancellationToken cancellationToken = default)
    {
        if (removedRepository is null || repositoryManagementService is null || IsRepositoryManagementBusy)
        {
            return;
        }

        await repositoryManagementWorkflow.RestoreRepositoryAsync(
            removedRepository.Record,
            removedRepository.Name,
            cancellationToken);
    }

    public async Task RestoreRemovedRepositoryAsAsync(
        RemovedRepositoryViewModel? removedRepository,
        string category,
        string folderName,
        CancellationToken cancellationToken = default)
    {
        if (removedRepository is null || repositoryManagementService is null || IsRepositoryManagementBusy)
        {
            return;
        }

        await repositoryManagementWorkflow.RestoreRepositoryAsAsync(
            removedRepository.Record,
            removedRepository.Name,
            category,
            folderName,
            cancellationToken);
    }

    public async Task PermanentlyDeleteRemovedRepositoryAsync(
        RemovedRepositoryViewModel? removedRepository,
        CancellationToken cancellationToken = default)
    {
        if (removedRepository is null || repositoryManagementService is null || IsRepositoryManagementBusy)
        {
            return;
        }

        await repositoryManagementWorkflow.PermanentlyDeleteRepositoryAsync(
            removedRepository.Record,
            removedRepository.Name,
            cancellationToken);
    }

    public Task OpenSelectedRepositoryFolderAsync()
    {
        return LaunchPathAsync(SelectedResult?.Path, "repository folder");
    }

    public Task OpenSelectedRemoteAsync()
    {
        return LaunchRemoteAsync(SelectedResult?.RemoteUrl, "repository remote");
    }

    public Task OpenLibraryFolderAsync()
    {
        return LaunchPathAsync(LibraryRoot, "library folder");
    }

    public Task OpenLatestReportAsync()
    {
        return LaunchPathAsync(OpenableLatestReportPath ?? string.Empty, "latest report");
    }

    public Task OpenRemovedFolderAsync(RemovedRepositoryViewModel? removedRepository)
    {
        return LaunchPathAsync(removedRepository?.RemovedPath, "removed folder");
    }

    public Task OpenRemovedOriginalFolderAsync(RemovedRepositoryViewModel? removedRepository)
    {
        return LaunchPathAsync(removedRepository?.OriginalPath, "original folder");
    }

    public Task OpenRemovedRemoteAsync(RemovedRepositoryViewModel? removedRepository)
    {
        return LaunchRemoteAsync(removedRepository?.RemoteUrl, "removed repository remote");
    }

    /// <summary>
    /// Creates the production view model using its UI-thread dispatcher.
    /// </summary>
    public static MainShellViewModel CreateDefault(IViewModelDispatcher dispatcher)
    {
        return MainShellCompositionRoot.CreateDefault(dispatcher);
    }

    /// <summary>
    /// Creates a sample view model. Direct construction intentionally uses the immediate
    /// sample/test dispatcher because this instance is not connected to a production UI queue.
    /// </summary>
    public static MainShellViewModel CreateSample()
    {
        var libraryRoot = @"E:\FF14\Repos\MyRepos";
        var categories = new[]
        {
            new CategoryNavigationItemViewModel("Dalamud plugins", Path.Combine(libraryRoot, "Dalamud plugins"), 2, 2),
            new CategoryNavigationItemViewModel("Tooling", Path.Combine(libraryRoot, "Tooling"), 1, 0),
            new CategoryNavigationItemViewModel("Archived experiments", Path.Combine(libraryRoot, "Archived experiments"), 1, 0)
        };

        var failedDiagnostic = new FailureDiagnostic(
            FailureCategory.NetworkTimeout,
            RetryPolicy.Recommended,
            DiagnosticSeverity.Error,
            "Network timeout while fetching origin",
            "The remote did not respond before the Git timeout. The repository can be retried from the GUI without changing configuration.",
            "Retry this repository. If the timeout repeats, check the remote host and network route.",
            "fatal: unable to access 'https://github.com/example/extremely-long-plugin-name-with-many-folders.git/': Operation timed out after 60000 milliseconds with 0 bytes received.",
            RelatedPath: Path.Combine(libraryRoot, "Dalamud plugins", "ExtremelyLongPluginName.With.Multiple.Namespace.Parts.And.LocalExperimentalBranches"),
            RelatedCommand: "git fetch --all --prune --recurse-submodules");

        var warningDiagnostic = new FailureDiagnostic(
            FailureCategory.StaleLockRemoved,
            RetryPolicy.NotApplicable,
            DiagnosticSeverity.Warning,
            "Stale Git lock file was removed",
            "A stale lock was found and removed before the repository completed. The run continued, but the event is kept visible for review.",
            "No retry is needed unless later operations fail again.",
            @"Removed stale Git lock file (18.0 min old): E:\FF14\Repos\MyRepos\Dalamud plugins\PluginWithAVeryLongFolderName\.git\index.lock",
            RelatedPath: Path.Combine(libraryRoot, "Dalamud plugins", "PluginWithAVeryLongFolderName"),
            RelatedCommand: "git status --porcelain=v1");

        var results = new[]
        {
            new RepositoryResultViewModel(
                "ExtremelyLongPluginName.With.Multiple.Namespace.Parts.And.LocalExperimentalBranches",
                "Dalamud plugins",
                Path.Combine(libraryRoot, "Dalamud plugins", "ExtremelyLongPluginName.With.Multiple.Namespace.Parts.And.LocalExperimentalBranches"),
                "https://github.com/example/extremely-long-plugin-name-with-many-folders-and-a-long-url-to-test-wrapping.git",
                RepositoryResultStatus.Failed,
                newCommitsCount: 0,
                elapsed: TimeSpan.FromSeconds(61.4),
                failedDiagnostic,
                [
                    "git fetch timed out after 60000 ms while contacting the remote.",
                    "Normal fetch output is available but kept inside the expandable log section."
                ]),
            new RepositoryResultViewModel(
                "PluginWithAVeryLongFolderName.ThatTriggersAStaleLockWarningButStillCompletes",
                "Dalamud plugins",
                Path.Combine(libraryRoot, "Dalamud plugins", "PluginWithAVeryLongFolderName.ThatTriggersAStaleLockWarningButStillCompletes"),
                "github-bf:sample/plugin-with-warning-and-a-very-long-scp-like-url.git",
                RepositoryResultStatus.Warning,
                newCommitsCount: 0,
                elapsed: TimeSpan.FromSeconds(8.8),
                warningDiagnostic,
                [
                    "Removed stale Git lock file before running status.",
                    "Repository completed after lock cleanup."
                ]),
            new RepositoryResultViewModel(
                "UpdatedRepo-FeatureBranchCollector",
                "Tooling",
                Path.Combine(libraryRoot, "Tooling", "UpdatedRepo-FeatureBranchCollector"),
                "https://github.com/example/updated-repo-feature-branch-collector.git",
                RepositoryResultStatus.Updated,
                newCommitsCount: 7,
                elapsed: TimeSpan.FromSeconds(12.2),
                diagnostic: null,
                [
                    "Fast-forwarded main by 7 commits.",
                    "Submodules already up to date."
                ]),
            new RepositoryResultViewModel(
                "CleanRepoWithLongButBoringName.HiddenUntilShowCleanIsEnabled",
                "Archived experiments",
                Path.Combine(libraryRoot, "Archived experiments", "CleanRepoWithLongButBoringName.HiddenUntilShowCleanIsEnabled"),
                "https://github.com/example/clean-repo-with-long-but-boring-name.git",
                RepositoryResultStatus.Clean,
                newCommitsCount: 0,
                elapsed: TimeSpan.FromSeconds(3.1),
                diagnostic: null,
                [
                    "Already up to date."
                ])
        };

        var removed = new[]
        {
            RemovedRepositoryViewModel.FromRecord(
                new RemovedRepositoryRecord
                {
                    Name = "RemovedPluginReadyToRestore",
                    Category = "Archived experiments",
                    OriginalPath = Path.Combine(libraryRoot, "Archived experiments", "RemovedPluginReadyToRestore"),
                    RemovedPath = Path.Combine(libraryRoot, ".mygitpuller", "removed", "Archived experiments", "RemovedPluginReadyToRestore"),
                    RemoteUrl = "https://github.com/example/removed-plugin-ready-to-restore.git",
                    RemovedAt = DateTimeOffset.UtcNow.AddDays(-2)
                },
                directoryExists: _ => true,
                pathExists: _ => false),
            RemovedRepositoryViewModel.FromRecord(
                new RemovedRepositoryRecord
                {
                    Name = "RemovedPluginBlockedByExistingFolder",
                    Category = "Dalamud plugins",
                    OriginalPath = Path.Combine(libraryRoot, "Dalamud plugins", "RemovedPluginBlockedByExistingFolder"),
                    RemovedPath = Path.Combine(libraryRoot, ".mygitpuller", "removed", "Dalamud plugins", "RemovedPluginBlockedByExistingFolder"),
                    RemoteUrl = "https://github.com/example/removed-plugin-blocked-by-existing-folder.git",
                    RemovedAt = DateTimeOffset.UtcNow.AddDays(-7)
                },
                directoryExists: _ => true,
                pathExists: _ => true)
        };

        return new MainShellViewModel(libraryRoot, categories, results, removed);
    }

    private RepositoryAddRequest CreateAddRepositoryRequest()
    {
        return new RepositoryAddRequest(
            LibraryRoot,
            AddRepositoryCategoryName,
            AddRepositoryUrl,
            string.IsNullOrWhiteSpace(AddRepositoryFolderName) ? null : AddRepositoryFolderName);
    }

    private async Task LoadAppSettingsAsync(CancellationToken cancellationToken)
    {
        if (appSettingsService is null)
        {
            ReplaceRecentLibraryRoots(CreateRecentLibraryRootList(LibraryRoot));
            return;
        }

        var settings = await appSettingsService.LoadAsync(cancellationToken);
        var normalized = JsonAppSettingsService.Normalize(settings);
        var selectedRoot = string.IsNullOrWhiteSpace(normalized.SelectedLibraryRoot)
            ? LibraryRoot
            : normalized.SelectedLibraryRoot;

        LibraryRoot = selectedRoot;
        ReplaceRecentLibraryRoots(CreateRecentLibraryRootList(selectedRoot, normalized.RecentLibraryRoots));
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

    private void ReplaceRecentLibraryRoots(IEnumerable<string> roots)
    {
        RecentLibraryRoots.Clear();
        foreach (var root in CreateRecentLibraryRootList(roots.ToArray()))
        {
            RecentLibraryRoots.Add(root);
        }

        OnPropertyChanged(nameof(RecentLibraryRoots));
    }

    private static IReadOnlyList<string> CreateRecentLibraryRootList(params string?[] roots)
    {
        return CreateRecentLibraryRootList(roots.AsEnumerable());
    }

    private static IReadOnlyList<string> CreateRecentLibraryRootList(
        string? selectedRoot,
        IEnumerable<string> roots)
    {
        return CreateRecentLibraryRootList([selectedRoot, .. roots]);
    }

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

    private void SetAddRepositoryPreview(
        RepositoryAddPreview? preview,
        string targetPath,
        string title,
        string explanation,
        string evidence)
    {
        addRepositoryPreview = preview;
        addRepositoryTargetPathPreview = targetPath;
        addRepositoryDiagnosticTitle = title;
        addRepositoryDiagnosticExplanation = explanation;
        addRepositoryDiagnosticEvidence = evidence;
        RaiseAddRepositoryPreviewPropertiesChanged();
    }

    private void RaiseAddRepositoryPreviewPropertiesChanged()
    {
        OnPropertyChanged(nameof(AddRepositoryTargetPathPreview));
        OnPropertyChanged(nameof(AddRepositoryDiagnosticTitle));
        OnPropertyChanged(nameof(AddRepositoryDiagnosticExplanation));
        OnPropertyChanged(nameof(AddRepositoryDiagnosticEvidence));
        OnPropertyChanged(nameof(HasAddRepositoryDiagnostic));
        OnPropertyChanged(nameof(CanCloneRepository));
        RaiseCommandCanExecuteChanged();
    }

    private void ClearAddRepositoryMessages()
    {
        if (!string.IsNullOrEmpty(addRepositoryStatusMessage))
        {
            addRepositoryStatusMessage = string.Empty;
            OnPropertyChanged(nameof(AddRepositoryStatusMessage));
            OnPropertyChanged(nameof(HasAddRepositoryStatus));
        }

        if (!string.IsNullOrEmpty(addRepositoryErrorMessage))
        {
            addRepositoryErrorMessage = string.Empty;
            OnPropertyChanged(nameof(AddRepositoryErrorMessage));
            OnPropertyChanged(nameof(HasAddRepositoryError));
        }
    }

    private void SetAddRepositoryStatus(string message)
    {
        addRepositoryStatusMessage = message;
        addRepositoryErrorMessage = string.Empty;
        OnPropertyChanged(nameof(AddRepositoryStatusMessage));
        OnPropertyChanged(nameof(AddRepositoryErrorMessage));
        OnPropertyChanged(nameof(HasAddRepositoryStatus));
        OnPropertyChanged(nameof(HasAddRepositoryError));
    }

    private void SetAddRepositoryError(string message)
    {
        addRepositoryErrorMessage = string.IsNullOrWhiteSpace(message)
            ? "Repository add failed."
            : message;
        addRepositoryStatusMessage = string.Empty;
        OnPropertyChanged(nameof(AddRepositoryErrorMessage));
        OnPropertyChanged(nameof(AddRepositoryStatusMessage));
        OnPropertyChanged(nameof(HasAddRepositoryError));
        OnPropertyChanged(nameof(HasAddRepositoryStatus));
    }

    private GitPullerOptions BuildAdvancedOptions()
    {
        return advancedOptionsBase with
        {
            MaxDegreeOfParallelism = Math.Max(1, AdvancedWorkers),
            GitTimeoutMilliseconds = checked(Math.Max(1, AdvancedTimeoutSeconds) * 1000),
            SyncAllBranches = AdvancedSyncAllBranches,
            StaleGitLockCleanup = !AdvancedNoStaleLockCleanup,
            StaleGitLockAge = TimeSpan.FromMinutes(Math.Max(1, AdvancedStaleLockMinutes)),
            VerboseReport = AdvancedVerboseReport,
            InitMissingSubmodules = AdvancedInitMissingSubmodules
        };
    }

    private void ApplyAdvancedOptions(GitPullerOptions? options)
    {
        advancedOptionsBase = options ?? new GitPullerOptions();
        advancedWorkers = Math.Max(1, advancedOptionsBase.MaxDegreeOfParallelism);
        advancedTimeoutSeconds = Math.Max(1, advancedOptionsBase.GitTimeoutMilliseconds / 1000);
        advancedSyncAllBranches = advancedOptionsBase.SyncAllBranches;
        advancedStaleLockMinutes = Math.Max(1, (int)Math.Round(advancedOptionsBase.StaleGitLockAge.TotalMinutes));
        advancedNoStaleLockCleanup = !advancedOptionsBase.StaleGitLockCleanup;
        advancedVerboseReport = advancedOptionsBase.VerboseReport;
        advancedInitMissingSubmodules = advancedOptionsBase.InitMissingSubmodules;
        OnPropertyChanged(nameof(AdvancedWorkers));
        OnPropertyChanged(nameof(AdvancedTimeoutSeconds));
        OnPropertyChanged(nameof(AdvancedSyncAllBranches));
        OnPropertyChanged(nameof(AdvancedStaleLockMinutes));
        OnPropertyChanged(nameof(AdvancedNoStaleLockCleanup));
        OnPropertyChanged(nameof(AdvancedVerboseReport));
        OnPropertyChanged(nameof(AdvancedInitMissingSubmodules));
    }

    private void OnAdvancedOptionChanged()
    {
        ClearAdvancedOptionsMessages();
    }

    private void ClearAdvancedOptionsMessages()
    {
        var hadStatus = !string.IsNullOrEmpty(advancedOptionsStatusMessage);
        var hadError = !string.IsNullOrEmpty(advancedOptionsErrorMessage);
        advancedOptionsStatusMessage = string.Empty;
        advancedOptionsErrorMessage = string.Empty;

        if (hadStatus)
        {
            OnPropertyChanged(nameof(AdvancedOptionsStatusMessage));
            OnPropertyChanged(nameof(HasAdvancedOptionsStatus));
        }

        if (hadError)
        {
            OnPropertyChanged(nameof(AdvancedOptionsErrorMessage));
            OnPropertyChanged(nameof(HasAdvancedOptionsError));
        }
    }

    private void SetAdvancedOptionsStatus(string message)
    {
        advancedOptionsStatusMessage = message;
        advancedOptionsErrorMessage = string.Empty;
        OnPropertyChanged(nameof(AdvancedOptionsStatusMessage));
        OnPropertyChanged(nameof(AdvancedOptionsErrorMessage));
        OnPropertyChanged(nameof(HasAdvancedOptionsStatus));
        OnPropertyChanged(nameof(HasAdvancedOptionsError));
    }

    private void SetAdvancedOptionsError(string message)
    {
        advancedOptionsErrorMessage = string.IsNullOrWhiteSpace(message)
            ? "Advanced options could not be saved."
            : message;
        advancedOptionsStatusMessage = string.Empty;
        OnPropertyChanged(nameof(AdvancedOptionsErrorMessage));
        OnPropertyChanged(nameof(AdvancedOptionsStatusMessage));
        OnPropertyChanged(nameof(HasAdvancedOptionsError));
        OnPropertyChanged(nameof(HasAdvancedOptionsStatus));
    }

    private void ClearRemovedRepositoryMessages()
    {
        var hadStatus = !string.IsNullOrEmpty(removedRepositoryStatusMessage);
        var hadError = !string.IsNullOrEmpty(removedRepositoryErrorMessage);
        removedRepositoryStatusMessage = string.Empty;
        removedRepositoryErrorMessage = string.Empty;

        if (hadStatus)
        {
            OnPropertyChanged(nameof(RemovedRepositoryStatusMessage));
            OnPropertyChanged(nameof(HasRemovedRepositoryStatus));
        }

        if (hadError)
        {
            OnPropertyChanged(nameof(RemovedRepositoryErrorMessage));
            OnPropertyChanged(nameof(HasRemovedRepositoryError));
        }
    }

    private void SetRemovedRepositoryStatus(string message)
    {
        removedRepositoryStatusMessage = message;
        removedRepositoryErrorMessage = string.Empty;
        OnPropertyChanged(nameof(RemovedRepositoryStatusMessage));
        OnPropertyChanged(nameof(RemovedRepositoryErrorMessage));
        OnPropertyChanged(nameof(HasRemovedRepositoryStatus));
        OnPropertyChanged(nameof(HasRemovedRepositoryError));
    }

    private void SetRemovedRepositoryError(string message)
    {
        removedRepositoryErrorMessage = string.IsNullOrWhiteSpace(message)
            ? "Removed repository operation failed."
            : message;
        removedRepositoryStatusMessage = string.Empty;
        OnPropertyChanged(nameof(RemovedRepositoryErrorMessage));
        OnPropertyChanged(nameof(RemovedRepositoryStatusMessage));
        OnPropertyChanged(nameof(HasRemovedRepositoryError));
        OnPropertyChanged(nameof(HasRemovedRepositoryStatus));
    }

    private async Task LaunchPathAsync(string? path, string description)
    {
        if (launcher is null || string.IsNullOrWhiteSpace(path))
        {
            SetLaunchError($"Cannot open {description}.");
            return;
        }

        ClearLaunchMessages();
        try
        {
            var launched = await launcher.LaunchPathAsync(path);
            if (launched)
            {
                SetLaunchStatus($"Opened {description}.");
            }
            else
            {
                SetLaunchError($"Could not open {description}: {path}");
            }
        }
        catch (Exception ex)
        {
            SetLaunchError(ex.Message);
        }
    }

    private async Task LaunchRemoteAsync(string? remoteUrl, string description)
    {
        if (launcher is null || !remoteLinkBuilder.TryBuildBrowserUrl(remoteUrl, out var browserUrl))
        {
            SetLaunchError($"Cannot open {description}.");
            return;
        }

        ClearLaunchMessages();
        try
        {
            var launched = await launcher.LaunchUriAsync(browserUrl);
            if (launched)
            {
                SetLaunchStatus($"Opened {description}.");
            }
            else
            {
                SetLaunchError($"Could not open {description}: {browserUrl}");
            }
        }
        catch (Exception ex)
        {
            SetLaunchError(ex.Message);
        }
    }

    private void ClearLaunchMessages()
    {
        var hadStatus = !string.IsNullOrEmpty(launchStatusMessage);
        var hadError = !string.IsNullOrEmpty(launchErrorMessage);
        launchStatusMessage = string.Empty;
        launchErrorMessage = string.Empty;

        if (hadStatus)
        {
            OnPropertyChanged(nameof(LaunchStatusMessage));
            OnPropertyChanged(nameof(HasLaunchStatus));
        }

        if (hadError)
        {
            OnPropertyChanged(nameof(LaunchErrorMessage));
            OnPropertyChanged(nameof(HasLaunchError));
        }
    }

    private void SetLaunchStatus(string message)
    {
        launchStatusMessage = message;
        launchErrorMessage = string.Empty;
        OnPropertyChanged(nameof(LaunchStatusMessage));
        OnPropertyChanged(nameof(LaunchErrorMessage));
        OnPropertyChanged(nameof(HasLaunchStatus));
        OnPropertyChanged(nameof(HasLaunchError));
    }

    private void SetLaunchError(string message)
    {
        launchErrorMessage = string.IsNullOrWhiteSpace(message) ? "Launch failed." : message;
        launchStatusMessage = string.Empty;
        OnPropertyChanged(nameof(LaunchErrorMessage));
        OnPropertyChanged(nameof(LaunchStatusMessage));
        OnPropertyChanged(nameof(HasLaunchError));
        OnPropertyChanged(nameof(HasLaunchStatus));
    }

    private async Task<GitPullerLibraryLoadResult> LoadLibraryForCurrentRootAsync(
        bool resetResults,
        CancellationToken cancellationToken,
        bool applyLibraryResult = true)
    {
        var loadResult = await LoadLibraryForRootAsync(LibraryRoot, cancellationToken);
        if (syncService is null)
        {
            throw new InvalidOperationException("Sync service is not configured.");
        }

        if (!syncService.TryActivateLibrary(loadResult))
        {
            syncService.DiscardLibraryCandidate(loadResult);
            loadResult = await syncService.LoadLibraryAsync(
                LibraryRoot,
                RepositoryInventoryFreshness.ForceRescan,
                cancellationToken);
            if (!syncService.TryActivateLibrary(loadResult))
            {
                syncService.DiscardLibraryCandidate(loadResult);
                throw new InvalidOperationException("The library changed while it was being loaded. Try again.");
            }
        }

        if (applyLibraryResult)
        {
            ApplyLibraryLoadResult(loadResult, resetResults);
        }

        return loadResult;
    }

    private async Task<GitPullerLibraryLoadResult> LoadLibraryForRootAsync(
        string libraryRoot,
        CancellationToken cancellationToken)
    {
        if (syncService is null)
        {
            throw new InvalidOperationException("Sync service is not configured.");
        }

        return await syncService.LoadLibraryAsync(libraryRoot, cancellationToken);
    }

    private void ApplyRepositoryCompletionBatch(
        IReadOnlyList<GitPullerProgressEvent> completionEvents)
    {
        repositoryResultsState.ReconcileCompletionBatch(completionEvents);
    }

    private void ApplyRunCompleted(GitPullerRunResult runResult)
    {
        ReconcileFinalRepositoryResults(runResult.RepositoryResults);

        SetLatestReportPath(runResult.LatestReportPath);
        lastSyncCompletedAt = runResult.CompletedAt == default ? DateTimeOffset.Now : runResult.CompletedAt;
        OnPropertyChanged(nameof(LastSyncCompletedText));
        OnPropertyChanged(nameof(RunCompletionStatusText));

        if (!string.IsNullOrWhiteSpace(runResult.ErrorMessage))
        {
            SetRunError(AppendReportPath(runResult.ErrorMessage, runResult.LatestReportPath));
        }

        SetRunProgress(
            runResult.TotalRepositories,
            runResult.TotalRepositories,
            AppendReportPath(
                GetRunCompletedMessage(runResult),
                runResult.LatestReportPath));
        repositoryNavigationState.FlushDeferredRefresh();
    }

    private bool ApplyPersistedRunState(
        GitPullerLibraryLoadResult loadResult,
        PreparedRunState? preparedRunState)
    {
        if (preparedRunState is not { } prepared
            || !PathsEqual(prepared.State.LibraryRoot, loadResult.LibraryRoot))
        {
            return false;
        }

        var state = prepared.State;
        if (!repositoryResultsState.ReplaceResults(prepared.RepositoryResults))
        {
            repositoryNavigationState.RefreshCategoryNavigationItems();
        }

        EnsureSelectedResultIsVisible();
        SetLatestReportPath(state.LatestReportPath);
        runWorkflow.CurrentRunStartedAt = state.StartedAt;

        if (state.CompletedAt is { } completedAt)
        {
            lastSyncCompletedAt = completedAt;
            OnPropertyChanged(nameof(LastSyncCompletedText));
        }

        var totalRepositories = Math.Max(
            Math.Max(0, state.TotalRepositories),
            Math.Max(state.RepositoryResults.Count, state.CompletedRepositories));
        var completedRepositories = Math.Clamp(
            state.CompletedRepositories,
            0,
            totalRepositories == 0 ? int.MaxValue : totalRepositories);
        var message = string.IsNullOrWhiteSpace(state.Message)
            ? RunWorkflow.GetDefaultPersistedRunMessage(state.Status)
            : state.Message;

        switch (state.Status)
        {
            case PersistedRunStatus.Running:
                SetRunProgress(
                    completedRepositories,
                    totalRepositories,
                    $"Previous sync was interrupted. Last saved progress: {message}");
                SetRunError(
                    $"Previous sync was interrupted before completion. Last saved progress: {message}",
                    interrupted: true);
                break;

            case PersistedRunStatus.Failed:
            case PersistedRunStatus.Canceled:
            case PersistedRunStatus.Interrupted:
                SetRunProgress(completedRepositories, totalRepositories, message);
                SetRunError(
                    string.IsNullOrWhiteSpace(state.ErrorMessage)
                        ? message
                        : state.ErrorMessage,
                    interrupted: state.Status == PersistedRunStatus.Interrupted,
                    canceled: state.Status == PersistedRunStatus.Canceled);
                break;

            default:
                SetRunProgress(completedRepositories, totalRepositories, message);
                break;
        }

        return true;
    }

    private static string GetRunCompletedMessage(GitPullerRunResult runResult)
    {
        if (runResult.HasFailures)
        {
            return string.IsNullOrWhiteSpace(runResult.WarningMessage)
                ? "Sync completed with items to review."
                : $"Sync completed with items to review. {runResult.WarningMessage}";
        }

        return string.IsNullOrWhiteSpace(runResult.WarningMessage)
            ? "Sync completed."
            : runResult.WarningMessage;
    }

    private void ApplyRetryCompleted(RepoResult retryResult)
    {
        UpsertRepositoryResult(retryResult, repositoryResultsState.FindRepositoryDescriptor(retryResult.Path));
        SetRunProgress(1, 1, $"Retry completed: {retryResult.Name}");
    }

    private void ApplyRetryIssuesCompleted(
        int requestedCount,
        IReadOnlyList<RepoResult> completedResults)
    {
        ReconcileFinalRepositoryResults(completedResults);
        var remainingRetryableCount = RetryableCount;
        var message = remainingRetryableCount == 0
            ? $"Retried {completedResults.Count} repositories. No retryable issues remain."
            : $"Retried {completedResults.Count} repositories. {remainingRetryableCount} retryable issue(s) remain.";
        SetRunProgress(completedResults.Count, requestedCount, message);
    }

    private void ApplyRetryIssuesCanceled(
        int requestedCount,
        IReadOnlyList<RepoResult> completedResults)
    {
        ReconcileFinalRepositoryResults(completedResults);
        SetRunProgress(
            completedResults.Count,
            requestedCount,
            $"Retry selected was canceled after {completedResults.Count} of {requestedCount} repositories.");
        SetRunError("Retry selected was canceled.", canceled: true);
    }

    private void ClearLoadedRunState()
    {
        currentLibraryLoad = null;
        currentRunRequest = null;
        repositoryNavigationState.SetLibraryLoadResult(null);
        repositoryNavigationState.SetRunRequest(null);
        runWorkflow.ResetLoadedRun();
        SetLatestReportPath(null);

        Categories.Clear();
        RemovedRepositories.Clear();
        SelectedResult = null;
        repositoryResultsState.ClearForNewRun(IsRunning);
        RaiseRetryIssueSelectionPropertiesChanged();
        repositoryNavigationState.RefreshAllRepositoriesNavigationItem();
        RaiseCommandCanExecuteChanged();
    }

    private void ApplyLibraryLoadResult(
        GitPullerLibraryLoadResult loadResult,
        bool resetResults,
        bool refreshNavigation = true)
    {
        currentLibraryLoad = loadResult;
        currentRunRequest = loadResult.CreateRunRequest();
        repositoryNavigationState.SetLibraryLoadResult(loadResult);
        repositoryNavigationState.SetRunRequest(currentRunRequest);
        RebuildRepositoryDescriptorIndex();
        LibraryRoot = loadResult.LibraryRoot;
        ApplyAdvancedOptions(loadResult.Options);

        var resultsReset = resetResults && repositoryResultsState.ReplaceResults([]);
        if (resetResults)
        {
            SelectedResult = null;
        }

        if (refreshNavigation && !resultsReset)
        {
            repositoryNavigationState.RefreshCategoryNavigationItems();
        }

        ReplaceRemovedRepositories(loadResult.RemovedRepositories);
    }

    private RepositoryManagementOperationContext CaptureManagementOperationContext()
    {
        return new RepositoryManagementOperationContext(
            LibraryRoot,
            currentLibraryLoad?.InventoryStamp?.RootGeneration);
    }

    private bool IsCurrentManagementResult(
        RepositoryManagementOperationContext operationContext,
        GitPullerLibraryLoadResult loadResult)
    {
        if (!PathsEqual(operationContext.LibraryRoot, LibraryRoot)
            || !PathsEqual(operationContext.LibraryRoot, loadResult.LibraryRoot))
        {
            return false;
        }

        var currentGeneration = currentLibraryLoad?.InventoryStamp?.RootGeneration;
        var resultGeneration = loadResult.InventoryStamp?.RootGeneration;
        return operationContext.RootGeneration is not { } expectedGeneration
            || (currentGeneration == expectedGeneration && resultGeneration == expectedGeneration);
    }

    private void SetLatestReportPath(string? path)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(path)
            ? null
            : Path.GetFullPath(path);
        if (latestReportPathResolved
            && string.Equals(latestReportPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        latestReportPathResolved = true;
        latestReportPath = normalizedPath;
        OnPropertyChanged(nameof(LatestReportPath));
        OnPropertyChanged(nameof(CanOpenLatestReport));
        RaiseCommandCanExecuteChanged();
    }

    private static string AppendReportPath(string message, string? reportPath)
    {
        if (string.IsNullOrWhiteSpace(reportPath))
        {
            return message;
        }

        return $"{message} Report: {Path.GetFileName(reportPath)} ({reportPath})";
    }

    private void ReplaceRemovedRepositories(IEnumerable<RemovedRepositoryRecord> removedRepositories)
    {
        RemovedRepositories.Clear();
        foreach (var record in removedRepositories)
        {
            RemovedRepositories.Add(RemovedRepositoryViewModel.FromRecord(record));
        }
    }

    private void UpsertRepositoryResult(RepoResult result, RepositoryDescriptor? repository)
    {
        var upsert = repositoryResultsState.Upsert(result, repository);
        if (upsert.ShouldSelect)
        {
            SelectedResult = upsert.Result;
        }
    }

    private void ReconcileFinalRepositoryResults(IEnumerable<RepoResult> finalResults)
    {
        repositoryResultsState.ReconcileFinalResults(finalResults);
    }

    private void RebuildRepositoryDescriptorIndex() => repositoryResultsState.RebuildRepositoryDescriptorIndex(
        currentRunRequest?.Inventory.Repositories ?? []);

    private static bool PathsEqual(string left, string right) => RepositoryResultsState.PathsEqual(left, right);

    private void SetRunProgress(int completedRepositories, int totalRepositories, string message)
    {
        var normalizedCompleted = Math.Max(0, completedRepositories);
        var normalizedTotal = Math.Max(0, totalRepositories);
        var normalizedMessage = message ?? string.Empty;
        var completedChanged = runProgressCompleted != normalizedCompleted;
        var totalChanged = runProgressTotal != normalizedTotal;
        var messageChanged = !string.Equals(currentProgressMessage, normalizedMessage, StringComparison.Ordinal);
        if (!completedChanged && !totalChanged && !messageChanged)
        {
            return;
        }

        var hadRunStatus = HasRunStatus;
        var hadRunInfoStatus = HasRunInfoStatus;
        runProgressCompleted = normalizedCompleted;
        runProgressTotal = normalizedTotal;
        currentProgressMessage = normalizedMessage;

        if (completedChanged)
        {
            OnPropertyChanged(nameof(RunProgressCompleted));
        }

        if (totalChanged)
        {
            OnPropertyChanged(nameof(RunProgressTotal));
            OnPropertyChanged(nameof(IsRunProgressIndeterminate));
        }

        if (messageChanged)
        {
            OnPropertyChanged(nameof(CurrentProgressMessage));
            if (!HasRunError)
            {
                OnPropertyChanged(nameof(RunStatusMessage));
            }
        }

        if (completedChanged || totalChanged)
        {
            OnPropertyChanged(nameof(RunProgress));
            OnPropertyChanged(nameof(RunProgressText));
            OnPropertyChanged(nameof(FooterRunStateText));
        }

        if (hadRunStatus != HasRunStatus)
        {
            OnPropertyChanged(nameof(HasRunStatus));
        }

        if (hadRunInfoStatus != HasRunInfoStatus)
        {
            OnPropertyChanged(nameof(HasRunInfoStatus));
        }
    }

    private void SetRunError(string message, bool interrupted = false, bool canceled = false)
    {
        lastRunWasInterrupted = interrupted;
        lastRunWasCanceled = canceled;
        runErrorMessage = string.IsNullOrWhiteSpace(message)
            ? "The sync failed without an error message."
            : message;
        OnPropertyChanged(nameof(RunErrorMessage));
        OnPropertyChanged(nameof(HasRunError));
        OnPropertyChanged(nameof(HasRunStatus));
        OnPropertyChanged(nameof(HasRunInfoStatus));
        OnPropertyChanged(nameof(RunStatusMessage));
        OnPropertyChanged(nameof(RunStatusTitle));
        OnPropertyChanged(nameof(RunCompletionStatusText));
        OnPropertyChanged(nameof(FooterRunStateText));
        RaiseRunStatusIndicatorPropertiesChanged();
    }

    private void ClearRunError()
    {
        var wasInterrupted = lastRunWasInterrupted;
        var wasCanceled = lastRunWasCanceled;
        lastRunWasInterrupted = false;
        lastRunWasCanceled = false;
        if (string.IsNullOrEmpty(runErrorMessage))
        {
            if (wasInterrupted || wasCanceled)
            {
                OnPropertyChanged(nameof(RunStatusTitle));
                OnPropertyChanged(nameof(RunCompletionStatusText));
                OnPropertyChanged(nameof(FooterRunStateText));
                RaiseRunStatusIndicatorPropertiesChanged();
            }

            return;
        }

        runErrorMessage = string.Empty;
        OnPropertyChanged(nameof(RunErrorMessage));
        OnPropertyChanged(nameof(HasRunError));
        OnPropertyChanged(nameof(HasRunStatus));
        OnPropertyChanged(nameof(HasRunInfoStatus));
        OnPropertyChanged(nameof(RunStatusMessage));
        OnPropertyChanged(nameof(RunStatusTitle));
        OnPropertyChanged(nameof(RunCompletionStatusText));
        OnPropertyChanged(nameof(FooterRunStateText));
        RaiseRunStatusIndicatorPropertiesChanged();
    }

    public void SelectRepositoryTreeNode(RepositoryTreeNodeViewModel? node)
    {
        repositoryNavigationState.SelectRepositoryTreeNode(node);
    }

    private void EnsureSelectedResultIsVisible()
    {
        var visibleResults = VisibleResults;
        if (SelectedResult is not null && visibleResults.Contains(SelectedResult))
        {
            return;
        }

        var matchingResult = visibleResults.FirstOrDefault(result =>
            repositoryResultsState.IsTrackedSelectedResultPath(result.Path));
        SelectedResult = matchingResult ?? visibleResults.FirstOrDefault();
    }

    private void RepositoryResults_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var previousCounts = repositoryResultsState.OnCollectionChanged(e);
        repositoryNavigationState.RefreshRepositoryNavigationForResults();
        RaiseResultDerivedPropertiesChanged(previousCounts);
        EnsureSelectedResultIsVisible();
    }

    private void RemovedRepositories_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(RemovedRepositoryCount));
    }

    private void RaiseCategorySelectionDerivedPropertiesChanged()
    {
        OnPropertyChanged(nameof(CanAddRepositoryFromUrl));
        OnPropertyChanged(nameof(SelectedCategoryName));
        InvalidateVisibleResults();
        RaiseCommandCanExecuteChanged();
        EnsureSelectedResultIsVisible();
    }

    private void RaiseFolderSelectionDerivedPropertiesChanged()
    {
        OnPropertyChanged(nameof(SelectedCategoryName));
        InvalidateVisibleResults();
        EnsureSelectedResultIsVisible();
    }

    private void RaiseResultFilterDerivedPropertiesChanged()
    {
        InvalidateVisibleResults();
        OnPropertyChanged(nameof(IsAllFilterSelected));
        OnPropertyChanged(nameof(IsFailedFilterSelected));
        OnPropertyChanged(nameof(IsWarningFilterSelected));
        OnPropertyChanged(nameof(IsRetryableFilterSelected));
        OnPropertyChanged(nameof(IsUpdatedFilterSelected));
        OnPropertyChanged(nameof(IsCleanFilterSelected));
        EnsureSelectedResultIsVisible();
    }

    private void RaiseResultDerivedPropertiesChanged(ResultCountSnapshot previous)
    {
        InvalidateVisibleResults();
        var selectionChanged = previous.RetrySelectionChanged;
        var failedChanged = previous.Failed != FailedCount;
        var warningChanged = previous.Warning != WarningCount;
        var retryableChanged = previous.Retryable != RetryableCount;
        var updatedChanged = previous.Updated != UpdatedCount;
        var cleanChanged = previous.Clean != CleanCount;
        var totalChanged = previous.Total != TotalResultCount;
        var attentionChanged = (previous.Failed > 0 || previous.Warning > 0) != HasAttentionItems;

        if (failedChanged)
        {
            OnPropertyChanged(nameof(FailedCount));
            OnPropertyChanged(nameof(FailedFilterText));
            OnPropertyChanged(nameof(FailedFooterText));
        }

        if (warningChanged)
        {
            OnPropertyChanged(nameof(WarningCount));
            OnPropertyChanged(nameof(WarningFilterText));
            OnPropertyChanged(nameof(WarningFooterText));
        }

        if (retryableChanged)
        {
            OnPropertyChanged(nameof(RetryableCount));
            OnPropertyChanged(nameof(RetryableFilterText));
        }

        if (updatedChanged)
        {
            OnPropertyChanged(nameof(UpdatedCount));
            OnPropertyChanged(nameof(UpdatedFilterText));
            OnPropertyChanged(nameof(UpdatedFooterText));
        }

        if (cleanChanged)
        {
            OnPropertyChanged(nameof(CleanCount));
            OnPropertyChanged(nameof(CleanFilterText));
            OnPropertyChanged(nameof(CleanFooterText));
        }

        if (failedChanged || warningChanged || updatedChanged || cleanChanged)
        {
            OnPropertyChanged(nameof(AttentionSummary));
        }

        if (totalChanged)
        {
            OnPropertyChanged(nameof(TotalResultCount));
            OnPropertyChanged(nameof(AllFilterText));
            OnPropertyChanged(nameof(FooterSummaryText));
        }

        if (attentionChanged)
        {
            OnPropertyChanged(nameof(HasAttentionItems));
            OnPropertyChanged(nameof(FooterRunStateText));
            RaiseRunStatusIndicatorPropertiesChanged();
        }

        if (selectionChanged)
        {
            RaiseRetryIssueSelectionPropertiesChanged();
        }
    }

    private void RaiseRunStatusIndicatorPropertiesChanged()
    {
        OnPropertyChanged(nameof(CurrentRunStatusIndicatorKind));
        OnPropertyChanged(nameof(RunCompletionStatusIndicator));
        OnPropertyChanged(nameof(FooterRunStateIndicator));
    }

    private void InvalidateVisibleResults()
    {
        repositoryResultsState.InvalidateVisibleResults();
        OnPropertyChanged(nameof(VisibleResults));
        OnPropertyChanged(nameof(VisibleResultCount));
        OnPropertyChanged(nameof(ResultSummary));
    }

    private void RaiseSelectedResultPropertiesChanged()
    {
        OnPropertyChanged(nameof(SelectedResultName));
        OnPropertyChanged(nameof(SelectedResultStatus));
        OnPropertyChanged(nameof(SelectedResultCategory));
        OnPropertyChanged(nameof(SelectedResultPath));
        OnPropertyChanged(nameof(SelectedResultRemoteUrl));
        OnPropertyChanged(nameof(SelectedResultCurrentText));
        OnPropertyChanged(nameof(SelectedResultLastUpdatedText));
        OnPropertyChanged(nameof(SelectedResultTrackingText));
        OnPropertyChanged(nameof(SelectedResultSummary));
        OnPropertyChanged(nameof(SelectedResultDiagnosticTitle));
        OnPropertyChanged(nameof(SelectedResultDiagnosticExplanation));
        OnPropertyChanged(nameof(SelectedResultSuggestedAction));
        OnPropertyChanged(nameof(SelectedResultRetryPolicyText));
        OnPropertyChanged(nameof(SelectedResultRetryPolicyDescription));
        OnPropertyChanged(nameof(SelectedResultRetryButtonText));
        OnPropertyChanged(nameof(SelectedResultRetryToolTipText));
        OnPropertyChanged(nameof(SelectedResultCanRetry));
        OnPropertyChanged(nameof(IsSelectedResultRetryPrimary));
        OnPropertyChanged(nameof(IsSelectedResultRetrySecondary));
        OnPropertyChanged(nameof(SelectedResultEvidence));
        OnPropertyChanged(nameof(SelectedResultRelatedCommand));
        OnPropertyChanged(nameof(SelectedResultLogLines));
        OnPropertyChanged(nameof(HasSelectedResult));
        OnPropertyChanged(nameof(CanOpenSelectedRepositoryFolder));
        OnPropertyChanged(nameof(CanOpenSelectedRemote));
    }

    private void RaiseRetryIssueSelectionPropertiesChanged()
    {
        OnPropertyChanged(nameof(SelectedRetryIssueCount));
        OnPropertyChanged(nameof(SelectedRetryIssueSummary));
        OnPropertyChanged(nameof(HasSelectedRetryIssues));
        OnPropertyChanged(nameof(RetrySelectedIssuesButtonText));
        OnPropertyChanged(nameof(RetrySelectedIssuesToolTipText));
        OnPropertyChanged(nameof(CanRetrySelectedIssues));

        if (RetrySelectedIssuesCommand is AsyncRelayCommand retryIssuesCommand)
        {
            retryIssuesCommand.RaiseCanExecuteChanged();
        }
    }

    private void OnRepositoryNavigationStateChanged(
        object? sender,
        RepositoryNavigationStateChangedEventArgs args)
    {
        var changes = args.Changes;
        if (changes.HasFlag(RepositoryNavigationChanges.Categories)
            || changes.HasFlag(RepositoryNavigationChanges.AllRepositoriesItem))
        {
            OnPropertyChanged(nameof(CategoryNavigationItems));
        }

        if (changes.HasFlag(RepositoryNavigationChanges.TreeNodes))
        {
            OnPropertyChanged(nameof(RepositoryTreeNodes));
        }

        if (changes.HasFlag(RepositoryNavigationChanges.AllRepositoriesItem))
        {
            OnPropertyChanged(nameof(AllRepositoriesNavigationItem));
        }

        if (changes.HasFlag(RepositoryNavigationChanges.SelectedCategory))
        {
            OnPropertyChanged(nameof(SelectedCategory));
        }

        if (changes.HasFlag(RepositoryNavigationChanges.SelectedNavigationItem))
        {
            OnPropertyChanged(nameof(SelectedNavigationItem));
        }

        if (changes.HasFlag(RepositoryNavigationChanges.SelectedFolderNode))
        {
            OnPropertyChanged(nameof(SelectedFolderNode));
        }

        if (changes.HasFlag(RepositoryNavigationChanges.SelectedTreeNode))
        {
            OnPropertyChanged(nameof(SelectedTreeNode));
        }

        if (changes.HasFlag(RepositoryNavigationChanges.CategoryScope))
        {
            RaiseCategorySelectionDerivedPropertiesChanged();
        }
        else if (changes.HasFlag(RepositoryNavigationChanges.FolderScope))
        {
            RaiseFolderSelectionDerivedPropertiesChanged();
        }

        if (args.RepositoryResultToSelect is { } result)
        {
            SelectedResult = result;
        }
    }

    private void RaiseCommandCanExecuteChanged()
    {
        if (AddRepositoryCommand is RelayCommand addCommand)
        {
            addCommand.RaiseCanExecuteChanged();
        }

        if (CloneRepositoryCommand is AsyncRelayCommand cloneCommand)
        {
            cloneCommand.RaiseCanExecuteChanged();
        }

        if (SaveAdvancedOptionsCommand is AsyncRelayCommand saveAdvancedCommand)
        {
            saveAdvancedCommand.RaiseCanExecuteChanged();
        }

        if (OpenSelectedRepositoryFolderCommand is AsyncRelayCommand openFolderCommand)
        {
            openFolderCommand.RaiseCanExecuteChanged();
        }

        if (OpenSelectedRemoteCommand is AsyncRelayCommand openRemoteCommand)
        {
            openRemoteCommand.RaiseCanExecuteChanged();
        }

        if (OpenLibraryFolderCommand is AsyncRelayCommand openLibraryCommand)
        {
            openLibraryCommand.RaiseCanExecuteChanged();
        }

        if (OpenLatestReportCommand is AsyncRelayCommand openReportCommand)
        {
            openReportCommand.RaiseCanExecuteChanged();
        }

        if (RunSyncCommand is AsyncRelayCommand runCommand)
        {
            runCommand.RaiseCanExecuteChanged();
        }

        if (RetrySelectedCommand is AsyncRelayCommand retryCommand)
        {
            retryCommand.RaiseCanExecuteChanged();
        }

        if (RetrySelectedIssuesCommand is AsyncRelayCommand retryIssuesCommand)
        {
            retryIssuesCommand.RaiseCanExecuteChanged();
        }

        OnPropertyChanged(nameof(SelectedResultCanRetry));
        OnPropertyChanged(nameof(SelectedResultRetryToolTipText));
        OnPropertyChanged(nameof(CanRetrySelectedIssues));
        OnPropertyChanged(nameof(RetrySelectedIssuesToolTipText));
    }

    private sealed class RepositoryManagementWorkflowHost(MainShellViewModel owner)
        : IRepositoryManagementWorkflowHost
    {
        public bool CanCloneRepository => owner.CanCloneRepository;
        public bool CanSaveAdvancedOptions => owner.CanSaveAdvancedOptions;
        public bool IsRepositoryManagementBusy => owner.IsRepositoryManagementBusy;

        public RepositoryManagementOperationContext CaptureManagementOperationContext() =>
            owner.CaptureManagementOperationContext();

        public bool IsCurrentManagementResult(
            RepositoryManagementOperationContext operationContext,
            GitPullerLibraryLoadResult loadResult) =>
            owner.IsCurrentManagementResult(operationContext, loadResult);

        public void BeginClone()
        {
            owner.IsRepositoryManagementBusy = true;
            owner.ClearAddRepositoryMessages();
        }

        public void ApplyCloneFailure(RepositoryAddWorkflowResult result, string errorMessage)
        {
            var diagnostic = result.CloneResult.Diagnostic ?? result.CloneResult.Preview.Diagnostic;
            owner.SetAddRepositoryError(errorMessage);
            owner.SetAddRepositoryPreview(
                result.CloneResult.Preview,
                result.CloneResult.Preview.TargetPath,
                diagnostic?.Title ?? "Clone failed",
                diagnostic?.Explanation ?? "The clone command did not complete successfully.",
                diagnostic?.Evidence ?? string.Empty);
        }

        public void ApplyCloneSuccess(RepositoryAddWorkflowResult result, bool canApplyResult)
        {
            if (canApplyResult)
            {
                owner.ApplyLibraryLoadResult(result.LibraryLoadResult!, resetResults: false);
            }

            if (canApplyResult && result.CloneResult.Repository is not null)
            {
                owner.UpsertRepositoryResult(
                    new RepoResult
                    {
                        Path = result.CloneResult.Repository.Path,
                        Name = result.CloneResult.Repository.Name,
                        Elapsed = result.CloneResult.GitResult?.Elapsed ?? TimeSpan.Zero
                    },
                    result.CloneResult.Repository);
            }

            var repositoryName = result.CloneResult.Repository?.Name ?? "repository";
            owner.SetAddRepositoryStatus(canApplyResult
                ? $"Cloned {repositoryName}."
                : $"Cloned {repositoryName}; the active library changed, so its inventory was not applied.");
            owner.RepositoryUrlToAdd = string.Empty;
            owner.addRepositoryUrl = string.Empty;
            owner.addRepositoryFolderName = string.Empty;
            owner.addRepositoryTargetPathPreview = string.Empty;
            owner.addRepositoryPreview = null;
            owner.OnPropertyChanged(nameof(MainShellViewModel.AddRepositoryUrl));
            owner.OnPropertyChanged(nameof(MainShellViewModel.AddRepositoryFolderName));
            owner.RaiseAddRepositoryPreviewPropertiesChanged();
        }

        public void SetCloneError(string message) => owner.SetAddRepositoryError(message);

        public void BeginSaveAdvancedOptions()
        {
            owner.IsRepositoryManagementBusy = true;
            owner.ClearAdvancedOptionsMessages();
        }

        public void ApplyAdvancedOptionsSaved(GitPullerLibraryLoadResult loadResult, bool isCurrent)
        {
            if (isCurrent)
            {
                owner.ApplyLibraryLoadResult(loadResult, resetResults: false);
                owner.SetAdvancedOptionsStatus("Advanced options saved.");
            }
            else
            {
                owner.SetAdvancedOptionsStatus(
                    "Advanced options saved; the active library changed, so the stale result was not applied.");
            }
        }

        public void SetAdvancedOptionsError(string message) => owner.SetAdvancedOptionsError(message);

        public void BeginRemovedRepositoryOperation()
        {
            owner.IsRepositoryManagementBusy = true;
            owner.ClearRemovedRepositoryMessages();
        }

        public void ApplyRemovedRepositoryResult(
            GitPullerLibraryLoadResult loadResult,
            string successMessage,
            bool isCurrent)
        {
            if (isCurrent)
            {
                owner.ApplyLibraryLoadResult(loadResult, resetResults: false);
                owner.SetRemovedRepositoryStatus(successMessage);
            }
            else
            {
                owner.SetRemovedRepositoryStatus(
                    $"{successMessage} The active library changed, so the stale inventory result was not applied.");
            }
        }

        public void SetRemovedRepositoryError(string message) => owner.SetRemovedRepositoryError(message);

        public void EndManagementOperation() => owner.IsRepositoryManagementBusy = false;
    }

    private sealed class RunWorkflowHost(MainShellViewModel owner) : IRunWorkflowHost
    {
        public string CurrentProgressMessage => owner.CurrentProgressMessage;

        public RunWorkflowSnapshot CaptureRunStateSnapshot() => new(
            owner.LibraryRoot,
            owner.RunProgressCompleted,
            owner.RunProgressTotal,
            owner.CurrentProgressMessage,
            string.IsNullOrWhiteSpace(owner.OpenableLatestReportPath) ? null : owner.OpenableLatestReportPath,
            owner.RepositoryResults.ToArray());

        public void PrepareSync()
        {
            owner.IsRunning = true;
            owner.ClearRunError();
            owner.ClearLoadedRunState();
            owner.SetRunProgress(0, 0, "Scanning library...");
        }

        public void BeginRun(int totalRepositories, string message) =>
            owner.SetRunProgress(0, totalRepositories, message);

        public void BeginRetry(int totalRepositories, string message)
        {
            owner.IsRunning = true;
            owner.ClearRunError();
            owner.SetRunProgress(0, totalRepositories, message);
        }

        public void FailRun(string message, bool canceled = false) =>
            owner.SetRunError(message, canceled: canceled);

        public void FinishRun(bool flushDeferredNavigation)
        {
            if (flushDeferredNavigation)
            {
                owner.repositoryNavigationState.SetRefreshDeferred(false);
                owner.repositoryNavigationState.FlushDeferredRefresh();
            }

            owner.IsRunning = false;
        }

        public void SetRepositoryNavigationRefreshDeferred(bool deferred) =>
            owner.repositoryNavigationState.SetRefreshDeferred(deferred);

        public void SetRunProgress(int completedRepositories, int totalRepositories, string message) =>
            owner.SetRunProgress(completedRepositories, totalRepositories, message);

        public void ApplyRepositoryProgressResult(RepoResult result, RepositoryDescriptor? repository) =>
            owner.UpsertRepositoryResult(result, repository);

        public void ApplyRepositoryCompletionBatch(IReadOnlyList<GitPullerProgressEvent> completionEvents) =>
            owner.ApplyRepositoryCompletionBatch(completionEvents);

        public void ApplyRunCompleted(GitPullerRunResult runResult) => owner.ApplyRunCompleted(runResult);

        public void ApplyRetryCompleted(RepoResult retryResult) => owner.ApplyRetryCompleted(retryResult);

        public void ApplyRetryIssuesCompleted(int requestedCount, IReadOnlyList<RepoResult> completedResults) =>
            owner.ApplyRetryIssuesCompleted(requestedCount, completedResults);

        public void ApplyRetryIssuesCanceled(int requestedCount, IReadOnlyList<RepoResult> completedResults) =>
            owner.ApplyRetryIssuesCanceled(requestedCount, completedResults);
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        await runWorkflow.DisposeAsync().ConfigureAwait(false);

        ownedLifetime?.Dispose();
        GC.SuppressFinalize(this);
    }

}
