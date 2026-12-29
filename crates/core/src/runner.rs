use crate::{
    config::LibraryConfig,
    inventory::Inventory,
    path,
    platform::{Cancellation, GitExecutable, NamedMutex},
    report::{self, Format, Report},
    sync::{CleanPolicy, DiskGate, RepoResult, Selection, SyncStep, sync_one_internal},
};
use anyhow::Result;
use std::{
    collections::{BTreeMap, BTreeSet},
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicUsize, Ordering},
        mpsc,
    },
    time::Duration,
};

#[derive(Debug, Clone, Default)]
pub struct RunOptions {
    pub compute_ahead_behind: bool,
    pub clean_policy: CleanPolicy,
}

#[derive(Debug, Clone)]
pub enum Progress {
    Mode(crate::SyncMode),
    /// Repositories discovered so far while the library is being walked.
    Discovering(usize),
    Found(usize),
    Started {
        path: PathBuf,
        name: String,
    },
    Step {
        path: PathBuf,
        name: String,
        step: SyncStep,
    },
    Completed {
        done: usize,
        total: usize,
        result: Box<RepoResult>,
    },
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
    run_with_options(
        root,
        selection,
        dry,
        format,
        RunOptions::default(),
        cancel,
        configure,
        progress,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn run_with_options(
    root: &Path,
    selection: &Selection,
    dry: bool,
    format: Format,
    run_opts: RunOptions,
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
    let mut scan_exclusions = conf.excluded_paths.clone();
    scan_exclusions.extend(selection.extra_excludes.iter().cloned());
    let scan_exclusions = path::exclusions(&scan_exclusions)?;
    let mut inv = Inventory::scan_with_progress(&root, &scan_exclusions, false, cancel, &|p| {
        if let crate::inventory::ScanProgress::Discovered(n) = p {
            progress(Progress::Discovering(n));
        }
    })?;
    let temporary: Vec<_> = path::exclusions(&selection.extra_excludes)?
        .iter()
        .map(|p| root.join(p))
        .collect();
    let permanent: Vec<_> = conf.excluded_paths.iter().map(|p| root.join(p)).collect();
    let temporarily_skipped = |repo: &Path| {
        let overlaps = |rule: &PathBuf| {
            path::starts_with_identity(repo, rule) || path::starts_with_identity(rule, repo)
        };
        !temporary.is_empty()
            && path::strip_identity_prefix(repo, &root)
                .is_some_and(|rel| !rel.as_os_str().is_empty())
            && temporary.iter().any(overlaps)
            && !permanent.iter().any(overlaps)
    };
    let history = match report::state_history_preserving(&root, &inv.repos, temporarily_skipped) {
        Ok(rows) => rows,
        Err(error) if !selection.retry_failed => {
            inv.warnings.push(error.to_string());
            Vec::new()
        }
        Err(error) => return Err(error),
    };
    let selected = selection.select(&inv.repos, &history)?;
    let hdd = crate::platform::has_seek_penalty(&root) == Some(true);
    let configured_workers = conf.default_options.max_degree_of_parallelism.max(1) as usize;
    let effective_workers = if hdd {
        configured_workers.min(4)
    } else {
        configured_workers
    };
    let run_started = std::time::Instant::now();
    tracing::info!(
        root = %root.display(),
        mode = ?conf.default_options.sync_mode(),
        selected = selected.len(),
        dry_run = dry,
        configured_workers,
        effective_workers,
        hdd,
        retry_failed = selection.retry_failed,
        "sync run started"
    );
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
            "ls-remote --symref (resolve remote HEAD and advertised refs); fetch branches and reconcile remote tags".into()
        } else {
            "fetch --all --recurse-submodules=no".into()
        }];
        match options.sync_mode() {
            crate::SyncMode::ForceMirror => {
                steps.push("verify fetched default branch against advertised HEAD".into());
                if !options.clean_untracked {
                    steps.push("check untracked and ignored paths against the target tree".into());
                }
                steps.push(
                    "checkout -f -B <default branch> --no-recurse-submodules <remote ref> --"
                        .into(),
                );
                steps.push("reset --hard --no-recurse-submodules <remote ref> --".into());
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
                if options.sync_mode() == crate::SyncMode::ForceMirror {
                    messages.push("submodule sync --recursive".into());
                    messages.push(format!(
                        "submodule update --recursive{} --force",
                        if options.init_missing_submodules {
                            " --init"
                        } else {
                            ""
                        }
                    ));
                } else {
                    messages.push("submodule update --recursive".into());
                }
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
    let library_total = inv.repos.len()
        + history
            .iter()
            .filter(|row| temporarily_skipped(&row.repo.path))
            .count();
    let mut merged: BTreeMap<_, _> = history
        .into_iter()
        .map(|r| (path::identity(&r.repo.path), r))
        .collect();
    let checkpoint = |rows: &BTreeMap<String, RepoResult>, status: &str, latest: Option<&Path>| {
        report::save_state(
            &root,
            library_total,
            &rows.values().cloned().collect::<Vec<_>>(),
            status,
            started,
            latest,
        )
    };
    checkpoint(&merged, "running", None)?;
    let next = AtomicUsize::new(0);
    let disk_gate = hdd.then(|| DiskGate::new(2));
    std::thread::scope(|scope| -> Result<()> {
        let (tx, rx) = mpsc::channel();
        let repos = &selected;
        let exe = &exe;
        let opts = &conf.default_options;
        let next = &next;
        let progress = &progress;
        let root = &root;
        let disk_gate = disk_gate.as_ref();
        let compute_ahead_behind = run_opts.compute_ahead_behind;
        let clean_policy = &run_opts.clean_policy;
        for _ in 0..selected.len().min(effective_workers) {
            let tx = tx.clone();
            scope.spawn(move || {
                while !cancel.is_canceled() {
                    let Some(repo) = repos.get(next.fetch_add(1, Ordering::Relaxed)) else {
                        break;
                    };
                    progress(Progress::Started {
                        path: repo.path.clone(),
                        name: repo.name.clone(),
                    });
                    let result = sync_one_internal(
                        root,
                        repo,
                        opts,
                        exe,
                        cancel,
                        disk_gate,
                        compute_ahead_behind,
                        clean_policy,
                        &|step| {
                            progress(Progress::Step {
                                path: repo.path.clone(),
                                name: repo.name.clone(),
                                step,
                            });
                        },
                    );
                    if tx.send(result).is_err() {
                        break;
                    }
                }
            });
        }
        drop(tx);
        let mut last = std::time::Instant::now();
        for mut row in rx {
            if let Some(err) = &row.error {
                tracing::error!(
                    repo = %row.repo.name,
                    path = %row.repo.path.display(),
                    diagnostic = ?row.diagnostic,
                    elapsed_ms = row.elapsed_ms,
                    error = %err,
                    "repository sync failed"
                );
            } else if matches!(
                row.diagnostic,
                crate::sync::Diagnostic::Warning
                    | crate::sync::Diagnostic::StaleLockRemoved
                    | crate::sync::Diagnostic::Canceled
            ) {
                tracing::warn!(
                    repo = %row.repo.name,
                    diagnostic = ?row.diagnostic,
                    elapsed_ms = row.elapsed_ms,
                    "repository sync finished with warning"
                );
            } else {
                tracing::debug!(
                    repo = %row.repo.name,
                    diagnostic = ?row.diagnostic,
                    new_commits = row.new_commits_count(),
                    elapsed_ms = row.elapsed_ms,
                    "repository sync completed"
                );
            }
            let id = path::identity(&row.repo.path);
            if row.error.is_none()
                && let Some(prev) = merged.get(&id)
                && prev.kept.is_some()
                && !prev.commits.is_empty()
            {
                let mut seen: BTreeSet<String> = row.commits.iter().cloned().collect();
                for commit in &prev.commits {
                    if seen.insert(commit.clone()) {
                        row.commits.push(commit.clone());
                    }
                }
                if !row.commits.is_empty() && row.diagnostic == crate::sync::Diagnostic::Clean {
                    row.diagnostic = crate::sync::Diagnostic::Updated;
                }
            }
            merged.insert(id, row.clone());
            report.results.push(row.clone());
            let done = report.results.len();
            progress(Progress::Completed {
                done,
                total: report.total,
                result: Box::new(row),
            });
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
    let telemetry = report::telemetry(&report);
    let written = report::write(
        &root,
        &mut report,
        format,
        conf.default_options.keep_reports,
    );
    let status = if report.was_canceled {
        "canceled"
    } else if merged.values().any(|x| x.error.is_some()) {
        "failed"
    } else {
        "completed"
    };
    checkpoint(&merged, status, report.latest.as_deref())?;
    written?;
    telemetry?;
    let failed = report.results.iter().filter(|x| x.error.is_some()).count();
    let updated = report
        .results
        .iter()
        .filter(|x| x.error.is_none() && x.new_commits_count() > 0)
        .count();
    tracing::info!(
        root = %root.display(),
        total = report.total,
        succeeded = report.results.len().saturating_sub(failed),
        updated,
        failed,
        canceled = report.was_canceled,
        elapsed_ms = run_started.elapsed().as_millis() as u64,
        "sync run completed"
    );
    Ok(report)
}
