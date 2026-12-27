use anyhow::{Context, Result, ensure};
use std::{
    collections::BTreeMap,
    fs, io,
    path::{Component, Path, PathBuf},
};

#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct CanonicalPath(PathBuf);
impl CanonicalPath {
    pub fn existing(path: &Path) -> Result<Self> {
        Ok(Self(
            dunce::canonicalize(path).with_context(|| path.display().to_string())?,
        ))
    }
    pub fn as_path(&self) -> &Path {
        &self.0
    }
}
pub fn validate_name(name: &str) -> Result<()> {
    let base = name
        .split('.')
        .next()
        .unwrap_or_default()
        .trim_end()
        .to_uppercase();
    let device = base
        .strip_prefix("COM")
        .or_else(|| base.strip_prefix("LPT"))
        .is_some_and(|n| {
            matches!(
                n,
                "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
            )
        });
    ensure!(
        !name.is_empty()
            && !name.ends_with([' ', '.'])
            && !name.chars().any(|c| c < ' ' || "<>:\"/\\|?*".contains(c))
            && !device
            && !matches!(
                base.as_str(),
                "CON" | "PRN" | "NUL" | "AUX" | "CONIN$" | "CONOUT$" | "CLOCK$"
            ),
        "Invalid path component: {name:?}"
    );
    Ok(())
}
pub fn relative(text: &str) -> Result<String> {
    ensure!(
        !text.starts_with(['/', '\\']),
        "Expected a relative path: {text}"
    );
    let mut parts = vec![];
    for part in text.split(['\\', '/']) {
        match part {
            "." | "" => (),
            ".." => {
                ensure!(parts.pop().is_some(), "Path escapes the library: {text}");
            }
            name => {
                validate_name(name)?;
                parts.push(name);
            }
        }
    }
    ensure!(!parts.is_empty(), "Expected a path below the library");
    Ok(parts.join("/"))
}
pub fn exclusions(paths: &[String]) -> Result<Vec<String>> {
    let mut result = BTreeMap::new();
    for text in paths.iter().filter(|s| !s.trim().is_empty()) {
        let path = relative(text)?;
        result.entry(path.to_uppercase()).or_insert(path);
    }
    Ok(result.into_values().collect())
}
pub fn reparse(meta: &fs::Metadata) -> bool {
    crate::platform::is_reparse(meta)
}
/// Validates the existing prefix even for a destination that is about to be created.
pub fn below(root: &Path, rel: &Path) -> Result<PathBuf> {
    let mut target = root.to_owned();
    for component in rel.components() {
        let Component::Normal(part) = component else {
            anyhow::bail!("Expected child path: {}", rel.display())
        };
        validate_name(part.to_str().context("Invalid Unicode path")?)?;
        target.push(part);
        match fs::symlink_metadata(&target) {
            Ok(m) => ensure!(!reparse(&m), "Reparse point: {}", target.display()),
            Err(e) if e.kind() == io::ErrorKind::NotFound => (),
            Err(e) => return Err(e.into()),
        }
    }
    ensure!(target != root, "Expected child path");
    Ok(target)
}

fn component_eq(a: &Component<'_>, b: &Component<'_>) -> bool {
    let sa = a.as_os_str().to_string_lossy();
    let sb = b.as_os_str().to_string_lossy();
    if cfg!(windows) {
        sa.eq_ignore_ascii_case(&sb)
    } else {
        sa == sb
    }
}

pub fn lexical_normalize(path: &Path) -> PathBuf {
    let mut out = Vec::<Component<'_>>::new();
    for c in path.components() {
        match c {
            Component::CurDir => (),
            Component::ParentDir => match out.last() {
                Some(Component::Normal(_)) => {
                    out.pop();
                }
                Some(Component::Prefix(_) | Component::RootDir) => (),
                _ => out.push(c),
            },
            other => out.push(other),
        }
    }
    let mut result = PathBuf::new();
    for c in out {
        result.push(c.as_os_str());
    }
    result
}

pub fn lexical_join(base: &Path, child: &Path) -> Option<PathBuf> {
    let base_norm = lexical_normalize(base);
    let mut out: Vec<Component<'_>> = if child.is_absolute() {
        Vec::new()
    } else {
        base_norm.components().collect()
    };
    for c in child.components() {
        match c {
            Component::CurDir => (),
            Component::ParentDir => match out.pop() {
                Some(Component::Normal(_)) => (),
                _ => return None,
            },
            other => out.push(other),
        }
    }
    let mut result = PathBuf::new();
    for c in out {
        result.push(c.as_os_str());
    }
    Some(result)
}

pub fn strip_identity_prefix(path: &Path, base: &Path) -> Option<PathBuf> {
    let p_norm = lexical_normalize(path);
    let b_norm = lexical_normalize(base);
    let p_comps: Vec<_> = p_norm.components().collect();
    let b_comps: Vec<_> = b_norm.components().collect();
    if p_comps.len() < b_comps.len() {
        return None;
    }
    if p_comps
        .iter()
        .zip(b_comps.iter())
        .all(|(a, b)| component_eq(a, b))
    {
        let mut out = PathBuf::new();
        for c in &p_comps[b_comps.len()..] {
            out.push(c.as_os_str());
        }
        Some(out)
    } else {
        None
    }
}

pub fn starts_with_identity(path: &Path, base: &Path) -> bool {
    strip_identity_prefix(path, base).is_some()
}

pub fn identity(path: &Path) -> String {
    let name = path.to_string_lossy().replace('\\', "/");
    let trimmed = name.trim_end_matches('/');
    let normalized = if trimmed.is_empty() {
        name
    } else {
        trimmed.to_owned()
    };
    if cfg!(windows) {
        normalized.to_uppercase()
    } else {
        normalized
    }
}
