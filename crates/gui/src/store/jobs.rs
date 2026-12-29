use super::*;
use crate::watcher::{InventoryWatcher, MutationGuard};
use anyhow::anyhow;
use async_channel::Sender;
use mygitpuller_core::{
    config,
    inventory::ScanOptions,
    path as libpath,
    redact::redact,
    report::Format,
    runner::{self, Progress, RunOptions},
    submodule_auth::{self, ProbeStatus, SubmoduleProbeReport, SubmoduleSshEntry},
    sync::{CleanPolicy, Selection},
};
use std::time::Instant;
pub struct Loaded {
    pub config: LibraryConfig,
    pub inventory: Inventory,
    pub history: Vec<RepoResult>,
    pub reports: Vec<PathBuf>,
}

impl Loaded {
    fn read(
        root: &Path,
        compute_ahead_behind: bool,
        scan_workers: usize,
        emit_cache: bool,
        use_stamps: bool,
        cancel: &Cancellation,
        tx: &Sender<UiProgress>,
    ) -> anyhow::Result<Self> {
        let config = LibraryConfig::load(root)?;
        let cached_entry = if emit_cache || use_stamps {
            Inventory::load_cache_entry(&config.library_root, &config.excluded_paths)
        } else {
            None
        };
        if emit_cache && let Some(entry) = &cached_entry {
            let mut cached = entry.inventory.clone();
            let history = report::state_history(&cached.root, &cached.repos).unwrap_or_else(|e| {
                cached.warnings.push(e.to_string());
                Vec::new()
            });
            let reports = crate::reports::history(&cached.root).unwrap_or_default();
            let _ = tx.try_send(UiProgress::Cached(Box::new(Self {
                config: config.clone(),
                inventory: cached,
                history,
                reports,
            })));
        }
        let fresh = Inventory::scan_with_cache(
            &config.library_root,
            &config.excluded_paths,
            ScanOptions {
                details: true,
                compute_dirty: false,
                compute_ahead_behind,
                workers: scan_workers.clamp(1, 64),
                include_excluded: true,
            },
            use_stamps.then_some(cached_entry.as_ref()).flatten(),
            cancel,
            &|p| {
                let _ = tx.try_send(UiProgress::Scan(p));
            },
        )?;
        let _ = fresh.save_cache(&config.excluded_paths);
        let mut inventory = fresh.inventory;
        let history =
            report::state_history(&inventory.root, &inventory.repos).unwrap_or_else(|e| {
                inventory.warnings.push(e.to_string());
                Vec::new()
            });
        let reports = crate::reports::history(&inventory.root)?;
        Ok(Self {
            config,
            inventory,
            history,
            reports,
        })
    }

    fn refresh_subset(
        root: &Path,
        existing: &Inventory,
        targets: &[PathBuf],
        compute_ahead_behind: bool,
        scan_workers: usize,
        cancel: &Cancellation,
    ) -> anyhow::Result<Self> {
        let config = LibraryConfig::load(root)?;
        let existing_stamps =
            Inventory::load_cache_entry(&config.library_root, &config.excluded_paths)
                .map(|c| c.stamps)
                .unwrap_or_default();
        let fresh = Inventory::refresh_paths_with_stamps(
            existing,
            targets,
            ScanOptions {
                details: true,
                compute_dirty: false,
                compute_ahead_behind,
                workers: scan_workers.clamp(1, 64),
                include_excluded: true,
            },
            existing_stamps,
            cancel,
        )?;
        let _ = fresh.save_cache(&config.excluded_paths);
        let mut inventory = fresh.inventory;
        let history =
            report::state_history(&inventory.root, &inventory.repos).unwrap_or_else(|e| {
                inventory.warnings.push(e.to_string());
                Vec::new()
            });
        let reports = crate::reports::history(&inventory.root)?;
        Ok(Self {
            config,
            inventory,
            history,
            reports,
        })
    }
}

#[allow(clippy::large_enum_variant)]
pub enum Outcome {
    Loaded(Box<Loaded>),
    ExclusionsUpdated {
        loaded: Box<Loaded>,
        banner: String,
    },
    ReposRemoved {
        loaded: Option<Box<Loaded>>,
        banner: Option<String>,
        error: Option<(String, Option<PathBuf>)>,
    },
    SubmoduleProbed {
        report: Box<SubmoduleProbeReport>,
        failed_submodule: bool,
    },
    SubmodulesSwitched {
        repo_path: PathBuf,
        count: usize,
        auto_sync: bool,
    },
    Run(report::Report),
    Changed,
    /// Archive restores run independently; one failure does not stop the rest.
    Restored {
        done: usize,
        failed: Vec<(String, String)>,
        canceled: bool,
        loaded: Option<Box<Loaded>>,
    },
    Purged {
        done: usize,
        failed: Vec<(String, String)>,
        canceled: bool,
        config: Box<LibraryConfig>,
    },
    ConfigUpdated(Box<LibraryConfig>),
    Info(String),
    Settings {
        settings: AppSettings,
        config: Option<Box<LibraryConfig>>,
        needs_rescan: bool,
    },
}

impl AppStore {
    fn apply_loaded(
        &mut self,
        data: Loaded,
        start_watcher: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let root = data.inventory.root.clone();
        let changed = self
            .root
            .as_ref()
            .is_none_or(|cur| libpath::identity(cur) != libpath::identity(&root));
        if changed {
            tracing::info!(
                root = %root.display(),
                repos = data.inventory.repos.len(),
                excluded = data.inventory.excluded_repos.len(),
                "library root switched"
            );
            self.cancel_dirty_probe();
            self.clear_banners();
            self.notices.clear();
            self.last_run_summary = None;
            self.last_run_meta = None;
            self.recent_reports.clear();
            self.last_kept_hashes.clear();
            self.pending_kept_dialog = None;
            self.map_expanded.clear();
            self.map_selection = map_model::MapSelection::None;
            self.map_visible_order.clear();
            self.map_focus_index = None;
            self.selected = None;
            self.selected_paths.clear();
            self.selection_anchor = None;
            self.checked.clear();
            self.category = None;
            self.settings.select(&root);
            self.persist_window(w, cx);
        }
        self.notices.retain(|n| n.source != NoticeSource::Inventory);
        self.notices.extend(inventory_notices(
            self.locale,
            &root,
            &data.inventory.warnings,
        ));
        self.root = Some(root.clone());
        self.checked.retain(|p| {
            let pid = libpath::identity(p);
            data.history
                .iter()
                .any(|r| libpath::identity(&r.repo.path) == pid && r.diagnostic.retryable())
        });
        if let Some(sel) = &self.selected {
            let sid = libpath::identity(sel);
            if !data
                .inventory
                .repos
                .iter()
                .chain(data.inventory.excluded_repos.iter())
                .any(|r| libpath::identity(&r.path) == sid)
            {
                self.selected = None;
            }
        }
        let report_paths = data.reports.clone();
        self.loaded = Some(data);
        self.refresh_rows(cx);
        self.probe_selected_dirty(cx);
        self.load_run_meta_and_reports(root.clone(), report_paths, w, cx);
        let need_watch = self
            .watcher_root
            .as_ref()
            .is_none_or(|cur| libpath::identity(cur) != libpath::identity(&root));
        if start_watcher && (need_watch || self.watcher.is_none()) {
            self.watch(&root, w, cx);
        }
    }

    pub(crate) fn cancel_dirty_probe(&mut self) {
        if let Some(t) = self.dirty_probe_token.take() {
            t.cancel();
        }
        self.dirty_probe_path = None;
        self.dirty_probe_seq = self.dirty_probe_seq.wrapping_add(1);
    }

    /// Probes working-tree cleanliness (`dirty`) on demand for the single currently
    /// selected repository without occupying `BusyGate` or blocking other actions.
    pub(crate) fn probe_selected_dirty(&mut self, cx: &mut Context<Self>) {
        if self.selected_paths.len() > 1 {
            self.cancel_dirty_probe();
            return;
        }
        let Some(repo) = self.selected_repo() else {
            self.cancel_dirty_probe();
            return;
        };
        let target = repo.path.clone();
        let target_id = libpath::identity(&target);
        if repo.dirty.is_some() {
            if self
                .dirty_probe_path
                .as_ref()
                .is_some_and(|p| libpath::identity(p) != target_id)
            {
                self.cancel_dirty_probe();
            }
            return;
        }
        if self
            .dirty_probe_path
            .as_ref()
            .is_some_and(|p| libpath::identity(p) == target_id)
        {
            return;
        }
        let Some(root) = self.root.clone() else {
            return;
        };
        self.cancel_dirty_probe();
        let Ok(token) = Cancellation::new() else {
            return;
        };
        let seq = self.dirty_probe_seq;
        self.dirty_probe_path = Some(target.clone());
        self.dirty_probe_token = Some(token.clone());
        let bg_target = target.clone();
        let task = cx.background_spawn(async move {
            Inventory::inspect_worktree_dirty(&root, &bg_target, &token)
        });
        cx.spawn(
            async move |view: gpui_kit::WeakEntity<Self>, cx: &mut gpui_kit::AsyncApp| {
                let result = task.await;
                let _ = view.update(cx, |s, cx| {
                    if s.dirty_probe_seq == seq {
                        s.dirty_probe_path = None;
                        s.dirty_probe_token = None;
                    }
                    match result {
                        Ok(dirty) => {
                            if let Some(data) = &mut s.loaded
                                && let Some(repo) = data
                                    .inventory
                                    .repos
                                    .iter_mut()
                                    .chain(data.inventory.excluded_repos.iter_mut())
                                    .find(|r| libpath::identity(&r.path) == target_id)
                            {
                                repo.dirty = Some(dirty);
                            }
                            cx.notify();
                        }
                        Err(e) => {
                            tracing::debug!(
                                repo = %target.display(),
                                error = %e,
                                "on-demand worktree dirty probe skipped"
                            );
                            cx.notify();
                        }
                    }
                });
            },
        )
        .detach();
    }

    /// Updates both `history` and live `inventory.repos` metadata (`branch`, `head`,
    /// `upstream`, `ahead`/`behind`, `dirty`) as soon as each repository finishes syncing.
    /// Returns `true` if the currently selected repository should re-probe `dirty`.
    pub(crate) fn upsert_live_result(&mut self, result: RepoResult) -> bool {
        let rid = libpath::identity(&result.repo.path);
        let is_selected = self
            .selected
            .as_ref()
            .is_some_and(|p| libpath::identity(p) == rid);
        let mut reprobe_selected = false;
        if !result.diagnostic.retryable() {
            self.checked.retain(|p| libpath::identity(p) != rid);
        }
        if let Some(data) = &mut self.loaded {
            if let Some(inv_repo) = data
                .inventory
                .repos
                .iter_mut()
                .find(|r| libpath::identity(&r.path) == rid)
            {
                if result.repo.head.is_some() || result.repo.branch.is_some() {
                    inv_repo.branch = result.repo.branch.clone();
                    inv_repo.head = result.repo.head.clone();
                    inv_repo.upstream = result.repo.upstream.clone();
                    inv_repo.ahead = result.repo.ahead;
                    inv_repo.behind = result.repo.behind;
                    if result.repo.remote_url.is_some() {
                        inv_repo.remote_url = result.repo.remote_url.clone();
                    }
                }
                let clean_mirror = result.error.is_none()
                    && result.kept.is_none()
                    && data.config.default_options.sync_mode() == SyncMode::ForceMirror
                    && data.config.default_options.clean_untracked;
                inv_repo.dirty = if clean_mirror { Some(false) } else { None };
                if is_selected && inv_repo.dirty.is_none() {
                    reprobe_selected = true;
                }
            }
            if let Some(slot) = data
                .history
                .iter_mut()
                .find(|h| libpath::identity(&h.repo.path) == rid)
            {
                *slot = result;
            } else {
                data.history.push(result);
            }
        }
        reprobe_selected
    }

    pub fn scan(&mut self, root: PathBuf, w: &mut Window, cx: &mut Context<Self>) {
        self.scan_with_cache_mode(root, false, w, cx);
    }

    fn scan_with_cache_mode(
        &mut self,
        root: PathBuf,
        reuse_stamps_on_same_root: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let same_root = self
            .root
            .as_ref()
            .is_some_and(|cur| libpath::identity(cur) == libpath::identity(&root));
        if self.busy != BusyGate::Idle {
            if same_root {
                self.pending_scan = true;
            } else {
                self.pending_root = Some(root);
            }
            return;
        }
        if !same_root {
            self.scanning_root = Some(root.clone());
        }
        let compute_ahead_behind = self.settings.show_ahead_behind.unwrap_or(false);
        let scan_workers = self.settings.effective_scan_workers_for(Some(&root));
        let emit_cache = !same_root;
        let use_stamps = !same_root || reuse_stamps_on_same_root;
        let _ = self.work(
            if !same_root {
                BusyGate::SwitchingRoot
            } else {
                BusyGate::Scanning
            },
            None,
            w,
            cx,
            move |c, tx| {
                Ok(Outcome::Loaded(Box::new(Loaded::read(
                    &root,
                    compute_ahead_behind,
                    scan_workers,
                    emit_cache,
                    use_stamps,
                    c,
                    tx,
                )?)))
            },
        );
    }

    pub fn refresh_subset(
        &mut self,
        targets: Vec<PathBuf>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if targets.is_empty() {
            return;
        }
        if self.busy != BusyGate::Idle {
            self.pending_refresh.extend(targets);
            return;
        }
        let Some(root) = self.root.clone() else {
            return;
        };
        let Some(existing) = self.loaded.as_ref().map(|d| d.inventory.clone()) else {
            self.scan(root, w, cx);
            return;
        };
        let compute_ahead_behind = self.settings.show_ahead_behind.unwrap_or(false);
        let scan_workers = self.settings.effective_scan_workers_for(Some(&root));
        let _ = self.work(BusyGate::Scanning, None, w, cx, move |c, _| {
            Ok(Outcome::Loaded(Box::new(Loaded::refresh_subset(
                &root,
                &existing,
                &targets,
                compute_ahead_behind,
                scan_workers,
                c,
            )?)))
        });
    }

    fn handle_watcher_paths(
        &mut self,
        root: &Path,
        paths: Vec<PathBuf>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let Some(data) = &self.loaded else {
            self.scan(root.to_owned(), w, cx);
            return;
        };
        let repo_ids: Vec<(String, PathBuf)> = data
            .inventory
            .repos
            .iter()
            .chain(data.inventory.excluded_repos.iter())
            .map(|r| (libpath::identity(&r.path), r.path.clone()))
            .collect();
        let mut matched = Vec::new();
        let mut unknown = Vec::new();
        for changed in &paths {
            let cid = libpath::identity(changed);
            if let Some((_, repo_path)) = repo_ids
                .iter()
                .find(|(rid, _)| cid == *rid || cid.starts_with(&format!("{rid}/")))
            {
                matched.push(repo_path.clone());
            } else {
                unknown.push(changed);
            }
        }
        if unknown.is_empty() && !matched.is_empty() {
            self.refresh_subset(matched, w, cx);
        } else {
            let sample: Vec<String> = unknown
                .iter()
                .take(5)
                .map(|p| {
                    libpath::strip_identity_prefix(p, root)
                        .map(|r| r.display().to_string())
                        .unwrap_or_else(|| p.display().to_string())
                })
                .collect();
            tracing::info!(
                unknown_count = unknown.len(),
                sample = %sample.join(", "),
                "filesystem watcher triggering library rescan"
            );
            self.scan_with_cache_mode(root.to_owned(), true, w, cx);
        }
    }

    fn watch(&mut self, root: &Path, w: &mut Window, cx: &mut Context<Self>) {
        match InventoryWatcher::new(root) {
            Ok((watch, rx)) => {
                self.watcher = Some(watch);
                self.watcher_root = Some(root.to_owned());
                let root_id = libpath::identity(root);
                let root = root.to_owned();
                cx.spawn_in(w, async move |view, cx| {
                    while let Ok(first) = rx.recv().await {
                        let mut paths = Vec::new();
                        let mut error = None;
                        match first {
                            Ok(p) => paths.extend(p),
                            Err(e) => error = Some(e),
                        }
                        while let Ok(next) = rx.try_recv() {
                            match next {
                                Ok(p) => paths.extend(p),
                                Err(e) => error = Some(e),
                            }
                        }
                        if view
                            .update_in(cx, |s, w, cx| {
                                if s.root
                                    .as_ref()
                                    .is_none_or(|r| libpath::identity(r) != root_id)
                                {
                                    return;
                                }
                                if let Some(e) = error {
                                    s.show_error(e);
                                    s.scan(root.clone(), w, cx);
                                } else {
                                    s.handle_watcher_paths(&root, paths, w, cx);
                                }
                            })
                            .is_err()
                        {
                            break;
                        }
                    }
                })
                .detach();
            }
            Err(e) => {
                tracing::error!(root = %root.display(), error = %e, "failed to start inventory watcher");
                self.watcher = None;
                self.watcher_root = None;
                self.show_error(format!("Watcher: {e:#}"));
            }
        }
    }

    pub fn work(
        &mut self,
        kind: BusyGate,
        guard: Option<MutationGuard>,
        w: &mut Window,
        cx: &mut Context<Self>,
        job: impl FnOnce(&Cancellation, &Sender<UiProgress>) -> anyhow::Result<Outcome> + Send + 'static,
    ) -> anyhow::Result<()> {
        self.work_with_options(kind, guard, false, w, cx, job)
    }

    pub fn work_with_options(
        &mut self,
        kind: BusyGate,
        guard: Option<MutationGuard>,
        force_immediate_visual: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
        job: impl FnOnce(&Cancellation, &Sender<UiProgress>) -> anyhow::Result<Outcome> + Send + 'static,
    ) -> anyhow::Result<()> {
        if self.busy != BusyGate::Idle {
            anyhow::bail!("{}", self.locale.text(Text::BusyTryAgain));
        }
        let token = Cancellation::new()?;
        self.busy = kind;
        self.canceling = false;
        self.busy_seq = self.busy_seq.wrapping_add(1);
        let seq = self.busy_seq;
        let immediate_visual = force_immediate_visual
            || self.loaded.is_none()
            || matches!(
                kind,
                BusyGate::Syncing | BusyGate::Retrying | BusyGate::SwitchingRoot
            );
        self.busy_visible = immediate_visual;
        self.token = Some(token.clone());
        self.progress = ProgressState::default();
        self.run_started = Some(Instant::now());
        if immediate_visual {
            self.progress.run_started_at = Some(Instant::now());
            self.sync_table_busy(cx);
            cx.notify();
        } else {
            cx.spawn(
                async move |view: gpui_kit::WeakEntity<Self>, cx: &mut gpui_kit::AsyncApp| {
                    cx.background_executor()
                        .timer(std::time::Duration::from_millis(200))
                        .await;
                    let _ = view.update(cx, |s, cx| {
                        if s.busy_seq == seq && s.busy != BusyGate::Idle && !s.busy_visible {
                            s.busy_visible = true;
                            s.progress.run_started_at.get_or_insert_with(Instant::now);
                            s.sync_table_busy(cx);
                            cx.notify();
                        }
                    });
                },
            )
            .detach();
        }
        // Universal 1-second elapsed timer for all active background operations.
        cx.spawn(
            async move |view: gpui_kit::WeakEntity<Self>, cx: &mut gpui_kit::AsyncApp| {
                loop {
                    cx.background_executor()
                        .timer(std::time::Duration::from_secs(1))
                        .await;
                    let keep_going = view
                        .update(cx, |s, cx| {
                            if s.busy_seq == seq && s.busy != BusyGate::Idle {
                                cx.notify();
                                true
                            } else {
                                false
                            }
                        })
                        .unwrap_or(false);
                    if !keep_going {
                        break;
                    }
                }
            },
        )
        .detach();
        let panicked_msg = self.locale.text(Text::BackgroundPanicked);
        let (tx, rx) = async_channel::unbounded();
        let task = cx.background_spawn(async move {
            let _guard = guard;
            std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| job(&token, &tx))).map_err(
                |payload| {
                    mygitpuller_core::logging::log_panic_payload(&format!("{kind:?}"), &*payload);
                    anyhow!("{panicked_msg}")
                },
            )?
        });
        cx.spawn_in(w, async move |view, cx| {
            while let Ok(event) = rx.recv().await {
                // Coalesce bursts so a fast scan does not re-render once per repository.
                let mut batch = vec![event];
                while let Ok(more) = rx.try_recv() {
                    batch.push(more);
                }
                let _ = view.update_in(cx, |s, w, cx| {
                    let mut rows_dirty = false;
                    let mut reprobe_selected = false;
                    for event in batch {
                        s.progress.apply(&event);
                        match event {
                            UiProgress::Cached(data) => {
                                s.apply_loaded(*data, false, w, cx);
                            }
                            UiProgress::Run(Progress::Started { .. } | Progress::Step { .. }) => {
                                rows_dirty = true;
                            }
                            UiProgress::Run(Progress::Completed { result, .. }) => {
                                reprobe_selected |= s.upsert_live_result(*result);
                                rows_dirty = true;
                            }
                            _ => (),
                        }
                    }
                    if rows_dirty {
                        s.refresh_rows(cx);
                    } else if s.is_visual_busy() {
                        cx.notify();
                    }
                    if reprobe_selected {
                        s.probe_selected_dirty(cx);
                    }
                });
            }
            let outcome = task.await;
            let _ = view.update_in(cx, |s, w, cx| {
                let was_visual = s.is_visual_busy();
                s.busy = BusyGate::Idle;
                s.busy_visible = false;
                s.canceling = false;
                s.busy_seq = s.busy_seq.wrapping_add(1);
                s.token = None;
                s.scanning_root = None;
                s.progress = ProgressState::default();
                let elapsed = s.run_started.take().map_or(0, |t| t.elapsed().as_secs());
                if was_visual {
                    s.sync_table_busy(cx);
                }
                if s.close_after {
                    s.persist_window_sync(w);
                    w.remove_window();
                    return;
                }
                match outcome {
                    Err(e) => {
                        let msg = redact(&format!("{e:#}"));
                        tracing::error!(?kind, error = %msg, "background task failed");
                        s.show_error(&msg);
                        s.notices.push(Notice {
                            level: NoticeLevel::Error,
                            source: NoticeSource::Run,
                            title: s.locale.text(Text::OperationFailedTitle).into(),
                            detail: msg,
                            links: Vec::new(),
                        });
                        s.pending_scan |= matches!(
                            kind,
                            BusyGate::Managing | BusyGate::Syncing | BusyGate::Retrying
                        );
                    }
                    Ok(Outcome::Info(text)) => {
                        s.show_info(text);
                    }
                    Ok(Outcome::Loaded(data)) => {
                        s.apply_loaded(*data, true, w, cx);
                    }
                    Ok(Outcome::ExclusionsUpdated { loaded, banner }) => {
                        s.last_run_summary = None;
                        s.notices.retain(|n| n.source != NoticeSource::Run);
                        s.apply_loaded(*loaded, false, w, cx);
                        s.show_info(banner);
                    }
                    Ok(Outcome::ReposRemoved {
                        loaded,
                        banner,
                        error,
                    }) => {
                        if let Some(data) = loaded {
                            s.last_run_summary = None;
                            s.apply_loaded(*data, false, w, cx);
                        }
                        if let Some((err, failed_path)) = error {
                            tracing::error!(
                                path = ?failed_path,
                                error = %err,
                                "repository removal failed"
                            );
                            s.show_error(&err);
                            let links = failed_path
                                .map(|path| {
                                    let label = path
                                        .file_name()
                                        .map(|n| n.to_string_lossy().into_owned())
                                        .unwrap_or_else(|| path.display().to_string());
                                    vec![NoticeLink { label, path }]
                                })
                                .unwrap_or_default();
                            s.notices.push(Notice {
                                level: NoticeLevel::Error,
                                source: NoticeSource::Run,
                                title: s.locale.text(Text::RemoveFailedTitle).into(),
                                detail: err,
                                links,
                            });
                        } else if let Some(msg) = banner {
                            s.show_info(msg);
                        }
                    }
                    Ok(Outcome::ConfigUpdated(cfg)) => {
                        if let Some(d) = &mut s.loaded {
                            d.config = *cfg;
                        }
                    }
                    Ok(Outcome::SubmoduleProbed {
                        report,
                        failed_submodule,
                    }) => {
                        if report.entries.is_empty() {
                            s.show_info(s.locale.text(if failed_submodule {
                                Text::NoSshSubmodulesNonSshHint
                            } else {
                                Text::NoSshSubmodulesFound
                            }));
                        } else if report
                            .entries
                            .iter()
                            .all(|e| e.status == ProbeStatus::Public)
                        {
                            s.apply_submodules_https(report.repo_path, report.entries, true, w, cx);
                        } else {
                            s.submodule_auth_dialog(*report, w, cx);
                        }
                    }
                    Ok(Outcome::SubmodulesSwitched {
                        repo_path,
                        count,
                        auto_sync,
                    }) => {
                        s.show_info(if auto_sync {
                            s.locale.submodules_switched_https_notice(count)
                        } else {
                            s.locale.submodules_switched_https_only_notice(count)
                        });
                        if auto_sync {
                            let mut sel = Selection::default();
                            sel.repositories.insert(repo_path.display().to_string());
                            if let Err(e) = s.sync(sel, false, false, w, cx) {
                                s.show_error(&e);
                            }
                        }
                    }
                    Ok(Outcome::Run(r)) => {
                        s.sync_banner = if r.was_canceled {
                            Some(Banner {
                                text: s.locale.text(Text::CanceledNotice).into(),
                                error: false,
                            })
                        } else if let Some((name, error)) = r
                            .results
                            .iter()
                            .find_map(|x| Some((&x.repo.name, x.error.as_ref()?)))
                        {
                            let failed = r.results.iter().filter(|x| x.error.is_some()).count();
                            Some(Banner {
                                text: s.locale.sync_failed(name, error, failed),
                                error: true,
                            })
                        } else if r.dry_run {
                            // The full plan goes to the notification list; the banner stays short.
                            s.notices.retain(|n| n.source != NoticeSource::Run);
                            s.notices.push(Notice {
                                level: NoticeLevel::Info,
                                source: NoticeSource::Run,
                                title: s.locale.text(Text::DryRunCompleted).into(),
                                detail: r
                                    .results
                                    .iter()
                                    .map(|r| format!("{}: {}", r.repo.name, r.messages.join(", ")))
                                    .collect::<Vec<_>>()
                                    .join("\n"),
                                links: Vec::new(),
                            });
                            Some(Banner {
                                text: format!(
                                    "{} · {}",
                                    s.locale.text(Text::DryRunCompleted),
                                    s.locale.text(Text::Notifications)
                                ),
                                error: false,
                            })
                        } else {
                            None
                        };
                        if !r.dry_run {
                            let failed = r.results.iter().filter(|x| x.error.is_some()).count();
                            let succeeded = r.results.len() - failed;
                            let updated = r
                                .results
                                .iter()
                                .filter(|x| x.error.is_none() && x.new_commits_count() > 0)
                                .count();
                            let summary = s.locale.run_summary(
                                r.total,
                                succeeded,
                                updated,
                                failed,
                                r.was_canceled,
                            );
                            let when = chrono::Local::now().format("%H:%M").to_string();
                            s.last_run_summary =
                                Some(s.locale.last_run(&when, &summary, Some(elapsed)));
                            s.notices.retain(|n| n.source != NoticeSource::Run);
                            if failed > 0 {
                                let links: Vec<NoticeLink> = r
                                    .results
                                    .iter()
                                    .filter(|x| x.error.is_some())
                                    .map(|x| NoticeLink {
                                        label: format!(
                                            "{}: {}",
                                            x.repo.name,
                                            s.locale.diagnostic(x.diagnostic).title
                                        ),
                                        path: x.repo.path.clone(),
                                    })
                                    .collect();
                                let detail = links
                                    .iter()
                                    .map(|l| l.label.as_str())
                                    .collect::<Vec<_>>()
                                    .join("\n");
                                s.notices.push(Notice {
                                    level: NoticeLevel::Error,
                                    source: NoticeSource::Run,
                                    title: summary,
                                    detail,
                                    links,
                                });
                            }
                            let mut reprobe_selected = false;
                            let mut touched = Vec::with_capacity(r.results.len());
                            let mut kept_paths = Vec::new();
                            let mut next_kept = s.last_kept_hashes.clone();
                            let mut kept_changed = false;
                            for res in &r.results {
                                let id = libpath::identity(&res.repo.path);
                                if let Some(kept) = &res.kept {
                                    if s.last_kept_hashes.get(&id) != Some(&kept.hash) {
                                        kept_changed = true;
                                    }
                                    next_kept.insert(id, kept.hash.clone());
                                    kept_paths.push(res.repo.path.clone());
                                } else {
                                    next_kept.remove(&id);
                                }
                                reprobe_selected |= s.upsert_live_result(res.clone());
                                touched.push(res.repo.path.clone());
                            }
                            s.refresh_rows(cx);
                            if reprobe_selected {
                                s.probe_selected_dirty(cx);
                            }
                            if !r.was_canceled {
                                s.last_kept_hashes = next_kept;
                                if !kept_paths.is_empty() && kept_changed && !s.close_after {
                                    if !w.has_active_dialog(cx) {
                                        s.kept_files_dialog(kept_paths, w, cx);
                                    } else {
                                        s.pending_kept_dialog = Some(kept_paths);
                                    }
                                }
                            } else {
                                // Still drop cleaned repos so future kept files re-prompt.
                                s.last_kept_hashes
                                    .retain(|id, _| next_kept.contains_key(id));
                            }
                            if let Some(data) = &s.loaded {
                                let inv = data.inventory.clone();
                                let excluded = data.config.excluded_paths.clone();
                                let root = inv.root.clone();
                                let bg_root = root.clone();
                                let compute_ahead_behind =
                                    s.settings.show_ahead_behind.unwrap_or(false);
                                let task = cx.background_spawn(async move {
                                    let _ = inv.persist_after_sync(
                                        &excluded,
                                        &touched,
                                        compute_ahead_behind,
                                    );
                                    let reports = crate::reports::history(&bg_root).ok();
                                    let meta = read_run_meta(&bg_root);
                                    let summaries = reports
                                        .as_deref()
                                        .map(|p| crate::reports::summarize_recent(p, 5));
                                    (reports, meta, summaries)
                                });
                                cx.spawn(
                                    async move |view: gpui_kit::WeakEntity<Self>,
                                                cx: &mut gpui_kit::AsyncApp| {
                                        let (reports, meta, summaries) = task.await;
                                        let _ = view.update(cx, |store, cx| {
                                            if store
                                                .root
                                                .as_deref()
                                                .is_some_and(|r| {
                                                    libpath::identity(r) == libpath::identity(&root)
                                                })
                                            {
                                                if let (Some(reports), Some(d)) =
                                                    (reports, &mut store.loaded)
                                                {
                                                    d.reports = reports;
                                                }
                                                store.last_run_meta = meta;
                                                if let Some(summaries) = summaries {
                                                    store.recent_reports = summaries;
                                                }
                                                cx.notify();
                                            }
                                        });
                                    },
                                )
                                .detach();
                            }
                        } else {
                            s.refresh_rows(cx);
                        }
                    }
                    Ok(Outcome::Settings {
                        settings,
                        config,
                        needs_rescan,
                    }) => {
                        if let (Some(cfg), Some(d)) = (config, &mut s.loaded) {
                            d.config = *cfg;
                        }
                        s.apply_settings(settings, w, cx);
                        if needs_rescan {
                            s.last_run_summary = None;
                            s.notices.retain(|n| n.source != NoticeSource::Run);
                            s.pending_scan = true;
                        }
                    }
                    Ok(Outcome::Changed) => s.pending_scan = true,
                    Ok(Outcome::Restored {
                        done,
                        failed,
                        canceled,
                        loaded,
                    }) => {
                        if let Some(data) = loaded {
                            s.apply_loaded(*data, false, w, cx);
                        } else {
                            s.pending_scan = true;
                        }
                        s.finish_restore(done, failed, canceled);
                    }
                    Ok(Outcome::Purged {
                        done,
                        failed,
                        canceled,
                        config,
                    }) => {
                        if let Some(d) = &mut s.loaded {
                            d.config = *config;
                        }
                        s.refresh_rows(cx);
                        s.finish_purge(done, failed, canceled);
                    }
                }
                if let Some(next_root) = s.pending_root.take() {
                    s.pending_scan = false;
                    s.pending_refresh.clear();
                    s.scan(next_root, w, cx);
                } else if std::mem::take(&mut s.pending_scan)
                    && let Some(root) = s.root.clone()
                {
                    s.pending_refresh.clear();
                    s.scan(root, w, cx);
                } else if !s.pending_refresh.is_empty() {
                    let targets: Vec<PathBuf> =
                        std::mem::take(&mut s.pending_refresh).into_iter().collect();
                    s.refresh_subset(targets, w, cx);
                }
                cx.notify()
            });
        })
        .detach();
        Ok(())
    }

    pub fn sync(
        &mut self,
        selection: Selection,
        dry: bool,
        retry: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> anyhow::Result<()> {
        self.sync_with_approvals(selection, BTreeMap::new(), dry, retry, w, cx)
    }

    pub fn sync_with_approvals(
        &mut self,
        selection: Selection,
        approved: BTreeMap<String, String>,
        dry: bool,
        retry: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> anyhow::Result<()> {
        let Some(root) = self.root.clone() else {
            return Ok(());
        };
        let Some(data) = self.loaded.as_ref() else {
            return Ok(());
        };
        let targets = selection.select(&data.inventory.repos, &data.history)?;
        if targets.is_empty() {
            return Ok(());
        }
        let queued_ids: BTreeSet<String> =
            targets.iter().map(|r| libpath::identity(&r.path)).collect();
        let compute_ahead_behind = self.settings.show_ahead_behind.unwrap_or(false);
        let guard = self
            .watcher
            .as_ref()
            .map(|w| w.begin(targets.iter().map(|r| r.path.clone()).collect()));
        self.work(
            if retry {
                BusyGate::Retrying
            } else {
                BusyGate::Syncing
            },
            guard,
            w,
            cx,
            move |c, tx| {
                Ok(Outcome::Run(runner::run_with_options(
                    &root,
                    &selection,
                    dry,
                    Format::Both,
                    RunOptions {
                        compute_ahead_behind,
                        clean_policy: CleanPolicy::KeepUnlessApproved { approved },
                    },
                    c,
                    |_| Ok(()),
                    |event| {
                        let _ = tx.try_send(UiProgress::Run(event));
                    },
                )?))
            },
        )?;
        if !dry {
            self.progress.scope = queued_ids.clone();
            self.progress.queued = queued_ids;
            self.progress.completed.clear();
            self.progress.run_started_at = Some(Instant::now());
            self.refresh_rows(cx);
        }
        Ok(())
    }

    pub fn set_map_view(&mut self, view: map_model::MapView, w: &Window, cx: &mut Context<Self>) {
        if self.map_view == view {
            return;
        }
        self.map_view = view;
        self.map_expanded.clear();
        self.settings.map_view = Some(view.as_str().into());
        self.refresh_rows(cx);
        self.persist_window(w, cx);
    }

    pub fn set_map_sort(&mut self, sort: map_model::MapSort, w: &Window, cx: &mut Context<Self>) {
        if self.map_sort == sort {
            return;
        }
        self.map_sort = sort;
        self.map_expanded.clear();
        self.settings.map_sort = Some(sort.as_str().into());
        self.refresh_rows(cx);
        self.persist_window(w, cx);
    }

    pub fn toggle_panel_wide(&mut self, w: &Window, cx: &mut Context<Self>) {
        self.panel_wide = !self.panel_wide;
        self.settings.panel_wide = Some(self.panel_wide);
        self.persist_window(w, cx);
        cx.notify();
    }

    pub fn toggle_panel_fold(&mut self, fold_id: &str, w: &Window, cx: &mut Context<Self>) {
        let on = match fold_id {
            "ops" => {
                self.panel_fold_ops = !self.panel_fold_ops;
                self.panel_fold_ops
            }
            "info" => {
                self.panel_fold_info = !self.panel_fold_info;
                self.panel_fold_info
            }
            _ => return,
        };
        if on {
            if !self.settings.panel_folds.iter().any(|s| s == fold_id) {
                self.settings.panel_folds.push(fold_id.to_owned());
            }
        } else {
            self.settings.panel_folds.retain(|s| s != fold_id);
        }
        self.persist_window(w, cx);
        cx.notify();
    }

    pub fn load_run_meta_and_reports(
        &mut self,
        root: PathBuf,
        report_paths: Vec<PathBuf>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let task = cx.background_spawn(async move {
            let meta = read_run_meta(&root);
            let summaries = crate::reports::summarize_recent(&report_paths, 5);
            (root, meta, summaries)
        });
        cx.spawn_in(w, async move |view, cx| {
            let (done_root, meta, summaries) = task.await;
            let _ = view.update(cx, |s, cx| {
                if s.root
                    .as_deref()
                    .is_some_and(|cur| libpath::identity(cur) == libpath::identity(&done_root))
                {
                    s.last_run_meta = meta;
                    s.recent_reports = summaries;
                    cx.notify();
                }
            });
        })
        .detach();
    }

    pub fn manage_with_progress(
        &mut self,
        action: ManageAction,
        label: String,
        w: &mut Window,
        cx: &mut Context<Self>,
        job: impl FnOnce(&Path, &Cancellation, &Sender<UiProgress>) -> anyhow::Result<()>
        + Send
        + 'static,
    ) -> anyhow::Result<()> {
        let Some(root) = self.root.clone() else {
            return Ok(());
        };
        let guard = self.watcher.as_ref().map(|w| w.begin(vec![root.clone()]));
        self.work_with_options(BusyGate::Managing, guard, true, w, cx, move |c, tx| {
            let _ = tx.try_send(UiProgress::Manage {
                action,
                done: 0,
                total: 1,
                current: label.clone(),
                sub_count: None,
            });
            job(&root, c, tx)?;
            Ok(Outcome::Changed)
        })?;
        self.progress.apply(&UiProgress::Manage {
            action,
            done: 0,
            total: 1,
            current: String::new(),
            sub_count: None,
        });
        cx.notify();
        Ok(())
    }

    /// Switches the library's default sync mode from the command-bar chip.
    pub fn set_mode(&mut self, mode: SyncMode, w: &mut Window, cx: &mut Context<Self>) {
        let Some(data) = &self.loaded else { return };
        if data.config.default_options.sync_mode() == mode {
            return;
        }
        let root = data.config.library_root.clone();
        let timeout = data.config.default_options.timeout();
        let guard = self.watcher.as_ref().and_then(|watcher| {
            config::state_path(&root, "config.json")
                .ok()
                .map(|p| watcher.begin(vec![p]))
        });
        let result = self.work(BusyGate::Managing, guard, w, cx, move |cancel, _| {
            let _lease = mygitpuller_core::platform::NamedMutex::acquire(
                "MyGitPuller_Root_",
                &root,
                timeout,
                cancel,
            )?;
            let mut current = LibraryConfig::load(&root)?;
            current.default_options.mode = Some(mode);
            current.save(cancel)?;
            Ok(Outcome::ConfigUpdated(Box::new(current)))
        });
        match result {
            Ok(()) => {
                if let Some(d) = &mut self.loaded {
                    d.config.default_options.mode = Some(mode);
                }
            }
            Err(e) => self.show_error(&e),
        }
        cx.notify();
    }

    /// Adds or removes repositories from `LibraryConfig.excluded_paths` and updates
    /// the in-memory inventory and cache immediately without a full disk rescan.
    pub fn set_exclusions(
        &mut self,
        paths: Vec<PathBuf>,
        exclude: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if paths.is_empty() || self.busy != BusyGate::Idle {
            return;
        }
        let Some(data) = &self.loaded else { return };
        let root = data.config.library_root.clone();
        let timeout = data.config.default_options.timeout();
        let existing = data.inventory.clone();
        let reports = data.reports.clone();
        let compute_ahead_behind = self.settings.show_ahead_behind.unwrap_or(false);
        let scan_workers = self.settings.effective_scan_workers_for(Some(&root));
        let locale = self.locale;
        let mut unique: BTreeMap<String, PathBuf> = BTreeMap::new();
        for p in paths {
            unique.entry(libpath::identity(&p)).or_insert(p);
        }
        let targets: Vec<PathBuf> = unique.into_values().collect();
        let count = targets.len();
        let guard = self.watcher.as_ref().map(|watcher| {
            let mut guarded = Vec::new();
            for file in [
                "config.json",
                "rollback-exclusions-v1.json",
                "inventory-cache.json",
            ] {
                if let Ok(p) = config::state_path(&root, file) {
                    guarded.push(p);
                }
            }
            watcher.begin(guarded)
        });
        let result = self.work(BusyGate::Managing, guard, w, cx, move |cancel, _| {
            let _lease = mygitpuller_core::platform::NamedMutex::acquire(
                "MyGitPuller_Root_",
                &root,
                timeout,
                cancel,
            )?;
            let mut cfg = LibraryConfig::load(&root)?;
            let mut preserved_stamps =
                Inventory::load_cache_entry(&cfg.library_root, &cfg.excluded_paths)
                    .map(|c| c.stamps)
                    .unwrap_or_default();
            let mut inv = existing;
            let mut needs_full_rescan = false;
            if exclude {
                let mut target_ids: BTreeSet<String> = BTreeSet::new();
                for p in &targets {
                    if let Some(rel) = libpath::strip_identity_prefix(p, &root) {
                        let norm = rel.to_string_lossy().replace('\\', "/");
                        if !norm.is_empty() {
                            cfg.excluded_paths.push(norm);
                            target_ids.insert(libpath::identity(p));
                        }
                    }
                }
                cfg.excluded_paths = libpath::exclusions(&cfg.excluded_paths)?;
                cfg.save(cancel)?;
                let mut moved = Vec::new();
                inv.repos.retain(|r| {
                    if target_ids.contains(&libpath::identity(&r.path)) {
                        moved.push(r.clone());
                        false
                    } else {
                        true
                    }
                });
                let existing_excluded: BTreeSet<String> = inv
                    .excluded_repos
                    .iter()
                    .map(|r| libpath::identity(&r.path))
                    .collect();
                for repo in moved {
                    if !existing_excluded.contains(&libpath::identity(&repo.path)) {
                        inv.excluded_repos.push(repo);
                    }
                }
                inv.repos.sort_by_key(|r| libpath::identity(&r.path));
                inv.excluded_repos
                    .sort_by_key(|r| libpath::identity(&r.path));
                inv.rebuild_duplicate_warnings();
            } else {
                let mut removed_rules: BTreeSet<String> = BTreeSet::new();
                for p in &targets {
                    if let Some(rule) = mygitpuller_core::inventory::matching_exclusion(
                        &root,
                        p,
                        &cfg.excluded_paths,
                    ) {
                        if libpath::identity(&root.join(rule)) != libpath::identity(p) {
                            needs_full_rescan = true;
                        }
                        removed_rules.insert(rule.to_owned());
                    }
                }
                cfg.excluded_paths.retain(|r| !removed_rules.contains(r));
                cfg.save(cancel)?;
                if needs_full_rescan {
                    let fresh = Inventory::scan_with_cache(
                        &cfg.library_root,
                        &cfg.excluded_paths,
                        ScanOptions {
                            details: true,
                            compute_dirty: false,
                            compute_ahead_behind,
                            workers: scan_workers.clamp(1, 64),
                            include_excluded: true,
                        },
                        None,
                        cancel,
                        &|_| {},
                    )?;
                    inv = fresh.inventory;
                    preserved_stamps = fresh.stamps;
                } else {
                    let target_ids: BTreeSet<String> =
                        targets.iter().map(|p| libpath::identity(p)).collect();
                    let mut restored = Vec::new();
                    inv.excluded_repos.retain(|r| {
                        if target_ids.contains(&libpath::identity(&r.path)) {
                            restored.push(r.clone());
                            false
                        } else {
                            true
                        }
                    });
                    let existing_active: BTreeSet<String> = inv
                        .repos
                        .iter()
                        .map(|r| libpath::identity(&r.path))
                        .collect();
                    for repo in restored {
                        if !existing_active.contains(&libpath::identity(&repo.path)) {
                            inv.repos.push(repo);
                        }
                    }
                    inv.repos.sort_by_key(|r| libpath::identity(&r.path));
                    inv.excluded_repos
                        .sort_by_key(|r| libpath::identity(&r.path));
                    inv.rebuild_duplicate_warnings();
                }
            }
            let _ = inv.save_cache_with_stamps(&cfg.excluded_paths, &preserved_stamps);
            let history = report::state_history(&inv.root, &inv.repos).unwrap_or_else(|e| {
                inv.warnings.push(e.to_string());
                Vec::new()
            });
            let banner = if exclude {
                locale.excluded_added_notice(count)
            } else {
                locale.excluded_removed_notice(count)
            };
            Ok(Outcome::ExclusionsUpdated {
                loaded: Box::new(Loaded {
                    config: cfg,
                    inventory: inv,
                    history,
                    reports,
                }),
                banner,
            })
        });
        if let Err(e) = result {
            self.show_error(&e);
            cx.notify();
        }
    }

    /// Moves selected repositories into the library archive and updates the in-memory
    /// inventory and cache directly without triggering a full disk rescan.
    pub fn remove_repos(&mut self, paths: Vec<PathBuf>, w: &mut Window, cx: &mut Context<Self>) {
        if paths.is_empty() || self.busy != BusyGate::Idle {
            return;
        }
        let Some(data) = &self.loaded else { return };
        let root = data.config.library_root.clone();
        let existing = data.inventory.clone();
        let reports = data.reports.clone();
        let locale = self.locale;
        let mut unique: BTreeMap<String, PathBuf> = BTreeMap::new();
        for p in paths {
            unique.entry(libpath::identity(&p)).or_insert(p);
        }
        let targets: Vec<PathBuf> = unique.into_values().collect();
        let guard = self.watcher.as_ref().map(|watcher| {
            let mut guarded = targets.clone();
            let mut exact_parents = Vec::new();
            for target in &targets {
                if let Some(parent) = target.parent() {
                    exact_parents.push(parent.to_path_buf());
                }
            }
            for file in [
                "config.json",
                "rollback-exclusions-v1.json",
                "inventory-cache.json",
                "removed",
            ] {
                if let Ok(p) = config::state_path(&root, file) {
                    guarded.push(p);
                }
            }
            watcher.begin_with_exact(guarded, exact_parents)
        });
        let initial_name = targets
            .first()
            .and_then(|p| p.file_name())
            .map(|n| n.to_string_lossy().into_owned())
            .unwrap_or_default();
        let total = targets.len();
        let result =
            self.work_with_options(BusyGate::Managing, guard, true, w, cx, move |cancel, tx| {
                let mut removed_ids: BTreeSet<String> = BTreeSet::new();
                let mut failure: Option<(String, Option<PathBuf>)> = None;
                for (idx, p) in targets.iter().enumerate() {
                    cancel.check()?;
                    let name = p
                        .file_name()
                        .map(|n| n.to_string_lossy().into_owned())
                        .unwrap_or_else(|| p.display().to_string());
                    let _ = tx.try_send(UiProgress::Manage {
                        action: ManageAction::Removing,
                        done: idx,
                        total,
                        current: name.clone(),
                        sub_count: None,
                    });
                    let selector = p.display().to_string();
                    match mygitpuller_core::management::remove(&root, &selector, cancel) {
                        Ok(_) => {
                            removed_ids.insert(libpath::identity(p));
                            let _ = tx.try_send(UiProgress::Manage {
                                action: ManageAction::Removing,
                                done: idx + 1,
                                total,
                                current: name,
                                sub_count: None,
                            });
                        }
                        Err(e) => {
                            failure = Some((redact(&format!("{e:#}")), Some(p.clone())));
                            break;
                        }
                    }
                }
                let loaded = if !removed_ids.is_empty() {
                    let cfg = LibraryConfig::load(&root)?;
                    let mut stamps =
                        Inventory::load_cache_entry(&cfg.library_root, &cfg.excluded_paths)
                            .map(|c| c.stamps)
                            .unwrap_or_default();
                    stamps.remove_ids(&removed_ids);
                    let mut inv = existing;
                    inv.repos
                        .retain(|r| !removed_ids.contains(&libpath::identity(&r.path)));
                    inv.rebuild_duplicate_warnings();
                    let _ = inv.save_cache_with_stamps(&cfg.excluded_paths, &stamps);
                    let history =
                        report::state_history(&inv.root, &inv.repos).unwrap_or_else(|e| {
                            inv.warnings.push(e.to_string());
                            Vec::new()
                        });
                    Some(Box::new(Loaded {
                        config: cfg,
                        inventory: inv,
                        history,
                        reports,
                    }))
                } else {
                    None
                };
                let banner = (!removed_ids.is_empty())
                    .then(|| locale.removed_repos_notice(removed_ids.len()));
                Ok(Outcome::ReposRemoved {
                    loaded,
                    banner,
                    error: failure,
                })
            });
        match result {
            Ok(()) => {
                self.progress.apply(&UiProgress::Manage {
                    action: ManageAction::Removing,
                    done: 0,
                    total,
                    current: initial_name,
                    sub_count: None,
                });
                cx.notify();
            }
            Err(e) => {
                self.show_error(&e);
                cx.notify();
            }
        }
    }

    /// Permanently deletes archived repositories with live per-item and per-file
    /// progress feedback, updating `LibraryConfig` in place without a full rescan.
    pub fn purge_archived(
        &mut self,
        selected: Vec<(
            mygitpuller_core::config::RemovedRecord,
            crate::table::ArchiveState,
        )>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if selected.is_empty() || self.busy != BusyGate::Idle {
            return;
        }
        let Some(data) = &self.loaded else { return };
        let root = data.config.library_root.clone();
        let total = selected.len();
        let first_name = selected[0].0.name.clone();
        let targets: Vec<(String, String)> = selected
            .into_iter()
            .map(|(r, _)| (r.name, r.removed_path.display().to_string()))
            .collect();
        let guard = self.watcher.as_ref().map(|watcher| {
            let mut guarded = Vec::new();
            for file in ["config.json", "removed", "trash"] {
                if let Ok(p) = config::state_path(&root, file) {
                    guarded.push(p);
                }
            }
            watcher.begin(guarded)
        });
        let result =
            self.work_with_options(BusyGate::Managing, guard, true, w, cx, move |cancel, tx| {
                let mut done = 0usize;
                let mut failed = Vec::new();
                for (idx, (name, path)) in targets.iter().enumerate() {
                    if cancel.is_canceled() {
                        break;
                    }
                    let _ = tx.try_send(UiProgress::Manage {
                        action: ManageAction::Purging,
                        done: idx,
                        total,
                        current: name.clone(),
                        sub_count: None,
                    });
                    let mut on_progress = |files: usize| {
                        let _ = tx.try_send(UiProgress::Manage {
                            action: ManageAction::Purging,
                            done: idx,
                            total,
                            current: name.clone(),
                            sub_count: Some(files),
                        });
                    };
                    match mygitpuller_core::management::purge_with_progress(
                        &root,
                        path,
                        cancel,
                        &mut on_progress,
                    ) {
                        Ok(()) => {
                            done += 1;
                            let _ = tx.try_send(UiProgress::Manage {
                                action: ManageAction::Purging,
                                done: idx + 1,
                                total,
                                current: name.clone(),
                                sub_count: None,
                            });
                        }
                        Err(_) if cancel.is_canceled() => break,
                        Err(e) => failed.push((name.clone(), redact(&format!("{e:#}")))),
                    }
                }
                let config = LibraryConfig::load(&root)?;
                Ok(Outcome::Purged {
                    done,
                    failed,
                    canceled: cancel.is_canceled(),
                    config: Box::new(config),
                })
            });
        match result {
            Ok(()) => {
                self.progress.apply(&UiProgress::Manage {
                    action: ManageAction::Purging,
                    done: 0,
                    total,
                    current: first_name,
                    sub_count: None,
                });
                cx.notify();
            }
            Err(e) => {
                self.show_error(&e);
                cx.notify();
            }
        }
    }

    /// Restores archived repositories to their original locations with live progress,
    /// refreshing only the restored destination paths instead of rescanning the library.
    pub fn restore_archived(
        &mut self,
        targets: Vec<(String, String)>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if targets.is_empty() || self.busy != BusyGate::Idle {
            return;
        }
        let Some(data) = &self.loaded else { return };
        let root = data.config.library_root.clone();
        let existing = data.inventory.clone();
        let compute_ahead_behind = self.settings.show_ahead_behind.unwrap_or(false);
        let scan_workers = self.settings.effective_scan_workers_for(Some(&root));
        let total = targets.len();
        let first_name = targets[0].0.clone();
        let guard = self.watcher.as_ref().map(|watcher| {
            let mut guarded = vec![root.clone()];
            for file in ["config.json", "removed", "inventory-cache.json"] {
                if let Ok(p) = config::state_path(&root, file) {
                    guarded.push(p);
                }
            }
            watcher.begin(guarded)
        });
        let result =
            self.work_with_options(BusyGate::Managing, guard, true, w, cx, move |cancel, tx| {
                let mut done = 0usize;
                let mut failed = Vec::new();
                let mut restored_paths = Vec::new();
                for (idx, (name, path)) in targets.iter().enumerate() {
                    if cancel.is_canceled() {
                        break;
                    }
                    let _ = tx.try_send(UiProgress::Manage {
                        action: ManageAction::Restoring,
                        done: idx,
                        total,
                        current: name.clone(),
                        sub_count: None,
                    });
                    match mygitpuller_core::management::restore(&root, path, None, None, cancel) {
                        Ok(dest) => {
                            done += 1;
                            restored_paths.push(dest);
                            let _ = tx.try_send(UiProgress::Manage {
                                action: ManageAction::Restoring,
                                done: idx + 1,
                                total,
                                current: name.clone(),
                                sub_count: None,
                            });
                        }
                        Err(_) if cancel.is_canceled() => break,
                        Err(e) => failed.push((name.clone(), redact(&format!("{e:#}")))),
                    }
                }
                let loaded = if !restored_paths.is_empty() {
                    Loaded::refresh_subset(
                        &root,
                        &existing,
                        &restored_paths,
                        compute_ahead_behind,
                        scan_workers,
                        cancel,
                    )
                    .ok()
                    .map(Box::new)
                } else {
                    None
                };
                Ok(Outcome::Restored {
                    done,
                    failed,
                    canceled: cancel.is_canceled(),
                    loaded,
                })
            });
        match result {
            Ok(()) => {
                self.progress.apply(&UiProgress::Manage {
                    action: ManageAction::Restoring,
                    done: 0,
                    total,
                    current: first_name,
                    sub_count: None,
                });
                cx.notify();
            }
            Err(e) => {
                self.show_error(&e);
                cx.notify();
            }
        }
    }

    /// Probes SSH submodule URLs in `repo_path` anonymously over HTTPS to determine
    /// whether they are publicly readable before prompting for private SSH ownership.
    pub fn probe_submodules_https(
        &mut self,
        repo_path: PathBuf,
        failed_submodule: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if self.busy != BusyGate::Idle {
            return;
        }
        let Some(data) = &self.loaded else { return };
        let root = data.config.library_root.clone();
        let aliases = data.config.default_options.ssh_host_mappings.clone();
        let result = self.work(BusyGate::Managing, None, w, cx, move |cancel, _| {
            let report = submodule_auth::probe_submodules(&root, &repo_path, &aliases, cancel)?;
            Ok(Outcome::SubmoduleProbed {
                report: Box::new(report),
                failed_submodule,
            })
        });
        if let Err(e) = result {
            self.show_error(&e);
            cx.notify();
        }
    }

    /// Writes local `url.<https>.insteadOf = <ssh>` overrides for `entries` and
    /// optionally triggers an immediate sync of `repo_path`.
    pub fn apply_submodules_https(
        &mut self,
        repo_path: PathBuf,
        entries: Vec<SubmoduleSshEntry>,
        auto_sync: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if entries.is_empty() || self.busy != BusyGate::Idle {
            return;
        }
        let Some(data) = &self.loaded else { return };
        let root = data.config.library_root.clone();
        let guard = self.watcher.as_ref().map(|watcher| {
            let mut guarded = vec![repo_path.clone()];
            for e in &entries {
                guarded.push(e.owner_dir.clone());
                if let Some(m) = &e.module_dir {
                    guarded.push(m.clone());
                }
            }
            watcher.begin(guarded)
        });
        let result = self.work(BusyGate::Managing, guard, w, cx, move |cancel, _| {
            let count = submodule_auth::apply_https_overrides(&root, &repo_path, &entries, cancel)?;
            Ok(Outcome::SubmodulesSwitched {
                repo_path,
                count,
                auto_sync,
            })
        });
        if let Err(e) = result {
            self.show_error(&e);
            cx.notify();
        }
    }
}

fn read_run_meta(root: &Path) -> Option<LastRunMeta> {
    let file = config::state_path(root, "run-state.json").ok()?;
    let value: serde_json::Value = config::read_json(&file).ok().flatten()?;
    let parse_dt = |key: &str| {
        value
            .get(key)
            .and_then(|v| v.as_str())
            .and_then(|s| chrono::DateTime::parse_from_rfc3339(s).ok())
            .map(|dt| dt.with_timezone(&chrono::Utc))
    };
    let started_at = parse_dt("startedAt");
    let completed_at = parse_dt("completedAt");
    if started_at.is_none() && completed_at.is_none() {
        return None;
    }
    Some(LastRunMeta {
        started_at,
        completed_at,
    })
}
