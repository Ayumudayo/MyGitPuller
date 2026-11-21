use crate::{
    config::{LibraryConfig, RemovedRecord, RepositoryRecord, state_path},
    inventory::{Inventory, ignored, safe_repository},
    path,
    platform::{Cancellation, ExitReason, GitExecutable, NamedMutex, ProcessLauncher},
    redact::redact,
};
use anyhow::{Context, Result, ensure};
use std::{
    fs,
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
        && p != root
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
    Ok(path
        .strip_prefix(root)?
        .parent()
        .unwrap_or(Path::new(""))
        .to_string_lossy()
        .replace('\\', "/"))
}
fn mutex(root: &Path, cancel: &Cancellation) -> Result<NamedMutex> {
    NamedMutex::acquire("MyGitPuller_Root_", root, Duration::from_secs(60), cancel)
}
fn retry_sharing(
    cancel: &Cancellation,
    mut action: impl FnMut() -> std::io::Result<()>,
) -> Result<()> {
    let start = std::time::Instant::now();
    loop {
        cancel.check()?;
        match action() {
            Err(e)
                if matches!(e.raw_os_error(), Some(5 | 32 | 33 | 145))
                    && start.elapsed() < Duration::from_secs(1) =>
            {
                cancel.wait(Duration::from_millis(40));
            }
            result => return Ok(result?),
        }
    }
}
fn move_commit(from: &Path, to: &Path, c: &LibraryConfig, cancel: &Cancellation) -> Result<()> {
    available(to)?;
    fs::create_dir_all(to.parent().context("Missing parent")?)?;
    retry_sharing(cancel, || fs::rename(from, to))
        .with_context(|| format!("Moving {} to {}", from.display(), to.display()))?;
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
    ensure!(
        !url.trim().is_empty()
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
    ensure!(
        p.tree_exited && p.reason == ExitReason::Completed && p.code == 0,
        "Clone {:?}: {}",
        p.reason,
        redact(&String::from_utf8_lossy(&p.stderr))
    );
    c.repositories.push(RepositoryRecord {
        name: name.into(),
        path: dest.clone(),
        category: cat.clone(),
        remote_url: Some(redact(url)),
    });
    remember_category(&mut c, &cat);
    move_commit(&checkout, &dest, &c, cancel)?;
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
    let rel = r.removed_path.strip_prefix(&base)?;
    let p = path::below(&base, rel)?;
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
    let inv = Inventory::scan(&root, &c.excluded_paths, false, cancel)?;
    let sel = crate::sync::Selection {
        repositories: [selector.to_owned()].into(),
        ..Default::default()
    };
    let selected = sel.select(&inv.repos, &[])?;
    let repo = &selected[0];
    let git = safe_repository(&root, &repo.path)?;
    let _repo = NamedMutex::acquire(
        "MyGitPuller_",
        git.common_dir(),
        c.default_options.timeout(),
        cancel,
    )?;
    // Moving a linked checkout invalidates its gitdir backpointer.
    ensure!(
        repo.path.join(".git").is_dir() && !git.common_dir().join("worktrees").try_exists()?,
        "Move linked worktrees with git worktree move"
    );
    let relative = repo.path.strip_prefix(&root)?;
    let base = state_path(&root, "removed")?;
    let mut dest = path::below(&base, relative)?;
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
    let original = r.original_path.strip_prefix(&root)?;
    let original = path::below(&root, original)?;
    let cat = cat
        .map(category)
        .transpose()?
        .unwrap_or(relative_category(&root, &original)?);
    let name = name.unwrap_or(
        original
            .file_name()
            .and_then(|s| s.to_str())
            .context("Invalid original name")?,
    );
    let dest = target(&root, &cat, name)?;
    ensure!(!excluded(&c, &dest), "Destination is excluded");
    available(&dest)?;
    c.removed_repositories.retain(|a| a.removed_path != src);
    c.repositories.push(RepositoryRecord {
        name: name.into(),
        path: dest.clone(),
        category: cat.clone(),
        remote_url: r.remote_url,
    });
    remember_category(&mut c, &cat);
    move_commit(&src, &dest, &c, cancel)?;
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
    let inv = Inventory::scan(&root, &c.excluded_paths, false, cancel)?;
    let sel = crate::sync::Selection {
        repositories: [selector.to_owned()].into(),
        ..Default::default()
    };
    let rows = sel.select(&inv.repos, &[])?;
    let repo = &rows[0];
    let git = safe_repository(&root, &repo.path)?;
    let _repo = NamedMutex::acquire(
        "MyGitPuller_",
        git.common_dir(),
        c.default_options.timeout(),
        cancel,
    )?;
    ensure!(
        repo.path.join(".git").is_dir() && !git.common_dir().join("worktrees").try_exists()?,
        "Linked checkout"
    );
    let cat = category(cat)?;
    let dest = target(&root, &cat, &repo.name)?;
    ensure!(!excluded(&c, &dest), "Destination is excluded");
    c.repositories.retain(|r| r.path != repo.path);
    c.repositories.push(RepositoryRecord {
        name: repo.name.clone(),
        category: cat.clone(),
        path: dest.clone(),
        remote_url: repo.remote_url.clone(),
    });
    remember_category(&mut c, &cat);
    move_commit(&repo.path, &dest, &c, cancel)?;
    Ok(dest)
}
fn remove_tree(p: &Path) -> Result<()> {
    let meta = fs::symlink_metadata(p)?;
    if path::reparse(&meta) {
        if meta.is_dir() {
            fs::remove_dir(p)?
        } else {
            fs::remove_file(p)?
        }
        return Ok(());
    }
    if meta.is_dir() {
        for e in fs::read_dir(p)? {
            remove_tree(&e?.path())?
        }
    }
    #[cfg(windows)]
    if meta.permissions().readonly() {
        let mut perm = meta.permissions();
        #[expect(
            clippy::permissions_set_readonly_false,
            reason = "Windows READONLY attribute on an archived file"
        )]
        perm.set_readonly(false);
        fs::set_permissions(p, perm)?;
    }
    if meta.is_dir() {
        fs::remove_dir(p)?
    } else {
        fs::remove_file(p)?
    }
    Ok(())
}
pub fn purge(root: &Path, selector: &str, cancel: &Cancellation) -> Result<()> {
    let root = dunce::canonicalize(root)?;
    let _lease = mutex(&root, cancel)?;
    let mut c = LibraryConfig::load(&root)?;
    let r = record(&c, selector)?.clone();
    let trash = state_path(&root, "trash")?;
    let dest = if r.delete_pending {
        let rel = r.removed_path.strip_prefix(&trash)?;
        ensure!(
            rel.components().count() == 2 && rel.file_name() == Some("checkout".as_ref()),
            "Invalid pending deletion path"
        );
        path::below(&trash, rel)?
    } else {
        let src = stored(&c, &r)?;
        fs::create_dir_all(&trash)?;
        let staging = tempfile::tempdir_in(&trash)?;
        let staging = staging.keep();
        let dest = staging.join("checkout");
        let row = c
            .removed_repositories
            .iter_mut()
            .find(|entry| entry.removed_path == src)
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
        remove_tree(&dest).with_context(|| format!("Finishing deletion: {}", dest.display()))?;
    }
    let staging = dest
        .parent()
        .context("Missing deletion staging directory")?;
    if staging.try_exists()? {
        retry_sharing(cancel, || fs::remove_dir(staging))
            .with_context(|| format!("Removing empty directory {}", staging.display()))?;
    }
    c.removed_repositories.retain(|r| r.removed_path != dest);
    c.save(cancel)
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
        src.is_dir() && !src.join(".git").try_exists()? && !dest.starts_with(&src),
        "Invalid category move"
    );
    for repo in Inventory::scan(&root, &[], false, cancel)?
        .repos
        .iter()
        .filter(|r| r.path.starts_with(&src))
    {
        ensure!(
            repo.path.join(".git").is_dir() && !repo.common_dir.join("worktrees").try_exists()?,
            "Category contains linked worktrees"
        );
    }
    let remap = |p: &Path| p.strip_prefix(&src).ok().map(|rel| dest.join(rel));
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
        if let Some(p) = remap(&root.join(&*entry)) {
            *entry = p.strip_prefix(&root)?.to_string_lossy().replace('\\', "/")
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
