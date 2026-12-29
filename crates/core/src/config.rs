use crate::{
    SyncMode, path,
    platform::{self, Cancellation, NamedMutex},
};
use anyhow::{Context, Result, ensure};
use serde::{Deserialize, Deserializer, Serialize, de::DeserializeOwned};
use std::{
    collections::BTreeMap,
    fs::{self, File},
    io::{self, Write},
    path::{Path, PathBuf},
    thread,
    time::{Duration, Instant},
};

pub fn read_json<T: DeserializeOwned>(path: &Path) -> Result<Option<T>> {
    let bytes = match fs::read(path) {
        Ok(v) => v,
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e).with_context(|| path.display().to_string()),
    };
    Ok(Some(
        serde_json::from_slice(bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes))
            .with_context(|| format!("Invalid JSON: {}", path.display()))?,
    ))
}
pub fn atomic(path: &Path, bytes: &[u8]) -> Result<()> {
    let parent = path.parent().context("Missing parent directory")?;
    fs::create_dir_all(parent)?;
    let mut tmp = tempfile::Builder::new()
        .prefix(".mygitpuller-")
        .suffix(".tmp")
        .tempfile_in(parent)?;
    tmp.write_all(bytes)?;
    tmp.as_file().sync_all()?;
    let start = Instant::now();
    loop {
        match tmp.persist(path) {
            Ok(_) => return Ok(()),
            Err(e)
                if platform::is_sharing_violation(&e.error)
                    && start.elapsed() < Duration::from_secs(1) =>
            {
                tmp = e.file;
                thread::sleep(Duration::from_millis(30));
            }
            Err(e) => return Err(e.error).with_context(|| format!("Saving {}", path.display())),
        }
    }
}
pub fn save_json<T: Serialize>(path: &Path, value: &T) -> Result<()> {
    atomic(path, &serde_json::to_vec_pretty(value)?)
}

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(default, rename_all = "camelCase")]
pub struct Options {
    pub max_degree_of_parallelism: i64,
    pub git_timeout_milliseconds: i64,
    pub init_missing_submodules: bool,
    pub sync_all_branches: bool,
    pub clean_untracked: bool,
    pub force_sync: bool,
    pub pull_ff_only: bool,
    pub stale_git_lock_cleanup: bool,
    pub stale_git_lock_age: String,
    pub verbose_report: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub mode: Option<SyncMode>,
    pub keep_reports: usize,
    pub ssh_host_mappings: BTreeMap<String, String>,
    #[serde(flatten)]
    pub extra: BTreeMap<String, serde_json::Value>,
}
impl Default for Options {
    fn default() -> Self {
        Self {
            max_degree_of_parallelism: 6,
            git_timeout_milliseconds: 60000,
            init_missing_submodules: true,
            sync_all_branches: true,
            clean_untracked: true,
            force_sync: true,
            pull_ff_only: true,
            stale_git_lock_cleanup: true,
            stale_git_lock_age: "00:10:00".into(),
            verbose_report: false,
            mode: None,
            keep_reports: 30,
            ssh_host_mappings: BTreeMap::new(),
            extra: BTreeMap::new(),
        }
    }
}
impl Options {
    pub fn sync_mode(&self) -> SyncMode {
        self.mode.unwrap_or(if !self.pull_ff_only {
            SyncMode::FetchOnly
        } else if self.force_sync {
            SyncMode::ForceMirror
        } else {
            SyncMode::SafeFastForward
        })
    }
    pub fn timeout(&self) -> Duration {
        Duration::from_millis(self.git_timeout_milliseconds.clamp(1, i32::MAX as i64) as u64)
    }
    pub fn lock_age(&self) -> Result<Duration> {
        let parse = || -> Option<Duration> {
            let fields: Vec<_> = self.stale_git_lock_age.split(':').collect();
            let [h, m, s] = fields.as_slice() else {
                return None;
            };
            let (d, h) = h.split_once('.').unwrap_or(("0", h));
            let seconds = s.parse::<f64>().ok()?;
            let minutes = m.parse::<u32>().ok()?;
            let hours = h.parse::<u32>().ok()?;
            if !(0.0..60.0).contains(&seconds) || minutes >= 60 || hours >= 24 {
                return None;
            }
            Duration::try_from_secs_f64(
                d.parse::<u32>().ok()? as f64 * 86400.
                    + f64::from(hours * 3600 + minutes * 60)
                    + seconds,
            )
            .ok()
        };
        parse().context("Invalid staleGitLockAge")
    }
    pub fn validate(&mut self) -> Result<()> {
        self.max_degree_of_parallelism = self.max_degree_of_parallelism.clamp(1, 128);
        self.git_timeout_milliseconds = self.git_timeout_milliseconds.clamp(1, i32::MAX as i64);
        self.lock_age()?;
        Ok(())
    }
}
fn options_or_default<'de, D: Deserializer<'de>>(d: D) -> Result<Options, D::Error> {
    Ok(Option::<Options>::deserialize(d)?.unwrap_or_default())
}
fn list<'de, D: Deserializer<'de>, T: Deserialize<'de>>(d: D) -> Result<Vec<T>, D::Error> {
    Ok(Option::<Vec<Option<T>>>::deserialize(d)?
        .unwrap_or_default()
        .into_iter()
        .flatten()
        .collect())
}
#[derive(Debug, Clone, Default, Deserialize, Serialize)]
#[serde(default, rename_all = "camelCase")]
pub struct LibraryConfig {
    pub library_root: PathBuf,
    #[serde(deserialize_with = "list")]
    pub categories: Vec<String>,
    #[serde(deserialize_with = "list")]
    pub excluded_paths: Vec<String>,
    #[serde(deserialize_with = "list")]
    pub repositories: Vec<RepositoryRecord>,
    #[serde(deserialize_with = "list")]
    pub removed_repositories: Vec<RemovedRecord>,
    #[serde(deserialize_with = "options_or_default")]
    pub default_options: Options,
    #[serde(flatten)]
    pub extra: BTreeMap<String, serde_json::Value>,
}
#[derive(Debug, Clone, Default, Deserialize, Serialize)]
#[serde(default, rename_all = "camelCase")]
pub struct RepositoryRecord {
    pub name: String,
    pub path: PathBuf,
    pub category: String,
    pub remote_url: Option<String>,
}
#[derive(Debug, Clone, Default, Deserialize, Serialize)]
#[serde(default, rename_all = "camelCase")]
pub struct RemovedRecord {
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub delete_pending: bool,
    pub name: String,
    pub original_path: PathBuf,
    pub removed_path: PathBuf,
    pub category: String,
    pub remote_url: Option<String>,
    pub removed_at: String,
}

pub fn state_path(root: &Path, file: &str) -> Result<PathBuf> {
    path::below(root, &Path::new(".mygitpuller").join(file))
}
impl LibraryConfig {
    pub fn load(root: &Path) -> Result<Self> {
        let root = path::CanonicalPath::existing(root)?;
        let file = state_path(root.as_path(), "config.json")?;
        let mut conf: Self = read_json(&file)?.unwrap_or_default();
        conf.library_root = root.as_path().into();
        conf.excluded_paths =
            path::exclusions(&conf.excluded_paths).with_context(|| file.display().to_string())?;
        conf.default_options.validate()?;
        Ok(conf)
    }
    /// Caller holds the root lease across the read/edit/save transaction.
    pub fn save(&self, cancel: &Cancellation) -> Result<()> {
        let root = &self.library_root;
        let existing = Self::load(root)?;
        let mut next = self.clone();
        next.excluded_paths = path::exclusions(&next.excluded_paths)?;
        next.default_options.validate()?;
        if let Some(mode) = next.default_options.mode {
            next.default_options.force_sync = mode == SyncMode::ForceMirror;
            next.default_options.pull_ff_only = mode != SyncMode::FetchOnly;
        }
        let mut history = existing.excluded_paths;
        history.extend(next.excluded_paths.iter().cloned());
        preserve_exclusions(root, &history, next.default_options.timeout(), cancel)?;
        cancel.check()?;
        save_json(&state_path(root, "config.json")?, &next)
    }
}

#[derive(Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RollbackManifest {
    pub schema_version: u32,
    pub excluded_paths: Vec<String>,
}
fn manifest_lease(path: &Path, timeout: Duration, cancel: &Cancellation) -> Result<File> {
    let start = Instant::now();
    loop {
        cancel.check()?;
        match platform::open_exclusive_lock_file(path) {
            Ok(file) => return Ok(file),
            Err(e) if platform::is_sharing_violation(&e) && start.elapsed() < timeout => {
                cancel.wait(Duration::from_millis(20));
            }
            Err(e) => return Err(e).with_context(|| path.display().to_string()),
        }
    }
}
pub fn preserve_exclusions(
    root: &Path,
    paths: &[String],
    timeout: Duration,
    cancel: &Cancellation,
) -> Result<()> {
    cancel.check()?;
    let file = state_path(root, "rollback-exclusions-v1.json")?;
    let paths = path::exclusions(paths)?;
    if paths.is_empty() && !file.try_exists()? {
        return Ok(());
    }
    let _guard = NamedMutex::acquire(platform::ROLLBACK_MUTEX_PREFIX, root, timeout, cancel)?;
    fs::create_dir_all(file.parent().unwrap())?;
    let _lock = manifest_lease(
        &state_path(root, "rollback-exclusions-v1.json.lock")?,
        timeout,
        cancel,
    )?;
    let previous: Option<RollbackManifest> = read_json(&file)?;
    let mut union = vec![];
    if let Some(old) = &previous {
        ensure!(
            old.schema_version == 1,
            "Unsupported rollback manifest: {}",
            file.display()
        );
        union.extend_from_slice(&old.excluded_paths);
    }
    union.extend(paths);
    let union = path::exclusions(&union)?;
    if previous.as_ref().is_some_and(|p| p.excluded_paths == union) {
        return Ok(());
    }
    cancel.check()?;
    save_json(
        &file,
        &RollbackManifest {
            schema_version: 1,
            excluded_paths: union,
        },
    )
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct AppSettings {
    #[serde(alias = "SelectedLibraryRoot")]
    pub selected_library_root: Option<PathBuf>,
    #[serde(alias = "RecentLibraryRoots")]
    pub recent_library_roots: Vec<PathBuf>,
    pub language: Option<String>,
    pub theme: Option<String>,
    pub sidebar_ratio: Option<f32>,
    pub detail_ratio: Option<f32>,
    pub window_size: Option<[f32; 2]>,
    /// `compact` or `default` row density for the repository table.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub table_density: Option<String>,
    /// Show the ahead/behind column (hidden by default for mirror backups).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub show_ahead_behind: Option<bool>,
    /// Preferred terminal launcher (`ask`, `Windows Terminal`, `PowerShell`, `PowerShell 7`, `Git Bash`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub default_terminal: Option<String>,
    /// Local parallel workers for library scanning/inspection (`None` = auto, `1..=64`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub scan_workers: Option<usize>,
    /// Application diagnostic log verbosity (`warn`, `info`, `debug`).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub log_level: Option<String>,
    /// The user confirmed once that force mirror discards local changes.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub force_mirror_acknowledged: bool,
    /// Category tree nodes the user collapsed.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub collapsed_categories: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub map_view: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub map_sort: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub panel_wide: Option<bool>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub panel_folds: Vec<String>,
}
impl AppSettings {
    pub fn file() -> Result<PathBuf> {
        Ok(platform::app_config_dir()?.join("appsettings.json"))
    }
    pub fn load() -> Result<Self> {
        Ok(read_json(&Self::file()?)?.unwrap_or_default())
    }
    pub fn save(&self) -> Result<()> {
        save_json(&Self::file()?, self)
    }
    pub fn select(&mut self, root: &Path) {
        self.selected_library_root = Some(root.into());
        self.recent_library_roots
            .retain(|p| path::identity(p) != path::identity(root));
        self.recent_library_roots.insert(0, root.into());
        self.recent_library_roots.truncate(12);
    }

    /// Resolves the worker count used for local library scanning and status inspection.
    pub fn effective_scan_workers(&self) -> usize {
        self.effective_scan_workers_for(None)
    }

    /// Resolves scan worker count for `root`, automatically capping rotational HDDs
    /// to avoid mechanical seek thrashing when `scan_workers` is set to auto (`None`).
    pub fn effective_scan_workers_for(&self, root: Option<&Path>) -> usize {
        if let Some(n) = self.scan_workers {
            return n.clamp(1, 64);
        }
        if root.and_then(platform::has_seek_penalty) == Some(true) {
            return 2;
        }
        std::thread::available_parallelism().map_or(6, |n| n.get().clamp(4, 12))
    }

    /// Resolves the application diagnostic log level (defaults to `Info`).
    pub fn effective_log_level(&self) -> crate::logging::LogLevel {
        self.log_level
            .as_deref()
            .and_then(|s| s.parse().ok())
            .unwrap_or_default()
    }
}
