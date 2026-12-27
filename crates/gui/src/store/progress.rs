use super::Loaded;
use crate::table;
use mygitpuller_core::{
    inventory::ScanProgress, path as libpath, redact::redact, runner::Progress, sync::SyncStep,
};
use mygitpuller_i18n::{Locale, Text};
use std::{
    collections::{BTreeMap, BTreeSet},
    path::{Path, PathBuf},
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

/// Progress events delivered from background jobs to the UI thread.
pub enum UiProgress {
    Cached(Box<Loaded>),
    Scan(ScanProgress),
    Run(Progress),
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
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct ProgressState {
    pub phase: Phase,
    pub done: usize,
    pub total: usize,
    pub current: String,
    /// Currently running repositories keyed by `libpath::identity(&path)` -> `(name, step)`.
    pub active: BTreeMap<String, (String, SyncStep)>,
    /// Repositories queued in the active sync batch, keyed by `libpath::identity(&path)`.
    pub queued: BTreeSet<String>,
}

impl ProgressState {
    pub fn apply(&mut self, event: &UiProgress) {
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
            }
            UiProgress::Run(Progress::Started { path, name }) => {
                self.phase = Phase::Syncing;
                self.current = name.clone();
                let id = libpath::identity(path);
                self.queued.remove(&id);
                self.active.insert(id, (name.clone(), SyncStep::LockCheck));
            }
            UiProgress::Run(Progress::Step { path, name, step }) => {
                self.phase = Phase::Syncing;
                self.current = name.clone();
                let id = libpath::identity(path);
                self.queued.remove(&id);
                self.active.insert(id, (name.clone(), *step));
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
            }
        }
    }

    pub fn live_state(&self, path: &Path) -> Option<table::LiveState> {
        let id = libpath::identity(path);
        if let Some((_, step)) = self.active.get(&id) {
            Some(table::LiveState::Running(*step))
        } else if self.queued.contains(&id) {
            Some(table::LiveState::Queued)
        } else {
            None
        }
    }

    pub fn active_summary(&self, locale: Locale) -> Option<String> {
        if self.active.is_empty() {
            return None;
        }
        let items: Vec<String> = self
            .active
            .values()
            .map(|(name, step)| format!("{name} ({})", locale.sync_step(*step)))
            .collect();
        Some(locale.active_workers(items.len(), &items))
    }

    /// Fraction in `0..=100` when the amount of work is known.
    pub fn percent(&self) -> Option<f32> {
        matches!(self.phase, Phase::Inspecting | Phase::Syncing)
            .then_some(())
            .filter(|_| self.total > 0)
            .map(|_| 100. * self.done.min(self.total) as f32 / self.total as f32)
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
