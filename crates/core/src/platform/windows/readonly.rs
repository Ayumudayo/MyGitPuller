use super::wide;
use serde::Deserialize;
use std::{
    collections::BTreeSet,
    ffi::OsStr,
    path::{Path, PathBuf},
};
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
    if count <= 0 {
        unsafe {
            LocalFree(argv.cast());
        }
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

pub(crate) fn git_install_root(git_exe: &Path) -> Option<PathBuf> {
    let parent = git_exe.parent()?;
    let leaf = parent.file_name().and_then(OsStr::to_str)?;
    if leaf.eq_ignore_ascii_case("cmd") {
        return parent.parent().map(Path::to_path_buf);
    }
    if leaf.eq_ignore_ascii_case("bin") {
        let up = parent.parent()?;
        if up
            .file_name()
            .and_then(OsStr::to_str)
            .is_some_and(|n| n.eq_ignore_ascii_case("mingw64") || n.eq_ignore_ascii_case("usr"))
        {
            return up.parent().map(Path::to_path_buf);
        }
        return Some(up.to_path_buf());
    }
    None
}

fn git_version_resource(image: &Path) -> anyhow::Result<bool> {
    use windows_sys::Win32::Storage::FileSystem::{
        GetFileVersionInfoSizeW, GetFileVersionInfoW, VerQueryValueW,
    };
    let path = wide(image.as_os_str())?;
    let mut ignored = 0;
    let bytes = unsafe { GetFileVersionInfoSizeW(path.as_ptr(), &mut ignored) };
    if bytes == 0 {
        return Ok(false);
    }
    let mut data = vec![0u32; (bytes as usize).div_ceil(4)];
    super::check(unsafe {
        GetFileVersionInfoW(path.as_ptr(), 0, bytes, data.as_mut_ptr().cast())
    })?;
    let query = |name: &str| -> Option<(*const u16, u32)> {
        let key = wide(OsStr::new(name)).ok()?;
        let mut result = std::ptr::null_mut();
        let mut len = 0;
        let ok =
            unsafe { VerQueryValueW(data.as_ptr().cast(), key.as_ptr(), &mut result, &mut len) };
        (ok != 0 && !result.is_null() && len > 0).then_some((result.cast(), len))
    };
    let Some((languages, length)) = query(r"\VarFileInfo\Translation") else {
        return Ok(false);
    };
    // Translation entries are pairs of a language id and a code page (both WORD).
    for language in
        unsafe { std::slice::from_raw_parts(languages, length as usize / 2) }.chunks_exact(2)
    {
        let matches = [
            ("ProductName", "Git"),
            ("FileDescription", "Git for Windows"),
            ("CompanyName", "The Git Development Community"),
        ]
        .iter()
        .all(|(key, expected)| {
            let name = format!(
                r"\StringFileInfo\{:04x}{:04x}\{key}",
                language[0], language[1]
            );
            query(&name).is_some_and(|(s, len)| {
                let value = unsafe { std::slice::from_raw_parts(s, len as usize) };
                String::from_utf16_lossy(value).trim_end_matches('\0') == *expected
            })
        });
        if matches {
            return Ok(true);
        }
    }
    Ok(false)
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
    let mut trusted = vec![git.path().to_path_buf()];
    if let Some(base) = git_install_root(git.path()) {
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
    if !trusted.iter().any(|p| same_path(p)) || !git_version_resource(&image)? {
        return Ok(false);
    }
    #[derive(Deserialize)]
    struct Row {
        #[serde(rename = "ExecutablePath")]
        executable: Option<PathBuf>,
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

    #[test]
    fn resolves_git_install_root_across_cmd_bin_and_mingw64() {
        assert_eq!(
            git_install_root(Path::new(r"C:\Program Files\Git\CMD\git.exe")),
            Some(PathBuf::from(r"C:\Program Files\Git"))
        );
        assert_eq!(
            git_install_root(Path::new(r"C:\Program Files\Git\bin\git.exe")),
            Some(PathBuf::from(r"C:\Program Files\Git"))
        );
        assert_eq!(
            git_install_root(Path::new(r"C:\Program Files\Git\mingw64\BIN\git.exe")),
            Some(PathBuf::from(r"C:\Program Files\Git"))
        );
    }
}
