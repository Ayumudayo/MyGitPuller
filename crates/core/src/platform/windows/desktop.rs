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
pub fn open_terminal(dir: &Path, kind: &str) -> Result<()> {
    let dir = dunce::canonicalize(dir)?;
    ensure!(dir.is_dir(), "Invalid working directory");
    let mut cmd = match kind {
        "PowerShell" => Command::new(
            PathBuf::from(std::env::var_os("SystemRoot").context("SystemRoot is missing")?)
                .join("System32/WindowsPowerShell/v1.0/powershell.exe"),
        ),
        "Git Bash" => Command::new(
            PathBuf::from(std::env::var_os("ProgramFiles").context("ProgramFiles is missing")?)
                .join("Git/git-bash.exe"),
        ),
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
