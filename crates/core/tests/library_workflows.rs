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
fn no_clean_preserves_untracked_and_ignored_files_at_target_collisions() {
    let f = Fixture::new();
    for path in ["incoming", "folder/file", "flat", "ignored"] {
        let file = f.seed.join(path);
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(file, "remote").unwrap();
    }
    command(
        &f.seed,
        &["add", "-f", "incoming", "folder", "flat", "ignored"],
    );
    command(&f.seed, &["commit", "-m", "add paths"]);
    command(&f.seed, &["push", "origin", "main"]);
    fs::write(f.repo.join(".git/info/exclude"), "ignored\n").unwrap();
    let head = command(&f.repo, &["rev-parse", "HEAD"]);
    for path in ["incoming", "folder", "flat/local", "ignored"] {
        let file = f.repo.join(path);
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(&file, "local").unwrap();
        let report = f.run(SyncMode::ForceMirror, false, false);
        assert!(report.results[0].error.as_deref().unwrap().contains(path));
        assert_eq!(command(&f.repo, &["rev-parse", "HEAD"]), head);
        assert_eq!(fs::read_to_string(&file).unwrap(), "local");
        fs::remove_file(file).unwrap();
    }
    assert_eq!(
        f.run(SyncMode::ForceMirror, false, false).results[0].error,
        None
    );
}

#[test]
fn occupied_default_branch_leaves_linked_worktree_intact() {
    let f = Fixture::new();
    let linked = f.root.join("linked");
    command(
        &f.repo,
        &["worktree", "add", "-b", "feature", linked.to_str().unwrap()],
    );
    fs::write(linked.join("local-note"), "mine").unwrap();
    let report = runner::run(
        &f.root,
        &Selection {
            repositories: ["linked".into()].into(),
            ..Default::default()
        },
        false,
        Format::None,
        &f.cancel,
        |_| Ok(()),
        |_| {},
    )
    .unwrap();
    assert!(report.results[0].error.is_some());
    assert_eq!(command(&linked, &["branch", "--show-current"]), "feature");
    assert_eq!(
        fs::read_to_string(linked.join("local-note")).unwrap(),
        "mine"
    );
}

#[test]
fn changed_remote_default_is_used_while_old_branch_still_exists() {
    let f = Fixture::new();
    command(&f.seed, &["switch", "-c", "trunk"]);
    command(&f.seed, &["commit", "--allow-empty", "-m", "new default"]);
    command(&f.seed, &["push", "origin", "trunk"]);
    command(&f.origin, &["symbolic-ref", "HEAD", "refs/heads/trunk"]);
    assert_eq!(
        f.run(SyncMode::ForceMirror, true, false).results[0].error,
        None
    );
    assert_eq!(command(&f.repo, &["branch", "--show-current"]), "trunk");
    assert_eq!(
        command(&f.repo, &["rev-parse", "HEAD"]),
        command(&f.origin, &["rev-parse", "HEAD"])
    );
    assert_eq!(
        command(
            &f.repo,
            &["symbolic-ref", "--short", "refs/remotes/origin/HEAD"]
        ),
        "origin/trunk"
    );
}

#[test]
fn narrow_fetch_preserves_advertised_local_branch_and_prunes_genuinely_local_branch() {
    let f = Fixture::new();
    command(&f.seed, &["branch", "release"]);
    command(&f.seed, &["push", "origin", "release"]);
    command(
        &f.repo,
        &[
            "config",
            "remote.origin.fetch",
            "+refs/heads/main:refs/remotes/origin/main",
        ],
    );
    command(
        &f.repo,
        &["fetch", "origin", "refs/heads/release:refs/heads/release"],
    );
    command(&f.repo, &["branch", "local-only"]);
    let release = command(&f.repo, &["rev-parse", "release"]);
    assert_eq!(
        f.run(SyncMode::ForceMirror, true, false).results[0].error,
        None
    );
    assert_eq!(command(&f.repo, &["rev-parse", "release"]), release);
    assert!(command(&f.repo, &["branch", "--list", "local-only"]).is_empty());

    // A stale remote-tracking ref left by a formerly broader refspec is not authoritative either.
    command(
        &f.repo,
        &["update-ref", "refs/remotes/origin/release", &release],
    );
    command(&f.seed, &["switch", "release"]);
    command(&f.seed, &["commit", "--allow-empty", "-m", "new release"]);
    command(&f.seed, &["push", "origin", "release"]);
    command(
        &f.repo,
        &["fetch", "origin", "refs/heads/release:refs/heads/release"],
    );
    let updated = command(&f.repo, &["rev-parse", "release"]);
    assert_ne!(release, updated);
    assert_eq!(
        f.run(SyncMode::ForceMirror, true, false).results[0].error,
        None
    );
    assert_eq!(command(&f.repo, &["rev-parse", "release"]), updated);
}

#[test]
fn mirror_uses_union_of_remote_tags_and_rejects_conflicts_before_publishing() {
    let f = Fixture::new();
    let second = f._temp.path().join("second.git");
    command(
        &f.seed,
        &[
            "clone",
            "--bare",
            f.origin.to_str().unwrap(),
            second.to_str().unwrap(),
        ],
    );
    command(
        &f.repo,
        &["remote", "add", "second", second.to_str().unwrap()],
    );
    command(&f.repo, &["config", "fetch.pruneTags", "true"]);
    command(
        &f.repo,
        &[
            "config",
            "--add",
            "remote.second.fetch",
            "+refs/tags/*:refs/tags/*",
        ],
    );
    command(&f.origin, &["tag", "-a", "origin-tag", "-m", "annotated"]);
    command(&second, &["tag", "second-tag"]);
    command(&f.repo, &["tag", "obsolete"]);
    let expected = command(&f.origin, &["rev-parse", "refs/tags/origin-tag"]);
    for _ in 0..2 {
        assert_eq!(
            f.run(SyncMode::ForceMirror, true, false).results[0].error,
            None
        );
        assert_eq!(
            command(&f.repo, &["tag", "--list"]),
            "origin-tag\nsecond-tag"
        );
        assert_eq!(
            command(&f.repo, &["rev-parse", "refs/tags/origin-tag"]),
            expected
        );
    }
    command(&second, &["tag", "origin-tag"]);
    let report = f.run(SyncMode::ForceMirror, true, false);
    assert!(
        report.results[0]
            .error
            .as_deref()
            .unwrap()
            .contains("Conflicting remote tag")
    );
    assert_eq!(
        command(&f.repo, &["rev-parse", "refs/tags/origin-tag"]),
        expected
    );
    command(&second, &["tag", "-d", "origin-tag", "second-tag"]);
    assert_eq!(
        f.run(SyncMode::ForceMirror, true, false).results[0].error,
        None
    );
    assert_eq!(command(&f.repo, &["tag", "--list"]), "origin-tag");
    // A remote excluded by Git's fetch-all configuration cannot authorize tag deletion.
    command(&f.repo, &["config", "remote.second.skipFetchAll", "true"]);
    command(
        &f.repo,
        &[
            "remote",
            "set-url",
            "second",
            f._temp.path().join("offline.git").to_str().unwrap(),
        ],
    );
    command(&f.repo, &["tag", "retained-while-offline"]);
    assert_eq!(
        f.run(SyncMode::ForceMirror, true, false).results[0].error,
        None
    );
    assert!(command(&f.repo, &["tag", "--list"]).contains("retained-while-offline"));
}

#[test]
fn retry_after_temporary_exclusion_executes_the_previous_failure() {
    let f = Fixture::new();
    let second = f.root.join("second");
    command(
        &f.root,
        &[
            "clone",
            f.origin.to_str().unwrap(),
            second.to_str().unwrap(),
        ],
    );
    command(
        &second,
        &[
            "remote",
            "set-url",
            "origin",
            f._temp.path().join("missing.git").to_str().unwrap(),
        ],
    );
    let run = |selection: Selection| {
        runner::run(
            &f.root,
            &selection,
            false,
            Format::None,
            &f.cancel,
            |cfg| {
                cfg.default_options.mode = Some(SyncMode::FetchOnly);
                Ok(())
            },
            |_| {},
        )
        .unwrap()
    };
    let initial = run(Selection::default());
    assert_eq!(
        initial.results.iter().filter(|r| r.error.is_some()).count(),
        1
    );
    let skipped = run(Selection {
        extra_excludes: vec!["second".into()],
        ..Default::default()
    });
    assert_eq!(skipped.total, 1);
    assert_eq!(skipped.results[0].repo.path, f.repo);
    command(
        &second,
        &["remote", "set-url", "origin", f.origin.to_str().unwrap()],
    );
    let retry = run(Selection {
        retry_failed: true,
        ..Default::default()
    });
    assert_eq!(retry.total, 1);
    assert_eq!(retry.results[0].repo.path, second);
    assert_eq!(retry.results[0].error, None);
}

#[test]
fn report_write_error_still_finalizes_completed_repository_state() {
    let f = Fixture::new();
    f.advance();
    fs::create_dir(f.root.join("git_update_report.md")).unwrap();
    let err = runner::run(
        &f.root,
        &Selection::default(),
        false,
        Format::Markdown,
        &f.cancel,
        |cfg| {
            cfg.default_options.mode = Some(SyncMode::FetchOnly);
            Ok(())
        },
        |_| {},
    )
    .unwrap_err();
    assert!(format!("{err:#}").contains("git_update_report.md"));
    let state: serde_json::Value =
        mygitpuller_core::config::read_json(&f.root.join(".mygitpuller/run-state.json"))
            .unwrap()
            .unwrap();
    assert_eq!(state["status"], "completed");
    assert_eq!(state["completedRepositories"], 1);
    assert_eq!(state["repositoryResults"][0]["status"], "updated");
    assert!(!state["completedAt"].is_null());
    assert!(state["latestReportPath"].is_null());
}

#[test]
fn json_report_only_includes_command_streams_in_verbose_mode() {
    let f = Fixture::new();
    for verbose in [false, true] {
        runner::run(
            &f.root,
            &Selection::default(),
            false,
            Format::Json,
            &f.cancel,
            |cfg| {
                cfg.default_options.mode = Some(SyncMode::FetchOnly);
                cfg.default_options.verbose_report = verbose;
                Ok(())
            },
            |_| {},
        )
        .unwrap();
        let file = f.root.join("git_update_report.json");
        let value: serde_json::Value = mygitpuller_core::config::read_json(&file).unwrap().unwrap();
        let op = &value["results"][0]["operations"][0];
        assert_eq!(op.get("Stdout").is_some(), verbose);
        assert_eq!(op.get("Stderr").is_some(), verbose);
        let parsed: mygitpuller_core::report::Report = serde_json::from_value(value).unwrap();
        assert_eq!(!parsed.results[0].operations[0].stdout.is_empty(), verbose);
    }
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
        let expects_checkout = matches!(state, "wrong-branch" | "detached" | "missing");
        assert!(
            if expects_checkout {
                matches!(work.as_slice(), [checkout, "git clean -fdx"] if checkout.starts_with("git checkout -f -B"))
            } else {
                matches!(work.as_slice(), [reset, "git clean -fdx"] if reset.starts_with("git reset --hard"))
            },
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

#[test]
fn purge_with_progress_reports_counts_and_cleans_missing_archive_record() {
    let f = Fixture::new();
    let archive = management::remove(&f.root, "checkout", &f.cancel).unwrap();
    for i in 0..80 {
        fs::write(archive.join(format!("extra-{i}.txt")), "payload").unwrap();
    }
    let mut counts = Vec::new();
    management::purge_with_progress(&f.root, "checkout", &f.cancel, &mut |n| counts.push(n))
        .unwrap();
    assert!(!archive.exists());
    assert!(!counts.is_empty());
    assert!(counts[0] >= 1);
    assert!(counts.windows(2).all(|w| w[0] <= w[1]));
    assert!(*counts.last().unwrap() >= 80);

    // Missing archived folder under .mygitpuller/removed removes the stale record cleanly.
    let missing_path = f.root.join(".mygitpuller/removed/MissingRepo");
    let outside_path = f.root.join("OutsideRepo");
    let mut cfg = LibraryConfig::load(&f.root).unwrap();
    cfg.removed_repositories
        .push(mygitpuller_core::config::RemovedRecord {
            name: "MissingRepo".into(),
            original_path: f.root.join("MissingRepo"),
            removed_path: missing_path.clone(),
            category: String::new(),
            remote_url: None,
            removed_at: chrono::Utc::now().to_rfc3339(),
            delete_pending: false,
        });
    cfg.removed_repositories
        .push(mygitpuller_core::config::RemovedRecord {
            name: "OutsideRepo".into(),
            original_path: outside_path.clone(),
            removed_path: outside_path.clone(),
            category: String::new(),
            remote_url: None,
            removed_at: chrono::Utc::now().to_rfc3339(),
            delete_pending: false,
        });
    cfg.save(&f.cancel).unwrap();

    management::purge(&f.root, &missing_path.display().to_string(), &f.cancel).unwrap();
    let after = LibraryConfig::load(&f.root).unwrap();
    assert!(
        after
            .removed_repositories
            .iter()
            .all(|r| r.name != "MissingRepo")
    );
    // Out-of-archive paths must still be rejected.
    assert!(management::purge(&f.root, &outside_path.display().to_string(), &f.cancel).is_err());
}

#[test]
fn runner_streams_steps_and_repo_results_during_sync() {
    use mygitpuller_core::{runner::Progress, sync::SyncStep};
    use std::sync::Mutex;
    let f = Fixture::new();
    f.advance();
    let events: Mutex<Vec<Progress>> = Mutex::new(Vec::new());
    let report = runner::run(
        &f.root,
        &Selection::default(),
        false,
        Format::None,
        &f.cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            Ok(())
        },
        |p| events.lock().unwrap().push(p),
    )
    .unwrap();
    assert_eq!(report.results.len(), 1);
    let recorded = events.into_inner().unwrap();
    assert!(
        recorded
            .iter()
            .any(|p| matches!(p, Progress::Started { name, .. } if name == "checkout"))
    );
    assert!(recorded.iter().any(|p| matches!(
        p,
        Progress::Step {
            step: SyncStep::Fetch,
            ..
        }
    )));
    assert!(recorded.iter().any(|p| matches!(
        p,
        Progress::Step {
            step: SyncStep::Worktree,
            ..
        }
    )));
    assert!(recorded.iter().any(|p| matches!(
        p,
        Progress::Completed {
            done: 1,
            total: 1,
            result
        } if result.repo.name == "checkout" && result.new_commits_count() == 1
    )));
}

#[cfg(windows)]
#[test]
fn remove_reports_locking_process_and_succeeds_once_handle_closes() {
    use std::os::windows::fs::OpenOptionsExt;

    let f = Fixture::new();
    let repo_path = f.repo.clone();
    let probe_file = repo_path.join("held.txt");
    fs::write(&probe_file, "in use").unwrap();

    // Hold a file open without FILE_SHARE_DELETE, forcing MoveFileExW(dir) to fail with ERROR_ACCESS_DENIED (5).
    let held = fs::OpenOptions::new()
        .read(true)
        .write(true)
        .share_mode(0)
        .open(&probe_file)
        .unwrap();
    let err = management::remove(&f.root, &repo_path.display().to_string(), &f.cancel).unwrap_err();
    let msg = format!("{err:#}");
    assert!(
        msg.contains("locked by:") && msg.contains(&format!("PID {}", std::process::id())),
        "expected locking process diagnostic, got: {msg}"
    );
    assert!(repo_path.exists());

    // Once the external handle closes, exact-path removal succeeds cleanly.
    drop(held);
    let archived =
        management::remove(&f.root, &repo_path.display().to_string(), &f.cancel).unwrap();
    assert!(!repo_path.exists());
    assert!(archived.exists());
}

#[test]
fn no_clean_worktree_check_omits_raw_file_listings_from_operation_stdout() {
    let f = Fixture::new();
    f.advance();
    fs::write(f.repo.join("keep-untracked.txt"), "local draft").unwrap();
    let report = runner::run(
        &f.root,
        &Selection::default(),
        false,
        Format::Json,
        &f.cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            c.default_options.clean_untracked = false;
            c.default_options.verbose_report = true;
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    assert_eq!(report.results[0].error, None);
    let checks: Vec<_> = report.results[0]
        .operations
        .iter()
        .filter(|op| op.category == "worktree-check")
        .collect();
    assert!(
        !checks.is_empty(),
        "expected worktree-check operations during --no-clean sync"
    );
    assert!(
        checks.iter().all(|op| op.stdout.is_empty()),
        "expected worktree-check stdout to stay empty, got: {checks:?}"
    );
    assert_eq!(
        fs::read_to_string(f.repo.join("keep-untracked.txt")).unwrap(),
        "local draft"
    );
}

#[test]
fn multi_remote_tags_handle_strict_uploadpack_case_rename_and_df_transition() {
    let f = Fixture::new();
    let second = f._temp.path().join("second.git");
    command(
        &f.seed,
        &[
            "clone",
            "--bare",
            f.origin.to_str().unwrap(),
            second.to_str().unwrap(),
        ],
    );
    // Forbid arbitrary SHA-1 wants on both bare remotes to verify tag fetching uses refspecs.
    for bare in [&f.origin, &second] {
        command(bare, &["config", "uploadpack.allowAnySHA1InWant", "false"]);
        command(
            bare,
            &["config", "uploadpack.allowReachableSHA1InWant", "false"],
        );
        command(bare, &["config", "uploadpack.allowTipSHA1InWant", "false"]);
    }
    command(
        &f.repo,
        &["remote", "add", "second", second.to_str().unwrap()],
    );
    command(&f.origin, &["tag", "-a", "v1.0", "-m", "release 1.0"]);
    command(&f.origin, &["tag", "rel"]);
    command(&second, &["tag", "-a", "second-only", "-m", "second tag"]);
    let v1_oid = command(&f.origin, &["rev-parse", "refs/tags/v1.0"]);

    let initial = f.run(SyncMode::ForceMirror, true, false);
    assert_eq!(initial.results[0].error, None);
    let tags = command(
        &f.repo,
        &["for-each-ref", "--format=%(refname:short)", "refs/tags"],
    );
    assert_eq!(tags, "rel\nsecond-only\nv1.0");
    assert_eq!(command(&f.repo, &["rev-parse", "refs/tags/v1.0"]), v1_oid);

    // Perform a case-only tag rename (v1.0 -> V1.0) and a D/F tag transition (rel -> rel/1).
    command(&f.origin, &["tag", "-d", "v1.0", "rel"]);
    command(&f.origin, &["tag", "-a", "V1.0", "-m", "release V1.0"]);
    command(&f.origin, &["tag", "rel/1"]);
    let upper_oid = command(&f.origin, &["rev-parse", "refs/tags/V1.0"]);

    let updated = f.run(SyncMode::ForceMirror, true, false);
    assert_eq!(updated.results[0].error, None);
    let tags_after = command(
        &f.repo,
        &["for-each-ref", "--format=%(refname:short)", "refs/tags"],
    );
    assert_eq!(tags_after, "V1.0\nrel/1\nsecond-only");
    assert_eq!(
        command(&f.repo, &["rev-parse", "refs/tags/V1.0"]),
        upper_oid
    );
}

#[test]
fn single_remote_ls_remote_skips_heads_unless_refspec_is_narrow_or_negative() {
    let f = Fixture::new();
    let standard = f.run(SyncMode::ForceMirror, true, false);
    assert_eq!(standard.results[0].error, None);
    let ls_standard = standard.results[0]
        .operations
        .iter()
        .find(|op| op.category == "fetch" && op.command.contains("ls-remote"))
        .expect("expected ls-remote operation");
    assert!(
        !ls_standard.command.contains("refs/heads/*"),
        "standard single-remote clone should not enumerate refs/heads/*: {}",
        ls_standard.command
    );

    // Adding a negative fetch refspec disables the optimization so excluded remote branches stay protected.
    command(&f.seed, &["branch", "release"]);
    command(&f.seed, &["push", "origin", "release"]);
    command(
        &f.repo,
        &[
            "config",
            "--add",
            "remote.origin.fetch",
            "^refs/heads/release",
        ],
    );
    command(
        &f.repo,
        &["fetch", "origin", "refs/heads/release:refs/heads/release"],
    );
    command(&f.repo, &["branch", "local-only"]);
    let release_oid = command(&f.repo, &["rev-parse", "release"]);

    let negative = f.run(SyncMode::ForceMirror, true, false);
    assert_eq!(negative.results[0].error, None);
    let ls_negative = negative.results[0]
        .operations
        .iter()
        .find(|op| op.category == "fetch" && op.command.contains("ls-remote"))
        .expect("expected ls-remote operation");
    assert!(
        ls_negative.command.contains("refs/heads/*"),
        "negative refspec should enumerate refs/heads/*: {}",
        ls_negative.command
    );
    assert_eq!(command(&f.repo, &["rev-parse", "release"]), release_oid);
    assert!(command(&f.repo, &["branch", "--list", "local-only"]).is_empty());
}

#[test]
fn runner_streams_live_branch_head_and_ahead_behind_on_completion() {
    use mygitpuller_core::runner::{Progress, RunOptions};
    use std::sync::Mutex;

    let f = Fixture::new();
    let initial_head = command(&f.repo, &["rev-parse", "--short=7", "HEAD"]);
    f.advance();
    let remote_head = command(&f.origin, &["rev-parse", "--short=7", "main"]);
    assert_ne!(initial_head, remote_head);

    // FetchOnly with compute_ahead_behind streams behind == Some(1) on Progress::Completed.
    let fetch_events: Mutex<Vec<Progress>> = Mutex::new(Vec::new());
    let fetch_rep = runner::run_with_options(
        &f.root,
        &Selection::default(),
        false,
        Format::None,
        RunOptions {
            compute_ahead_behind: true,
            ..Default::default()
        },
        &f.cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::FetchOnly);
            Ok(())
        },
        |p| fetch_events.lock().unwrap().push(p),
    )
    .unwrap();
    assert_eq!(fetch_rep.results[0].error, None);
    let completed = fetch_events
        .into_inner()
        .unwrap()
        .into_iter()
        .find_map(|p| match p {
            Progress::Completed { result, .. } => Some(result),
            _ => None,
        })
        .expect("expected Progress::Completed");
    assert_eq!(completed.repo.branch.as_deref(), Some("main"));
    assert_eq!(completed.repo.head.as_deref(), Some(initial_head.as_str()));
    assert_eq!(completed.repo.ahead, Some(0));
    assert_eq!(completed.repo.behind, Some(1));

    // ForceMirror updates HEAD and streams ahead == 0, behind == 0 immediately.
    let mirror_events: Mutex<Vec<Progress>> = Mutex::new(Vec::new());
    let mirror_rep = runner::run_with_options(
        &f.root,
        &Selection::default(),
        false,
        Format::None,
        RunOptions {
            compute_ahead_behind: true,
            ..Default::default()
        },
        &f.cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            Ok(())
        },
        |p| mirror_events.lock().unwrap().push(p),
    )
    .unwrap();
    assert_eq!(mirror_rep.results[0].error, None);
    let completed = mirror_events
        .into_inner()
        .unwrap()
        .into_iter()
        .find_map(|p| match p {
            Progress::Completed { result, .. } => Some(result),
            _ => None,
        })
        .expect("expected Progress::Completed");
    assert_eq!(completed.repo.branch.as_deref(), Some("main"));
    assert_eq!(completed.repo.head.as_deref(), Some(remote_head.as_str()));
    assert_eq!(completed.repo.ahead, Some(0));
    assert_eq!(completed.repo.behind, Some(0));
}

#[test]
fn submodule_https_override_persists_across_force_mirror_and_git_reset() {
    use mygitpuller_core::submodule_auth::{ProbeStatus, SubmoduleSshEntry, apply_https_overrides};

    let f = Fixture::new();
    let ssh_url = "git@github.com:example/public-sub.git";
    let https_url = "https://github.com/example/public-sub.git";
    fs::write(
        f.seed.join(".gitmodules"),
        format!("[submodule \"public-sub\"]\n\tpath = deps/public-sub\n\turl = {ssh_url}\n"),
    )
    .unwrap();
    command(&f.seed, &["add", ".gitmodules"]);
    command(&f.seed, &["commit", "-m", "add gitmodules"]);
    command(&f.seed, &["push", "origin", "main"]);
    assert_eq!(
        f.run(SyncMode::ForceMirror, true, false).results[0].error,
        None
    );

    let entry = SubmoduleSshEntry {
        rel_path: "deps/public-sub".into(),
        owner_dir: dunce::canonicalize(&f.repo).unwrap(),
        module_dir: None,
        ssh_url: ssh_url.into(),
        https_url: https_url.into(),
        already_https: false,
        status: ProbeStatus::Public,
    };
    assert_eq!(
        apply_https_overrides(&f.root, &f.repo, std::slice::from_ref(&entry), &f.cancel).unwrap(),
        1
    );
    // Applying a second time is idempotent and does not duplicate config entries.
    assert_eq!(
        apply_https_overrides(&f.root, &f.repo, std::slice::from_ref(&entry), &f.cancel).unwrap(),
        1
    );

    // Subsequent ForceMirror sync leaves `.gitmodules` clean and preserves the local insteadOf override.
    assert_eq!(
        f.run(SyncMode::ForceMirror, true, false).results[0].error,
        None
    );
    let configured = command(
        &f.repo,
        &[
            "config",
            "--local",
            "--get-all",
            &format!("url.{https_url}.insteadOf"),
        ],
    );
    assert_eq!(configured, ssh_url);
    assert!(command(&f.repo, &["status", "--porcelain"]).is_empty());
}
