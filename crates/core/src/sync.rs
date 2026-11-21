use crate::{
    SyncMode,
    config::Options,
    git::{Branch, FETCH, Git, refs},
    inventory::{Repository, safe_repository},
    platform::{Cancellation, GitExecutable, NamedMutex},
    redact::redact,
};
use anyhow::{Context, Result, bail, ensure};
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, BTreeSet},
    path::Path,
    time::Instant,
};

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct RepoResult {
    pub lock_events: Vec<crate::locks::LockEvent>,
    pub repo: Repository,
    pub started_at: DateTime<Utc>,
    pub elapsed_ms: u64,
    pub completed_at: DateTime<Utc>,
    pub error: Option<String>,
    pub diagnostic: Diagnostic,
    pub messages: Vec<String>,
    pub commits: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub historical_commit_count: Option<usize>,
    pub operations: Vec<crate::git::Operation>,
}
impl RepoResult {
    pub fn new_commits_count(&self) -> usize {
        self.historical_commit_count.unwrap_or(self.commits.len())
    }
    pub fn status(&self) -> &'static str {
        if self.error.is_some() {
            "failed"
        } else if matches!(
            self.diagnostic,
            Diagnostic::Warning | Diagnostic::StaleLockRemoved
        ) {
            "warning"
        } else if self.diagnostic == Diagnostic::Updated || self.new_commits_count() > 0 {
            "updated"
        } else {
            "clean"
        }
    }
}
pub use mygitpuller_i18n::Diagnostic;
fn classify(git: &Git<'_>, error: Option<&str>, delta: usize) -> Diagnostic {
    if let Some(error) = error {
        let msg = error.to_lowercase();
        if git.cancel.is_canceled() {
            return Diagnostic::Canceled;
        }
        if let Some(op) = git.operations.last() {
            if op.outcome == "timeout" {
                return Diagnostic::NetworkTimeout;
            }
            if crate::locks::reported_lock(&op.stderr, &op.working_directory).is_some() {
                return Diagnostic::LockExistsRecent;
            }
            if op.category.starts_with("submodule") {
                return Diagnostic::SubmoduleFailure;
            }
        }
        if msg.contains("publickey") || msg.contains("authentication failed") {
            return Diagnostic::AuthenticationFailure;
        }
        if msg.contains("not found")
            || msg.contains("does not appear to be a git repository")
            || msg.contains("could not read from remote")
        {
            return Diagnostic::RemoteNotFoundOrNoAccess;
        }
        return Diagnostic::UnknownGitFailure;
    }
    if git.removed_lock {
        Diagnostic::StaleLockRemoved
    } else if !git.messages.is_empty() {
        Diagnostic::Warning
    } else if delta > 0 {
        Diagnostic::Updated
    } else {
        Diagnostic::Clean
    }
}
fn default_branch(cwd: &Path) -> Result<String> {
    let repo = gix::open(cwd)?;
    let head = repo.find_reference("refs/remotes/origin/HEAD")?;
    let name = head
        .target()
        .try_name()
        .context("origin/HEAD is not symbolic")?
        .as_bstr()
        .to_string();
    let branch = name
        .strip_prefix("refs/remotes/origin/")
        .context("Invalid origin/HEAD target")?;
    ensure!(
        !branch.starts_with('-') && branch != "HEAD",
        "Invalid default branch"
    );
    repo.find_reference(name.as_str())?.peel_to_commit()?;
    Ok(branch.to_string())
}

const COMMIT_FORMAT: &str = "--format=%H%x00%h %s (%an)";

fn commit_records(text: &str) -> Option<Vec<(String, String)>> {
    text.lines()
        .map(|line| {
            let (oid, display) = line.split_once('\0')?;
            if !matches!(oid.len(), 40 | 64)
                || !oid.bytes().all(|b| b.is_ascii_hexdigit())
                || display.is_empty()
            {
                return None;
            }
            Some((oid.into(), redact(display)))
        })
        .collect()
}

fn commits(
    git: &mut Git<'_>,
    before: &BTreeMap<String, Branch>,
    after: &BTreeMap<String, Branch>,
) -> Result<Vec<String>> {
    let tips: BTreeSet<_> = after
        .iter()
        .filter(|(name, _)| !before.contains_key(*name))
        .map(|(_, b)| b.oid.clone())
        .collect();
    let batch = if tips.is_empty() {
        None
    } else {
        let mut stdin = tips.iter().cloned().collect::<Vec<_>>().join("\n");
        stdin.push('\n');
        let output = git.command_at(
            git.cwd,
            "commit-log",
            &["log", "--no-walk=unsorted", COMMIT_FORMAT, "--stdin"],
            stdin.as_bytes(),
        );
        git.optional(output)?
            .and_then(|s| commit_records(&s))
            .map(|v| v.into_iter().collect::<BTreeMap<_, _>>())
            .filter(|m| m.len() == tips.len() && m.keys().all(|id| tips.contains(id)))
    };
    let mut seen = BTreeSet::new();
    let mut entries = Vec::new();
    let mut record = |id: &str, message: &str| {
        if seen.insert(id.to_owned()) {
            entries.push(message.to_owned());
        }
    };
    for (name, new) in after {
        git.cancel.check()?;
        let old = before.get(name);
        if old.is_some_and(|o| o.oid == new.oid) {
            continue;
        }
        if old.is_none()
            && let Some(message) = batch.as_ref().and_then(|m| m.get(&new.oid))
        {
            record(&new.oid, message);
            continue;
        }
        let result = if let Some(old) = old {
            git.command(
                "commit-log",
                &[
                    "log",
                    COMMIT_FORMAT,
                    &format!("{}..{}", old.oid, new.oid),
                    "--",
                ],
            )
        } else {
            git.command("commit-log", &["log", "-1", COMMIT_FORMAT, &new.oid, "--"])
        };
        if let Some(output) = git.optional(result)? {
            if let Some(rows) = commit_records(&output) {
                for (id, message) in rows {
                    record(&id, &message)
                }
            } else {
                git.messages
                    .push(format!("Warning: invalid commit log for {name}"));
            }
        }
    }
    Ok(entries)
}
fn edit(buf: &mut Vec<u8>, verb: &str, name: &str, oids: &[&str]) {
    buf.extend(format!("{verb} refs/heads/{name}\0").bytes());
    for oid in oids {
        buf.extend(oid.bytes());
        buf.push(0);
    }
}
fn mirror_branches(
    git: &mut Git<'_>,
    after: &BTreeMap<String, Branch>,
    default: &str,
) -> Result<()> {
    let local = refs(git, false)?;
    let mut mapped = BTreeMap::new();
    for (short, branch) in after {
        let (remote, name) = short.split_once('/').context("Invalid remote branch")?;
        let name = if remote == "origin" { name } else { short };
        ensure!(
            !name.starts_with('-') && name != "HEAD",
            "Invalid local branch name: {name}"
        );
        ensure!(
            mapped.insert(name, (short, branch)).is_none(),
            "Multiple remotes map to {name}"
        );
    }
    let mut deletes = vec![];
    let mut writes = vec![];
    let mut upstreams = vec![];
    let mut split = false;
    for (name, b) in &local {
        if !mapped.contains_key(name.as_str()) {
            if !b.checked_out.is_empty() {
                git.messages
                    .push(format!("Preserved checked out branch {name}"));
                continue;
            }
            let prefix = format!("{name}/");
            split |= mapped
                .keys()
                .any(|new| new.starts_with(&prefix) || name.starts_with(&format!("{new}/")));
            edit(&mut deletes, "delete", name, &[&b.oid]);
        }
    }
    for (name, (short, branch)) in mapped {
        let old = local.get(name);
        if old.is_some_and(|b| {
            !b.checked_out.is_empty()
                && crate::path::identity(Path::new(&b.checked_out))
                    != crate::path::identity(git.cwd)
        }) {
            git.messages
                .push(format!("Preserved branch checked out elsewhere: {name}"));
            continue;
        }
        if name != default && old.is_none_or(|b| b.oid != branch.oid) {
            if let Some(b) = old {
                edit(&mut writes, "update", name, &[&branch.oid, &b.oid])
            } else {
                edit(&mut writes, "create", name, &[&branch.oid])
            }
        }
        if old.is_none_or(|b| b.upstream != format!("refs/remotes/{short}")) {
            upstreams.push((name, short))
        }
    }
    if !split {
        deletes.append(&mut writes);
    }
    for batch in [deletes, writes] {
        if !batch.is_empty() {
            git.command_at(
                git.cwd,
                "branch-update",
                &["update-ref", "--stdin", "-z"],
                &batch,
            )?;
        }
    }
    for (name, short) in upstreams {
        git.command(
            "branch-update",
            &[
                "branch",
                &format!("--set-upstream-to=refs/remotes/{short}"),
                "--",
                name,
            ],
        )?;
    }
    Ok(())
}
fn submodules(git: &mut Git<'_>, mode: SyncMode) -> Result<()> {
    if !git.cwd.join(".gitmodules").try_exists()? {
        return Ok(());
    }
    let sync = git.command("submodule-sync", &["submodule", "sync", "--recursive"]);
    git.optional(sync)?;
    let mut args = vec!["submodule", "update", "--recursive"];
    if git.options.init_missing_submodules {
        args.push("--init")
    }
    if mode == SyncMode::ForceMirror {
        args.push("--force")
    }
    git.retry(git.cwd, "submodule-update", &args)?;
    let states = git.command("submodule-status", &["submodule", "status", "--recursive"])?;
    for line in states.lines() {
        if line.starts_with('-') {
            git.messages
                .push(format!("Warning: uninitialized submodule {line}"));
            continue;
        }
        let (_, tail) = line
            .trim_start_matches([' ', '+', 'U'])
            .split_once(' ')
            .context("Invalid submodule status")?;
        let rel = tail.rsplit_once(" (").map_or(tail, |(s, _)| s);
        let dir = crate::path::below(git.cwd, Path::new(rel))?;
        ensure!(
            dir.join(".git").try_exists()?
                && gix::open(&dir)?
                    .workdir()
                    .is_some_and(|p| dunce::canonicalize(p).ok() == dunce::canonicalize(&dir).ok()),
            "Invalid initialized submodule path: {}",
            dir.display()
        );
        let fetched = git.retry(
            &dir,
            "submodule-fetch",
            if mode == SyncMode::ForceMirror {
                FETCH
            } else {
                &["fetch", "--all", "--recurse-submodules=no"]
            },
        );
        git.optional(fetched)?;
        if git.options.clean_untracked && mode == SyncMode::ForceMirror {
            let cleaned = git.command_at(&dir, "submodule-update", &["clean", "-fdx"], &[]);
            git.optional(cleaned)?;
        }
    }
    git.command("submodule-status", &["submodule", "status", "--recursive"])?;
    Ok(())
}
fn synchronize(git: &mut Git<'_>, root: &Path, committed: &mut Vec<String>) -> Result<()> {
    let repo = safe_repository(root, git.cwd)?;
    let lease = NamedMutex::acquire(
        "MyGitPuller_",
        repo.common_dir(),
        git.options.timeout(),
        git.cancel,
    )?;
    if lease.abandoned {
        git.messages
            .push("Warning: recovered an abandoned repository mutex".into());
    }
    let mode = git.options.sync_mode();
    if mode == SyncMode::ForceMirror {
        git.clean_locks(&repo, None)?;
    }
    let before = refs(git, true)?;
    let fetch = if mode == SyncMode::ForceMirror {
        FETCH
    } else {
        &["fetch", "--all", "--recurse-submodules=no"]
    };
    git.retry(git.cwd, "fetch", fetch)?;
    let after = refs(git, true)?;
    *committed = commits(git, &before, &after)?;
    match mode {
        SyncMode::FetchOnly => return Ok(()),
        SyncMode::SafeFastForward => {
            git.retry(
                git.cwd,
                "worktree",
                &["pull", "--ff-only", "--recurse-submodules=no"],
            )?;
        }
        SyncMode::ForceMirror => {
            let default = match default_branch(git.cwd) {
                Ok(s) => s,
                Err(_) => {
                    git.command("ref-snapshot", &["remote", "set-head", "origin", "--auto"])?;
                    default_branch(git.cwd)?
                }
            };
            let short = format!("origin/{default}");
            let target = format!("refs/remotes/{short}");
            ensure!(after.contains_key(&short), "Missing default branch {short}");
            if git.options.clean_untracked {
                git.command("worktree", &["clean", "-fdx"])?;
            }
            git.retry(
                git.cwd,
                "worktree",
                &["checkout", "-f", "-B", &default, &target, "--"],
            )?;
            git.command("worktree", &["reset", "--hard", &target, "--"])?;
            if git.options.clean_untracked {
                git.command("worktree", &["clean", "-fdx"])?;
            }
            if git.options.sync_all_branches {
                mirror_branches(git, &after, &default)?
            }
        }
    }
    submodules(git, mode)
}

pub fn sync_one(
    root: &Path,
    repo: &Repository,
    options: &Options,
    exe: &GitExecutable,
    cancel: &Cancellation,
) -> RepoResult {
    let mut result = RepoResult {
        repo: repo.clone(),
        started_at: Utc::now(),
        ..Default::default()
    };
    let start = Instant::now();
    let mut git = Git::new(exe, &repo.path, options, cancel);
    result.error = synchronize(&mut git, root, &mut result.commits)
        .err()
        .map(|e| redact(&format!("{e:#}")));
    result.completed_at = Utc::now();
    result.elapsed_ms = start.elapsed().as_millis() as u64;
    result.diagnostic = classify(&git, result.error.as_deref(), result.commits.len());
    result.operations = git.operations;
    result.messages = git.messages;
    result.lock_events = git.lock_events;
    result
}

#[derive(Default, Clone)]
pub struct Selection {
    pub repositories: BTreeSet<String>,
    pub category: Option<String>,
    pub retry_failed: bool,
}
impl Selection {
    pub fn select(&self, repos: &[Repository], history: &[RepoResult]) -> Result<Vec<Repository>> {
        let mut selected = BTreeSet::new();
        for selector in &self.repositories {
            let matches: Vec<_> = repos
                .iter()
                .filter(|r| {
                    r.name.eq_ignore_ascii_case(selector)
                        || crate::path::identity(&r.path)
                            == crate::path::identity(Path::new(selector))
                })
                .collect();
            if matches.len() != 1 {
                bail!(
                    "Expected one repository for {selector}, found {}",
                    matches.len()
                )
            }
            selected.insert(matches[0].path.clone());
        }
        Ok(repos
            .iter()
            .filter(|r| {
                (selected.is_empty() || selected.contains(&r.path))
                    && self
                        .category
                        .as_ref()
                        .is_none_or(|c| r.category.eq_ignore_ascii_case(c))
                    && (!self.retry_failed
                        || history
                            .iter()
                            .any(|h| h.repo.path == r.path && h.error.is_some()))
            })
            .cloned()
            .collect())
    }
}
