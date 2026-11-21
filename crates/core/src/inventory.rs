use crate::{
    config::{self, LibraryConfig},
    path::{self, CanonicalPath},
    platform::Cancellation,
    redact::redact,
};
use anyhow::{Context, Result, ensure};
use gix::bstr::ByteSlice;
use serde::{Deserialize, Serialize};
use std::{
    collections::BTreeMap,
    fs, io,
    path::{Path, PathBuf},
};

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct Repository {
    pub name: String,
    pub category: String,
    pub path: PathBuf,
    pub common_dir: PathBuf,
    pub branch: Option<String>,
    pub head: Option<String>,
    pub upstream: Option<String>,
    pub ahead: Option<usize>,
    pub behind: Option<usize>,
    pub dirty: Option<bool>,
    pub remote_url: Option<String>,
}

#[derive(Debug, Clone, Default)]
pub struct Inventory {
    pub root: PathBuf,
    pub repos: Vec<Repository>,
    pub warnings: Vec<String>,
}

pub fn ignored(name: &str) -> bool {
    [".git", ".mygitpuller", ".vs", "bin", "obj", "node_modules"]
        .iter()
        .any(|s| name.eq_ignore_ascii_case(s))
}
pub fn safe_repository(root: &Path, p: &Path) -> Result<gix::Repository> {
    let rel = p.strip_prefix(root)?;
    let target = path::below(root, rel)?;
    ensure!(
        !rel.components()
            .any(|c| ignored(&c.as_os_str().to_string_lossy())),
        "Reserved library path"
    );
    let dot = target.join(".git");
    ensure!(
        !path::reparse(&fs::symlink_metadata(&dot)?),
        "Reparse .git marker"
    );
    let repo = gix::open(&target)?;
    ensure!(
        repo.workdir()
            .is_some_and(|w| dunce::canonicalize(w).ok().as_deref() == Some(target.as_path())),
        "Not a worktree: {}",
        target.display()
    );
    Ok(repo)
}
fn remote_url(repo: &gix::Repository) -> Option<String> {
    repo.config_snapshot()
        .string("remote.origin.url")
        .map(|s| redact(&s.to_str_lossy()))
}
fn remote_fingerprint(value: &str, checkout: &Path) -> Option<String> {
    use sha2::{Digest, Sha256};
    let raw = value.trim();
    if raw.is_empty() || raw.chars().any(char::is_control) || raw.contains("::") {
        return None;
    }
    let local = |p: &Path| {
        let absolute = checkout.join(p);
        let normalized = dunce::canonicalize(&absolute).unwrap_or(absolute);
        format!(
            "local\0{}",
            path::identity(&normalized).trim_end_matches(if cfg!(windows) {
                ".GIT"
            } else {
                ".git"
            })
        )
    };
    let key = if Path::new(raw).is_absolute() {
        local(Path::new(raw))
    } else if raw.contains("://") || raw.contains(':') {
        let url = if raw.contains("://") {
            url::Url::parse(raw).ok()?
        } else {
            let (host, path) = raw.split_once(':')?;
            if host.contains(['/', '\\']) || path.is_empty() {
                return None;
            }
            url::Url::parse(&format!("ssh://{host}/{}", path.trim_start_matches('/'))).ok()?
        };
        if url.scheme() == "file" {
            local(&url.to_file_path().ok()?)
        } else {
            let default_port = match url.scheme() {
                "http" => 80,
                "https" => 443,
                "ssh" => 22,
                "git" => 9418,
                _ => return None,
            };
            let path = url.path().trim_matches('/');
            let path = path
                .get(..path.len().saturating_sub(4))
                .filter(|_| path.to_ascii_lowercase().ends_with(".git"))
                .unwrap_or(path);
            if path.is_empty() {
                return None;
            }
            let port = url.port().filter(|p| *p != default_port).unwrap_or(0);
            format!(
                "network\0{}\0{port}\0{path}",
                url.host_str()?.trim_end_matches('.').to_ascii_lowercase()
            )
        }
    } else {
        local(Path::new(raw))
    };
    Some(format!("{:x}", Sha256::digest(key.as_bytes())))
}
fn ahead_count(a: gix::Id<'_>, b: gix::Id<'_>, cancel: &Cancellation) -> Option<usize> {
    if a == b {
        return Some(0);
    }
    a.ancestors()
        .with_hidden([b.detach()])
        .all()
        .ok()?
        .try_fold(0usize, |n, i| {
            if cancel.is_canceled() {
                None
            } else {
                i.ok().map(|_| n + 1)
            }
        })
}
pub fn snapshot(
    root: &Path,
    p: &Path,
    repo: &gix::Repository,
    details: bool,
    cancel: &Cancellation,
) -> Result<Repository> {
    let name = repo.head_name()?;
    let head = repo.head_id().ok();
    let upstream = name
        .as_ref()
        .and_then(|n| {
            repo.branch_remote_tracking_ref_name(n.as_ref(), gix::remote::Direction::Fetch)
        })
        .transpose()?;
    let tracking = upstream
        .as_ref()
        .and_then(|n| repo.find_reference(n.as_ref()).ok())
        .and_then(|mut r| r.peel_to_id().ok());
    let (ahead, behind) = if details && let (Some(a), Some(b)) = (head, tracking) {
        (ahead_count(a, b, cancel), ahead_count(b, a, cancel))
    } else {
        (None, None)
    };
    let rel = p.strip_prefix(root)?;
    Ok(Repository {
        name: p
            .file_name()
            .context("Missing repository name")?
            .to_string_lossy()
            .into(),
        category: rel
            .parent()
            .unwrap_or(Path::new(""))
            .to_string_lossy()
            .replace('\\', "/"),
        path: p.into(),
        common_dir: dunce::canonicalize(repo.common_dir())?,
        branch: name.map(|s| s.shorten().to_string()),
        head: head.map(|s| s.to_string()[..7].to_owned()),
        upstream: upstream.map(|s| s.shorten().to_string()),
        ahead,
        behind,
        dirty: if details {
            Some(
                repo.status(gix::progress::Discard)?
                    .should_interrupt_owned(cancel.interrupt_flag())
                    .untracked_files(gix::status::UntrackedFiles::Collapsed)
                    .into_iter(None)?
                    .next()
                    .transpose()?
                    .is_some(),
            )
        } else {
            None
        },
        remote_url: remote_url(repo),
    })
}
impl Inventory {
    pub fn scan(
        root: &Path,
        excluded: &[String],
        details: bool,
        cancel: &Cancellation,
    ) -> Result<Self> {
        let root = CanonicalPath::existing(root)?.as_path().to_owned();
        ensure!(root.is_dir(), "Invalid library root");
        let excluded: Vec<_> = path::exclusions(excluded)?
            .iter()
            .map(|x| path::identity(&root.join(x)))
            .collect();
        let mut inv = Self {
            root: root.clone(),
            ..Default::default()
        };
        let mut todo = vec![root.clone()];
        while let Some(dir) = todo.pop() {
            cancel.check()?;
            if dir != root {
                let id = path::identity(&dir);
                if excluded.contains(&id) {
                    continue;
                }
                match fs::symlink_metadata(dir.join(".git")) {
                    Ok(_) => {
                        let attempt = (|| -> Result<()> {
                            let repo = safe_repository(&root, &dir)?;
                            if repo
                                .git_dir()
                                .components()
                                .collect::<Vec<_>>()
                                .windows(2)
                                .any(|p| {
                                    p[0].as_os_str() == ".git" && p[1].as_os_str() == "modules"
                                })
                            {
                                return Ok(());
                            }
                            if excluded.iter().any(|s| s.starts_with(&(id.clone() + "/"))) {
                                inv.warnings
                                    .push(format!("Excluded subtree inside {}", dir.display()));
                                return Ok(());
                            }
                            inv.repos
                                .push(snapshot(&root, &dir, &repo, details, cancel)?);
                            Ok(())
                        })();
                        if let Err(e) = attempt {
                            inv.warnings.push(format!("{}: {e:#}", dir.display()));
                        }
                        continue;
                    }
                    Err(e) if e.kind() == io::ErrorKind::NotFound => (),
                    Err(e) => {
                        inv.warnings.push(format!("{}: {e}", dir.display()));
                        continue;
                    }
                }
            }
            let entries = match fs::read_dir(&dir) {
                Ok(e) => e,
                Err(e) if dir == root => return Err(e.into()),
                Err(e) => {
                    inv.warnings.push(format!("{}: {e}", dir.display()));
                    continue;
                }
            };
            for child in entries {
                let result = (|| -> io::Result<()> {
                    let child = child?;
                    if ignored(&child.file_name().to_string_lossy()) {
                        return Ok(());
                    }
                    if child.file_type()?.is_dir()
                        && !path::reparse(&fs::symlink_metadata(child.path())?)
                    {
                        todo.push(child.path())
                    }
                    Ok(())
                })();
                if let Err(e) = result {
                    inv.warnings.push(format!("{}: {e}", dir.display()))
                }
            }
        }
        cancel.check()?;
        inv.repos.sort_by_key(|r| path::identity(&r.path));
        let mut urls = BTreeMap::<String, Vec<String>>::new();
        for r in &inv.repos {
            if let Some(key) = r
                .remote_url
                .as_deref()
                .and_then(|s| remote_fingerprint(s, &r.path))
            {
                urls.entry(key)
                    .or_default()
                    .push(r.path.display().to_string());
            }
        }
        for repos in urls.values().filter(|v| v.len() > 1) {
            inv.warnings
                .push(format!("Duplicate remote: {}", repos.join(", ")))
        }
        Ok(inv)
    }
    pub fn prepare(&mut self, conf: &LibraryConfig, cancel: &Cancellation) -> Result<()> {
        config::preserve_exclusions(
            &self.root,
            &conf.excluded_paths,
            conf.default_options.timeout(),
            cancel,
        )?;
        let cache = path::below(&self.root, Path::new(".git_repo_cache.json"))?;
        if cache.try_exists()? {
            ensure!(cache.is_file(), "Legacy cache is not a file");
            let target = self.root.join(format!(
                ".git_repo_cache.json.legacy-v1.{}.bak",
                chrono::Utc::now().format("%Y%m%dT%H%M%S%fZ")
            ));
            if let Err(e) = fs::rename(&cache, &target) {
                self.warnings
                    .push(format!("Archiving {}: {e}", cache.display()))
            }
        }
        Ok(())
    }
}
#[cfg(test)]
mod remote_tests {
    use super::*;
    #[test]
    fn canonical_remotes_group_local_spaces_and_protocol_aliases() {
        let cwd = Path::new(r"C:\Library");
        let fingerprint = |url| remote_fingerprint(url, cwd).unwrap();
        assert_eq!(
            fingerprint(r"C:\Git backups\a.git"),
            fingerprint("file:///C:/Git%20backups/a")
        );
        assert_eq!(
            fingerprint("ssh://host:22/a.git"),
            fingerprint("git@host:a")
        );
        assert_eq!(
            fingerprint("https://user:dummy@HOST/a.git?x=1"),
            fingerprint("git@host:a")
        );
        assert_ne!(fingerprint("ssh://host:2222/a"), fingerprint("git@host:a"));
        assert_ne!(fingerprint("https://host/A"), fingerprint("https://host/a"));
    }
}
