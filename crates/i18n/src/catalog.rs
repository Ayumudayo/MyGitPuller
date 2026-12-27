use super::Locale;

#[derive(Clone, Copy, Debug)]
pub enum Text {
    ChooseRoot,
    NoRoot,
    Sync,
    Rescan,
    Cancel,
    Settings,
    Retry,
    Add,
    Removed,
    Reports,
    All,
    Failed,
    Warning,
    Updated,
    Clean,
    Retryable,
    NotRun,
    Name,
    BranchHead,
    Message,
    Status,
    LastSync,
    SelectVisible,
    Overview,
    Log,
    Timeline,
    CommitsFilter,
    None,
    Copy,
    OpenFolder,
    Terminal,
    Remote,
    Manage,
    Save,
    Close,
    Preview,
    Force,
    ForceBadge,
    Safe,
    Fetch,
    Restore,
    Purge,
    Remove,
    Category,
    Language,
    LangAuto,
    LangKo,
    LangEn,
    Theme,
    ThemeSystem,
    ThemeDark,
    ThemeLight,
    ThemeHighContrast,
    CleanUntracked,
    CleanUntrackedHint,
    ForceOnlyHint,
    InvalidKeepReports,
    SyncThisRepository,
    MoveCategoryTitle,
    Move,
    RemoveNote,
    AllBranches,
    InitSubmodules,
    Workers,
    Timeout,
    CleanStaleLocks,
    MinLockAgeMinutes,
    Exclusions,
    ExclusionsHint,
    KeepReports,
    VerboseReport,
    SshMappings,
    SshMappingsHint,
    CheckLocks,
    Confirm,
    SelectRootFirst,
    Running,
    Idle,
    Scan,
    Mode,
    SearchRepositories,
    EmptyLibrary,
    EmptyFiltered,
    ClearFilters,
    SelectRepositoryPrompt,
    NoLogYet,
    DirtyWorktree,
    CleanWorktree,
    CheckingWorktree,
    RetryAvailable,
    ResolveAndSyncOne,
    LockEventsHeading,
    CommandCol,
    CategoryCol,
    ElapsedCol,
    ExitCol,
    TreeExitedCol,
    WorkingDirCol,
    Yes,
    No,
    CanceledNotice,
    NoBrowserUrl,
    BusyTryAgain,
    BackgroundPanicked,
    CategoryRequired,
    UrlRequired,
    InvalidWorkers,
    InvalidTimeout,
    InvalidLockAge,
    InvalidExclusions,
    InvalidSshMapping,
    NoArchiveSelected,
    CloseWhileRunningTitle,
    Create,
    Rename,
    DeleteEmpty,
    NewName,
    FolderNameOptional,
    OptionalBadge,
    AlreadyExists,
    RemoveStaleOrphanLocks,
    NoLocksFound,
    ArchiveEmpty,
    OpenOriginalFolder,
    RestoreCategoryOptional,
    NewFolderNameOptional,
    RestorePendingDelete,
    RestoreArchiveMissing,
    RestoreOriginalExists,
    RestoreOriginalAvailable,
    CannotRestoreArchive,
    PurgeWarningSummary,
    NoReportsSaved,
    ViewReport,
    OpenInDefaultApp,
    DryRunCompleted,
    SyncShortcut,
    RescanShortcut,
    SettingsShortcut,
    CancelShortcut,
    AddShortcut,
    SidebarShortcut,
    More,
    Notifications,
    NoNotifications,
    ClearAll,
    DuplicateRemote,
    ScanningLibrary,
    ModeLabel,
    ForceMirrorConfirmTitle,
    ForceMirrorConfirmBody,
    LibrarySummary,
    NeverRun,
    OpenLatestReport,
    Density,
    DensityCompact,
    DensityDefault,
    ShowAheadBehind,
    RetryFailedOnly,
    ChangeRoot,
    Preparing,
    NewCommitsCol,
    SelectRetryable,
    ClearRetryable,
    DefaultTerminal,
    TerminalAsk,
    LibrarySettingsReadOnly,
    LibrarySettingsPending,
    PathLabel,
    RemoteUrlLabel,
    WorktreeLabel,
    RecommendedAction,
    SyncingNow,
    RefreshingLibrary,
    TimeCol,
    OtherTerminal,
    CopyPath,
    CopyRemoteUrl,
    MoveCategory,
    ClearSelection,
    SelectInList,
    AppSettingsSection,
    LibrarySettingsSection,
    ScanWorkers,
    ScanWorkersHint,
    InvalidScanWorkers,
    ModeForceDesc,
    ModeSafeDesc,
    ModeFetchDesc,
    Excluded,
    ExcludedStatus,
    ExcludedPreservedNote,
    ExcludeFromSync,
    IncludeInSync,
    ExcludedDetailDesc,
    EmptyExcluded,
    RetrySelectCol,
    SettingsGeneralTab,
    SettingsSyncTab,
    SettingsPerformanceTab,
    SettingsAdvancedTab,
    SettingsDisplayCard,
    SettingsTerminalScanCard,
    SettingsSyncModeCard,
    SettingsWorktreeCard,
    SettingsConcurrencyCard,
    SettingsLockCard,
    SettingsExclusionsCard,
    SettingsReportsCard,
    SettingsSshCard,
    RemoveFailedTitle,
    OperationFailedTitle,
    LogLevel,
    LogLevelWarn,
    LogLevelInfo,
    LogLevelDebug,
    LogLevelHint,
    OpenLogsFolder,
    SettingsDiagnosticsCard,
    SwitchSubmodulesHttps,
    NoSshSubmodulesFound,
    NoSshSubmodulesNonSshHint,
    SubmoduleAuthTitle,
    SubmoduleAuthIntro,
    SubmodulePublicHeading,
    SubmodulePrivateHeading,
    SubmodulePublicBadge,
    SubmodulePrivateBadge,
    SubmoduleNetworkBadge,
    SubmoduleAlreadyHttpsBadge,
    SubmoduleOwnershipConfirm,
    SubmoduleSwitchPublicOnly,
    SubmoduleVerifySsh,
    SubmoduleCheckingSsh,
    SubmoduleOpenTerminalSsh,
    SubmoduleSwitchHttpsCredentials,
    SubmoduleSshOk,
    SubmoduleSshFailed,
    SubmoduleSshTerminalHint,
    SubmoduleSyncNow,
    AddShort,
    RecentLibraries,
    OpenAnotherLibrary,
    OpenLibraryFolder,
    ArchiveStatusRestorable,
    ArchiveStatusOriginalInUse,
    ArchiveStatusMissing,
    ArchiveStatusPendingDelete,
    OriginalLocationCol,
    RemovedAtCol,
    ArchivedLocationLabel,
    RestoreElsewhere,
    RestoreElsewhereTitle,
    ArchiveSelectPrompt,
    BackToRepositories,
    PurgeEllipsis,
}

impl Locale {
    pub fn text(self, key: Text) -> &'static str {
        let (ko, en) = match key {
            Text::ChooseRoot => ("라이브러리 루트 선택", "Choose library root"),
            Text::NoRoot => (
                "Git 저장소들이 들어 있는 라이브러리 루트 폴더를 선택하세요.",
                "Select the library root folder containing your Git repositories.",
            ),
            Text::Sync => ("동기화", "Sync"),
            Text::Rescan => ("재스캔", "Rescan"),
            Text::Cancel => ("취소", "Cancel"),
            Text::Settings => ("설정", "Settings"),
            Text::Retry => ("재시도", "Retry"),
            Text::Add => ("저장소 추가", "Add repository"),
            Text::Removed => ("보관함", "Archive"),
            Text::Reports => ("리포트", "Reports"),
            Text::All => ("전체", "All"),
            Text::Failed => ("실패", "Failed"),
            Text::Warning => ("경고", "Warning"),
            Text::Updated => ("갱신됨", "Updated"),
            Text::Clean => ("최신", "Up to date"),
            Text::Retryable => ("재시도 가능", "Retryable"),
            Text::NotRun => ("실행 전", "Not run"),
            Text::Name => ("저장소", "Repository"),
            Text::BranchHead => ("브랜치 / HEAD", "Branch / HEAD"),
            Text::Message => ("메시지", "Message"),
            Text::Status => ("상태", "Status"),
            Text::LastSync => ("최근 동기화", "Last sync"),
            Text::SelectVisible => ("실패 전체 선택", "Select all retryable"),
            Text::Overview => ("개요 및 진단", "Overview and diagnostics"),
            Text::Log => ("커밋 및 로그", "Commits and logs"),
            Text::Timeline => ("Git 명령", "Git commands"),
            Text::CommitsFilter => ("커밋", "Commits"),
            Text::None => ("표시할 저장소가 없습니다.", "No repositories to show."),
            Text::Copy => ("복사", "Copy"),
            Text::OpenFolder => ("폴더 열기", "Open folder"),
            Text::Terminal => ("터미널", "Terminal"),
            Text::Remote => ("원격 열기", "Open remote"),
            Text::Manage => ("관리", "Manage"),
            Text::Save => ("저장", "Save"),
            Text::Close => ("닫기", "Close"),
            Text::Preview => ("미리보기", "Dry run"),
            Text::Force => (
                "강제 미러 · 로컬 변경 삭제",
                "Force mirror · discards local changes",
            ),
            Text::ForceBadge => (
                "⚠ 강제 미러 (로컬 변경 삭제)",
                "⚠ Force mirror (discards local changes)",
            ),
            Text::Safe => ("안전한 Fast-Forward", "Safe fast-forward"),
            Text::Fetch => ("가져오기 전용", "Fetch only"),
            Text::Restore => ("복구", "Restore"),
            Text::Purge => ("영구 삭제", "Delete permanently"),
            Text::Remove => ("라이브러리에서 제거", "Remove from library"),
            Text::Category => ("카테고리", "Category"),
            Text::Language => ("언어", "Language"),
            Text::LangAuto => ("시스템 자동 (Auto)", "System auto"),
            Text::LangKo => ("한국어", "한국어 (Korean)"),
            Text::LangEn => ("English (영어)", "English"),
            Text::Theme => ("테마", "Theme"),
            Text::ThemeSystem => ("시스템 설정", "System"),
            Text::ThemeDark => ("다크", "Dark"),
            Text::ThemeLight => ("라이트", "Light"),
            Text::ThemeHighContrast => ("고대비", "High contrast"),
            Text::CleanUntracked => ("추적되지 않은 파일 삭제", "Delete untracked files"),
            Text::CleanUntrackedHint => (
                ".gitignore로 무시되는 파일(.env, 빌드 결과 등)도 함께 삭제합니다.",
                "Also deletes files ignored by .gitignore, such as .env and build output.",
            ),
            Text::ForceOnlyHint => (
                "강제 미러에서만 적용됩니다.",
                "Applies to force mirror only.",
            ),
            Text::InvalidKeepReports => (
                "보존할 리포트 수는 0 이상의 정수여야 합니다.",
                "Reports to keep must be a whole number of 0 or more.",
            ),
            Text::SyncThisRepository => ("이 저장소 동기화", "Sync this repository"),
            Text::MoveCategoryTitle => ("카테고리 이동", "Move to category"),
            Text::Move => ("이동", "Move"),
            Text::RemoveNote => (
                "보관함으로 옮깁니다. 파일과 Git 이력은 그대로 남고, 보관함에서 복구할 수 있습니다.",
                "Moves to the archive. Files and Git history are kept, and you can restore them from there.",
            ),
            Text::AllBranches => ("모든 원격 브랜치 미러링", "Mirror all remote branches"),
            Text::InitSubmodules => ("미초기화 서브모듈 초기화", "Initialize missing submodules"),
            Text::Workers => ("동기화 동시 작업 수 (1~128)", "Sync workers (1–128)"),
            Text::Timeout => ("명령 제한 시간(초)", "Command timeout (seconds)"),
            Text::CleanStaleLocks => ("오래된 Git 잠금 자동 정리", "Clean stale Git locks"),
            Text::MinLockAgeMinutes => ("잠금 최소 경과 시간(분)", "Minimum lock age (minutes)"),
            Text::Exclusions => ("제외할 상대 경로", "Excluded relative paths"),
            Text::ExclusionsHint => (
                "쉼표(,) 또는 줄바꿈으로 구분한 상대 경로 (예: archive/old, scratch). 목록 우클릭 메뉴나 '제외' 탭에서도 지정·해제할 수 있습니다.",
                "Comma or newline separated relative paths (e.g. archive/old, scratch). You can also toggle these from the row menu or the Excluded tab.",
            ),
            Text::KeepReports => (
                "보존할 리포트 수 (0=무제한)",
                "Reports to keep (0=unlimited)",
            ),
            Text::VerboseReport => (
                "리포트에 명령 전체 출력 포함",
                "Include command output in reports",
            ),
            Text::SshMappings => ("SSH 호스트 → HTTPS 매핑", "SSH host to HTTPS mappings"),
            Text::SshMappingsHint => (
                "host=https://url 형식 (쉼표 또는 줄바꿈 구분)",
                "host=https://url entries (comma or newline separated)",
            ),
            Text::CheckLocks => ("Git 잠금 점검", "Inspect Git locks"),
            Text::Confirm => ("확인", "Confirm"),
            Text::SelectRootFirst => (
                "먼저 라이브러리 루트를 선택하세요.",
                "Select a library root first.",
            ),
            Text::Running => ("실행 중", "Running"),
            Text::Idle => ("대기", "Idle"),
            Text::Scan => ("스캔", "Scan"),
            Text::Mode => ("동기화 모드", "Sync mode"),
            Text::SearchRepositories => ("저장소 검색", "Search repositories"),
            Text::EmptyLibrary => (
                "이 라이브러리에 저장소가 없습니다.",
                "This library contains no repositories.",
            ),
            Text::EmptyFiltered => (
                "조건에 맞는 저장소가 없습니다.",
                "No repositories match these filters.",
            ),
            Text::ClearFilters => ("필터 초기화", "Clear filters"),
            Text::SelectRepositoryPrompt => (
                "목록에서 저장소를 선택하면 상세 정보와 로그가 표시됩니다.",
                "Select a repository to inspect details and logs.",
            ),
            Text::NoLogYet => (
                "이번 세션이나 최근 상태에 기록된 동기화 결과가 없습니다.",
                "No synchronization results recorded yet.",
            ),
            Text::DirtyWorktree => ("로컬 변경 있음", "Local changes"),
            Text::CleanWorktree => ("작업 트리 깨끗함", "Clean worktree"),
            Text::CheckingWorktree => ("확인 중…", "Checking…"),
            Text::RetryAvailable => ("재시도 가능", "Retry available"),
            Text::ResolveAndSyncOne => (
                "원인 해결 후 단일 동기화",
                "Resolve the issue, then sync this repository",
            ),
            Text::LockEventsHeading => ("잠금 복구 내역", "Lock inspection events"),
            Text::CommandCol => ("명령", "Command"),
            Text::CategoryCol => ("단계", "Category"),
            Text::ElapsedCol => ("소요(ms)", "Elapsed (ms)"),
            Text::ExitCol => ("종료코드", "Exit"),
            Text::TreeExitedCol => ("트리 종료", "Tree exited"),
            Text::WorkingDirCol => ("작업 디렉터리", "Working dir"),
            Text::Yes => ("예", "Yes"),
            Text::No => ("아니오", "No"),
            Text::CanceledNotice => ("작업이 취소되었습니다.", "Operation canceled."),
            Text::NoBrowserUrl => (
                "원격 저장소의 브라우저 HTTPS URL을 결정할 수 없습니다.",
                "Cannot derive a browser HTTPS URL for this remote.",
            ),
            Text::BusyTryAgain => (
                "다른 작업이 진행 중입니다. 완료 또는 취소 후 다시 시도하세요.",
                "Another operation is running. Wait or cancel before retrying.",
            ),
            Text::BackgroundPanicked => (
                "백그라운드 작업 중 예기치 않은 오류가 발생했습니다.",
                "Background operation panicked unexpectedly.",
            ),
            Text::CategoryRequired => ("카테고리를 입력하세요.", "Category is required."),
            Text::UrlRequired => ("저장소 URL을 입력하세요.", "Repository URL is required."),
            Text::InvalidWorkers => (
                "동시 작업 수는 1 이상 128 이하의 정수여야 합니다.",
                "Workers must be an integer between 1 and 128.",
            ),
            Text::InvalidTimeout => (
                "제한 시간(초)이 올바른 범위가 아닙니다.",
                "Command timeout is invalid.",
            ),
            Text::InvalidLockAge => (
                "잠금 최소 경과 시간(분)이 올바른 범위가 아닙니다.",
                "Minimum lock age is invalid.",
            ),
            Text::InvalidExclusions => (
                "제외할 상대 경로 형식이 올바르지 않습니다.",
                "Excluded relative paths are invalid.",
            ),
            Text::InvalidSshMapping => (
                "SSH 호스트 매핑은 'host=https://...' 형식이어야 합니다.",
                "SSH mappings must be 'host=https://...' entries or valid JSON.",
            ),
            Text::NoArchiveSelected => {
                ("선택된 보관 항목이 없습니다.", "No archive entry selected.")
            }
            Text::CloseWhileRunningTitle => (
                "실행 중인 작업을 취소하고 종료할까요?",
                "Cancel the current operation and quit?",
            ),
            Text::Create => ("생성", "Create"),
            Text::Rename => ("이름 변경", "Rename"),
            Text::DeleteEmpty => ("빈 폴더 삭제", "Delete empty"),
            Text::NewName => ("새 이름", "New name"),
            Text::FolderNameOptional => ("폴더 이름 (선택)", "Folder name (optional)"),
            Text::OptionalBadge => (
                "선택 입력 · 비우면 자동 추출",
                "Optional · derived from URL if empty",
            ),
            Text::AlreadyExists => ("이미 존재", "Already exists"),
            Text::RemoveStaleOrphanLocks => (
                "소유자가 없는 오래된 잠금 해제",
                "Remove stale orphan locks",
            ),
            Text::NoLocksFound => ("잠금 파일이 없습니다.", "No lock files found."),
            Text::ArchiveEmpty => ("보관한 저장소가 없습니다.", "The archive is empty."),
            Text::OpenOriginalFolder => ("원래 폴더 열기", "Open original folder"),
            Text::RestoreCategoryOptional => {
                ("복구 카테고리 (선택)", "Restore category (optional)")
            }
            Text::NewFolderNameOptional => ("새 폴더 이름 (선택)", "New folder name (optional)"),
            Text::RestorePendingDelete => (
                "영구 삭제가 진행된 보관 항목입니다. 영구 삭제를 다시 실행해 마무리하세요.",
                "Deletion has started. Choose permanent delete to finish.",
            ),
            Text::RestoreArchiveMissing => (
                "보관한 폴더를 찾을 수 없습니다.",
                "The archived folder is missing.",
            ),
            Text::RestoreOriginalExists => (
                "원래 경로가 사용 중입니다. 복구 카테고리 또는 새 이름을 지정하세요.",
                "The original path exists. Specify another category or folder name.",
            ),
            Text::RestoreOriginalAvailable => ("원래 위치로 복구 가능", "Original path available"),
            Text::CannotRestoreArchive => (
                "이 보관 항목은 복구할 수 없습니다.",
                "This archive cannot be restored.",
            ),
            Text::PurgeWarningSummary => (
                "⚠ 이 작업은 되돌릴 수 없습니다. 아래 보관 폴더와 전체 Git 이력이 디스크에서 영구 삭제됩니다:",
                "⚠ This cannot be undone. The archived directory and its full Git history will be permanently deleted:",
            ),
            Text::NoReportsSaved => ("저장된 리포트가 없습니다.", "No reports saved."),
            Text::ViewReport => ("리포트 보기", "View report"),
            Text::OpenInDefaultApp => ("기본 앱으로 열기", "Open in default app"),
            Text::DryRunCompleted => (
                "미리보기 (실제 변경 없음)",
                "Dry run preview (no changes made)",
            ),
            Text::SyncShortcut => ("동기화 (F5)", "Sync (F5)"),
            Text::RescanShortcut => ("디스크 재스캔 (Ctrl+R)", "Rescan disk (Ctrl+R)"),
            Text::SettingsShortcut => ("설정 (Ctrl+,)", "Settings (Ctrl+,)"),
            Text::CancelShortcut => ("실행 취소 (Esc)", "Cancel run (Esc)"),
            Text::AddShortcut => ("저장소 추가 (Ctrl+N)", "Add repository (Ctrl+N)"),
            Text::SidebarShortcut => (
                "카테고리 사이드바 열기·접기 (Ctrl+B)",
                "Toggle category sidebar (Ctrl+B)",
            ),
            Text::More => ("더 보기", "More"),
            Text::Notifications => ("알림", "Notifications"),
            Text::NoNotifications => ("새 알림이 없습니다.", "No notifications."),
            Text::ClearAll => ("모두 지우기", "Clear all"),
            Text::DuplicateRemote => (
                "원격 주소가 같은 저장소",
                "Repositories sharing the same remote",
            ),
            Text::ScanningLibrary => ("라이브러리를 스캔하는 중입니다…", "Scanning the library…"),
            Text::ModeLabel => ("모드", "Mode"),
            Text::ForceMirrorConfirmTitle => {
                ("강제 미러로 동기화할까요?", "Sync with force mirror?")
            }
            Text::ForceMirrorConfirmBody => (
                "강제 미러는 각 저장소를 원격과 완전히 같게 만듭니다. 커밋하지 않은 변경, 추적하지 않은 파일, .gitignore로 무시되는 파일(.env, 빌드 결과 등), 원격에 없는 로컬 브랜치가 삭제됩니다. 작업 중인 저장소가 있다면 설정에서 '안전한 Fast-Forward'나 '가져오기 전용'을 선택하세요. 이 안내는 한 번만 표시됩니다.",
                "Force mirror makes every repository identical to its remote. Uncommitted changes, untracked files, files ignored by .gitignore (.env, build output), and local-only branches are deleted. For repositories you work in, choose 'Safe fast-forward' or 'Fetch only' in Settings. This notice is shown once.",
            ),
            Text::LibrarySummary => ("라이브러리 요약", "Library summary"),
            Text::NeverRun => (
                "아직 이 라이브러리를 동기화한 기록이 없습니다.",
                "This library has not been synchronized yet.",
            ),
            Text::OpenLatestReport => ("최근 리포트 열기", "Open latest report"),
            Text::Density => ("목록 밀도", "List density"),
            Text::DensityCompact => ("촘촘하게", "Compact"),
            Text::DensityDefault => ("기본", "Default"),
            Text::ShowAheadBehind => ("앞섬/뒤처짐(↑/↓) 열 표시", "Show ahead/behind (↑/↓) column"),
            Text::RetryFailedOnly => ("선택한 실패 항목 재시도", "Retry checked failures"),
            Text::ChangeRoot => ("다른 라이브러리 열기", "Open another library"),
            Text::Preparing => ("준비 중", "Preparing"),
            Text::NewCommitsCol => ("새 커밋", "Commits"),
            Text::SelectRetryable => ("실패 전체 선택", "Select all retryable"),
            Text::ClearRetryable => ("선택 해제", "Clear selection"),
            Text::DefaultTerminal => ("기본 터미널", "Default terminal"),
            Text::TerminalAsk => ("매번 묻기", "Ask every time"),
            Text::LibrarySettingsReadOnly => (
                "작업 진행 중에는 앱 설정만 저장할 수 있습니다. 라이브러리 설정은 작업이 끝난 뒤 변경할 수 있습니다.",
                "Only app settings can be saved while an operation is running. Library settings are read-only until it finishes.",
            ),
            Text::LibrarySettingsPending => (
                "라이브러리 로딩이 끝나면 라이브러리 설정이 표시됩니다.",
                "Library settings will appear once loading completes.",
            ),
            Text::PathLabel => ("경로", "Path"),
            Text::RemoteUrlLabel => ("원격 주소", "Remote"),
            Text::WorktreeLabel => ("작업 트리", "Worktree"),
            Text::RecommendedAction => ("권장 조치", "Recommended action"),
            Text::SyncingNow => ("동기화 진행 중", "Synchronizing now"),
            Text::RefreshingLibrary => ("변경 사항 확인 중…", "Refreshing library…"),
            Text::TimeCol => ("시각", "Time"),
            Text::OtherTerminal => ("다른 터미널로 열기…", "Open in another terminal…"),
            Text::CopyPath => ("경로 복사", "Copy path"),
            Text::CopyRemoteUrl => ("원격 URL 복사", "Copy remote URL"),
            Text::MoveCategory => ("카테고리 이동…", "Move category…"),
            Text::ClearSelection => ("선택 해제", "Clear selection"),
            Text::SelectInList => ("목록에서 선택", "Select in list"),
            Text::AppSettingsSection => ("앱 설정", "Application settings"),
            Text::LibrarySettingsSection => ("라이브러리 설정", "Library settings"),
            Text::ScanWorkers => (
                "스캔 동시 작업 수 (비우면 자동, 1~64)",
                "Scan workers (blank = auto, 1–64)",
            ),
            Text::ScanWorkersHint => (
                "라이브러리 탐색 및 저장소 상태 확인에 사용하는 로컬 병렬 작업 수입니다. 비워 두면 드라이브 특성(HDD/SSD)에 맞춰 자동 조절되며, 동기화 동시 작업 수와 독립적으로 동작합니다.",
                "Local parallel workers used when scanning repositories. Leave blank to auto-tune for HDD/SSD storage, independent of sync workers.",
            ),
            Text::InvalidScanWorkers => (
                "스캔 동시 작업 수는 비워두거나 1 이상 64 이하의 정수여야 합니다.",
                "Scan workers must be blank or an integer between 1 and 64.",
            ),
            Text::ModeForceDesc => (
                "원격과 완전히 같게 맞춥니다. 커밋하지 않은 변경과 원격에 없는 커밋은 삭제됩니다. 추적되지 않은 파일과 로컬 브랜치는 아래 옵션에 따라 삭제됩니다.",
                "Mirrors the remote exactly. Uncommitted changes and commits missing from the remote are discarded. Untracked files and local branches follow the options below.",
            ),
            Text::ModeSafeDesc => (
                "로컬 변경을 보존하며 Fast-Forward가 가능한 경우에만 병합합니다.",
                "Preserves local work and only fast-forwards when safe.",
            ),
            Text::ModeFetchDesc => (
                "원격 참조만 가져오고 작업 트리는 변경하지 않습니다.",
                "Fetches remote refs without modifying the working tree.",
            ),
            Text::Excluded => ("제외", "Excluded"),
            Text::ExcludedStatus => ("제외됨", "Excluded"),
            Text::ExcludedPreservedNote => (
                "동기화 제외 · 로컬 보존 중",
                "Excluded from sync · preserved locally",
            ),
            Text::ExcludeFromSync => ("동기화에서 제외", "Exclude from sync"),
            Text::IncludeInSync => (
                "제외 해제 (동기화에 포함)",
                "Remove exclusion (include in sync)",
            ),
            Text::ExcludedDetailDesc => (
                "이 저장소는 동기화에서 제외되어 있습니다. 로컬 파일과 커밋 기록은 그대로 보존되며, 전체 동기화 및 CLI 실행에서 건너뜁니다.",
                "This repository is excluded from sync. Its local files and commit history are preserved, and full sync or CLI runs skip it.",
            ),
            Text::EmptyExcluded => ("제외한 저장소가 없습니다.", "No excluded repositories."),
            Text::RetrySelectCol => ("재시도 선택", "Select for retry"),
            Text::SettingsGeneralTab => ("화면 · 일반", "General"),
            Text::SettingsSyncTab => ("동기화 정책", "Sync Policy"),
            Text::SettingsPerformanceTab => ("성능 · 잠금", "Performance & Locks"),
            Text::SettingsAdvancedTab => ("제외 · 리포트 · SSH", "Exclusions & Advanced"),
            Text::SettingsDisplayCard => ("화면 및 표시", "Display & Appearance"),
            Text::SettingsTerminalScanCard => ("터미널 및 사전 스캔", "Terminal & Scanning"),
            Text::SettingsSyncModeCard => ("동기화 방식", "Sync Mode"),
            Text::SettingsWorktreeCard => ("작업 트리 및 브랜치", "Worktree & Branches"),
            Text::SettingsConcurrencyCard => ("동시성 및 제한 시간", "Concurrency & Timeout"),
            Text::SettingsLockCard => ("오래된 Git 잠금 복구", "Stale Git Lock Recovery"),
            Text::SettingsExclusionsCard => ("동기화 제외 경로", "Excluded Paths"),
            Text::SettingsReportsCard => ("리포트", "Reports"),
            Text::SettingsSshCard => ("SSH 대체 매핑", "SSH Fallback Mapping"),
            Text::RemoveFailedTitle => ("저장소 제거 실패", "Failed to remove repository"),
            Text::OperationFailedTitle => ("작업 실패", "Operation failed"),
            Text::LogLevel => ("진단 로그 수준", "Diagnostic log level"),
            Text::LogLevelWarn => ("경고만 (Warn)", "Warnings only (Warn)"),
            Text::LogLevelInfo => ("기본 (Info)", "Standard (Info)"),
            Text::LogLevelDebug => ("상세 (Debug)", "Verbose (Debug)"),
            Text::LogLevelHint => (
                "앱 진단 로그 파일 기록 상세도입니다. 문제 분석 시 '상세'로 전환할 수 있습니다.",
                "Verbosity written to the app diagnostic log files. Switch to Verbose when troubleshooting.",
            ),
            Text::OpenLogsFolder => ("로그 폴더 열기", "Open logs folder"),
            Text::SettingsDiagnosticsCard => ("진단 및 로그", "Diagnostics & Logs"),
            Text::SwitchSubmodulesHttps => ("서브모듈 HTTPS 전환…", "Switch submodules to HTTPS…"),
            Text::NoSshSubmodulesFound => (
                "SSH 주소를 사용하는 서브모듈이 없습니다.",
                "No submodules use SSH URLs.",
            ),
            Text::NoSshSubmodulesNonSshHint => (
                "SSH 주소를 사용하는 서브모듈이 없습니다. 서브모듈 실패 원인은 .gitmodules 정의 누락 등 다른 오류일 수 있으니 로그를 확인하세요.",
                "No submodules use SSH URLs. The submodule failure may have another cause such as a missing .gitmodules entry; inspect the log tab.",
            ),
            Text::SubmoduleAuthTitle => (
                "비공개 서브모듈 접근 확인",
                "Confirm Private Submodule Access",
            ),
            Text::SubmoduleAuthIntro => (
                "익명 HTTPS 접근에 실패한 서브모듈이 있습니다. 비공개 저장소이거나 삭제·이동된 저장소일 수 있으므로, 본인 소유 또는 접근 권한이 있는지 먼저 확인해 주세요.",
                "Some submodules could not be reached over anonymous HTTPS. They may be private or removed; confirm you own or have access before authenticating.",
            ),
            Text::SubmodulePublicHeading => (
                "공개 서브모듈 (HTTPS 전환 가능)",
                "Public submodules (ready for HTTPS)",
            ),
            Text::SubmodulePrivateHeading => (
                "비공개 또는 접근 확인 불가 서브모듈",
                "Private or inaccessible submodules",
            ),
            Text::SubmodulePublicBadge => ("공개", "Public"),
            Text::SubmodulePrivateBadge => ("비공개/접근 불가", "Private / Inaccessible"),
            Text::SubmoduleNetworkBadge => ("네트워크 오류", "Network error"),
            Text::SubmoduleAlreadyHttpsBadge => ("HTTPS 설정됨", "HTTPS active"),
            Text::SubmoduleOwnershipConfirm => (
                "위 비공개 저장소가 본인 소유이거나 정당한 접근 권한이 있음을 확인합니다",
                "I confirm I own or have authorized access to these private repositories",
            ),
            Text::SubmoduleSwitchPublicOnly => {
                ("공개 항목만 HTTPS 전환", "Switch public only to HTTPS")
            }
            Text::SubmoduleVerifySsh => ("SSH 인증 확인", "Verify SSH auth"),
            Text::SubmoduleCheckingSsh => ("SSH 인증 확인 중…", "Checking SSH auth…"),
            Text::SubmoduleOpenTerminalSsh => {
                ("터미널에서 SSH 인증 열기", "Open terminal for SSH auth")
            }
            Text::SubmoduleSwitchHttpsCredentials => (
                "HTTPS로 전환 (자격 증명 사용)",
                "Switch to HTTPS (use credentials)",
            ),
            Text::SubmoduleSshOk => ("SSH 인증 통과", "SSH auth succeeded"),
            Text::SubmoduleSshFailed => ("SSH 인증 실패", "SSH auth failed"),
            Text::SubmoduleSshTerminalHint => (
                "터미널을 열어 SSH 키 등록(ssh-add) 또는 호스트 인증(ssh -T)을 완료한 뒤 다시 확인하세요.",
                "Open a terminal to load your SSH key (ssh-add) or verify the host (ssh -T), then check again.",
            ),
            Text::SubmoduleSyncNow => ("지금 동기화", "Sync now"),
            Text::AddShort => ("추가", "Add"),
            Text::RecentLibraries => ("최근 라이브러리", "Recent libraries"),
            Text::OpenAnotherLibrary => ("다른 라이브러리 열기…", "Open another library…"),
            Text::OpenLibraryFolder => ("라이브러리 폴더 열기", "Open library folder"),
            Text::ArchiveStatusRestorable => ("복구 가능", "Restorable"),
            Text::ArchiveStatusOriginalInUse => ("원래 위치 사용 중", "Original path in use"),
            Text::ArchiveStatusMissing => ("보관본 없음", "Archive missing"),
            Text::ArchiveStatusPendingDelete => ("삭제 대기", "Deletion pending"),
            Text::OriginalLocationCol => ("원래 위치", "Original location"),
            Text::RemovedAtCol => ("제거일", "Removed"),
            Text::ArchivedLocationLabel => ("보관 위치", "Archived at"),
            Text::RestoreElsewhere => ("다른 위치로 복구…", "Restore elsewhere…"),
            Text::RestoreElsewhereTitle => ("다른 위치로 복구", "Restore elsewhere"),
            Text::ArchiveSelectPrompt => (
                "보관 항목을 선택하면 복구하거나 영구 삭제할 수 있습니다. Ctrl/Shift+클릭으로 여러 개를 선택할 수 있습니다.",
                "Select an archived repository to restore or delete it. Ctrl/Shift+click selects several.",
            ),
            Text::BackToRepositories => ("저장소 목록으로", "Back to repositories"),
            Text::PurgeEllipsis => ("영구 삭제…", "Delete permanently…"),
        };
        match self {
            Self::Ko => ko,
            Self::En => en,
        }
    }

    pub fn count(self, n: usize) -> String {
        match self {
            Self::Ko => format!("저장소 {n}개"),
            Self::En if n == 1 => "1 repository".into(),
            Self::En => format!("{n} repositories"),
        }
    }

    pub fn found_repositories(self, n: usize) -> String {
        match self {
            Self::Ko => format!("저장소 {n}개를 찾았습니다."),
            Self::En if n == 1 => "Found 1 repository.".into(),
            Self::En => format!("Found {n} repositories."),
        }
    }

    pub fn more_commits(self, n: usize) -> String {
        match self {
            Self::Ko => format!("  외 {n}개 커밋"),
            Self::En if n == 1 => "  +1 more commit".into(),
            Self::En => format!("  +{n} more commits"),
        }
    }

    pub fn run_summary(
        self,
        total: usize,
        succeeded: usize,
        updated: usize,
        failed: usize,
        canceled: bool,
    ) -> String {
        match self {
            Self::Ko => format!(
                "요약: 대상 {total} · 성공 {succeeded} · 갱신됨 {updated} · 실패 {failed}{}",
                if canceled { " · 취소됨" } else { "" }
            ),
            Self::En => format!(
                "Summary: total {total} · succeeded {succeeded} · updated {updated} · failed {failed}{}",
                if canceled { " · canceled" } else { "" }
            ),
        }
    }

    /// Footer text while the directory walk is still discovering repositories.
    pub fn discovering(self, found: usize) -> String {
        match self {
            Self::Ko => format!("저장소 찾는 중… {found}개 발견"),
            Self::En if found == 1 => "Finding repositories… 1 found".into(),
            Self::En => format!("Finding repositories… {found} found"),
        }
    }

    /// Footer text while repository status is being inspected.
    pub fn inspecting(self, done: usize, total: usize) -> String {
        match self {
            Self::Ko => format!("상태 확인 중 {done}/{total}"),
            Self::En => format!("Checking status {done}/{total}"),
        }
    }

    /// Footer text while repositories are being synchronized.
    pub fn syncing(self, done: usize, total: usize) -> String {
        match self {
            Self::Ko => format!("동기화 중 {done}/{total}"),
            Self::En => format!("Syncing {done}/{total}"),
        }
    }

    /// Compact relative age such as "3주 전" / "3w ago".
    pub fn relative_age(self, seconds: i64) -> String {
        let s = seconds.max(0);
        let (n, ko, en) = match s {
            0..60 => return self.text_just_now().into(),
            60..3_600 => (s / 60, "분", "m"),
            3_600..86_400 => (s / 3_600, "시간", "h"),
            86_400..604_800 => (s / 86_400, "일", "d"),
            604_800..2_592_000 => (s / 604_800, "주", "w"),
            2_592_000..31_536_000 => (s / 2_592_000, "개월", "mo"),
            _ => (s / 31_536_000, "년", "y"),
        };
        match self {
            Self::Ko => format!("{n}{ko} 전"),
            Self::En => format!("{n}{en} ago"),
        }
    }

    fn text_just_now(self) -> &'static str {
        match self {
            Self::Ko => "방금",
            Self::En => "just now",
        }
    }

    /// Status-bar line describing the last completed run.
    pub fn last_run(self, when: &str, summary: &str, elapsed_secs: Option<u64>) -> String {
        let Some(elapsed_secs) = elapsed_secs else {
            return match self {
                Self::Ko => format!("마지막 실행 {when} · {summary}"),
                Self::En => format!("Last run {when} · {summary}"),
            };
        };
        let elapsed = if elapsed_secs >= 60 {
            match self {
                Self::Ko => format!("{}분 {}초", elapsed_secs / 60, elapsed_secs % 60),
                Self::En => format!("{}m {}s", elapsed_secs / 60, elapsed_secs % 60),
            }
        } else {
            match self {
                Self::Ko => format!("{elapsed_secs}초"),
                Self::En => format!("{elapsed_secs}s"),
            }
        };
        match self {
            Self::Ko => format!("마지막 실행 {when} · {summary} · {elapsed}"),
            Self::En => format!("Last run {when} · {summary} · {elapsed}"),
        }
    }

    /// Button label for retrying `count` checked failed repositories.
    pub fn retry_selected(self, count: usize) -> String {
        match self {
            Self::Ko => format!("선택 재시도 ({count})"),
            Self::En => format!("Retry selected ({count})"),
        }
    }

    /// Compact summary of concurrently active sync workers for the status bar.
    pub fn active_workers(self, active: usize, items: &[String]) -> String {
        let shown = items.iter().take(2).cloned().collect::<Vec<_>>().join(", ");
        let extra = active.saturating_sub(2);
        match self {
            Self::Ko if extra > 0 => format!("동시 {active}개 · {shown} 외 {extra}개"),
            Self::Ko => format!("동시 {active}개 · {shown}"),
            Self::En if extra > 0 => format!("{active} active · {shown} +{extra} more"),
            Self::En => format!("{active} active · {shown}"),
        }
    }

    pub fn selected_count(self, n: usize) -> String {
        match self {
            Self::Ko => format!("저장소 {n}개 선택됨"),
            Self::En => format!("{n} repositories selected"),
        }
    }

    pub fn sync_selected(self, n: usize) -> String {
        match self {
            Self::Ko => format!("선택한 {n}개 동기화"),
            Self::En => format!("Sync {n} selected"),
        }
    }

    pub fn preview_selected(self, n: usize) -> String {
        match self {
            Self::Ko => format!("선택한 {n}개 미리보기"),
            Self::En => format!("Dry run {n} selected"),
        }
    }

    pub fn retry_selected_subset(self, n: usize) -> String {
        match self {
            Self::Ko => format!("선택 중 실패 {n}개 재시도"),
            Self::En => format!("Retry {n} failed in selection"),
        }
    }

    pub fn move_selected(self, n: usize) -> String {
        match self {
            Self::Ko => format!("선택한 {n}개 카테고리 이동…"),
            Self::En => format!("Move {n} selected to category…"),
        }
    }

    pub fn remove_selected(self, n: usize) -> String {
        match self {
            Self::Ko => format!("선택한 {n}개 라이브러리에서 제거…"),
            Self::En => format!("Remove {n} selected from library…"),
        }
    }

    pub fn copy_paths_count(self, n: usize) -> String {
        match self {
            Self::Ko => format!("경로 {n}개 복사"),
            Self::En => format!("Copy {n} paths"),
        }
    }

    pub fn copy_urls_count(self, n: usize) -> String {
        match self {
            Self::Ko => format!("원격 URL {n}개 복사"),
            Self::En => format!("Copy {n} remote URLs"),
        }
    }

    pub fn excluded_parent_rule(self, rule: &str) -> String {
        match self {
            Self::Ko => format!("상위 경로 제외: {rule}"),
            Self::En => format!("Excluded via parent path: {rule}"),
        }
    }

    pub fn exclude_selected(self, n: usize) -> String {
        match self {
            Self::Ko => format!("선택한 {n}개 동기화에서 제외"),
            Self::En => format!("Exclude {n} selected"),
        }
    }

    pub fn include_selected(self, n: usize) -> String {
        match self {
            Self::Ko => format!("선택한 {n}개 제외 해제"),
            Self::En => format!("Remove exclusion ({n})"),
        }
    }

    pub fn excluded_added_notice(self, n: usize) -> String {
        match self {
            Self::Ko => format!("저장소 {n}개를 동기화에서 제외했습니다."),
            Self::En if n == 1 => "Excluded 1 repository from sync.".into(),
            Self::En => format!("Excluded {n} repositories from sync."),
        }
    }

    pub fn excluded_removed_notice(self, n: usize) -> String {
        match self {
            Self::Ko => format!("저장소 {n}개의 동기화 제외를 해제했습니다."),
            Self::En if n == 1 => "Included 1 repository back in sync.".into(),
            Self::En => format!("Included {n} repositories back in sync."),
        }
    }

    pub fn removed_repos_notice(self, n: usize) -> String {
        match self {
            Self::Ko => format!("저장소 {n}개를 보관함으로 이동했습니다."),
            Self::En if n == 1 => "Archived 1 repository.".into(),
            Self::En => format!("Archived {n} repositories."),
        }
    }

    pub fn submodules_switched_https_notice(self, n: usize) -> String {
        match self {
            Self::Ko => format!("공개 서브모듈 {n}개를 HTTPS로 전환했습니다. 동기화를 진행합니다."),
            Self::En if n == 1 => "Switched 1 public submodule to HTTPS. Starting sync.".into(),
            Self::En => format!("Switched {n} public submodules to HTTPS. Starting sync."),
        }
    }

    pub fn submodules_switched_https_only_notice(self, n: usize) -> String {
        match self {
            Self::Ko => format!("서브모듈 {n}개를 HTTPS로 전환했습니다."),
            Self::En if n == 1 => "Switched 1 submodule to HTTPS.".into(),
            Self::En => format!("Switched {n} submodules to HTTPS."),
        }
    }

    /// `n` of `total` selected archives can be restored in place.
    pub fn restore_selected(self, n: usize, total: usize) -> String {
        match self {
            _ if n == 0 => self.text(Text::Restore).into(),
            Self::Ko if n < total => format!("{total}개 중 {n}개 복구"),
            Self::Ko => format!("선택한 {n}개 복구"),
            Self::En if n < total => format!("Restore {n} of {total}"),
            Self::En => format!("Restore {n} selected"),
        }
    }

    /// Why a bulk restore leaves some of the selected archives alone.
    pub fn restore_skipped(self, blocked: usize, superseded: usize) -> Option<String> {
        let mut parts = vec![];
        if blocked > 0 {
            parts.push(match self {
                Self::Ko => format!("원래 위치로 복구할 수 없는 {blocked}개는 건너뜁니다."),
                Self::En => {
                    format!("Skips {blocked} that cannot return to the original location.")
                }
            });
        }
        if superseded > 0 {
            parts.push(match self {
                Self::Ko => format!(
                    "원래 위치가 같은 항목은 가장 최근에 제거한 것만 복구하고 {superseded}개는 건너뜁니다."
                ),
                Self::En => format!(
                    "Where several share one original location, restores the most recently removed and skips {superseded}."
                ),
            });
        }
        (!parts.is_empty()).then(|| parts.join(" "))
    }

    pub fn restored_notice(self, n: usize) -> String {
        match self {
            Self::Ko => format!("저장소 {n}개를 복구했습니다."),
            Self::En if n == 1 => "Restored 1 repository.".into(),
            Self::En => format!("Restored {n} repositories."),
        }
    }

    pub fn restore_canceled(self, done: usize) -> String {
        match self {
            Self::Ko => format!("복구를 취소했습니다. 취소 전에 {done}개를 복구했습니다."),
            Self::En => format!("Restore canceled after {done}."),
        }
    }

    pub fn restore_failed(self, done: usize, failed: usize, name: &str, error: &str) -> String {
        let more = failed.saturating_sub(1);
        match self {
            Self::Ko if done == 0 && more == 0 => format!("{name} 복구 실패: {error}"),
            Self::Ko if more == 0 => format!("{done}개 복구, 1개 실패 · {name}: {error}"),
            Self::Ko => format!("{done}개 복구, {failed}개 실패 · {name}: {error} 외 {more}개"),
            Self::En if done == 0 && more == 0 => format!("Could not restore {name}: {error}"),
            Self::En if more == 0 => format!("Restored {done}, 1 failed · {name}: {error}"),
            Self::En => {
                format!("Restored {done}, {failed} failed · {name}: {error} and {more} more")
            }
        }
    }

    /// Main sync button: names what F5 covers. `Some("")` is the library root.
    pub fn sync_scope(self, category: Option<&str>, n: usize) -> String {
        let scope = match category {
            None => self.text(Text::All),
            Some("") => "/",
            Some(c) => c.rsplit('/').next().unwrap_or(c),
        };
        format!("{} · {scope} {n}", self.text(Text::Sync))
    }

    pub fn sync_scope_tip(self, category: Option<&str>, n: usize) -> String {
        match (self, category) {
            (Self::Ko, None) => format!("라이브러리 전체 {n}개 동기화 (F5)"),
            (Self::Ko, Some(c)) => format!("카테고리 /{c}의 {n}개 동기화 (F5)"),
            (Self::En, None) => format!("Sync all {n} in the library (F5)"),
            (Self::En, Some(c)) => format!("Sync {n} in category /{c} (F5)"),
        }
    }

    pub fn sync_failed(self, name: &str, error: &str, failed: usize) -> String {
        let more = failed.saturating_sub(1);
        match self {
            _ if more == 0 => format!("{name}: {error}"),
            Self::Ko => format!("{failed}개 실패 · {name}: {error} (외 {more}개)"),
            Self::En => format!("{failed} failed · {name}: {error} (and {more} more)"),
        }
    }

    pub fn sync_visible(self, n: usize) -> String {
        match self {
            Self::Ko => format!("보이는 {n}개만 동기화"),
            Self::En => format!("Sync only the {n} shown"),
        }
    }

    pub fn purge_selected(self, n: usize) -> String {
        match self {
            Self::Ko => format!("선택한 {n}개 영구 삭제…"),
            Self::En => format!("Delete {n} selected permanently…"),
        }
    }

    pub fn archive_heading(self, n: usize) -> String {
        match self {
            Self::Ko => format!("보관함 · {n}개"),
            Self::En if n == 1 => "Archive · 1 repository".into(),
            Self::En => format!("Archive · {n} repositories"),
        }
    }
}
