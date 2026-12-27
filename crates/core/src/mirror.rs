use crate::git::{FETCH, Git};
use anyhow::{Context, Result, ensure};
use std::{
    collections::{BTreeMap, BTreeSet},
    fmt::Write,
    path::Path,
};

pub(crate) struct RemoteSnapshot {
    pub primary: String,
    pub remotes: Vec<String>,
    pub default: Option<String>,
    pub head_oid: Option<String>,
    pub heads: BTreeMap<String, String>,
    pub skipped: BTreeSet<String>,
    pub fetch_specs: BTreeMap<String, Vec<gix::refspec::RefSpec>>,
}

impl RemoteSnapshot {
    /// Returns `true` when `refs/remotes/<short>` matches `remote`'s active fetch
    /// refspecs (after applying any negative refspecs), matching Git's own
    /// `git branch --set-upstream-to` reverse-mapping check.
    pub fn tracks_remote_ref(&self, remote: &str, short: &str) -> bool {
        let Some(specs) = self.fetch_specs.get(remote) else {
            return false;
        };
        let full = format!("refs/remotes/{short}");
        let null_id = gix::ObjectId::null(gix::hash::Kind::Sha1);
        let group = gix::refspec::MatchGroup::from_fetch_specs(specs.iter().map(|s| s.to_ref()));
        let outcome = group.match_rhs(std::iter::once(gix::refspec::match_group::Item {
            full_ref_name: full.as_bytes().into(),
            target: &null_id,
            object: None,
        }));
        !outcome.mappings.is_empty()
    }
}

/// Returns `true` when `name` tracks all remote branches into `refs/remotes/<name>/*`
/// with no negative fetch refspecs, so `git fetch --prune` already produces a complete
/// branch view without enumerating `refs/heads/*` during `ls-remote`.
fn tracks_all_heads(specs: &[gix::refspec::RefSpec], name: &str) -> bool {
    let expected_dst = format!("refs/remotes/{name}/*");
    let mut has_full_heads = false;
    for spec in specs {
        let spec = spec.to_ref();
        if spec.to_bstring().starts_with(b"^") {
            return false;
        }
        if spec.source() == Some(b"refs/heads/*".as_slice().into())
            && spec.destination() == Some(expected_dst.as_bytes().into())
        {
            has_full_heads = true;
        }
    }
    has_full_heads
}

// Git treats skipDefaultUpdate as an alias for skipFetchAll. When both are
// present, the last assignment in configuration order wins.
fn skipped_remotes(repo: &gix::Repository) -> Result<BTreeSet<String>> {
    let config = repo.config_snapshot();
    let mut skipped = BTreeSet::new();
    for section in config
        .plumbing()
        .sections_by_name("remote")
        .into_iter()
        .flatten()
    {
        let Some(name) = section.header().subsection_name() else {
            continue;
        };
        let key = section
            .value_names()
            .filter(|key| {
                key.eq_ignore_ascii_case("skipFetchAll")
                    || key.eq_ignore_ascii_case("skipDefaultUpdate")
            })
            .last();
        if let Some(key) = key {
            let name = name.to_string();
            if config.try_boolean(format!("remote.{name}.{key}").as_str())? == Some(true) {
                skipped.insert(name);
            } else {
                skipped.remove(&name);
            }
        }
    }
    Ok(skipped)
}

// Read the server's symbolic HEAD and complete branch list, including branches
// that a single-branch clone or negative fetch refspec doesn't track locally.
pub(crate) fn fetch(git: &mut Git<'_>, dir: &Path, category: &str) -> Result<RemoteSnapshot> {
    let repo = gix::open(dir)?;
    let names: Vec<_> = repo
        .remote_names()
        .into_iter()
        .map(|n| n.to_string())
        .collect();
    let primary = match names.as_slice() {
        [only] => only.clone(),
        _ => "origin".to_owned(),
    };
    let fetch_specs = names
        .iter()
        .filter_map(|name| {
            let remote = repo.find_remote(name.as_str()).ok()?;
            Some((
                name.clone(),
                remote.refspecs(gix::remote::Direction::Fetch).to_vec(),
            ))
        })
        .collect();
    let mut snapshot = RemoteSnapshot {
        primary,
        remotes: names.clone(),
        default: None,
        head_oid: None,
        heads: BTreeMap::new(),
        skipped: skipped_remotes(&repo)?,
        fetch_specs,
    };
    if category == "fetch" {
        ensure!(
            !snapshot.skipped.contains(&snapshot.primary),
            "Default remote {} is excluded from fetch",
            snapshot.primary
        );
    }
    if names.len() == 1 && category == "submodule-fetch" {
        if snapshot.skipped.is_empty() {
            git.retry(dir, category, FETCH)?;
        }
        return Ok(snapshot);
    }
    let mut tags = BTreeMap::new();
    let mut remote_tag_refs = BTreeMap::new();
    for name in names
        .iter()
        .filter(|name| !snapshot.skipped.contains(*name))
    {
        let mut args = vec!["ls-remote", "--symref", "--", name, "HEAD"];
        let need_heads = category == "fetch"
            && git.options.sync_all_branches
            && (names.len() > 1
                || !snapshot
                    .fetch_specs
                    .get(name)
                    .is_some_and(|specs| tracks_all_heads(specs, name)));
        if need_heads {
            args.push("refs/heads/*");
        }
        if names.len() > 1 {
            args.push("refs/tags/*");
        }
        let listing = git.retry(dir, category, &args)?;
        let mut tag_refs = BTreeSet::new();
        for line in listing.lines() {
            let (value, reference) = line
                .split_once('\t')
                .context("Invalid advertised Git ref")?;
            match reference {
                "HEAD" if name == &snapshot.primary => {
                    if let Some(branch) = value.strip_prefix("ref: refs/heads/") {
                        ensure!(
                            !branch.starts_with('-') && branch != "HEAD",
                            "Invalid remote default branch"
                        );
                        snapshot.default = Some(branch.to_owned());
                    } else if !value.starts_with("ref: ") {
                        snapshot.head_oid = Some(value.to_owned());
                    }
                }
                _ if reference.starts_with("refs/heads/") => {
                    let branch = &reference["refs/heads/".len()..];
                    let local = if name == &snapshot.primary {
                        branch.to_owned()
                    } else {
                        format!("{name}/{branch}")
                    };
                    ensure!(
                        snapshot
                            .heads
                            .insert(local.clone(), value.to_owned())
                            .is_none(),
                        "Multiple remotes map to {local}"
                    );
                }
                _ if reference.starts_with("refs/tags/")
                    && !reference.ends_with("^{}")
                    && !value.starts_with("ref: ") =>
                {
                    ensure!(
                        matches!(value.len(), 40 | 64)
                            && value.bytes().all(|v| v.is_ascii_hexdigit()),
                        "Invalid advertised tag object"
                    );
                    if let Some(previous) = tags.insert(reference.to_owned(), value.to_owned()) {
                        ensure!(
                            previous == value,
                            "Conflicting remote tag {reference} on {name}"
                        );
                    }
                    tag_refs.insert(reference.to_owned());
                }
                _ => {}
            }
        }
        remote_tag_refs.insert(name, tag_refs);
    }
    if names.len() <= 1 {
        git.retry(dir, category, FETCH)?;
        return Ok(snapshot);
    }

    // Fetch tag objects via empty-destination refspecs (`refs/tags/<name>:`) so they
    // work on every Git server regardless of `allowAnySHA1InWant`, without publishing
    // them into `refs/tags/` before the full union is reconciled atomically.
    for (name, tag_refs) in remote_tag_refs {
        let remote = repo.find_remote(name.as_str())?;
        let mut input = String::new();
        for spec in remote.refspecs(gix::remote::Direction::Fetch) {
            let spec = spec.to_ref();
            if spec.source() == spec.destination()
                && spec
                    .destination()
                    .is_some_and(|d| d.starts_with(b"refs/tags/"))
            {
                continue;
            }
            writeln!(input, "{}", spec.to_bstring())?;
        }
        for tag_ref in tag_refs {
            writeln!(input, "{tag_ref}:")?;
        }
        if !input.is_empty() {
            git.retry_with_input(
                dir,
                category,
                &[
                    "fetch",
                    "--atomic",
                    "--prune",
                    "--no-prune-tags",
                    "--no-tags",
                    "--force",
                    "--recurse-submodules=no",
                    "--refmap=",
                    "--stdin",
                    "--",
                    name,
                ],
                input.as_bytes(),
            )?;
        }
    }
    publish_tags(git, dir, tags, snapshot.skipped.is_empty())?;
    Ok(snapshot)
}

fn tag_edit(buf: &mut Vec<u8>, verb: &str, name: &str, oids: &[&str]) {
    buf.extend(format!("{verb} {name}\0").bytes());
    for oid in oids {
        buf.extend(oid.bytes());
        buf.push(0);
    }
}

fn publish_tags(
    git: &mut Git<'_>,
    dir: &Path,
    mut tags: BTreeMap<String, String>,
    prune: bool,
) -> Result<()> {
    let local = git.command_at(
        dir,
        "ref-snapshot",
        &[
            "for-each-ref",
            "--format=%(objectname)%09%(refname)",
            "refs/tags/",
        ],
        &[],
    )?;
    let mut deletes = Vec::new();
    let mut writes = Vec::new();
    for line in local.lines() {
        let (old, name) = line.split_once('\t').context("Invalid local tag record")?;
        match tags.remove(name) {
            Some(new) if new != old => tag_edit(&mut writes, "update", name, &[&new, old]),
            None if prune => tag_edit(&mut deletes, "delete", name, &[old]),
            _ => {}
        }
    }
    for (name, oid) in tags {
        tag_edit(&mut writes, "create", &name, &[&oid]);
    }
    // Run deletions before creations/updates in separate `-z` batches so case-only
    // tag renames and D/F transitions succeed on case-insensitive Windows filesystems.
    for batch in [deletes, writes] {
        if !batch.is_empty() {
            git.command_at(
                dir,
                "tag-update",
                &["update-ref", "--no-deref", "--stdin", "-z"],
                &batch,
            )?;
        }
    }
    Ok(())
}
