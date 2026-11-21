mod desktop;
mod lock;
mod process;
mod readonly;
mod registry;
pub use desktop::{open_folder, open_terminal};
pub(crate) use lock::{git_present, lease_lock};
pub use process::run_process;

use anyhow::{Result, bail};
use sha2::{Digest, Sha256};
use std::{
    ffi::OsStr,
    io,
    marker::PhantomData,
    os::windows::{
        ffi::OsStrExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
    path::Path,
    ptr,
    rc::Rc,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};
use windows_sys::Win32::{Foundation::*, System::Threading::*};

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
