mod desktop;
mod lock;
mod process;
mod readonly;
mod registry;
pub use desktop::{open_folder, open_terminal};
pub(crate) use lock::{LockLease, git_present, lease_lock};
pub use process::{run_process, run_process_c_locale};

use anyhow::{Context, Result, bail};
use sha2::{Digest, Sha256};
use std::{
    ffi::OsStr,
    fs::{self, File, OpenOptions},
    io,
    marker::PhantomData,
    os::windows::{
        ffi::OsStrExt,
        fs::{MetadataExt, OpenOptionsExt},
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
    path::{Path, PathBuf},
    ptr,
    rc::Rc,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};
use windows_sys::Win32::{
    Foundation::*,
    Storage::FileSystem::{FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT},
    System::{
        Console::{
            ENABLE_VIRTUAL_TERMINAL_PROCESSING, GetConsoleMode, GetStdHandle, STD_OUTPUT_HANDLE,
            SetConsoleMode,
        },
        Threading::*,
    },
};

fn wide(text: &OsStr) -> Result<Vec<u16>> {
    let mut out: Vec<_> = text.encode_wide().collect();
    anyhow::ensure!(!out.contains(&0), "NUL in Windows argument");
    out.push(0);
    Ok(out)
}
fn owned(h: HANDLE) -> io::Result<OwnedHandle> {
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        return Err(io::Error::last_os_error());
    }
    // The caller transfers the newly allocated, non-pseudo kernel handle.
    Ok(unsafe { OwnedHandle::from_raw_handle(h) })
}
fn check(ok: i32) -> io::Result<()> {
    if ok == 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}
fn millis(d: Duration) -> u32 {
    d.as_millis().min(u128::from(u32::MAX - 1)) as u32
}

pub fn app_config_dir() -> Result<PathBuf> {
    Ok(
        PathBuf::from(std::env::var_os("LOCALAPPDATA").context("LOCALAPPDATA is missing")?)
            .join("MyGitPuller"),
    )
}

pub fn enable_ansi_stdout() -> bool {
    unsafe {
        let handle = GetStdHandle(STD_OUTPUT_HANDLE);
        if handle.is_null() || handle == INVALID_HANDLE_VALUE {
            return false;
        }
        let mut mode = 0;
        if GetConsoleMode(handle, &mut mode) == 0 {
            return false;
        }
        if (mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING) != 0 {
            return true;
        }
        SetConsoleMode(handle, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING) != 0
    }
}

/// Whether the Windows high-contrast accessibility theme is active.
pub fn high_contrast_enabled() -> bool {
    use windows_sys::Win32::UI::{
        Accessibility::{HCF_HIGHCONTRASTON, HIGHCONTRASTW},
        WindowsAndMessaging::{SPI_GETHIGHCONTRAST, SystemParametersInfoW},
    };
    let mut info = HIGHCONTRASTW {
        cbSize: std::mem::size_of::<HIGHCONTRASTW>() as u32,
        dwFlags: 0,
        lpszDefaultScheme: ptr::null_mut(),
    };
    let ok = unsafe {
        SystemParametersInfoW(
            SPI_GETHIGHCONTRAST,
            info.cbSize,
            (&mut info as *mut HIGHCONTRASTW).cast(),
            0,
        )
    };
    ok != 0 && (info.dwFlags & HCF_HIGHCONTRASTON) != 0
}

/// Returns `Some(true)` if `path` resides on a rotational disk (HDD) that incurs
/// seek penalties, `Some(false)` for SSD/NVMe, or `None` if indeterminate.
pub fn has_seek_penalty(path: &Path) -> Option<bool> {
    use windows_sys::Win32::{
        Storage::FileSystem::{CreateFileW, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING},
        System::{
            IO::DeviceIoControl,
            Ioctl::{
                DEVICE_SEEK_PENALTY_DESCRIPTOR, IOCTL_STORAGE_QUERY_PROPERTY,
                PropertyStandardQuery, STORAGE_PROPERTY_QUERY, StorageDeviceSeekPenaltyProperty,
            },
        },
    };
    let canon = dunce::canonicalize(path).ok()?;
    let mut comps = canon.components();
    let std::path::Component::Prefix(prefix) = comps.next()? else {
        return None;
    };
    let drive = match prefix.kind() {
        std::path::Prefix::Disk(d) | std::path::Prefix::VerbatimDisk(d) => {
            char::from(d).to_ascii_uppercase()
        }
        _ => return None,
    };
    let volume = wide(OsStr::new(&format!(r"\\.\{drive}:"))).ok()?;
    let handle = owned(unsafe {
        CreateFileW(
            volume.as_ptr(),
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            ptr::null(),
            OPEN_EXISTING,
            0,
            ptr::null_mut(),
        )
    })
    .ok()?;
    let query = STORAGE_PROPERTY_QUERY {
        PropertyId: StorageDeviceSeekPenaltyProperty,
        QueryType: PropertyStandardQuery,
        AdditionalParameters: [0],
    };
    let mut desc = DEVICE_SEEK_PENALTY_DESCRIPTOR {
        Version: 0,
        Size: 0,
        IncursSeekPenalty: false,
    };
    let mut returned = 0u32;
    let ok = unsafe {
        DeviceIoControl(
            handle.as_raw_handle(),
            IOCTL_STORAGE_QUERY_PROPERTY,
            (&query as *const STORAGE_PROPERTY_QUERY).cast(),
            std::mem::size_of::<STORAGE_PROPERTY_QUERY>() as u32,
            (&mut desc as *mut DEVICE_SEEK_PENALTY_DESCRIPTOR).cast(),
            std::mem::size_of::<DEVICE_SEEK_PENALTY_DESCRIPTOR>() as u32,
            &mut returned,
            ptr::null_mut(),
        )
    };
    if ok != 0 && returned as usize >= std::mem::size_of::<DEVICE_SEEK_PENALTY_DESCRIPTOR>() {
        Some(desc.IncursSeekPenalty)
    } else {
        None
    }
}

pub(crate) fn is_reparse(meta: &fs::Metadata) -> bool {
    meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

pub(crate) fn is_reparse_dir(meta: &fs::Metadata) -> bool {
    let attrs = meta.file_attributes();
    (attrs & FILE_ATTRIBUTE_REPARSE_POINT != 0) && (attrs & FILE_ATTRIBUTE_DIRECTORY != 0)
}

pub(crate) fn clear_readonly_if_needed(path: &Path, meta: &fs::Metadata) -> io::Result<()> {
    if meta.permissions().readonly() {
        let mut perm = meta.permissions();
        #[expect(
            clippy::permissions_set_readonly_false,
            reason = "Windows READONLY attribute on an archived or staged Git object file"
        )]
        perm.set_readonly(false);
        fs::set_permissions(path, perm)?;
    }
    Ok(())
}

pub(crate) fn is_sharing_violation(err: &io::Error) -> bool {
    matches!(err.raw_os_error(), Some(32 | 33))
}

pub(crate) fn is_transient_fs_error(err: &io::Error) -> bool {
    matches!(err.raw_os_error(), Some(5 | 32 | 33 | 145))
}

/// Best-effort query of processes holding open file handles under `dir` using
/// Windows Restart Manager (`rstrtmgr.dll`), bounded so diagnostics stay fast.
pub(crate) fn locking_processes(dir: &Path) -> Vec<String> {
    use std::collections::{BTreeSet, VecDeque};
    use windows_sys::Win32::System::RestartManager::{
        CCH_RM_SESSION_KEY, RM_PROCESS_INFO, RmEndSession, RmGetList, RmRegisterResources,
        RmStartSession,
    };

    const MAX_SAMPLE_FILES: usize = 256;
    let mut files: Vec<PathBuf> = Vec::new();
    let mut seen: BTreeSet<String> = BTreeSet::new();
    let push_file = |files: &mut Vec<PathBuf>, seen: &mut BTreeSet<String>, p: PathBuf| {
        if files.len() < MAX_SAMPLE_FILES && p.is_file() {
            let key = crate::path::identity(&p);
            if seen.insert(key) {
                files.push(p);
            }
        }
    };
    for rel in [
        ".git/index",
        ".git/HEAD",
        ".git/config",
        ".git/packed-refs",
        ".git/FETCH_HEAD",
    ] {
        push_file(&mut files, &mut seen, dir.join(rel));
    }
    if let Ok(entries) = fs::read_dir(dir.join(".git/objects/pack")) {
        for entry in entries.flatten() {
            push_file(&mut files, &mut seen, entry.path());
        }
    }
    let mut queue = VecDeque::from([dir.to_path_buf()]);
    while let Some(cur) = queue.pop_front() {
        if files.len() >= MAX_SAMPLE_FILES {
            break;
        }
        let Ok(entries) = fs::read_dir(&cur) else {
            continue;
        };
        for entry in entries.flatten() {
            if files.len() >= MAX_SAMPLE_FILES {
                break;
            }
            let p = entry.path();
            let Ok(meta) = fs::symlink_metadata(&p) else {
                continue;
            };
            if is_reparse(&meta) {
                continue;
            }
            if meta.is_dir() {
                queue.push_back(p);
            } else if meta.is_file() {
                push_file(&mut files, &mut seen, p);
            }
        }
    }
    if files.is_empty() {
        return Vec::new();
    }
    let wide_files: Vec<Vec<u16>> = files
        .iter()
        .filter_map(|p| wide(p.as_os_str()).ok())
        .collect();
    if wide_files.is_empty() {
        return Vec::new();
    }
    let ptrs: Vec<*const u16> = wide_files.iter().map(|w| w.as_ptr()).collect();

    struct Session(u32);
    impl Drop for Session {
        fn drop(&mut self) {
            unsafe {
                RmEndSession(self.0);
            }
        }
    }
    let mut handle = 0u32;
    let mut key = [0u16; (CCH_RM_SESSION_KEY as usize) + 1];
    if unsafe { RmStartSession(&mut handle, 0, key.as_mut_ptr()) } != ERROR_SUCCESS {
        return Vec::new();
    }
    let _session = Session(handle);
    if unsafe {
        RmRegisterResources(
            handle,
            ptrs.len() as u32,
            ptrs.as_ptr(),
            0,
            ptr::null(),
            0,
            ptr::null(),
        )
    } != ERROR_SUCCESS
    {
        return Vec::new();
    }
    let mut needed = 0u32;
    let mut count = 0u32;
    let mut reasons = 0u32;
    let err = unsafe {
        RmGetList(
            handle,
            &mut needed,
            &mut count,
            ptr::null_mut(),
            &mut reasons,
        )
    };
    if err != ERROR_MORE_DATA || needed == 0 {
        return Vec::new();
    }
    let mut infos = vec![RM_PROCESS_INFO::default(); needed as usize];
    count = needed;
    if unsafe {
        RmGetList(
            handle,
            &mut needed,
            &mut count,
            infos.as_mut_ptr(),
            &mut reasons,
        )
    } != ERROR_SUCCESS
    {
        return Vec::new();
    }
    let mut out = BTreeSet::new();
    for info in infos.into_iter().take(count as usize) {
        let end = info
            .strAppName
            .iter()
            .position(|c| *c == 0)
            .unwrap_or(info.strAppName.len());
        let app = String::from_utf16_lossy(&info.strAppName[..end]);
        let app = app.trim();
        let pid = info.Process.dwProcessId;
        if app.is_empty() {
            out.insert(format!("PID {pid}"));
        } else {
            out.insert(format!("{app} (PID {pid})"));
        }
    }
    out.into_iter().collect()
}

pub(crate) fn open_exclusive_lock_file(path: &Path) -> io::Result<File> {
    OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .share_mode(0)
        .open(path)
}

pub(crate) const ROLLBACK_MUTEX_PREFIX: &str = r"Local\MyGitPuller_RollbackExclusions_v1_";

#[derive(Clone, Debug)]
pub struct Cancellation {
    event: Arc<OwnedHandle>,
    interrupted: Arc<AtomicBool>,
}
impl Cancellation {
    pub fn new() -> Result<Self> {
        Ok(Self {
            event: Arc::new(owned(unsafe {
                CreateEventW(ptr::null(), 1, 0, ptr::null())
            })?),
            interrupted: Arc::default(),
        })
    }
    pub fn cancel(&self) {
        self.interrupted.store(true, Ordering::Release);
        unsafe { SetEvent(self.event.as_raw_handle()) };
    }
    pub fn is_canceled(&self) -> bool {
        self.interrupted.load(Ordering::Acquire)
    }
    pub(crate) fn interrupt_flag(&self) -> Arc<AtomicBool> {
        self.interrupted.clone()
    }
    pub fn wait(&self, timeout: Duration) -> bool {
        unsafe { WaitForSingleObject(self.event.as_raw_handle(), millis(timeout)) == WAIT_OBJECT_0 }
    }
    pub fn check(&self) -> Result<()> {
        anyhow::ensure!(!self.is_canceled(), "Canceled");
        Ok(())
    }
}

pub struct NamedMutex {
    handle: OwnedHandle,
    pub abandoned: bool,
    _thread_bound: PhantomData<Rc<()>>,
}
impl NamedMutex {
    pub fn acquire(
        prefix: &str,
        path: &Path,
        timeout: Duration,
        cancel: &Cancellation,
    ) -> Result<Self> {
        let identity = dunce::canonicalize(path)?
            .to_string_lossy()
            .trim_end_matches(['\\', '/'])
            .to_uppercase();
        let name = wide(OsStr::new(&format!(
            "{prefix}{:X}",
            Sha256::digest(identity.as_bytes())
        )))?;
        let handle = owned(unsafe { CreateMutexW(ptr::null(), 0, name.as_ptr()) })?;
        let handles = [cancel.event.as_raw_handle(), handle.as_raw_handle()];
        match unsafe { WaitForMultipleObjects(2, handles.as_ptr(), 0, millis(timeout)) } {
            WAIT_OBJECT_0 => bail!("Canceled"),
            n if n == WAIT_OBJECT_0 + 1 || n == WAIT_ABANDONED_0 + 1 => Ok(Self {
                handle,
                abandoned: n == WAIT_ABANDONED_0 + 1,
                _thread_bound: PhantomData,
            }),
            WAIT_TIMEOUT => bail!("Timed out waiting for {}", path.display()),
            _ => Err(io::Error::last_os_error().into()),
        }
    }
}
impl Drop for NamedMutex {
    fn drop(&mut self) {
        unsafe { ReleaseMutex(self.handle.as_raw_handle()) };
    }
}
