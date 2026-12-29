//! OS-owned lifetimes for cancellation, cross-process leases, filesystem policy, and Git process trees.
#[cfg(not(windows))]
mod unix;
#[cfg(windows)]
mod windows;

#[cfg(not(windows))]
use unix as backend;
#[cfg(windows)]
use windows as backend;

pub use backend::{
    Cancellation, NamedMutex, app_config_dir, enable_ansi_stdout, has_seek_penalty,
    high_contrast_enabled, open_folder, open_terminal, run_process, run_process_c_locale,
};

#[cfg(not(windows))]
use unix::UnixLockLease as BackendLockLease;
#[cfg(windows)]
use windows::LockLease as BackendLockLease;

use std::{fs, io, path::Path, time::Duration};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ExitReason {
    Completed,
    TimedOut,
    Canceled,
}

#[derive(Debug)]
pub struct ProcessOutput {
    pub stdout: Vec<u8>,
    pub stderr: Vec<u8>,
    pub code: u32,
    pub reason: ExitReason,
    pub tree_exited: bool,
}

pub trait ProcessLauncher {
    fn execute(
        &self,
        cwd: &Path,
        args: &[String],
        input: &[u8],
        timeout: Duration,
        cancel: &Cancellation,
    ) -> anyhow::Result<ProcessOutput>;

    fn execute_c_locale(
        &self,
        cwd: &Path,
        args: &[String],
        input: &[u8],
        timeout: Duration,
        cancel: &Cancellation,
    ) -> anyhow::Result<ProcessOutput> {
        self.execute(cwd, args, input, timeout, cancel)
    }
}

pub trait LockOwnerProbe {
    fn git_present(&self, admin: &Path) -> anyhow::Result<bool>;
}

pub trait LockDeletionLease {
    fn remove(self) -> anyhow::Result<LockOutcome>;
}

pub trait ProcessMutex: Sized {
    fn acquire_lock(
        prefix: &str,
        path: &Path,
        timeout: Duration,
        cancel: &Cancellation,
    ) -> anyhow::Result<Self>;
}

impl ProcessMutex for NamedMutex {
    fn acquire_lock(
        prefix: &str,
        path: &Path,
        timeout: Duration,
        cancel: &Cancellation,
    ) -> anyhow::Result<Self> {
        Self::acquire(prefix, path, timeout, cancel)
    }
}

pub trait OsIntegration {
    fn open_folder(dir: &Path) -> anyhow::Result<()>;
    fn open_terminal(dir: &Path, kind: &str) -> anyhow::Result<()>;
    fn app_config_dir() -> anyhow::Result<std::path::PathBuf>;
    fn enable_ansi_stdout() -> bool;
}

pub struct HostOs;
impl OsIntegration for HostOs {
    fn open_folder(dir: &Path) -> anyhow::Result<()> {
        open_folder(dir)
    }
    fn open_terminal(dir: &Path, kind: &str) -> anyhow::Result<()> {
        open_terminal(dir, kind)
    }
    fn app_config_dir() -> anyhow::Result<std::path::PathBuf> {
        app_config_dir()
    }
    fn enable_ansi_stdout() -> bool {
        enable_ansi_stdout()
    }
}

pub(crate) struct LockLease(pub(crate) BackendLockLease);

impl LockDeletionLease for LockLease {
    fn remove(self) -> anyhow::Result<LockOutcome> {
        self.0.remove()
    }
}

pub(crate) fn git_present(admin: &Path) -> anyhow::Result<bool> {
    backend::git_present(admin)
}

pub(crate) fn lease_lock(
    admin: &Path,
    path: &Path,
    min_age: Duration,
    observed: bool,
) -> anyhow::Result<Result<LockLease, LockOutcome>> {
    backend::lease_lock(admin, path, min_age, observed)
}

pub(crate) fn is_reparse(meta: &fs::Metadata) -> bool {
    backend::is_reparse(meta)
}

pub(crate) fn is_reparse_dir(meta: &fs::Metadata) -> bool {
    backend::is_reparse_dir(meta)
}

pub(crate) fn clear_readonly_if_needed(path: &Path, meta: &fs::Metadata) -> io::Result<()> {
    backend::clear_readonly_if_needed(path, meta)
}

pub(crate) fn is_sharing_violation(err: &io::Error) -> bool {
    backend::is_sharing_violation(err)
}

pub(crate) fn is_transient_fs_error(err: &io::Error) -> bool {
    backend::is_transient_fs_error(err)
}

pub(crate) fn locking_processes(dir: &Path) -> Vec<String> {
    backend::locking_processes(dir)
}

pub(crate) fn open_exclusive_lock_file(path: &Path) -> io::Result<fs::File> {
    backend::open_exclusive_lock_file(path)
}

pub(crate) const ROLLBACK_MUTEX_PREFIX: &str = backend::ROLLBACK_MUTEX_PREFIX;

pub(crate) fn is_git_override_var(key: &str) -> bool {
    matches!(
        key,
        "GIT_DIR"
            | "GIT_WORK_TREE"
            | "GIT_INDEX_FILE"
            | "GIT_OBJECT_DIRECTORY"
            | "GIT_ALTERNATE_OBJECT_DIRECTORIES"
            | "GIT_COMMON_DIR"
            | "GIT_CONFIG"
            | "GIT_CONFIG_PARAMETERS"
            | "GIT_CONFIG_COUNT"
            | "GIT_CONFIG_GLOBAL"
            | "GIT_CONFIG_SYSTEM"
            | "GIT_NAMESPACE"
            | "GIT_SUPER_PREFIX"
            | "GIT_PREFIX"
            | "GIT_QUARANTINE_PATH"
            | "GIT_SHALLOW_FILE"
            | "GIT_REPLACE_REF_BASE"
            | "GIT_LITERAL_PATHSPECS"
            | "GIT_GLOB_PATHSPECS"
            | "GIT_NOGLOB_PATHSPECS"
            | "GIT_ICASE_PATHSPECS"
            | "GIT_OPTIONAL_LOCKS"
            | "GIT_DISCOVERY_ACROSS_FILESYSTEM"
            | "GIT_CEILING_DIRECTORIES"
            | "GIT_ATTR_SOURCE"
            | "GIT_EXEC_PATH"
            | "GIT_TEMPLATE_DIR"
    ) || key.starts_with("GIT_CONFIG_KEY_")
        || key.starts_with("GIT_CONFIG_VALUE_")
}

#[derive(Clone)]
pub struct GitExecutable(std::path::PathBuf);

impl GitExecutable {
    pub fn resolve() -> anyhow::Result<Self> {
        let name = if cfg!(windows) { "git.exe" } else { "git" };
        let path = std::env::var_os("PATH").unwrap_or_default();
        for dir in std::env::split_paths(&path).filter(|dir| dir.is_absolute()) {
            let file = dir.join(name);
            if file.is_file() {
                return Ok(Self(dunce::canonicalize(file)?));
            }
        }
        anyhow::bail!("{name} was not found on PATH")
    }

    pub fn path(&self) -> &Path {
        &self.0
    }
}

impl ProcessLauncher for GitExecutable {
    fn execute(
        &self,
        cwd: &Path,
        args: &[String],
        input: &[u8],
        timeout: Duration,
        cancel: &Cancellation,
    ) -> anyhow::Result<ProcessOutput> {
        run_process(&self.0, cwd, args, input, timeout, cancel)
    }

    fn execute_c_locale(
        &self,
        cwd: &Path,
        args: &[String],
        input: &[u8],
        timeout: Duration,
        cancel: &Cancellation,
    ) -> anyhow::Result<ProcessOutput> {
        run_process_c_locale(&self.0, cwd, args, input, timeout, cancel)
    }
}

pub use mygitpuller_i18n::LockOutcome;
