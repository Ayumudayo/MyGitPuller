#![cfg(windows)]

use mygitpuller_core::{
    SyncMode,
    config::{LibraryConfig, RepositoryRecord},
    inventory::Inventory,
    locks, management,
    platform::{Cancellation, GitExecutable, LockOutcome},
    redact::{browser_url, https_fallback_url, redact},
    report::{self, Format, Report},
    runner,
    sync::{Diagnostic, RepoResult, Selection, sync_one},
};
use serde_json::json;
use std::{
    collections::BTreeMap,
    fs,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::Command,
    sync::RwLock,
    time::Duration,
};
use tempfile::tempdir;

/// Prevents external fixture `git.exe` invocations in sibling test threads from
/// colliding with live OS-wide `git_present` checks inside lock recovery tests.
static GIT_TEST_LOCK: RwLock<()> = RwLock::new(());

fn git_in(cwd: &Path, args: &[&str]) -> String {
    let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
    git_in_unlocked(cwd, args)
}

fn git_in_unlocked(cwd: &Path, args: &[&str]) -> String {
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
        "git {args:?} in {} failed: {}",
        cwd.display(),
        String::from_utf8_lossy(&o.stderr)
    );
    String::from_utf8(o.stdout).unwrap().trim().into()
}

fn make_junction(link: &Path, target: &Path) {
    let powershell = PathBuf::from(std::env::var_os("SystemRoot").unwrap())
        .join("System32/WindowsPowerShell/v1.0/powershell.exe");
    let out = Command::new(powershell)
        .env("MGP_TEST_JUNCTION", link)
        .env("MGP_TEST_TARGET", target)
        .args([
            "-NoProfile",
            "-NonInteractive",
            "-Command",
            "$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:MGP_TEST_JUNCTION -Target $env:MGP_TEST_TARGET | Out-Null",
        ])
        .creation_flags(0x08000000)
        .output()
        .unwrap();
    assert!(
        out.status.success(),
        "New-Item junction failed: {}",
        String::from_utf8_lossy(&out.stderr)
    );
}

#[test]
fn submodule_workflows_and_fetch_only_and_safe_ff() {
    if std::env::var_os("MGP_SUBMODULE_CHILD").is_none() {
        let home = tempdir().unwrap();
        fs::write(
            home.path().join(".gitconfig"),
            "[protocol \"file\"]\n\tallow = always\n",
        )
        .unwrap();
        let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
        let out = Command::new(std::env::current_exe().unwrap())
            .env("MGP_SUBMODULE_CHILD", "1")
            .env("HOME", home.path())
            .env("USERPROFILE", home.path())
            .args([
                "--exact",
                "submodule_workflows_and_fetch_only_and_safe_ff",
                "--nocapture",
            ])
            .output()
            .unwrap();
        assert!(
            out.status.success(),
            "submodule child failed:\nstdout:\n{}\nstderr:\n{}",
            String::from_utf8_lossy(&out.stdout),
            String::from_utf8_lossy(&out.stderr)
        );
        return;
    }

    let d = tempdir().unwrap();
    let root = d.path().join("lib");
    fs::create_dir(&root).unwrap();

    let sub_bare = d.path().join("sub.git");
    git_in_unlocked(
        d.path(),
        &["init", "--bare", "-b", "main", sub_bare.to_str().unwrap()],
    );
    let sub_seed = d.path().join("sub_seed");
    git_in_unlocked(
        d.path(),
        &["init", "-b", "main", sub_seed.to_str().unwrap()],
    );
    fs::write(sub_seed.join("sub.txt"), "v1").unwrap();
    git_in_unlocked(&sub_seed, &["add", "sub.txt"]);
    git_in_unlocked(&sub_seed, &["commit", "-m", "sub v1"]);
    git_in_unlocked(
        &sub_seed,
        &["remote", "add", "origin", sub_bare.to_str().unwrap()],
    );
    git_in_unlocked(&sub_seed, &["push", "origin", "main"]);

    let parent_bare = d.path().join("parent.git");
    git_in_unlocked(
        d.path(),
        &[
            "init",
            "--bare",
            "-b",
            "main",
            parent_bare.to_str().unwrap(),
        ],
    );
    let parent_seed = d.path().join("parent_seed");
    git_in_unlocked(
        d.path(),
        &["init", "-b", "main", parent_seed.to_str().unwrap()],
    );
    fs::write(parent_seed.join("root.txt"), "r1").unwrap();
    git_in_unlocked(&parent_seed, &["add", "root.txt"]);
    git_in_unlocked(&parent_seed, &["commit", "-m", "parent init"]);
    git_in_unlocked(
        &parent_seed,
        &[
            "-c",
            "protocol.file.allow=always",
            "submodule",
            "add",
            sub_bare.to_str().unwrap(),
            "deps/sub mod",
        ],
    );
    git_in_unlocked(&parent_seed, &["commit", "-m", "add submodule"]);
    git_in_unlocked(
        &parent_seed,
        &["remote", "add", "origin", parent_bare.to_str().unwrap()],
    );
    git_in_unlocked(&parent_seed, &["push", "origin", "main"]);

    let cancel = Cancellation::new().unwrap();
    let checkout = management::clone_repo(
        &root,
        parent_bare.to_str().unwrap(),
        "",
        Some("parent"),
        &cancel,
    )
    .unwrap();

    // First verify init_missing_submodules = false warns on uninitialized submodule.
    let warn_report = runner::run(
        &root,
        &Selection::default(),
        false,
        Format::None,
        &cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            c.default_options.init_missing_submodules = false;
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    assert_eq!(warn_report.results[0].error, None);
    assert!(
        warn_report.results[0]
            .messages
            .iter()
            .any(|m| m.contains("uninitialized submodule"))
    );

    // FetchOnly leaves submodule uninitialized and untouched.
    let fetch_report = runner::run(
        &root,
        &Selection::default(),
        false,
        Format::None,
        &cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::FetchOnly);
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    assert_eq!(fetch_report.results[0].error, None);
    assert!(!checkout.join("deps/sub mod/sub.txt").exists());
    assert!(
        fetch_report.results[0]
            .operations
            .iter()
            .all(|o| !o.category.starts_with("submodule"))
    );

    // ForceMirror with init_missing_submodules = true initializes and checks out submodule.
    let mirror_report = runner::run(
        &root,
        &Selection::default(),
        false,
        Format::None,
        &cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            c.default_options.init_missing_submodules = true;
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    assert_eq!(mirror_report.results[0].error, None);
    assert_eq!(
        fs::read_to_string(checkout.join("deps/sub mod/sub.txt")).unwrap(),
        "v1"
    );

    // Advance submodule upstream and parent gitlink, then add an untracked local note inside submodule.
    fs::write(sub_seed.join("sub.txt"), "v2").unwrap();
    git_in_unlocked(&sub_seed, &["commit", "-am", "sub v2"]);
    git_in_unlocked(&sub_seed, &["push", "origin", "main"]);
    git_in_unlocked(&parent_seed.join("deps/sub mod"), &["pull"]);
    git_in_unlocked(&parent_seed, &["add", "deps/sub mod"]);
    git_in_unlocked(&parent_seed, &["commit", "-m", "bump submodule"]);
    git_in_unlocked(&parent_seed, &["push", "origin", "main"]);

    let local_note = checkout.join("deps/sub mod/local-keep.txt");
    fs::write(&local_note, "keep me").unwrap();

    // SafeFastForward updates non-destructively without passing --force or clean -fdx.
    let ff_report = runner::run(
        &root,
        &Selection::default(),
        false,
        Format::None,
        &cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::SafeFastForward);
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    assert_eq!(ff_report.results[0].error, None);
    assert_eq!(
        fs::read_to_string(checkout.join("deps/sub mod/sub.txt")).unwrap(),
        "v2"
    );
    assert_eq!(fs::read_to_string(&local_note).unwrap(), "keep me");
    let sub_update_op = ff_report.results[0]
        .operations
        .iter()
        .find(|o| o.category == "submodule-update")
        .unwrap();
    assert!(!sub_update_op.command.contains("--force"));

    // Even a forced recursive submodule checkout must respect --no-clean.
    fs::write(sub_seed.join("incoming"), "remote").unwrap();
    git_in_unlocked(&sub_seed, &["add", "incoming"]);
    git_in_unlocked(&sub_seed, &["commit", "-m", "track incoming"]);
    git_in_unlocked(&sub_seed, &["push", "origin", "main"]);
    git_in_unlocked(&parent_seed.join("deps/sub mod"), &["pull"]);
    git_in_unlocked(&parent_seed, &["commit", "-am", "bump gitlink again"]);
    git_in_unlocked(&parent_seed, &["push", "origin", "main"]);
    let sub = checkout.join("deps/sub mod");
    // Adding a second remote on a detached submodule leaves `remote_default_name` unset;
    // `protect_untracked` must fall back to `origin` rather than failing remote resolution.
    git_in_unlocked(
        &sub,
        &["remote", "add", "mirror", sub_bare.to_str().unwrap()],
    );
    fs::write(sub.join("incoming"), "local draft").unwrap();
    let prior_head = git_in_unlocked(&checkout, &["rev-parse", "HEAD"]);
    let run = runner::run(
        &root,
        &Selection::default(),
        false,
        Format::None,
        &cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            c.default_options.clean_untracked = false;
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    assert!(
        run.results[0]
            .error
            .as_deref()
            .unwrap()
            .contains("incoming")
    );
    assert_eq!(
        git_in_unlocked(&checkout, &["rev-parse", "HEAD"]),
        prior_head
    );
    assert_eq!(
        fs::read_to_string(sub.join("incoming")).unwrap(),
        "local draft"
    );

    // Once the pinned commit is already present in the submodule, ForceMirror preserves that exact
    // checkout without running redundant submodule network fetches or `git submodule status`.
    fs::remove_file(sub.join("incoming")).unwrap();
    let synced = runner::run(
        &root,
        &Selection::default(),
        false,
        Format::None,
        &cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    assert_eq!(synced.results[0].error, None);
    // Point submodule origin to an unreachable path; repeat sync must still succeed with 0 submodule-fetch calls.
    git_in_unlocked(
        &sub,
        &[
            "remote",
            "set-url",
            "origin",
            d.path().join("offline-sub.git").to_str().unwrap(),
        ],
    );
    let repeat = runner::run(
        &root,
        &Selection::default(),
        false,
        Format::None,
        &cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    assert_eq!(repeat.results[0].error, None);
    assert!(
        repeat.results[0]
            .operations
            .iter()
            .all(|o| o.category != "submodule-fetch" && o.category != "submodule-status"),
        "expected no submodule-fetch or submodule-status when pinned commit is already local: {:?}",
        repeat.results[0]
            .operations
            .iter()
            .map(|o| (&o.category, &o.command))
            .collect::<Vec<_>>()
    );
}

#[test]
fn stale_lock_recovery_and_junction_ancestor_and_incomplete_scan() {
    let d = tempdir().unwrap();
    let real_parent = d.path().join("real_parent");
    let root = real_parent.join("lib");
    fs::create_dir_all(&root).unwrap();

    let bare = d.path().join("remote.git");
    git_in(
        d.path(),
        &["init", "--bare", "-b", "main", bare.to_str().unwrap()],
    );
    let seed = d.path().join("seed");
    git_in(d.path(), &["init", "-b", "main", seed.to_str().unwrap()]);
    fs::write(seed.join("f.txt"), "hello").unwrap();
    git_in(&seed, &["add", "f.txt"]);
    git_in(&seed, &["commit", "-m", "init"]);
    git_in(&seed, &["remote", "add", "origin", bare.to_str().unwrap()]);
    git_in(&seed, &["push", "origin", "main"]);

    let cancel = Cancellation::new().unwrap();
    let _ = {
        let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
        management::clone_repo(&root, bare.to_str().unwrap(), "", Some("r1"), &cancel).unwrap()
    };

    let junction_root = d.path().join("junction_ancestor");
    make_junction(&junction_root, &real_parent);
    let aliased_lib = junction_root.join("lib");
    let aliased_repo = aliased_lib.join("r1");

    let stale_index = aliased_repo.join(".git/index.lock");
    let stale_ref = aliased_repo.join(".git/refs/heads/stale.lock");
    fs::write(&stale_index, b"stale").unwrap();
    fs::write(&stale_ref, b"stale").unwrap();

    let gix_repo = gix::open(&aliased_repo).unwrap();
    {
        // Hold exclusive write guard so sibling test threads do not spawn raw git.exe during OS snapshot.
        let _exclusive = GIT_TEST_LOCK.write().unwrap_or_else(|e| e.into_inner());
        let mut recovered = Vec::new();
        for _ in 0..5 {
            recovered = locks::recover(&gix_repo, Duration::ZERO, None, &cancel).unwrap();
            if recovered.iter().all(|e| e.outcome == LockOutcome::Removed) {
                break;
            }
            std::thread::sleep(Duration::from_millis(150));
        }
        assert!(
            recovered.iter().all(|e| e.outcome == LockOutcome::Removed),
            "expected stale locks removed cleanly under junction ancestor, got: {recovered:?}"
        );
        assert!(!stale_index.exists());
        assert!(!stale_ref.exists());
    }

    // Place a junction at .git/objects/info alongside a sibling refs lock to verify IncompleteScan
    // does NOT abort remaining lock discovery.
    let outside = d.path().join("outside");
    fs::create_dir(&outside).unwrap();
    let info_dir = aliased_repo.join(".git/objects/info");
    if info_dir.exists() {
        fs::remove_dir_all(&info_dir).unwrap();
    }
    make_junction(&info_dir, &outside);
    fs::write(&stale_ref, b"still-found").unwrap();
    let events = locks::inspect(&gix_repo, Duration::ZERO, false, &cancel).unwrap();
    assert!(
        events
            .iter()
            .any(|e| e.outcome == LockOutcome::IncompleteScan),
        "expected IncompleteScan for .git/objects/info reparse point, got: {events:?}"
    );
    assert!(
        events
            .iter()
            .any(|e| e.path.ends_with("stale.lock") && e.outcome == LockOutcome::Candidate),
        "expected scan to continue after IncompleteScan, got: {events:?}"
    );
    fs::remove_dir(&info_dir).unwrap();
    fs::remove_file(&stale_ref).unwrap();

    // Sync via runner removes stale index.lock and sets Diagnostic::StaleLockRemoved.
    {
        let _exclusive = GIT_TEST_LOCK.write().unwrap_or_else(|e| e.into_inner());
        let mut diag = Diagnostic::Clean;
        for _ in 0..5 {
            fs::write(&stale_index, b"stale2").unwrap();
            let report = runner::run(
                &root,
                &Selection::default(),
                false,
                Format::None,
                &cancel,
                |c| {
                    c.default_options.stale_git_lock_cleanup = true;
                    c.default_options.stale_git_lock_age = "00:00:00".into();
                    Ok(())
                },
                |_| {},
            )
            .unwrap();
            assert_eq!(report.results[0].error, None);
            diag = report.results[0].diagnostic;
            if diag == Diagnostic::StaleLockRemoved {
                break;
            }
            std::thread::sleep(Duration::from_millis(150));
        }
        assert_eq!(diag, Diagnostic::StaleLockRemoved);
    }

    // Reject a reparse point directly at .git itself.
    let reparsed_repo_dir = aliased_lib.join("bad_dot_git");
    fs::create_dir_all(&reparsed_repo_dir).unwrap();
    make_junction(&reparsed_repo_dir.join(".git"), &aliased_repo.join(".git"));
    assert!(
        mygitpuller_core::inventory::safe_repository(&aliased_lib, &reparsed_repo_dir).is_err()
    );
    fs::remove_dir(reparsed_repo_dir.join(".git")).unwrap();
    fs::remove_dir(&junction_root).unwrap();
}

#[test]
fn reported_lock_handles_lowercase_drive_forward_slashes_and_submodule_dotdot() {
    let d = tempdir().unwrap();
    let repo_dir = d.path().join("super");
    git_in(
        d.path(),
        &["init", "-b", "main", repo_dir.to_str().unwrap()],
    );
    let mod_admin = repo_dir.join(".git/modules/sub");
    fs::create_dir_all(mod_admin.join("refs/heads")).unwrap();
    fs::create_dir_all(mod_admin.join("objects")).unwrap();
    fs::write(mod_admin.join("HEAD"), b"ref: refs/heads/main\n").unwrap();
    let sub_wt = repo_dir.join("sub");
    fs::create_dir_all(&sub_wt).unwrap();
    fs::write(sub_wt.join(".git"), b"gitdir: ../.git/modules/sub\n").unwrap();

    let norm = dunce::canonicalize(repo_dir.join(".git/index.lock"))
        .unwrap_or_else(|_| repo_dir.join(".git/index.lock"));
    let lower_forward = norm
        .to_string_lossy()
        .replace('\\', "/")
        .to_ascii_lowercase();
    let stderr = format!("fatal: Unable to create '{lower_forward}': File exists.");
    let parsed = locks::reported_lock(&stderr, &repo_dir);
    assert!(
        parsed.as_ref().is_some_and(|p| p.ends_with("index.lock")),
        "failed to resolve {lower_forward}: {parsed:?}"
    );

    let sub_stderr =
        "fatal: Unable to create '../.git/modules/sub/refs/heads/main.lock': File exists.";
    let sub_parsed = locks::reported_lock(sub_stderr, &sub_wt);
    assert!(
        sub_parsed
            .as_ref()
            .is_some_and(|p| p.ends_with("main.lock")),
        "failed to resolve submodule .. lock path: {sub_parsed:?}"
    );
}

#[test]
fn management_ntfs_junction_readonly_purge_empty_worktrees_restore_as_and_staging_cleanup() {
    let d = tempdir().unwrap();
    let root = d.path().join("lib");
    fs::create_dir(&root).unwrap();
    let bare = d.path().join("origin.git");
    git_in(
        d.path(),
        &["init", "--bare", "-b", "main", bare.to_str().unwrap()],
    );
    let seed = d.path().join("seed");
    git_in(d.path(), &["init", "-b", "main", seed.to_str().unwrap()]);
    fs::write(seed.join("f.txt"), "content").unwrap();
    git_in(&seed, &["add", "f.txt"]);
    git_in(&seed, &["commit", "-m", "init"]);
    git_in(&seed, &["remote", "add", "origin", bare.to_str().unwrap()]);
    git_in(&seed, &["push", "origin", "main"]);

    let cancel = Cancellation::new().unwrap();
    let repo = {
        let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
        management::clone_repo(&root, bare.to_str().unwrap(), "team", Some("app"), &cancel).unwrap()
    };

    {
        let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
        assert!(
            management::clone_repo(
                &root,
                &d.path().join("does-not-exist").display().to_string(),
                "team",
                Some("bad"),
                &cancel
            )
            .is_err()
        );
    }
    let staging_dir = root.join(".mygitpuller/staging");
    if staging_dir.exists() {
        assert_eq!(fs::read_dir(&staging_dir).unwrap().count(), 0);
    }

    git_in(&repo, &["gc"]);
    let external_target = d.path().join("precious_external");
    fs::create_dir(&external_target).unwrap();
    fs::write(external_target.join("keep.txt"), "untouched").unwrap();
    make_junction(&repo.join("ext_link"), &external_target);

    let wt_dir = repo.join(".git/worktrees");
    fs::create_dir_all(wt_dir.join("linked")).unwrap();
    assert!(management::remove(&root, "app", &cancel).is_err());
    fs::remove_dir_all(wt_dir.join("linked")).unwrap();

    let archive = management::remove(&root, "app", &cancel).unwrap();
    assert!(archive.exists());
    management::purge(&root, &archive.display().to_string(), &cancel).unwrap();
    assert!(!archive.exists());
    assert_eq!(
        fs::read_to_string(external_target.join("keep.txt")).unwrap(),
        "untouched"
    );

    let repo2 = {
        let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
        management::clone_repo(
            &root,
            bare.to_str().unwrap(),
            "oldcat",
            Some("oldname"),
            &cancel,
        )
        .unwrap()
    };
    let mut cfg = LibraryConfig::load(&root).unwrap();
    cfg.repositories[0].path = PathBuf::from(repo2.display().to_string().to_ascii_uppercase());
    cfg.save(&cancel).unwrap();
    let _archived2 = management::remove(&root, "oldname", &cancel).unwrap();

    let relocated = d.path().join("relocated_lib");
    fs::rename(&root, &relocated).unwrap();
    let mut relocated_cfg = LibraryConfig::load(&relocated).unwrap();
    relocated_cfg.library_root = relocated.clone();
    relocated_cfg.removed_repositories[0].removed_path =
        relocated.join(".mygitpuller/removed/oldcat/oldname");
    relocated_cfg.save(&cancel).unwrap();

    let restored = management::restore(
        &relocated,
        "oldname",
        Some("newcat"),
        Some("newname"),
        &cancel,
    )
    .unwrap();
    assert!(restored.ends_with("newcat\\newname") || restored.ends_with("newcat/newname"));
    assert!(restored.join(".git").exists());
}

#[test]
fn mirror_branches_handles_case_only_rename_cross_case_df_and_head_skip() {
    let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
    let d = tempdir().unwrap();
    let root = d.path().join("lib");
    fs::create_dir(&root).unwrap();
    let bare = d.path().join("origin.git");
    git_in_unlocked(
        d.path(),
        &["init", "--bare", "-b", "main", bare.to_str().unwrap()],
    );
    let seed = d.path().join("seed");
    git_in_unlocked(d.path(), &["init", "-b", "main", seed.to_str().unwrap()]);
    fs::write(seed.join("f.txt"), "1").unwrap();
    git_in_unlocked(&seed, &["add", "f.txt"]);
    git_in_unlocked(&seed, &["commit", "-m", "init"]);
    git_in_unlocked(&seed, &["remote", "add", "origin", bare.to_str().unwrap()]);
    git_in_unlocked(&seed, &["push", "origin", "main"]);
    git_in_unlocked(&seed, &["branch", "foo"]);
    git_in_unlocked(&seed, &["branch", "Topic"]);
    git_in_unlocked(&seed, &["push", "origin", "foo", "Topic"]);

    let cancel = Cancellation::new().unwrap();
    let repo = management::clone_repo(&root, bare.to_str().unwrap(), "", Some("branches"), &cancel)
        .unwrap();
    let run_mirror = || {
        runner::run(
            &root,
            &Selection::default(),
            false,
            Format::None,
            &cancel,
            |c| {
                c.default_options.mode = Some(SyncMode::ForceMirror);
                c.default_options.sync_all_branches = true;
                Ok(())
            },
            |_| {},
        )
        .unwrap()
    };
    assert_eq!(run_mirror().results[0].error, None);

    // Replace foo -> Foo (two-step rename avoids Windows case-insensitive branch collision)
    // and Topic -> topic/sub (cross-case D/F).
    git_in_unlocked(&seed, &["push", "origin", ":foo", ":Topic"]);
    git_in_unlocked(&seed, &["branch", "-m", "foo", "tmp_foo"]);
    git_in_unlocked(&seed, &["branch", "-m", "tmp_foo", "Foo"]);
    git_in_unlocked(&seed, &["branch", "-D", "Topic"]);
    git_in_unlocked(&seed, &["branch", "topic/sub"]);
    git_in_unlocked(&seed, &["push", "origin", "Foo", "topic/sub"]);

    let res = run_mirror();
    assert_eq!(res.results[0].error, None, "{:?}", res.results[0].error);
    let heads = git_in_unlocked(
        &repo,
        &["for-each-ref", "--format=%(refname:short)", "refs/heads"],
    );
    let head_list: Vec<_> = heads.lines().collect();
    assert!(head_list.contains(&"Foo"), "{head_list:?}");
    assert!(head_list.contains(&"topic/sub"), "{head_list:?}");
    assert!(!head_list.contains(&"HEAD"), "{head_list:?}");
}

#[test]
fn report_markdown_csv_keep_pruning_legacy_redaction_partial_retry_and_exclude() {
    if let Ok(mode) = std::env::var("MGP_TELEMETRY_CHILD") {
        let trace = std::env::var_os("MGP_TRACE_OUT")
            .map(PathBuf::from)
            .unwrap();
        let rep = Report::default();
        report::telemetry(&rep).unwrap();
        if mode == "empty" {
            assert!(!trace.exists());
        }
        return;
    }

    let td = tempdir().unwrap();
    let trace_path = td.path().join("should-not-exist.jsonl");
    let child_out = Command::new(std::env::current_exe().unwrap())
        .env("MGP_TELEMETRY_CHILD", "empty")
        .env("MGP_TRACE_OUT", &trace_path)
        .env("MYGITPULLER_COMMAND_TRACE_PATH", "")
        .env("MYGITPULLER_COMMAND_SUMMARY_PATH", "")
        .args([
            "--exact",
            "report_markdown_csv_keep_pruning_legacy_redaction_partial_retry_and_exclude",
        ])
        .output()
        .unwrap();
    assert!(child_out.status.success());

    let d = tempdir().unwrap();
    let root = d.path().join("lib");
    fs::create_dir(&root).unwrap();

    let mut r1 = RepoResult::default();
    r1.repo.name = "=HYPERLINK(\"http://bad\")".into();
    r1.repo.path = root.join("repo`with`ticks");
    r1.error =
        Some("-cmd https://u:pass@host/org/r.git Bearer abcdefghij12345 glpat-secret123".into());
    r1.messages
        .push("log line with ```triple``` backticks and https://x:secret@host/a.git".into());
    r1.historical_commit_count = Some(3);
    r1.diagnostic = Diagnostic::AuthenticationFailure;

    let mut report = Report {
        results: vec![r1],
        warnings: vec!["warn https://alice:pw@example.com/r.git".into()],
        total: 1,
        ..Default::default()
    };

    let md = report::markdown(&report);
    assert!(
        md.contains("````"),
        "expected 4-backtick fence in markdown:\n{md}"
    );
    assert!(!md.contains(":pass@") && !md.contains(":secret@") && !md.contains(":pw@"));
    assert!(!md.contains("glpat-secret123"));
    assert!(!md.contains("abcdefghij12345"));

    let mut backtick_name = RepoResult::default();
    backtick_name.repo.path = PathBuf::from("`leading_and_trailing`");
    let md_bt = report::markdown(&Report {
        results: vec![backtick_name],
        total: 1,
        ..Default::default()
    });
    assert!(md_bt.contains("`` `leading_and_trailing` ``"), "{md_bt}");

    let csv = report::csv(&report);
    assert!(csv.contains("\"'=HYPERLINK"), "{csv}");
    assert!(csv.contains("'-cmd"), "{csv}");
    assert!(csv.contains(",3,"), "{csv}");

    report::write(&root, &mut report, Format::Both, 2).unwrap();
    std::thread::sleep(Duration::from_millis(20));
    report::write(&root, &mut report, Format::Both, 2).unwrap();
    std::thread::sleep(Duration::from_millis(20));
    report::write(&root, &mut report, Format::Both, 2).unwrap();
    let kept_md: Vec<_> = fs::read_dir(&root)
        .unwrap()
        .filter_map(|e| e.ok())
        .filter(|e| {
            let n = e.file_name().to_string_lossy().to_string();
            n.starts_with("git_update_report-") && n.ends_with(".md")
        })
        .collect();
    assert_eq!(kept_md.len(), 2, "{kept_md:?}");
    let latest_json = fs::read_to_string(root.join("git_update_report.json")).unwrap();
    assert!(!latest_json.contains(":pass@") && !latest_json.contains(":pw@"));

    let cancel = Cancellation::new().unwrap();
    let bare = d.path().join("origin.git");
    git_in(
        d.path(),
        &["init", "--bare", "-b", "main", bare.to_str().unwrap()],
    );
    let seed = d.path().join("seed");
    git_in(d.path(), &["init", "-b", "main", seed.to_str().unwrap()]);
    fs::write(seed.join("f.txt"), "1").unwrap();
    git_in(&seed, &["add", "f.txt"]);
    git_in(&seed, &["commit", "-m", "init"]);
    git_in(&seed, &["remote", "add", "origin", bare.to_str().unwrap()]);
    git_in(&seed, &["push", "origin", "main"]);

    let (r_good, r_fail) = {
        let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
        (
            management::clone_repo(&root, bare.to_str().unwrap(), "", Some("good"), &cancel)
                .unwrap(),
            management::clone_repo(&root, bare.to_str().unwrap(), "", Some("fail"), &cancel)
                .unwrap(),
        )
    };
    let inv = Inventory::scan(&root, &[], false, &cancel).unwrap();

    let state_dir = root.join(".mygitpuller");
    fs::create_dir_all(&state_dir).unwrap();
    fs::write(
        state_dir.join("run-state.json"),
        serde_json::to_vec_pretty(&json!({
            "libraryRoot": root,
            "status": "failed",
            "repositoryResults": [
                {
                    "path": r_fail,
                    "name": "fail",
                    "status": "failed",
                    "message": "https://user:supersecret@host/a.git",
                    "logLines": []
                },
                {
                    "path": r_good,
                    "name": "good",
                    "status": "failed",
                    "message": "previous failure",
                    "logLines": []
                }
            ]
        }))
        .unwrap(),
    )
    .unwrap();

    let loaded_hist = report::state_history(&root, &inv.repos).unwrap();
    let fail_row = loaded_hist.iter().find(|r| r.repo.name == "fail").unwrap();
    assert!(!fail_row.error.as_deref().unwrap().contains("supersecret"));

    // Retry ONLY "good": "fail" remains failed in active history, so run-state stays "failed".
    let partial_retry = Selection {
        retry_failed: true,
        repositories: ["good".into()].into(),
        ..Default::default()
    };
    let partial = runner::run(
        &root,
        &partial_retry,
        false,
        Format::None,
        &cancel,
        |_| Ok(()),
        |_| {},
    )
    .unwrap();
    assert_eq!(partial.results.len(), 1);
    assert_eq!(partial.results[0].repo.name, "good");
    let run_state: serde_json::Value =
        serde_json::from_slice(&fs::read(state_dir.join("run-state.json")).unwrap()).unwrap();
    assert_eq!(run_state["status"], "failed");

    // Verify Selection::extra_excludes skips "fail" without polluting rollback-exclusions-v1.json.
    let extra_only = Selection {
        extra_excludes: vec!["fail".into()],
        ..Default::default()
    };
    let extra_rep = runner::run(
        &root,
        &extra_only,
        false,
        Format::None,
        &cancel,
        |_| Ok(()),
        |_| {},
    )
    .unwrap();
    assert_eq!(extra_rep.results.len(), 1);
    assert_eq!(extra_rep.results[0].repo.name, "good");
    let restored = report::state_history(&root, &inv.repos).unwrap();
    let retry = Selection {
        retry_failed: true,
        ..Default::default()
    };
    let remaining = retry.select(&inv.repos, &restored).unwrap();
    assert_eq!(remaining.len(), 1);
    assert_eq!(remaining[0].path, r_fail);
    let state: serde_json::Value =
        serde_json::from_slice(&fs::read(state_dir.join("run-state.json")).unwrap()).unwrap();
    assert_eq!(state["totalRepositories"], 2);
    assert_eq!(state["status"], "failed");
    assert!(!state_dir.join("rollback-exclusions-v1.json").exists());
}

#[test]
fn inventory_edge_cases_and_redact_helpers() {
    let d = tempdir().unwrap();
    let root = d.path().join("lib");
    fs::create_dir(&root).unwrap();
    let bare = d.path().join("origin.git");
    git_in(
        d.path(),
        &["init", "--bare", "-b", "main", bare.to_str().unwrap()],
    );
    let seed = d.path().join("seed");
    git_in(d.path(), &["init", "-b", "main", seed.to_str().unwrap()]);
    fs::write(seed.join("f.txt"), "1").unwrap();
    git_in(&seed, &["add", "f.txt"]);
    git_in(&seed, &["commit", "-m", "init"]);
    git_in(&seed, &["remote", "add", "origin", bare.to_str().unwrap()]);
    git_in(&seed, &["push", "origin", "main"]);

    let cancel = Cancellation::new().unwrap();
    let r_broken_upstream = {
        let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
        management::clone_repo(&root, bare.to_str().unwrap(), "", Some("broken"), &cancel).unwrap()
    };
    git_in(
        &r_broken_upstream,
        &["config", "branch.main.remote", "nonexistent"],
    );

    let r_dup = {
        let _guard = GIT_TEST_LOCK.read().unwrap_or_else(|e| e.into_inner());
        management::clone_repo(&root, bare.to_str().unwrap(), "", Some("dup"), &cancel).unwrap()
    };
    git_in(&r_dup, &["checkout", "--detach"]);

    let r_unborn = root.join("unborn");
    git_in(
        d.path(),
        &["init", "-b", "main", r_unborn.to_str().unwrap()],
    );

    let inv = Inventory::scan(&root, &[], true, &cancel).unwrap();
    let names: Vec<_> = inv.repos.iter().map(|r| r.name.as_str()).collect();
    assert!(names.contains(&"broken"), "{names:?}");
    assert!(names.contains(&"dup"), "{names:?}");
    assert!(names.contains(&"unborn"), "{names:?}");
    assert!(
        inv.warnings
            .iter()
            .any(|w| w.starts_with("Duplicate remote:")),
        "{:?}",
        inv.warnings
    );

    assert_eq!(
        redact("https://u:p@ss@w0rd@example.com/o/r.git"),
        "https://[REDACTED]@example.com/o/r.git"
    );
    assert_eq!(
        redact("token glpat-AbCd_123-xyz Authorization: Bearer eyJhbGciOiJIUzI1NiJ9"),
        "token [REDACTED] Authorization: [REDACTED]"
    );
    assert_eq!(
        redact("use Bearer eyJhbGciOiJIUzI1NiJ9 for auth"),
        "use Bearer [REDACTED] for auth"
    );

    let aliases = BTreeMap::from([(
        "GIT.CORP.LOCAL".into(),
        "https://git.corp.local/gitlab".into(),
    )]);
    let b = browser_url("git@git.corp.local:Team/Repo.git", &aliases).unwrap();
    assert_eq!(b.as_str(), "https://git.corp.local/gitlab/Team/Repo");
    let h = https_fallback_url("git@git.corp.local:Team/Repo.git", &aliases).unwrap();
    assert_eq!(h.as_str(), "https://git.corp.local/gitlab/Team/Repo.git");

    let _ = GitExecutable::resolve();
    let _ = sync_one;
    let _ = RepositoryRecord::default();
}
