use anyhow::Result;
use async_channel::{Receiver, Sender};
use notify_debouncer_mini::{
    DebounceEventResult, Debouncer, new_debouncer,
    notify::{RecommendedWatcher, RecursiveMode},
};
use std::{
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    time::Duration,
};
fn internal(root: &Path, path: &Path) -> bool {
    let Ok(rel) = path.strip_prefix(root) else {
        return true;
    };
    let rel = rel.to_string_lossy().replace('\\', "/").to_lowercase();
    rel == ".mygitpuller"
        || rel.starts_with(".mygitpuller/removed")
        || rel.starts_with(".mygitpuller/trash")
        || rel.starts_with(".mygitpuller/run-state.json")
        || rel.starts_with(".mygitpuller/rollback-exclusions-v1.json")
        || rel.ends_with(".tmp")
        || rel.starts_with(".git_repo_cache.json")
        || (!rel.contains('/')
            && rel.starts_with("git_update_report")
            && (rel.contains(".md") || rel.contains(".json")))
}
pub struct MutationGuard(Arc<Mutex<Vec<PathBuf>>>);
impl Drop for MutationGuard {
    fn drop(&mut self) {
        self.0.lock().unwrap().clear()
    }
}
pub struct InventoryWatcher {
    _debouncer: Debouncer<RecommendedWatcher>,
    suppressed: Arc<Mutex<Vec<PathBuf>>>,
}
impl InventoryWatcher {
    pub fn begin(&self, paths: Vec<PathBuf>) -> MutationGuard {
        *self.suppressed.lock().unwrap() = paths;
        MutationGuard(self.suppressed.clone())
    }
    pub fn new(root: &Path) -> Result<(Self, Receiver<Result<(), String>>)> {
        let (tx, rx): (Sender<Result<(), String>>, _) = async_channel::bounded(1);
        let dir = root.to_owned();
        let suppressed = Arc::new(Mutex::new(Vec::<PathBuf>::new()));
        let paths = suppressed.clone();
        let mut watch = new_debouncer(
            Duration::from_millis(250),
            move |events: DebounceEventResult| {
                let result = match events {
                    Err(e) => Err(e.to_string()),
                    Ok(events) => {
                        let guard = paths.lock().unwrap();
                        if !events.iter().any(|e| {
                            !internal(&dir, &e.path) && !guard.iter().any(|p| e.path.starts_with(p))
                        }) {
                            return;
                        }
                        Ok(())
                    }
                };
                let _ = tx.try_send(result);
            },
        )?;
        watch.watcher().watch(root, RecursiveMode::Recursive)?;
        Ok((
            Self {
                _debouncer: watch,
                suppressed,
            },
            rx,
        ))
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn watcher_filters_app_owned_output() {
        let root = Path::new("library");
        for p in [
            ".mygitpuller/run-state.json",
            ".mygitpuller/removed/category/repo",
            "git_update_report-123.md",
            "repo/a.tmp",
        ] {
            assert!(internal(root, &root.join(p)))
        }
        for p in ["repo/.git/HEAD", ".mygitpuller/config.json", "another"] {
            assert!(!internal(root, &root.join(p)))
        }
    }
}
