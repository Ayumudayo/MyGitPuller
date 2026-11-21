#![cfg(windows)]
use mygitpuller_core::{
    SyncMode, config::LibraryConfig, inventory::Inventory, management, platform::Cancellation,
    report::Format, runner, sync::Selection,
};
use std::{
    fs,
    path::{Path, PathBuf},
    process::Command,
};
use tempfile::{TempDir, tempdir};
fn command(cwd: &Path, args: &[&str]) -> String {
    let o = Command::new("git")
        .current_dir(cwd)
        .args([
            "-c",
            "user.email=fixture@example.invalid",
            "-c",
            "user.name=Fixture",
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
        "{args:?}: {}",
        String::from_utf8_lossy(&o.stderr)
    );
    String::from_utf8(o.stdout).unwrap().trim().into()
}
struct Fixture {
    _temp: TempDir,
    root: PathBuf,
    seed: PathBuf,
    repo: PathBuf,
    origin: PathBuf,
    cancel: Cancellation,
}
impl Fixture {
    fn new() -> Self {
        let temp = tempdir().unwrap();
        let d = temp.path();
        let root = d.join("bin");
        fs::create_dir(&root).unwrap();
        let origin = d.join("upstream.git");
        command(
            d,
            &["init", "--bare", "-b", "main", origin.to_str().unwrap()],
        );
        let seed = d.join("source");
        command(d, &["init", "-b", "main", seed.to_str().unwrap()]);
        fs::write(seed.join("tracked"), "baseline").unwrap();
        command(&seed, &["add", "tracked"]);
        command(&seed, &["commit", "-m", "initial"]);
        command(
            &seed,
            &["remote", "add", "origin", origin.to_str().unwrap()],
        );
        command(&seed, &["push", "origin", "main"]);
        let cancel = Cancellation::new().unwrap();
        let repo = management::clone_repo(
            &root,
            origin.to_str().unwrap(),
            "group",
            Some("checkout"),
            &cancel,
        )
        .unwrap();
        Self {
            _temp: temp,
            root,
            seed,
            repo,
            origin,
            cancel,
        }
    }
    fn run(&self, mode: SyncMode, clean: bool, dry: bool) -> mygitpuller_core::report::Report {
        runner::run(
            &self.root,
            &Selection::default(),
            dry,
            Format::Both,
            &self.cancel,
            |c| {
                c.default_options.mode = Some(mode);
                c.default_options.clean_untracked = clean;
                Ok(())
            },
            |_| {},
        )
        .unwrap()
    }
    fn advance(&self) {
        fs::write(self.seed.join("tracked"), "updated").unwrap();
        command(&self.seed, &["commit", "-am", "changed"]);
        command(&self.seed, &["push", "origin", "main"]);
    }
}
#[test]
fn dry_run_and_fetch_only_preserve_head_index_and_worktree() {
    let f = Fixture::new();
    let head = command(&f.repo, &["rev-parse", "HEAD"]);
    f.advance();
    fs::write(f.repo.join("tracked"), "staged").unwrap();
    command(&f.repo, &["add", "tracked"]);
    fs::write(f.repo.join("tracked"), "unstaged").unwrap();
    fs::write(f.repo.join("keep"), "mine").unwrap();
    let before = command(&f.repo, &["status", "--porcelain=v1"]);
    let remote = command(&f.repo, &["rev-parse", "origin/main"]);
    let preview = f.run(SyncMode::ForceMirror, true, true);
    assert!(preview.dry_run);
    assert!(preview.results[0].operations.is_empty());
    assert!(!f.root.join(".mygitpuller/run-state.json").exists());
    assert_eq!(command(&f.repo, &["rev-parse", "origin/main"]), remote);
    let fetch = f.run(SyncMode::FetchOnly, true, false);
    assert_eq!(fetch.results[0].error, None);
    assert_eq!(fetch.results[0].commits.len(), 1);
    assert_eq!(command(&f.repo, &["rev-parse", "HEAD"]), head);
    assert_eq!(command(&f.repo, &["status", "--porcelain=v1"]), before);
    assert_eq!(
        fs::read_to_string(f.repo.join("tracked")).unwrap(),
        "unstaged"
    );
    assert!(
        fetch.results[0]
            .operations
            .iter()
            .all(|x| !x.category.starts_with("submodule")
                && x.category != "worktree"
                && x.category != "branch-update")
    );
}
#[test]
fn mirror_reconciles_ref_directory_conflicts_and_default_branch_rename() {
    let f = Fixture::new();
    command(&f.seed, &["branch", "topic"]);
    command(&f.seed, &["push", "origin", "topic"]);
    assert_eq!(
        f.run(SyncMode::ForceMirror, true, false).results[0].error,
        None
    );
    command(&f.seed, &["push", "origin", ":topic"]);
    command(&f.seed, &["branch", "-D", "topic"]);
    command(&f.seed, &["branch", "topic/sub"]);
    command(&f.seed, &["push", "origin", "topic/sub"]);
    command(&f.seed, &["branch", "-m", "main", "trunk"]);
    command(&f.seed, &["push", "origin", "trunk"]);
    command(&f.origin, &["symbolic-ref", "HEAD", "refs/heads/trunk"]);
    command(&f.seed, &["push", "origin", ":main"]);
    let r = f.run(SyncMode::ForceMirror, true, false);
    assert_eq!(r.results[0].error, None);
    assert_eq!(
        command(&f.repo, &["symbolic-ref", "--short", "HEAD"]),
        "trunk"
    );
    assert_eq!(
        command(&f.repo, &["rev-parse", "topic/sub@{u}"]),
        command(&f.repo, &["rev-parse", "origin/topic/sub"])
    );
}
#[test]
fn safe_ff_and_no_clean_preserve_local_work() {
    let f = Fixture::new();
    command(&f.repo, &["branch", "local-only"]);
    fs::write(f.repo.join("extra"), "local").unwrap();
    f.advance();
    let safe = f.run(SyncMode::SafeFastForward, true, false);
    assert_eq!(safe.results[0].error, None);
    assert!(f.repo.join("extra").is_file());
    assert!(command(&f.repo, &["branch", "--list", "local-only"]).contains("local-only"));
    let force = f.run(SyncMode::ForceMirror, false, false);
    assert_eq!(force.results[0].error, None);
    assert!(f.repo.join("extra").is_file());
    assert!(command(&f.repo, &["branch", "--list", "local-only"]).is_empty());
}
#[test]
fn invalid_manifest_stops_before_git_and_archive() {
    let f = Fixture::new();
    let mut c = LibraryConfig::load(&f.root).unwrap();
    c.excluded_paths.push("excluded".into());
    c.save(&f.cancel).unwrap();
    fs::write(
        f.root.join(".mygitpuller/rollback-exclusions-v1.json"),
        b"{",
    )
    .unwrap();
    fs::write(f.root.join(".git_repo_cache.json"), b"old").unwrap();
    fs::write(f.repo.join("precious"), "file").unwrap();
    let result = runner::run(
        &f.root,
        &Selection::default(),
        false,
        Format::Markdown,
        &f.cancel,
        |_| Ok(()),
        |_| {},
    );
    assert!(result.is_err());
    assert!(f.repo.join("precious").is_file());
    assert!(f.root.join(".git_repo_cache.json").is_file());
}
#[test]
fn management_round_trip_checks_destinations_and_purges_readonly_files() {
    let f = Fixture::new();
    assert!(management::clone_repo(&f.root, "-bad", "", Some("other"), &f.cancel).is_err());
    let archive = management::remove(&f.root, "checkout", &f.cancel).unwrap();
    assert!(archive.exists());
    assert!(!f.repo.exists());
    assert!(
        Inventory::scan(&f.root, &[], true, &f.cancel)
            .unwrap()
            .repos
            .is_empty()
    );
    let dest =
        management::restore(&f.root, "checkout", Some("moved"), Some("other"), &f.cancel).unwrap();
    assert_eq!(dest, f.root.join("moved/other"));
    let archive = management::remove(&f.root, "other", &f.cancel).unwrap();
    let file = archive.join("tracked");
    let mut p = fs::metadata(&file).unwrap().permissions();
    p.set_readonly(true);
    fs::set_permissions(&file, p).unwrap();
    management::purge(&f.root, "other", &f.cancel).unwrap();
    assert!(!archive.exists());
    assert!(
        LibraryConfig::load(&f.root)
            .unwrap()
            .removed_repositories
            .is_empty()
    )
}

#[test]
fn force_mirror_repairs_all_legacy_worktree_states() {
    for state in [
        "clean",
        "dirty",
        "staged",
        "conflicted",
        "ignored",
        "obstruct-file",
        "obstruct-dir",
        "wrong-branch",
        "detached",
        "missing",
        "diverged",
    ] {
        let f = Fixture::new();
        let tracked = f.repo.join("tracked");
        match state {
            "dirty" => fs::write(&tracked, "dirty").unwrap(),
            "staged" => {
                fs::write(&tracked, "index").unwrap();
                command(&f.repo, &["add", "tracked"]);
            }
            "conflicted" => {
                command(&f.repo, &["checkout", "-b", "topic"]);
                fs::write(&tracked, "theirs").unwrap();
                command(&f.repo, &["commit", "-am", "topic"]);
                command(&f.repo, &["checkout", "main"]);
                fs::write(&tracked, "ours").unwrap();
                command(&f.repo, &["commit", "-am", "local"]);
                let out = Command::new("git")
                    .current_dir(&f.repo)
                    .args([
                        "-c",
                        "user.name=Fixture",
                        "-c",
                        "user.email=a@example.invalid",
                        "merge",
                        "topic",
                    ])
                    .output()
                    .unwrap();
                assert!(!out.status.success());
                assert!(!command(&f.repo, &["ls-files", "-u"]).is_empty());
            }
            "ignored" => {
                fs::write(f.repo.join(".git/info/exclude"), "ignore-me\n").unwrap();
                fs::write(f.repo.join("ignore-me"), "ignored").unwrap();
                fs::write(f.repo.join("untracked"), "extra").unwrap();
            }
            "obstruct-file" | "obstruct-dir" => {
                if state == "obstruct-file" {
                    fs::create_dir(f.seed.join("incoming")).unwrap();
                    fs::write(f.seed.join("incoming/file"), "new").unwrap();
                    fs::write(f.repo.join("incoming"), "collision").unwrap();
                } else {
                    fs::write(f.seed.join("incoming"), "new").unwrap();
                    fs::create_dir(f.repo.join("incoming")).unwrap();
                    fs::write(f.repo.join("incoming/child"), "collision").unwrap();
                }
                command(&f.seed, &["add", "incoming"]);
                command(&f.seed, &["commit", "-m", "obstruction"]);
                command(&f.seed, &["push", "origin", "main"]);
            }
            "wrong-branch" => {
                command(&f.repo, &["checkout", "-b", "local"]);
            }
            "detached" => {
                command(&f.repo, &["checkout", "--detach"]);
            }
            "missing" => {
                command(&f.repo, &["branch", "-m", "renamed"]);
            }
            "diverged" => {
                fs::write(&tracked, "mine").unwrap();
                command(&f.repo, &["commit", "-am", "local"]);
                f.advance();
            }
            "clean" => (),
            _ => unreachable!(),
        }
        let out = f.run(SyncMode::ForceMirror, true, false);
        assert_eq!(out.results[0].error, None, "{state}");
        assert_eq!(
            command(&f.repo, &["symbolic-ref", "--short", "HEAD"]),
            "main",
            "{state}"
        );
        assert_eq!(
            command(&f.repo, &["rev-parse", "HEAD"]),
            command(&f.origin, &["rev-parse", "main"]),
            "{state}"
        );
        assert!(
            command(&f.repo, &["status", "--porcelain", "--ignored"]).is_empty(),
            "{state}"
        );
        let work: Vec<_> = out.results[0]
            .operations
            .iter()
            .filter(|o| o.category == "worktree")
            .map(|o| o.command.as_str())
            .collect();
        assert!(
            matches!(work.as_slice(),["git clean -fdx",checkout,reset,"git clean -fdx"] if checkout.starts_with("git checkout -f -B") && reset.starts_with("git reset --hard")),
            "{state}: {work:?}"
        );
    }
}

#[test]
fn invalid_default_target_precedes_cleanup_and_lock_messages_are_admin_scoped() {
    let f = Fixture::new();
    command(
        &f.repo,
        &[
            "symbolic-ref",
            "refs/remotes/origin/HEAD",
            "refs/remotes/origin/missing",
        ],
    );
    command(&f.origin, &["symbolic-ref", "HEAD", "refs/heads/missing"]);
    fs::write(f.repo.join("keep-until-valid"), "precious").unwrap();
    let out = f.run(SyncMode::ForceMirror, true, false);
    assert!(out.results[0].error.is_some());
    assert!(f.repo.join("keep-until-valid").exists());
    use mygitpuller_core::locks::reported_lock;
    assert!(
        reported_lock(
            "fatal: Unable to create 'Cargo.lock': File exists.",
            &f.repo
        )
        .is_none()
    );
    let lock = f.repo.join(".git/objects/info/pack.lock");
    assert!(
        reported_lock(
            &format!("fatal: Unable to create '{}': File exists.", lock.display()),
            &f.repo
        )
        .is_some()
    );
}

#[test]
fn new_remote_tips_share_one_log_and_keep_branch_order() {
    let f = Fixture::new();
    command(&f.seed, &["branch", "a-first"]);
    f.advance();
    command(&f.seed, &["branch", "z-last"]);
    command(&f.seed, &["push", "origin", "a-first", "z-last"]);
    let r = f.run(SyncMode::FetchOnly, false, false);
    let result = &r.results[0];
    assert_eq!(result.error, None);
    assert_eq!(result.commits.len(), 2);
    assert!(result.commits[0].contains("initial"));
    assert!(result.commits[1].contains("changed"));
    assert_eq!(
        result
            .operations
            .iter()
            .filter(|o| o.command.contains("--no-walk=unsorted"))
            .count(),
        1
    );
}

#[test]
fn inspect_covers_common_worktree_and_module_locks_without_following_junctions() {
    use mygitpuller_core::{locks, platform::LockOutcome};
    use std::{collections::BTreeSet, os::windows::process::CommandExt, time::Duration};
    let f = Fixture::new();
    let linked = f.root.join("linked");
    command(
        &f.repo,
        &["worktree", "add", "--detach", linked.to_str().unwrap()],
    );
    let repo = gix::open(&linked).unwrap();
    let admin = dunce::canonicalize(repo.git_dir()).unwrap();
    let common = dunce::canonicalize(repo.common_dir()).unwrap();
    let locks = [
        admin.join("index.lock"),
        common.join("objects/info/packs.lock"),
        common.join("reftable/tables.list.lock"),
        common.join("modules/group/child/refs/heads/topic.lock"),
    ];
    fs::create_dir_all(common.join("modules/group/child")).unwrap();
    fs::write(
        common.join("modules/group/child/HEAD"),
        b"ref: refs/heads/main\n",
    )
    .unwrap();
    for file in &locks {
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(file, b"test").unwrap();
    }
    let outside = f._temp.path().join("outside");
    fs::create_dir(&outside).unwrap();
    let precious = outside.join("retain.lock");
    fs::write(&precious, b"retain").unwrap();
    let junction = common.join("refs/fixture-junction");
    let powershell = PathBuf::from(std::env::var_os("SystemRoot").unwrap())
        .join("System32/WindowsPowerShell/v1.0/powershell.exe");
    let result=Command::new(powershell).env("MGP_TEST_JUNCTION",&junction).env("MGP_TEST_TARGET",&outside)
        .args(["-NoProfile","-NonInteractive","-Command","$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:MGP_TEST_JUNCTION -Target $env:MGP_TEST_TARGET | Out-Null"])
        .creation_flags(0x08000000).output().unwrap();
    assert!(
        result.status.success(),
        "{}",
        String::from_utf8_lossy(&result.stderr)
    );
    let events = locks::inspect(&repo, Duration::ZERO, false, &f.cancel).unwrap();
    let found: BTreeSet<_> = events
        .iter()
        .filter(|e| e.outcome == LockOutcome::Candidate)
        .map(|e| e.path.clone())
        .collect();
    assert_eq!(found, locks.into());
    assert!(
        events
            .iter()
            .any(|e| e.path == junction && e.outcome == LockOutcome::RetainedUnknownOwner)
    );
    assert_eq!(fs::read(&precious).unwrap(), b"retain");
    fs::remove_dir(&junction).unwrap();
}

#[test]
fn scan_reads_index_worktree_and_divergent_upstream_without_network() {
    let f = Fixture::new();
    let snapshot = || {
        Inventory::scan(&f.root, &[], true, &f.cancel)
            .unwrap()
            .repos
            .remove(0)
    };
    let initial = snapshot();
    assert_eq!(initial.dirty, Some(false));
    assert_eq!(initial.ahead, Some(0));
    assert_eq!(initial.behind, Some(0));
    fs::write(f.repo.join("untracked"), "mine").unwrap();
    assert_eq!(snapshot().dirty, Some(true));
    command(&f.repo, &["add", "untracked"]);
    assert_eq!(snapshot().dirty, Some(true));
    command(&f.repo, &["commit", "-m", "local"]);
    f.advance();
    command(&f.repo, &["fetch", "origin"]);
    let divergent = snapshot();
    assert_eq!(divergent.dirty, Some(false));
    assert_eq!((divergent.ahead, divergent.behind), (Some(1), Some(1)));
    assert_eq!(divergent.upstream.as_deref(), Some("origin/main"));
    assert_eq!(
        divergent.head.as_deref(),
        Some(&command(&f.repo, &["rev-parse", "HEAD"])[..7])
    );
}

#[test]
fn purge_preserves_a_recoverable_record_while_windows_holds_the_archive() {
    use std::{fs::OpenOptions, os::windows::fs::OpenOptionsExt};
    let f = Fixture::new();
    let archive = management::remove(&f.root, "checkout", &f.cancel).unwrap();
    let held = OpenOptions::new()
        .read(true)
        .share_mode(0)
        .open(archive.join("tracked"))
        .unwrap();
    assert!(management::purge(&f.root, "checkout", &f.cancel).is_err());
    assert_eq!(
        LibraryConfig::load(&f.root)
            .unwrap()
            .removed_repositories
            .len(),
        1
    );
    drop(held);
    management::purge(&f.root, "checkout", &f.cancel).unwrap();
    assert!(
        LibraryConfig::load(&f.root)
            .unwrap()
            .removed_repositories
            .is_empty()
    );
}
