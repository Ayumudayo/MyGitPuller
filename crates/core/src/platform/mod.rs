//! OS-owned lifetimes for cancellation, cross-process leases and Git process trees.
#[cfg(windows)]
mod windows;
#[cfg(windows)]
pub use windows::{Cancellation, NamedMutex, open_folder, open_terminal, run_process};

#[cfg(windows)]
pub(crate) use windows::{git_present, lease_lock};

use std::{path::Path, time::Duration};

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
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub enum LockOutcome {
    Candidate,
    Removed,
    RetainedActiveOwner,
    RetainedAgeGated,
    RetainedUnknownOwner,
    IncompleteScan,
}
