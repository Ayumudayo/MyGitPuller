#![cfg(windows)]
use mygitpuller_core::{
    SyncMode,
    config::{self, AppSettings},
    management, path,
    platform::Cancellation,
    report::Format,
    runner::{self, Progress, RunOptions},
    sync::{CleanPolicy, Diagnostic, KeptFiles, RepoResult, Selection},
};
use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
    process::Command,
    sync::Mutex,
};
use tempfile::{TempDir, tempdir};

fn git(cwd: &Path, args: &[&str]) -> String {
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
            "-c",
            "core.quotePath=false",
            "-c",
            "protocol.file.allow=always",
        ])
        .args(args)
        .output()
        .unwrap();
    assert!(
        o.status.success(),
        "{args:?} in {}: {}",
        cwd.display(),
        String::from_utf8_lossy(&o.stderr)
    );
    String::from_utf8(o.stdout).unwrap().trim().into()
}

struct RepoFixture {
    seed: PathBuf,
    repo: PathBuf,
}

struct LibFixture {
    _temp: TempDir,
    root: PathBuf,
    cancel: Cancellation,
}

impl LibFixture {
    fn new() -> Self {
        let temp = tempdir().unwrap();
        let root = temp.path().join("lib");
        fs::create_dir(&root).unwrap();
        Self {
            _temp: temp,
            root,
            cancel: Cancellation::new().unwrap(),
        }
    }

    fn add_repo(&self, category: &str, name: &str) -> RepoFixture {
        let base = self._temp.path();
        let origin = base.join(format!("{name}-origin.git"));
        let seed = base.join(format!("{name}-seed"));
        git(
            base,
            &["init", "--bare", "-b", "main", origin.to_str().unwrap()],
        );
        git(base, &["init", "-b", "main", seed.to_str().unwrap()]);
        fs::write(seed.join("tracked.txt"), "baseline").unwrap();
        fs::write(seed.join(".gitignore"), ".env\n").unwrap();
        git(&seed, &["add", "tracked.txt", ".gitignore"]);
        git(&seed, &["commit", "-m", "initial"]);
        git(
            &seed,
            &["remote", "add", "origin", origin.to_str().unwrap()],
        );
        git(&seed, &["push", "origin", "main"]);
        let repo = management::clone_repo(
            &self.root,
            origin.to_str().unwrap(),
            category,
            Some(name),
            &self.cancel,
        )
        .unwrap();
        RepoFixture { seed, repo }
    }

    fn advance(&self, r: &RepoFixture, file: &str, contents: &str, msg: &str) {
        fs::write(r.seed.join(file), contents).unwrap();
        git(&r.seed, &["add", file]);
        git(&r.seed, &["commit", "-m", msg]);
        git(&r.seed, &["push", "origin", "main"]);
    }

    fn run_keep(
        &self,
        approved: BTreeMap<String, String>,
        sync_all_branches: bool,
    ) -> mygitpuller_core::report::Report {
        self.run_keep_with_progress(approved, sync_all_branches, |_| {})
    }

    fn run_keep_with_progress(
        &self,
        approved: BTreeMap<String, String>,
        sync_all_branches: bool,
        on_progress: impl Fn(Progress) + Sync,
    ) -> mygitpuller_core::report::Report {
        runner::run_with_options(
            &self.root,
            &Selection::default(),
            false,
            Format::Json,
            RunOptions {
                compute_ahead_behind: false,
                clean_policy: CleanPolicy::KeepUnlessApproved { approved },
            },
            &self.cancel,
            |c| {
                c.default_options.mode = Some(SyncMode::ForceMirror);
                c.default_options.clean_untracked = true;
                c.default_options.sync_all_branches = sync_all_branches;
                Ok(())
            },
            on_progress,
        )
        .unwrap()
    }
}

#[test]
fn keep_policy_stops_on_ignored_env_file_without_deleting() {
    let lib = LibFixture::new();
    let r = lib.add_repo("group", "envrepo");
    let before_head = git(&r.repo, &["rev-parse", "HEAD"]);
    lib.advance(&r, "tracked.txt", "v2", "remote change");
    fs::write(r.repo.join(".env"), "SECRET=123").unwrap();

    let report = lib.run_keep(BTreeMap::new(), true);
    let row = &report.results[0];
    assert!(row.error.is_none(), "{:?}", row.error);
    let kept = row.kept.as_ref().expect("expected kept files");
    assert_eq!(kept.modified, 0);
    assert_eq!(kept.ignored, 1);
    assert_eq!(kept.untracked, 0);
    assert_eq!(kept.unpushed_commits, 0);
    assert_eq!(kept.files, vec![".env"]);
    assert_eq!(kept.hash.len(), 64);
    assert_eq!(
        fs::read_to_string(r.repo.join(".env")).unwrap(),
        "SECRET=123"
    );
    assert_eq!(git(&r.repo, &["rev-parse", "HEAD"]), before_head);
}

#[test]
fn keep_policy_stops_on_untracked_modified_and_korean_filename() {
    let lib = LibFixture::new();
    let r = lib.add_repo("group", "korean");
    fs::write(r.repo.join("tracked.txt"), "local edit").unwrap();
    fs::write(r.repo.join("한글파일.txt"), "내용").unwrap();

    let report = lib.run_keep(BTreeMap::new(), true);
    let kept = report.results[0].kept.as_ref().expect("expected kept");
    assert_eq!(kept.modified, 1);
    assert_eq!(kept.ignored, 0);
    assert_eq!(kept.untracked, 1);
    assert!(kept.files.contains(&"tracked.txt".to_string()));
    assert!(
        kept.files.contains(&"한글파일.txt".to_string()),
        "got {:?}",
        kept.files
    );
    assert_eq!(
        fs::read_to_string(r.repo.join("tracked.txt")).unwrap(),
        "local edit"
    );
    assert_eq!(
        fs::read_to_string(r.repo.join("한글파일.txt")).unwrap(),
        "내용"
    );
}

#[test]
fn keep_policy_stops_on_file_inside_initialized_submodule() {
    let lib = LibFixture::new();
    let base = lib._temp.path();
    let sub_origin = base.join("sub-origin.git");
    let sub_seed = base.join("sub-seed");
    git(
        base,
        &["init", "--bare", "-b", "main", sub_origin.to_str().unwrap()],
    );
    git(base, &["init", "-b", "main", sub_seed.to_str().unwrap()]);
    fs::write(sub_seed.join("lib.txt"), "sub-v1").unwrap();
    git(&sub_seed, &["add", "lib.txt"]);
    git(&sub_seed, &["commit", "-m", "sub init"]);
    git(
        &sub_seed,
        &["remote", "add", "origin", sub_origin.to_str().unwrap()],
    );
    git(&sub_seed, &["push", "origin", "main"]);

    let r = lib.add_repo("group", "withsub");
    git(
        &r.seed,
        &["submodule", "add", sub_origin.to_str().unwrap(), "deps/sub"],
    );
    git(&r.seed, &["commit", "-m", "add submodule"]);
    git(&r.seed, &["push", "origin", "main"]);

    // Pull the submodule commit and initialize it in the test repo using file:// transport.
    git(&r.repo, &["fetch", "origin"]);
    git(&r.repo, &["reset", "--hard", "origin/main"]);
    git(&r.repo, &["submodule", "update", "--init", "--recursive"]);

    let sub_dir = r.repo.join("deps/sub");
    assert!(sub_dir.join(".git").exists());
    fs::write(sub_dir.join("lib.txt"), "sub-local-edit").unwrap();
    fs::write(sub_dir.join("extra.tmp"), "sub-untracked").unwrap();

    let report = lib.run_keep(BTreeMap::new(), true);
    let kept = report.results[0].kept.as_ref().expect("expected kept");
    assert_eq!(kept.modified, 1);
    assert_eq!(kept.untracked, 1);
    assert!(
        kept.files.contains(&"deps/sub/lib.txt".to_string()),
        "got {:?}",
        kept.files
    );
    assert!(
        kept.files.contains(&"deps/sub/extra.tmp".to_string()),
        "got {:?}",
        kept.files
    );
    assert_eq!(
        fs::read_to_string(sub_dir.join("lib.txt")).unwrap(),
        "sub-local-edit"
    );
    assert!(sub_dir.join("extra.tmp").exists());
}

#[test]
fn keep_policy_ignores_nested_git_dir_and_deregistered_submodule() {
    let lib = LibFixture::new();
    let r = lib.add_repo("group", "nested");
    lib.advance(&r, "tracked.txt", "v2", "advance");

    // 1. Real nested git repository (.git directory).
    let nested = r.repo.join("nested_repo");
    git(&r.repo, &["init", "-q", nested.to_str().unwrap()]);
    fs::write(nested.join("keep.txt"), "nested").unwrap();

    // 2. Directory with a .git file pointing to a real bare gitdir (deregistered submodule).
    let mod_gitdir = r.repo.join(".git/modules/dereg");
    git(
        &r.repo,
        &["init", "-q", "--bare", mod_gitdir.to_str().unwrap()],
    );
    let dereg = r.repo.join("dereg");
    fs::create_dir(&dereg).unwrap();
    fs::write(dereg.join(".git"), "gitdir: ../.git/modules/dereg\n").unwrap();
    fs::write(dereg.join("keep.txt"), "dereg").unwrap();

    let report = lib.run_keep(BTreeMap::new(), true);
    let row = &report.results[0];
    assert!(row.error.is_none(), "{:?}", row.error);
    assert!(row.kept.is_none(), "unexpected kept: {:?}", row.kept);
    assert_eq!(
        fs::read_to_string(r.repo.join("tracked.txt")).unwrap(),
        "v2"
    );
    assert!(nested.join("keep.txt").exists());
    assert!(dereg.join("keep.txt").exists());
}

#[test]
fn keep_policy_ignores_remote_force_push_and_stops_on_local_unpushed_commit() {
    let lib = LibFixture::new();
    let r = lib.add_repo("group", "history");
    lib.advance(&r, "tracked.txt", "v2", "second");
    // Sync to v2 first.
    let synced = lib.run_keep(BTreeMap::new(), true);
    assert!(synced.results[0].kept.is_none());

    // Remote rewrites history (force-push back to initial commit).
    git(&r.seed, &["reset", "--hard", "HEAD~1"]);
    fs::write(r.seed.join("tracked.txt"), "rewritten").unwrap();
    git(&r.seed, &["commit", "-am", "rewritten"]);
    git(&r.seed, &["push", "--force", "origin", "main"]);

    // No local unpushed commits -> MUST NOT stop.
    let report = lib.run_keep(BTreeMap::new(), true);
    let row = &report.results[0];
    assert!(row.error.is_none(), "{:?}", row.error);
    assert!(row.kept.is_none(), "unexpected kept: {:?}", row.kept);
    assert_eq!(
        fs::read_to_string(r.repo.join("tracked.txt")).unwrap(),
        "rewritten"
    );

    // Actual local unpushed commit -> MUST stop with unpushed_commits == 1.
    fs::write(r.repo.join("local.txt"), "mine").unwrap();
    git(&r.repo, &["add", "local.txt"]);
    git(&r.repo, &["commit", "-m", "local unpushed"]);
    let local_head = git(&r.repo, &["rev-parse", "HEAD"]);

    let stopped = lib.run_keep(BTreeMap::new(), true);
    let kept = stopped.results[0].kept.as_ref().expect("expected kept");
    assert_eq!(kept.unpushed_commits, 1);
    assert_eq!(git(&r.repo, &["rev-parse", "HEAD"]), local_head);

    // Unpushed commit on a non-HEAD branch: stops when sync_all_branches=true,
    // does NOT stop when sync_all_branches=false.
    git(&r.repo, &["reset", "--hard", "HEAD~1"]);
    git(&r.repo, &["checkout", "-b", "side"]);
    fs::write(r.repo.join("side.txt"), "side").unwrap();
    git(&r.repo, &["add", "side.txt"]);
    git(&r.repo, &["commit", "-m", "side commit"]);
    git(&r.repo, &["checkout", "main"]);

    let stop_all = lib.run_keep(BTreeMap::new(), true);
    assert_eq!(
        stop_all.results[0].kept.as_ref().unwrap().unpushed_commits,
        1
    );
    let allow_one = lib.run_keep(BTreeMap::new(), false);
    assert!(allow_one.results[0].kept.is_none());

    // Unborn HEAD with an unpushed commit on another local branch still stops when sync_all_branches=true.
    git(&r.repo, &["checkout", "--orphan", "empty-orphan"]);
    git(&r.repo, &["rm", "-rf", "."]);
    let stop_unborn = lib.run_keep(BTreeMap::new(), true);
    assert_eq!(
        stop_unborn.results[0]
            .kept
            .as_ref()
            .expect("expected kept on unborn HEAD with side branch")
            .unpushed_commits,
        1
    );
}

#[test]
fn keep_policy_one_stopped_repo_does_not_block_others() {
    let lib = LibFixture::new();
    let dirty = lib.add_repo("group", "dirty");
    let clean = lib.add_repo("group", "clean");
    lib.advance(&dirty, "tracked.txt", "v2", "dirty remote");
    lib.advance(&clean, "tracked.txt", "v2", "clean remote");
    fs::write(dirty.repo.join(".env"), "KEEP=1").unwrap();

    let report = lib.run_keep(BTreeMap::new(), true);
    let dirty_row = report
        .results
        .iter()
        .find(|x| x.repo.name == "dirty")
        .unwrap();
    let clean_row = report
        .results
        .iter()
        .find(|x| x.repo.name == "clean")
        .unwrap();
    assert!(dirty_row.kept.is_some());
    assert!(dirty.repo.join(".env").exists());
    assert!(clean_row.kept.is_none());
    assert_eq!(
        fs::read_to_string(clean.repo.join("tracked.txt")).unwrap(),
        "v2"
    );
    assert_eq!(clean_row.commits.len(), 1);
}

#[test]
fn keep_policy_re_stops_when_new_file_appears_after_approval() {
    let lib = LibFixture::new();
    let r = lib.add_repo("group", "approval");
    lib.advance(&r, "tracked.txt", "v2", "advance");
    fs::write(r.repo.join(".env"), "A=1").unwrap();

    let first = lib.run_keep(BTreeMap::new(), true);
    let h1 = first.results[0].kept.as_ref().unwrap().hash.clone();

    // New file appears before approved rerun.
    fs::write(r.repo.join("extra.txt"), "B=2").unwrap();
    let mut approved = BTreeMap::new();
    approved.insert(path::identity(&r.repo), h1.clone());

    let second = lib.run_keep(approved, true);
    let kept2 = second.results[0].kept.as_ref().expect("must stop again");
    assert_ne!(kept2.hash, h1);
    assert!(r.repo.join(".env").exists());
    assert!(r.repo.join("extra.txt").exists());

    // Approve the new hash -> wipes both and mirrors.
    let mut approved2 = BTreeMap::new();
    approved2.insert(path::identity(&r.repo), kept2.hash.clone());
    let third = lib.run_keep(approved2, true);
    assert!(third.results[0].kept.is_none());
    assert!(!r.repo.join(".env").exists());
    assert!(!r.repo.join("extra.txt").exists());
    assert_eq!(
        fs::read_to_string(r.repo.join("tracked.txt")).unwrap(),
        "v2"
    );
}

#[test]
fn stopped_repo_preserves_received_commits_after_approval_in_result_and_progress() {
    let lib = LibFixture::new();
    let r = lib.add_repo("group", "commits");
    lib.advance(&r, "f1.txt", "1", "first new commit");
    lib.advance(&r, "f2.txt", "2", "second new commit");
    fs::write(r.repo.join(".env"), "HOLD=1").unwrap();

    let first = lib.run_keep(BTreeMap::new(), true);
    let stopped = &first.results[0];
    let kept = stopped.kept.as_ref().expect("expected stopped");
    assert_eq!(stopped.commits.len(), 2);

    let mut approved = BTreeMap::new();
    approved.insert(path::identity(&r.repo), kept.hash.clone());
    let completed = Mutex::new(Vec::new());
    let second = lib.run_keep_with_progress(approved, true, |p| {
        if let Progress::Completed { result, .. } = p {
            completed.lock().unwrap().push(*result);
        }
    });

    let final_row = &second.results[0];
    assert!(final_row.kept.is_none());
    assert_eq!(final_row.commits.len(), 2);
    assert_eq!(final_row.diagnostic, Diagnostic::Updated);
    assert_eq!(final_row.status(), "updated");

    let events = completed.into_inner().unwrap();
    assert_eq!(events.len(), 1);
    assert!(events[0].kept.is_none());
    assert_eq!(events[0].commits.len(), 2);
    assert_eq!(events[0].diagnostic, Diagnostic::Updated);
}

#[test]
fn default_run_options_wipe_without_stopping() {
    let lib = LibFixture::new();
    let r = lib.add_repo("group", "cli");
    lib.advance(&r, "tracked.txt", "v2", "advance");
    fs::write(r.repo.join(".env"), "GONE=1").unwrap();
    fs::write(r.repo.join("untracked.txt"), "GONE=2").unwrap();

    let report = runner::run(
        &lib.root,
        &Selection::default(),
        false,
        Format::None,
        &lib.cancel,
        |c| {
            c.default_options.mode = Some(SyncMode::ForceMirror);
            c.default_options.clean_untracked = true;
            Ok(())
        },
        |_| {},
    )
    .unwrap();
    let row = &report.results[0];
    assert!(row.error.is_none(), "{:?}", row.error);
    assert!(row.kept.is_none());
    assert!(!r.repo.join(".env").exists());
    assert!(!r.repo.join("untracked.txt").exists());
    assert_eq!(
        fs::read_to_string(r.repo.join("tracked.txt")).unwrap(),
        "v2"
    );
}

#[test]
fn app_settings_old_and_new_fields_round_trip() {
    let temp = tempdir().unwrap();
    let old_file = temp.path().join("old.json");
    config::save_json(
        &old_file,
        &serde_json::json!({
            "sidebarRatio": 0.25,
            "detailRatio": 0.35,
            "forceMirrorAcknowledged": true,
            "collapsedCategories": ["Tools"]
        }),
    )
    .unwrap();
    let old: AppSettings = config::read_json(&old_file).unwrap().unwrap();
    assert!(old.force_mirror_acknowledged);
    assert_eq!(old.sidebar_ratio, Some(0.25));
    assert_eq!(old.detail_ratio, Some(0.35));
    assert_eq!(old.collapsed_categories, vec!["Tools"]);
    assert_eq!(old.map_view, None);
    assert_eq!(old.map_sort, None);
    assert_eq!(old.panel_wide, None);
    assert!(old.panel_folds.is_empty());

    let new_file = temp.path().join("new.json");
    let settings = AppSettings {
        map_view: Some("changed".into()),
        map_sort: Some("changed".into()),
        panel_wide: Some(true),
        panel_folds: vec!["ops".into(), "info".into()],
        force_mirror_acknowledged: true,
        collapsed_categories: vec!["Plugins".into()],
        ..Default::default()
    };
    config::save_json(&new_file, &settings).unwrap();
    let loaded: AppSettings = config::read_json(&new_file).unwrap().unwrap();
    assert_eq!(loaded.map_view.as_deref(), Some("changed"));
    assert_eq!(loaded.map_sort.as_deref(), Some("changed"));
    assert_eq!(loaded.panel_wide, Some(true));
    assert_eq!(loaded.panel_folds, vec!["ops", "info"]);
    assert!(loaded.force_mirror_acknowledged);
    assert_eq!(loaded.collapsed_categories, vec!["Plugins"]);
}

#[test]
fn run_state_without_kept_deserializes_and_stale_lock_status_unchanged() {
    let old: RepoResult = serde_json::from_value(serde_json::json!({
        "diagnostic": "StaleLockRemoved"
    }))
    .unwrap();
    assert!(old.kept.is_none());
    assert_eq!(old.status(), "warning");

    let empty = KeptFiles::default();
    assert!(empty.is_empty());
    assert_eq!(empty.total_files(), 0);
}
