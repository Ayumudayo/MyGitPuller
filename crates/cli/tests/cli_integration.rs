use std::{fs, path::Path, process::Command};
use tempfile::tempdir;

fn cli_exe() -> &'static str {
    env!("CARGO_BIN_EXE_GitPuller")
}

fn git(cwd: &Path, args: &[&str]) -> String {
    let o = Command::new("git")
        .current_dir(cwd)
        .args([
            "-c",
            "user.email=test@example.invalid",
            "-c",
            "user.name=Test",
            "-c",
            "core.hooksPath=NUL",
            "-c",
            "commit.gpgSign=false",
        ])
        .args(args)
        .output()
        .unwrap();
    assert!(
        o.status.success(),
        "git {args:?} failed: {}",
        String::from_utf8_lossy(&o.stderr)
    );
    String::from_utf8_lossy(&o.stdout).trim().into()
}

#[test]
fn remove_requires_full_path_for_duplicate_names_even_from_category_directory() {
    let d = tempdir().unwrap();
    let root = d.path().join("library");
    let cat = root.join("category");
    fs::create_dir_all(&cat).unwrap();
    git(&root, &["init", "one"]);
    git(&cat, &["init", "one"]);
    let remove = |selector: &str| {
        Command::new(cli_exe())
            .current_dir(&cat)
            .env("LOCALAPPDATA", d.path().join("appdata"))
            .args([
                "--lang",
                "en",
                "--root",
                root.to_str().unwrap(),
                "remove",
                selector,
            ])
            .output()
            .unwrap()
    };
    let ambiguous = remove("one");
    assert!(!ambiguous.status.success());
    assert!(String::from_utf8_lossy(&ambiguous.stderr).contains("found 2"));
    assert!(cat.join("one/.git").is_dir());
    assert!(root.join("one/.git").is_dir());
    assert!(remove(cat.join("one").to_str().unwrap()).status.success());
    assert!(root.join(".mygitpuller/removed/category/one/.git").is_dir());
    assert!(root.join("one/.git").is_dir());
}

#[test]
fn unknown_flags_and_pre_subcommand_sync_flags_exit_2_even_without_root() {
    let bad_flag = Command::new(cli_exe())
        .arg("--definitely-unknown-flag")
        .output()
        .unwrap();
    assert_eq!(bad_flag.status.code(), Some(2));

    let conflict = Command::new(cli_exe())
        .args(["-w", "4", "scan"])
        .output()
        .unwrap();
    assert_eq!(conflict.status.code(), Some(2));
}

#[test]
fn cli_exclude_does_not_persist_rollback_manifest_and_updates_print_repo_headers() {
    let d = tempdir().unwrap();
    let root = d.path().join("library");
    fs::create_dir(&root).unwrap();
    let remote = d.path().join("remote.git");
    git(
        d.path(),
        &["init", "--bare", "-b", "main", remote.to_str().unwrap()],
    );
    let seed = d.path().join("seed");
    git(d.path(), &["init", "-b", "main", seed.to_str().unwrap()]);
    fs::write(seed.join("a.txt"), "v1").unwrap();
    git(&seed, &["add", "a.txt"]);
    git(&seed, &["commit", "-m", "init commit"]);
    git(
        &seed,
        &["remote", "add", "origin", remote.to_str().unwrap()],
    );
    git(&seed, &["push", "origin", "main"]);

    // Clone one repository and an excluded folder.
    let add = Command::new(cli_exe())
        .env("LOCALAPPDATA", d.path().join("missing-appdata"))
        .args([
            "--root",
            root.to_str().unwrap(),
            "--lang",
            "en",
            "add",
            remote.to_str().unwrap(),
            "--name",
            "alpha",
        ])
        .output()
        .unwrap();
    assert!(
        add.status.success(),
        "{}",
        String::from_utf8_lossy(&add.stderr)
    );

    // Advance remote by 1 commit.
    fs::write(seed.join("a.txt"), "v2").unwrap();
    git(&seed, &["commit", "-am", "second commit"]);
    git(&seed, &["push", "origin", "main"]);

    // Run sync without LOCALAPPDATA and without --lang, plus --exclude scratch.
    let sync = Command::new(cli_exe())
        .env_remove("LOCALAPPDATA")
        .env("MYGITPULLER_LANG", "en")
        .args([
            "--root",
            root.to_str().unwrap(),
            "sync",
            "--exclude",
            "scratch",
            "--report",
            "none",
        ])
        .output()
        .unwrap();
    assert!(
        sync.status.success(),
        "{}",
        String::from_utf8_lossy(&sync.stderr)
    );
    let stdout = String::from_utf8_lossy(&sync.stdout);
    assert!(
        stdout.contains("Found 1 repository."),
        "stdout was:\n{stdout}"
    );
    assert!(stdout.contains("alpha\n"), "missing repo header:\n{stdout}");
    assert!(
        stdout.contains("second commit"),
        "missing commit:\n{stdout}"
    );
    assert!(
        stdout.contains("Summary: total 1"),
        "missing summary:\n{stdout}"
    );

    // Rollback manifest must NOT exist or contain transient --exclude "scratch".
    let manifest = root.join(".mygitpuller/rollback-exclusions-v1.json");
    assert!(
        !manifest.exists(),
        "transient --exclude polluted rollback manifest"
    );

    // Verify doctor succeeds and prints localized no-locks message.
    let doctor = Command::new(cli_exe())
        .env("LOCALAPPDATA", d.path().join("appdata"))
        .env("MYGITPULLER_LANG", "en")
        .args([
            "--root",
            root.to_str().unwrap(),
            "doctor",
            "--repo",
            "alpha",
        ])
        .output()
        .unwrap();
    assert!(doctor.status.success());
    let doc_out = String::from_utf8_lossy(&doctor.stdout);
    assert!(doc_out.contains("No lock files found."));

    // Verify scan --json succeeds.
    let scan = Command::new(cli_exe())
        .env("LOCALAPPDATA", d.path().join("appdata"))
        .args(["--root", root.to_str().unwrap(), "scan", "--json"])
        .output()
        .unwrap();
    assert!(scan.status.success());
    let parsed: serde_json::Value = serde_json::from_slice(&scan.stdout).unwrap();
    assert_eq!(parsed.as_array().unwrap().len(), 1);
}
