use super::{check, owned};
use anyhow::Result;
use std::{
    collections::BTreeMap,
    io,
    os::windows::io::{AsRawHandle, OwnedHandle},
    path::{Path, PathBuf},
    sync::{Arc, LazyLock, Mutex},
};
use windows_sys::Win32::{
    Foundation::*,
    System::{JobObjects::IsProcessInJob, Threading::*},
};

struct Managed {
    job: Arc<OwnedHandle>,
    cwd: PathBuf,
}
static ACTIVE: LazyLock<Mutex<BTreeMap<(u32, u64), Managed>>> = LazyLock::new(Mutex::default);
fn creation(handle: &OwnedHandle) -> Result<u64> {
    let mut created = FILETIME::default();
    let mut exit = created;
    let mut kernel = created;
    let mut user = created;
    check(unsafe {
        GetProcessTimes(
            handle.as_raw_handle(),
            &mut created,
            &mut exit,
            &mut kernel,
            &mut user,
        )
    })?;
    Ok((u64::from(created.dwHighDateTime) << 32) | u64::from(created.dwLowDateTime))
}
pub struct Registration((u32, u64));
impl Drop for Registration {
    fn drop(&mut self) {
        ACTIVE.lock().unwrap().remove(&self.0);
    }
}
pub fn register(
    pid: u32,
    process: &OwnedHandle,
    job: Arc<OwnedHandle>,
    cwd: &Path,
) -> Result<Registration> {
    let key = (pid, creation(process)?);
    let cwd = dunce::canonicalize(cwd)?;
    ACTIVE.lock().unwrap().insert(key, Managed { job, cwd });
    Ok(Registration(key))
}
pub fn proven_unrelated(pid: u32, admin: &Path, git_exe: bool) -> Result<bool> {
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() {
        let err = io::Error::last_os_error().raw_os_error();
        if err == Some(ERROR_INVALID_PARAMETER as i32) {
            return Ok(true);
        }
        if err == Some(ERROR_ACCESS_DENIED as i32) {
            return Ok(false);
        }
    }
    let handle = owned(h)?;
    let started = creation(&handle)?;
    let matched_cwd = {
        let registry = ACTIVE.lock().unwrap();
        let mut found = None;
        for ((_, birth), tracked) in registry.iter() {
            if started < *birth {
                continue;
            }
            let mut member = 0;
            check(unsafe {
                IsProcessInJob(
                    handle.as_raw_handle(),
                    tracked.job.as_raw_handle(),
                    &mut member,
                )
            })?;
            if member != 0 {
                found = Some(tracked.cwd.clone());
                break;
            }
        }
        found
    };
    if let Some(cwd) = matched_cwd {
        // Job membership proves identity even across PID reuse and equal creation ticks.
        // A non-repository cwd (e.g. clone) has no proven isolation from this checkout.
        let Ok(repo) = gix::open(&cwd) else {
            return Ok(false);
        };
        let common = dunce::canonicalize(repo.common_dir())?;
        let admin = dunce::canonicalize(admin)?;
        return Ok(!common.starts_with(&admin)
            && !admin.starts_with(&common)
            && !admin.starts_with(&cwd));
    }
    if git_exe {
        super::readonly::known_diff(pid, &handle)
    } else {
        Ok(false)
    }
}
