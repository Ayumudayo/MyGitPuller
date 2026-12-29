use crate::categories;
use mygitpuller_core::{
    inventory::Repository,
    path as libpath,
    sync::{Diagnostic, RepoResult, SyncStep},
};
use mygitpuller_i18n::{Locale, Text};
use std::{
    cmp::Ordering,
    collections::{BTreeMap, BTreeSet},
    path::PathBuf,
};

/// Issue categories shown in the "Needs attention" card strip (SPEC §5).
///
/// Separate from `Diagnostic` so `StaleLockRemoved` stays out of the issue strip
/// and `kept` files take priority over any underlying `Diagnostic`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum IssueKind {
    NetworkTimeout,
    AuthenticationFailure,
    RemoteNotFoundOrNoAccess,
    UnknownGitFailure,
    KeptFiles,
    SubmoduleFailure,
    LockExistsRecent,
    Warning,
    Canceled,
}

impl IssueKind {
    pub fn is_bad(self) -> bool {
        matches!(
            self,
            Self::NetworkTimeout
                | Self::AuthenticationFailure
                | Self::RemoteNotFoundOrNoAccess
                | Self::UnknownGitFailure
        )
    }

    pub fn title(self, l: Locale) -> &'static str {
        l.text(match self {
            Self::NetworkTimeout => Text::IssueTimeoutTitle,
            Self::AuthenticationFailure => Text::IssueAuthTitle,
            Self::RemoteNotFoundOrNoAccess => Text::IssueRemoteTitle,
            Self::UnknownGitFailure => Text::IssueUnknownTitle,
            Self::KeptFiles => Text::FilesToDelete,
            Self::SubmoduleFailure => Text::IssueSubmoduleTitle,
            Self::LockExistsRecent => Text::IssueLockTitle,
            Self::Warning => Text::IssueWarningTitle,
            Self::Canceled => Text::IssueCanceledTitle,
        })
    }

    pub fn headline(self, l: Locale) -> &'static str {
        l.text(match self {
            Self::NetworkTimeout => Text::IssueTimeoutHeadline,
            Self::AuthenticationFailure => Text::IssueAuthHeadline,
            Self::RemoteNotFoundOrNoAccess => Text::IssueRemoteHeadline,
            Self::UnknownGitFailure => Text::IssueUnknownHeadline,
            Self::KeptFiles => Text::KeptFilesHeadline,
            Self::SubmoduleFailure => Text::IssueSubmoduleHeadline,
            Self::LockExistsRecent => Text::IssueLockHeadline,
            Self::Warning => Text::IssueWarningHeadline,
            Self::Canceled => Text::IssueCanceledHeadline,
        })
    }

    pub fn reason(self, l: Locale) -> &'static str {
        l.text(match self {
            Self::NetworkTimeout => Text::IssueTimeoutReason,
            Self::AuthenticationFailure => Text::IssueAuthReason,
            Self::RemoteNotFoundOrNoAccess => Text::IssueRemoteReason,
            Self::UnknownGitFailure => Text::IssueUnknownReason,
            Self::KeptFiles => Text::KeptFilesReason,
            Self::SubmoduleFailure => Text::IssueSubmoduleReason,
            Self::LockExistsRecent => Text::IssueLockReason,
            Self::Warning => Text::IssueWarningReason,
            Self::Canceled => Text::IssueCanceledReason,
        })
    }

    pub fn single_action(self, l: Locale) -> &'static str {
        l.text(match self {
            Self::SubmoduleFailure => Text::SwitchToHttpsAndSync,
            Self::KeptFiles => Text::ReviewFiles,
            _ => Text::TryAgain,
        })
    }
}

/// Classifies a repository result into an issue card.
/// `has_kept` is checked before `diagnostic` because a stale lock cleanup must
/// not hide kept files.
pub fn classify_issue(diagnostic: Diagnostic, has_kept: bool) -> Option<IssueKind> {
    if has_kept {
        return Some(IssueKind::KeptFiles);
    }
    match diagnostic {
        Diagnostic::Clean | Diagnostic::Updated | Diagnostic::StaleLockRemoved => None,
        Diagnostic::NetworkTimeout => Some(IssueKind::NetworkTimeout),
        Diagnostic::AuthenticationFailure => Some(IssueKind::AuthenticationFailure),
        Diagnostic::RemoteNotFoundOrNoAccess => Some(IssueKind::RemoteNotFoundOrNoAccess),
        Diagnostic::UnknownGitFailure => Some(IssueKind::UnknownGitFailure),
        Diagnostic::SubmoduleFailure => Some(IssueKind::SubmoduleFailure),
        Diagnostic::LockExistsRecent => Some(IssueKind::LockExistsRecent),
        Diagnostic::Warning => Some(IssueKind::Warning),
        Diagnostic::Canceled => Some(IssueKind::Canceled),
    }
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum MapView {
    #[default]
    All,
    Changed,
}

impl MapView {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::All => "all",
            Self::Changed => "changed",
        }
    }

    pub fn from_str_lossy(s: &str) -> Self {
        match s.trim().to_ascii_lowercase().as_str() {
            "changed" => Self::Changed,
            _ => Self::All,
        }
    }
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum MapSort {
    #[default]
    Name,
    Changed,
}

impl MapSort {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Name => "name",
            Self::Changed => "changed",
        }
    }

    pub fn from_str_lossy(s: &str) -> Self {
        match s.trim().to_ascii_lowercase().as_str() {
            "changed" => Self::Changed,
            _ => Self::Name,
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub enum MapSelection {
    #[default]
    None,
    Repos,
    Category(String),
    Issue(IssueKind),
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct MapCounts {
    pub total: usize,
    pub issues: usize,
    pub new_commits: usize,
    pub up_to_date: usize,
    pub remaining: usize,
    pub never_synced: usize,
}

impl MapCounts {
    #[cfg(test)]
    pub fn invariant_ok(&self) -> bool {
        self.issues + self.new_commits + self.up_to_date + self.remaining + self.never_synced
            == self.total
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TileSettled {
    Bad(IssueKind),
    Warn(IssueKind),
    NewCommits(usize),
    UpToDate,
    NeverSynced,
}

impl TileSettled {
    pub fn is_changed(self) -> bool {
        matches!(self, Self::Bad(_) | Self::Warn(_) | Self::NewCommits(_))
    }

    pub fn issue(self) -> Option<IssueKind> {
        match self {
            Self::Bad(kind) | Self::Warn(kind) => Some(kind),
            _ => None,
        }
    }

    fn sort_key(self) -> (u8, std::cmp::Reverse<usize>) {
        match self {
            Self::Bad(_) => (0, std::cmp::Reverse(0)),
            Self::Warn(_) => (1, std::cmp::Reverse(0)),
            Self::NewCommits(n) => (2, std::cmp::Reverse(n)),
            Self::UpToDate => (3, std::cmp::Reverse(0)),
            Self::NeverSynced => (4, std::cmp::Reverse(0)),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TileLive {
    Running {
        elapsed_secs: u64,
        step_index: usize,
        step: SyncStep,
    },
    Waiting,
    OutOfScope(TileSettled),
    Settled(TileSettled),
}

impl TileLive {
    pub fn is_changed(self) -> bool {
        match self {
            Self::Running { .. } => true,
            Self::Waiting => false,
            Self::OutOfScope(s) | Self::Settled(s) => s.is_changed(),
        }
    }

    pub fn settled(self) -> Option<TileSettled> {
        match self {
            Self::OutOfScope(s) | Self::Settled(s) => Some(s),
            Self::Running { .. } | Self::Waiting => None,
        }
    }
}

pub fn step_index(step: SyncStep) -> usize {
    match step {
        SyncStep::Queued => 0,
        SyncStep::LockCheck => 1,
        SyncStep::Fetch => 2,
        SyncStep::CommitLog => 3,
        SyncStep::Worktree => 4,
        SyncStep::Branches => 5,
        SyncStep::Submodules => 6,
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TileModel {
    pub id: String,
    pub path: PathBuf,
    pub name: String,
    pub category: String,
    pub state: TileLive,
    pub issue: Option<IssueKind>,
    pub new_commits: usize,
    pub latest_commit: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct IssueCardModel {
    pub kind: IssueKind,
    pub count: usize,
    pub title: String,
    pub heading: String,
    pub short_label: String,
    pub repo_paths: Vec<PathBuf>,
    pub repo_names: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CategoryRowModel {
    pub path: String,
    pub display_name: String,
    pub depth: usize,
    pub total_count: usize,
    pub scope_done: usize,
    pub scope_total: usize,
    pub tiles: Vec<TileModel>,
    pub hidden_count: usize,
    pub expanded: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CategoryPanelModel {
    pub root_path: String,
    pub rows: Vec<CategoryRowModel>,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct GridLayout;

impl GridLayout {
    pub fn panel_width(window_w: f32, wide: bool) -> f32 {
        let w = window_w.max(0.0);
        let narrow = 380.0_f32.min(w);
        if !wide {
            narrow
        } else {
            (w - 480.0).min(760.0).max(narrow)
        }
    }

    pub fn map_width(window_w: f32, wide: bool) -> f32 {
        (window_w - Self::panel_width(window_w, wide)).max(0.0)
    }

    pub fn tile_area_width(map_w: f32) -> f32 {
        (map_w - 40.0 - 24.0 - 180.0).max(0.0)
    }

    pub fn stack_category_labels(map_w: f32) -> bool {
        Self::tile_area_width(map_w) < 300.0
    }

    pub fn tile_cols(map_w: f32) -> u16 {
        let w = if Self::stack_category_labels(map_w) {
            (map_w - 40.0 - 24.0).max(0.0)
        } else {
            Self::tile_area_width(map_w)
        };
        ((w + 4.0) / 132.0).floor().max(1.0) as u16
    }

    pub fn issue_cols(map_w: f32) -> u16 {
        (((map_w - 40.0).max(0.0) + 6.0) / 196.0).floor().max(1.0) as u16
    }

    pub fn lane_cols(map_w: f32) -> u16 {
        (((map_w - 40.0).max(0.0) + 6.0) / 156.0).floor().max(1.0) as u16
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct MapModel {
    pub counts: MapCounts,
    pub issues: Vec<IssueCardModel>,
    pub panels: Vec<CategoryPanelModel>,
    pub visible_order: Vec<PathBuf>,
    pub total_matching: usize,
    pub is_search_active: bool,
}

/// Snapshot of a running repository passed into `build_map_model`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RunningInfo {
    pub elapsed_secs: u64,
    pub step: SyncStep,
}

pub struct MapBuildInput<'a> {
    pub repos: &'a [Repository],
    pub results: &'a BTreeMap<String, &'a RepoResult>,
    pub kept_ids: &'a BTreeSet<String>,
    pub configured_categories: &'a [String],
    pub search_query: &'a str,
    pub view: MapView,
    pub sort: MapSort,
    pub expanded_categories: &'a BTreeSet<String>,
    pub sync_active: bool,
    pub scope_ids: &'a BTreeSet<String>,
    pub completed_ids: &'a BTreeSet<String>,
    pub running: &'a BTreeMap<String, RunningInfo>,
    pub locale: Locale,
}

/// Matches repository name, category, branch, stored commit titles, error text,
/// and messages against a pre-lowercased query string.
pub fn repo_matches_search(
    repo: &Repository,
    result: Option<&RepoResult>,
    query_lower: &str,
) -> bool {
    if query_lower.is_empty() {
        return true;
    }
    if repo.name.to_lowercase().contains(query_lower)
        || repo.category.to_lowercase().contains(query_lower)
        || repo
            .branch
            .as_deref()
            .is_some_and(|b| b.to_lowercase().contains(query_lower))
    {
        return true;
    }
    if let Some(res) = result {
        if res
            .error
            .as_deref()
            .is_some_and(|e| e.to_lowercase().contains(query_lower))
        {
            return true;
        }
        if res
            .messages
            .iter()
            .any(|m| m.to_lowercase().contains(query_lower))
        {
            return true;
        }
        if res
            .commits
            .iter()
            .any(|c| c.to_lowercase().contains(query_lower))
        {
            return true;
        }
    }
    false
}

fn settled_state(result: Option<&RepoResult>, has_kept: bool) -> TileSettled {
    let Some(res) = result else {
        return TileSettled::NeverSynced;
    };
    if let Some(kind) = classify_issue(res.diagnostic, has_kept) {
        if kind.is_bad() {
            TileSettled::Bad(kind)
        } else {
            TileSettled::Warn(kind)
        }
    } else {
        let count = res.new_commits_count();
        if count > 0 {
            TileSettled::NewCommits(count)
        } else {
            TileSettled::UpToDate
        }
    }
}

fn category_display_name(node_path: &str, root_path: &str, depth: usize) -> String {
    if node_path.is_empty() {
        return "/".to_string();
    }
    if depth == 0 {
        return node_path.to_string();
    }
    if !root_path.is_empty() && node_path.len() > root_path.len() + 1 {
        let prefix = &node_path[..root_path.len()];
        let sep = node_path.as_bytes().get(root_path.len()).copied();
        if prefix.eq_ignore_ascii_case(root_path) && sep == Some(b'/') {
            return node_path[root_path.len() + 1..].to_string();
        }
    }
    node_path
        .rsplit('/')
        .next()
        .unwrap_or(node_path)
        .to_string()
}

fn compare_tiles(a: &TileModel, b: &TileModel, sort: MapSort, sync_active: bool) -> Ordering {
    let effective_sort = if sync_active { MapSort::Name } else { sort };
    let ord = match effective_sort {
        MapSort::Name => Ordering::Equal,
        MapSort::Changed => {
            let ka = a
                .state
                .settled()
                .map_or((5, std::cmp::Reverse(0)), TileSettled::sort_key);
            let kb = b
                .state
                .settled()
                .map_or((5, std::cmp::Reverse(0)), TileSettled::sort_key);
            ka.cmp(&kb)
        }
    };
    ord.then_with(|| a.name.to_lowercase().cmp(&b.name.to_lowercase()))
        .then_with(|| a.id.cmp(&b.id))
}

pub fn build_map_model(input: &MapBuildInput<'_>) -> MapModel {
    let query_lower = input.search_query.trim().to_lowercase();
    let is_search_active = !query_lower.is_empty();

    let mut counts = MapCounts {
        total: input.repos.len(),
        ..MapCounts::default()
    };

    let mut issue_buckets: BTreeMap<IssueKind, Vec<(String, PathBuf)>> = BTreeMap::new();
    let mut repo_tiles: Vec<(String, TileModel, bool)> = Vec::with_capacity(input.repos.len());

    for repo in input.repos {
        let id = libpath::identity(&repo.path);
        let result = input.results.get(&id).copied();
        let has_kept = input.kept_ids.contains(&id);
        let settled = settled_state(result, has_kept);

        let live = if input.sync_active {
            if let Some(info) = input.running.get(&id) {
                counts.remaining += 1;
                TileLive::Running {
                    elapsed_secs: info.elapsed_secs,
                    step_index: step_index(info.step),
                    step: info.step,
                }
            } else if input.scope_ids.contains(&id) && !input.completed_ids.contains(&id) {
                counts.remaining += 1;
                TileLive::Waiting
            } else {
                match settled {
                    TileSettled::Bad(_) | TileSettled::Warn(_) => counts.issues += 1,
                    TileSettled::NewCommits(_) => counts.new_commits += 1,
                    TileSettled::UpToDate => counts.up_to_date += 1,
                    TileSettled::NeverSynced => counts.never_synced += 1,
                }
                if input.scope_ids.contains(&id) {
                    TileLive::Settled(settled)
                } else {
                    TileLive::OutOfScope(settled)
                }
            }
        } else {
            match settled {
                TileSettled::Bad(_) | TileSettled::Warn(_) => counts.issues += 1,
                TileSettled::NewCommits(_) => counts.new_commits += 1,
                TileSettled::UpToDate => counts.up_to_date += 1,
                TileSettled::NeverSynced => counts.never_synced += 1,
            }
            TileLive::Settled(settled)
        };

        let issue = match live {
            TileLive::Settled(s) | TileLive::OutOfScope(s) => s.issue(),
            TileLive::Running { .. } | TileLive::Waiting => None,
        };
        if let Some(kind) = issue {
            // Only count issues that are not currently being re-run.
            issue_buckets
                .entry(kind)
                .or_default()
                .push((repo.name.clone(), repo.path.clone()));
        }

        let matches = repo_matches_search(repo, result, &query_lower);
        let tile = TileModel {
            id,
            path: repo.path.clone(),
            name: repo.name.clone(),
            category: repo.category.clone(),
            state: live,
            issue,
            new_commits: result.map_or(0, RepoResult::new_commits_count),
            latest_commit: result.and_then(|r| r.commits.first().cloned()),
        };
        repo_tiles.push((repo.category.to_lowercase(), tile, matches));
    }

    let mut issues: Vec<IssueCardModel> = issue_buckets
        .into_iter()
        .map(|(kind, mut items)| {
            items.sort_by_key(|a| a.0.to_lowercase());
            let count = items.len();
            let first_name = items.first().map(|(n, _)| n.clone()).unwrap_or_default();
            let title = kind.title(input.locale).to_string();
            let (heading, short_label) = if count == 1 {
                (first_name, title.clone())
            } else {
                (
                    title.clone(),
                    input.locale.name_and_n_more(&first_name, count - 1),
                )
            };
            let (repo_names, repo_paths): (Vec<String>, Vec<PathBuf>) = items.into_iter().unzip();
            IssueCardModel {
                kind,
                count,
                title,
                heading,
                short_label,
                repo_paths,
                repo_names,
            }
        })
        .collect();
    issues.sort_by(|a, b| {
        b.kind
            .is_bad()
            .cmp(&a.kind.is_bad())
            .then_with(|| b.count.cmp(&a.count))
            .then_with(|| a.title.to_lowercase().cmp(&b.title.to_lowercase()))
    });

    // Group tiles by lowercase category path for direct (non-subtree) lookup.
    let mut tiles_by_cat: BTreeMap<String, Vec<(TileModel, bool)>> = BTreeMap::new();
    for (cat_key, tile, matches) in repo_tiles {
        tiles_by_cat
            .entry(cat_key)
            .or_default()
            .push((tile, matches));
    }

    let repo_cats: Vec<&str> = input.repos.iter().map(|r| r.category.as_str()).collect();
    let nodes = categories::tree(
        input.configured_categories.iter().map(String::as_str),
        &repo_cats,
    );

    let mut panels: Vec<CategoryPanelModel> = Vec::new();
    let mut visible_order: Vec<PathBuf> = Vec::new();
    let mut total_matching = 0usize;

    for node in nodes {
        let cat_key = node.path.to_lowercase();
        let mut all_in_cat = tiles_by_cat.remove(&cat_key).unwrap_or_default();
        let direct_total = all_in_cat.len();
        let scope_total = all_in_cat
            .iter()
            .filter(|(t, _)| input.scope_ids.contains(&t.id))
            .count();
        let scope_done = all_in_cat
            .iter()
            .filter(|(t, _)| input.scope_ids.contains(&t.id) && input.completed_ids.contains(&t.id))
            .count();

        if is_search_active {
            all_in_cat.retain(|(_, matches)| *matches);
            total_matching += all_in_cat.len();
            if all_in_cat.is_empty() {
                continue;
            }
        } else {
            total_matching += direct_total;
        }

        let expanded = input
            .expanded_categories
            .iter()
            .any(|c| c.eq_ignore_ascii_case(&node.path));

        let mut tiles: Vec<TileModel> = all_in_cat.into_iter().map(|(t, _)| t).collect();
        tiles.sort_by(|a, b| compare_tiles(a, b, input.sort, input.sync_active));

        let mut hidden_count = 0usize;
        if !is_search_active && input.view == MapView::Changed && !expanded {
            let before = tiles.len();
            tiles.retain(|t| t.state.is_changed());
            hidden_count = before.saturating_sub(tiles.len());
        }

        for t in &tiles {
            visible_order.push(t.path.clone());
        }

        let root_path = if node.depth == 0 {
            node.path.clone()
        } else {
            node.path
                .split('/')
                .next()
                .unwrap_or(&node.path)
                .to_string()
        };
        let display_name = category_display_name(&node.path, &root_path, node.depth);

        let row = CategoryRowModel {
            path: node.path,
            display_name,
            depth: node.depth,
            total_count: direct_total,
            scope_done,
            scope_total,
            tiles,
            hidden_count,
            expanded,
        };

        if node.depth == 0 {
            panels.push(CategoryPanelModel {
                root_path,
                rows: vec![row],
            });
        } else if let Some(panel) = panels
            .last_mut()
            .filter(|p| p.root_path.eq_ignore_ascii_case(&root_path))
        {
            panel.rows.push(row);
        } else {
            panels.push(CategoryPanelModel {
                root_path,
                rows: vec![row],
            });
        }
    }

    MapModel {
        counts,
        issues,
        panels,
        visible_order,
        total_matching,
        is_search_active,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_repo(category: &str, name: &str) -> Repository {
        Repository {
            name: name.to_string(),
            category: category.to_string(),
            path: PathBuf::from(format!("/lib/{category}/{name}")),
            branch: Some("main".to_string()),
            head: Some("abcdef1".to_string()),
            remote_url: Some(format!("https://example.com/{name}.git")),
            ..Repository::default()
        }
    }

    fn make_result(repo: &Repository, diagnostic: Diagnostic, commits: &[&str]) -> RepoResult {
        RepoResult {
            repo: repo.clone(),
            diagnostic,
            commits: commits.iter().map(|s| (*s).to_string()).collect(),
            ..RepoResult::default()
        }
    }

    fn results_map(list: &[RepoResult]) -> BTreeMap<String, &RepoResult> {
        list.iter()
            .map(|r| (libpath::identity(&r.repo.path), r))
            .collect()
    }

    #[test]
    fn counts_always_sum_to_total() {
        let empty = build_map_model(&MapBuildInput {
            repos: &[],
            results: &BTreeMap::new(),
            kept_ids: &BTreeSet::new(),
            configured_categories: &[],
            search_query: "",
            view: MapView::All,
            sort: MapSort::Name,
            expanded_categories: &BTreeSet::new(),
            sync_active: false,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::En,
        });
        assert_eq!(empty.counts.total, 0);
        assert!(empty.counts.invariant_ok());

        let repos = vec![
            make_repo("A", "clean"),
            make_repo("A", "updated"),
            make_repo("A", "stale-with-commits"),
            make_repo("A", "kept"),
            make_repo("B", "timeout"),
            make_repo("B", "never"),
            make_repo("B", "running"),
            make_repo("B", "waiting"),
        ];
        let raw_results = vec![
            make_result(&repos[0], Diagnostic::Clean, &[]),
            make_result(&repos[1], Diagnostic::Updated, &["abc feat"]),
            make_result(&repos[2], Diagnostic::StaleLockRemoved, &["def fix"]),
            make_result(&repos[3], Diagnostic::Clean, &[]),
            make_result(&repos[4], Diagnostic::NetworkTimeout, &[]),
            make_result(&repos[6], Diagnostic::Clean, &[]),
            make_result(&repos[7], Diagnostic::Updated, &["xyz old"]),
        ];
        let map = results_map(&raw_results);
        let mut kept = BTreeSet::new();
        kept.insert(libpath::identity(&repos[3].path));

        // Idle state
        let idle = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &map,
            kept_ids: &kept,
            configured_categories: &[],
            search_query: "",
            view: MapView::All,
            sort: MapSort::Name,
            expanded_categories: &BTreeSet::new(),
            sync_active: false,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::En,
        });
        assert!(idle.counts.invariant_ok());
        assert_eq!(idle.counts.total, 8);
        assert_eq!(idle.counts.issues, 2); // kept + timeout
        assert_eq!(idle.counts.new_commits, 3); // updated + stale-with-commits + waiting
        assert_eq!(idle.counts.up_to_date, 2); // clean + running
        assert_eq!(idle.counts.never_synced, 1);

        // Partial sync state
        let mut scope = BTreeSet::new();
        scope.insert(libpath::identity(&repos[0].path));
        scope.insert(libpath::identity(&repos[6].path));
        scope.insert(libpath::identity(&repos[7].path));
        let mut completed = BTreeSet::new();
        completed.insert(libpath::identity(&repos[0].path));
        let mut running = BTreeMap::new();
        running.insert(
            libpath::identity(&repos[6].path),
            RunningInfo {
                elapsed_secs: 4,
                step: SyncStep::Fetch,
            },
        );
        let syncing = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &map,
            kept_ids: &kept,
            configured_categories: &[],
            search_query: "",
            view: MapView::All,
            sort: MapSort::Changed,
            expanded_categories: &BTreeSet::new(),
            sync_active: true,
            scope_ids: &scope,
            completed_ids: &completed,
            running: &running,
            locale: Locale::Ko,
        });
        assert!(syncing.counts.invariant_ok());
        assert_eq!(syncing.counts.remaining, 2);
        assert_eq!(syncing.counts.up_to_date, 1);
    }

    #[test]
    fn thirty_one_issues_group_into_five_cards_and_exclude_stale_lock() {
        let mut repos = Vec::new();
        let mut results = Vec::new();
        let spec = [
            (Diagnostic::NetworkTimeout, 19),
            (Diagnostic::AuthenticationFailure, 5),
            (Diagnostic::RemoteNotFoundOrNoAccess, 3),
            (Diagnostic::SubmoduleFailure, 3),
            (Diagnostic::LockExistsRecent, 1),
            (Diagnostic::StaleLockRemoved, 4),
        ];
        let mut idx = 0usize;
        for (diag, count) in spec {
            for _ in 0..count {
                let r = make_repo("All", &format!("repo-{idx:02}"));
                let res = make_result(&r, diag, &[]);
                repos.push(r);
                results.push(res);
                idx += 1;
            }
        }
        let map = results_map(&results);
        let model = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &map,
            kept_ids: &BTreeSet::new(),
            configured_categories: &[],
            search_query: "",
            view: MapView::All,
            sort: MapSort::Name,
            expanded_categories: &BTreeSet::new(),
            sync_active: false,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::Ko,
        });
        assert_eq!(model.issues.len(), 5);
        assert_eq!(model.counts.issues, 31);
        assert_eq!(model.counts.up_to_date, 4);
        assert!(model.counts.invariant_ok());
        assert_eq!(model.issues[0].kind, IssueKind::NetworkTimeout);
        assert_eq!(model.issues[0].count, 19);
        assert_eq!(model.issues[0].short_label, "repo-00 외 18개");
        assert_eq!(model.issues[4].kind, IssueKind::LockExistsRecent);
        assert_eq!(model.issues[4].count, 1);
        assert_eq!(model.issues[4].heading, "repo-30");
    }

    #[test]
    fn kept_takes_priority_over_stale_lock_removed() {
        assert_eq!(
            classify_issue(Diagnostic::StaleLockRemoved, true),
            Some(IssueKind::KeptFiles)
        );
        assert_eq!(classify_issue(Diagnostic::StaleLockRemoved, false), None);
        assert_eq!(classify_issue(Diagnostic::Clean, false), None);
        assert_eq!(classify_issue(Diagnostic::Updated, false), None);
    }

    #[test]
    fn name_sort_and_syncing_keep_tile_order_stable() {
        let repos = vec![
            make_repo("A", "charlie"),
            make_repo("A", "Alpha"),
            make_repo("A", "bravo"),
        ];
        let results = vec![
            make_result(&repos[0], Diagnostic::NetworkTimeout, &[]),
            make_result(&repos[1], Diagnostic::Clean, &[]),
            make_result(&repos[2], Diagnostic::Updated, &["1", "2", "3"]),
        ];
        let map = results_map(&results);

        let name_idle = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &map,
            kept_ids: &BTreeSet::new(),
            configured_categories: &[],
            search_query: "",
            view: MapView::All,
            sort: MapSort::Name,
            expanded_categories: &BTreeSet::new(),
            sync_active: false,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::En,
        });
        let names = |m: &MapModel| -> Vec<String> {
            m.panels[0].rows[0]
                .tiles
                .iter()
                .map(|t| t.name.clone())
                .collect()
        };
        assert_eq!(names(&name_idle), vec!["Alpha", "bravo", "charlie"]);

        // During sync, Changed sort falls back to Name so tiles never jump.
        let changed_syncing = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &map,
            kept_ids: &BTreeSet::new(),
            configured_categories: &[],
            search_query: "",
            view: MapView::All,
            sort: MapSort::Changed,
            expanded_categories: &BTreeSet::new(),
            sync_active: true,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::En,
        });
        assert_eq!(names(&changed_syncing), vec!["Alpha", "bravo", "charlie"]);

        // After sync finishes, Changed sort orders bad -> warn -> commits desc -> name.
        let changed_idle = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &map,
            kept_ids: &BTreeSet::new(),
            configured_categories: &[],
            search_query: "",
            view: MapView::All,
            sort: MapSort::Changed,
            expanded_categories: &BTreeSet::new(),
            sync_active: false,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::En,
        });
        assert_eq!(names(&changed_idle), vec!["charlie", "bravo", "Alpha"]);
    }

    #[test]
    fn grid_layout_matches_spec_at_1440_1100_960_and_wide_panel() {
        // 1440 narrow panel -> map_w = 1060 -> tile=6, issue=5, lane=6
        let map_1440 = GridLayout::map_width(1440.0, false);
        assert_eq!(GridLayout::panel_width(1440.0, false), 380.0);
        assert_eq!(map_1440, 1060.0);
        assert_eq!(GridLayout::tile_cols(map_1440), 6);
        assert_eq!(GridLayout::issue_cols(map_1440), 5);
        assert_eq!(GridLayout::lane_cols(map_1440), 6);
        assert!(!GridLayout::stack_category_labels(map_1440));

        // 1440 wide panel -> panel = 760, map_w = 680
        assert_eq!(GridLayout::panel_width(1440.0, true), 760.0);
        assert_eq!(GridLayout::map_width(1440.0, true), 680.0);

        // 1100 wide panel -> panel = 620, map_w = 480 -> tile_area = 236 (<300 -> stacked!)
        assert_eq!(GridLayout::panel_width(1100.0, true), 620.0);
        let map_1100_wide = GridLayout::map_width(1100.0, true);
        assert!(GridLayout::stack_category_labels(map_1100_wide));
        assert!(GridLayout::tile_cols(map_1100_wide) >= 1);

        // 960 narrow panel -> map_w = 580 -> tile_area = 336 -> floor(340/132) = 2 cols
        let map_960 = GridLayout::map_width(960.0, false);
        assert_eq!(map_960, 580.0);
        assert_eq!(GridLayout::tile_cols(map_960), 2);
        assert!(!GridLayout::stack_category_labels(map_960));
    }

    #[test]
    fn category_counts_are_direct_and_empty_categories_stay_visible() {
        let repos = vec![
            make_repo("", "root-repo"),
            make_repo("Dalamud", "top-repo"),
            make_repo("Dalamud/Punish", "mid-repo"),
            make_repo("Dalamud/Punish/Sub", "deep-repo"),
        ];
        let configured = vec!["Empty".to_string(), "Empty/Child".to_string()];
        let model = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &BTreeMap::new(),
            kept_ids: &BTreeSet::new(),
            configured_categories: &configured,
            search_query: "",
            view: MapView::All,
            sort: MapSort::Name,
            expanded_categories: &BTreeSet::new(),
            sync_active: false,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::En,
        });
        let rows: Vec<(&str, &str, usize)> = model
            .panels
            .iter()
            .flat_map(|p| &p.rows)
            .map(|r| (r.path.as_str(), r.display_name.as_str(), r.total_count))
            .collect();
        assert_eq!(
            rows,
            vec![
                ("", "/", 1),
                ("Dalamud", "Dalamud", 1),
                ("Dalamud/Punish", "Punish", 1),
                ("Dalamud/Punish/Sub", "Punish/Sub", 1),
                ("Empty", "Empty", 0),
                ("Empty/Child", "Child", 0),
            ]
        );
    }

    #[test]
    fn search_matches_commit_titles_and_errors_and_overrides_changed_only() {
        let repos = vec![
            make_repo("A", "clean-commit"),
            make_repo("A", "failed-repo"),
            make_repo("Empty", "unrelated"),
        ];
        let mut r0 = make_result(&repos[0], Diagnostic::Clean, &[]);
        r0.commits = vec!["123456 Fix Dawntrail login crash (Alice)".into()];
        let mut r1 = make_result(&repos[1], Diagnostic::NetworkTimeout, &[]);
        r1.error = Some("fatal: Connection timed out".into());
        let r2 = make_result(&repos[2], Diagnostic::Clean, &[]);
        let list = [r0, r1, r2];
        let map = results_map(&list);

        // Search finds a Clean repo even in Changed-only mode.
        let found_commit = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &map,
            kept_ids: &BTreeSet::new(),
            configured_categories: &[],
            search_query: "dawntrail",
            view: MapView::Changed,
            sort: MapSort::Name,
            expanded_categories: &BTreeSet::new(),
            sync_active: false,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::En,
        });
        assert!(found_commit.is_search_active);
        assert_eq!(found_commit.total_matching, 1);
        assert_eq!(found_commit.panels.len(), 1);
        assert_eq!(found_commit.panels[0].rows[0].tiles[0].name, "clean-commit");

        let found_err = build_map_model(&MapBuildInput {
            repos: &repos,
            results: &map,
            kept_ids: &BTreeSet::new(),
            configured_categories: &[],
            search_query: "timed out",
            view: MapView::Changed,
            sort: MapSort::Name,
            expanded_categories: &BTreeSet::new(),
            sync_active: false,
            scope_ids: &BTreeSet::new(),
            completed_ids: &BTreeSet::new(),
            running: &BTreeMap::new(),
            locale: Locale::En,
        });
        assert_eq!(found_err.total_matching, 1);
        assert_eq!(found_err.visible_order, vec![repos[1].path.clone()]);
    }
}
