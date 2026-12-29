use crate::{
    config::Options,
    locks, path,
    platform::{Cancellation, ExitReason, LockOutcome, ProcessLauncher},
    redact::redact,
};
use anyhow::{Context, Result, bail, ensure};
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use std::{
    collections::BTreeMap,
    path::{Path, PathBuf},
    sync::atomic::{AtomicUsize, Ordering},
    time::Instant,
};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct Operation {
    pub category: String,
    pub command: String,
    pub working_directory: PathBuf,
    pub started_at: DateTime<Utc>,
    pub completed_at: DateTime<Utc>,
    pub elapsed_milliseconds: f64,
    pub exit_code: i64,
    pub outcome: String,
    pub tree_exited: bool,
    pub process_started: bool,
    pub active_command_count: usize,
    pub logical_operation_id: usize,
    pub command_attempt_id: usize,
    pub attempt_number: usize,
    #[serde(default)]
    pub stdout: String,
    #[serde(default)]
    pub stderr: String,
}
static NUMBER: AtomicUsize = AtomicUsize::new(1);
static ACTIVE: AtomicUsize = AtomicUsize::new(0);

struct ActiveGuard;
impl ActiveGuard {
    fn enter() -> usize {
        ACTIVE.fetch_add(1, Ordering::Relaxed) + 1
    }
}
impl Drop for ActiveGuard {
    fn drop(&mut self) {
        ACTIVE.fetch_sub(1, Ordering::Relaxed);
    }
}

pub(crate) fn is_ssh_remote(raw: &str) -> bool {
    if raw.starts_with("ssh://") {
        return true;
    }
    if raw.contains("://") {
        return false;
    }
    raw.split_once(':').is_some_and(|(host, rest)| {
        host.contains('@') && !host.contains(['\\', '/']) && !rest.is_empty()
    })
}

pub struct Git<'a> {
    pub exe: &'a dyn ProcessLauncher,
    pub cwd: &'a Path,
    pub options: &'a Options,
    pub cancel: &'a Cancellation,
    pub operations: Vec<Operation>,
    pub messages: Vec<String>,
    pub lock_events: Vec<locks::LockEvent>,
    pub removed_lock: bool,
}
impl<'a> Git<'a> {
    pub fn new(
        exe: &'a dyn ProcessLauncher,
        cwd: &'a Path,
        options: &'a Options,
        cancel: &'a Cancellation,
    ) -> Self {
        Self {
            exe,
            cwd,
            options,
            cancel,
            operations: vec![],
            messages: vec![],
            lock_events: vec![],
            removed_lock: false,
        }
    }
    #[allow(clippy::too_many_arguments)]
    fn attempt(
        &mut self,
        dir: &Path,
        category: &str,
        args: &[String],
        stdin: &[u8],
        logical: usize,
        attempt: usize,
        capture_stdout: bool,
        c_locale: bool,
    ) -> Result<String> {
        self.cancel.check()?;
        let num = NUMBER.fetch_add(1, Ordering::Relaxed);
        let active = ActiveGuard::enter();
        let _active_guard = ActiveGuard;
        let now = Utc::now();
        let start = Instant::now();
        let res = if c_locale {
            self.exe
                .execute_c_locale(dir, args, stdin, self.options.timeout(), self.cancel)
        } else {
            self.exe
                .execute(dir, args, stdin, self.options.timeout(), self.cancel)
        };
        drop(_active_guard);
        let (code, reason, tree, stdout, stderr) = match &res {
            Ok(o) => (
                i64::from(o.code),
                match (o.reason, o.code) {
                    (ExitReason::Canceled, _) => "canceled",
                    (ExitReason::TimedOut, _) => "timeout",
                    (_, 0) => "success",
                    _ => "failure",
                },
                o.tree_exited,
                String::from_utf8_lossy(&o.stdout).into_owned(),
                String::from_utf8_lossy(&o.stderr).into_owned(),
            ),
            Err(e) => (-1, "start-failure", false, String::new(), e.to_string()),
        };
        self.operations.push(Operation {
            category: category.into(),
            command: redact(&format!("git {}", args.join(" "))),
            working_directory: dir.into(),
            started_at: now,
            completed_at: Utc::now(),
            elapsed_milliseconds: start.elapsed().as_secs_f64() * 1000.,
            exit_code: code,
            outcome: reason.into(),
            tree_exited: tree,
            process_started: res.is_ok(),
            active_command_count: active,
            logical_operation_id: logical,
            command_attempt_id: num,
            attempt_number: attempt,
            stdout: if capture_stdout {
                redact(&stdout)
            } else {
                String::new()
            },
            stderr: redact(&stderr),
        });
        if !tree {
            tracing::warn!(
                dir = %dir.display(),
                category,
                attempt,
                "git process tree exit was not confirmed"
            );
            bail!("Git process tree exit unconfirmed: {}", redact(&stderr))
        }
        if reason == "timeout" {
            tracing::warn!(
                dir = %dir.display(),
                category,
                attempt,
                timeout_ms = self.options.timeout().as_millis() as u64,
                "git command timed out"
            );
            bail!("Git timed out after {:?}", self.options.timeout())
        }
        if reason == "canceled" {
            bail!("Canceled")
        }
        ensure!(
            code == 0,
            "git {}: {}",
            args.iter()
                .find(|a| !a.starts_with('-'))
                .map_or("command", |v| v.as_str()),
            redact(stderr.trim())
        );
        Ok(stdout)
    }
    pub fn command(&mut self, category: &str, args: &[&str]) -> Result<String> {
        self.command_at(self.cwd, category, args, &[])
    }
    pub fn command_at(
        &mut self,
        dir: &Path,
        category: &str,
        args: &[&str],
        input: &[u8],
    ) -> Result<String> {
        let args: Vec<_> = args.iter().map(|s| (*s).to_owned()).collect();
        let id = NUMBER.fetch_add(1, Ordering::Relaxed);
        self.attempt(dir, category, &args, input, id, 1, true, false)
    }
    /// Runs a machine-readable Git inspection command (such as `-z` tree/index listings)
    /// without persisting its raw `stdout` payload into `Operation.stdout` / `run-state.json`.
    pub(crate) fn command_quiet_stdout(
        &mut self,
        dir: &Path,
        category: &str,
        args: &[&str],
        input: &[u8],
    ) -> Result<String> {
        let args: Vec<_> = args.iter().map(|s| (*s).to_owned()).collect();
        let id = NUMBER.fetch_add(1, Ordering::Relaxed);
        self.attempt(dir, category, &args, input, id, 1, false, false)
    }
    /// Runs a C-locale, lock-free, unquoted machine-readable Git inspection command
    /// without persisting its raw `stdout` payload into `Operation.stdout` / `run-state.json`.
    pub(crate) fn command_check_stdout(
        &mut self,
        dir: &Path,
        category: &str,
        args: &[&str],
        input: &[u8],
    ) -> Result<String> {
        let mut full = Vec::with_capacity(args.len() + 3);
        full.push("--no-optional-locks".to_owned());
        full.push("-c".to_owned());
        full.push("core.quotePath=false".to_owned());
        full.extend(args.iter().map(|s| (*s).to_owned()));
        let id = NUMBER.fetch_add(1, Ordering::Relaxed);
        self.attempt(dir, category, &full, input, id, 1, false, true)
    }
    pub fn clean_locks(&mut self, repo: &gix::Repository, observed: Option<&Path>) -> Result<bool> {
        if !self.options.stale_git_lock_cleanup
            || self.options.sync_mode() != crate::SyncMode::ForceMirror
        {
            return Ok(false);
        }
        let mut removed = false;
        let age = if self.operations.last().is_some_and(|op| {
            op.outcome == "timeout"
                && op.tree_exited
                && repo.workdir().is_some_and(|w| {
                    let wi = dunce::canonicalize(w).unwrap_or_else(|_| w.to_path_buf());
                    let oi = dunce::canonicalize(&op.working_directory)
                        .unwrap_or_else(|_| op.working_directory.clone());
                    path::identity(&wi) == path::identity(&oi)
                })
        }) {
            std::time::Duration::ZERO
        } else {
            self.options.lock_age()?
        };
        for event in locks::recover(repo, age, observed, self.cancel)? {
            if event.outcome == LockOutcome::Removed {
                self.messages.push(format!(
                    "Removed stale Git lock file: {}",
                    event.path.display()
                ));
                removed = true;
            } else {
                self.messages.push(format!(
                    "{:?}: {} {}",
                    event.outcome,
                    event.path.display(),
                    event.detail.as_deref().unwrap_or_default()
                ))
            }
            self.lock_events.push(event);
        }
        self.removed_lock |= removed;
        Ok(removed)
    }
    pub fn optional<T>(&mut self, attempt: Result<T>) -> Result<Option<T>> {
        match attempt {
            Ok(value) => Ok(Some(value)),
            Err(e)
                if !self.cancel.is_canceled()
                    && self.operations.last().is_some_and(|o| o.tree_exited) =>
            {
                self.messages.push(format!("Warning: {e:#}"));
                Ok(None)
            }
            Err(e) => Err(e),
        }
    }

    pub fn retry(&mut self, dir: &Path, cat: &str, command: &[&str]) -> Result<String> {
        self.retry_with_input(dir, cat, command, &[])
    }

    pub(crate) fn retry_with_input(
        &mut self,
        dir: &Path,
        cat: &str,
        command: &[&str],
        input: &[u8],
    ) -> Result<String> {
        let args: Vec<String> = command.iter().map(|s| s.to_string()).collect();
        let mut selected = args.clone();
        let mut rewritten = false;
        let fetch = matches!(cat, "fetch" | "submodule-fetch");
        let id = NUMBER.fetch_add(1, Ordering::Relaxed);
        for attempt in 1..=4 {
            let failure = match self.attempt(dir, cat, &selected, input, id, attempt, true, false) {
                Ok(s) => return Ok(s),
                Err(e) => e,
            };
            self.cancel.check()?;
            let op = self.operations.last().context("Missing command result")?;
            let op_outcome = op.outcome.clone();
            let op_stderr = op.stderr.clone();
            let op_tree_exited = op.tree_exited;
            if !op_tree_exited || attempt == 4 {
                return Err(failure);
            }
            let err = op_stderr.to_lowercase();
            let lock = locks::reported_lock(&op_stderr, dir);
            let mut lock_recovered = false;
            if op_outcome == "timeout"
                && self.options.stale_git_lock_cleanup
                && self.options.sync_mode() == crate::SyncMode::ForceMirror
            {
                lock_recovered |= self.clean_locks(&gix::open(dir)?, lock.as_deref())?;
            } else if let Some(ref lock_path) = lock {
                lock_recovered |= self.clean_locks(&gix::open(dir)?, Some(lock_path))?;
            }
            if lock.is_some() || lock_recovered {
                if attempt >= 3 {
                    return Err(failure);
                }
            } else if !rewritten
                && (err.contains("publickey")
                    || err.contains("ssh:")
                    || err.contains("host key verification failed")
                    || err.contains("port 22"))
            {
                let remotes = self.command_at(dir, "ref-snapshot", &["remote", "-v"], &[])?;
                let mut prefix = vec![];
                let mut seen = std::collections::BTreeSet::new();
                for line in remotes.lines().filter(|s| s.ends_with("(fetch)")) {
                    let Some((_, rest)) = line.split_once('\t') else {
                        continue;
                    };
                    let raw = rest.trim_end_matches(" (fetch)");
                    if !is_ssh_remote(raw) {
                        continue;
                    }
                    if let Some(url) =
                        crate::redact::https_fallback_url(raw, &self.options.ssh_host_mappings)
                    {
                        let pair = (raw.to_owned(), url.to_string());
                        if seen.insert(pair.clone()) {
                            prefix.extend([
                                "-c".to_owned(),
                                format!("url.{}.insteadOf={}", pair.1, pair.0),
                            ]);
                        }
                    }
                }
                if cat.starts_with("submodule") {
                    for (raw, https) in crate::submodule_auth::direct_gitmodules_ssh_urls(
                        dir,
                        &self.options.ssh_host_mappings,
                    ) {
                        if seen.insert((raw.clone(), https.clone())) {
                            prefix
                                .extend(["-c".to_owned(), format!("url.{https}.insteadOf={raw}")]);
                        }
                    }
                }
                if prefix.is_empty() {
                    return Err(failure);
                }
                tracing::info!(
                    dir = %dir.display(),
                    category = cat,
                    rewrites = prefix.len() / 2,
                    "retrying git command with SSH-to-HTTPS fallback"
                );
                prefix.extend(args.iter().cloned());
                selected = prefix;
                rewritten = true;
            } else if attempt >= 3 || !fetch || permanent_failure(&err) {
                return Err(failure);
            }
            self.cancel
                .wait(std::time::Duration::from_millis(150 * attempt as u64));
        }
        unreachable!()
    }
}
fn permanent_failure(error: &str) -> bool {
    [
        "not found",
        "does not appear to be a git repository",
        "could not read from remote repository",
        "project you were looking for could not be found",
        "authentication failed",
        "invalid username",
        "could not read username",
        "publickey",
        "host key",
        "invalid refspec",
        "bad config",
        "invalid key:",
        "no such remote",
        "couldn't find remote ref",
        "remote ref does not exist",
        "ssl certificate",
        "certificate verify",
        "certificate verification failed",
        "sec_e_untrusted_root",
        "unable to get local issuer",
        "self-signed certificate",
        "certificate has expired",
        "error: 401",
        "error: 403",
        "error: 404",
    ]
    .iter()
    .any(|s| error.contains(s))
}
pub const FETCH: &[&str] = &[
    "fetch",
    "--all",
    "--prune",
    "--prune-tags",
    "--tags",
    "--force",
    "--recurse-submodules=no",
];
#[cfg(test)]
mod retry_tests {
    use super::*;
    use crate::platform::ProcessOutput;
    use std::{cell::RefCell, collections::VecDeque, time::Duration};
    struct Stub(RefCell<VecDeque<(u32, &'static str, &'static str, bool)>>);
    impl ProcessLauncher for Stub {
        fn execute(
            &self,
            _: &Path,
            _: &[String],
            _: &[u8],
            _: Duration,
            _: &Cancellation,
        ) -> Result<ProcessOutput> {
            let (code, stdout, stderr, tree_exited) = self
                .0
                .borrow_mut()
                .pop_front()
                .expect("unexpected extra Git invocation");
            Ok(ProcessOutput {
                stdout: stdout.as_bytes().to_owned(),
                stderr: stderr.as_bytes().to_owned(),
                code,
                reason: ExitReason::Completed,
                tree_exited,
            })
        }
    }
    #[test]
    fn final_ssh_failure_rewrites_every_ssh_remote_and_retries_once() {
        let stub=Stub(RefCell::new([(1,"","network disruption",true),(1,"","unknown transport error",true),
            (1,"","permission denied (publickey)",true),
            (0,"origin\tgit@one.example:repo.git (fetch)\nbackup\tssh://git@two.example/repo.git (fetch)\n","",true),
            (0,"success","",true)].into()));
        let opts = Options::default();
        let cancel = Cancellation::new().unwrap();
        let mut git = Git::new(&stub, Path::new("."), &opts, &cancel);
        assert_eq!(
            git.retry(Path::new("."), "fetch", FETCH).unwrap(),
            "success"
        );
        let fetch: Vec<_> = git
            .operations
            .iter()
            .filter(|o| o.category == "fetch")
            .collect();
        assert_eq!(fetch.len(), 4);
        assert!(
            fetch
                .iter()
                .all(|o| o.logical_operation_id == fetch[0].logical_operation_id)
        );
        assert!(fetch[3].command.contains("https://one.example/repo.git"));
        assert!(fetch[3].command.contains("https://two.example/repo.git"));
    }
    #[test]
    fn permanent_failure_and_unconfirmed_tree_end_the_workflow() {
        for (error, tree) in [("repository not found", true), ("ssh: interrupted", false)] {
            let stub = Stub(RefCell::new([(1, "", error, tree)].into()));
            let opts = Options::default();
            let cancel = Cancellation::new().unwrap();
            let mut git = Git::new(&stub, Path::new("."), &opts, &cancel);
            assert!(git.retry(Path::new("."), "fetch", FETCH).is_err());
            assert_eq!(git.operations.len(), 1);
        }
    }
}
#[derive(Debug)]
pub struct Branch {
    pub oid: String,
    pub upstream: String,
    pub checked_out: String,
}
pub fn refs(git: &mut Git<'_>, remote: bool) -> Result<BTreeMap<String, Branch>> {
    let prefix = if remote {
        "refs/remotes/"
    } else {
        "refs/heads/"
    };
    let txt = git.command(
        "ref-snapshot",
        &[
            "for-each-ref",
            "--format=%(refname)%00%(objectname)%00%(upstream)%00%(symref)%00%(worktreepath)",
            prefix,
        ],
    )?;
    let mut refs = BTreeMap::new();
    for line in txt.lines() {
        let parts: Vec<_> = line.split('\0').collect();
        let [name, oid, upstream, sym, worktree] = parts.as_slice() else {
            bail!("Malformed Git reference record")
        };
        if !sym.is_empty() {
            continue;
        }
        let name = name
            .strip_prefix(prefix)
            .context("Unexpected ref namespace")?;
        ensure!(
            !name.is_empty() && !oid.is_empty() && oid.bytes().all(|b| b.is_ascii_hexdigit()),
            "Invalid reference"
        );
        refs.insert(
            name.into(),
            Branch {
                oid: oid.to_string(),
                upstream: upstream.to_string(),
                checked_out: worktree.to_string(),
            },
        );
    }
    Ok(refs)
}
