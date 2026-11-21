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
    let base = name.split('.').next().unwrap_or_default().to_uppercase();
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
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        meta.file_attributes() & 0x400 != 0
    }
    #[cfg(not(windows))]
    {
        meta.is_symlink()
    }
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
