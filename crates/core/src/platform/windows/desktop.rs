use crate::platform::GitExecutable;
use anyhow::{Context, Result, ensure};
use std::{
    path::{Path, PathBuf},
    process::Command,
};

pub fn open_folder(dir: &Path) -> Result<()> {
    ensure!(dir.is_dir(), "Folder does not exist");
    let exe = PathBuf::from(std::env::var_os("SystemRoot").context("SystemRoot is missing")?)
        .join("explorer.exe");
    Command::new(exe).arg(dunce::canonicalize(dir)?).spawn()?;
    Ok(())
}

fn resolve_git_bash() -> Result<PathBuf> {
    let mut candidates = Vec::new();
    if let Ok(git) = GitExecutable::resolve()
        && let Some(root) = super::readonly::git_install_root(git.path())
    {
        candidates.push(root.join("git-bash.exe"));
    }
    if let Some(pf) = std::env::var_os("ProgramFiles") {
        candidates.push(PathBuf::from(pf).join("Git/git-bash.exe"));
    }
    if let Some(pf86) = std::env::var_os("ProgramFiles(x86)") {
        candidates.push(PathBuf::from(pf86).join("Git/git-bash.exe"));
    }
    if let Some(local) = std::env::var_os("LOCALAPPDATA") {
        candidates.push(PathBuf::from(local).join("Programs/Git/git-bash.exe"));
    }
    candidates
        .into_iter()
        .find(|p| p.is_file())
        .context("git-bash.exe was not found")
}

fn resolve_pwsh() -> Result<PathBuf> {
    if let Some(paths) = std::env::var_os("PATH")
        && let Some(found) = std::env::split_paths(&paths)
            .map(|dir| dir.join("pwsh.exe"))
            .find(|p| p.is_file())
    {
        return Ok(found);
    }
    let mut candidates = Vec::new();
    if let Some(pf) = std::env::var_os("ProgramFiles") {
        candidates.push(PathBuf::from(pf).join("PowerShell/7/pwsh.exe"));
    }
    if let Some(local) = std::env::var_os("LOCALAPPDATA") {
        candidates.push(PathBuf::from(local).join("Microsoft/WindowsApps/pwsh.exe"));
    }
    candidates
        .into_iter()
        .find(|p| p.is_file())
        .context("pwsh.exe was not found")
}

pub fn open_terminal(dir: &Path, kind: &str) -> Result<()> {
    let dir = dunce::canonicalize(dir)?;
    ensure!(dir.is_dir(), "Invalid working directory");
    let mut cmd = match kind {
        "PowerShell" => Command::new(
            PathBuf::from(std::env::var_os("SystemRoot").context("SystemRoot is missing")?)
                .join("System32/WindowsPowerShell/v1.0/powershell.exe"),
        ),
        "PowerShell 7" => Command::new(resolve_pwsh()?),
        "Git Bash" => Command::new(resolve_git_bash()?),
        "Windows Terminal" => {
            let mut cmd = Command::new(
                PathBuf::from(std::env::var_os("LOCALAPPDATA").context("LOCALAPPDATA is missing")?)
                    .join("Microsoft/WindowsApps/wt.exe"),
            );
            cmd.arg("-d").arg(&dir);
            cmd
        }
        _ => anyhow::bail!("Unknown terminal"),
    };
    use std::os::windows::process::CommandExt;
    cmd.current_dir(dir)
        .creation_flags(windows_sys::Win32::System::Threading::CREATE_NEW_CONSOLE)
        .spawn()?;
    Ok(())
}
