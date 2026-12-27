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
    borrow::Cow,
    collections::BTreeMap,
    fs, io,
    path::{Component, Path, PathBuf},
    sync::atomic::{AtomicUsize, Ordering},
};

const MAX_COMMIT_WALK: usize = 10_000;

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
    pub excluded_repos: Vec<Repository>,
    pub warnings: Vec<String>,
}

/// Returns the first exclusion rule in `excluded_paths` that covers `repo_path`
/// (either an exact match or an ancestor directory match).
pub fn matching_exclusion<'a>(
    root: &Path,
    repo_path: &Path,
    excluded_paths: &'a [String],
) -> Option<&'a str> {
    let id = path::identity(repo_path);
    excluded_paths.iter().find_map(|rule| {
        let rule_id = path::identity(&root.join(rule));
        (id == rule_id || id.starts_with(&(rule_id + "/"))).then_some(rule.as_str())
    })
}

pub fn ignored(name: &str) -> bool {
    [".git", ".mygitpuller", ".vs", "bin", "obj", "node_modules"]
        .iter()
        .any(|s| name.eq_ignore_ascii_case(s))
}
fn validate_rel_components(rel: &Path) -> Result<()> {
    let mut has_component = false;
    for component in rel.components() {
        let Component::Normal(part) = component else {
            anyhow::bail!("Expected child path: {}", rel.display());
        };
        let s = part.to_str().context("Invalid Unicode path")?;
        path::validate_name(s)?;
        ensure!(!ignored(s), "Reserved library path");
        has_component = true;
    }
    ensure!(has_component, "Expected child path");
    Ok(())
}

fn open_repo_at_canonical_root(
    root_canon: &Path,
    target_in: &Path,
    isolated: bool,
    verify_ancestors: bool,
) -> Result<gix::Repository> {
    let rel = path::strip_identity_prefix(target_in, root_canon)
        .context("Repository is outside the library root")?;
    let target = if verify_ancestors {
        let verified = path::below(root_canon, &rel)?;
        ensure!(
            !rel.components()
                .any(|c| ignored(&c.as_os_str().to_string_lossy())),
            "Reserved library path"
        );
        verified
    } else {
        validate_rel_components(&rel)?;
        target_in.to_path_buf()
    };
    let dot = target.join(".git");
    ensure!(
        !path::reparse(&fs::symlink_metadata(&dot)?),
        "Reparse .git marker"
    );
    let repo = if isolated {
        gix::open_opts(&target, gix::open::Options::isolated())?
    } else {
        gix::open(&target)?
    };
    let target_id = path::identity(&target);
    ensure!(
        repo.workdir().is_some_and(|w| {
            (!verify_ancestors && path::identity(w) == target_id)
                || dunce::canonicalize(w)
                    .ok()
                    .is_some_and(|cw| path::identity(&cw) == target_id)
        }),
        "Not a worktree: {}",
        target.display()
    );
    Ok(repo)
}

pub fn safe_repository(root: &Path, p: &Path) -> Result<gix::Repository> {
    let root_canon = CanonicalPath::existing(root)?;
    let p_canon = dunce::canonicalize(p).unwrap_or_else(|_| p.to_path_buf());
    let target = if p_canon.as_os_str().is_empty() {
        p
    } else {
        &p_canon
    };
    open_repo_at_canonical_root(root_canon.as_path(), target, false, true)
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
    let drive_relative = raw.len() >= 2
        && raw.as_bytes()[0].is_ascii_alphabetic()
        && raw.as_bytes()[1] == b':'
        && !raw.contains("://");
    let key = if Path::new(raw).is_absolute() || drive_relative {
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
            if cancel.is_canceled() || n >= MAX_COMMIT_WALK {
                None
            } else {
                i.ok().map(|_| n + 1)
            }
        })
}
fn check_worktree_dirty(repo: &gix::Repository, cancel: &Cancellation) -> Result<bool> {
    Ok(repo
        .status(gix::progress::Discard)?
        .should_interrupt_owned(cancel.interrupt_flag())
        .untracked_files(gix::status::UntrackedFiles::Collapsed)
        .tree_index_track_renames(gix::status::tree_index::TrackRenames::Disabled)
        .index_worktree_rewrites(None)
        .index_worktree_options_mut(|opts| {
            opts.thread_limit = Some(1);
        })
        .into_iter(None)?
        .next()
        .transpose()?
        .is_some())
}

pub fn snapshot(
    root: &Path,
    p: &Path,
    repo: &gix::Repository,
    details: bool,
    cancel: &Cancellation,
) -> Result<Repository> {
    snapshot_with_options(root, p, repo, details, details, cancel)
}

pub fn snapshot_with_options(
    root: &Path,
    p: &Path,
    repo: &gix::Repository,
    compute_dirty: bool,
    compute_ahead_behind: bool,
    cancel: &Cancellation,
) -> Result<Repository> {
    let name = repo.head_name()?;
    let head = repo.head_id().ok();
    let upstream = name
        .as_ref()
        .and_then(|n| {
            repo.branch_remote_tracking_ref_name(n.as_ref(), gix::remote::Direction::Fetch)
        })
        .transpose()
        .ok()
        .flatten();
    let tracking = if compute_ahead_behind {
        upstream
            .as_ref()
            .and_then(|n| repo.find_reference(n.as_ref()).ok())
            .and_then(|mut r| r.peel_to_id().ok())
    } else {
        None
    };
    let (ahead, behind) = if compute_ahead_behind && let (Some(a), Some(b)) = (head, tracking) {
        (ahead_count(a, b, cancel), ahead_count(b, a, cancel))
    } else {
        (None, None)
    };
    let rel = path::strip_identity_prefix(p, root).context("Repository is outside library root")?;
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
        dirty: if compute_dirty {
            Some(check_worktree_dirty(repo, cancel)?)
        } else {
            None
        },
        remote_url: remote_url(repo),
    })
}

/// Controls how deeply and concurrently [`Inventory::scan_with_options`] inspects repositories.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ScanOptions {
    pub details: bool,
    /// When `true` (and `details` is `true`), inspect working-tree cleanliness via `repo.status()`.
    /// Bulk GUI scans set this to `false` and probe the single selected repository on demand.
    pub compute_dirty: bool,
    pub compute_ahead_behind: bool,
    pub workers: usize,
    pub include_excluded: bool,
}

impl Default for ScanOptions {
    fn default() -> Self {
        Self {
            details: true,
            compute_dirty: true,
            compute_ahead_behind: true,
            workers: 6,
            include_excluded: false,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct FileStamp {
    modified_secs: i64,
    modified_nanos: u32,
    len: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RepoStamp {
    head: Option<FileStamp>,
    config: Option<FileStamp>,
    packed_refs: Option<FileStamp>,
    branch_ref: Option<(String, Option<FileStamp>)>,
    upstream_ref: Option<(String, Option<FileStamp>)>,
    compute_ahead_behind: bool,
}

/// Opaque per-repository `.git` metadata stamps used to skip re-reading
/// unchanged repositories on subsequent scans.
#[derive(Debug, Clone, Default)]
pub struct InventoryStamps {
    entries: BTreeMap<String, RepoStamp>,
}

impl InventoryStamps {
    pub fn remove_ids(&mut self, ids: &std::collections::BTreeSet<String>) {
        self.entries.retain(|k, _| !ids.contains(k));
    }
}

/// A scanned or cached inventory paired with its `.git` metadata stamps.
#[derive(Debug, Clone, Default)]
pub struct CachedInventory {
    pub inventory: Inventory,
    pub stamps: InventoryStamps,
}

impl CachedInventory {
    pub fn save_cache(&self, excluded: &[String]) -> Result<()> {
        self.inventory
            .save_cache_with_stamps(excluded, &self.stamps)
    }
}

#[derive(Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct InventoryCache {
    schema_version: u32,
    excluded_paths: Vec<String>,
    repos: Vec<Repository>,
    #[serde(default)]
    excluded_repos: Vec<Repository>,
    warnings: Vec<String>,
    #[serde(default)]
    stamps: BTreeMap<String, RepoStamp>,
    saved_at: chrono::DateTime<chrono::Utc>,
}

const INVENTORY_CACHE_FILE: &str = "inventory-cache.json";
const INVENTORY_CACHE_VERSION: u32 = 3;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum DotGitKind {
    Dir,
    File,
}

#[derive(Debug, Clone)]
struct DiscoveredRepo {
    dir: PathBuf,
    kind: DotGitKind,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum InspectSource {
    CacheHit,
    FastDirect,
    GixFallback,
}

enum InspectOutcome {
    SkipSubmodule,
    Inspected {
        repo: Box<Repository>,
        stamp: Option<Box<RepoStamp>>,
        source: InspectSource,
    },
}

enum FastSnapshot {
    Ready(Box<Repository>, Box<RepoStamp>),
    NeedsAheadBehind(Box<RepoStamp>),
    Fallback,
}

#[derive(Default)]
struct ParsedBranchConfig {
    remote: Option<String>,
    merge: Option<String>,
}

#[derive(Default)]
struct ParsedGitConfig {
    origin_url: Option<String>,
    remotes: BTreeMap<String, Vec<String>>,
    branches: BTreeMap<String, ParsedBranchConfig>,
}

enum RefspecMatch {
    Matched(String),
    None,
    Fallback,
}

enum ResolveRef {
    Found {
        oid: String,
        loose_stamp: Option<FileStamp>,
    },
    Unborn {
        loose_stamp: Option<FileStamp>,
    },
    Fallback,
}

struct PackedRefs {
    stamp: Option<FileStamp>,
    refs: BTreeMap<String, String>,
}

fn file_stamp_from_meta(meta: &fs::Metadata) -> Option<FileStamp> {
    if !meta.is_file() {
        return None;
    }
    let modified = meta.modified().ok()?;
    let (secs, nanos) = match modified.duration_since(std::time::UNIX_EPOCH) {
        Ok(d) => (d.as_secs() as i64, d.subsec_nanos()),
        Err(e) => {
            let d = e.duration();
            (-(d.as_secs() as i64), d.subsec_nanos())
        }
    };
    Some(FileStamp {
        modified_secs: secs,
        modified_nanos: nanos,
        len: meta.len(),
    })
}

fn file_stamp(path: &Path) -> Option<FileStamp> {
    let meta = fs::metadata(path).ok()?;
    file_stamp_from_meta(&meta)
}

fn ref_path(git_dir: &Path, ref_name: &str) -> PathBuf {
    let mut p = git_dir.to_path_buf();
    for seg in ref_name.split('/') {
        p.push(seg);
    }
    p
}

fn is_valid_oid(s: &str) -> bool {
    (s.len() == 40 || s.len() == 64) && s.bytes().all(|b| b.is_ascii_hexdigit())
}

fn is_submodule_git_dir(git_dir: &Path) -> bool {
    git_dir
        .components()
        .collect::<Vec<_>>()
        .windows(2)
        .any(|p| p[0].as_os_str() == ".git" && p[1].as_os_str() == "modules")
}

fn is_submodule_git_file(dir: &Path) -> Option<bool> {
    let content = fs::read_to_string(dir.join(".git")).ok()?;
    let first_line = content.lines().next()?.trim();
    let raw = first_line.strip_prefix("gitdir:")?.trim();
    if raw.is_empty() {
        return None;
    }
    let target = if Path::new(raw).is_absolute() {
        PathBuf::from(raw)
    } else {
        dir.join(raw)
    };
    Some(is_submodule_git_dir(&target))
}

fn validate_cached_stamp(dir: &Path, stamp: &RepoStamp, compute_ahead_behind: bool) -> bool {
    if stamp.compute_ahead_behind != compute_ahead_behind {
        return false;
    }
    let git_dir = dir.join(".git");
    if git_dir.join("commondir").exists() {
        return false;
    }
    if file_stamp(&git_dir.join("HEAD")) != stamp.head {
        return false;
    }
    if file_stamp(&git_dir.join("config")) != stamp.config {
        return false;
    }
    if file_stamp(&git_dir.join("packed-refs")) != stamp.packed_refs {
        return false;
    }
    if let Some((ref_name, expected)) = &stamp.branch_ref
        && file_stamp(&ref_path(&git_dir, ref_name)) != *expected
    {
        return false;
    }
    if let Some((ref_name, expected)) = &stamp.upstream_ref
        && file_stamp(&ref_path(&git_dir, ref_name)) != *expected
    {
        return false;
    }
    true
}

fn parse_git_config_value(raw: &str) -> Option<String> {
    let trimmed = raw.trim_start();
    // Bail on multi-line continuations (odd trailing backslashes outside quotes).
    let trailing_bs = trimmed.bytes().rev().take_while(|&b| b == b'\\').count();
    if trailing_bs % 2 == 1 {
        return None;
    }
    let mut out = String::with_capacity(trimmed.len());
    let mut chars = trimmed.chars().peekable();
    let mut in_quotes = false;
    let mut trimmed_len = 0usize;
    while let Some(ch) = chars.next() {
        match ch {
            '"' => {
                in_quotes = !in_quotes;
                trimmed_len = out.len();
            }
            '#' | ';' if !in_quotes => break,
            '\\' => {
                let esc = chars.next()?;
                match esc {
                    '\\' => out.push('\\'),
                    '"' => out.push('"'),
                    'n' => out.push('\n'),
                    't' => out.push('\t'),
                    'b' => out.push('\x08'),
                    _ => return None,
                }
                trimmed_len = out.len();
            }
            c => {
                out.push(c);
                if in_quotes || !c.is_whitespace() {
                    trimmed_len = out.len();
                }
            }
        }
    }
    if in_quotes {
        return None;
    }
    out.truncate(trimmed_len);
    Some(out)
}

fn parse_section_header(line: &str) -> Option<(String, Option<String>)> {
    let inner = line.strip_prefix('[')?;
    let mut chars = inner.chars().peekable();
    let mut section = String::new();
    while let Some(&c) = chars.peek() {
        if c.is_ascii_alphanumeric() || c == '-' {
            section.push(c.to_ascii_lowercase());
            chars.next();
        } else {
            break;
        }
    }
    if section.is_empty() {
        return None;
    }
    let mut saw_space = false;
    while let Some(&c) = chars.peek() {
        if c == ' ' || c == '\t' {
            saw_space = true;
            chars.next();
        } else {
            break;
        }
    }
    let subsection = match chars.peek().copied() {
        Some(']') => {
            chars.next();
            None
        }
        Some('"') if saw_space => {
            chars.next();
            let mut sub = String::new();
            let mut closed = false;
            while let Some(c) = chars.next() {
                match c {
                    '"' => {
                        closed = true;
                        break;
                    }
                    '\\' => {
                        let esc = chars.next()?;
                        sub.push(esc);
                    }
                    other => sub.push(other),
                }
            }
            if !closed {
                return None;
            }
            while let Some(&c) = chars.peek() {
                if c == ' ' || c == '\t' {
                    chars.next();
                } else {
                    break;
                }
            }
            if chars.next() != Some(']') {
                return None;
            }
            Some(sub)
        }
        _ => return None,
    };
    let rest: String = chars.collect();
    let rest = rest.trim_start();
    if !rest.is_empty() && !rest.starts_with('#') && !rest.starts_with(';') {
        return None;
    }
    Some((section, subsection))
}

fn parse_git_config(text: &str) -> Option<ParsedGitConfig> {
    let text = text.strip_prefix('\u{feff}').unwrap_or(text);
    let mut out = ParsedGitConfig::default();
    let mut current: Option<(String, Option<String>)> = None;

    for raw_line in text.lines() {
        let line = raw_line.trim_start();
        if line.is_empty() || line.starts_with('#') || line.starts_with(';') {
            continue;
        }
        if line.starts_with('[') {
            let (sec, sub) = parse_section_header(line)?;
            if sec == "include" || sec == "includeif" {
                return None;
            }
            if sec == "remote"
                && let Some(name) = &sub
            {
                out.remotes.entry(name.clone()).or_default();
            }
            current = Some((sec, sub));
            continue;
        }
        let (sec, sub) = current.as_ref()?;
        let (key, val) = match line.split_once('=') {
            Some((k, v)) => (
                k.trim().to_ascii_lowercase(),
                Some(parse_git_config_value(v)?),
            ),
            None => {
                let k = line
                    .split(['#', ';'])
                    .next()
                    .unwrap_or("")
                    .trim()
                    .to_ascii_lowercase();
                (k, None)
            }
        };
        if key.is_empty() {
            continue;
        }
        match (sec.as_str(), sub.as_deref(), key.as_str()) {
            ("core", None, "bare") => {
                let is_false = val.as_deref().is_some_and(|v| {
                    matches!(
                        v.to_ascii_lowercase().as_str(),
                        "false" | "0" | "no" | "off" | ""
                    )
                });
                if !is_false {
                    return None;
                }
            }
            ("core", None, "worktree") => return None,
            ("extensions", None, "refstorage") => {
                if !val
                    .as_deref()
                    .is_some_and(|v| v.eq_ignore_ascii_case("files"))
                {
                    return None;
                }
            }
            ("remote", Some(name), "url") => {
                if name == "origin"
                    && let Some(v) = val
                {
                    out.origin_url = Some(v);
                }
            }
            ("remote", Some(name), "fetch") => {
                if let Some(v) = val {
                    let list = out.remotes.entry(name.to_owned()).or_default();
                    if v.is_empty() {
                        list.clear();
                    } else {
                        list.push(v);
                    }
                }
            }
            ("branch", Some(name), "remote") => {
                if let Some(v) = val {
                    out.branches.entry(name.to_owned()).or_default().remote = Some(v);
                }
            }
            ("branch", Some(name), "merge") => {
                if let Some(v) = val {
                    out.branches.entry(name.to_owned()).or_default().merge = Some(v);
                }
            }
            _ => (),
        }
    }
    Some(out)
}

fn map_fetch_refspec(merge_ref: &str, refspecs: &[String]) -> RefspecMatch {
    let full_merge: Cow<'_, str> = if merge_ref.starts_with("refs/") {
        Cow::Borrowed(merge_ref)
    } else {
        Cow::Owned(format!("refs/heads/{merge_ref}"))
    };
    let mut matched: Option<String> = None;
    for spec in refspecs {
        if spec.starts_with('^') {
            return RefspecMatch::Fallback;
        }
        let body = spec.strip_prefix('+').unwrap_or(spec);
        let Some((src, dst)) = body.split_once(':') else {
            continue;
        };
        if dst.is_empty() {
            continue;
        }
        let src_stars = src.bytes().filter(|&b| b == b'*').count();
        let dst_stars = dst.bytes().filter(|&b| b == b'*').count();
        let candidate = match (src_stars, dst_stars) {
            (0, 0) => (src == full_merge.as_ref()).then(|| dst.to_owned()),
            (1, 1) if src.ends_with('*') && dst.ends_with('*') => {
                let sp = &src[..src.len() - 1];
                let dp = &dst[..dst.len() - 1];
                full_merge
                    .strip_prefix(sp)
                    .map(|tail| format!("{dp}{tail}"))
            }
            _ => return RefspecMatch::Fallback,
        };
        if let Some(dest) = candidate {
            if matched.as_deref().is_some_and(|prev| prev != dest) {
                return RefspecMatch::Fallback;
            }
            matched = Some(dest);
        }
    }
    match matched {
        Some(m) => RefspecMatch::Matched(m),
        None => RefspecMatch::None,
    }
}

fn load_packed_refs(git_dir: &Path) -> PackedRefs {
    let path = git_dir.join("packed-refs");
    let Ok(meta) = fs::metadata(&path) else {
        return PackedRefs {
            stamp: None,
            refs: BTreeMap::new(),
        };
    };
    let stamp = file_stamp_from_meta(&meta);
    let mut refs = BTreeMap::new();
    if let Ok(bytes) = fs::read(&path)
        && let Ok(text) = std::str::from_utf8(&bytes)
    {
        for line in text.lines() {
            let line = line.trim();
            if line.is_empty() || line.starts_with('#') || line.starts_with('^') {
                continue;
            }
            if let Some((oid, name)) = line.split_once(' ')
                && is_valid_oid(oid)
                && !name.is_empty()
            {
                refs.insert(name.to_owned(), oid.to_ascii_lowercase());
            }
        }
    }
    PackedRefs { stamp, refs }
}

fn resolve_ref_oid(git_dir: &Path, ref_name: &str, packed: &mut Option<PackedRefs>) -> ResolveRef {
    let loose = ref_path(git_dir, ref_name);
    if let Ok(meta) = fs::metadata(&loose)
        && meta.is_file()
    {
        let stamp = file_stamp_from_meta(&meta);
        let Ok(bytes) = fs::read(&loose) else {
            return ResolveRef::Fallback;
        };
        let Ok(text) = std::str::from_utf8(&bytes) else {
            return ResolveRef::Fallback;
        };
        let s = text.trim();
        if s.starts_with("ref:") || !is_valid_oid(s) {
            return ResolveRef::Fallback;
        }
        return ResolveRef::Found {
            oid: s.to_ascii_lowercase(),
            loose_stamp: stamp,
        };
    }
    let table = packed.get_or_insert_with(|| load_packed_refs(git_dir));
    match table.refs.get(ref_name) {
        Some(oid) => ResolveRef::Found {
            oid: oid.clone(),
            loose_stamp: None,
        },
        None => ResolveRef::Unborn { loose_stamp: None },
    }
}

fn fast_snapshot_standard_repo(
    root: &Path,
    dir: &Path,
    compute_ahead_behind: bool,
) -> Result<FastSnapshot> {
    let rel =
        path::strip_identity_prefix(dir, root).context("Repository is outside library root")?;
    validate_rel_components(&rel)?;
    let git_dir = dir.join(".git");
    if git_dir.join("commondir").exists() || !git_dir.join("objects").is_dir() {
        return Ok(FastSnapshot::Fallback);
    }

    let head_path = git_dir.join("HEAD");
    let Ok(head_meta) = fs::metadata(&head_path) else {
        return Ok(FastSnapshot::Fallback);
    };
    let Some(head_stamp) = file_stamp_from_meta(&head_meta) else {
        return Ok(FastSnapshot::Fallback);
    };
    let Ok(head_bytes) = fs::read(&head_path) else {
        return Ok(FastSnapshot::Fallback);
    };
    let Ok(head_text) = std::str::from_utf8(&head_bytes) else {
        return Ok(FastSnapshot::Fallback);
    };
    let head_trimmed = head_text.trim();

    let (branch, head_ref_name, detached_oid) =
        if let Some(rest) = head_trimmed.strip_prefix("ref:") {
            let ref_name = rest.trim();
            let Some(short) = ref_name.strip_prefix("refs/heads/") else {
                return Ok(FastSnapshot::Fallback);
            };
            if short.is_empty()
                || ref_name == "refs/heads/.invalid"
                || ref_name.contains("..")
                || ref_name.contains('\\')
            {
                return Ok(FastSnapshot::Fallback);
            }
            (Some(short.to_owned()), Some(ref_name.to_owned()), None)
        } else if is_valid_oid(head_trimmed) {
            (None, None, Some(head_trimmed.to_ascii_lowercase()))
        } else {
            return Ok(FastSnapshot::Fallback);
        };

    let config_path = git_dir.join("config");
    let Ok(config_meta) = fs::metadata(&config_path) else {
        return Ok(FastSnapshot::Fallback);
    };
    let Some(config_stamp) = file_stamp_from_meta(&config_meta) else {
        return Ok(FastSnapshot::Fallback);
    };
    let Ok(config_bytes) = fs::read(&config_path) else {
        return Ok(FastSnapshot::Fallback);
    };
    let Ok(config_text) = std::str::from_utf8(&config_bytes) else {
        return Ok(FastSnapshot::Fallback);
    };
    let Some(cfg) = parse_git_config(config_text) else {
        return Ok(FastSnapshot::Fallback);
    };

    let mut upstream_full: Option<String> = None;
    let mut upstream_short: Option<String> = None;
    if let Some(branch_name) = &branch
        && let Some(bcfg) = cfg.branches.get(branch_name)
        && let (Some(rem), Some(merge)) = (bcfg.remote.as_deref(), bcfg.merge.as_deref())
    {
        if rem == "." {
            return Ok(FastSnapshot::Fallback);
        }
        if let Some(refspecs) = cfg.remotes.get(rem) {
            match map_fetch_refspec(merge, refspecs) {
                RefspecMatch::Matched(full) => {
                    let Some(short) = full.strip_prefix("refs/remotes/") else {
                        return Ok(FastSnapshot::Fallback);
                    };
                    upstream_short = Some(short.to_owned());
                    upstream_full = Some(full);
                }
                RefspecMatch::None => (),
                RefspecMatch::Fallback => return Ok(FastSnapshot::Fallback),
            }
        }
    }

    let mut packed: Option<PackedRefs> = None;
    let (head_oid, branch_ref_stamp) = if let Some(ref_name) = &head_ref_name {
        match resolve_ref_oid(&git_dir, ref_name, &mut packed) {
            ResolveRef::Found { oid, loose_stamp } => {
                (Some(oid), Some((ref_name.clone(), loose_stamp)))
            }
            ResolveRef::Unborn { loose_stamp } => (None, Some((ref_name.clone(), loose_stamp))),
            ResolveRef::Fallback => return Ok(FastSnapshot::Fallback),
        }
    } else {
        (detached_oid, None)
    };

    let mut upstream_ref_stamp = None;
    let mut needs_ahead_behind = false;
    let (ahead, behind) = if compute_ahead_behind {
        if let Some(up_ref) = &upstream_full {
            match resolve_ref_oid(&git_dir, up_ref, &mut packed) {
                ResolveRef::Found { oid, loose_stamp } => {
                    upstream_ref_stamp = Some((up_ref.clone(), loose_stamp));
                    match &head_oid {
                        Some(h) if h == &oid => (Some(0), Some(0)),
                        Some(_) => {
                            needs_ahead_behind = true;
                            (None, None)
                        }
                        None => (None, None),
                    }
                }
                ResolveRef::Unborn { loose_stamp } => {
                    upstream_ref_stamp = Some((up_ref.clone(), loose_stamp));
                    (None, None)
                }
                ResolveRef::Fallback => return Ok(FastSnapshot::Fallback),
            }
        } else {
            (None, None)
        }
    } else {
        (None, None)
    };

    let packed_refs_stamp = match packed {
        Some(p) => p.stamp,
        None => file_stamp(&git_dir.join("packed-refs")),
    };

    let stamp = RepoStamp {
        head: Some(head_stamp),
        config: Some(config_stamp),
        packed_refs: packed_refs_stamp,
        branch_ref: branch_ref_stamp,
        upstream_ref: upstream_ref_stamp,
        compute_ahead_behind,
    };

    if needs_ahead_behind {
        return Ok(FastSnapshot::NeedsAheadBehind(Box::new(stamp)));
    }

    let repo = Repository {
        name: dir
            .file_name()
            .context("Missing repository name")?
            .to_string_lossy()
            .into(),
        category: rel
            .parent()
            .unwrap_or(Path::new(""))
            .to_string_lossy()
            .replace('\\', "/"),
        path: dir.to_path_buf(),
        common_dir: git_dir,
        branch,
        head: head_oid.map(|s| s[..7].to_owned()),
        upstream: upstream_short,
        ahead,
        behind,
        dirty: None,
        remote_url: cfg.origin_url.map(|s| redact(&s)),
    };
    Ok(FastSnapshot::Ready(Box::new(repo), Box::new(stamp)))
}

fn inspect_discovered_repo(
    root: &Path,
    cand: &DiscoveredRepo,
    opts: ScanOptions,
    cached: Option<(&Repository, &RepoStamp)>,
    cancel: &Cancellation,
) -> Result<InspectOutcome> {
    let want_dirty = opts.details && opts.compute_dirty;
    let want_ahead_behind = opts.details && opts.compute_ahead_behind;

    if !want_dirty
        && cand.kind == DotGitKind::Dir
        && let Some((cached_repo, cached_stamp)) = cached
        && validate_cached_stamp(&cand.dir, cached_stamp, want_ahead_behind)
    {
        let mut repo = cached_repo.clone();
        repo.dirty = None;
        return Ok(InspectOutcome::Inspected {
            repo: Box::new(repo),
            stamp: Some(Box::new(cached_stamp.clone())),
            source: InspectSource::CacheHit,
        });
    }

    let mut fallback_stamp: Option<Box<RepoStamp>> = None;
    if !want_dirty && cand.kind == DotGitKind::Dir {
        match fast_snapshot_standard_repo(root, &cand.dir, want_ahead_behind)? {
            FastSnapshot::Ready(repo, stamp) => {
                return Ok(InspectOutcome::Inspected {
                    repo,
                    stamp: Some(stamp),
                    source: InspectSource::FastDirect,
                });
            }
            FastSnapshot::NeedsAheadBehind(stamp) => {
                fallback_stamp = Some(stamp);
            }
            FastSnapshot::Fallback => (),
        }
    }

    // Use normal (non-isolated) open when computing dirty so user/system
    // core.autocrlf and core.excludesFile are respected faithfully.
    let isolated = !want_dirty;
    let repo = open_repo_at_canonical_root(root, &cand.dir, isolated, false)?;
    if cand.kind == DotGitKind::File && is_submodule_git_dir(repo.git_dir()) {
        return Ok(InspectOutcome::SkipSubmodule);
    }
    let snap = snapshot_with_options(
        root,
        &cand.dir,
        &repo,
        want_dirty,
        want_ahead_behind,
        cancel,
    )?;
    Ok(InspectOutcome::Inspected {
        repo: Box::new(snap),
        stamp: fallback_stamp,
        source: InspectSource::GixFallback,
    })
}

fn append_duplicate_remote_warnings(repos: &[Repository], warnings: &mut Vec<String>) {
    let mut urls = BTreeMap::<String, Vec<String>>::new();
    for r in repos {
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
    for grouped in urls.values().filter(|v| v.len() > 1) {
        warnings.push(format!("Duplicate remote: {}", grouped.join(", ")))
    }
}
/// Incremental feedback emitted while a library is scanned.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ScanProgress {
    /// Number of repositories discovered so far during the directory walk.
    Discovered(usize),
    /// A repository finished its detailed status inspection.
    Inspected {
        done: usize,
        total: usize,
        name: String,
    },
}

impl Inventory {
    pub fn scan(
        root: &Path,
        excluded: &[String],
        details: bool,
        cancel: &Cancellation,
    ) -> Result<Self> {
        Self::scan_with_progress(root, excluded, details, cancel, &|_| {})
    }

    pub fn scan_with_progress(
        root: &Path,
        excluded: &[String],
        details: bool,
        cancel: &Cancellation,
        progress: &(dyn Fn(ScanProgress) + Sync),
    ) -> Result<Self> {
        let workers = if crate::platform::has_seek_penalty(root) == Some(true) {
            2
        } else {
            6
        };
        Self::scan_with_options(
            root,
            excluded,
            ScanOptions {
                details,
                compute_dirty: details,
                compute_ahead_behind: details,
                workers,
                include_excluded: false,
            },
            cancel,
            progress,
        )
    }

    pub fn scan_with_options(
        root: &Path,
        excluded: &[String],
        opts: ScanOptions,
        cancel: &Cancellation,
        progress: &(dyn Fn(ScanProgress) + Sync),
    ) -> Result<Self> {
        Self::scan_with_cache(root, excluded, opts, None, cancel, progress).map(|c| c.inventory)
    }

    /// Scans `root` while optionally reusing unchanged repositories from `cached`
    /// (verified via `.git` file mtime + size stamps when `!opts.compute_dirty`).
    pub fn scan_with_cache(
        root: &Path,
        excluded: &[String],
        opts: ScanOptions,
        cached: Option<&CachedInventory>,
        cancel: &Cancellation,
        progress: &(dyn Fn(ScanProgress) + Sync),
    ) -> Result<CachedInventory> {
        let started = std::time::Instant::now();
        let root = CanonicalPath::existing(root)?.as_path().to_owned();
        ensure!(root.is_dir(), "Invalid library root");
        tracing::debug!(
            root = %root.display(),
            details = opts.details,
            compute_dirty = opts.compute_dirty,
            compute_ahead_behind = opts.compute_ahead_behind,
            workers = opts.workers,
            include_excluded = opts.include_excluded,
            has_cache = cached.is_some(),
            "inventory scan started"
        );
        let normalized_excluded = path::exclusions(excluded)?;
        let excluded_ids: Vec<_> = normalized_excluded
            .iter()
            .map(|x| path::identity(&root.join(x)))
            .collect();
        let mut inv = Self {
            root: root.clone(),
            ..Default::default()
        };

        // Phase 1: fast directory walk with zero `gix::open` calls.
        let mut discovered: Vec<DiscoveredRepo> = Vec::new();
        let mut todo = vec![root.clone()];
        while let Some(dir) = todo.pop() {
            cancel.check()?;
            if dir != root {
                let id = path::identity(&dir);
                if excluded_ids.contains(&id) {
                    continue;
                }
                match fs::symlink_metadata(dir.join(".git")) {
                    Ok(dot_meta) => {
                        if path::reparse(&dot_meta) {
                            inv.warnings
                                .push(format!("{}: Reparse .git marker", dir.display()));
                            continue;
                        }
                        let kind = if dot_meta.is_dir() {
                            DotGitKind::Dir
                        } else {
                            if is_submodule_git_file(&dir) == Some(true) {
                                continue;
                            }
                            DotGitKind::File
                        };
                        if !excluded_ids.is_empty()
                            && excluded_ids
                                .iter()
                                .any(|s| s.starts_with(&(id.clone() + "/")))
                        {
                            match open_repo_at_canonical_root(&root, &dir, true, false) {
                                Ok(repo) => {
                                    if !is_submodule_git_dir(repo.git_dir()) {
                                        inv.warnings.push(format!(
                                            "Excluded subtree inside {}",
                                            dir.display()
                                        ));
                                    }
                                }
                                Err(e) => inv.warnings.push(format!("{}: {e:#}", dir.display())),
                            }
                            continue;
                        }
                        discovered.push(DiscoveredRepo { dir, kind });
                        progress(ScanProgress::Discovered(discovered.len()));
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
                    let meta = child.metadata()?;
                    if meta.is_dir() && !path::reparse(&meta) {
                        todo.push(child.path());
                    }
                    Ok(())
                })();
                if let Err(e) = result {
                    inv.warnings.push(format!("{}: {e}", dir.display()))
                }
            }
        }

        let cached_repos: BTreeMap<String, &Repository> = cached
            .map(|c| {
                c.inventory
                    .repos
                    .iter()
                    .chain(c.inventory.excluded_repos.iter())
                    .map(|r| (path::identity(&r.path), r))
                    .collect()
            })
            .unwrap_or_default();

        let mut stamps = InventoryStamps::default();
        let cache_hits = AtomicUsize::new(0);
        let fast_hits = AtomicUsize::new(0);
        let gix_fallbacks = AtomicUsize::new(0);

        // Phase 2: parallel inspection using stamp cache -> direct `.git` reader -> gix fallback.
        if !discovered.is_empty() {
            let next = AtomicUsize::new(0);
            let done = AtomicUsize::new(0);
            let total = discovered.len();
            let worker_count = discovered.len().min(opts.workers.clamp(1, 128));
            type SlotResult = (Vec<Repository>, Vec<(String, RepoStamp)>, Vec<String>);
            let slots: std::sync::Mutex<SlotResult> = std::sync::Mutex::new((
                Vec::with_capacity(discovered.len()),
                Vec::with_capacity(discovered.len()),
                Vec::new(),
            ));
            std::thread::scope(|scope| {
                for _ in 0..worker_count {
                    scope.spawn(|| {
                        let mut local_repos = Vec::new();
                        let mut local_stamps = Vec::new();
                        let mut local_warnings = Vec::new();
                        while !cancel.is_canceled() {
                            let idx = next.fetch_add(1, Ordering::Relaxed);
                            let Some(cand) = discovered.get(idx) else {
                                break;
                            };
                            let id = path::identity(&cand.dir);
                            let cached_pair = cached.and_then(|c| {
                                Some((*cached_repos.get(&id)?, c.stamps.entries.get(&id)?))
                            });
                            match inspect_discovered_repo(&root, cand, opts, cached_pair, cancel) {
                                Ok(InspectOutcome::SkipSubmodule) => (),
                                Ok(InspectOutcome::Inspected {
                                    repo,
                                    stamp,
                                    source,
                                }) => {
                                    match source {
                                        InspectSource::CacheHit => {
                                            cache_hits.fetch_add(1, Ordering::Relaxed);
                                        }
                                        InspectSource::FastDirect => {
                                            fast_hits.fetch_add(1, Ordering::Relaxed);
                                        }
                                        InspectSource::GixFallback => {
                                            gix_fallbacks.fetch_add(1, Ordering::Relaxed);
                                        }
                                    }
                                    if let Some(s) = stamp {
                                        local_stamps.push((id, *s));
                                    }
                                    local_repos.push(*repo);
                                }
                                Err(e) => {
                                    local_warnings.push(format!("{}: {e:#}", cand.dir.display()))
                                }
                            }
                            if opts.details {
                                progress(ScanProgress::Inspected {
                                    done: done.fetch_add(1, Ordering::Relaxed) + 1,
                                    total,
                                    name: cand
                                        .dir
                                        .file_name()
                                        .map(|n| n.to_string_lossy().into_owned())
                                        .unwrap_or_default(),
                                });
                            }
                        }
                        let mut guard = slots.lock().unwrap();
                        guard.0.extend(local_repos);
                        guard.1.extend(local_stamps);
                        guard.2.extend(local_warnings);
                    });
                }
            });
            let (repos, new_stamps, warnings) = slots.into_inner().unwrap();
            inv.repos = repos;
            stamps.entries.extend(new_stamps);
            inv.warnings.extend(warnings);
        }
        cancel.check()?;
        inv.repos.sort_by_key(|r| path::identity(&r.path));
        inv.warnings.sort();
        append_duplicate_remote_warnings(&inv.repos, &mut inv.warnings);
        if opts.include_excluded && !normalized_excluded.is_empty() {
            let (excluded_repos, excluded_stamps) =
                Self::scan_excluded_with_cache(&root, &normalized_excluded, opts, cached, cancel)?;
            inv.excluded_repos = excluded_repos;
            stamps.entries.extend(excluded_stamps);
        }
        tracing::info!(
            root = %inv.root.display(),
            repos = inv.repos.len(),
            excluded = inv.excluded_repos.len(),
            warnings = inv.warnings.len(),
            workers = opts.workers,
            cache_hits = cache_hits.load(Ordering::Relaxed),
            fast_hits = fast_hits.load(Ordering::Relaxed),
            gix_fallbacks = gix_fallbacks.load(Ordering::Relaxed),
            elapsed_ms = started.elapsed().as_millis() as u64,
            "inventory scan completed"
        );
        Ok(CachedInventory {
            inventory: inv,
            stamps,
        })
    }

    /// Fast-inspects a single repository's metadata (`branch`, `head`, `upstream`,
    /// `ahead`/`behind`, `remote_url`) without scanning the working tree for `dirty`.
    pub fn inspect_single(
        root: &Path,
        repo_path: &Path,
        compute_ahead_behind: bool,
        cancel: &Cancellation,
    ) -> Result<Repository> {
        cancel.check()?;
        let root = CanonicalPath::existing(root)?.as_path().to_owned();
        let dir = CanonicalPath::existing(repo_path)?.as_path().to_owned();
        ensure!(
            path::starts_with_identity(&dir, &root)
                && path::identity(&dir) != path::identity(&root),
            "Repository path escapes library root"
        );
        let dot_meta = fs::symlink_metadata(dir.join(".git"))?;
        ensure!(!path::reparse(&dot_meta), "Reparse .git marker");
        let kind = if dot_meta.is_dir() {
            DotGitKind::Dir
        } else {
            DotGitKind::File
        };
        let opts = ScanOptions {
            details: true,
            compute_dirty: false,
            compute_ahead_behind,
            workers: 1,
            include_excluded: false,
        };
        match inspect_discovered_repo(&root, &DiscoveredRepo { dir, kind }, opts, None, cancel)? {
            InspectOutcome::Inspected { repo, .. } => Ok(*repo),
            InspectOutcome::SkipSubmodule => anyhow::bail!("Path is a submodule worktree"),
        }
    }

    /// Inspects only the working-tree cleanliness (`dirty`) of a single repository
    /// inside `root`. Used by the GUI to probe the selected repository on demand
    /// without running `repo.status()` across the entire library.
    pub fn inspect_worktree_dirty(
        root: &Path,
        repo_path: &Path,
        cancel: &Cancellation,
    ) -> Result<bool> {
        let started = std::time::Instant::now();
        cancel.check()?;
        let repo = safe_repository(root, repo_path)?;
        let dirty = check_worktree_dirty(&repo, cancel)?;
        tracing::debug!(
            repo = %repo_path.display(),
            dirty,
            elapsed_ms = started.elapsed().as_millis() as u64,
            "on-demand worktree dirty probe completed"
        );
        Ok(dirty)
    }

    /// Discovers Git repositories covered by `excluded` paths without including them
    /// in active synchronization inventories or duplicate-remote warnings.
    pub fn scan_excluded(
        root: &Path,
        excluded: &[String],
        opts: ScanOptions,
        cancel: &Cancellation,
    ) -> Result<Vec<Repository>> {
        let root = CanonicalPath::existing(root)?.as_path().to_owned();
        let normalized = path::exclusions(excluded)?;
        if normalized.is_empty() {
            return Ok(Vec::new());
        }
        Self::scan_excluded_with_cache(&root, &normalized, opts, None, cancel)
            .map(|(repos, _)| repos)
    }

    fn scan_excluded_with_cache(
        root: &Path,
        normalized: &[String],
        opts: ScanOptions,
        cached: Option<&CachedInventory>,
        cancel: &Cancellation,
    ) -> Result<(Vec<Repository>, BTreeMap<String, RepoStamp>)> {
        if normalized.is_empty() {
            return Ok((Vec::new(), BTreeMap::new()));
        }
        let mut unique: BTreeMap<String, DiscoveredRepo> = BTreeMap::new();
        let mut todo: Vec<PathBuf> = Vec::new();
        for rel in normalized {
            cancel.check()?;
            let Ok(target) = path::below(root, Path::new(rel)) else {
                continue;
            };
            let Ok(meta) = fs::symlink_metadata(&target) else {
                continue;
            };
            if meta.is_dir() && !path::reparse(&meta) {
                todo.push(target);
            }
        }
        while let Some(dir) = todo.pop() {
            cancel.check()?;
            match fs::symlink_metadata(dir.join(".git")) {
                Ok(dot_meta) => {
                    if !path::reparse(&dot_meta) {
                        let kind = if dot_meta.is_dir() {
                            DotGitKind::Dir
                        } else {
                            if is_submodule_git_file(&dir) == Some(true) {
                                continue;
                            }
                            DotGitKind::File
                        };
                        unique
                            .entry(path::identity(&dir))
                            .or_insert(DiscoveredRepo { dir, kind });
                    }
                    continue;
                }
                Err(e) if e.kind() == io::ErrorKind::NotFound => (),
                Err(_) => continue,
            }
            let Ok(entries) = fs::read_dir(&dir) else {
                continue;
            };
            for child in entries.flatten() {
                if ignored(&child.file_name().to_string_lossy()) {
                    continue;
                }
                if let Ok(meta) = child.metadata()
                    && meta.is_dir()
                    && !path::reparse(&meta)
                {
                    todo.push(child.path());
                }
            }
        }
        let cands: Vec<DiscoveredRepo> = unique.into_values().collect();
        if cands.is_empty() {
            return Ok((Vec::new(), BTreeMap::new()));
        }
        let cached_repos: BTreeMap<String, &Repository> = cached
            .map(|c| {
                c.inventory
                    .excluded_repos
                    .iter()
                    .chain(c.inventory.repos.iter())
                    .map(|r| (path::identity(&r.path), r))
                    .collect()
            })
            .unwrap_or_default();
        type ExcludedSlot = (Vec<Repository>, Vec<(String, RepoStamp)>);
        let next = AtomicUsize::new(0);
        let worker_count = cands.len().min(opts.workers.clamp(1, 128)).max(1);
        let out: std::sync::Mutex<ExcludedSlot> =
            std::sync::Mutex::new((Vec::with_capacity(cands.len()), Vec::new()));
        std::thread::scope(|scope| {
            for _ in 0..worker_count {
                scope.spawn(|| {
                    let mut local = Vec::new();
                    let mut local_stamps = Vec::new();
                    while !cancel.is_canceled() {
                        let idx = next.fetch_add(1, Ordering::Relaxed);
                        let Some(cand) = cands.get(idx) else {
                            break;
                        };
                        let id = path::identity(&cand.dir);
                        let cached_pair = cached.and_then(|c| {
                            Some((*cached_repos.get(&id)?, c.stamps.entries.get(&id)?))
                        });
                        if let Ok(InspectOutcome::Inspected { repo, stamp, .. }) =
                            inspect_discovered_repo(root, cand, opts, cached_pair, cancel)
                        {
                            if let Some(s) = stamp {
                                local_stamps.push((id, *s));
                            }
                            local.push(*repo);
                        }
                    }
                    let mut guard = out.lock().unwrap();
                    guard.0.extend(local);
                    guard.1.extend(local_stamps);
                });
            }
        });
        cancel.check()?;
        let (mut repos, stamp_list) = out.into_inner().unwrap();
        repos.sort_by_key(|r| path::identity(&r.path));
        Ok((repos, stamp_list.into_iter().collect()))
    }

    /// Recomputes duplicate-remote warnings from active repositories only.
    pub fn rebuild_duplicate_warnings(&mut self) {
        self.warnings
            .retain(|w| !w.starts_with("Duplicate remote: "));
        append_duplicate_remote_warnings(&self.repos, &mut self.warnings);
        self.warnings.sort();
        self.warnings.dedup();
    }

    /// Loads the cached repository snapshot together with per-repository `.git` stamps.
    pub fn load_cache_entry(root: &Path, excluded: &[String]) -> Option<CachedInventory> {
        let root = CanonicalPath::existing(root).ok()?.as_path().to_owned();
        let file = config::state_path(&root, INVENTORY_CACHE_FILE).ok()?;
        let cache: InventoryCache = config::read_json(&file).ok()??;
        let normalized = path::exclusions(excluded).ok()?;
        if cache.schema_version != INVENTORY_CACHE_VERSION || cache.excluded_paths != normalized {
            tracing::debug!(
                root = %root.display(),
                cached_version = cache.schema_version,
                expected_version = INVENTORY_CACHE_VERSION,
                "inventory cache invalidated"
            );
            return None;
        }
        let mut inv = Self {
            root,
            repos: cache.repos,
            excluded_repos: cache.excluded_repos,
            warnings: cache.warnings,
        };
        inv.repos.sort_by_key(|r| path::identity(&r.path));
        inv.excluded_repos.sort_by_key(|r| path::identity(&r.path));
        tracing::debug!(
            root = %inv.root.display(),
            repos = inv.repos.len(),
            excluded = inv.excluded_repos.len(),
            stamps = cache.stamps.len(),
            "inventory cache loaded"
        );
        Some(CachedInventory {
            inventory: inv,
            stamps: InventoryStamps {
                entries: cache.stamps,
            },
        })
    }

    /// Loads the cached repository snapshot if present and matching `excluded`.
    pub fn load_cache(root: &Path, excluded: &[String]) -> Option<Self> {
        Self::load_cache_entry(root, excluded).map(|c| c.inventory)
    }

    /// Saves the current inventory snapshot together with `.git` metadata stamps.
    pub fn save_cache_with_stamps(
        &self,
        excluded: &[String],
        stamps: &InventoryStamps,
    ) -> Result<()> {
        let normalized = path::exclusions(excluded)?;
        let file = config::state_path(&self.root, INVENTORY_CACHE_FILE)?;
        config::save_json(
            &file,
            &InventoryCache {
                schema_version: INVENTORY_CACHE_VERSION,
                excluded_paths: normalized,
                repos: self.repos.clone(),
                excluded_repos: self.excluded_repos.clone(),
                warnings: self.warnings.clone(),
                stamps: stamps.entries.clone(),
                saved_at: chrono::Utc::now(),
            },
        )
    }

    /// Saves the current inventory snapshot to `.mygitpuller/inventory-cache.json`.
    pub fn save_cache(&self, excluded: &[String]) -> Result<()> {
        self.save_cache_with_stamps(excluded, &InventoryStamps::default())
    }

    /// Persists an already-updated in-memory inventory while refreshing `.git`
    /// file stamps only for `touched_paths` (preserving cached stamps for untouched repos).
    pub fn persist_after_sync(
        &self,
        excluded: &[String],
        touched_paths: &[PathBuf],
        compute_ahead_behind: bool,
    ) -> Result<()> {
        let mut stamps = Self::load_cache_entry(&self.root, excluded)
            .map(|c| c.stamps)
            .unwrap_or_default();
        for p in touched_paths {
            let id = path::identity(p);
            if let Ok(dot_meta) = fs::symlink_metadata(p.join(".git"))
                && dot_meta.is_dir()
                && !path::reparse(&dot_meta)
                && let Ok(FastSnapshot::Ready(_, stamp) | FastSnapshot::NeedsAheadBehind(stamp)) =
                    fast_snapshot_standard_repo(&self.root, p, compute_ahead_behind)
            {
                stamps.entries.insert(id, *stamp);
                continue;
            }
            stamps.entries.remove(&id);
        }
        self.save_cache_with_stamps(excluded, &stamps)
    }

    /// Incrementally re-snapshots only `targets`, keeping all other cached repositories intact.
    pub fn refresh_paths(
        existing: &Self,
        targets: &[PathBuf],
        opts: ScanOptions,
        cancel: &Cancellation,
    ) -> Result<Self> {
        Self::refresh_paths_with_stamps(existing, targets, opts, InventoryStamps::default(), cancel)
            .map(|c| c.inventory)
    }

    /// Like [`Inventory::refresh_paths`], while also updating `stamps` for the refreshed targets.
    pub fn refresh_paths_with_stamps(
        existing: &Self,
        targets: &[PathBuf],
        opts: ScanOptions,
        mut stamps: InventoryStamps,
        cancel: &Cancellation,
    ) -> Result<CachedInventory> {
        let started = std::time::Instant::now();
        let root = CanonicalPath::existing(&existing.root)?
            .as_path()
            .to_owned();
        let mut unique: BTreeMap<String, PathBuf> = BTreeMap::new();
        for p in targets {
            unique.entry(path::identity(p)).or_insert_with(|| p.clone());
        }
        struct PathRefresh {
            id: String,
            repo: Option<Repository>,
            stamp: Option<RepoStamp>,
            warning: Option<String>,
        }
        let target_list: Vec<(String, PathBuf)> = unique.into_iter().collect();
        let next = AtomicUsize::new(0);
        let worker_count = target_list.len().min(opts.workers.clamp(1, 128)).max(1);
        let updates: std::sync::Mutex<Vec<PathRefresh>> =
            std::sync::Mutex::new(Vec::with_capacity(target_list.len()));
        if !target_list.is_empty() {
            std::thread::scope(|scope| {
                for _ in 0..worker_count {
                    scope.spawn(|| {
                        let mut local = Vec::new();
                        while !cancel.is_canceled() {
                            let idx = next.fetch_add(1, Ordering::Relaxed);
                            let Some((id, dir)) = target_list.get(idx) else {
                                break;
                            };
                            let dot_meta = match fs::symlink_metadata(dir.join(".git")) {
                                Ok(m) => m,
                                Err(e) if e.kind() == io::ErrorKind::NotFound => {
                                    local.push(PathRefresh {
                                        id: id.clone(),
                                        repo: None,
                                        stamp: None,
                                        warning: None,
                                    });
                                    continue;
                                }
                                Err(e) => {
                                    local.push(PathRefresh {
                                        id: id.clone(),
                                        repo: None,
                                        stamp: None,
                                        warning: Some(format!("{}: {e}", dir.display())),
                                    });
                                    continue;
                                }
                            };
                            let attempt =
                                (|| -> Result<(Option<Repository>, Option<RepoStamp>)> {
                                    let canonical_dir =
                                        dunce::canonicalize(dir).unwrap_or_else(|_| dir.clone());
                                    let rel = path::strip_identity_prefix(&canonical_dir, &root)
                                        .context("Repository is outside the library root")?;
                                    let verified = path::below(&root, &rel)?;
                                    ensure!(!path::reparse(&dot_meta), "Reparse .git marker");
                                    let kind = if dot_meta.is_dir() {
                                        DotGitKind::Dir
                                    } else {
                                        DotGitKind::File
                                    };
                                    let cand = DiscoveredRepo {
                                        dir: verified,
                                        kind,
                                    };
                                    match inspect_discovered_repo(&root, &cand, opts, None, cancel)?
                                    {
                                        InspectOutcome::SkipSubmodule => Ok((None, None)),
                                        InspectOutcome::Inspected { repo, stamp, .. } => {
                                            Ok((Some(*repo), stamp.map(|s| *s)))
                                        }
                                    }
                                })();
                            match attempt {
                                Ok((repo, stamp)) => local.push(PathRefresh {
                                    id: id.clone(),
                                    repo,
                                    stamp,
                                    warning: None,
                                }),
                                Err(e) => local.push(PathRefresh {
                                    id: id.clone(),
                                    repo: None,
                                    stamp: None,
                                    warning: Some(format!("{}: {e:#}", dir.display())),
                                }),
                            }
                        }
                        updates.lock().unwrap().extend(local);
                    });
                }
            });
        }
        cancel.check()?;
        let mut map: BTreeMap<String, Repository> = existing
            .repos
            .iter()
            .map(|r| (path::identity(&r.path), r.clone()))
            .collect();
        let mut excluded_map: BTreeMap<String, Repository> = existing
            .excluded_repos
            .iter()
            .map(|r| (path::identity(&r.path), r.clone()))
            .collect();
        let mut warnings: Vec<String> = existing
            .warnings
            .iter()
            .filter(|w| !w.starts_with("Duplicate remote: "))
            .cloned()
            .collect();
        for PathRefresh {
            id,
            repo,
            stamp,
            warning,
        } in updates.into_inner().unwrap()
        {
            match stamp {
                Some(s) => {
                    stamps.entries.insert(id.clone(), s);
                }
                None => {
                    stamps.entries.remove(&id);
                }
            }
            if let std::collections::btree_map::Entry::Occupied(mut e) =
                excluded_map.entry(id.clone())
            {
                match repo {
                    Some(repo) => {
                        e.insert(repo);
                    }
                    None => {
                        e.remove();
                    }
                }
                continue;
            }
            match repo {
                Some(repo) => {
                    map.insert(id, repo);
                }
                None => {
                    map.remove(&id);
                }
            }
            if let Some(w) = warning {
                warnings.push(w);
            }
        }
        let mut repos: Vec<Repository> = map.into_values().collect();
        repos.sort_by_key(|r| path::identity(&r.path));
        let mut excluded_repos: Vec<Repository> = excluded_map.into_values().collect();
        excluded_repos.sort_by_key(|r| path::identity(&r.path));
        warnings.sort();
        warnings.dedup();
        append_duplicate_remote_warnings(&repos, &mut warnings);
        tracing::debug!(
            root = %root.display(),
            targets = target_list.len(),
            repos = repos.len(),
            elapsed_ms = started.elapsed().as_millis() as u64,
            "incremental inventory refresh completed"
        );
        Ok(CachedInventory {
            inventory: Self {
                root,
                repos,
                excluded_repos,
                warnings,
            },
            stamps,
        })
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
        // Windows drive-relative path should resolve as local, not ssh://c/...
        assert!(remote_fingerprint(r"C:rel\repo.git", cwd).unwrap().len() == 64);
        assert_ne!(
            fingerprint(r"C:rel\repo.git"),
            fingerprint("ssh://c/rel/repo.git")
        );
    }

    #[test]
    fn cache_round_trips_and_invalidates_when_exclusions_change() {
        let dir = tempfile::tempdir().unwrap();
        let root = CanonicalPath::existing(dir.path())
            .unwrap()
            .as_path()
            .to_owned();
        let inv = Inventory {
            root: root.clone(),
            repos: vec![Repository {
                name: "alpha".into(),
                category: "tools".into(),
                path: root.join("tools").join("alpha"),
                branch: Some("main".into()),
                head: Some("1234567".into()),
                ..Default::default()
            }],
            excluded_repos: vec![Repository {
                name: "archived".into(),
                category: "scratch".into(),
                path: root.join("scratch").join("archived"),
                branch: Some("main".into()),
                head: Some("abcdef0".into()),
                ..Default::default()
            }],
            warnings: vec!["sample".into()],
        };
        inv.save_cache(&["scratch".into()]).unwrap();
        let loaded = Inventory::load_cache(&root, &["scratch".into()]).unwrap();
        assert_eq!(loaded.repos.len(), 1);
        assert_eq!(loaded.repos[0].name, "alpha");
        assert_eq!(loaded.excluded_repos.len(), 1);
        assert_eq!(loaded.excluded_repos[0].name, "archived");
        assert_eq!(loaded.warnings, vec!["sample"]);
        // Different exclusions invalidate the cache.
        assert!(Inventory::load_cache(&root, &[]).is_none());
        assert!(Inventory::load_cache(&root, &["other".into()]).is_none());
    }

    #[test]
    fn scan_excluded_discovers_direct_and_nested_repos_outside_active_list() {
        let dir = tempfile::tempdir().unwrap();
        let root = CanonicalPath::existing(dir.path())
            .unwrap()
            .as_path()
            .to_owned();
        let active = root.join("plugins").join("active");
        let dead = root.join("plugins").join("PlayerScope");
        let archived = root.join("archive").join("legacy");
        for p in [&active, &dead, &archived] {
            fs::create_dir_all(p).unwrap();
            assert!(
                std::process::Command::new("git")
                    .args(["init", "-q"])
                    .current_dir(p)
                    .status()
                    .unwrap()
                    .success()
            );
        }
        let exclusions = vec!["plugins/PlayerScope".into(), "archive".into()];
        let cancel = Cancellation::new().unwrap();
        let without = Inventory::scan_with_options(
            &root,
            &exclusions,
            ScanOptions {
                include_excluded: false,
                ..Default::default()
            },
            &cancel,
            &|_| {},
        )
        .unwrap();
        assert_eq!(without.repos.len(), 1);
        assert!(without.excluded_repos.is_empty());

        let with = Inventory::scan_with_options(
            &root,
            &exclusions,
            ScanOptions {
                include_excluded: true,
                ..Default::default()
            },
            &cancel,
            &|_| {},
        )
        .unwrap();
        assert_eq!(with.repos.len(), 1);
        assert_eq!(with.repos[0].name, "active");
        let mut excluded_names: Vec<_> = with
            .excluded_repos
            .iter()
            .map(|r| r.name.as_str())
            .collect();
        excluded_names.sort();
        assert_eq!(excluded_names, vec!["PlayerScope", "legacy"]);
        assert_eq!(
            matching_exclusion(&root, &dead, &exclusions),
            Some("plugins/PlayerScope")
        );
        assert_eq!(
            matching_exclusion(&root, &archived, &exclusions),
            Some("archive")
        );
        assert_eq!(matching_exclusion(&root, &active, &exclusions), None);
    }

    #[test]
    fn refresh_paths_updates_only_targeted_repositories() {
        let dir = tempfile::tempdir().unwrap();
        let root = CanonicalPath::existing(dir.path())
            .unwrap()
            .as_path()
            .to_owned();
        let repo_a = root.join("a");
        let repo_b = root.join("b");
        for p in [&repo_a, &repo_b] {
            fs::create_dir_all(p).unwrap();
            let status = std::process::Command::new("git")
                .args(["init", "-q"])
                .current_dir(p)
                .status()
                .unwrap();
            assert!(status.success());
        }
        let cancel = Cancellation::new().unwrap();
        let base = Inventory::scan_with_options(
            &root,
            &[],
            ScanOptions {
                details: true,
                compute_dirty: true,
                compute_ahead_behind: false,
                workers: 2,
                include_excluded: false,
            },
            &cancel,
            &|_| {},
        )
        .unwrap();
        assert_eq!(base.repos.len(), 2);
        assert_eq!(base.repos[0].dirty, Some(false));
        assert_eq!(base.repos[1].dirty, Some(false));
        // Dirty both on disk, but refresh only repo_a.
        fs::write(repo_a.join("file.txt"), "dirty").unwrap();
        fs::write(repo_b.join("file.txt"), "dirty").unwrap();
        let refreshed = Inventory::refresh_paths(
            &base,
            std::slice::from_ref(&repo_a),
            ScanOptions {
                details: true,
                compute_dirty: true,
                compute_ahead_behind: false,
                workers: 2,
                include_excluded: false,
            },
            &cancel,
        )
        .unwrap();
        let by_name = |name: &str| {
            refreshed
                .repos
                .iter()
                .find(|r| r.name == name)
                .unwrap()
                .dirty
        };
        assert_eq!(by_name("a"), Some(true));
        assert_eq!(by_name("b"), Some(false));
    }

    fn run_git(dir: &Path, args: &[&str]) {
        let out = std::process::Command::new("git")
            .args(args)
            .current_dir(dir)
            .env("GIT_AUTHOR_NAME", "Tester")
            .env("GIT_AUTHOR_EMAIL", "tester@example.com")
            .env("GIT_COMMITTER_NAME", "Tester")
            .env("GIT_COMMITTER_EMAIL", "tester@example.com")
            .output()
            .unwrap();
        assert!(
            out.status.success(),
            "git {args:?} failed: {}",
            String::from_utf8_lossy(&out.stderr)
        );
    }

    #[test]
    fn fast_snapshot_matches_gix_across_edge_cases() {
        let dir = tempfile::tempdir().unwrap();
        let bare = dir.path().join("origin.git");
        fs::create_dir(&bare).unwrap();
        run_git(&bare, &["init", "--bare", "-b", "main"]);

        let seed = dir.path().join("seed");
        fs::create_dir(&seed).unwrap();
        run_git(&seed, &["init", "-b", "main"]);
        fs::write(seed.join("a.txt"), "v1").unwrap();
        run_git(&seed, &["add", "a.txt"]);
        run_git(&seed, &["commit", "-m", "init"]);
        run_git(&seed, &["remote", "add", "origin", bare.to_str().unwrap()]);
        run_git(&seed, &["push", "-u", "origin", "main"]);

        let root_raw = dir.path().join("lib");
        fs::create_dir(&root_raw).unwrap();
        let root = CanonicalPath::existing(&root_raw)
            .unwrap()
            .as_path()
            .to_owned();

        // 1. Standard cloned repo with tracking branch + matching upstream OID.
        let normal = root.join("normal");
        run_git(&root, &["clone", "-q", bare.to_str().unwrap(), "normal"]);
        // 2. Packed-refs repo (pack all refs & prune loose refs).
        let packed = root.join("packed");
        run_git(&root, &["clone", "-q", bare.to_str().unwrap(), "packed"]);
        run_git(&packed, &["pack-refs", "--all", "--prune"]);
        // 3. Detached HEAD.
        let detached = root.join("detached");
        run_git(&root, &["clone", "-q", bare.to_str().unwrap(), "detached"]);
        run_git(&detached, &["checkout", "--detach", "-q"]);
        // 4. Unborn branch (no commits).
        let unborn = root.join("unborn");
        fs::create_dir(&unborn).unwrap();
        run_git(&unborn, &["init", "-b", "main"]);
        // 5. Broken upstream remote.
        let broken = root.join("broken");
        run_git(&root, &["clone", "-q", bare.to_str().unwrap(), "broken"]);
        run_git(&broken, &["config", "branch.main.remote", "nonexistent"]);

        let cancel = Cancellation::new().unwrap();
        for repo_dir in [&normal, &packed, &detached, &unborn, &broken] {
            let gix_repo = safe_repository(&root, repo_dir).unwrap();
            let expected =
                snapshot_with_options(&root, repo_dir, &gix_repo, false, true, &cancel).unwrap();
            let FastSnapshot::Ready(actual, _) =
                fast_snapshot_standard_repo(&root, repo_dir, true).unwrap()
            else {
                panic!("expected FastSnapshot::Ready for {}", repo_dir.display());
            };
            assert_eq!(actual.name, expected.name);
            assert_eq!(actual.category, expected.category);
            assert_eq!(path::identity(&actual.path), path::identity(&expected.path));
            assert_eq!(
                path::identity(&actual.common_dir),
                path::identity(&expected.common_dir)
            );
            assert_eq!(actual.branch, expected.branch);
            assert_eq!(actual.head, expected.head);
            assert_eq!(actual.upstream, expected.upstream);
            assert_eq!(actual.ahead, expected.ahead);
            assert_eq!(actual.behind, expected.behind);
            assert_eq!(actual.dirty, None);
            assert_eq!(actual.remote_url, expected.remote_url);
        }

        // Divergent repo (ahead=1) should signal NeedsAheadBehind so gix computes commit distance.
        fs::write(normal.join("b.txt"), "v2").unwrap();
        run_git(&normal, &["add", "b.txt"]);
        run_git(&normal, &["commit", "-m", "local"]);
        assert!(matches!(
            fast_snapshot_standard_repo(&root, &normal, true).unwrap(),
            FastSnapshot::NeedsAheadBehind(_)
        ));
    }

    #[test]
    fn scan_with_cache_reuses_unchanged_and_invalidates_on_change() {
        let dir = tempfile::tempdir().unwrap();
        let root = CanonicalPath::existing(dir.path())
            .unwrap()
            .as_path()
            .to_owned();
        let repo_a = root.join("alpha");
        fs::create_dir(&repo_a).unwrap();
        run_git(&repo_a, &["init", "-b", "main"]);
        fs::write(repo_a.join("f.txt"), "1").unwrap();
        run_git(&repo_a, &["add", "f.txt"]);
        run_git(&repo_a, &["commit", "-m", "first"]);

        let cancel = Cancellation::new().unwrap();
        let opts = ScanOptions {
            details: true,
            compute_dirty: false,
            compute_ahead_behind: false,
            workers: 2,
            include_excluded: true,
        };
        let first = Inventory::scan_with_cache(&root, &[], opts, None, &cancel, &|_| {}).unwrap();
        assert_eq!(first.inventory.repos.len(), 1);
        assert_eq!(first.inventory.repos[0].branch.as_deref(), Some("main"));
        assert_eq!(first.inventory.repos[0].dirty, None);
        assert_eq!(first.stamps.entries.len(), 1);
        first.save_cache(&[]).unwrap();

        let mut loaded = Inventory::load_cache_entry(&root, &[]).unwrap();
        // Sentinel: mutate cached remote_url in memory without touching disk.
        // If stamp validation hits, scan_with_cache will return the cached entry untouched.
        loaded.inventory.repos[0].remote_url = Some("https://cached.example/sentinel.git".into());
        let second =
            Inventory::scan_with_cache(&root, &[], opts, Some(&loaded), &cancel, &|_| {}).unwrap();
        assert_eq!(
            second.inventory.repos[0].remote_url.as_deref(),
            Some("https://cached.example/sentinel.git")
        );

        // Mutate `.git/config` on disk -> stamp changes -> cache must invalidate and re-read!
        run_git(
            &repo_a,
            &["remote", "add", "origin", "https://example.com/fresh.git"],
        );
        let third =
            Inventory::scan_with_cache(&root, &[], opts, Some(&loaded), &cancel, &|_| {}).unwrap();
        assert_eq!(
            third.inventory.repos[0].remote_url.as_deref(),
            Some("https://example.com/fresh.git")
        );
    }

    #[test]
    fn inspect_worktree_dirty_checks_single_repo_accurately() {
        let dir = tempfile::tempdir().unwrap();
        let root = CanonicalPath::existing(dir.path())
            .unwrap()
            .as_path()
            .to_owned();
        let repo = root.join("sample");
        fs::create_dir(&repo).unwrap();
        run_git(&repo, &["init", "-b", "main"]);
        fs::write(repo.join("a.txt"), "clean").unwrap();
        run_git(&repo, &["add", "a.txt"]);
        run_git(&repo, &["commit", "-m", "init"]);

        let cancel = Cancellation::new().unwrap();
        assert!(!Inventory::inspect_worktree_dirty(&root, &repo, &cancel).unwrap());
        fs::write(repo.join("untracked.txt"), "dirty").unwrap();
        assert!(Inventory::inspect_worktree_dirty(&root, &repo, &cancel).unwrap());
    }
}
