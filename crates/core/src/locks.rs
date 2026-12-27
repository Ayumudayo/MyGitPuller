use crate::{
    path,
    platform::{self, Cancellation, LockDeletionLease, LockOutcome},
};
use anyhow::Result;
use gix::bstr::ByteSlice;
use serde::{Deserialize, Serialize};
use std::{
    fs, io,
    path::{Path, PathBuf},
    time::Duration,
};
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LockEvent {
    pub path: PathBuf,
    pub outcome: LockOutcome,
    pub detail: Option<String>,
}
fn directories(path: &Path) -> Result<Vec<fs::DirEntry>> {
    match fs::symlink_metadata(path) {
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(vec![]),
        Err(e) => Err(e.into()),
        Ok(m) if path::reparse(&m) => anyhow::bail!("Reparse point: {}", path.display()),
        Ok(_) => Ok(fs::read_dir(path)?.collect::<io::Result<_>>()?),
    }
}
pub fn recover(
    repo: &gix::Repository,
    age: Duration,
    observed: Option<&Path>,
    cancel: &Cancellation,
) -> Result<Vec<LockEvent>> {
    scan(repo, age, observed, true, cancel)
}
pub fn inspect(
    repo: &gix::Repository,
    age: Duration,
    cleanup: bool,
    cancel: &Cancellation,
) -> Result<Vec<LockEvent>> {
    scan(repo, age, None, cleanup, cancel)
}
fn scan(
    repo: &gix::Repository,
    age: Duration,
    observed: Option<&Path>,
    cleanup: bool,
    cancel: &Cancellation,
) -> Result<Vec<LockEvent>> {
    let mut events = vec![];
    let mut pending = std::collections::BTreeMap::<PathBuf, Vec<_>>::new();
    let mut admins = vec![
        dunce::canonicalize(repo.git_dir())?,
        dunce::canonicalize(repo.common_dir())?,
    ];
    admins.sort();
    admins.dedup();
    let mut todo = vec![];
    for admin in admins {
        todo.push((admin.clone(), admin, "admin"));
    }
    while let Some((admin, dir, kind)) = todo.pop() {
        cancel.check()?;
        let children = match directories(&dir) {
            Ok(c) => c,
            Err(e) => {
                events.push(LockEvent {
                    path: dir,
                    outcome: LockOutcome::IncompleteScan,
                    detail: Some(e.to_string()),
                });
                continue;
            }
        };
        for child in children {
            let p = child.path();
            let m = match fs::symlink_metadata(&p) {
                Ok(m) => m,
                Err(e) => {
                    events.push(LockEvent {
                        path: p,
                        outcome: LockOutcome::IncompleteScan,
                        detail: Some(e.to_string()),
                    });
                    continue;
                }
            };
            if path::reparse(&m) {
                events.push(LockEvent {
                    path: p,
                    outcome: LockOutcome::RetainedUnknownOwner,
                    detail: Some("Reparse point".into()),
                });
                continue;
            }
            if m.is_file()
                && p.extension()
                    .is_some_and(|e| e.eq_ignore_ascii_case("lock"))
                && kind != "modules"
            {
                let observed = observed.is_some_and(|v| path::identity(v) == path::identity(&p));
                let (outcome, detail) = if !cleanup {
                    (LockOutcome::Candidate, None)
                } else {
                    match platform::lease_lock(&admin, &p, age, observed) {
                        Ok(Ok(lease)) => {
                            pending.entry(admin.clone()).or_default().push((p, lease));
                            continue;
                        }
                        Ok(Err(outcome)) => (outcome, None),
                        Err(e) => (LockOutcome::RetainedUnknownOwner, Some(e.to_string())),
                    }
                };
                events.push(LockEvent {
                    path: p,
                    outcome,
                    detail,
                });
            } else if m.is_dir() {
                let name = child.file_name();
                let lower = name.to_string_lossy().to_ascii_lowercase();
                match (kind, lower.as_str()) {
                    ("admin", "refs" | "logs") | ("tree", _) => {
                        todo.push((admin.clone(), p, "tree"))
                    }
                    ("admin", "reftable") => todo.push((admin.clone(), p, "flat")),
                    ("admin", "objects") => todo.push((admin.clone(), p.join("info"), "flat")),
                    ("admin", "modules") => todo.push((admin.clone(), p, "modules")),
                    ("modules", _) => match p.join("HEAD").try_exists() {
                        Ok(true) => todo.push((p.clone(), p, "admin")),
                        Ok(false) => todo.push((admin.clone(), p, "modules")),
                        Err(e) => events.push(LockEvent {
                            path: p,
                            outcome: LockOutcome::IncompleteScan,
                            detail: Some(e.to_string()),
                        }),
                    },
                    _ => (),
                }
            }
        }
    }
    for (admin, leases) in pending {
        cancel.check()?;
        // All candidate identities and their ancestors are pinned before the owner snapshot.
        let active = platform::git_present(&admin);
        for (path, lease) in leases {
            cancel.check()?;
            let (outcome, detail) = match &active {
                Err(e) => (LockOutcome::RetainedUnknownOwner, Some(e.to_string())),
                Ok(true) => (LockOutcome::RetainedActiveOwner, None),
                Ok(false) => match lease.remove() {
                    Ok(o) => (o, None),
                    Err(e) => (LockOutcome::RetainedUnknownOwner, Some(e.to_string())),
                },
            };
            events.push(LockEvent {
                path,
                outcome,
                detail,
            });
        }
    }
    Ok(events)
}

pub fn reported_lock(stderr: &str, cwd: &Path) -> Option<PathBuf> {
    for line in stderr.lines() {
        let lower = line.to_ascii_lowercase();
        if let Some(reference) = line
            .trim()
            .strip_prefix("error: fetching ref refs/")
            .and_then(|s| s.strip_suffix(" failed: reference already exists"))
            && !reference.is_empty()
            && !reference.chars().any(char::is_whitespace)
            && gix::validate::reference::name(format!("refs/{reference}").as_bytes().as_bstr())
                .is_ok()
        {
            let git = gix::open(cwd).ok()?;
            return Some(git.common_dir().join(format!("refs/{reference}.lock")));
        }
        let Some(start) = lower.find("unable to create '") else {
            continue;
        };
        let Some(end) = lower.rfind("': file exists") else {
            continue;
        };
        let Some(name) = line.get(start + "unable to create '".len()..end) else {
            continue;
        };
        let file = PathBuf::from(name);
        if file
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("lock"))
        {
            let repo = gix::open(cwd).ok()?;
            let cwd_base =
                dunce::canonicalize(cwd).unwrap_or_else(|_| path::lexical_normalize(cwd));
            let Some(full) = path::lexical_join(&cwd_base, &file) else {
                continue;
            };
            for admin in [repo.git_dir(), repo.common_dir()] {
                let admin_base =
                    dunce::canonicalize(admin).unwrap_or_else(|_| path::lexical_normalize(admin));
                let Some(rel) = path::strip_identity_prefix(&full, &admin_base) else {
                    continue;
                };
                if rel
                    .components()
                    .any(|c| !matches!(c, std::path::Component::Normal(_)))
                {
                    continue;
                }
                let rel_lower = rel
                    .to_string_lossy()
                    .replace('\\', "/")
                    .to_ascii_lowercase();
                if !rel_lower.is_empty()
                    && (!rel_lower.contains('/')
                        || ["refs/", "logs/", "modules/", "objects/info/", "reftable/"]
                            .iter()
                            .any(|p| rel_lower.starts_with(p)))
                {
                    return Some(full);
                }
            }
        }
    }
    None
}
