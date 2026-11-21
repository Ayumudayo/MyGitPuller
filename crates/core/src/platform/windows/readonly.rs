use super::wide;
use serde::Deserialize;
use std::{collections::BTreeSet, ffi::OsStr, path::Path};
use windows_sys::Win32::{Foundation::LocalFree, UI::Shell::CommandLineToArgvW};

const CONFIG: &[&str] = &[
    "diff.mnemonicPrefix=false",
    "diff.noprefix=false",
    "core.quotePath=false",
    "safe.bareRepository=explicit",
    "core.hooksPath=NUL",
    "core.fsmonitor=",
];
const DIFF: &[&str] = &[
    "diff",
    "--no-ext-diff",
    "--no-textconv",
    "--color=never",
    "--src-prefix=a/",
    "--dst-prefix=b/",
    "--no-index",
    "--raw",
    "--numstat",
    "-z",
    "--",
    "/dev/null",
    "-",
];

fn permitted(command: &str) -> bool {
    let Ok(text) = wide(OsStr::new(command)) else {
        return false;
    };
    let mut count = 0;
    // CommandLineToArgvW owns one LocalAlloc allocation for both pointers and strings.
    let argv = unsafe { CommandLineToArgvW(text.as_ptr(), &mut count) };
    if argv.is_null() {
        return false;
    }
    let mut args = Vec::new();
    for ptr in unsafe { std::slice::from_raw_parts(argv, count as usize) } {
        let mut len = 0;
        unsafe {
            while *ptr.add(len) != 0 {
                len += 1;
            }
            args.push(String::from_utf16_lossy(std::slice::from_raw_parts(
                *ptr, len,
            )));
        }
    }
    unsafe {
        LocalFree(argv.cast());
    }
    let Some((image, mut args)) = args.split_first() else {
        return false;
    };
    if !Path::new(image)
        .file_name()
        .and_then(OsStr::to_str)
        .is_some_and(|n| n.eq_ignore_ascii_case("git") || n.eq_ignore_ascii_case("git.exe"))
    {
        return false;
    }
    let mut seen = BTreeSet::new();
    while let [flag, value, tail @ ..] = args {
        if flag != "-c" {
            break;
        }
        if !CONFIG.contains(&value.as_str()) || !seen.insert(value) {
            return false;
        }
        args = tail;
    }
    args == DIFF
}

/// Called with the process identity handle held. Query only the identified git.exe.
pub(super) fn known_diff(
    pid: u32,
    handle: &std::os::windows::io::OwnedHandle,
) -> anyhow::Result<bool> {
    use std::os::windows::{ffi::OsStringExt, io::AsRawHandle};
    use windows_sys::Win32::System::Threading::QueryFullProcessImageNameW;
    let mut path = vec![0u16; 32768];
    let mut len = path.len() as u32;
    super::check(unsafe {
        QueryFullProcessImageNameW(handle.as_raw_handle(), 0, path.as_mut_ptr(), &mut len)
    })?;
    let image = dunce::canonicalize(std::ffi::OsString::from_wide(&path[..len as usize]))?;
    let git = crate::platform::GitExecutable::resolve()?;
    let mut trusted = vec![git.0.clone()];
    if let Some(base) = git
        .0
        .parent()
        .filter(|p| p.ends_with("cmd") || p.ends_with("bin"))
        .and_then(Path::parent)
    {
        trusted.extend(
            [
                "cmd/git.exe",
                "bin/git.exe",
                "mingw64/bin/git.exe",
                "mingw64/libexec/git-core/git.exe",
            ]
            .map(|p| base.join(p)),
        );
    }
    let same_path = |p: &Path| {
        dunce::canonicalize(p)
            .is_ok_and(|p| crate::path::identity(&p) == crate::path::identity(&image))
    };
    if !trusted.iter().any(|p| same_path(p)) {
        return Ok(false);
    }
    #[derive(Deserialize)]
    struct Row {
        #[serde(rename = "ExecutablePath")]
        executable: Option<std::path::PathBuf>,
        #[serde(rename = "CommandLine")]
        command: Option<String>,
    }
    let rows: Vec<Row> = wmi::WMIConnection::new()?.raw_query(format!(
        "SELECT CommandLine, ExecutablePath FROM Win32_Process WHERE ProcessId={pid} AND Name='git.exe'"
    ))?;
    Ok(
        matches!(rows.as_slice(), [row] if row.executable.as_deref().is_some_and(same_path) && row.command.as_deref().is_some_and(permitted)),
    )
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_exact_readonly_diff_is_eligible() {
        let tail = DIFF.join(" ");
        assert!(permitted(&format!(
            "\"C:\\Program Files\\Git\\cmd\\git.exe\" -c core.fsmonitor= {tail}"
        )));
        for command in [
            format!("git {tail} --output=x"),
            format!("git -c core.fsmonitor= -c core.fsmonitor= {tail}"),
            format!("git -C elsewhere {tail}"),
            format!("git-other.exe {tail}"),
        ] {
            assert!(!permitted(&command));
        }
    }
}
