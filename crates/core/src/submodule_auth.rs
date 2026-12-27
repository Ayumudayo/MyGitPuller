use crate::{
    git::is_ssh_remote,
    inventory::safe_repository,
    path,
    platform::{Cancellation, ExitReason, GitExecutable, NamedMutex, ProcessLauncher},
    redact::{https_fallback_url, redact},
};
use anyhow::{Context, Result, ensure};
use std::{
    collections::{BTreeMap, BTreeSet},
    path::{Path, PathBuf},
    time::Duration,
};

const PROBE_TIMEOUT: Duration = Duration::from_secs(15);
const MAX_SUBMODULE_DEPTH: usize = 16;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ProbeStatus {
    /// Anonymous HTTPS `ls-remote` succeeded without any credentials.
    Public,
    /// Anonymous HTTPS returned an auth error or 404 (private repo or removed/moved).
    PrivateOrInaccessible(String),
    /// Network timeout, DNS failure, or transient transport error.
    NetworkError(String),
}

#[derive(Debug, Clone)]
pub struct SubmoduleSshEntry {
    /// Path relative to the top-level repository root (e.g. `GLib` or `deps/sub`).
    pub rel_path: String,
    /// Enclosing repository directory whose `.git/config` references the submodule.
    pub owner_dir: PathBuf,
    /// Initialized submodule worktree directory if present on disk.
    pub module_dir: Option<PathBuf>,
    /// Original SSH URL found in `.gitmodules` or local Git config.
    pub ssh_url: String,
    /// Candidate HTTPS URL derived via `redact::https_fallback_url`.
    pub https_url: String,
    /// Whether `url.<https_url>.insteadOf = <ssh_url>` is already configured locally.
    pub already_https: bool,
    /// Result of anonymous HTTPS public-access probe.
    pub status: ProbeStatus,
}

#[derive(Debug, Clone)]
pub struct SubmoduleProbeReport {
    pub repo_path: PathBuf,
    pub has_gitmodules: bool,
    pub entries: Vec<SubmoduleSshEntry>,
}

#[derive(Debug, Clone)]
pub struct SshAuthCheck {
    pub rel_path: String,
    pub ssh_url: String,
    pub host: Option<String>,
    pub ok: bool,
    pub detail: String,
}

#[derive(Debug, Clone)]
pub(crate) struct GitmodulesItem {
    pub name: String,
    pub path: String,
    pub url: Option<String>,
}

/// Parses `.gitmodules` inside `dir` using `gix::config::File` without following includes.
pub(crate) fn parse_gitmodules(dir: &Path) -> Result<Vec<GitmodulesItem>> {
    let file_path = dir.join(".gitmodules");
    if !file_path.try_exists()? {
        return Ok(Vec::new());
    }
    let cfg = gix::config::File::from_path_no_includes(file_path, gix::config::Source::Local)
        .context("Failed to parse .gitmodules")?;
    let mut items = Vec::new();
    for section in cfg.sections_by_name("submodule").into_iter().flatten() {
        let Some(name_b) = section.header().subsection_name() else {
            continue;
        };
        let name = String::from_utf8_lossy(name_b.as_ref()).into_owned();
        let Some(path_b) = section.value("path") else {
            continue;
        };
        let rel = String::from_utf8_lossy(path_b.as_ref()).trim().to_owned();
        if rel.is_empty() {
            continue;
        }
        let url = section
            .value("url")
            .map(|u| String::from_utf8_lossy(u.as_ref()).trim().to_owned())
            .filter(|u| !u.is_empty());
        items.push(GitmodulesItem {
            name,
            path: rel,
            url,
        });
    }
    Ok(items)
}

/// Returns `(ssh_url, https_url)` pairs directly declared in `dir/.gitmodules`.
pub(crate) fn direct_gitmodules_ssh_urls(
    dir: &Path,
    aliases: &BTreeMap<String, String>,
) -> Vec<(String, String)> {
    let Ok(items) = parse_gitmodules(dir) else {
        return Vec::new();
    };
    let mut out = Vec::new();
    let mut seen = BTreeSet::new();
    for item in items {
        let Some(url) = item.url else { continue };
        if !is_ssh_remote(&url) {
            continue;
        }
        if let Some(https) = https_fallback_url(&url, aliases) {
            let pair = (url, https.to_string());
            if seen.insert(pair.clone()) {
                out.push(pair);
            }
        }
    }
    out
}

fn has_insteadof_override(repo_dir: &Path, https_url: &str, ssh_url: &str) -> bool {
    let Ok(repo) = gix::open(repo_dir) else {
        return false;
    };
    let snap = repo.config_snapshot();
    for section in snap
        .plumbing()
        .sections_by_name("url")
        .into_iter()
        .flatten()
    {
        let Some(sub) = section.header().subsection_name() else {
            continue;
        };
        if <[u8]>::ne(sub.as_ref(), https_url.as_bytes()) {
            continue;
        }
        if section
            .values("insteadOf")
            .iter()
            .any(|v| <[u8]>::eq(v.as_ref(), ssh_url.as_bytes()))
        {
            return true;
        }
    }
    false
}

/// Extracts `user@host` (or `host`) from an SSH remote URL for terminal guidance (`ssh -T <host>`).
pub fn extract_ssh_target(raw: &str) -> Option<String> {
    if !is_ssh_remote(raw) {
        return None;
    }
    if let Ok(u) = url::Url::parse(raw)
        && u.scheme().eq_ignore_ascii_case("ssh")
    {
        let host = u.host_str()?;
        let user = u.username();
        return Some(if user.is_empty() {
            host.to_owned()
        } else {
            format!("{user}@{host}")
        });
    }
    let (host, rest) = raw.split_once(':')?;
    if host.contains(['\\', '/']) || rest.is_empty() {
        return None;
    }
    Some(host.to_owned())
}

fn collect_recursive(
    owner_dir: &Path,
    prefix: &str,
    aliases: &BTreeMap<String, String>,
    depth: usize,
    visited: &mut BTreeSet<String>,
    seen_keys: &mut BTreeSet<(String, String, String)>,
    out: &mut Vec<SubmoduleSshEntry>,
) -> Result<()> {
    if depth > MAX_SUBMODULE_DEPTH {
        return Ok(());
    }
    let canonical = dunce::canonicalize(owner_dir).unwrap_or_else(|_| owner_dir.to_path_buf());
    if !visited.insert(path::identity(&canonical)) {
        return Ok(());
    }
    let items = parse_gitmodules(owner_dir)?;
    let owner_repo = gix::open(owner_dir).ok();
    for item in items {
        let rel_display = if prefix.is_empty() {
            item.path.clone()
        } else {
            format!("{prefix}/{}", item.path)
        };
        let sub_dir = path::below(owner_dir, Path::new(&item.path)).ok();
        let initialized_dir = sub_dir
            .as_ref()
            .filter(|d| d.join(".git").try_exists().unwrap_or(false))
            .cloned();

        let mut candidate_urls = Vec::new();
        if let Some(url) = item.url {
            candidate_urls.push(url);
        }
        if let Some(ref repo) = owner_repo
            && let Some(cfg_url) = repo
                .config_snapshot()
                .string(format!("submodule.{}.url", item.name).as_str())
        {
            let s = String::from_utf8_lossy(cfg_url.as_ref()).trim().to_owned();
            if !s.is_empty() && !candidate_urls.contains(&s) {
                candidate_urls.push(s);
            }
        }
        if let Some(ref mod_dir) = initialized_dir
            && let Ok(sub_repo) = gix::open(mod_dir)
        {
            for rname in sub_repo.remote_names() {
                let rname = rname.to_string();
                if let Some(raw) = sub_repo
                    .config_snapshot()
                    .string(format!("remote.{rname}.url").as_str())
                {
                    let s = String::from_utf8_lossy(raw.as_ref()).trim().to_owned();
                    if !s.is_empty() && !candidate_urls.contains(&s) {
                        candidate_urls.push(s);
                    }
                }
            }
        }

        for raw_url in candidate_urls {
            if !is_ssh_remote(&raw_url) {
                continue;
            }
            let Some(https) = https_fallback_url(&raw_url, aliases) else {
                continue;
            };
            let https_url = https.to_string();
            let key = (
                path::identity(&canonical),
                rel_display.clone(),
                raw_url.clone(),
            );
            if !seen_keys.insert(key) {
                continue;
            }
            let already_https = has_insteadof_override(owner_dir, &https_url, &raw_url)
                && initialized_dir
                    .as_ref()
                    .is_none_or(|m| has_insteadof_override(m, &https_url, &raw_url));
            out.push(SubmoduleSshEntry {
                rel_path: rel_display.clone(),
                owner_dir: canonical.clone(),
                module_dir: initialized_dir.clone(),
                ssh_url: raw_url,
                https_url,
                already_https,
                status: ProbeStatus::NetworkError(String::new()),
            });
        }

        if let Some(mod_dir) = initialized_dir
            && mod_dir.join(".gitmodules").try_exists().unwrap_or(false)
        {
            collect_recursive(
                &mod_dir,
                &rel_display,
                aliases,
                depth + 1,
                visited,
                seen_keys,
                out,
            )?;
        }
    }
    Ok(())
}

/// Probes a single HTTPS URL anonymously (no credentials, no SSH, no interactive prompts)
/// to determine whether the repository is publicly readable over HTTPS.
pub(crate) fn probe_public_https_with(
    exe: &dyn ProcessLauncher,
    cwd: &Path,
    https_url: &str,
    cancel: &Cancellation,
) -> Result<ProbeStatus> {
    cancel.check()?;
    let args: Vec<String> = [
        "-c",
        "credential.helper=",
        "-c",
        "core.askPass=",
        "ls-remote",
        "--",
        https_url,
        "HEAD",
    ]
    .into_iter()
    .map(str::to_owned)
    .collect();
    let out = exe.execute(cwd, &args, &[], PROBE_TIMEOUT, cancel)?;
    cancel.check()?;
    if out.reason == ExitReason::Completed && out.code == 0 {
        return Ok(ProbeStatus::Public);
    }
    if out.reason == ExitReason::TimedOut {
        return Ok(ProbeStatus::NetworkError(
            "Timed out checking HTTPS access".into(),
        ));
    }
    let stderr = String::from_utf8_lossy(&out.stderr);
    let detail = redact(stderr.trim());
    let low = detail.to_lowercase();
    if low.contains("401")
        || low.contains("403")
        || low.contains("404")
        || low.contains("authentication failed")
        || low.contains("could not read username")
        || low.contains("terminal prompts disabled")
        || low.contains("repository not found")
        || low.contains("project you were looking for could not be found")
        || low.contains("access denied")
        || low.contains("permission denied")
        || (low.contains("not found") && !low.contains("was not found on path"))
    {
        Ok(ProbeStatus::PrivateOrInaccessible(detail))
    } else {
        Ok(ProbeStatus::NetworkError(detail))
    }
}

/// Collects SSH submodule URLs inside `repo_path` (recursively) and probes each unique
/// candidate HTTPS URL anonymously to detect whether it is publicly accessible.
/// Never touches SSH keys or runs SSH commands.
pub fn probe_submodules(
    root: &Path,
    repo_path: &Path,
    aliases: &BTreeMap<String, String>,
    cancel: &Cancellation,
) -> Result<SubmoduleProbeReport> {
    let _repo = safe_repository(root, repo_path)?;
    let canonical = dunce::canonicalize(repo_path)?;
    let has_gitmodules = canonical.join(".gitmodules").try_exists()?;
    let mut entries = Vec::new();
    let mut visited = BTreeSet::new();
    let mut seen_keys = BTreeSet::new();
    if has_gitmodules {
        collect_recursive(
            &canonical,
            "",
            aliases,
            0,
            &mut visited,
            &mut seen_keys,
            &mut entries,
        )?;
    }
    if !entries.is_empty() {
        let exe = GitExecutable::resolve()?;
        let mut cache: BTreeMap<String, ProbeStatus> = BTreeMap::new();
        for entry in &mut entries {
            if let Some(cached) = cache.get(&entry.https_url) {
                entry.status = cached.clone();
                continue;
            }
            let status = probe_public_https_with(&exe, &canonical, &entry.https_url, cancel)?;
            cache.insert(entry.https_url.clone(), status.clone());
            entry.status = status;
        }
    }
    tracing::info!(
        repo = %canonical.display(),
        has_gitmodules,
        ssh_submodules = entries.len(),
        public_count = entries.iter().filter(|e| e.status == ProbeStatus::Public).count(),
        "probed submodule SSH URLs for public HTTPS access"
    );
    Ok(SubmoduleProbeReport {
        repo_path: canonical,
        has_gitmodules,
        entries,
    })
}

fn ensure_local_insteadof(
    exe: &dyn ProcessLauncher,
    repo_dir: &Path,
    https_url: &str,
    ssh_url: &str,
    cancel: &Cancellation,
) -> Result<()> {
    if has_insteadof_override(repo_dir, https_url, ssh_url) {
        return Ok(());
    }
    ensure!(
        https_url.starts_with("https://") || https_url.starts_with("http://"),
        "Invalid HTTPS override URL"
    );
    ensure!(!ssh_url.starts_with('-'), "Invalid SSH source URL");
    let key = format!("url.{https_url}.insteadOf");
    let args = vec![
        "config".into(),
        "--local".into(),
        "--add".into(),
        key,
        ssh_url.to_owned(),
    ];
    let out = exe.execute(repo_dir, &args, &[], PROBE_TIMEOUT, cancel)?;
    ensure!(
        out.reason == ExitReason::Completed && out.code == 0,
        "git config failed in {}: {}",
        repo_dir.display(),
        redact(String::from_utf8_lossy(&out.stderr).trim())
    );
    Ok(())
}

/// Persists `url.<https_url>.insteadOf = <ssh_url>` in local Git config for each
/// selected submodule's enclosing repository and (if initialized) the submodule itself.
/// This keeps `.gitmodules` untouched so `ForceMirror` and `git submodule sync` never revert it.
pub fn apply_https_overrides(
    root: &Path,
    repo_path: &Path,
    entries: &[SubmoduleSshEntry],
    cancel: &Cancellation,
) -> Result<usize> {
    let repo = safe_repository(root, repo_path)?;
    let _lease = NamedMutex::acquire(
        "MyGitPuller_",
        repo.common_dir(),
        Duration::from_secs(30),
        cancel,
    )?;
    let exe = GitExecutable::resolve()?;
    let mut configured = 0usize;
    for entry in entries {
        cancel.check()?;
        let _owner = safe_repository(root, &entry.owner_dir)?;
        ensure_local_insteadof(
            &exe,
            &entry.owner_dir,
            &entry.https_url,
            &entry.ssh_url,
            cancel,
        )?;
        if let Some(mod_dir) = &entry.module_dir
            && mod_dir.join(".git").try_exists().unwrap_or(false)
        {
            ensure_local_insteadof(&exe, mod_dir, &entry.https_url, &entry.ssh_url, cancel)?;
        }
        configured += 1;
    }
    tracing::info!(
        repo = %repo_path.display(),
        configured,
        "applied local HTTPS insteadOf overrides for SSH submodules"
    );
    Ok(configured)
}

/// Tests SSH authentication against each unique SSH URL in `entries`.
/// Must only be invoked AFTER the user explicitly confirms ownership/access.
pub fn probe_ssh_auth(
    root: &Path,
    repo_path: &Path,
    entries: &[SubmoduleSshEntry],
    cancel: &Cancellation,
) -> Result<Vec<SshAuthCheck>> {
    let _repo = safe_repository(root, repo_path)?;
    let exe = GitExecutable::resolve()?;
    let probe_dir = std::env::temp_dir();
    let mut checks = Vec::new();
    let mut seen = BTreeSet::new();
    for entry in entries {
        cancel.check()?;
        if !seen.insert(entry.ssh_url.clone()) {
            continue;
        }
        let args = vec![
            "ls-remote".into(),
            "--".into(),
            entry.ssh_url.clone(),
            "HEAD".into(),
        ];
        let out = exe.execute(&probe_dir, &args, &[], PROBE_TIMEOUT, cancel)?;
        cancel.check()?;
        let ok = out.reason == ExitReason::Completed && out.code == 0;
        let detail = if ok {
            String::new()
        } else if out.reason == ExitReason::TimedOut {
            "Timed out testing SSH connection".into()
        } else {
            redact(String::from_utf8_lossy(&out.stderr).trim())
        };
        checks.push(SshAuthCheck {
            rel_path: entry.rel_path.clone(),
            ssh_url: entry.ssh_url.clone(),
            host: extract_ssh_target(&entry.ssh_url),
            ok,
            detail,
        });
    }
    Ok(checks)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::platform::ProcessOutput;
    use std::cell::RefCell;

    struct StubLauncher {
        seen_args: RefCell<Vec<Vec<String>>>,
        response: (ExitReason, u32, String),
    }

    impl ProcessLauncher for StubLauncher {
        fn execute(
            &self,
            _cwd: &Path,
            args: &[String],
            _input: &[u8],
            _timeout: Duration,
            _cancel: &Cancellation,
        ) -> Result<ProcessOutput> {
            self.seen_args.borrow_mut().push(args.to_vec());
            Ok(ProcessOutput {
                stdout: Vec::new(),
                stderr: self.response.2.as_bytes().to_vec(),
                code: self.response.1,
                reason: self.response.0,
                tree_exited: true,
            })
        }
    }

    #[test]
    fn extract_ssh_target_handles_scp_and_ssh_scheme() {
        assert_eq!(
            extract_ssh_target("git@github.com:org/repo.git").as_deref(),
            Some("git@github.com")
        );
        assert_eq!(
            extract_ssh_target("ssh://git@gitlab.example.com/team/sub.git").as_deref(),
            Some("git@gitlab.example.com")
        );
        assert_eq!(extract_ssh_target("https://github.com/org/repo.git"), None);
    }

    #[test]
    fn public_https_probe_disables_credentials_and_classifies_outcomes() {
        let cancel = Cancellation::new().unwrap();
        let cwd = std::env::temp_dir();

        let ok_stub = StubLauncher {
            seen_args: RefCell::new(Vec::new()),
            response: (ExitReason::Completed, 0, String::new()),
        };
        let status = probe_public_https_with(
            &ok_stub,
            &cwd,
            "https://github.com/example/pub.git",
            &cancel,
        )
        .unwrap();
        assert_eq!(status, ProbeStatus::Public);
        let args = ok_stub.seen_args.borrow();
        assert!(
            args[0]
                .windows(2)
                .any(|w| w == ["-c", "credential.helper="])
        );
        assert!(args[0].windows(2).any(|w| w == ["-c", "core.askPass="]));

        let priv_stub = StubLauncher {
            seen_args: RefCell::new(Vec::new()),
            response: (
                ExitReason::Completed,
                128,
                "remote: Repository not found.\nfatal: repository 'https://github.com/example/priv.git/' not found".into(),
            ),
        };
        let status = probe_public_https_with(
            &priv_stub,
            &cwd,
            "https://github.com/example/priv.git",
            &cancel,
        )
        .unwrap();
        assert!(matches!(status, ProbeStatus::PrivateOrInaccessible(_)));

        let timeout_stub = StubLauncher {
            seen_args: RefCell::new(Vec::new()),
            response: (ExitReason::TimedOut, 1, String::new()),
        };
        let status = probe_public_https_with(
            &timeout_stub,
            &cwd,
            "https://github.com/example/slow.git",
            &cancel,
        )
        .unwrap();
        assert!(matches!(status, ProbeStatus::NetworkError(_)));
    }
}
