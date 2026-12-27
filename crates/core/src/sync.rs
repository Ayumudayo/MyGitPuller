use crate::{
    SyncMode,
    config::Options,
    git::{Branch, Git, refs},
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
    sync::{Condvar, Mutex},
    time::{Duration, Instant},
};

/// Counting semaphore used to cap concurrent local-disk-heavy Git operations
/// on rotational HDDs so parallel workers do not thrash a single drive head.
pub(crate) struct DiskGate {
    permits: Mutex<usize>,
    ready: Condvar,
}

pub(crate) struct DiskPermit<'a>(&'a DiskGate);

impl DiskGate {
    pub(crate) fn new(permits: usize) -> Self {
        Self {
            permits: Mutex::new(permits.max(1)),
            ready: Condvar::new(),
        }
    }

    pub(crate) fn acquire(&self, cancel: &Cancellation) -> Result<DiskPermit<'_>> {
        let mut avail = self.permits.lock().unwrap_or_else(|e| e.into_inner());
        while *avail == 0 {
            cancel.check()?;
            let (guard, _) = self
                .ready
                .wait_timeout(avail, Duration::from_millis(100))
                .unwrap_or_else(|e| e.into_inner());
            avail = guard;
        }
        cancel.check()?;
        *avail -= 1;
        Ok(DiskPermit(self))
    }
}

impl Drop for DiskPermit<'_> {
    fn drop(&mut self) {
        let mut avail = self.0.permits.lock().unwrap_or_else(|e| e.into_inner());
        *avail += 1;
        self.0.ready.notify_one();
    }
}

fn acquire_disk<'a>(
    gate: Option<&'a DiskGate>,
    cancel: &Cancellation,
) -> Result<Option<DiskPermit<'a>>> {
    match gate {
        Some(g) => g.acquire(cancel).map(Some),
        None => Ok(None),
    }
}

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
pub use mygitpuller_i18n::{Diagnostic, SyncStep};
fn classify(git: &Git<'_>, error: Option<&str>, delta: usize) -> Diagnostic {
    if let Some(error) = error {
        let msg = error.to_lowercase();
        if git.cancel.is_canceled() {
            return Diagnostic::Canceled;
        }
        let failed_op = git
            .operations
            .iter()
            .rev()
            .find(|op| op.outcome != "success");
        if let Some(op) = failed_op {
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
        if msg.contains("timed out waiting for") {
            return Diagnostic::NetworkTimeout;
        }
        if msg.contains("submodule") {
            return Diagnostic::SubmoduleFailure;
        }
        if msg.contains("publickey")
            || msg.contains("authentication failed")
            || msg.contains("could not read username")
            || msg.contains("terminal prompts disabled")
            || msg.contains("error: 401")
            || msg.contains("error: 403")
            || msg.contains("host key verification failed")
            || msg.contains("permission denied")
        {
            return Diagnostic::AuthenticationFailure;
        }
        if msg.contains("repository not found")
            || msg.contains("project you were looking for could not be found")
            || msg.contains("error: 404")
            || msg.contains("does not appear to be a git repository")
            || msg.contains("could not read from remote")
            || (msg.contains("not found") && !msg.contains("was not found on path"))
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
fn split_remote_branch<'a>(
    short: &'a str,
    known_remotes: &'a [String],
) -> Option<(&'a str, &'a str)> {
    known_remotes
        .iter()
        .filter_map(|r| {
            short
                .strip_prefix(r.as_str())
                .and_then(|rest| rest.strip_prefix('/'))
                .map(|branch| (r.as_str(), branch))
        })
        .max_by_key(|(r, _)| r.len())
        .or_else(|| short.split_once('/'))
}
fn mirror_branches(
    git: &mut Git<'_>,
    after: &BTreeMap<String, Branch>,
    primary_remote: &str,
    default: &str,
    snapshot: &crate::mirror::RemoteSnapshot,
) -> Result<()> {
    let local = refs(git, false)?;
    let mut known_remotes = snapshot.remotes.clone();
    known_remotes.sort_by_key(|r| std::cmp::Reverse(r.len()));
    let mut mapped = BTreeMap::new();
    for (short, branch) in after {
        let (remote, name) =
            split_remote_branch(short, &known_remotes).context("Invalid remote branch")?;
        if name == "HEAD" || snapshot.skipped.contains(remote) {
            continue;
        }
        let name = if remote == primary_remote {
            name
        } else {
            short.as_str()
        };
        ensure!(
            !name.starts_with('-') && name != "HEAD",
            "Invalid local branch name: {name}"
        );
        if !snapshot.tracks_remote_ref(remote, short)
            || snapshot
                .heads
                .get(name)
                .is_some_and(|oid| oid != &branch.oid)
        {
            git.messages
                .push(format!("Skipped stale remote-tracking ref: {short}"));
            continue;
        }
        ensure!(
            mapped.insert(name, (short.as_str(), branch)).is_none(),
            "Multiple remotes map to {name}"
        );
    }
    let mut deletes = vec![];
    let mut writes = vec![];
    let mut upstreams = vec![];
    for (name, b) in &local {
        if !mapped.contains_key(name.as_str()) {
            if !b.checked_out.is_empty() {
                git.messages
                    .push(format!("Preserved checked out branch {name}"));
                continue;
            }
            if snapshot.heads.contains_key(name)
                || snapshot.skipped.iter().any(|remote| {
                    name.strip_prefix(remote)
                        .is_some_and(|tail| tail.starts_with('/'))
                })
            {
                git.messages.push(format!(
                    "Preserved remote branch outside the fetch refspec: {name}"
                ));
                continue;
            }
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
    // Run deletions before creations/updates in separate batches so case-only renames
    // and cross-case D/F transitions succeed on case-insensitive filesystems.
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
// ls-files without exclusion rules includes ignored files. Compare path components
// in both directions so a file blocking a directory is protected as well.
fn protect_untracked(git: &mut Git<'_>, dir: &Path, target: &str) -> Result<()> {
    let others =
        git.command_quiet_stdout(dir, "worktree-check", &["ls-files", "--others", "-z"], &[])?;
    if others.is_empty()
        && git
            .command_quiet_stdout(
                dir,
                "worktree-check",
                &["ls-tree", target, "--", ".gitmodules"],
                &[],
            )?
            .is_empty()
    {
        return Ok(());
    }
    let tree =
        git.command_quiet_stdout(dir, "worktree-check", &["ls-tree", "-r", "-z", target], &[])?;
    let key = |name: &str| {
        if cfg!(windows) {
            name.to_uppercase()
        } else {
            name.to_owned()
        }
    };
    let mut targets = BTreeSet::new();
    let mut modules = Vec::new();
    for entry in tree.split_terminator('\0') {
        let (header, name) = entry.split_once('\t').context("Invalid Git tree entry")?;
        if let Some(oid) = header.strip_prefix("160000 commit ") {
            modules.push((name, oid));
        }
        if !others.is_empty() {
            targets.insert(key(name));
        }
    }
    for name in others.split_terminator('\0') {
        let file = key(name.trim_end_matches('/'));
        let children = format!("{file}/");
        let blocked = targets.contains(&file)
            || file
                .match_indices('/')
                .any(|(i, _)| targets.contains(&file[..i]))
            || targets
                .range(children.clone()..)
                .next()
                .is_some_and(|p| p.starts_with(&children));
        ensure!(
            !blocked,
            "Untracked or ignored path would be overwritten in {}: {name}",
            dir.display()
        );
    }
    // A gitlink hides its worktree's files from the parent's ls-files output.
    // Inspect each initialized module at the commit the recursive update will use.
    for (name, oid) in modules {
        let module = crate::path::below(dir, Path::new(name))?;
        if !module.join(".git").try_exists()? {
            if git.options.init_missing_submodules && module.is_dir() {
                ensure!(
                    std::fs::read_dir(&module)?.next().transpose()?.is_none(),
                    "Cannot safely initialize nonempty submodule path: {}",
                    module.display()
                );
            }
            continue;
        }
        let repo = gix::open(&module)?;
        let id = gix::ObjectId::from_hex(oid.as_bytes())?;
        if !repo.has_object(id) {
            let remote = resolve_submodule_remote(&repo)?;
            git.retry(
                &module,
                "submodule-fetch",
                &["fetch", "--recurse-submodules=no", "--", &remote],
            )?;
            let repo = gix::open(&module)?;
            if !repo.has_object(id) {
                git.retry(
                    &module,
                    "submodule-fetch",
                    &["fetch", "--recurse-submodules=no", "--", &remote, oid],
                )?;
            }
        }
        protect_untracked(git, &module, oid)?;
    }
    Ok(())
}

fn resolve_submodule_remote(repo: &gix::Repository) -> Result<String> {
    repo.remote_default_name(gix::remote::Direction::Fetch)
        .map(|n| n.to_string())
        .or_else(|| {
            let names: Vec<String> = repo
                .remote_names()
                .into_iter()
                .map(|n| n.to_string())
                .collect();
            if names.iter().any(|n| n == "origin") {
                Some("origin".to_owned())
            } else {
                names.into_iter().next()
            }
        })
        .context("Cannot resolve submodule fetch remote")
}

fn git_dir_has_pending_state(git_dir: &Path) -> bool {
    [
        "MERGE_HEAD",
        "CHERRY_PICK_HEAD",
        "REVERT_HEAD",
        "BISECT_LOG",
        "rebase-merge",
        "rebase-apply",
    ]
    .iter()
    .any(|name| git_dir.join(name).exists())
}

#[cfg(test)]
fn parse_submodule_status_line(line: &str) -> Result<Option<&str>> {
    let trimmed = line.trim();
    if trimmed.is_empty() || trimmed.starts_with('-') {
        return Ok(None);
    }
    let (_, tail) = line
        .trim_start_matches([' ', '+', 'U'])
        .split_once(' ')
        .context("Invalid submodule status")?;
    let rel = if tail.ends_with(')') {
        tail.rsplit_once(" (").map_or(tail, |(s, _)| s)
    } else {
        tail
    };
    Ok(Some(rel))
}

fn submodules_recursive(
    git: &mut Git<'_>,
    dir: &Path,
    mode: SyncMode,
    disk_gate: Option<&DiskGate>,
    depth: usize,
    visited: &mut BTreeSet<String>,
) -> Result<()> {
    if depth > 16 || !dir.join(".gitmodules").try_exists()? {
        return Ok(());
    }
    let canonical = dunce::canonicalize(dir).unwrap_or_else(|_| dir.to_path_buf());
    if !visited.insert(crate::path::identity(&canonical)) {
        return Ok(());
    }
    let gm_items = crate::submodule_auth::parse_gitmodules(dir)?;
    let gm_by_path: BTreeMap<String, _> = gm_items
        .into_iter()
        .map(|item| (item.path.trim_end_matches('/').to_owned(), item))
        .collect();
    let tree = git.command_quiet_stdout(
        dir,
        "submodule-inspect",
        &["ls-tree", "-r", "-z", "HEAD"],
        &[],
    )?;
    let mut gitlinks = Vec::new();
    for entry in tree.split_terminator('\0') {
        let (header, name) = entry.split_once('\t').context("Invalid Git tree entry")?;
        if let Some(oid) = header.strip_prefix("160000 commit ") {
            gitlinks.push((name.to_owned(), oid.to_owned()));
        }
    }
    for (rel, pinned_oid) in gitlinks {
        git.cancel.check()?;
        let sub_dir = crate::path::below(dir, Path::new(&rel))?;
        let gm_entry = gm_by_path.get(rel.trim_end_matches('/'));
        if gm_entry.and_then(|g| g.url.as_deref()).is_none() {
            bail!("No url found for submodule path '{rel}' in .gitmodules");
        }
        let initialized = sub_dir.join(".git").try_exists()?;
        if !initialized {
            if mode == SyncMode::ForceMirror && git.options.init_missing_submodules {
                let sync = git.command_at(
                    dir,
                    "submodule-sync",
                    &["submodule", "sync", "--", &rel],
                    &[],
                );
                git.optional(sync)?;
                git.retry(
                    dir,
                    "submodule-update",
                    &["submodule", "update", "--init", "--force", "--", &rel],
                )?;
                submodules_recursive(git, &sub_dir, mode, disk_gate, depth + 1, visited)?;
            } else {
                git.messages.push(format!(
                    "Warning: uninitialized submodule -{pinned_oid} {rel}"
                ));
            }
            continue;
        }
        let mut sub_repo = gix::open(&sub_dir)?;
        ensure!(
            sub_repo.workdir().is_some_and(|p| {
                dunce::canonicalize(p)
                    .ok()
                    .zip(dunce::canonicalize(&sub_dir).ok())
                    .is_some_and(|(a, b)| crate::path::identity(&a) == crate::path::identity(&b))
            }),
            "Invalid initialized submodule path: {}",
            sub_dir.display()
        );
        let pinned_id = gix::ObjectId::from_hex(pinned_oid.as_bytes())?;
        if !sub_repo.has_object(pinned_id) {
            if mode == SyncMode::ForceMirror {
                let sync = git.command_at(
                    dir,
                    "submodule-sync",
                    &["submodule", "sync", "--", &rel],
                    &[],
                );
                git.optional(sync)?;
            }
            let remote = resolve_submodule_remote(&sub_repo)?;
            git.retry(
                &sub_dir,
                "submodule-fetch",
                &["fetch", "--recurse-submodules=no", "--", &remote],
            )?;
            sub_repo = gix::open(&sub_dir)?;
            if !sub_repo.has_object(pinned_id) {
                git.retry(
                    &sub_dir,
                    "submodule-fetch",
                    &[
                        "fetch",
                        "--recurse-submodules=no",
                        "--",
                        &remote,
                        &pinned_oid,
                    ],
                )?;
                sub_repo = gix::open(&sub_dir)?;
            }
        }
        let head_oid = sub_repo.head_id().ok().map(|id| id.to_string());
        let is_detached = sub_repo.head().is_ok_and(|h| h.is_detached());
        {
            let _disk = acquire_disk(disk_gate, git.cancel)?;
            if mode == SyncMode::ForceMirror {
                if is_detached && head_oid.as_deref() == Some(pinned_oid.as_str()) {
                    git.retry(
                        &sub_dir,
                        "submodule-update",
                        &[
                            "reset",
                            "--hard",
                            "--no-recurse-submodules",
                            &pinned_oid,
                            "--",
                        ],
                    )?;
                } else {
                    git.retry(
                        &sub_dir,
                        "submodule-update",
                        &[
                            "checkout",
                            "-f",
                            "--detach",
                            "--no-recurse-submodules",
                            &pinned_oid,
                            "--",
                        ],
                    )?;
                    if git_dir_has_pending_state(sub_repo.git_dir()) {
                        git.command_at(
                            &sub_dir,
                            "submodule-update",
                            &[
                                "reset",
                                "--hard",
                                "--no-recurse-submodules",
                                &pinned_oid,
                                "--",
                            ],
                            &[],
                        )?;
                    }
                }
                if git.options.clean_untracked {
                    let cleaned =
                        git.command_at(&sub_dir, "submodule-update", &["clean", "-fdx"], &[]);
                    git.optional(cleaned)?;
                }
            } else if head_oid.as_deref() != Some(pinned_oid.as_str()) {
                git.retry(
                    dir,
                    "submodule-update",
                    &["submodule", "update", "--no-fetch", "--", &rel],
                )?;
            }
        }
        submodules_recursive(git, &sub_dir, mode, disk_gate, depth + 1, visited)?;
    }
    Ok(())
}

fn submodules(git: &mut Git<'_>, mode: SyncMode, disk_gate: Option<&DiskGate>) -> Result<()> {
    let mut visited = BTreeSet::new();
    let dir = git.cwd.to_path_buf();
    submodules_recursive(git, &dir, mode, disk_gate, 0, &mut visited)
}
fn synchronize(
    git: &mut Git<'_>,
    root: &Path,
    committed: &mut Vec<String>,
    disk_gate: Option<&DiskGate>,
    on_step: &(dyn Fn(SyncStep) + Sync),
) -> Result<()> {
    on_step(SyncStep::LockCheck);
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
    on_step(SyncStep::Fetch);
    let before = refs(git, true)?;
    let mirror = if mode == SyncMode::ForceMirror {
        Some(crate::mirror::fetch(git, git.cwd, "fetch")?)
    } else {
        git.retry(
            git.cwd,
            "fetch",
            &["fetch", "--all", "--recurse-submodules=no"],
        )?;
        None
    };
    on_step(SyncStep::CommitLog);
    let after = refs(git, true)?;
    *committed = commits(git, &before, &after)?;
    match mode {
        SyncMode::FetchOnly => return Ok(()),
        SyncMode::SafeFastForward => {
            on_step(SyncStep::Worktree);
            let _disk = acquire_disk(disk_gate, git.cancel)?;
            git.retry(
                git.cwd,
                "worktree",
                &["pull", "--ff-only", "--recurse-submodules=no"],
            )?;
        }
        SyncMode::ForceMirror => {
            on_step(SyncStep::Worktree);
            let mirror = mirror.context("Missing force-mirror remote snapshot")?;
            let remote = &mirror.primary;
            let default = mirror
                .default
                .as_deref()
                .context("Remote HEAD does not advertise a default branch")?;
            let short = format!("{remote}/{default}");
            let target = format!("refs/remotes/{short}");
            let fetched = after
                .get(&short)
                .with_context(|| format!("Missing default branch {short}"))?;
            let head_matches = Some(&fetched.oid) == mirror.head_oid.as_ref()
                || (before.get(&short).map(|b| &b.oid) != Some(&fetched.oid)
                    && mirror.head_oid.as_deref().is_some_and(|advertised| {
                        git.command_quiet_stdout(
                            git.cwd,
                            "ref-snapshot",
                            &["merge-base", "--is-ancestor", advertised, &fetched.oid],
                            &[],
                        )
                        .is_ok()
                    }));
            ensure!(
                head_matches,
                "Remote default branch changed during fetch: {short}. Retry sync."
            );
            let head_ref = format!("refs/remotes/{remote}/HEAD");
            if repo
                .find_reference(head_ref.as_str())
                .ok()
                .and_then(|r| r.target().try_name().map(|n| n.as_bstr().to_string()))
                .as_deref()
                != Some(target.as_str())
            {
                git.command("ref-snapshot", &["symbolic-ref", &head_ref, &target])?;
            }
            if !git.options.clean_untracked {
                protect_untracked(git, git.cwd, &target)?;
            }
            {
                let _disk = acquire_disk(disk_gate, git.cancel)?;
                let expected_head = format!("refs/heads/{default}");
                let on_default = repo
                    .head_name()
                    .ok()
                    .flatten()
                    .is_some_and(|n| n.as_bstr() == expected_head.as_bytes())
                    && repo.head_id().is_ok();
                if on_default {
                    // Already symbolically on the default branch: a single `reset --hard`
                    // resets HEAD, index, worktree, and any merge state in one tree pass.
                    git.retry(
                        git.cwd,
                        "worktree",
                        &["reset", "--hard", "--no-recurse-submodules", &target, "--"],
                    )?;
                } else {
                    // checkout rejects a branch held by another worktree before touching files.
                    git.retry(
                        git.cwd,
                        "worktree",
                        &[
                            "checkout",
                            "-f",
                            "-B",
                            default,
                            "--no-recurse-submodules",
                            &target,
                            "--",
                        ],
                    )?;
                    if git_dir_has_pending_state(repo.git_dir()) {
                        git.command(
                            "worktree",
                            &["reset", "--hard", "--no-recurse-submodules", &target, "--"],
                        )?;
                    }
                }
                if git.options.clean_untracked {
                    git.command("worktree", &["clean", "-fdx"])?;
                }
            }
            if git.options.sync_all_branches {
                on_step(SyncStep::Branches);
                let _disk = acquire_disk(disk_gate, git.cancel)?;
                mirror_branches(git, &after, remote, default, &mirror)?
            }
        }
    }
    if git.cwd.join(".gitmodules").try_exists()? {
        on_step(SyncStep::Submodules);
    }
    submodules(git, mode, disk_gate)
}

pub fn sync_one(
    root: &Path,
    repo: &Repository,
    options: &Options,
    exe: &GitExecutable,
    cancel: &Cancellation,
) -> RepoResult {
    sync_one_with_progress(root, repo, options, exe, cancel, &|_| {})
}

pub fn sync_one_with_progress(
    root: &Path,
    repo: &Repository,
    options: &Options,
    exe: &GitExecutable,
    cancel: &Cancellation,
    on_step: &(dyn Fn(SyncStep) + Sync),
) -> RepoResult {
    sync_one_internal(root, repo, options, exe, cancel, None, false, on_step)
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn sync_one_internal(
    root: &Path,
    repo: &Repository,
    options: &Options,
    exe: &GitExecutable,
    cancel: &Cancellation,
    disk_gate: Option<&DiskGate>,
    compute_ahead_behind: bool,
    on_step: &(dyn Fn(SyncStep) + Sync),
) -> RepoResult {
    let mut result = RepoResult {
        repo: repo.clone(),
        started_at: Utc::now(),
        ..Default::default()
    };
    let start = Instant::now();
    let mut git = Git::new(exe, &repo.path, options, cancel);
    result.error = synchronize(&mut git, root, &mut result.commits, disk_gate, on_step)
        .err()
        .map(|e| redact(&format!("{e:#}")));
    if !cancel.is_canceled()
        && let Ok(fresh) = crate::inventory::Inventory::inspect_single(
            root,
            &repo.path,
            compute_ahead_behind,
            cancel,
        )
    {
        result.repo = fresh;
    }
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
    pub extra_excludes: Vec<String>,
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
                    && self.category.as_ref().is_none_or(|c| {
                        // A category selects its whole subtree, matching the sidebar tree.
                        r.category.eq_ignore_ascii_case(c)
                            || (!c.is_empty()
                                && r.category.get(..c.len() + 1).is_some_and(|head| {
                                    head.ends_with('/') && head[..c.len()].eq_ignore_ascii_case(c)
                                }))
                    })
                    && (!self.retry_failed
                        || history
                            .iter()
                            .any(|h| h.repo.path == r.path && h.error.is_some()))
            })
            .cloned()
            .collect())
    }
}

#[cfg(test)]
mod unit_tests {
    use super::*;
    use crate::platform::{ExitReason, ProcessLauncher, ProcessOutput};
    use chrono::Utc;
    use std::path::PathBuf;

    struct DummyLauncher;
    impl ProcessLauncher for DummyLauncher {
        fn execute(
            &self,
            _: &Path,
            _: &[String],
            _: &[u8],
            _: std::time::Duration,
            _: &Cancellation,
        ) -> Result<ProcessOutput> {
            Ok(ProcessOutput {
                stdout: Vec::new(),
                stderr: Vec::new(),
                code: 0,
                reason: ExitReason::Completed,
                tree_exited: true,
            })
        }
    }

    fn make_op(category: &str, outcome: &str, stderr: &str, cwd: &Path) -> crate::git::Operation {
        let now = Utc::now();
        crate::git::Operation {
            category: category.into(),
            command: "git ...".into(),
            working_directory: cwd.to_path_buf(),
            started_at: now,
            completed_at: now,
            elapsed_milliseconds: 1.0,
            exit_code: if outcome == "success" { 0 } else { 1 },
            outcome: outcome.into(),
            tree_exited: true,
            process_started: true,
            active_command_count: 1,
            logical_operation_id: 1,
            command_attempt_id: 1,
            attempt_number: 1,
            stdout: String::new(),
            stderr: stderr.into(),
        }
    }

    #[test]
    fn category_selection_includes_its_subtree_case_insensitively() {
        let repo = |cat: &str, name: &str| Repository {
            name: name.into(),
            category: cat.into(),
            path: PathBuf::from(format!("C:/lib/{cat}/{name}")),
            ..Default::default()
        };
        let repos = [
            repo("tools", "rg"),
            repo("Tools/rust", "fd"),
            repo("toolsmith", "x"),
            repo("", "root"),
        ];
        let pick = |c: &str| {
            Selection {
                category: Some(c.into()),
                ..Default::default()
            }
            .select(&repos, &[])
            .unwrap()
            .into_iter()
            .map(|r| r.name)
            .collect::<Vec<_>>()
        };
        assert_eq!(pick("TOOLS"), vec!["rg", "fd"]);
        assert_eq!(pick("tools/RUST"), vec!["fd"]);
        assert_eq!(pick(""), vec!["root"]);
    }

    #[test]
    fn parse_submodule_status_line_handles_parenthesized_paths_and_uninit() {
        assert_eq!(
            parse_submodule_status_line("-0123456789abcdef0123456789abcdef01234567 deps/uninit")
                .unwrap(),
            None
        );
        assert_eq!(
            parse_submodule_status_line(
                " 0123456789abcdef0123456789abcdef01234567 deps/foo (bar) (v1.0)"
            )
            .unwrap(),
            Some("deps/foo (bar)")
        );
        assert_eq!(
            parse_submodule_status_line("+0123456789abcdef0123456789abcdef01234567 deps/foo (bar)")
                .unwrap(),
            Some("deps/foo")
        );
    }

    #[test]
    fn classify_preserves_last_failed_operation_before_diagnostic_success() {
        let exe = DummyLauncher;
        let opts = Options::default();
        let cancel = Cancellation::new().unwrap();
        let temp = tempfile::tempdir().unwrap();
        std::process::Command::new("git")
            .args(["init", "-q"])
            .current_dir(temp.path())
            .status()
            .unwrap();

        let mut git = Git::new(&exe, temp.path(), &opts, &cancel);
        git.operations
            .push(make_op("fetch", "timeout", "timed out", temp.path()));
        git.operations
            .push(make_op("remote-probe", "success", "", temp.path()));
        assert_eq!(
            classify(&git, Some("git fetch failed"), 0),
            Diagnostic::NetworkTimeout
        );

        git.operations.clear();
        git.operations.push(make_op(
            "fetch",
            "failed",
            "fatal: Unable to create '.git/index.lock': File exists.",
            temp.path(),
        ));
        git.operations
            .push(make_op("remote-probe", "success", "", temp.path()));
        assert_eq!(
            classify(&git, Some("unable to update refs"), 0),
            Diagnostic::LockExistsRecent
        );

        git.operations.clear();
        git.operations.push(make_op(
            "submodule-update",
            "failed",
            "sub error",
            temp.path(),
        ));
        git.operations
            .push(make_op("remote-probe", "success", "", temp.path()));
        assert_eq!(
            classify(&git, Some("submodule update failed"), 0),
            Diagnostic::SubmoduleFailure
        );
    }

    #[test]
    fn classify_handles_auth_mutex_timeout_and_missing_git_binary() {
        let exe = DummyLauncher;
        let opts = Options::default();
        let cancel = Cancellation::new().unwrap();
        let git = Git::new(&exe, Path::new("."), &opts, &cancel);

        for msg in [
            "error: 401 Unauthorized",
            "fatal: unable to access ...: error: 403",
            "Host key verification failed.",
            "git@host: Permission denied (publickey).",
        ] {
            assert_eq!(
                classify(&git, Some(msg), 0),
                Diagnostic::AuthenticationFailure,
                "{msg}"
            );
        }

        assert_eq!(
            classify(&git, Some("Timed out waiting for MyGitPuller_abc mutex"), 0),
            Diagnostic::NetworkTimeout
        );
        assert_eq!(
            classify(&git, Some("git.exe was not found on PATH"), 0),
            Diagnostic::UnknownGitFailure
        );
        assert_eq!(
            classify(&git, Some("remote: Repository not found."), 0),
            Diagnostic::RemoteNotFoundOrNoAccess
        );
        let _ = PathBuf::new();
    }
}
