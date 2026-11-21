use crate::{
    config::Options,
    locks,
    platform::{Cancellation, ExitReason, GitExecutable, LockOutcome, ProcessLauncher},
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
    pub stdout: String,
    pub stderr: String,
}
static NUMBER: AtomicUsize = AtomicUsize::new(1);
static ACTIVE: AtomicUsize = AtomicUsize::new(0);
pub struct Git<'a> {
    pub exe: &'a GitExecutable,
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
        exe: &'a GitExecutable,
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
    fn attempt(
        &mut self,
        dir: &Path,
        category: &str,
        args: &[String],
        stdin: &[u8],
        logical: usize,
        attempt: usize,
    ) -> Result<String> {
        self.cancel.check()?;
        let num = NUMBER.fetch_add(1, Ordering::Relaxed);
        let active = ACTIVE.fetch_add(1, Ordering::Relaxed) + 1;
        let now = Utc::now();
        let start = Instant::now();
        let res = self
            .exe
            .execute(dir, args, stdin, self.options.timeout(), self.cancel);
        ACTIVE.fetch_sub(1, Ordering::Relaxed);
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
            stdout: redact(&stdout),
            stderr: redact(&stderr),
        });
        if !tree {
            bail!("Git process tree exit unconfirmed: {}", redact(&stderr))
        }
        if reason == "timeout" {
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
        self.attempt(dir, category, &args, input, id, 1)
    }
    pub fn clean_locks(&mut self, repo: &gix::Repository, observed: Option<&Path>) -> Result<bool> {
        if !self.options.stale_git_lock_cleanup
            || self.options.sync_mode() != crate::SyncMode::ForceMirror
        {
            return Ok(false);
        }
        let mut removed = false;
        for event in locks::recover(repo, self.options.lock_age()?, observed, self.cancel)? {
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
    pub fn retry(&mut self, dir: &Path, cat: &str, command: &[&str]) -> Result<String> {
        let args: Vec<String> = command.iter().map(|s| s.to_string()).collect();
        let mut selected = args.clone();
        let mut rewritten = false;
        let id = NUMBER.fetch_add(1, Ordering::Relaxed);
        for attempt in 1..=4 {
            let failure = match self.attempt(dir, cat, &selected, &[], id, attempt) {
                Ok(s) => return Ok(s),
                Err(e) => e,
            };
            self.cancel.check()?;
            let op = self.operations.last().context("Missing command result")?;
            if !op.tree_exited || attempt == 4 {
                return Err(failure);
            }
            let err = op.stderr.to_lowercase();
            if let Some(lock) = locks::reported_lock(&op.stderr, dir) {
                if !self.clean_locks(&gix::open(dir)?, Some(&lock))? {
                    return Err(failure);
                }
            } else if !rewritten
                && (err.contains("publickey") || err.contains("ssh:") || err.contains("port 22"))
            {
                let remotes = self.command_at(dir, "ref-snapshot", &["remote", "-v"], &[])?;
                let mut prefix = vec![];
                for line in remotes.lines().filter(|s| s.ends_with("(fetch)")) {
                    let Some((_, rest)) = line.split_once('\t') else {
                        continue;
                    };
                    let raw = rest.trim_end_matches(" (fetch)");
                    if !(raw.starts_with("ssh://") || raw.starts_with("git@")) {
                        continue;
                    }
                    if let Some(url) =
                        crate::redact::browser_url(raw, &self.options.ssh_host_mappings)
                    {
                        prefix.extend(["-c".to_owned(), format!("url.{url}.insteadOf={raw}")]);
                    }
                }
                if prefix.is_empty() {
                    return Err(failure);
                }
                prefix.extend(args.iter().cloned());
                selected = prefix;
                rewritten = true;
            } else if !(attempt < 3
                && (op.outcome == "timeout"
                    || [
                        "connection reset",
                        "could not resolve host",
                        "connection timed out",
                        "http 503",
                        "http 502",
                    ]
                    .iter()
                    .any(|s| err.contains(s))))
            {
                return Err(failure);
            }
            self.cancel
                .wait(std::time::Duration::from_millis(150 * attempt as u64));
        }
        unreachable!()
    }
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
