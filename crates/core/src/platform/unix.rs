use super::{ExitReason, LockLease, LockOwnerProbe, ProcessOutput};
use crate::platform::LockOutcome;
use anyhow::{Context, Result, bail};
use std::{
    fs::{self, File, OpenOptions},
    io,
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant, SystemTime},
};

#[derive(Clone, Debug)]
pub struct Cancellation {
    interrupted: Arc<AtomicBool>,
    signal: Arc<(Mutex<()>, Condvar)>,
}

impl Cancellation {
    pub fn new() -> Result<Self> {
        Ok(Self {
            interrupted: Arc::default(),
            signal: Arc::new((Mutex::new(()), Condvar::new())),
        })
    }

    pub fn cancel(&self) {
        self.interrupted.store(true, Ordering::Release);
        let (_guard, cvar) = &*self.signal;
        cvar.notify_all();
    }

    pub fn is_canceled(&self) -> bool {
        self.interrupted.load(Ordering::Acquire)
    }

    pub(crate) fn interrupt_flag(&self) -> Arc<AtomicBool> {
        self.interrupted.clone()
    }

    pub fn wait(&self, timeout: Duration) -> bool {
        if self.is_canceled() {
            return true;
        }
        let (lock, cvar) = &*self.signal;
        let guard = lock.lock().unwrap();
        let _ = cvar.wait_timeout(guard, timeout);
        self.is_canceled()
    }

    pub fn check(&self) -> Result<()> {
        anyhow::ensure!(!self.is_canceled(), "Canceled");
        Ok(())
    }
}

pub struct NamedMutex {
    path: PathBuf,
    pub abandoned: bool,
}

impl NamedMutex {
    pub fn acquire(
        prefix: &str,
        path: &Path,
        timeout: Duration,
        cancel: &Cancellation,
    ) -> Result<Self> {
        use sha2::{Digest, Sha256};
        let canonical = dunce::canonicalize(path)?;
        let hash = format!(
            "{:X}",
            Sha256::digest(canonical.to_string_lossy().as_bytes())
        );
        let dir = std::env::temp_dir().join("mygitpuller-locks");
        fs::create_dir_all(&dir)?;
        let lock_path = dir.join(format!("{}{hash}.lock", prefix.replace(['\\', '/'], "_")));
        let deadline = Instant::now() + timeout;
        loop {
            cancel.check()?;
            match OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(&lock_path)
            {
                Ok(_) => {
                    return Ok(Self {
                        path: lock_path,
                        abandoned: false,
                    });
                }
                Err(e) if e.kind() == io::ErrorKind::AlreadyExists => {
                    if Instant::now() >= deadline {
                        bail!("Timed out waiting for {}", path.display());
                    }
                    cancel.wait(Duration::from_millis(25));
                }
                Err(e) => return Err(e.into()),
            }
        }
    }
}

impl Drop for NamedMutex {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.path);
    }
}

pub(crate) struct UnixLockLease {
    path: PathBuf,
}

impl super::LockDeletionLease for UnixLockLease {
    fn remove(self) -> Result<LockOutcome> {
        match fs::remove_file(&self.path) {
            Ok(()) => Ok(LockOutcome::Removed),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(LockOutcome::Removed),
            Err(e) => Err(e.into()),
        }
    }
}

pub(crate) fn lease_lock(
    admin: &Path,
    path: &Path,
    min_age: Duration,
    observed: bool,
) -> Result<Result<LockLease, LockOutcome>> {
    let rel = path.strip_prefix(admin)?;
    anyhow::ensure!(
        rel.extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("lock")),
        "Not a lock file"
    );
    let meta = fs::symlink_metadata(path)?;
    if !meta.is_file() || meta.file_type().is_symlink() {
        return Ok(Err(LockOutcome::RetainedUnknownOwner));
    }
    if !observed
        && SystemTime::now()
            .duration_since(meta.modified()?)
            .unwrap_or_default()
            < min_age
    {
        return Ok(Err(LockOutcome::RetainedAgeGated));
    }
    Ok(Ok(LockLease(UnixLockLease {
        path: path.to_owned(),
    })))
}

pub(crate) fn git_present(_admin: &Path) -> Result<bool> {
    Ok(false)
}

pub(crate) struct UnixLockProbe;
impl LockOwnerProbe for UnixLockProbe {
    fn git_present(&self, admin: &Path) -> Result<bool> {
        git_present(admin)
    }
}

pub fn run_process(
    exe: &Path,
    cwd: &Path,
    args: &[String],
    input: &[u8],
    timeout: Duration,
    cancel: &Cancellation,
) -> Result<ProcessOutput> {
    run_process_with_env(exe, cwd, args, input, timeout, cancel, false)
}

pub fn run_process_c_locale(
    exe: &Path,
    cwd: &Path,
    args: &[String],
    input: &[u8],
    timeout: Duration,
    cancel: &Cancellation,
) -> Result<ProcessOutput> {
    run_process_with_env(exe, cwd, args, input, timeout, cancel, true)
}

fn run_process_with_env(
    exe: &Path,
    cwd: &Path,
    args: &[String],
    input: &[u8],
    timeout: Duration,
    cancel: &Cancellation,
    c_locale: bool,
) -> Result<ProcessOutput> {
    cancel.check()?;
    let mut cmd = Command::new(exe);
    cmd.current_dir(cwd)
        .args(args)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    for (k, _) in std::env::vars_os() {
        let upper = k.to_string_lossy().to_ascii_uppercase();
        if super::is_git_override_var(&upper) {
            cmd.env_remove(k);
        }
    }
    if c_locale {
        cmd.env_remove("LANGUAGE")
            .env_remove("LANG")
            .env_remove("LC_MESSAGES")
            .env("LC_ALL", "C");
    }
    cmd.env("GIT_TERMINAL_PROMPT", "0")
        .env("GCM_INTERACTIVE", "never");
    let mut child = cmd.spawn()?;
    let out = child.stdout.take().map(|mut pipe| {
        std::thread::spawn(move || {
            use io::Read;
            let mut buf = Vec::new();
            pipe.read_to_end(&mut buf).map(|_| buf)
        })
    });
    let err = child.stderr.take().map(|mut pipe| {
        std::thread::spawn(move || {
            use io::Read;
            let mut buf = Vec::new();
            pipe.read_to_end(&mut buf).map(|_| buf)
        })
    });
    let writer = child.stdin.take().map(|mut pipe| {
        let data = input.to_vec();
        std::thread::spawn(move || {
            use io::Write;
            pipe.write_all(&data)
        })
    });
    let started = Instant::now();
    let (reason, status) = loop {
        if cancel.is_canceled() {
            let _ = child.kill();
            break (ExitReason::Canceled, child.wait()?);
        }
        if let Some(status) = child.try_wait()? {
            break (ExitReason::Completed, status);
        }
        if started.elapsed() >= timeout {
            let _ = child.kill();
            break (ExitReason::TimedOut, child.wait()?);
        }
        cancel.wait(Duration::from_millis(10));
    };
    let stdout = out
        .map(|h| {
            h.join()
                .map_err(|_| anyhow::anyhow!("Git stdout pipe worker panicked"))?
                .context("Git stdout pipe I/O")
        })
        .transpose()?
        .unwrap_or_default();
    let stderr = err
        .map(|h| {
            h.join()
                .map_err(|_| anyhow::anyhow!("Git stderr pipe worker panicked"))?
                .context("Git stderr pipe I/O")
        })
        .transpose()?
        .unwrap_or_default();
    let written = writer
        .map(|h| {
            h.join()
                .map_err(|_| anyhow::anyhow!("Git stdin pipe worker panicked"))?
                .context("Git stdin pipe I/O")
        })
        .transpose();
    let code = status.code().unwrap_or(1) as u32;
    if let Err(e) = written
        && code == 0
        && reason == ExitReason::Completed
    {
        bail!("Git stdin: {e:#}");
    }
    Ok(ProcessOutput {
        stdout,
        stderr,
        code,
        reason,
        tree_exited: true,
    })
}

pub fn open_folder(dir: &Path) -> Result<()> {
    anyhow::ensure!(dir.is_dir(), "Folder does not exist");
    Command::new("xdg-open").arg(dir).spawn()?;
    Ok(())
}

pub fn open_terminal(_dir: &Path, kind: &str) -> Result<()> {
    bail!("Opening terminal '{kind}' is not implemented on this platform yet")
}

pub fn app_config_dir() -> Result<PathBuf> {
    let base = std::env::var_os("XDG_CONFIG_HOME")
        .map(PathBuf::from)
        .or_else(|| std::env::var_os("HOME").map(|h| PathBuf::from(h).join(".config")))
        .context("XDG_CONFIG_HOME / HOME is missing")?;
    Ok(base.join("MyGitPuller"))
}

pub fn enable_ansi_stdout() -> bool {
    true
}

/// High-contrast detection is desktop-environment specific; Linux support is future work.
pub fn high_contrast_enabled() -> bool {
    false
}

pub fn has_seek_penalty(_path: &Path) -> Option<bool> {
    None
}

pub(crate) fn is_reparse(meta: &fs::Metadata) -> bool {
    meta.file_type().is_symlink()
}

pub(crate) fn is_reparse_dir(meta: &fs::Metadata) -> bool {
    meta.file_type().is_symlink()
}

pub(crate) fn clear_readonly_if_needed(_path: &Path, _meta: &fs::Metadata) -> io::Result<()> {
    Ok(())
}

pub(crate) fn is_sharing_violation(_err: &io::Error) -> bool {
    false
}

pub(crate) fn is_transient_fs_error(_err: &io::Error) -> bool {
    false
}

pub(crate) fn locking_processes(_dir: &Path) -> Vec<String> {
    Vec::new()
}

pub(crate) fn open_exclusive_lock_file(path: &Path) -> io::Result<File> {
    OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .open(path)
}

pub(crate) const ROLLBACK_MUTEX_PREFIX: &str = "MyGitPuller_RollbackExclusions_v1_";
