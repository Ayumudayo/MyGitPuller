use super::Loaded;
use crate::table;
use mygitpuller_core::{
    inventory::ScanProgress, path as libpath, redact::redact, runner::Progress, sync::SyncStep,
};
use mygitpuller_i18n::{Locale, Text};
use std::{
    collections::{BTreeMap, BTreeSet},
    path::{Path, PathBuf},
    time::{Duration, Instant},
};
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BusyGate {
    Idle,
    Scanning,
    Syncing,
    Retrying,
    Managing,
    SwitchingRoot,
}

/// Background library management action shown in the global activity bar.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ManageAction {
    Removing,
    Purging,
    Restoring,
    Cloning,
    Moving,
    Updating,
}

impl ManageAction {
    pub fn label(self, l: Locale) -> &'static str {
        l.text(match self {
            Self::Removing => Text::ManageRemoving,
            Self::Purging => Text::ManagePurging,
            Self::Restoring => Text::ManageRestoring,
            Self::Cloning => Text::ManageCloning,
            Self::Moving => Text::ManageMoving,
            Self::Updating => Text::ManageUpdating,
        })
    }
}

/// Progress events delivered from background jobs to the UI thread.
pub enum UiProgress {
    Cached(Box<Loaded>),
    Scan(ScanProgress),
    Run(Progress),
    Manage {
        action: ManageAction,
        done: usize,
        total: usize,
        current: String,
        sub_count: Option<usize>,
    },
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum Phase {
    #[default]
    Idle,
    /// Walking the directory tree; `total` holds the number found so far.
    Discovering,
    /// Reading repository status; `done`/`total` are known.
    Inspecting,
    /// Synchronizing repositories; `done`/`total` are known.
    Syncing,
    /// Running a management action (archive/purge/restore/clone/move).
    Managing,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ActiveRepo {
    pub path: PathBuf,
    pub name: String,
    pub lane: usize,
    pub step: SyncStep,
    pub started_at: Instant,
    pub step_started_at: Instant,
    pub finished_steps: Vec<(SyncStep, Duration)>,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ProgressState {
    pub phase: Phase,
    pub done: usize,
    pub total: usize,
    pub current: String,
    pub run_started_at: Option<Instant>,
    /// All repository identities in the current sync batch; set before run starts.
    pub scope: BTreeSet<String>,
    /// Repository identities finished in the current sync batch.
    pub completed: BTreeSet<String>,
    /// Currently running repositories keyed by `libpath::identity(&path)`.
    pub active: BTreeMap<String, ActiveRepo>,
    /// Repositories queued in the active sync batch, keyed by `libpath::identity(&path)`.
    pub queued: BTreeSet<String>,
    /// Current management action when `phase == Phase::Managing`.
    pub manage_action: Option<ManageAction>,
    /// Optional sub-item count (e.g., deleted files during permanent purge).
    pub sub_count: Option<usize>,
}

impl ProgressState {
    fn next_free_lane(&self) -> usize {
        let mut used = BTreeSet::new();
        for entry in self.active.values() {
            used.insert(entry.lane);
        }
        (0..).find(|lane| !used.contains(lane)).unwrap_or(0)
    }

    pub fn apply(&mut self, event: &UiProgress) {
        self.apply_at(event, Instant::now());
    }

    pub fn apply_at(&mut self, event: &UiProgress, now: Instant) {
        match event {
            UiProgress::Cached(_) => (),
            UiProgress::Scan(ScanProgress::Discovered(n))
            | UiProgress::Run(Progress::Discovering(n)) => {
                self.phase = Phase::Discovering;
                self.total = *n;
            }
            UiProgress::Scan(ScanProgress::Inspected { done, total, name }) => {
                self.phase = Phase::Inspecting;
                self.done = *done;
                self.total = *total;
                self.current = name.clone();
            }
            UiProgress::Run(Progress::Mode(_)) => (),
            UiProgress::Run(Progress::Found(n)) => {
                self.phase = Phase::Syncing;
                self.done = 0;
                self.total = *n;
                self.run_started_at.get_or_insert(now);
            }
            UiProgress::Run(Progress::Started { path, name }) => {
                self.phase = Phase::Syncing;
                self.current = name.clone();
                self.run_started_at.get_or_insert(now);
                let id = libpath::identity(path);
                self.queued.remove(&id);
                if !self.active.contains_key(&id) {
                    let lane = self.next_free_lane();
                    self.active.insert(
                        id,
                        ActiveRepo {
                            path: path.clone(),
                            name: name.clone(),
                            lane,
                            step: SyncStep::LockCheck,
                            started_at: now,
                            step_started_at: now,
                            finished_steps: Vec::new(),
                        },
                    );
                }
            }
            UiProgress::Run(Progress::Step { path, name, step }) => {
                self.phase = Phase::Syncing;
                self.current = name.clone();
                self.run_started_at.get_or_insert(now);
                let id = libpath::identity(path);
                self.queued.remove(&id);
                if let Some(entry) = self.active.get_mut(&id) {
                    if entry.step != *step {
                        let elapsed = now.saturating_duration_since(entry.step_started_at);
                        if !entry.finished_steps.iter().any(|(s, _)| *s == entry.step) {
                            entry.finished_steps.push((entry.step, elapsed));
                        }
                        entry.step = *step;
                        entry.step_started_at = now;
                    }
                    entry.name.clone_from(name);
                } else {
                    let lane = self.next_free_lane();
                    self.active.insert(
                        id,
                        ActiveRepo {
                            path: path.clone(),
                            name: name.clone(),
                            lane,
                            step: *step,
                            started_at: now,
                            step_started_at: now,
                            finished_steps: Vec::new(),
                        },
                    );
                }
            }
            UiProgress::Run(Progress::Completed {
                done,
                total,
                result,
            }) => {
                self.phase = Phase::Syncing;
                self.done = *done;
                self.total = *total;
                self.current = result.repo.name.clone();
                let id = libpath::identity(&result.repo.path);
                self.queued.remove(&id);
                self.active.remove(&id);
                self.completed.insert(id);
            }
            UiProgress::Manage {
                action,
                done,
                total,
                current,
                sub_count,
            } => {
                self.phase = Phase::Managing;
                self.manage_action = Some(*action);
                self.done = *done;
                self.total = *total;
                self.current.clone_from(current);
                self.sub_count = *sub_count;
                self.run_started_at.get_or_insert(now);
            }
        }
    }

    pub fn live_state(&self, path: &Path) -> Option<table::LiveState> {
        let id = libpath::identity(path);
        if let Some(entry) = self.active.get(&id) {
            Some(table::LiveState::Running(entry.step))
        } else if self.queued.contains(&id) {
            Some(table::LiveState::Queued)
        } else {
            None
        }
    }

    pub fn lanes_sorted(&self) -> Vec<&ActiveRepo> {
        let mut lanes: Vec<&ActiveRepo> = self.active.values().collect();
        lanes.sort_by_key(|entry| entry.lane);
        lanes
    }

    #[cfg(test)]
    pub fn in_scope(&self, path: &Path) -> bool {
        let id = libpath::identity(path);
        self.scope.contains(&id)
            || self.queued.contains(&id)
            || self.active.contains_key(&id)
            || self.completed.contains(&id)
    }

    pub fn elapsed_secs(&self) -> u64 {
        self.run_started_at
            .map_or(0, |start| start.elapsed().as_secs())
    }

    #[cfg(test)]
    pub fn active_repo(&self, path: &Path) -> Option<&ActiveRepo> {
        self.active.get(&libpath::identity(path))
    }

    #[cfg(test)]
    pub fn active_summary(&self, locale: Locale) -> Option<String> {
        if self.active.is_empty() {
            return None;
        }
        let items: Vec<String> = self
            .active
            .values()
            .map(|entry| format!("{} ({})", entry.name, locale.sync_step(entry.step)))
            .collect();
        Some(locale.active_workers(items.len(), &items))
    }

    /// Fraction in `0..=100` when the amount of work is known.
    pub fn percent(&self) -> Option<f32> {
        match self.phase {
            Phase::Inspecting | Phase::Syncing if self.total > 0 => {
                Some(100. * self.done.min(self.total) as f32 / self.total as f32)
            }
            Phase::Managing if self.total > 1 => {
                Some(100. * self.done.min(self.total) as f32 / self.total as f32)
            }
            _ => None,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use mygitpuller_core::sync::RepoResult;

    fn completed_event(done: usize, total: usize, path: &Path, name: &str) -> UiProgress {
        let mut result = RepoResult::default();
        result.repo.path = path.to_path_buf();
        result.repo.name = name.to_string();
        UiProgress::Run(Progress::Completed {
            done,
            total,
            result: Box::new(result),
        })
    }

    #[test]
    fn worker_lanes_stay_fixed_and_reuse_smallest_freed_slot() {
        let t0 = Instant::now();
        let a = PathBuf::from("/lib/a");
        let b = PathBuf::from("/lib/b");
        let c = PathBuf::from("/lib/c");
        let d = PathBuf::from("/lib/d");

        let mut state = ProgressState::default();
        state.scope = [&a, &b, &c, &d]
            .into_iter()
            .map(|p| libpath::identity(p))
            .collect();
        state.queued = state.scope.clone();

        state.apply_at(
            &UiProgress::Run(Progress::Started {
                path: a.clone(),
                name: "a".into(),
            }),
            t0,
        );
        state.apply_at(
            &UiProgress::Run(Progress::Started {
                path: b.clone(),
                name: "b".into(),
            }),
            t0 + Duration::from_secs(1),
        );
        state.apply_at(
            &UiProgress::Run(Progress::Started {
                path: c.clone(),
                name: "c".into(),
            }),
            t0 + Duration::from_secs(2),
        );

        assert_eq!(state.active_repo(&a).unwrap().lane, 0);
        assert_eq!(state.active_repo(&b).unwrap().lane, 1);
        assert_eq!(state.active_repo(&c).unwrap().lane, 2);
        assert!(state.in_scope(&d));

        // Middle worker `b` finishes; `a` and `c` MUST keep lanes 0 and 2.
        state.apply_at(&completed_event(1, 4, &b, "b"), t0 + Duration::from_secs(5));
        assert_eq!(state.active_repo(&a).unwrap().lane, 0);
        assert_eq!(state.active_repo(&c).unwrap().lane, 2);
        assert!(state.completed.contains(&libpath::identity(&b)));

        // New worker `d` takes the freed smallest lane (1).
        state.apply_at(
            &UiProgress::Run(Progress::Started {
                path: d.clone(),
                name: "d".into(),
            }),
            t0 + Duration::from_secs(6),
        );
        let lanes: Vec<(&str, usize)> = state
            .lanes_sorted()
            .into_iter()
            .map(|entry| (entry.name.as_str(), entry.lane))
            .collect();
        assert_eq!(lanes, vec![("a", 0), ("d", 1), ("c", 2)]);

        // Step transitions record elapsed duration once per step.
        state.apply_at(
            &UiProgress::Run(Progress::Step {
                path: a.clone(),
                name: "a".into(),
                step: SyncStep::Fetch,
            }),
            t0 + Duration::from_secs(3),
        );
        state.apply_at(
            &UiProgress::Run(Progress::Step {
                path: a.clone(),
                name: "a".into(),
                step: SyncStep::Fetch,
            }),
            t0 + Duration::from_secs(4),
        );
        state.apply_at(
            &UiProgress::Run(Progress::Step {
                path: a.clone(),
                name: "a".into(),
                step: SyncStep::CommitLog,
            }),
            t0 + Duration::from_secs(9),
        );
        let entry_a = state.active_repo(&a).unwrap();
        assert_eq!(entry_a.step, SyncStep::CommitLog);
        assert_eq!(
            entry_a.finished_steps,
            vec![
                (SyncStep::LockCheck, Duration::from_secs(3)),
                (SyncStep::Fetch, Duration::from_secs(6)),
            ]
        );
    }

    #[test]
    fn manage_progress_tracks_action_counts_and_indeterminate_percent() {
        let t0 = Instant::now();
        let mut state = ProgressState::default();
        state.apply_at(
            &UiProgress::Manage {
                action: ManageAction::Purging,
                done: 0,
                total: 1,
                current: "Single".into(),
                sub_count: Some(120),
            },
            t0,
        );
        assert_eq!(state.phase, Phase::Managing);
        assert_eq!(state.manage_action, Some(ManageAction::Purging));
        assert_eq!(state.sub_count, Some(120));
        assert_eq!(state.percent(), None);
        assert!(state.run_started_at.is_some());

        state.apply_at(
            &UiProgress::Manage {
                action: ManageAction::Purging,
                done: 1,
                total: 4,
                current: "RepoB".into(),
                sub_count: Some(320),
            },
            t0 + Duration::from_secs(2),
        );
        assert_eq!(state.percent(), Some(25.0));
        assert_eq!(state.current, "RepoB");
        assert_eq!(state.sub_count, Some(320));
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NoticeLevel {
    Info,
    Warning,
    Error,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum NoticeSource {
    Inventory,
    Run,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct NoticeLink {
    pub label: String,
    pub path: PathBuf,
}

#[derive(Debug, Clone)]
pub struct Notice {
    pub level: NoticeLevel,
    pub source: NoticeSource,
    pub title: String,
    pub detail: String,
    pub links: Vec<NoticeLink>,
}

/// Turns raw inventory warnings into localized, root-relative notices.
pub fn inventory_notices(locale: Locale, root: &Path, warnings: &[String]) -> Vec<Notice> {
    let relative = |p: &str| {
        libpath::strip_identity_prefix(Path::new(p.trim()), root)
            .map(|r| r.to_string_lossy().replace('\\', "/"))
            .unwrap_or_else(|| p.trim().replace('\\', "/"))
    };
    warnings
        .iter()
        .map(|w| {
            if let Some(list) = w.strip_prefix("Duplicate remote: ") {
                let links: Vec<NoticeLink> = list
                    .split(", ")
                    .map(|raw| NoticeLink {
                        label: relative(raw),
                        path: PathBuf::from(raw.trim()),
                    })
                    .collect();
                let detail = links
                    .iter()
                    .map(|item| item.label.as_str())
                    .collect::<Vec<_>>()
                    .join("\n");
                Notice {
                    level: NoticeLevel::Warning,
                    source: NoticeSource::Inventory,
                    title: locale.text(Text::DuplicateRemote).into(),
                    detail,
                    links,
                }
            } else {
                Notice {
                    level: NoticeLevel::Warning,
                    source: NoticeSource::Inventory,
                    title: redact(w).replace('\\', "/"),
                    detail: String::new(),
                    links: Vec::new(),
                }
            }
        })
        .collect()
}
