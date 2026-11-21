#![cfg(windows)]
use mygitpuller_core::{
    config::{self, LibraryConfig},
    path,
    platform::{self, Cancellation, ExitReason, NamedMutex},
    redact::redact,
};
use std::{
    fs,
    io::{Read, Write},
    path::Path,
    process::Command,
    sync::mpsc,
    thread,
    time::{Duration, Instant},
};
use tempfile::tempdir;
#[test]
#[ignore = "child process fixture for job and pipe tests"]
fn pipe_fixture() {
    let Ok(mode) = fs::read_to_string("mode") else {
        return;
    };
    if mode == "pipes" {
        std::io::stderr().write_all(&vec![b'e'; 200000]).unwrap();
        std::io::stdout().write_all(&vec![b'o'; 200000]).unwrap();
        let mut data = Vec::new();
        std::io::stdin().read_to_end(&mut data).unwrap();
        std::io::stdout().write_all(&data).unwrap();
    } else if mode == "wait" {
        let mut child = Command::new(std::env::current_exe().unwrap())
            .args(["--exact", "sleep_fixture", "--ignored"])
            .spawn()
            .unwrap();
        fs::write("child.pid", child.id().to_string()).unwrap();
        child.wait().unwrap();
    }
}
#[test]
#[ignore = "bounded descendant for job cancellation tests"]
fn sleep_fixture() {
    thread::sleep(Duration::from_secs(25));
}
#[test]
fn drains_both_pipes_and_writes_large_stdin() {
    let d = tempdir().unwrap();
    fs::write(d.path().join("mode"), "pipes").unwrap();
    let input = vec![b'x'; 200000];
    let out = platform::run_process(
        &std::env::current_exe().unwrap(),
        d.path(),
        &["--exact", "pipe_fixture", "--ignored", "--nocapture"].map(String::from),
        &input,
        Duration::from_secs(10),
        &Cancellation::new().unwrap(),
    )
    .unwrap();
    assert!(out.tree_exited);
    assert_eq!(out.code, 0);
    assert_eq!(out.stderr, vec![b'e'; 200000]);
    let start = out
        .stdout
        .windows(8)
        .position(|w| w == b"oooooooo")
        .unwrap();
    assert_eq!(&out.stdout[start..start + 200000], &vec![b'o'; 200000]);
    assert_eq!(&out.stdout[start + 200000..start + 400000], input);
}
#[test]
fn timeout_and_cancel_interrupt_a_blocked_stdin_and_terminate_descendants() {
    for interrupt in [false, true] {
        let d = tempdir().unwrap();
        fs::write(d.path().join("mode"), "wait").unwrap();
        let cancel = Cancellation::new().unwrap();
        let signaller = cancel.clone();
        let root = d.path().to_owned();
        let until = Instant::now();
        let timer = thread::spawn(move || {
            if interrupt {
                while !root.join("child.pid").exists() && until.elapsed() < Duration::from_secs(3) {
                    thread::sleep(Duration::from_millis(10))
                }
                signaller.cancel();
            }
        });
        let r = platform::run_process(
            &std::env::current_exe().unwrap(),
            d.path(),
            &["--exact", "pipe_fixture", "--ignored", "--nocapture"].map(String::from),
            &vec![b'x'; 262144],
            Duration::from_secs(if interrupt { 20 } else { 3 }),
            &cancel,
        )
        .unwrap();
        timer.join().unwrap();
        assert!(r.tree_exited);
        assert_eq!(
            r.reason,
            if interrupt {
                ExitReason::Canceled
            } else {
                ExitReason::TimedOut
            }
        );
        assert!(until.elapsed() < Duration::from_secs(9));
        let pid = fs::read_to_string(d.path().join("child.pid"))
            .unwrap()
            .parse::<u32>()
            .unwrap();
        use windows_sys::Win32::{
            Foundation::{CloseHandle, WAIT_OBJECT_0},
            System::Threading::{OpenProcess, PROCESS_SYNCHRONIZE, WaitForSingleObject},
        };
        unsafe {
            let proc = OpenProcess(PROCESS_SYNCHRONIZE, 0, pid);
            if !proc.is_null() {
                assert_eq!(WaitForSingleObject(proc, 0), WAIT_OBJECT_0);
                CloseHandle(proc);
            }
        }
    }
}
#[test]
fn contended_mutex_wakes_on_cancel() {
    let d = tempdir().unwrap();
    let c = Cancellation::new().unwrap();
    let _lease =
        NamedMutex::acquire("MyGitPuller_Test_", d.path(), Duration::from_secs(2), &c).unwrap();
    let path = d.path().to_owned();
    let other = c.clone();
    let (tx, rx) = mpsc::channel();
    let t = thread::spawn(move || {
        tx.send(()).unwrap();
        NamedMutex::acquire("MyGitPuller_Test_", &path, Duration::from_secs(20), &other).is_err()
    });
    rx.recv().unwrap();
    c.cancel();
    assert!(t.join().unwrap());
}
#[test]
fn legacy_json_normalizes_exclusions_and_preserves_history_on_save() {
    let d = tempdir().unwrap();
    let root = d.path();
    let file = config::state_path(root, "config.json").unwrap();
    fs::create_dir_all(file.parent().unwrap()).unwrap();
    fs::write(&file,br#"{"defaultOptions":{"forceSync":false,"maxDegreeOfParallelism":-3},"repositories":[null],"excludedPaths":[null," ","Generated\\Cache\\","Generated/Temp/../Cache","Archive"]}"#).unwrap();
    let mut c = LibraryConfig::load(root).unwrap();
    assert_eq!(c.excluded_paths, ["Archive", "Generated/Cache"]);
    assert_eq!(c.default_options.max_degree_of_parallelism, 1);
    assert_eq!(
        c.default_options.sync_mode(),
        mygitpuller_core::SyncMode::SafeFastForward
    );
    let cancel = Cancellation::new().unwrap();
    c.excluded_paths = vec!["Release".into()];
    c.save(&cancel).unwrap();
    let manifest = config::state_path(root, "rollback-exclusions-v1.json").unwrap();
    assert_eq!(
        config::read_json::<config::RollbackManifest>(&manifest)
            .unwrap()
            .unwrap()
            .excluded_paths,
        ["Archive", "Generated/Cache", "Release"]
    );
    let before = fs::read(&file).unwrap();
    fs::write(&manifest, b"{}").unwrap();
    c.excluded_paths.clear();
    assert!(c.save(&cancel).is_err());
    assert_eq!(fs::read(&file).unwrap(), before);
}
#[test]
fn rejects_reserved_paths_and_masks_credentials() {
    for s in [
        ".",
        "..",
        "../Outside",
        "D:/x",
        "\\\\server\\share",
        "AUX.log",
        "x/COM¹",
        "x:stream",
        "bad.",
        "bad ",
        "x/*",
    ] {
        assert!(path::relative(s).is_err(), "{s}")
    }
    let secret = "ghp_syntheticsecret";
    let text = format!("https://name:pw@host/repo?token={secret}\nAuthorization: Bearer xyz");
    let safe = redact(&text);
    for v in [secret, "name:pw", "Bearer xyz"] {
        assert!(!safe.contains(v))
    }
    let d = tempdir().unwrap();
    assert!(path::below(d.path(), Path::new("../other")).is_err());
}

#[test]
fn abandoned_windows_mutex_is_recovered_once_and_released() {
    use sha2::{Digest, Sha256};
    use std::{
        ffi::OsStr,
        os::windows::{
            ffi::OsStrExt,
            io::{AsRawHandle, FromRawHandle, OwnedHandle},
        },
    };
    use windows_sys::Win32::{
        Foundation::WAIT_OBJECT_0,
        System::Threading::{CreateMutexW, WaitForSingleObject},
    };
    let root = tempdir().unwrap();
    let id = dunce::canonicalize(root.path())
        .unwrap()
        .to_string_lossy()
        .to_uppercase();
    let prefix = "MyGitPuller_Abandoned_Test_";
    let name = format!("{prefix}{:X}", Sha256::digest(id.as_bytes()));
    let wide: Vec<_> = OsStr::new(&name).encode_wide().chain(Some(0)).collect();
    let raw = unsafe { CreateMutexW(std::ptr::null(), 0, wide.as_ptr()) };
    assert!(!raw.is_null());
    let retained = unsafe { OwnedHandle::from_raw_handle(raw) };
    let handle = retained.as_raw_handle() as usize;
    thread::spawn(move || {
        assert_eq!(
            unsafe { WaitForSingleObject(handle as _, 1000) },
            WAIT_OBJECT_0
        )
    })
    .join()
    .unwrap();
    let c = Cancellation::new().unwrap();
    let recovered = NamedMutex::acquire(prefix, root.path(), Duration::from_secs(1), &c).unwrap();
    assert!(recovered.abandoned);
    drop(recovered);
    assert!(
        !NamedMutex::acquire(prefix, &root.path().join("."), Duration::from_secs(1), &c)
            .unwrap()
            .abandoned
    );
}
