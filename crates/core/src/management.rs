use crate::{
    config::{LibraryConfig, RemovedRecord, RepositoryRecord, state_path},
    inventory::{Inventory, Repository, ignored, safe_repository, snapshot},
    path,
    platform::{self, Cancellation, ExitReason, GitExecutable, NamedMutex, ProcessLauncher},
    redact::redact,
};
use anyhow::{Context, Result, ensure};
use std::{
    fs, io,
    path::{Path, PathBuf},
    time::Duration,
};
fn category(raw: &str) -> Result<String> {
    if raw.trim().is_empty() {
        return Ok(String::new());
    }
    let c = path::relative(raw)?;
    ensure!(!c.split('/').any(ignored), "Reserved category: {raw}");
    Ok(c)
}
pub fn target(root: &Path, cat: &str, name: &str) -> Result<PathBuf> {
    path::validate_name(name)?;
    ensure!(!ignored(name), "Reserved repository name");
    let cat = category(cat)?;
    let dest = path::below(root, &Path::new(&cat).join(name))?;
    validate_category_ancestors(root, dest.parent())?;
    Ok(dest)
}
fn validate_category_ancestors(root: &Path, mut parent: Option<&Path>) -> Result<()> {
    while let Some(p) = parent
        && path::identity(p) != path::identity(root)
    {
        ensure!(
            !p.join(".git").try_exists()?,
            "Destination is inside another repository"
        );
        parent = p.parent();
    }
    Ok(())
}
fn available(p: &Path) -> Result<()> {
    ensure!(
        !p.try_exists()?,
        "Destination already exists: {}",
        p.display()
    );
    Ok(())
}
fn remember_category(c: &mut LibraryConfig, cat: &str) {
    if !cat.is_empty() && !c.categories.iter().any(|v| v.eq_ignore_ascii_case(cat)) {
        c.categories.push(cat.into())
    }
}
fn relative_category(root: &Path, path: &Path) -> Result<String> {
    let rel = path::strip_identity_prefix(path, root).with_context(|| {
        format!(
            "Path {} is outside library root {}",
            path.display(),
            root.display()
        )
    })?;
    Ok(rel
        .parent()
        .unwrap_or(Path::new(""))
        .to_string_lossy()
        .replace('\\', "/"))
}
fn has_linked_worktrees(common_dir: &Path) -> Result<bool> {
    let dir = common_dir.join("worktrees");
    match fs::read_dir(&dir) {
        Ok(mut entries) => Ok(entries.next().transpose()?.is_some()),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(e.into()),
    }
}
fn mutex(root: &Path, cancel: &Cancellation) -> Result<NamedMutex> {
    NamedMutex::acquire("MyGitPuller_Root_", root, Duration::from_secs(60), cancel)
}
fn retry_sharing(cancel: &Cancellation, mut action: impl FnMut() -> io::Result<()>) -> Result<()> {
    let start = std::time::Instant::now();
    let mut attempt = 0u32;
    loop {
        cancel.check()?;
        match action() {
            Err(e)
                if platform::is_transient_fs_error(&e)
                    && start.elapsed() < Duration::from_millis(2500) =>
            {
                let delay_ms = match attempt {
                    0..=3 => 40,
                    4..=9 => 80,
                    _ => 150,
                };
                if attempt == 0 || attempt == 5 {
                    tracing::warn!(
                        attempt,
                        os_error = e.raw_os_error(),
                        error = %e,
                        "retrying transient filesystem operation"
                    );
                }
                attempt += 1;
                cancel.wait(Duration::from_millis(delay_ms));
            }
            result => return Ok(result?),
        }
    }
}
fn move_commit(from: &Path, to: &Path, c: &LibraryConfig, cancel: &Cancellation) -> Result<()> {
    available(to)?;
    fs::create_dir_all(to.parent().context("Missing parent")?)?;
    if let Ok(meta) = fs::symlink_metadata(from) {
        let _ = platform::clear_readonly_if_needed(from, &meta);
    }
    if let Err(err) = retry_sharing(cancel, || fs::rename(from, to)) {
        let transient = err
            .downcast_ref::<io::Error>()
            .is_some_and(platform::is_transient_fs_error);
        if transient {
            let lockers = platform::locking_processes(from);
            tracing::error!(
                from = %from.display(),
                to = %to.display(),
                lockers = %lockers.join(", "),
                error = %err,
                "directory move failed with transient filesystem error"
            );
            if !lockers.is_empty() {
                return Err(err).with_context(|| {
                    format!(
                        "Moving {} to {} (locked by: {})",
                        from.display(),
                        to.display(),
                        lockers.join(", ")
                    )
                });
            }
            return Err(err).with_context(|| {
                format!(
                    "Moving {} to {} (a folder or file inside may be open in Explorer, a terminal, an editor, or antivirus — close it and try again)",
                    from.display(),
                    to.display()
                )
            });
        }
        return Err(err).with_context(|| format!("Moving {} to {}", from.display(), to.display()));
    }
    if let Err(e) = c.save(cancel) {
        fs::rename(to, from).with_context(|| {
            format!(
                "Saving config failed ({e:#}). Recovery copy: {}",
                to.display()
            )
        })?;
        return Err(e);
    }
    Ok(())
}
fn resolve_target_repo(
    root: &Path,
    c: &LibraryConfig,
    selector: &str,
    cancel: &Cancellation,
) -> Result<Repository> {
    let candidate = Path::new(selector);
    if candidate.is_absolute()
        && candidate.is_dir()
        && let Ok(canon) = dunce::canonicalize(candidate)
        && path::strip_identity_prefix(&canon, root).is_some()
        && !excluded(c, &canon)
        && canon.join(".git").try_exists().unwrap_or(false)
    {
        let repo = safe_repository(root, &canon)?;
        let is_submodule = repo
            .git_dir()
            .components()
            .collect::<Vec<_>>()
            .windows(2)
            .any(|p| p[0].as_os_str() == ".git" && p[1].as_os_str() == "modules");
        if !is_submodule {
            let snap = snapshot(root, &canon, &repo, false, cancel)?;
            drop(repo);
            return Ok(snap);
        }
    }
    let inv = Inventory::scan(root, &c.excluded_paths, false, cancel)?;
    let sel = crate::sync::Selection {
        repositories: [selector.to_owned()].into(),
        ..Default::default()
    };
    let selected = sel.select(&inv.repos, &[])?;
    selected.into_iter().next().context("Repository not found")
}
pub fn clone_repo(
    root: &Path,
    url: &str,
    cat: &str,
    name: Option<&str>,
    cancel: &Cancellation,
) -> Result<PathBuf> {
    let root = dunce::canonicalize(root)?;
    let _root = mutex(&root, cancel)?;
    let mut c = LibraryConfig::load(&root)?;
    let cat = category(cat)?;
    let url = url.trim();
    ensure!(
        !url.is_empty()
            && !url.starts_with('-')
            && !url.chars().any(char::is_control)
            && !url.contains("::"),
        "Invalid clone URL"
    );
    let name = name.unwrap_or_else(|| {
        url.trim_end_matches(['\\', '/'])
            .rsplit(['\\', '/', ':'])
            .next()
            .unwrap_or("")
            .trim_end_matches(".git")
    });
    let dest = target(&root, &cat, name)?;
    available(&dest)?;
    ensure!(!excluded(&c, &dest), "Destination is excluded");
    let parent = dest.parent().unwrap();
    fs::create_dir_all(parent)?;
    let staging = state_path(&root, "staging")?;
    fs::create_dir_all(&staging)?;
    let stage = tempfile::Builder::new()
        .prefix("clone-")
        .tempdir_in(staging)?;
    let checkout = stage.path().join("checkout");
    let outcome = GitExecutable::resolve()?.execute(
        &root,
        &[
            "clone".into(),
            "--".into(),
            url.into(),
            checkout.to_str().context("Invalid path")?.into(),
        ],
        &[],
        c.default_options.timeout(),
        cancel,
    );
    let p = match outcome {
        Ok(p) if p.tree_exited => p,
        other => {
            let reason = other.err().map_or_else(
                || "process tree exit was not confirmed".into(),
                |e| e.to_string(),
            );
            if checkout.try_exists()? {
                let retained = stage.keep();
                anyhow::bail!(
                    "Clone failed: {reason}. Partial checkout retained at {}",
                    retained.display()
                )
            }
            anyhow::bail!("Clone failed: {reason}")
        }
    };
    if p.reason != ExitReason::Completed || p.code != 0 {
        let cleanup_cancel = Cancellation::new().unwrap_or_else(|_| cancel.clone());
        let _ = remove_tree(stage.path(), &cleanup_cancel);
        anyhow::bail!(
            "Clone {:?}: {}",
            p.reason,
            redact(&String::from_utf8_lossy(&p.stderr))
        );
    }
    c.repositories.push(RepositoryRecord {
        name: name.into(),
        path: dest.clone(),
        category: cat.clone(),
        remote_url: Some(redact(url)),
    });
    remember_category(&mut c, &cat);
    move_commit(&checkout, &dest, &c, cancel)?;
    tracing::info!(
        dest = %dest.display(),
        category = %cat,
        "repository cloned into library"
    );
    Ok(dest)
}
fn excluded(c: &LibraryConfig, p: &Path) -> bool {
    let id = path::identity(p);
    c.excluded_paths.iter().any(|x| {
        let ex = path::identity(&c.library_root.join(x));
        id == ex || id.starts_with(&(ex.clone() + "/")) || ex.starts_with(&(id.clone() + "/"))
    })
}
fn record<'a>(c: &'a LibraryConfig, selector: &str) -> Result<&'a RemovedRecord> {
    let mut matches = c.removed_repositories.iter().filter(|r| {
        r.name.eq_ignore_ascii_case(selector)
            || path::identity(&r.removed_path) == path::identity(Path::new(selector))
    });
    let one = matches.next().context("Removed repository not found")?;
    ensure!(
        matches.next().is_none(),
        "Ambiguous repository name, select its full path"
    );
    Ok(one)
}
fn stored(c: &LibraryConfig, r: &RemovedRecord) -> Result<PathBuf> {
    let base = state_path(&c.library_root, "removed")?;
    let rel = path::strip_identity_prefix(&r.removed_path, &base).with_context(|| {
        format!(
            "Archived path {} is outside archive directory {}",
            r.removed_path.display(),
            base.display()
        )
    })?;
    let p = path::below(&base, &rel)?;
    ensure!(
        p.is_dir() && p.join(".git").try_exists()?,
        "Archived repository missing: {}",
        p.display()
    );
    Ok(p)
}
pub fn remove(root: &Path, selector: &str, cancel: &Cancellation) -> Result<PathBuf> {
    let root = dunce::canonicalize(root)?;
    let _root = mutex(&root, cancel)?;
    let mut c = LibraryConfig::load(&root)?;
    let repo = resolve_target_repo(&root, &c, selector, cancel)?;
    // Drop the gix::Repository handle before renaming so Windows does not retain open handles.
    let common_dir = {
        let git = safe_repository(&root, &repo.path)?;
        git.common_dir().to_path_buf()
    };
    let _repo = NamedMutex::acquire(
        "MyGitPuller_",
        &common_dir,
        c.default_options.timeout(),
        cancel,
    )?;
    // Moving a linked checkout invalidates its gitdir backpointer.
    ensure!(
        repo.path.join(".git").is_dir() && !has_linked_worktrees(&common_dir)?,
        "Move linked worktrees with git worktree move"
    );
    let relative = path::strip_identity_prefix(&repo.path, &root)
        .context("Repository is outside library root")?;
    let base = state_path(&root, "removed")?;
    let mut dest = path::below(&base, &relative)?;
    while dest.try_exists()? {
        dest = dest.with_file_name(format!(
            "{}-{}",
            repo.name,
            chrono::Utc::now().format("%Y%m%d%H%M%S%f")
        ))
    }
    c.repositories
        .retain(|r| path::identity(&r.path) != path::identity(&repo.path));
    c.removed_repositories.push(RemovedRecord {
        delete_pending: false,
        name: repo.name.clone(),
        original_path: repo.path.clone(),
        removed_path: dest.clone(),
        category: repo.category.clone(),
        remote_url: repo.remote_url.clone(),
        removed_at: chrono::Utc::now().to_rfc3339(),
    });
    move_commit(&repo.path, &dest, &c, cancel)?;
    tracing::info!(
        from = %repo.path.display(),
        to = %dest.display(),
        "repository archived to removed directory"
    );
    Ok(dest)
}
pub fn restore(
    root: &Path,
    selector: &str,
    cat: Option<&str>,
    name: Option<&str>,
    cancel: &Cancellation,
) -> Result<PathBuf> {
    let root = dunce::canonicalize(root)?;
    let _root = mutex(&root, cancel)?;
    let mut c = LibraryConfig::load(&root)?;
    let r = record(&c, selector)?.clone();
    ensure!(
        !r.delete_pending,
        "Deletion has already started for this archive"
    );
    let src = stored(&c, &r)?;
    let (default_cat, default_name) = if cat.is_none() || name.is_none() {
        let rel = path::strip_identity_prefix(&r.original_path, &root)
            .context("Original path is outside the library root")?;
        let original = path::below(&root, &rel)?;
        let c = relative_category(&root, &original)?;
        let n = original
            .file_name()
            .and_then(|s| s.to_str())
            .context("Invalid original name")?
            .to_owned();
        (Some(c), Some(n))
    } else {
        (None, None)
    };
    let cat = match cat {
        Some(v) => category(v)?,
        None => default_cat.unwrap(),
    };
    let owned_name;
    let name = match name {
        Some(n) => n,
        None => {
            owned_name = default_name.unwrap();
            owned_name.as_str()
        }
    };
    let dest = target(&root, &cat, name)?;
    ensure!(!excluded(&c, &dest), "Destination is excluded");
    available(&dest)?;
    c.removed_repositories
        .retain(|a| path::identity(&a.removed_path) != path::identity(&src));
    c.repositories.push(RepositoryRecord {
        name: name.into(),
        path: dest.clone(),
        category: cat.clone(),
        remote_url: r.remote_url,
    });
    remember_category(&mut c, &cat);
    move_commit(&src, &dest, &c, cancel)?;
    tracing::info!(
        from = %src.display(),
        to = %dest.display(),
        "archived repository restored"
    );
    Ok(dest)
}
pub fn move_repository(
    root: &Path,
    selector: &str,
    cat: &str,
    cancel: &Cancellation,
) -> Result<PathBuf> {
    let root = dunce::canonicalize(root)?;
    let _lease = mutex(&root, cancel)?;
    let mut c = LibraryConfig::load(&root)?;
    let repo = resolve_target_repo(&root, &c, selector, cancel)?;
    // Drop the gix::Repository handle before renaming so Windows does not retain open handles.
    let common_dir = {
        let git = safe_repository(&root, &repo.path)?;
        git.common_dir().to_path_buf()
    };
    let _repo = NamedMutex::acquire(
        "MyGitPuller_",
        &common_dir,
        c.default_options.timeout(),
        cancel,
    )?;
    ensure!(
        repo.path.join(".git").is_dir() && !has_linked_worktrees(&common_dir)?,
        "Linked checkout"
    );
    let cat = category(cat)?;
    let dest = target(&root, &cat, &repo.name)?;
    ensure!(!excluded(&c, &dest), "Destination is excluded");
    c.repositories
        .retain(|r| path::identity(&r.path) != path::identity(&repo.path));
    c.repositories.push(RepositoryRecord {
        name: repo.name.clone(),
        category: cat.clone(),
        path: dest.clone(),
        remote_url: repo.remote_url.clone(),
    });
    remember_category(&mut c, &cat);
    move_commit(&repo.path, &dest, &c, cancel)?;
    tracing::info!(
        from = %repo.path.display(),
        to = %dest.display(),
        category = %cat,
        "repository moved to category"
    );
    Ok(dest)
}
fn remove_tree(p: &Path, cancel: &Cancellation) -> Result<()> {
    let mut removed = 0usize;
    let mut last_emit = std::time::Instant::now();
    remove_tree_counted(p, cancel, &mut removed, &mut last_emit, &mut |_| {})
}
fn remove_tree_counted(
    p: &Path,
    cancel: &Cancellation,
    removed: &mut usize,
    last_emit: &mut std::time::Instant,
    on_progress: &mut dyn FnMut(usize),
) -> Result<()> {
    cancel.check()?;
    let meta = fs::symlink_metadata(p)?;
    if path::reparse(&meta) {
        if platform::is_reparse_dir(&meta) {
            retry_sharing(cancel, || fs::remove_dir(p))?;
        } else {
            retry_sharing(cancel, || fs::remove_file(p))?;
        }
        *removed += 1;
        if *removed == 1
            || (*removed).is_multiple_of(64)
            || last_emit.elapsed() >= Duration::from_millis(120)
        {
            *last_emit = std::time::Instant::now();
            on_progress(*removed);
        }
        return Ok(());
    }
    if meta.is_dir() {
        for e in fs::read_dir(p)? {
            remove_tree_counted(&e?.path(), cancel, removed, last_emit, on_progress)?;
        }
    }
    platform::clear_readonly_if_needed(p, &meta)?;
    if meta.is_dir() {
        retry_sharing(cancel, || fs::remove_dir(p))?;
    } else {
        retry_sharing(cancel, || fs::remove_file(p))?;
    }
    *removed += 1;
    if *removed == 1
        || (*removed).is_multiple_of(64)
        || last_emit.elapsed() >= Duration::from_millis(120)
    {
        *last_emit = std::time::Instant::now();
        on_progress(*removed);
    }
    Ok(())
}
pub fn purge(root: &Path, selector: &str, cancel: &Cancellation) -> Result<()> {
    purge_with_progress(root, selector, cancel, &mut |_| {})
}
pub fn purge_with_progress(
    root: &Path,
    selector: &str,
    cancel: &Cancellation,
    on_progress: &mut dyn FnMut(usize),
) -> Result<()> {
    let root = dunce::canonicalize(root)?;
    let _lease = mutex(&root, cancel)?;
    let mut c = LibraryConfig::load(&root)?;
    let r = record(&c, selector)?.clone();
    let trash = state_path(&root, "trash")?;
    let dest = if r.delete_pending {
        let rel = path::strip_identity_prefix(&r.removed_path, &trash)
            .context("Invalid pending deletion path")?;
        ensure!(
            rel.components().count() == 2 && rel.file_name() == Some("checkout".as_ref()),
            "Invalid pending deletion path"
        );
        path::below(&trash, &rel)?
    } else {
        let base = state_path(&c.library_root, "removed")?;
        let rel = path::strip_identity_prefix(&r.removed_path, &base).with_context(|| {
            format!(
                "Archived path {} is outside archive directory {}",
                r.removed_path.display(),
                base.display()
            )
        })?;
        let candidate = path::below(&base, &rel)?;
        if !candidate.try_exists()? {
            c.removed_repositories
                .retain(|entry| path::identity(&entry.removed_path) != path::identity(&candidate));
            let res = c.save(cancel);
            if res.is_ok() {
                tracing::info!(
                    path = %candidate.display(),
                    "removed stale record for missing archived repository"
                );
            }
            return res;
        }
        let src = stored(&c, &r)?;
        fs::create_dir_all(&trash)?;
        let staging = tempfile::tempdir_in(&trash)?;
        let staging = staging.keep();
        let dest = staging.join("checkout");
        let row = c
            .removed_repositories
            .iter_mut()
            .find(|entry| path::identity(&entry.removed_path) == path::identity(&src))
            .context("Missing archive record")?;
        row.removed_path = dest.clone();
        row.delete_pending = true;
        if let Err(e) = move_commit(&src, &dest, &c, cancel) {
            // Only an empty staging directory may be removed after a failed rollback.
            let _ = fs::remove_dir(&staging);
            return Err(e);
        }
        dest
    };
    if dest.try_exists()? {
        let mut removed = 0usize;
        let mut last_emit = std::time::Instant::now();
        remove_tree_counted(&dest, cancel, &mut removed, &mut last_emit, on_progress)
            .with_context(|| format!("Finishing deletion: {}", dest.display()))?;
        if removed > 0 {
            on_progress(removed);
        }
    }
    let staging = dest
        .parent()
        .context("Missing deletion staging directory")?;
    if staging.try_exists()? {
        retry_sharing(cancel, || fs::remove_dir(staging))
            .with_context(|| format!("Removing empty directory {}", staging.display()))?;
    }
    c.removed_repositories
        .retain(|r| path::identity(&r.removed_path) != path::identity(&dest));
    let res = c.save(cancel);
    if res.is_ok() {
        tracing::info!(path = %dest.display(), "archived repository permanently purged");
    }
    res
}
pub fn create_category(root: &Path, cat: &str, cancel: &Cancellation) -> Result<()> {
    let root = dunce::canonicalize(root)?;
    let _guard = mutex(&root, cancel)?;
    let mut c = LibraryConfig::load(&root)?;
    let cat = category(cat)?;
    let dest = path::below(&root, Path::new(&cat))?;
    ensure!(!excluded(&c, &dest), "Excluded category");
    validate_category_ancestors(&root, Some(&dest))?;
    let existed = dest.try_exists()?;
    fs::create_dir_all(&dest)?;
    remember_category(&mut c, &cat);
    if let Err(e) = c.save(cancel) {
        if !existed {
            let _ = fs::remove_dir(&dest);
        }
        return Err(e);
    }
    Ok(())
}

pub fn rename_category(root: &Path, old: &str, new: &str, cancel: &Cancellation) -> Result<()> {
    let root = dunce::canonicalize(root)?;
    let _lease = mutex(&root, cancel)?;
    let mut c = LibraryConfig::load(&root)?;
    let old = category(old)?;
    let new = category(new)?;
    let src = path::below(&root, Path::new(&old))?;
    let dest = path::below(&root, Path::new(&new))?;
    validate_category_ancestors(&root, Some(&src))?;
    validate_category_ancestors(&root, Some(&dest))?;
    ensure!(!excluded(&c, &dest), "Excluded destination");
    ensure!(
        src.is_dir() && !src.join(".git").try_exists()? && !path::starts_with_identity(&dest, &src),
        "Invalid category move"
    );
    for repo in Inventory::scan(&root, &[], false, cancel)?
        .repos
        .iter()
        .filter(|r| path::starts_with_identity(&r.path, &src))
    {
        ensure!(
            repo.path.join(".git").is_dir() && !has_linked_worktrees(&repo.common_dir)?,
            "Category contains linked worktrees"
        );
    }
    let remap = |p: &Path| path::strip_identity_prefix(p, &src).map(|rel| dest.join(rel));
    for r in &mut c.repositories {
        if let Some(p) = remap(&r.path) {
            r.category = relative_category(&root, &p)?;
            r.path = p;
        }
    }
    for r in &mut c.removed_repositories {
        if let Some(p) = remap(&r.original_path) {
            r.category = relative_category(&root, &p)?;
            r.original_path = p;
        }
    }
    for entry in c.categories.iter_mut().chain(c.excluded_paths.iter_mut()) {
        if let Some(p) = remap(&root.join(&*entry))
            && let Some(rel) = path::strip_identity_prefix(&p, &root)
        {
            *entry = rel.to_string_lossy().replace('\\', "/")
        }
    }
    remember_category(&mut c, &new);
    move_commit(&src, &dest, &c, cancel)
}

pub fn delete_empty_category(root: &Path, cat: &str, cancel: &Cancellation) -> Result<()> {
    let root = dunce::canonicalize(root)?;
    let _lease = mutex(&root, cancel)?;
    let cat = category(cat)?;
    let dir = path::below(&root, Path::new(&cat))?;
    let mut c = LibraryConfig::load(&root)?;
    validate_category_ancestors(&root, Some(&dir))?;
    fs::remove_dir(&dir)?;
    c.categories.retain(|s| !s.eq_ignore_ascii_case(&cat));
    if let Err(e) = c.save(cancel) {
        fs::create_dir(&dir)?;
        return Err(e);
    }
    Ok(())
}
