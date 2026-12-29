use super::super::{ExitReason, ProcessOutput, is_git_override_var};
use super::{Cancellation, check, millis, owned, wide};
use anyhow::{Context, Result, bail, ensure};
use std::{
    collections::BTreeMap,
    ffi::OsString,
    fs::File,
    io::{self, Read, Write},
    marker::PhantomData,
    mem::{offset_of, size_of, size_of_val, zeroed},
    os::windows::io::{AsRawHandle, OwnedHandle},
    path::Path,
    ptr, thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    Security::SECURITY_ATTRIBUTES,
    System::{IO::CancelSynchronousIo, JobObjects::*, Pipes::CreatePipe, Threading::*},
};

fn quote(arg: &str) -> String {
    let mut result = String::from("\"");
    let mut slashes = 0;
    for c in arg.chars() {
        if c == '\\' {
            slashes += 1;
            continue;
        }
        let count = if c == '"' { 2 * slashes + 1 } else { slashes };
        result.extend(std::iter::repeat_n('\\', count));
        result.push(c);
        slashes = 0;
    }
    result.extend(std::iter::repeat_n('\\', slashes * 2));
    result.push('"');
    result
}

pub(crate) fn build_child_environment_pairs(
    vars: impl IntoIterator<Item = (OsString, OsString)>,
) -> BTreeMap<String, (OsString, OsString)> {
    let mut entries = BTreeMap::new();
    for (name, value) in vars {
        let key = name.to_string_lossy().to_ascii_uppercase();
        if is_git_override_var(&key) {
            continue;
        }
        entries.insert(key, (name, value));
    }
    for (k, v) in [("GIT_TERMINAL_PROMPT", "0"), ("GCM_INTERACTIVE", "never")] {
        entries.insert(k.into(), (k.into(), v.into()));
    }
    entries
}

fn environment(c_locale: bool) -> Result<Vec<u16>> {
    let mut entries = build_child_environment_pairs(std::env::vars_os());
    if c_locale {
        for key in ["LANGUAGE", "LANG", "LC_MESSAGES"] {
            entries.remove(key);
        }
        entries.insert("LC_ALL".into(), ("LC_ALL".into(), "C".into()));
    }
    let mut block = Vec::new();
    for (_, (mut k, v)) in entries {
        k.push("=");
        k.push(v);
        block.extend(wide(&k)?);
    }
    block.push(0);
    Ok(block)
}

struct Attributes<'a> {
    storage: Vec<usize>,
    _handles: PhantomData<&'a [HANDLE]>,
}
impl<'a> Attributes<'a> {
    fn handles(handles: &'a [HANDLE]) -> Result<Self> {
        let mut bytes = 0;
        unsafe { InitializeProcThreadAttributeList(ptr::null_mut(), 1, 0, &mut bytes) };
        ensure!(bytes > 0, "Windows did not size the attribute list");
        let mut storage = vec![0usize; bytes.div_ceil(size_of::<usize>())];
        check(unsafe {
            InitializeProcThreadAttributeList(storage.as_mut_ptr().cast(), 1, 0, &mut bytes)
        })?;
        let mut list = Self {
            storage,
            _handles: PhantomData,
        };
        check(unsafe {
            UpdateProcThreadAttribute(
                list.ptr(),
                0,
                PROC_THREAD_ATTRIBUTE_HANDLE_LIST as usize,
                handles.as_ptr().cast(),
                size_of_val(handles),
                ptr::null_mut(),
                ptr::null(),
            )
        })?;
        Ok(list)
    }
    fn ptr(&mut self) -> LPPROC_THREAD_ATTRIBUTE_LIST {
        self.storage.as_mut_ptr().cast()
    }
}
impl Drop for Attributes<'_> {
    fn drop(&mut self) {
        unsafe { DeleteProcThreadAttributeList(self.ptr()) }
    }
}

fn pipe(child_reads: bool) -> Result<(OwnedHandle, File)> {
    let security = SECURITY_ATTRIBUTES {
        nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: ptr::null_mut(),
        bInheritHandle: 1,
    };
    let (mut reader, mut writer) = (ptr::null_mut(), ptr::null_mut());
    check(unsafe { CreatePipe(&mut reader, &mut writer, &security, 0) })?;
    let (read, write) = (owned(reader)?, owned(writer)?);
    let (child, parent) = if child_reads {
        (read, write)
    } else {
        (write, read)
    };
    check(unsafe { SetHandleInformation(parent.as_raw_handle(), HANDLE_FLAG_INHERIT, 0) })?;
    Ok((child, parent.into()))
}

struct Job(std::sync::Arc<OwnedHandle>);
impl Job {
    fn new() -> Result<Self> {
        let job = Self(std::sync::Arc::new(owned(unsafe {
            CreateJobObjectW(ptr::null(), ptr::null())
        })?));
        let mut policy: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = unsafe { zeroed() };
        policy.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        check(unsafe {
            SetInformationJobObject(
                job.0.as_raw_handle(),
                JobObjectExtendedLimitInformation,
                (&policy as *const _ as *const u8).cast(),
                size_of_val(&policy) as u32,
            )
        })?;
        Ok(job)
    }
    fn empty(&self) -> Result<bool> {
        let mut info: JOBOBJECT_BASIC_ACCOUNTING_INFORMATION = unsafe { zeroed() };
        check(unsafe {
            QueryInformationJobObject(
                self.0.as_raw_handle(),
                JobObjectBasicAccountingInformation,
                (&mut info as *mut _ as *mut u8).cast(),
                size_of_val(&info) as u32,
                ptr::null_mut(),
            )
        })?;
        Ok(info.ActiveProcesses == 0)
    }
    fn terminate(&self) -> Result<()> {
        Ok(check(unsafe {
            TerminateJobObject(self.0.as_raw_handle(), 1)
        })?)
    }
    fn member_handles(&self) -> Result<Vec<OwnedHandle>> {
        let mut buffer = vec![0usize; 32];
        loop {
            let ok = unsafe {
                QueryInformationJobObject(
                    self.0.as_raw_handle(),
                    JobObjectBasicProcessIdList,
                    buffer.as_mut_ptr().cast(),
                    size_of_val(buffer.as_slice()) as u32,
                    ptr::null_mut(),
                )
            };
            if ok != 0 {
                break;
            }
            if io::Error::last_os_error().raw_os_error() != Some(ERROR_MORE_DATA as i32) {
                return Err(io::Error::last_os_error().into());
            }
            buffer.resize(buffer.len() * 2, 0);
        }
        let raw = buffer.as_ptr().cast::<JOBOBJECT_BASIC_PROCESS_ID_LIST>();
        let count = unsafe { ptr::addr_of!((*raw).NumberOfProcessIdsInList).read() as usize };
        let pid_offset = offset_of!(JOBOBJECT_BASIC_PROCESS_ID_LIST, ProcessIdList);
        let available =
            size_of_val(buffer.as_slice()).saturating_sub(pid_offset) / size_of::<usize>();
        ensure!(
            count <= available,
            "Windows returned truncated job process list"
        );
        let pids_ptr = unsafe { ptr::addr_of!((*raw).ProcessIdList).cast::<usize>() };
        let pids = if count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(pids_ptr, count) }
        };
        let mut members = vec![];
        for &pid in pids {
            let handle = unsafe {
                OpenProcess(
                    PROCESS_SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION,
                    0,
                    pid as u32,
                )
            };
            if handle.is_null() {
                let err = io::Error::last_os_error().raw_os_error();
                if matches!(
                    err,
                    Some(x) if x == ERROR_INVALID_PARAMETER as i32 || x == ERROR_ACCESS_DENIED as i32
                ) {
                    continue;
                }
            }
            let handle = owned(handle)?;
            let mut belongs = 0;
            check(unsafe {
                IsProcessInJob(handle.as_raw_handle(), self.0.as_raw_handle(), &mut belongs)
            })?;
            if belongs != 0 {
                members.push(handle)
            }
        }
        Ok(members)
    }
}

fn drain(mut file: File) -> io::Result<Vec<u8>> {
    let mut data = vec![];
    match file.read_to_end(&mut data) {
        Ok(_) => Ok(data),
        Err(e) if e.raw_os_error() == Some(ERROR_OPERATION_ABORTED as i32) => Ok(data),
        Err(e) => Err(e),
    }
}
fn join<T>(worker: thread::JoinHandle<io::Result<T>>) -> Result<T> {
    worker
        .join()
        .map_err(|_| anyhow::anyhow!("Git pipe worker panicked"))?
        .context("Git pipe I/O")
}

pub fn run_process(
    exe: &Path,
    cwd: &Path,
    args: &[String],
    input: &[u8],
    timeout: Duration,
    cancel: &Cancellation,
) -> Result<ProcessOutput> {
    run_process_with_env(exe, cwd, args, input, timeout, cancel, false)
}

pub fn run_process_c_locale(
    exe: &Path,
    cwd: &Path,
    args: &[String],
    input: &[u8],
    timeout: Duration,
    cancel: &Cancellation,
) -> Result<ProcessOutput> {
    run_process_with_env(exe, cwd, args, input, timeout, cancel, true)
}

fn run_process_with_env(
    exe: &Path,
    cwd: &Path,
    args: &[String],
    input: &[u8],
    timeout: Duration,
    cancel: &Cancellation,
    c_locale: bool,
) -> Result<ProcessOutput> {
    cancel.check()?;
    ensure!(
        exe.is_absolute() && cwd.is_absolute(),
        "Git executable and working directory must be absolute"
    );
    let app = wide(exe.as_os_str())?;
    let dir = wide(cwd.as_os_str())?;
    let mut line = OsString::from(quote(&exe.to_string_lossy()));
    for a in args {
        line.push(" ");
        line.push(quote(a));
    }
    let mut cmd = wide(&line)?;
    let env = environment(c_locale)?;
    let (cin, mut stdin) = pipe(true)?;
    let (cout, stdout) = pipe(false)?;
    let (cerr, stderr) = pipe(false)?;
    let handles = [
        cin.as_raw_handle(),
        cout.as_raw_handle(),
        cerr.as_raw_handle(),
    ];
    let mut attrs = Attributes::handles(&handles)?;
    let mut startup: STARTUPINFOEXW = unsafe { zeroed() };
    startup.StartupInfo.cb = size_of_val(&startup) as u32;
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    [
        startup.StartupInfo.hStdInput,
        startup.StartupInfo.hStdOutput,
        startup.StartupInfo.hStdError,
    ] = handles;
    startup.lpAttributeList = attrs.ptr();
    let mut pi: PROCESS_INFORMATION = unsafe { zeroed() };
    let job = Job::new()?;
    check(unsafe {
        CreateProcessW(
            app.as_ptr(),
            cmd.as_mut_ptr(),
            ptr::null(),
            ptr::null(),
            1,
            CREATE_SUSPENDED
                | CREATE_UNICODE_ENVIRONMENT
                | EXTENDED_STARTUPINFO_PRESENT
                | CREATE_NO_WINDOW,
            env.as_ptr().cast(),
            dir.as_ptr(),
            &startup.StartupInfo,
            &mut pi,
        )
    })?;
    let process = owned(pi.hProcess)?;
    let primary = owned(pi.hThread)?;
    drop(attrs);
    drop((cin, cout, cerr));
    if let Err(e) =
        check(unsafe { AssignProcessToJobObject(job.0.as_raw_handle(), process.as_raw_handle()) })
    {
        check(unsafe { TerminateProcess(process.as_raw_handle(), 1) })?;
        unsafe { WaitForSingleObject(process.as_raw_handle(), INFINITE) };
        return Err(e.into());
    }
    let registration = super::registry::register(pi.dwProcessId, &process, job.0.clone(), cwd)?;
    if unsafe { ResumeThread(primary.as_raw_handle()) } == u32::MAX {
        return Err(io::Error::last_os_error().into());
    }
    drop(primary);
    let started = Instant::now();
    let input = input.to_vec();
    {
        let out = thread::spawn(move || drain(stdout));
        let err = thread::spawn(move || drain(stderr));
        let writer = thread::spawn(move || stdin.write_all(&input));
        let completion = (|| -> Result<(ExitReason, bool)> {
            let waits = [cancel.event.as_raw_handle(), process.as_raw_handle()];
            let mut reason = match unsafe {
                WaitForMultipleObjects(
                    2,
                    waits.as_ptr(),
                    0,
                    millis(timeout.saturating_sub(started.elapsed())),
                )
            } {
                WAIT_OBJECT_0 => ExitReason::Canceled,
                n if n == WAIT_OBJECT_0 + 1 => ExitReason::Completed,
                WAIT_TIMEOUT => ExitReason::TimedOut,
                _ => return Err(io::Error::last_os_error().into()),
            };
            while reason == ExitReason::Completed && !job.empty()? {
                let remaining = timeout.saturating_sub(started.elapsed());
                if remaining.is_zero() {
                    reason = ExitReason::TimedOut;
                } else if cancel.wait(remaining.min(Duration::from_millis(10))) {
                    reason = ExitReason::Canceled;
                }
            }
            let members = if reason != ExitReason::Completed {
                let members = job.member_handles();
                job.terminate()?;
                members?
            } else {
                vec![]
            };
            let until = Instant::now() + Duration::from_secs(3);
            while !job.empty()? && Instant::now() < until {
                thread::sleep(Duration::from_millis(5));
            }
            let all_signaled = members.iter().all(|h| unsafe {
                WaitForSingleObject(
                    h.as_raw_handle(),
                    millis(until.saturating_duration_since(Instant::now())),
                ) == WAIT_OBJECT_0
            });
            let tree_exited = all_signaled
                && job.empty()?
                && unsafe {
                    WaitForSingleObject(
                        process.as_raw_handle(),
                        millis(until.saturating_duration_since(Instant::now())),
                    ) == WAIT_OBJECT_0
                };
            Ok((reason, tree_exited))
        })();
        drop(registration);
        drop(job);
        let grace_until = Instant::now() + Duration::from_secs(2);
        let abort_until = grace_until + Duration::from_secs(2);
        let mut drained = true;
        while !(out.is_finished() && err.is_finished() && writer.is_finished()) {
            let now = Instant::now();
            if now >= grace_until {
                drained = false;
                if !out.is_finished() {
                    unsafe { CancelSynchronousIo(out.as_raw_handle()) };
                }
                if !err.is_finished() {
                    unsafe { CancelSynchronousIo(err.as_raw_handle()) };
                }
                if !writer.is_finished() {
                    unsafe { CancelSynchronousIo(writer.as_raw_handle()) };
                }
                if now >= abort_until {
                    break;
                }
            }
            thread::sleep(Duration::from_millis(1));
        }
        let stdout = if out.is_finished() {
            join(out)
        } else {
            Ok(Vec::new())
        };
        let stderr = if err.is_finished() {
            join(err)
        } else {
            Ok(Vec::new())
        };
        let written = if writer.is_finished() {
            join(writer)
        } else {
            Ok(())
        };
        let (reason, tree_exited) = completion?;
        let (stdout, stderr) = (stdout?, stderr?);
        let mut code = 0;
        check(unsafe { GetExitCodeProcess(process.as_raw_handle(), &mut code) })?;
        if let Err(e) = written
            && code == 0
            && reason == ExitReason::Completed
        {
            bail!("Git stdin: {e:#}")
        }
        Ok(ProcessOutput {
            stdout,
            stderr,
            code,
            reason,
            tree_exited: tree_exited && drained,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn build_child_environment_pairs_preserves_ssh_and_tls_while_stripping_repo_overrides() {
        let pairs = build_child_environment_pairs([
            (
                OsString::from("GIT_SSH_COMMAND"),
                OsString::from("ssh -i C:\\key"),
            ),
            (
                OsString::from("GIT_SSL_CAINFO"),
                OsString::from("C:\\ca.pem"),
            ),
            (
                OsString::from("GIT_DIR"),
                OsString::from("C:\\hijack\\.git"),
            ),
            (
                OsString::from("GIT_CONFIG_PARAMETERS"),
                OsString::from("'core.fsmonitor=true'"),
            ),
            (
                OsString::from("GIT_CONFIG_KEY_0"),
                OsString::from("foo.bar"),
            ),
            (OsString::from("GIT_TERMINAL_PROMPT"), OsString::from("1")),
            (OsString::from("GCM_INTERACTIVE"), OsString::from("always")),
        ]);
        assert_eq!(
            pairs
                .get("GIT_SSH_COMMAND")
                .map(|(_, v)| v.to_string_lossy().into_owned()),
            Some("ssh -i C:\\key".to_string())
        );
        assert_eq!(
            pairs
                .get("GIT_SSL_CAINFO")
                .map(|(_, v)| v.to_string_lossy().into_owned()),
            Some("C:\\ca.pem".to_string())
        );
        assert!(!pairs.contains_key("GIT_DIR"));
        assert!(!pairs.contains_key("GIT_CONFIG_PARAMETERS"));
        assert!(!pairs.contains_key("GIT_CONFIG_KEY_0"));
        assert_eq!(
            pairs
                .get("GIT_TERMINAL_PROMPT")
                .map(|(_, v)| v.to_string_lossy().into_owned()),
            Some("0".to_string())
        );
        assert_eq!(
            pairs
                .get("GCM_INTERACTIVE")
                .map(|(_, v)| v.to_string_lossy().into_owned()),
            Some("never".to_string())
        );
    }
}
