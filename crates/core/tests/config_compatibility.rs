#![cfg(windows)]
use mygitpuller_core::{
    config::{self, AppSettings, LibraryConfig, RollbackManifest},
    platform::{Cancellation, NamedMutex},
};
use std::{
    fs::{self, OpenOptions},
    os::windows::fs::OpenOptionsExt,
    path::PathBuf,
    sync::{Arc, Barrier},
    thread,
    time::{Duration, Instant},
};
use tempfile::tempdir;
#[test]
fn racing_manifest_writers_preserve_full_union_and_exclude_tempfiles() {
    let d = tempdir().unwrap();
    let barrier = Arc::new(Barrier::new(9));
    let c = Cancellation::new().unwrap();
    thread::scope(|s| {
        for n in 0..8 {
            let b = barrier.clone();
            let root = d.path();
            let c = c.clone();
            s.spawn(move || {
                b.wait();
                config::preserve_exclusions(
                    root,
                    &[format!("category/{n}")],
                    Duration::from_secs(10),
                    &c,
                )
                .unwrap();
            });
        }
        barrier.wait();
    });
    let file = config::state_path(d.path(), "rollback-exclusions-v1.json").unwrap();
    let value = config::read_json::<RollbackManifest>(&file)
        .unwrap()
        .unwrap();
    assert_eq!(value.excluded_paths.len(), 8);
    let prior = fs::read(&file).unwrap();
    config::preserve_exclusions(d.path(), &[], Duration::from_secs(1), &c).unwrap();
    assert_eq!(fs::read(&file).unwrap(), prior);
    assert!(
        !fs::read_dir(file.parent().unwrap())
            .unwrap()
            .flatten()
            .any(|e| e.path().extension().is_some_and(|e| e == "tmp"))
    );
}
#[test]
fn config_and_old_app_settings_round_trip_without_using_user_files() {
    let d = tempdir().unwrap();
    let root = d.path();
    let file = config::state_path(root, "config.json").unwrap();
    fs::create_dir_all(file.parent().unwrap()).unwrap();
    let doc = serde_json::json!({"libraryRoot":"old drive","categories":["Plugins"],"defaultOptions":{"syncAllBranches":false,"gitTimeoutMilliseconds":2000,"staleGitLockAge":"1.02:03:04.5000000"},"repositories":[null,{"name":"Repo","category":"Plugins","path":root.join("Plugins/Repo"),"remoteUrl":null}],"removedRepositories":[null,{"name":"Old","originalPath":root.join("Old"),"removedPath":root.join(".mygitpuller/removed/Old"),"category":"","removedAt":"2026-05-28T01:02:03+09:00"}],"futureProperty":23});
    let mut bytes = vec![0xef, 0xbb, 0xbf];
    bytes.extend(serde_json::to_vec(&doc).unwrap());
    fs::write(&file, bytes).unwrap();
    let c = LibraryConfig::load(root).unwrap();
    assert_eq!(c.repositories.len(), 1);
    assert_eq!(c.removed_repositories.len(), 1);
    assert_eq!(c.library_root, dunce::canonicalize(root).unwrap());
    assert_eq!(c.default_options.lock_age().unwrap().as_millis(), 93784500);
    c.save(&Cancellation::new().unwrap()).unwrap();
    let round = LibraryConfig::load(root).unwrap();
    assert_eq!(round.extra["futureProperty"], 23);
    assert_eq!(
        round.removed_repositories[0].removed_at,
        "2026-05-28T01:02:03+09:00"
    );
    let file = root.join("appsettings.json");
    config::save_json(
        &file,
        &serde_json::json!({"SelectedLibraryRoot":root,"RecentLibraryRoots":[root]}),
    )
    .unwrap();
    let mut app = config::read_json::<AppSettings>(&file).unwrap().unwrap();
    app.select(root);
    assert_eq!(app.recent_library_roots.len(), 1);
    assert_eq!(app.selected_library_root, Some(PathBuf::from(root)));
}
#[test]
fn invalid_exclusions_and_manifest_are_never_overwritten() {
    let d = tempdir().unwrap();
    let root = d.path();
    let file = config::state_path(root, "rollback-exclusions-v1.json").unwrap();
    fs::create_dir_all(file.parent().unwrap()).unwrap();
    let c = Cancellation::new().unwrap();
    for bad in [
        "null",
        "{}",
        "{",
        "{\"schemaVersion\":2,\"excludedPaths\":[]}",
        "{\"schemaVersion\":1,\"excludedPaths\":[\"../other\"]}",
    ] {
        fs::write(&file, bad).unwrap();
        assert!(
            config::preserve_exclusions(root, &["current".into()], Duration::from_secs(1), &c)
                .is_err()
        );
        assert_eq!(fs::read_to_string(&file).unwrap(), bad)
    }
}
#[test]
fn contended_manifest_file_and_coordination_mutex_can_be_canceled() {
    let d = tempdir().unwrap();
    let root = d.path();
    let dir = root.join(".mygitpuller");
    fs::create_dir(&dir).unwrap();
    for lock_file in [true, false] {
        let cancel = Cancellation::new().unwrap();
        let start = Instant::now();
        let file = lock_file.then(|| {
            OpenOptions::new()
                .create(true)
                .truncate(false)
                .write(true)
                .share_mode(0)
                .open(dir.join("rollback-exclusions-v1.json.lock"))
                .unwrap()
        });
        let lease = (!lock_file).then(|| {
            NamedMutex::acquire(
                r"Local\MyGitPuller_RollbackExclusions_v1_",
                root,
                Duration::from_secs(10),
                &cancel,
            )
            .unwrap()
        });
        thread::scope(|scope| {
            let token = cancel.clone();
            let t = scope.spawn(move || {
                config::preserve_exclusions(root, &["X".into()], Duration::from_secs(10), &token)
            });
            thread::sleep(Duration::from_millis(100));
            cancel.cancel();
            assert!(t.join().unwrap().is_err())
        });
        drop((file, lease));
        assert!(start.elapsed() < Duration::from_secs(3));
        assert!(!dir.join("rollback-exclusions-v1.json").exists())
    }
}

#[test]
fn partial_retry_keeps_legacy_counts_and_filters_removed_rows() {
    use mygitpuller_core::{inventory::Repository, report, sync::Diagnostic};
    let d = tempdir().unwrap();
    let root = d.path();
    let a = Repository {
        path: root.join("A"),
        name: "A".into(),
        ..Default::default()
    };
    let b = Repository {
        path: root.join("B"),
        name: "B".into(),
        ..Default::default()
    };
    let file = config::state_path(root, "run-state.json").unwrap();
    config::save_json(&file,&serde_json::json!({"repositoryResults":[
        {"path":a.path,"status":"updated","newCommitsCount":11,"completedAt":"2026-01-03T12:00:00Z"},
        {"path":b.path,"status":"failed","diagnostic":{"category":"networkTimeout","title":"timeout"}},
        {"path":root.join("archived"),"status":"failed"}
    ]})).unwrap();
    let repos = [a, b];
    let mut rows = report::state_history(root, &repos).unwrap();
    assert_eq!(rows.len(), 2);
    assert_eq!(rows[0].new_commits_count(), 11);
    assert_eq!(rows[1].diagnostic, Diagnostic::NetworkTimeout);
    rows[1].error = None;
    rows[1].diagnostic = Diagnostic::Clean;
    report::save_state(root, 2, &rows, "completed", chrono::Utc::now(), None).unwrap();
    let doc: serde_json::Value = config::read_json(&file).unwrap().unwrap();
    assert_eq!(doc["completedRepositories"], 2);
    assert_eq!(doc["totalRepositories"], 2);
    assert_eq!(doc["repositoryResults"][0]["newCommitsCount"], 11);
    let round = report::state_history(root, &repos).unwrap();
    assert_eq!(
        round[0].completed_at.to_rfc3339(),
        "2026-01-03T12:00:00+00:00"
    );
    assert!(round[1].error.is_none());
}

#[test]
fn unreadable_history_or_invalid_exclusions_never_replace_config() {
    let d = tempdir().unwrap();
    let root = d.path();
    let cancel = Cancellation::new().unwrap();
    let mut config = LibraryConfig::load(root).unwrap();
    assert_eq!(config.default_options.max_degree_of_parallelism, 6);
    config.excluded_paths = vec!["protected".into()];
    config.save(&cancel).unwrap();
    let file = config::state_path(root, "config.json").unwrap();
    let bytes = fs::read(&file).unwrap();
    let manifest = config::state_path(root, "rollback-exclusions-v1.json").unwrap();
    let handle = OpenOptions::new()
        .read(true)
        .share_mode(0)
        .open(&manifest)
        .unwrap();
    config.excluded_paths.clear();
    assert!(config.save(&cancel).is_err());
    assert_eq!(fs::read(&file).unwrap(), bytes);
    drop(handle);
    for invalid in [
        "./",
        "A/..",
        "../../B",
        "C:/repos",
        "/drive",
        "x/CON.log",
        r"\\server\share",
        "y/.. /x",
        "repo:stream",
        "folder/part.",
    ] {
        config.excluded_paths = vec![invalid.into()];
        assert!(config.save(&cancel).is_err(), "{invalid}");
        assert_eq!(fs::read(&file).unwrap(), bytes);
    }
    fs::write(&file, "[").unwrap();
    let message = format!("{:#}", LibraryConfig::load(root).unwrap_err());
    assert!(message.contains("config.json"));
    assert_eq!(fs::read(&file).unwrap(), b"[");
}
