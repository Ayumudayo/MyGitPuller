use crate::{
    config::LibraryConfig,
    inventory::Inventory,
    path,
    platform::{Cancellation, GitExecutable, NamedMutex},
    report::{self, Format, Report},
    sync::{RepoResult, Selection, sync_one},
};
use anyhow::Result;
use std::{
    collections::BTreeMap,
    path::Path,
    sync::{
        atomic::{AtomicUsize, Ordering},
        mpsc,
    },
    time::Duration,
};

#[derive(Debug, Clone)]
pub enum Progress {
    Mode(crate::SyncMode),
    Found(usize),
    Started(String),
    Completed(usize, usize, String),
}
pub fn run(
    root: &Path,
    selection: &Selection,
    dry: bool,
    format: Format,
    cancel: &Cancellation,
    configure: impl Fn(&mut LibraryConfig) -> Result<()>,
    progress: impl Fn(Progress) + Sync,
) -> Result<Report> {
    let root = dunce::canonicalize(root)?;
    let mut initial = LibraryConfig::load(&root)?;
    configure(&mut initial)?;
    let _guard = NamedMutex::acquire(
        "MyGitPuller_Root_",
        &root,
        initial.default_options.timeout(),
        cancel,
    )?;
    let mut conf = LibraryConfig::load(&root)?;
    configure(&mut conf)?;
    conf.default_options.validate()?;
    progress(Progress::Mode(conf.default_options.sync_mode()));
    let mut inv = Inventory::scan(&root, &conf.excluded_paths, false, cancel)?;
    let history = match report::state_history(&root, &inv.repos) {
        Ok(rows) => rows,
        Err(error) if !selection.retry_failed => {
            inv.warnings.push(error.to_string());
            Vec::new()
        }
        Err(error) => return Err(error),
    };
    let selected = selection.select(&inv.repos, &history)?;
    progress(Progress::Found(selected.len()));
    let mut report = Report {
        total: selected.len(),
        dry_run: dry,
        verbose: conf.default_options.verbose_report,
        ..Default::default()
    };
    if dry {
        report.warnings = inv.warnings;
        let options = &conf.default_options;
        let mut steps = vec![if options.sync_mode() == crate::SyncMode::ForceMirror {
            crate::git::FETCH.join(" ")
        } else {
            "fetch --all --recurse-submodules=no".into()
        }];
        match options.sync_mode() {
            crate::SyncMode::ForceMirror => {
                steps.push("verify refs/remotes/origin/HEAD".into());
                if options.clean_untracked {
                    steps.push("clean -fdx".into());
                }
                steps.push("checkout -f -B <default branch> <remote ref> --".into());
                steps.push("reset --hard <remote ref> --".into());
                if options.clean_untracked {
                    steps.push("clean -fdx".into());
                }
                if options.sync_all_branches {
                    steps.push("update-ref --stdin -z (mirror remote branch tips and prune local-only branches)".into());
                }
            }
            crate::SyncMode::SafeFastForward => {
                steps.push("pull --ff-only --recurse-submodules=no".into())
            }
            crate::SyncMode::FetchOnly => (),
        }
        for r in selected {
            let mut messages = steps.clone();
            if options.sync_mode() != crate::SyncMode::FetchOnly
                && r.path.join(".gitmodules").try_exists()?
            {
                messages.push("submodule sync --recursive".into());
                messages.push(format!(
                    "submodule update --recursive{}{}",
                    if options.init_missing_submodules {
                        " --init"
                    } else {
                        ""
                    },
                    if options.sync_mode() == crate::SyncMode::ForceMirror {
                        " --force"
                    } else {
                        ""
                    }
                ));
                messages.push(
                    "fetch initialized submodule remotes and inspect recursive status".into(),
                );
            }
            report.results.push(RepoResult {
                repo: r,
                messages,
                ..Default::default()
            })
        }
        return Ok(report);
    }
    inv.prepare(&conf, cancel)?;
    report.warnings = inv.warnings;
    if selected.is_empty() {
        report::telemetry(&report)?;
        return Ok(report);
    }
    let exe = GitExecutable::resolve()?;
    let started = chrono::Utc::now();
    let mut merged: BTreeMap<_, _> = history
        .into_iter()
        .map(|r| (path::identity(&r.repo.path), r))
        .collect();
    let checkpoint = |rows: &BTreeMap<String, RepoResult>, status: &str, latest: Option<&Path>| {
        report::save_state(
            &root,
            inv.repos.len(),
            &rows.values().cloned().collect::<Vec<_>>(),
            status,
            started,
            latest,
        )
    };
    checkpoint(&merged, "running", None)?;
    let next = AtomicUsize::new(0);
    std::thread::scope(|scope| -> Result<()> {
        let (tx, rx) = mpsc::channel();
        let repos = &selected;
        let exe = &exe;
        let opts = &conf.default_options;
        let next = &next;
        let progress = &progress;
        let root = &root;
        for _ in 0..selected.len().min(opts.max_degree_of_parallelism as usize) {
            let tx = tx.clone();
            scope.spawn(move || {
                while !cancel.is_canceled() {
                    let Some(repo) = repos.get(next.fetch_add(1, Ordering::Relaxed)) else {
                        break;
                    };
                    progress(Progress::Started(repo.name.clone()));
                    let result = sync_one(root, repo, opts, exe, cancel);
                    if tx.send(result).is_err() {
                        break;
                    }
                }
            });
        }
        drop(tx);
        let mut last = std::time::Instant::now();
        for row in rx {
            merged.insert(path::identity(&row.repo.path), row.clone());
            report.results.push(row);
            let done = report.results.len();
            progress(Progress::Completed(
                done,
                report.total,
                report.results[done - 1].repo.name.clone(),
            ));
            if last.elapsed() > Duration::from_secs(2) {
                if let Err(e) = checkpoint(&merged, "running", None) {
                    cancel.cancel();
                    return Err(e);
                }
                last = std::time::Instant::now();
            }
        }
        Ok(())
    })?;
    report.was_canceled = cancel.is_canceled();
    report.results.sort_by_key(|r| path::identity(&r.repo.path));
    report::telemetry(&report)?;
    report::write(
        &root,
        &mut report,
        format,
        conf.default_options.keep_reports,
    )?;
    let status = if report.was_canceled {
        "canceled"
    } else if report.results.iter().any(|x| x.error.is_some()) {
        "failed"
    } else {
        "completed"
    };
    checkpoint(&merged, status, report.latest.as_deref())?;
    Ok(report)
}
