use super::{check, owned, wide};
use crate::{path, platform::LockOutcome};
use anyhow::{Result, ensure};
use std::{
    fs::File,
    io,
    mem::{size_of, size_of_val, zeroed},
    os::windows::io::{AsRawHandle, OwnedHandle},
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
        if (name == "git.exe" || name.starts_with("git-"))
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
/// Hold directory handles without delete sharing and an exclusive file handle
/// from inspection through disposition. An unrelated Git process is grounds to retain.
pub(crate) fn lease_lock(
    admin: &Path,
    path: &Path,
    min_age: Duration,
    observed: bool,
) -> Result<Result<LockLease, LockOutcome>> {
    let rel = path.strip_prefix(admin)?;
    ensure!(
        rel.extension().is_some_and(|e| e == "lock"),
        "Not a lock file"
    );
    let mut parents = Vec::new();
    for dir in path
        .parent()
        .unwrap()
        .ancestors()
        .collect::<Vec<_>>()
        .into_iter()
        .rev()
    {
        let handle = open(
            dir,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            FILE_FLAG_BACKUP_SEMANTICS,
        )?;
        let file = File::from(handle);
        ensure!(
            !path::reparse(&file.metadata()?),
            "Reparse directory: {}",
            dir.display()
        );
        parents.push(file);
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
    if !meta.is_file() || path::reparse(&meta) {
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
    Ok(Ok(LockLease {
        file,
        _parents: parents,
    }))
}

pub(crate) struct LockLease {
    file: File,
    _parents: Vec<File>,
}
impl LockLease {
    pub(crate) fn remove(self) -> Result<LockOutcome> {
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
}
