mod jobs;
mod progress;

pub use jobs::{Loaded, Outcome};
pub use progress::*;

use super::*;
use crate::{map_model, reports, watcher::InventoryWatcher};
use chrono::{DateTime, Utc};
use mygitpuller_core::{
    config::{self, AppSettings},
    path as libpath,
    redact::redact,
};
use std::{
    collections::BTreeMap,
    sync::atomic::{AtomicU64, Ordering},
    time::Instant,
};

/// Message shown under the command bar. Severity travels with the text, so one
/// message can never inherit the style of an earlier one.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Banner {
    pub text: String,
    pub error: bool,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct LastRunMeta {
    pub started_at: Option<DateTime<Utc>>,
    pub completed_at: Option<DateTime<Utc>>,
}

pub struct AppStore {
    pub locale: Locale,
    pub settings: AppSettings,
    pub settings_file: Option<PathBuf>,
    pub focus_handle: FocusHandle,
    pub map_focus_handle: FocusHandle,
    _keystroke_sub: Subscription,
    _escape_sub: Subscription,
    pub search: Entity<InputState>,
    pub commit_search: Entity<InputState>,
    pub commit_hide_merges: bool,
    pub commit_list_state: ListState,
    pub table: Entity<TableState<Rows>>,
    pub root: Option<PathBuf>,
    pub loaded: Option<Loaded>,
    pub selected: Option<PathBuf>,
    pub selected_paths: BTreeSet<PathBuf>,
    pub selection_anchor: Option<PathBuf>,
    pub checked: BTreeSet<PathBuf>,
    pub category: Option<String>,
    pub filter: Filter,
    pub archive_filter: crate::archive::ArchiveFilter,
    pub map_view: map_model::MapView,
    pub map_sort: map_model::MapSort,
    pub map_selection: map_model::MapSelection,
    pub map_expanded: BTreeSet<String>,
    pub map_visible_order: Vec<PathBuf>,
    pub map_focus_index: Option<usize>,
    pub panel_wide: bool,
    pub panel_fold_ops: bool,
    pub panel_fold_info: bool,
    pub last_run_meta: Option<LastRunMeta>,
    pub recent_reports: Vec<reports::ReportSummary>,
    pub last_kept_hashes: BTreeMap<String, String>,
    pub pending_kept_dialog: Option<Vec<PathBuf>>,
    pub busy: BusyGate,
    /// Becomes `true` immediately for long-running operations (`Syncing`, `Retrying`,
    /// `SwitchingRoot`) or after 200ms for short `Managing`/`Scanning` operations so
    /// 30–70ms edits/refreshes never flash the top command bar.
    pub busy_visible: bool,
    busy_seq: u64,
    pub canceling: bool,
    /// Set through `show_error` / `show_info`.
    banner: Option<Banner>,
    /// Outcome of the last sync run.
    sync_banner: Option<Banner>,
    pub notices: Vec<Notice>,
    pub progress: ProgressState,
    pub last_run_summary: Option<String>,
    pub token: Option<Cancellation>,
    pub close_after: bool,
    pub pending_scan: bool,
    pub pending_refresh: BTreeSet<PathBuf>,
    pub pending_root: Option<PathBuf>,
    /// Root being opened before its first scan finishes, shown in the header.
    pub scanning_root: Option<PathBuf>,
    pub watcher: Option<InventoryWatcher>,
    watcher_root: Option<PathBuf>,
    run_started: Option<Instant>,
    persist_seq: Arc<AtomicU64>,
    pub dirty_probe_path: Option<PathBuf>,
    dirty_probe_token: Option<Cancellation>,
    dirty_probe_seq: u64,
}

impl Drop for AppStore {
    fn drop(&mut self) {
        if let Some(t) = &self.token {
            t.cancel()
        }
        if let Some(t) = &self.dirty_probe_token {
            t.cancel()
        }
    }
}

impl AppStore {
    #[cfg(test)]
    pub fn open(locale: Locale, window: &mut Window, cx: &mut App) -> Entity<Self> {
        Self::build(locale, AppSettings::default(), None, window, cx)
    }

    pub fn build(
        locale: Locale,
        settings: AppSettings,
        settings_file: Option<PathBuf>,
        window: &mut Window,
        cx: &mut App,
    ) -> Entity<Self> {
        let start = settings.selected_library_root.clone();
        let store = cx.new(|cx: &mut Context<Self>| {
            let view = cx.weak_entity();
            cx.observe_window_appearance(window, |s, _, cx| {
                if s.settings.theme.as_deref().unwrap_or("system") == "system" {
                    crate::theme::apply(None, cx);
                    cx.notify();
                }
            })
            .detach();
            cx.observe_window_bounds(window, |_, _, cx| cx.notify())
                .detach();
            let map_view = settings
                .map_view
                .as_deref()
                .map(map_model::MapView::from_str_lossy)
                .unwrap_or_default();
            let map_sort = settings
                .map_sort
                .as_deref()
                .map(map_model::MapSort::from_str_lossy)
                .unwrap_or_default();
            let panel_wide = settings.panel_wide.unwrap_or(false);
            let panel_fold_ops = settings.panel_folds.iter().any(|f| f == "ops");
            let panel_fold_info = settings.panel_folds.iter().any(|f| f == "info");
            let table = cx.new(|cx| {
                TableState::new(
                    Rows {
                        high_contrast: crate::theme::high_contrast(settings.theme.as_deref()),
                        busy: false,
                        view,
                        locale,
                        rows: vec![],
                        checked: BTreeSet::new(),
                        selected_path: None,
                        selected_paths: BTreeSet::new(),
                        sort: (table::COL_NAME, true),
                        widths: [None; 8],
                        show_check: false,
                        show_ahead_behind: settings.show_ahead_behind.unwrap_or(false),
                        archive_mode: false,
                        suppressed_select_events: 0,
                    },
                    window,
                    cx,
                )
                .select_on_modifier_click(false)
            });
            let search = cx.new(|cx| {
                InputState::new(window, cx).placeholder(locale.text(Text::SearchAllHint))
            });
            let commit_search = cx.new(|cx| {
                InputState::new(window, cx).placeholder(locale.text(Text::SearchTitleOrAuthor))
            });
            let commit_list_state = ListState::new(0, ListAlignment::Top, px(200.));
            let focus_handle = cx.focus_handle();
            let map_focus_handle = cx.focus_handle().tab_stop(true);
            window.focus(&search.focus_handle(cx), cx);
            cx.subscribe(&table, |s, t, e: &TableEvent, cx| match e {
                TableEvent::SelectRow(i) => {
                    if t.update(cx, |table, _| {
                        table.delegate_mut().take_suppressed_select_event()
                    }) {
                        return;
                    }
                    let path = t
                        .read(cx)
                        .delegate()
                        .rows
                        .get(*i)
                        .map(|r| r.repo.path.clone());
                    s.selected = path.clone();
                    s.selected_paths.clear();
                    if let Some(p) = &path {
                        s.selected_paths.insert(p.clone());
                        s.selection_anchor = Some(p.clone());
                        s.map_selection = map_model::MapSelection::Repos;
                    } else {
                        s.map_selection = map_model::MapSelection::None;
                    }
                    let sel = s.selected.clone();
                    let multi = s.selected_paths.clone();
                    t.update(cx, |table, _| {
                        table.delegate_mut().selected_path = sel;
                        table.delegate_mut().selected_paths = multi;
                    });
                    s.probe_selected_dirty(cx);
                    cx.notify();
                }
                TableEvent::ClearSelection => {
                    if t.update(cx, |table, _| {
                        table.delegate_mut().take_suppressed_select_event()
                    }) {
                        return;
                    }
                    s.selected = None;
                    s.selected_paths.clear();
                    s.selection_anchor = None;
                    s.map_selection = map_model::MapSelection::None;
                    t.update(cx, |table, _| {
                        table.delegate_mut().selected_path = None;
                        table.delegate_mut().selected_paths.clear();
                    });
                    s.cancel_dirty_probe();
                    cx.notify();
                }
                _ => (),
            })
            .detach();
            cx.subscribe(&search, |s, _, e: &InputEvent, cx| {
                if matches!(e, InputEvent::Change) {
                    s.refresh_rows(cx)
                }
            })
            .detach();
            cx.subscribe(&commit_search, |_, _, e: &InputEvent, cx| {
                if matches!(e, InputEvent::Change) {
                    cx.notify();
                }
            })
            .detach();
            let key_weak = cx.weak_entity();
            let _keystroke_sub = cx.intercept_keystrokes(move |event, window, cx| {
                if window.has_active_dialog(cx) {
                    return;
                }
                let k = &event.keystroke;
                if k.modifiers.alt || k.modifiers.shift || k.modifiers.platform {
                    return;
                }
                let _ = key_weak.update(cx, |s, cx| {
                    let in_input = s.search.focus_handle(cx).is_focused(window)
                        || s.commit_search.focus_handle(cx).is_focused(window);
                    if k.modifiers.control && k.key.eq_ignore_ascii_case("a") && !in_input {
                        s.select_all_visible(cx);
                        cx.stop_propagation();
                        return;
                    }
                    let intent = match (k.modifiers.control, k.key.as_str()) {
                        (false, "f5") => Intent::Sync,
                        (true, "r") => Intent::Rescan,
                        (true, "n") => Intent::Add,
                        (true, ",") => Intent::Settings,
                        (true, "f") => {
                            window.focus(&s.search.focus_handle(cx), cx);
                            cx.stop_propagation();
                            return;
                        }
                        _ => return,
                    };
                    s.act(intent, window, cx);
                    cx.stop_propagation();
                });
            });
            // Escape is observed after dispatch, so an open menu, popover, dialog or
            // input gets it first and only an unclaimed Escape reaches the run.
            let _escape_sub = cx.observe_keystrokes(|s, event, window, cx| {
                let k = &event.keystroke;
                // The table binds Escape only to drop its row highlight, so a focused
                // table must not swallow it; open menus and popovers still do.
                let claimed = event.action.is_some()
                    && !event
                        .context_stack
                        .last()
                        .is_some_and(|c| c.contains("DataTable"));
                if !claimed
                    && k.key == "escape"
                    && !k.modifiers.modified()
                    && !window.has_active_dialog(cx)
                {
                    s.handle_escape(window, cx);
                }
            });
            Self {
                locale,
                settings,
                settings_file,
                focus_handle,
                map_focus_handle,
                _keystroke_sub,
                _escape_sub,
                search,
                commit_search,
                commit_hide_merges: false,
                commit_list_state,
                table,
                root: None,
                loaded: None,
                selected: None,
                selected_paths: BTreeSet::new(),
                selection_anchor: None,
                checked: BTreeSet::new(),
                category: None,
                filter: Filter::All,
                archive_filter: crate::archive::ArchiveFilter::default(),
                map_view,
                map_sort,
                map_selection: map_model::MapSelection::None,
                map_expanded: BTreeSet::new(),
                map_visible_order: Vec::new(),
                map_focus_index: None,
                panel_wide,
                panel_fold_ops,
                panel_fold_info,
                last_run_meta: None,
                recent_reports: Vec::new(),
                last_kept_hashes: BTreeMap::new(),
                pending_kept_dialog: None,
                busy: BusyGate::Idle,
                busy_visible: false,
                busy_seq: 0,
                canceling: false,
                banner: None,
                sync_banner: None,
                notices: Vec::new(),
                progress: ProgressState::default(),
                last_run_summary: None,
                token: None,
                close_after: false,
                pending_scan: false,
                pending_refresh: BTreeSet::new(),
                pending_root: None,
                scanning_root: None,
                watcher: None,
                watcher_root: None,
                run_started: None,
                persist_seq: Arc::new(AtomicU64::new(0)),
                dirty_probe_path: None,
                dirty_probe_token: None,
                dirty_probe_seq: 0,
            }
        });
        let weak = store.downgrade();
        window.on_window_should_close(cx, move |window, cx| {
            weak.update(cx, |s, cx| s.handle_close_request(window, cx))
                .unwrap_or(true)
        });
        if let Some(p) = start {
            store.update(cx, |s, cx| s.scan(p, window, cx));
        }
        store
    }

    pub(crate) fn handle_close_request(
        &mut self,
        window: &mut Window,
        cx: &mut Context<Self>,
    ) -> bool {
        if self.busy == BusyGate::Idle {
            tracing::info!("window closing while idle");
            self.persist_window_sync(window);
            true
        } else {
            tracing::info!(busy = ?self.busy, "window close requested while busy");
            if !self.close_after {
                if window.has_active_dialog(cx) {
                    window.close_dialog(cx);
                    cx.defer_in(window, |s, w, cx| s.close_prompt(w, cx));
                } else {
                    self.close_prompt(window, cx);
                }
            }
            false
        }
    }

    /// Whether visual busy chrome (Cancel button, dimmed controls, footer spinner)
    /// should currently be displayed. Short `Managing` and in-place `Scanning` jobs
    /// delay visual busy by 200ms so fast edits never flash the top toolbar.
    pub fn is_visual_busy(&self) -> bool {
        if self.busy == BusyGate::Idle {
            return false;
        }
        self.busy_visible
            || self.loaded.is_none()
            || matches!(
                self.busy,
                BusyGate::Syncing | BusyGate::Retrying | BusyGate::SwitchingRoot
            )
    }

    /// Unclaimed Escape: Archive/Excluded returns to the map; otherwise clear search,
    /// cancel running job, or clear selection (SPEC §11).
    fn handle_escape(&mut self, window: &mut Window, cx: &mut Context<Self>) {
        if matches!(self.filter, Filter::Archive | Filter::Excluded) {
            self.act(Intent::ShowMap, window, cx);
        } else if !self.search.read(cx).value().is_empty() {
            self.search.update(cx, |i, cx| i.set_value("", window, cx));
            self.refresh_rows(cx);
        } else if self.busy != BusyGate::Idle {
            self.act(Intent::Cancel, window, cx);
        } else if !matches!(self.map_selection, map_model::MapSelection::None)
            || self.selected.is_some()
            || !self.selected_paths.is_empty()
        {
            self.clear_selection(cx);
        }
    }

    pub fn show_error(&mut self, error: impl std::fmt::Display) {
        self.banner = Some(Banner {
            text: redact(&error.to_string()),
            error: true,
        });
    }

    pub fn show_info(&mut self, text: impl Into<String>) {
        self.banner = Some(Banner {
            text: text.into(),
            error: false,
        });
    }

    /// Both messages joined; styled as an error when either one is.
    pub fn active_banner(&self) -> Option<Banner> {
        let parts: Vec<&Banner> = [self.banner.as_ref(), self.sync_banner.as_ref()]
            .into_iter()
            .flatten()
            .filter(|b| !b.text.trim().is_empty())
            .collect();
        (!parts.is_empty()).then(|| Banner {
            text: parts
                .iter()
                .map(|b| b.text.as_str())
                .collect::<Vec<_>>()
                .join("\n"),
            error: parts.iter().any(|b| b.error),
        })
    }

    pub fn clear_banners(&mut self) {
        self.banner = None;
        self.sync_banner = None;
    }

    pub fn persist_window(&mut self, window: &Window, cx: &mut Context<Self>) {
        let s = window.viewport_size();
        self.settings.window_size = Some([s.width.as_f32(), s.height.as_f32()]);
        let Some(file) = self.settings_file.clone() else {
            return;
        };
        let snapshot = self.settings.clone();
        let seq = self.persist_seq.fetch_add(1, Ordering::Relaxed) + 1;
        let counter = self.persist_seq.clone();
        let task = cx.background_spawn(async move {
            if counter.load(Ordering::Relaxed) != seq {
                return Ok(());
            }
            config::save_json(&file, &snapshot)
        });
        cx.spawn_in(window, async move |view, cx| {
            if let Err(e) = task.await {
                tracing::warn!(error = %e, "failed to persist appsettings.json asynchronously");
                let _ = view.update(cx, |s, cx| {
                    s.show_error(&e);
                    cx.notify();
                });
            }
        })
        .detach();
    }

    pub fn persist_window_sync(&mut self, window: &Window) {
        let s = window.viewport_size();
        self.settings.window_size = Some([s.width.as_f32(), s.height.as_f32()]);
        self.persist_seq.fetch_add(1, Ordering::Relaxed);
        if let Some(file) = &self.settings_file
            && let Err(e) = config::save_json(file, &self.settings)
        {
            tracing::warn!(error = %e, "failed to persist appsettings.json on close");
            self.show_error(&e);
        }
    }

    fn populate_table_rows(&mut self, rebuild_headers: bool, cx: &mut Context<Self>) {
        let query = self.search.read(cx).value().to_lowercase();
        let mut rows = vec![];
        if let Some(data) = &self.loaded {
            let history: BTreeMap<_, _> = data
                .history
                .iter()
                .map(|r| (libpath::identity(&r.repo.path), r))
                .collect();
            let matches_scope = |repo: &Repository| {
                self.category
                    .as_ref()
                    .is_none_or(|c| category_contains(c, &repo.category))
                    && format!(
                        "{} {} {}",
                        repo.name,
                        repo.category,
                        repo.branch.as_deref().unwrap_or("")
                    )
                    .to_lowercase()
                    .contains(&query)
            };
            if self.filter == Filter::All {
                for repo in &data.inventory.repos {
                    let h = history.get(&libpath::identity(&repo.path));
                    if !map_model::repo_matches_search(repo, h.copied(), &query) {
                        continue;
                    }
                    let status = h.map_or(Diagnostic::Clean, |r| r.diagnostic);
                    rows.push(table::Row {
                        repo: repo.clone(),
                        status,
                        has_result: h.is_some(),
                        excluded: false,
                        live: self.progress.live_state(&repo.path),
                        delta: h.map_or(0, |r| r.new_commits_count()),
                        message: h.map_or_else(String::new, |r| {
                            r.error
                                .clone()
                                .or_else(|| r.messages.last().cloned())
                                .unwrap_or_default()
                        }),
                        last_at: h.map(|r| r.completed_at),
                        archive: None,
                    });
                }
            }
            if self.filter == Filter::Excluded {
                for repo in &data.inventory.excluded_repos {
                    if !matches_scope(repo) {
                        continue;
                    }
                    let rule = mygitpuller_core::inventory::matching_exclusion(
                        &data.inventory.root,
                        &repo.path,
                        &data.config.excluded_paths,
                    );
                    let message = match rule {
                        Some(rule)
                            if libpath::identity(&data.inventory.root.join(rule))
                                != libpath::identity(&repo.path) =>
                        {
                            self.locale.excluded_parent_rule(rule)
                        }
                        _ => self.locale.text(Text::ExcludedPreservedNote).to_owned(),
                    };
                    rows.push(table::Row {
                        repo: repo.clone(),
                        status: Diagnostic::Clean,
                        has_result: false,
                        excluded: true,
                        live: None,
                        delta: 0,
                        message,
                        last_at: None,
                        archive: None,
                    });
                }
            }
            if self.filter == Filter::Archive {
                for record in &data.config.removed_repositories {
                    let haystack = format!(
                        "{} {} {}",
                        record.name,
                        record.category,
                        record.remote_url.as_deref().unwrap_or("")
                    )
                    .to_lowercase();
                    if !haystack.contains(&query) {
                        continue;
                    }
                    rows.push(table::Row {
                        repo: Repository {
                            name: record.name.clone(),
                            category: record.category.clone(),
                            path: record.removed_path.clone(),
                            remote_url: record.remote_url.clone(),
                            ..Repository::default()
                        },
                        status: Diagnostic::Clean,
                        has_result: false,
                        excluded: false,
                        live: None,
                        delta: 0,
                        message: record.original_path.display().to_string(),
                        last_at: crate::archive::removed_at(record),
                        archive: Some(table::ArchiveState::of(record)),
                    });
                }
            }
        }
        // Keep map_visible_order synchronized even before the next render pass.
        if self.filter == Filter::All {
            let model = self.build_current_map_model(1100.0, cx);
            self.map_visible_order = model.visible_order;
        }
        let show_retry_col = rows
            .iter()
            .any(|r| !r.excluded && r.has_result && r.status.retryable());
        let selected_id = self.selected.as_ref().map(|p| libpath::identity(p));
        let busy = self.is_visual_busy();
        let show_ahead_behind = self.settings.show_ahead_behind.unwrap_or(false);
        let high_contrast = crate::theme::high_contrast(self.settings.theme.as_deref());
        let archive_mode = self.filter == Filter::Archive;
        self.table.update(cx, |table, cx| {
            let layout_changed = table.delegate().show_ahead_behind != show_ahead_behind
                || table.delegate().show_check != show_retry_col
                || table.delegate().archive_mode != archive_mode;
            // Archive columns use fixed widths; never copy them into the main view's widths.
            if (rebuild_headers || layout_changed) && !table.delegate().archive_mode {
                let mut widths = table.delegate().widths;
                for (display, logical) in table.delegate().visible_columns().into_iter().enumerate()
                {
                    if let Some(w) = table.col_width(display) {
                        widths[logical] = Some(w);
                    }
                }
                table.delegate_mut().widths = widths;
            }
            let d = table.delegate_mut();
            d.locale = self.locale;
            d.high_contrast = high_contrast;
            d.show_check = show_retry_col;
            d.show_ahead_behind = show_ahead_behind;
            d.archive_mode = archive_mode;
            d.busy = busy;
            d.rows = rows;
            d.checked = self.checked.clone();
            d.order();
            let selected = selected_id.as_deref().and_then(|id| {
                d.rows
                    .iter()
                    .position(|r| libpath::identity(&r.repo.path) == id)
            });
            if selected.is_none() && matches!(self.filter, Filter::Archive | Filter::Excluded) {
                self.selected = None;
            }
            let visible_ids: BTreeSet<String> =
                if matches!(self.filter, Filter::Archive | Filter::Excluded) {
                    d.rows
                        .iter()
                        .map(|r| libpath::identity(&r.repo.path))
                        .collect()
                } else {
                    self.map_visible_order
                        .iter()
                        .map(|p| libpath::identity(p))
                        .collect()
                };
            if matches!(self.map_selection, map_model::MapSelection::Repos) {
                self.selected_paths
                    .retain(|p| visible_ids.contains(&libpath::identity(p)));
                if let Some(p) = &self.selected
                    && visible_ids.contains(&libpath::identity(p))
                {
                    self.selected_paths.insert(p.clone());
                } else if let Some(first) = self.selected_paths.iter().next().cloned() {
                    self.selected = Some(first);
                } else if self.filter == Filter::All {
                    self.selected = None;
                    self.map_selection = map_model::MapSelection::None;
                }
            }
            d.selected_path = self.selected.clone();
            d.selected_paths = self.selected_paths.clone();
            let synced_row = self.selected.as_ref().and_then(|sel| {
                let id = libpath::identity(sel);
                d.rows
                    .iter()
                    .position(|r| libpath::identity(&r.repo.path) == id)
            });
            if rebuild_headers || layout_changed {
                table.refresh(cx);
            }
            if table.selected_row() != synced_row {
                table.delegate_mut().suppressed_select_events += 1;
                if let Some(index) = synced_row {
                    table.set_selected_row(index, cx)
                } else {
                    table.clear_selection(cx)
                }
            }
            cx.notify();
        });
        cx.notify()
    }

    pub fn select_single(&mut self, path: PathBuf, cx: &mut Context<Self>) {
        let pid = libpath::identity(&path);
        self.selected = Some(path.clone());
        self.selected_paths.clear();
        self.selected_paths.insert(path.clone());
        self.selection_anchor = Some(path.clone());
        self.map_selection = map_model::MapSelection::Repos;
        self.map_focus_index = self
            .map_visible_order
            .iter()
            .position(|p| libpath::identity(p) == pid);
        self.sync_selection_to_table(cx);
        self.probe_selected_dirty(cx);
        cx.notify();
    }

    pub fn select_category(&mut self, cat: String, cx: &mut Context<Self>) {
        if matches!(&self.map_selection, map_model::MapSelection::Category(cur) if cur.eq_ignore_ascii_case(&cat))
        {
            self.clear_selection(cx);
            return;
        }
        self.selected = None;
        self.selected_paths.clear();
        self.selection_anchor = None;
        self.map_focus_index = None;
        self.map_selection = map_model::MapSelection::Category(cat);
        self.sync_selection_to_table(cx);
        self.cancel_dirty_probe();
        cx.notify();
    }

    pub fn select_issue(&mut self, kind: map_model::IssueKind, cx: &mut Context<Self>) {
        if self.map_selection == map_model::MapSelection::Issue(kind) {
            self.clear_selection(cx);
            return;
        }
        self.selected = None;
        self.selected_paths.clear();
        self.selection_anchor = None;
        self.map_focus_index = None;
        self.map_selection = map_model::MapSelection::Issue(kind);
        self.sync_selection_to_table(cx);
        self.cancel_dirty_probe();
        cx.notify();
    }

    pub fn clear_selection(&mut self, cx: &mut Context<Self>) {
        self.selected = None;
        self.selected_paths.clear();
        self.selection_anchor = None;
        self.map_selection = map_model::MapSelection::None;
        self.map_focus_index = None;
        self.sync_selection_to_table(cx);
        self.cancel_dirty_probe();
        cx.notify();
    }

    pub fn select_all_visible(&mut self, cx: &mut Context<Self>) {
        let paths: Vec<PathBuf> = if matches!(self.filter, Filter::Archive | Filter::Excluded) {
            self.table
                .read(cx)
                .delegate()
                .rows
                .iter()
                .map(|r| r.repo.path.clone())
                .collect()
        } else {
            self.map_visible_order.clone()
        };
        if paths.is_empty() {
            return;
        }
        if self.selected.is_none() {
            self.selected = Some(paths[0].clone());
        }
        if self.selection_anchor.is_none() {
            self.selection_anchor = self.selected.clone();
        }
        self.selected_paths = paths.into_iter().collect();
        self.map_selection = map_model::MapSelection::Repos;
        self.sync_selection_to_table(cx);
        self.probe_selected_dirty(cx);
        cx.notify();
    }

    pub fn handle_tile_click(
        &mut self,
        path: PathBuf,
        ctrl: bool,
        shift: bool,
        cx: &mut Context<Self>,
    ) {
        let order = self.map_visible_order.clone();
        let clicked_id = libpath::identity(&path);
        let clicked_idx = order
            .iter()
            .position(|p| libpath::identity(p) == clicked_id);
        if shift && let Some(row_ix) = clicked_idx {
            let anchor_idx = self
                .selection_anchor
                .as_ref()
                .or(self.selected.as_ref())
                .and_then(|anchor| {
                    let aid = libpath::identity(anchor);
                    order.iter().position(|p| libpath::identity(p) == aid)
                })
                .unwrap_or(row_ix);
            let (lo, hi) = if anchor_idx <= row_ix {
                (anchor_idx, row_ix)
            } else {
                (row_ix, anchor_idx)
            };
            if !ctrl {
                self.selected_paths.clear();
            }
            for p in &order[lo..=hi] {
                self.selected_paths.insert(p.clone());
            }
            if self.selection_anchor.is_none() {
                self.selection_anchor = Some(order[anchor_idx].clone());
            }
            self.selected = Some(path);
            self.map_selection = map_model::MapSelection::Repos;
            self.map_focus_index = Some(row_ix);
        } else if ctrl {
            if self
                .selected_paths
                .iter()
                .any(|p| libpath::identity(p) == clicked_id)
            {
                self.selected_paths
                    .retain(|p| libpath::identity(p) != clicked_id);
                if self
                    .selected
                    .as_ref()
                    .is_some_and(|s| libpath::identity(s) == clicked_id)
                {
                    self.selected = self.selected_paths.iter().next().cloned();
                }
            } else {
                self.selected_paths.insert(path.clone());
                self.selected = Some(path.clone());
            }
            self.selection_anchor = Some(path);
            self.map_selection = if self.selected_paths.is_empty() {
                map_model::MapSelection::None
            } else {
                map_model::MapSelection::Repos
            };
            self.map_focus_index = clicked_idx;
        } else {
            // Single-clicking the already-selected sole tile toggles selection off (SPEC §9).
            let already_sole = matches!(self.map_selection, map_model::MapSelection::Repos)
                && self.selected_paths.len() == 1
                && self
                    .selected_paths
                    .iter()
                    .any(|p| libpath::identity(p) == clicked_id);
            if already_sole {
                self.clear_selection(cx);
                return;
            }
            self.selected = Some(path.clone());
            self.selected_paths.clear();
            self.selected_paths.insert(path.clone());
            self.selection_anchor = Some(path);
            self.map_selection = map_model::MapSelection::Repos;
            self.map_focus_index = clicked_idx;
        }
        self.sync_selection_to_table(cx);
        self.probe_selected_dirty(cx);
        cx.notify();
    }

    pub fn handle_map_key(
        &mut self,
        key: &str,
        cols: usize,
        ctrl: bool,
        shift: bool,
        _w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let len = self.map_visible_order.len();
        if len == 0 {
            return;
        }
        let cols = cols.max(1);
        let cur = self.map_focus_index.unwrap_or(0).min(len - 1);
        let next = match key {
            "left" => cur.saturating_sub(1),
            "right" => (cur + 1).min(len - 1),
            "up" => cur.saturating_sub(cols),
            "down" => (cur + cols).min(len - 1),
            "home" => 0,
            "end" => len - 1,
            "enter" | "space" => {
                let path = self.map_visible_order[cur].clone();
                self.handle_tile_click(path, ctrl, shift, cx);
                return;
            }
            _ => return,
        };
        self.map_focus_index = Some(next);
        let path = self.map_visible_order[next].clone();
        if shift {
            self.handle_tile_click(path, false, true, cx);
        } else {
            self.selected = Some(path.clone());
            self.selected_paths.clear();
            self.selected_paths.insert(path.clone());
            self.selection_anchor = Some(path);
            self.map_selection = map_model::MapSelection::Repos;
            self.sync_selection_to_table(cx);
            self.probe_selected_dirty(cx);
            cx.notify();
        }
    }

    pub fn handle_row_click(
        &mut self,
        row_ix: usize,
        ctrl: bool,
        shift: bool,
        cx: &mut Context<Self>,
    ) {
        let rows: Vec<PathBuf> = self
            .table
            .read(cx)
            .delegate()
            .rows
            .iter()
            .map(|r| r.repo.path.clone())
            .collect();
        let Some(clicked) = rows.get(row_ix).cloned() else {
            return;
        };
        if shift {
            let anchor_idx = self
                .selection_anchor
                .as_ref()
                .or(self.selected.as_ref())
                .and_then(|anchor| {
                    let aid = libpath::identity(anchor);
                    rows.iter().position(|p| libpath::identity(p) == aid)
                })
                .unwrap_or(row_ix);
            let (lo, hi) = if anchor_idx <= row_ix {
                (anchor_idx, row_ix)
            } else {
                (row_ix, anchor_idx)
            };
            if !ctrl {
                self.selected_paths.clear();
            }
            for p in &rows[lo..=hi] {
                self.selected_paths.insert(p.clone());
            }
            if self.selection_anchor.is_none() {
                self.selection_anchor = Some(rows[anchor_idx].clone());
            }
            self.selected = Some(clicked);
            self.map_selection = map_model::MapSelection::Repos;
        } else if ctrl {
            let cid = libpath::identity(&clicked);
            if self
                .selected_paths
                .iter()
                .any(|p| libpath::identity(p) == cid)
            {
                self.selected_paths.retain(|p| libpath::identity(p) != cid);
                if self
                    .selected
                    .as_ref()
                    .is_some_and(|s| libpath::identity(s) == cid)
                {
                    self.selected = self.selected_paths.iter().next().cloned();
                }
            } else {
                self.selected_paths.insert(clicked.clone());
                self.selected = Some(clicked.clone());
            }
            self.selection_anchor = Some(clicked);
            self.map_selection = if self.selected_paths.is_empty() {
                map_model::MapSelection::None
            } else {
                map_model::MapSelection::Repos
            };
        } else {
            self.selected = Some(clicked.clone());
            self.selected_paths.clear();
            self.selected_paths.insert(clicked.clone());
            self.selection_anchor = Some(clicked);
            self.map_selection = map_model::MapSelection::Repos;
        }
        self.sync_selection_to_table(cx);
        self.probe_selected_dirty(cx);
        cx.notify();
    }

    pub fn reveal_repo(&mut self, path: PathBuf, w: &mut Window, cx: &mut Context<Self>) {
        let pid = libpath::identity(&path);
        let excluded = self.is_repo_excluded(&path);
        if excluded {
            self.category = None;
            self.filter = Filter::Excluded;
            self.search.update(cx, |i, cx| i.set_value("", w, cx));
            self.refresh_rows(cx);
            self.select_single(path, cx);
            let pos = self
                .table
                .read(cx)
                .delegate()
                .rows
                .iter()
                .position(|r| libpath::identity(&r.repo.path) == pid);
            if let Some(ix) = pos {
                self.table.update(cx, |t, cx| t.scroll_to_row(ix, cx));
            }
            return;
        }
        if self.filter != Filter::All {
            self.filter = Filter::All;
        }
        let repo_cat = self.loaded.as_ref().and_then(|d| {
            d.inventory
                .repos
                .iter()
                .find(|r| libpath::identity(&r.path) == pid)
                .map(|r| r.category.to_lowercase())
        });
        if !self.search.read(cx).value().is_empty() {
            let visible_now = self
                .map_visible_order
                .iter()
                .any(|p| libpath::identity(p) == pid);
            if !visible_now {
                self.search.update(cx, |i, cx| i.set_value("", w, cx));
            }
        }
        if self.map_view == map_model::MapView::Changed
            && let Some(cat) = repo_cat
        {
            self.map_expanded.insert(cat);
        }
        self.refresh_rows(cx);
        self.select_single(path, cx);
    }

    fn sync_selection_to_table(&mut self, cx: &mut Context<Self>) {
        let sel = self.selected.clone();
        let multi = self.selected_paths.clone();
        self.table.update(cx, |table, cx| {
            let d = table.delegate_mut();
            d.selected_path = sel.clone();
            d.selected_paths = multi;
            let pos = sel.as_ref().and_then(|p| {
                let id = libpath::identity(p);
                d.rows
                    .iter()
                    .position(|r| libpath::identity(&r.repo.path) == id)
            });
            if table.selected_row() != pos {
                table.delegate_mut().suppressed_select_events += 1;
                if let Some(ix) = pos {
                    table.set_selected_row(ix, cx);
                } else {
                    table.clear_selection(cx);
                }
            }
            cx.notify();
        });
    }

    pub fn selected_repos(&self) -> Vec<Repository> {
        let Some(data) = &self.loaded else {
            return vec![];
        };
        let ids: BTreeSet<String> = self
            .selected_paths
            .iter()
            .map(|p| libpath::identity(p))
            .collect();
        if ids.is_empty() {
            return self.selected_repo().cloned().into_iter().collect();
        }
        data.inventory
            .repos
            .iter()
            .chain(data.inventory.excluded_repos.iter())
            .filter(|r| ids.contains(&libpath::identity(&r.path)))
            .cloned()
            .collect()
    }

    pub fn is_repo_excluded(&self, path: &Path) -> bool {
        let pid = libpath::identity(path);
        self.loaded.as_ref().is_some_and(|d| {
            d.inventory
                .excluded_repos
                .iter()
                .any(|r| libpath::identity(&r.path) == pid)
        })
    }

    pub fn excluded_rule_for(&self, path: &Path) -> Option<String> {
        let data = self.loaded.as_ref()?;
        mygitpuller_core::inventory::matching_exclusion(
            &data.inventory.root,
            path,
            &data.config.excluded_paths,
        )
        .map(str::to_owned)
    }

    pub fn refresh_rows(&mut self, cx: &mut Context<Self>) {
        self.populate_table_rows(false, cx);
    }

    pub fn refresh_rows_and_headers(&mut self, cx: &mut Context<Self>) {
        self.populate_table_rows(true, cx);
    }

    fn sync_table_busy(&mut self, cx: &mut Context<Self>) {
        let busy = self.is_visual_busy();
        self.table.update(cx, |table, cx| {
            table.delegate_mut().busy = busy;
            cx.notify();
        });
    }

    pub fn selected_repo(&self) -> Option<&Repository> {
        let p = self.selected.as_ref()?;
        let pid = libpath::identity(p);
        let inv = &self.loaded.as_ref()?.inventory;
        inv.repos
            .iter()
            .chain(inv.excluded_repos.iter())
            .find(|r| libpath::identity(&r.path) == pid)
    }

    pub fn selected_result(&self) -> Option<&RepoResult> {
        let p = self.selected.as_ref()?;
        let pid = libpath::identity(p);
        self.loaded
            .as_ref()?
            .history
            .iter()
            .find(|r| libpath::identity(&r.repo.path) == pid)
    }
}
