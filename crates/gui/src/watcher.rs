use anyhow::Result;
use async_channel::{Receiver, Sender};
use mygitpuller_core::path as libpath;
use notify_debouncer_mini::{
    DebounceEventResult, Debouncer, new_debouncer,
    notify::{RecommendedWatcher, RecursiveMode},
};
use std::{
    fs,
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    time::{Duration, Instant, SystemTime},
};

/// Grace period after a `MutationGuard` drops to absorb delayed Windows
/// `ReadDirectoryChangesW` + `notify_debouncer_mini` batches (e.g. after moving
/// a multi-thousand-file repository directory on an HDD).
const POST_DROP_GRACE: Duration = Duration::from_millis(2500);

type FileStamp = (SystemTime, u64);

fn read_file_stamp(path: &Path) -> Option<FileStamp> {
    let meta = fs::metadata(path).ok()?;
    Some((meta.modified().ok()?, meta.len()))
}

fn internal(root: &Path, path: &Path) -> bool {
    let Some(rel_path) = libpath::strip_identity_prefix(path, root) else {
        return true;
    };
    let rel = rel_path
        .to_string_lossy()
        .replace('\\', "/")
        .to_ascii_lowercase();
    rel.is_empty()
        || rel == ".mygitpuller"
        || rel.starts_with(".mygitpuller/removed")
        || rel.starts_with(".mygitpuller/trash")
        || rel.starts_with(".mygitpuller/staging")
        || rel.starts_with(".mygitpuller/run-state.json")
        || rel.starts_with(".mygitpuller/inventory-cache.json")
        || rel.starts_with(".mygitpuller/rollback-exclusions-v1.json")
        || rel.ends_with(".tmp")
        || rel.starts_with(".git_repo_cache.json")
        || (!rel.contains('/')
            && rel.starts_with("git_update_report")
            && (rel.ends_with(".md") || rel.ends_with(".json") || rel.ends_with(".csv")))
}

fn is_library_config(root: &Path, path: &Path) -> bool {
    libpath::strip_identity_prefix(path, root).is_some_and(|rel| {
        rel.to_string_lossy()
            .replace('\\', "/")
            .eq_ignore_ascii_case(".mygitpuller/config.json")
    })
}

struct SuppressedEntry {
    guard_id: u64,
    identity: String,
    exact_only: bool,
    expiry: Option<Instant>,
}

fn identity_matches_prefix(event_id: &str, prefix_id: &str) -> bool {
    event_id == prefix_id || event_id.starts_with(&format!("{prefix_id}/"))
}

fn should_suppress_event(
    entries: &mut Vec<SuppressedEntry>,
    root: &Path,
    known_config_stamp: Option<FileStamp>,
    event_path: &Path,
    now: Instant,
) -> bool {
    entries.retain(|e| e.expiry.is_none_or(|exp| exp > now));
    if internal(root, event_path) {
        return true;
    }
    if is_library_config(root, event_path)
        && let Some(expected) = known_config_stamp
        && read_file_stamp(event_path) == Some(expected)
    {
        return true;
    }
    let id = libpath::identity(event_path);
    entries.iter().any(|e| {
        if e.exact_only {
            id == e.identity
        } else {
            identity_matches_prefix(&id, &e.identity)
        }
    })
}

pub struct MutationGuard {
    id: u64,
    entries: Arc<Mutex<Vec<SuppressedEntry>>>,
    config_path: Option<PathBuf>,
    known_config_stamp: Arc<Mutex<Option<FileStamp>>>,
}

impl Drop for MutationGuard {
    fn drop(&mut self) {
        if let Some(cfg) = &self.config_path {
            *self.known_config_stamp.lock().unwrap() = read_file_stamp(cfg);
        }
        let deadline = Instant::now() + POST_DROP_GRACE;
        let mut guard = self.entries.lock().unwrap();
        for entry in guard.iter_mut() {
            if entry.guard_id == self.id && entry.expiry.is_none() {
                entry.expiry = Some(deadline);
            }
        }
    }
}

pub struct InventoryWatcher {
    _debouncer: Debouncer<RecommendedWatcher>,
    root: PathBuf,
    suppressed: Arc<Mutex<Vec<SuppressedEntry>>>,
    known_config_stamp: Arc<Mutex<Option<FileStamp>>>,
    next_id: Arc<Mutex<u64>>,
}

pub type WatchEvent = Result<Vec<PathBuf>, String>;

impl InventoryWatcher {
    pub fn begin(&self, paths: Vec<PathBuf>) -> MutationGuard {
        self.begin_with_exact(paths, Vec::new())
    }

    /// Suppresses `subtree_paths` (including descendants) and `exact_paths`
    /// (only exact directory/file matches, without suppressing sibling children).
    pub fn begin_with_exact(
        &self,
        subtree_paths: Vec<PathBuf>,
        exact_paths: Vec<PathBuf>,
    ) -> MutationGuard {
        let mut id_guard = self.next_id.lock().unwrap();
        *id_guard += 1;
        let id = *id_guard;
        drop(id_guard);

        let cfg_path = self.root.join(".mygitpuller").join("config.json");
        let cfg_id = libpath::identity(&cfg_path);
        let touches_config = subtree_paths
            .iter()
            .any(|p| identity_matches_prefix(&cfg_id, &libpath::identity(p)))
            || exact_paths.iter().any(|p| libpath::identity(p) == cfg_id);

        let mut list = self.suppressed.lock().unwrap();
        for p in subtree_paths {
            list.push(SuppressedEntry {
                guard_id: id,
                identity: libpath::identity(&p),
                exact_only: false,
                expiry: None,
            });
        }
        for p in exact_paths {
            list.push(SuppressedEntry {
                guard_id: id,
                identity: libpath::identity(&p),
                exact_only: true,
                expiry: None,
            });
        }
        MutationGuard {
            id,
            entries: self.suppressed.clone(),
            config_path: touches_config.then_some(cfg_path),
            known_config_stamp: self.known_config_stamp.clone(),
        }
    }

    pub fn new(root: &Path) -> Result<(Self, Receiver<WatchEvent>)> {
        let (tx, rx): (Sender<WatchEvent>, _) = async_channel::bounded(32);
        let dir = root.to_owned();
        let suppressed = Arc::new(Mutex::new(Vec::<SuppressedEntry>::new()));
        let entries = suppressed.clone();
        let initial_config_stamp = read_file_stamp(&root.join(".mygitpuller").join("config.json"));
        let known_config_stamp = Arc::new(Mutex::new(initial_config_stamp));
        let stamp_ref = known_config_stamp.clone();
        let mut watch = new_debouncer(
            Duration::from_millis(250),
            move |events: DebounceEventResult| {
                let result = match events {
                    Err(e) => {
                        tracing::warn!(error = %e, "filesystem watcher reported error");
                        Err(e.to_string())
                    }
                    Ok(events) => {
                        let now = Instant::now();
                        let cfg_stamp = *stamp_ref.lock().unwrap();
                        let mut guard = entries.lock().unwrap();
                        let total = events.len();
                        let changed: Vec<PathBuf> = events
                            .into_iter()
                            .filter(|e| {
                                !should_suppress_event(&mut guard, &dir, cfg_stamp, &e.path, now)
                            })
                            .map(|e| e.path)
                            .collect();
                        if changed.is_empty() {
                            return;
                        }
                        let sample: Vec<String> = changed
                            .iter()
                            .take(5)
                            .map(|p| {
                                libpath::strip_identity_prefix(p, &dir)
                                    .map(|r| r.display().to_string())
                                    .unwrap_or_else(|| p.display().to_string())
                            })
                            .collect();
                        tracing::debug!(
                            total_events = total,
                            unsuppressed = changed.len(),
                            sample = %sample.join(", "),
                            "filesystem watcher emitted external change batch"
                        );
                        Ok(changed)
                    }
                };
                let _ = tx.try_send(result);
            },
        )?;
        watch.watcher().watch(root, RecursiveMode::Recursive)?;
        tracing::debug!(root = %root.display(), "filesystem watcher started");
        Ok((
            Self {
                _debouncer: watch,
                root: root.to_owned(),
                suppressed,
                known_config_stamp,
                next_id: Arc::default(),
            },
            rx,
        ))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn watcher_filters_app_owned_output_case_insensitively() {
        let root = Path::new("C:\\Library");
        assert!(internal(root, root));
        for p in [
            ".mygitpuller",
            ".mygitpuller/run-state.json",
            ".mygitpuller/inventory-cache.json",
            ".mygitpuller/removed/category/repo",
            ".mygitpuller/staging/clone-123/checkout/.git/HEAD",
            "git_update_report-123.md",
            "git_update_report-123.csv",
            "git_update_report-123.export.json",
            "repo/a.tmp",
        ] {
            let candidate = PathBuf::from("c:\\library").join(p);
            assert!(internal(root, &candidate), "expected internal: {p}");
        }
        for p in ["repo/.git/HEAD", ".mygitpuller/config.json", "another"] {
            assert!(!internal(root, &root.join(p)), "expected external: {p}");
        }
    }

    #[test]
    fn mutation_guard_retains_suppression_across_debounce_grace_window() {
        let root = Path::new("C:\\Library");
        let entries = Arc::new(Mutex::new(vec![
            SuppressedEntry {
                guard_id: 1,
                identity: libpath::identity(&root.join(".mygitpuller/config.json")),
                exact_only: false,
                expiry: None,
            },
            SuppressedEntry {
                guard_id: 1,
                identity: libpath::identity(&root.join("Dalamud Plugins")),
                exact_only: true,
                expiry: None,
            },
        ]));
        let known_stamp = Arc::new(Mutex::new(None));
        let guard = MutationGuard {
            id: 1,
            entries: entries.clone(),
            config_path: None,
            known_config_stamp: known_stamp,
        };
        assert!(should_suppress_event(
            &mut entries.lock().unwrap(),
            root,
            None,
            &root.join(".mygitpuller/config.json"),
            Instant::now(),
        ));
        // Exact parent suppression suppresses the parent dir itself, but NOT sibling repos inside it.
        assert!(should_suppress_event(
            &mut entries.lock().unwrap(),
            root,
            None,
            &root.join("Dalamud Plugins"),
            Instant::now(),
        ));
        assert!(!should_suppress_event(
            &mut entries.lock().unwrap(),
            root,
            None,
            &root.join("Dalamud Plugins/OtherRepo/.git/HEAD"),
            Instant::now(),
        ));
        drop(guard);
        let now = Instant::now();
        // Inside post-drop 2500ms grace window: still suppressed.
        assert!(should_suppress_event(
            &mut entries.lock().unwrap(),
            root,
            None,
            &root.join(".mygitpuller/config.json"),
            now + Duration::from_millis(1800),
        ));
        // After grace window expires: no longer suppressed.
        assert!(!should_suppress_event(
            &mut entries.lock().unwrap(),
            root,
            None,
            &root.join(".mygitpuller/config.json"),
            now + Duration::from_millis(2700),
        ));
    }

    #[test]
    fn known_config_stamp_suppresses_delayed_self_write_even_after_grace_expires() {
        let tmp = tempfile::tempdir().unwrap();
        let root = tmp.path();
        let cfg_dir = root.join(".mygitpuller");
        fs::create_dir_all(&cfg_dir).unwrap();
        let cfg = cfg_dir.join("config.json");
        fs::write(&cfg, "{\"v\":1}").unwrap();
        let stamp = read_file_stamp(&cfg);
        let mut entries = Vec::new();
        assert!(should_suppress_event(
            &mut entries,
            root,
            stamp,
            &cfg,
            Instant::now(),
        ));
        // External edit changes length/mtime -> no longer suppressed.
        fs::write(&cfg, "{\"v\":1,\"external\":true}").unwrap();
        assert!(!should_suppress_event(
            &mut entries,
            root,
            stamp,
            &cfg,
            Instant::now(),
        ));
    }
}
