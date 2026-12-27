use super::{check, owned, wide};
use crate::{
    path,
    platform::{LockDeletionLease, LockOutcome},
};
use anyhow::{Result, ensure};
use std::{
    ffi::OsString,
    fs::File,
    io,
    mem::{size_of, size_of_val, zeroed},
    os::windows::{
        ffi::OsStringExt,
        io::{AsRawHandle, OwnedHandle},
    },
    path::Path,
    ptr,
    time::{Duration, SystemTime},
};
use windows_sys::Win32::{Foundation::*, Storage::FileSystem::*, System::Diagnostics::ToolHelp::*};

fn open(path: &Path, access: u32, share: u32, flags: u32) -> io::Result<OwnedHandle> {
    let name = wide(path.as_os_str()).map_err(io::Error::other)?;
    owned(unsafe {
        CreateFileW(
            name.as_ptr(),
            access,
            share,
            ptr::null(),
            OPEN_EXISTING,
            flags | FILE_FLAG_OPEN_REPARSE_POINT,
            ptr::null_mut(),
        )
    })
}

pub(crate) fn is_git_owner_process_name(exe_name_lowercase: &str) -> bool {
    exe_name_lowercase == "git.exe"
        || (exe_name_lowercase.starts_with("git-")
            && !matches!(exe_name_lowercase, "git-bash.exe" | "git-cmd.exe"))
}

pub(crate) fn git_present(admin: &Path) -> Result<bool> {
    let table = owned(unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) })?;
    let mut e: PROCESSENTRY32W = unsafe { zeroed() };
    e.dwSize = size_of_val(&e) as u32;
    check(unsafe { Process32FirstW(table.as_raw_handle(), &mut e) })?;
    loop {
        let end = e
            .szExeFile
            .iter()
            .position(|c| *c == 0)
            .unwrap_or(e.szExeFile.len());
        let name = String::from_utf16_lossy(&e.szExeFile[..end]).to_ascii_lowercase();
        if is_git_owner_process_name(&name)
            && !super::registry::proven_unrelated(e.th32ProcessID, admin, name == "git.exe")?
        {
            return Ok(true);
        }
        if unsafe { Process32NextW(table.as_raw_handle(), &mut e) } == 0 {
            let err = io::Error::last_os_error();
            if err.raw_os_error() == Some(ERROR_NO_MORE_FILES as i32) {
                return Ok(false);
            }
            return Err(err.into());
        }
    }
}

fn final_handle_path(file: &File) -> io::Result<std::path::PathBuf> {
    let len = unsafe {
        GetFinalPathNameByHandleW(
            file.as_raw_handle(),
            ptr::null_mut(),
            0,
            FILE_NAME_NORMALIZED,
        )
    };
    if len == 0 {
        return Err(io::Error::last_os_error());
    }
    let mut buf = vec![0u16; len as usize];
    let written = unsafe {
        GetFinalPathNameByHandleW(
            file.as_raw_handle(),
            buf.as_mut_ptr(),
            buf.len() as u32,
            FILE_NAME_NORMALIZED,
        )
    };
    if written == 0 || written as usize >= buf.len() {
        return Err(io::Error::last_os_error());
    }
    let os = OsString::from_wide(&buf[..written as usize]);
    Ok(dunce::simplified(Path::new(&os)).to_owned())
}

/// Hold directory handles inside `admin` without delete sharing and an exclusive file handle
/// from inspection through disposition. An unrelated Git process is grounds to retain.
pub(crate) fn lease_lock(
    admin: &Path,
    path: &Path,
    min_age: Duration,
    observed: bool,
) -> Result<Result<crate::platform::LockLease, LockOutcome>> {
    let rel = path.strip_prefix(admin)?;
    ensure!(
        rel.extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("lock")),
        "Not a lock file"
    );
    let mut parents = Vec::new();
    let mut current = admin.to_owned();
    let open_dir = |dir: &Path| -> Result<File> {
        let handle = open(
            dir,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            FILE_FLAG_BACKUP_SEMANTICS,
        )?;
        let file = File::from(handle);
        ensure!(
            !super::is_reparse(&file.metadata()?),
            "Reparse directory: {}",
            dir.display()
        );
        Ok(file)
    };
    parents.push(open_dir(&current)?);
    if let Some(rel_parent) = rel.parent() {
        for component in rel_parent.components() {
            current.push(component);
            parents.push(open_dir(&current)?);
        }
    }
    let handle = match open(path, DELETE | FILE_READ_ATTRIBUTES, 0, 0) {
        Ok(h) => h,
        Err(e) if matches!(e.raw_os_error(), Some(32 | 33)) => {
            return Ok(Err(LockOutcome::RetainedActiveOwner));
        }
        Err(e) => return Err(e.into()),
    };
    let file = File::from(handle);
    let meta = file.metadata()?;
    if !meta.is_file() || super::is_reparse(&meta) {
        return Ok(Err(LockOutcome::RetainedUnknownOwner));
    }
    let Ok(expected) = dunce::canonicalize(path) else {
        return Ok(Err(LockOutcome::RetainedUnknownOwner));
    };
    let Ok(actual) = final_handle_path(&file) else {
        return Ok(Err(LockOutcome::RetainedUnknownOwner));
    };
    if path::identity(&actual) != path::identity(&expected) {
        return Ok(Err(LockOutcome::RetainedUnknownOwner));
    }
    if !observed
        && SystemTime::now()
            .duration_since(meta.modified()?)
            .unwrap_or_default()
            < min_age
    {
        return Ok(Err(LockOutcome::RetainedAgeGated));
    }
    Ok(Ok(crate::platform::LockLease(LockLease {
        file,
        _parents: parents,
    })))
}

pub(crate) struct LockLease {
    file: File,
    _parents: Vec<File>,
}

impl LockDeletionLease for LockLease {
    fn remove(self) -> Result<LockOutcome> {
        let disposition = FILE_DISPOSITION_INFO { DeleteFile: true };
        check(unsafe {
            SetFileInformationByHandle(
                self.file.as_raw_handle(),
                FileDispositionInfo,
                (&disposition as *const FILE_DISPOSITION_INFO).cast(),
                size_of::<FILE_DISPOSITION_INFO>() as u32,
            )
        })?;
        Ok(LockOutcome::Removed)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{fs, os::windows::fs::OpenOptionsExt};

    #[test]
    fn lock_lease_preserves_fresh_busy_and_replaced_files() {
        let d = tempfile::tempdir().unwrap();
        let lock = d.path().join("index.lock");
        fs::write(&lock, b"original").unwrap();
        let age = Duration::from_secs(600);
        assert!(matches!(
            lease_lock(d.path(), &lock, age, false).unwrap(),
            Err(LockOutcome::RetainedAgeGated)
        ));
        let busy = fs::OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(&lock)
            .unwrap();
        assert!(matches!(
            lease_lock(d.path(), &lock, age, true).unwrap(),
            Err(LockOutcome::RetainedActiveOwner)
        ));
        drop(busy);
        let lease = lease_lock(d.path(), &lock, age, true).unwrap().unwrap();
        assert!(fs::rename(&lock, d.path().join("elsewhere")).is_err());
        assert_eq!(lease.remove().unwrap(), LockOutcome::Removed);
        assert!(!lock.exists());
        fs::write(&lock, b"replacement").unwrap();
        assert_eq!(fs::read(&lock).unwrap(), b"replacement");
    }

    #[test]
    fn git_owner_process_filter_ignores_interactive_shell_launchers() {
        assert!(is_git_owner_process_name("git.exe"));
        assert!(is_git_owner_process_name("git-remote-https.exe"));
        assert!(!is_git_owner_process_name("git-bash.exe"));
        assert!(!is_git_owner_process_name("git-cmd.exe"));
    }

    #[test]
    fn lease_lock_allows_junction_ancestor_above_admin_dir() {
        use std::{os::windows::process::CommandExt, process::Command};

        let d = tempfile::tempdir().unwrap();
        let real_admin = d.path().join("real/repo/.git");
        fs::create_dir_all(real_admin.join("refs/heads")).unwrap();
        let junction_parent = d.path().join("junction_parent");
        let ps = std::path::PathBuf::from(std::env::var_os("SystemRoot").unwrap())
            .join("System32/WindowsPowerShell/v1.0/powershell.exe");
        let out = Command::new(ps)
            .env("MGP_J_LINK", &junction_parent)
            .env("MGP_J_TARGET", d.path().join("real"))
            .args([
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:MGP_J_LINK -Target $env:MGP_J_TARGET | Out-Null",
            ])
            .creation_flags(0x08000000)
            .output()
            .unwrap();
        assert!(
            out.status.success(),
            "{}",
            String::from_utf8_lossy(&out.stderr)
        );

        let admin_via_junction = junction_parent.join("repo/.git");
        let lock = admin_via_junction.join("refs/heads/main.lock");
        fs::write(&lock, b"stale").unwrap();
        let lease = lease_lock(&admin_via_junction, &lock, Duration::ZERO, false)
            .unwrap()
            .unwrap();
        assert_eq!(lease.remove().unwrap(), LockOutcome::Removed);
        assert!(!lock.exists());
        fs::remove_dir(&junction_parent).unwrap();
    }
}
