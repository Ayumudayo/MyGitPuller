use anyhow::{Context, Result};
use clap::{Args, Parser, Subcommand, ValueEnum};
use mygitpuller_core::{
    SyncMode,
    config::{AppSettings, LibraryConfig},
    inventory::Inventory,
    management,
    platform::{self, Cancellation, LockOutcome, NamedMutex},
    redact::redact,
    report::Format,
    runner::{self, Progress},
    sync::{Diagnostic, Selection},
};
use mygitpuller_i18n::{LocalePreference, Text};
use std::{path::PathBuf, process::ExitCode, str::FromStr};

#[derive(Clone, Copy, Debug, PartialEq, ValueEnum)]
enum Mode {
    ForceMirror,
    SafeFf,
    FetchOnly,
}
impl From<Mode> for SyncMode {
    fn from(m: Mode) -> Self {
        match m {
            Mode::ForceMirror => Self::ForceMirror,
            Mode::SafeFf => Self::SafeFastForward,
            Mode::FetchOnly => Self::FetchOnly,
        }
    }
}
#[derive(Clone, Copy, Debug, PartialEq, ValueEnum)]
enum ReportMode {
    Md,
    Json,
    Both,
    None,
}
impl From<ReportMode> for Format {
    fn from(m: ReportMode) -> Self {
        match m {
            ReportMode::Md => Self::Markdown,
            ReportMode::Json => Self::Json,
            ReportMode::Both => Self::Both,
            ReportMode::None => Self::None,
        }
    }
}
#[derive(Parser)]
#[command(
    name = "GitPuller",
    version,
    about = "Synchronize a local Git backup library. Force mirror discards local changes."
)]
struct Cli {
    /// Path to the repository library root (defaults to last GUI root)
    #[arg(long, global = true)]
    root: Option<PathBuf>,
    /// Output language for CLI messages
    #[arg(long, global = true, env = "MYGITPULLER_LANG", value_parser = ["auto", "ko", "en"])]
    lang: Option<String>,
    #[command(subcommand)]
    command: Option<Action>,
    #[command(flatten)]
    legacy: SyncArgs,
}
#[derive(Subcommand)]
enum Action {
    /// Fetch and synchronize repositories in the selected library.
    Sync(SyncArgs),
    /// Inspect the local inventory without fetching.
    Scan {
        /// Output detailed repository inventory as JSON
        #[arg(long)]
        json: bool,
        /// Relative path to exclude from this scan (repeatable)
        #[arg(long)]
        exclude: Vec<String>,
    },
    /// Clone into a library category.
    Add {
        /// Remote repository URL to clone
        url: String,
        /// Relative target category folder inside the library
        #[arg(long, default_value = "")]
        category: String,
        /// Optional checkout folder name (defaults to repository name from URL)
        #[arg(long)]
        name: Option<String>,
    },
    /// Move the selected checkout into the library archive.
    Remove {
        /// Repository name or full checkout path to archive
        repo: String,
    },
    /// Restore an archived checkout.
    Restore {
        /// Archived repository name or archive path to restore
        repo: String,
        /// Optional destination category relative to the library root
        #[arg(long)]
        category: Option<String>,
        /// Optional restored folder name
        #[arg(long)]
        name: Option<String>,
    },
    /// Inspect repository locks, or remove proven orphan locks with --cleanup.
    Doctor {
        /// Repository name or path to inspect (repeatable; defaults to all)
        #[arg(long)]
        repo: Vec<String>,
        /// Attempt exclusive lease removal of proven stale orphan locks
        #[arg(long)]
        cleanup: bool,
    },
}
#[derive(Args, Default, Debug, PartialEq)]
struct SyncArgs {
    /// Maximum concurrent repository workers (1..=128)
    #[arg(short = 'w', long, value_parser = clap::value_parser!(i64).range(1..=128))]
    workers: Option<i64>,
    /// Per-command Git timeout in seconds
    #[arg(short = 't', long, value_parser = parse_timeout)]
    timeout: Option<u64>,
    /// Synchronization mode (defaults to config or force-mirror)
    #[arg(long, value_enum, conflicts_with_all = ["force_sync", "no_pull"])]
    mode: Option<Mode>,
    #[arg(long, hide = true, conflicts_with = "no_pull")]
    force_sync: bool,
    /// Fetch only (legacy alias for --mode fetch-only)
    #[arg(long)]
    no_pull: bool,
    /// Keep untracked and ignored files during force-mirror sync
    #[arg(long, conflicts_with = "clean")]
    no_clean: bool,
    #[arg(long, hide = true)]
    clean: bool,
    /// Skip mirroring non-default branches and pruning local-only branches
    #[arg(long, conflicts_with = "all_branches")]
    current_branch_only: bool,
    #[arg(long, hide = true)]
    all_branches: bool,
    /// Do not pass --init when updating submodules
    #[arg(long, conflicts_with = "init_missing_submodules")]
    no_init_submodules: bool,
    #[arg(long, hide = true)]
    init_missing_submodules: bool,
    /// Disable automatic stale Git lock inspection and removal
    #[arg(long)]
    no_stale_lock_cleanup: bool,
    /// Minimum age in minutes before an unowned Git lock is eligible for cleanup
    #[arg(long, value_parser = parse_minutes)]
    stale_lock_minutes: Option<u64>,
    /// Preview planned Git commands without running them or writing state
    #[arg(long)]
    dry_run: bool,
    #[arg(long, hide = true)]
    rescan: bool,
    /// Select a specific repository by name or full path (repeatable)
    #[arg(long)]
    repo: Vec<String>,
    /// Synchronize only repositories inside this relative category
    #[arg(long)]
    category: Option<String>,
    /// Retry only repositories that failed in the previous saved run state
    #[arg(long)]
    retry_failed: bool,
    /// Exclude a relative path for this run only (repeatable; does not alter config)
    #[arg(long)]
    exclude: Vec<String>,
    /// Report format written into the library root
    #[arg(long, value_enum)]
    report: Option<ReportMode>,
    /// Include stdout/stderr command blocks inside generated reports
    #[arg(long)]
    verbose_report: bool,
    /// Number of timestamped reports to keep per format (0 keeps all)
    #[arg(long)]
    keep_reports: Option<usize>,
}

fn duration(s: &str, multiplier: f64, min: f64, max: f64) -> Result<u64, String> {
    let n = s.parse::<f64>().map_err(|e| e.to_string())? * multiplier;
    if !n.is_finite() || n < min || n > max {
        return Err("Duration is outside the supported range".into());
    }
    Ok(n.round() as u64)
}
fn parse_timeout(s: &str) -> Result<u64, String> {
    duration(s, 1000., 1., i32::MAX as f64)
}
fn parse_minutes(s: &str) -> Result<u64, String> {
    duration(s, 60000., 0., 3650. * 86400000.)
}
impl SyncArgs {
    fn merge(&self, c: &mut LibraryConfig) {
        let o = &mut c.default_options;
        if let Some(mode) = self.mode {
            o.mode = Some(mode.into())
        } else if self.no_pull {
            o.mode = Some(SyncMode::FetchOnly)
        } else if self.force_sync {
            o.mode = Some(SyncMode::ForceMirror)
        }
        if self.no_clean || self.clean {
            o.clean_untracked = self.clean
        }
        if self.current_branch_only || self.all_branches {
            o.sync_all_branches = self.all_branches
        }
        if self.no_init_submodules || self.init_missing_submodules {
            o.init_missing_submodules = self.init_missing_submodules
        }
        if self.no_stale_lock_cleanup {
            o.stale_git_lock_cleanup = false
        }
        if let Some(ms) = self.stale_lock_minutes {
            o.stale_git_lock_age = format!(
                "{}.{:02}:{:02}:{:02}.{:03}",
                ms / 86400000,
                (ms / 3600000) % 24,
                (ms / 60000) % 60,
                (ms / 1000) % 60,
                ms % 1000
            );
        }
        if let Some(n) = self.workers {
            o.max_degree_of_parallelism = n
        }
        if let Some(ms) = self.timeout {
            o.git_timeout_milliseconds = ms as i64
        }
        if let Some(n) = self.keep_reports {
            o.keep_reports = n
        }
        if self.verbose_report {
            o.verbose_report = true
        }
    }
}
fn load_defaults(cli: &Cli) -> Result<AppSettings> {
    load_defaults_with(cli, AppSettings::load, || {
        AppSettings::file().is_ok_and(|p| p.exists())
    })
}

/// `load`/`exists` are injected so tests never read the real user profile.
fn load_defaults_with(
    cli: &Cli,
    load: impl FnOnce() -> Result<AppSettings>,
    settings_file_exists: impl FnOnce() -> bool,
) -> Result<AppSettings> {
    if cli.root.is_some() && cli.lang.is_some() {
        return Ok(AppSettings::default());
    }
    match load() {
        Ok(settings) => Ok(settings),
        Err(err) if cli.root.is_some() => {
            if settings_file_exists() {
                eprintln!("{}", redact(&format!("Warning: {err:#}")));
            }
            Ok(AppSettings::default())
        }
        Err(err) => Err(err),
    }
}
fn run(cli: Cli, cancel: Cancellation) -> Result<ExitCode> {
    use std::io::IsTerminal;
    if cli.command.is_some() && cli.legacy != SyncArgs::default() {
        use clap::CommandFactory;
        Cli::command()
            .error(
                clap::error::ErrorKind::ArgumentConflict,
                "Place sync options after the sync subcommand",
            )
            .exit();
    }
    let color = std::io::stdout().is_terminal()
        && std::env::var_os("NO_COLOR").is_none()
        && platform::enable_ansi_stdout();
    let defaults = load_defaults(&cli)?;
    let locale = LocalePreference::from_str(
        cli.lang
            .as_deref()
            .or(defaults.language.as_deref())
            .unwrap_or("auto"),
    )
    .map_err(anyhow::Error::msg)?
    .resolve();
    let root = cli
        .root
        .or(defaults.selected_library_root)
        .with_context(|| locale.text(Text::SelectRootFirst))?;
    match cli.command.unwrap_or(Action::Sync(cli.legacy)) {
        Action::Sync(args) => {
            let select = Selection {
                repositories: args.repo.iter().cloned().collect(),
                category: args.category.clone(),
                retry_failed: args.retry_failed,
                extra_excludes: args.exclude.clone(),
            };
            let r = runner::run(
                &root,
                &select,
                args.dry_run,
                args.report.unwrap_or(ReportMode::Md).into(),
                &cancel,
                |c| {
                    args.merge(c);
                    Ok(())
                },
                |p| match p {
                    Progress::Mode(mode) => {
                        let key = match mode {
                            SyncMode::ForceMirror => Text::Force,
                            SyncMode::SafeFastForward => Text::Safe,
                            SyncMode::FetchOnly => Text::Fetch,
                        };
                        println!("{}", locale.text(key));
                    }
                    Progress::Found(n) => println!("{}", locale.found_repositories(n)),
                    Progress::Completed {
                        done: n,
                        total: t,
                        result,
                    } => {
                        let name = &result.repo.name;
                        if color {
                            println!("\x1b[36m[{n}/{t}]\x1b[0m {name}")
                        } else {
                            println!("[{n}/{t}] {name}")
                        }
                    }
                    Progress::Started { .. } | Progress::Step { .. } | Progress::Discovering(_) => {
                    }
                },
            )?;
            for w in &r.warnings {
                eprintln!("{}", redact(w))
            }
            for x in &r.results {
                if let Some(e) = &x.error {
                    let m = locale.diagnostic(x.diagnostic);
                    eprintln!(
                        "{} · {}\n{} — {}\n{e}",
                        x.repo.name, m.title, m.description, m.action
                    )
                } else if matches!(
                    x.diagnostic,
                    Diagnostic::Warning | Diagnostic::StaleLockRemoved
                ) {
                    let m = locale.diagnostic(x.diagnostic);
                    println!("{} · {}: {}", x.repo.name, m.title, m.description)
                }
                if !x.commits.is_empty() && x.messages.is_empty() && x.error.is_none() {
                    println!("{}", x.repo.name);
                }
                for msg in &x.messages {
                    println!("{}: {msg}", x.repo.name)
                }
                for c in x.commits.iter().take(10) {
                    println!("  ├─ {c}")
                }
                if x.commits.len() > 10 {
                    println!("{}", locale.more_commits(x.commits.len() - 10))
                }
            }
            let failed = r.results.iter().filter(|x| x.error.is_some()).count();
            let succeeded = r.results.len() - failed;
            let updated = r
                .results
                .iter()
                .filter(|x| x.error.is_none() && x.new_commits_count() > 0)
                .count();
            println!(
                "{}",
                locale.run_summary(r.total, succeeded, updated, failed, r.was_canceled)
            );
            if let Some(p) = &r.latest {
                println!("{}", p.display())
            }
            if r.was_canceled {
                return Ok(ExitCode::from(130));
            }
            if failed > 0 {
                return Ok(ExitCode::FAILURE);
            }
        }
        Action::Scan { json, exclude } => {
            let mut cfg = LibraryConfig::load(&root)?;
            cfg.excluded_paths.extend(exclude);
            let inv = Inventory::scan(&cfg.library_root, &cfg.excluded_paths, json, &cancel)?;
            if json {
                println!("{}", serde_json::to_string_pretty(&inv.repos)?)
            } else {
                println!("{}", locale.count(inv.repos.len()));
                for r in inv.repos {
                    println!(
                        "{}\t{}\t{}",
                        r.path.display(),
                        r.branch.as_deref().unwrap_or("—"),
                        r.head.as_deref().unwrap_or("—")
                    )
                }
            }
            for w in inv.warnings {
                eprintln!("{}", redact(&w))
            }
        }
        Action::Add {
            url,
            category,
            name,
        } => println!(
            "{}",
            management::clone_repo(&root, &url, &category, name.as_deref(), &cancel)?.display()
        ),
        Action::Remove { repo } => {
            println!("{}", management::remove(&root, &repo, &cancel)?.display())
        }
        Action::Restore {
            repo,
            category,
            name,
        } => println!(
            "{}",
            management::restore(&root, &repo, category.as_deref(), name.as_deref(), &cancel)?
                .display()
        ),
        Action::Doctor { repo, cleanup } => {
            let timeout = LibraryConfig::load(&root)?.default_options.timeout();
            let _root = NamedMutex::acquire("MyGitPuller_Root_", &root, timeout, &cancel)?;
            let c = LibraryConfig::load(&root)?;
            let inv = Inventory::scan(&c.library_root, &c.excluded_paths, false, &cancel)?;
            let sel = Selection {
                repositories: repo.into_iter().collect(),
                ..Default::default()
            };
            let mut any_locks = false;
            let mut incomplete = false;
            for r in sel.select(&inv.repos, &[])? {
                let git = mygitpuller_core::inventory::safe_repository(&inv.root, &r.path)?;
                let _repo = NamedMutex::acquire(
                    "MyGitPuller_",
                    git.common_dir(),
                    c.default_options.timeout(),
                    &cancel,
                )?;
                let events = mygitpuller_core::locks::inspect(
                    &git,
                    c.default_options.lock_age()?,
                    cleanup,
                    &cancel,
                )?;
                if events.is_empty() {
                    continue;
                }
                any_locks = true;
                println!("{}", r.path.display());
                for event in events {
                    if event.outcome == LockOutcome::IncompleteScan {
                        incomplete = true;
                    }
                    let outcome = locale.lock_outcome(event.outcome);
                    if let Some(detail) = event.detail {
                        println!("  {outcome}\t{}\t{detail}", event.path.display());
                    } else {
                        println!("  {outcome}\t{}", event.path.display());
                    }
                }
            }
            if !any_locks {
                println!("{}", locale.text(Text::NoLocksFound));
            }
            if incomplete {
                return Ok(ExitCode::FAILURE);
            }
        }
    }
    Ok(ExitCode::SUCCESS)
}
fn main() -> ExitCode {
    let cli = Cli::parse();
    let _log_guard = mygitpuller_core::logging::init(
        mygitpuller_core::logging::LogStream::Cli,
        AppSettings::load()
            .map(|s| s.effective_log_level())
            .unwrap_or_default(),
    )
    .ok();
    let command_name = match &cli.command {
        None | Some(Action::Sync(_)) => "sync",
        Some(Action::Scan { .. }) => "scan",
        Some(Action::Add { .. }) => "add",
        Some(Action::Remove { .. }) => "remove",
        Some(Action::Restore { .. }) => "restore",
        Some(Action::Doctor { .. }) => "doctor",
    };
    tracing::info!(
        version = env!("CARGO_PKG_VERSION"),
        command = command_name,
        "cli started"
    );
    let execute = || -> Result<ExitCode> {
        let token = Cancellation::new()?;
        let signal = token.clone();
        ctrlc::set_handler(move || signal.cancel())?;
        let result = run(cli, token.clone());
        if token.is_canceled() {
            tracing::warn!(command = command_name, "cli interrupted by signal");
            Ok(ExitCode::from(130))
        } else {
            result
        }
    };
    match execute() {
        Ok(code) => {
            tracing::info!(command = command_name, ?code, "cli finished");
            code
        }
        Err(e) => {
            let msg = redact(&format!("{e:#}"));
            tracing::error!(command = command_name, error = %msg, "cli failed");
            eprintln!("{msg}");
            ExitCode::FAILURE
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use clap::CommandFactory;

    #[test]
    fn every_visible_cli_flag_and_subcommand_arg_has_help_text() {
        let mut cmd = Cli::command();
        cmd.build();
        for arg in cmd
            .get_arguments()
            .filter(|a| !a.is_hide_set() && a.get_id() != "help" && a.get_id() != "version")
        {
            assert!(
                arg.get_help().is_some(),
                "Root argument --{} is missing help text",
                arg.get_id()
            );
        }
        for sub in cmd.get_subcommands() {
            for arg in sub
                .get_arguments()
                .filter(|a| !a.is_hide_set() && a.get_id() != "help")
            {
                assert!(
                    arg.get_help().is_some(),
                    "Subcommand {} arg {} is missing help text",
                    sub.get_name(),
                    arg.get_id()
                );
            }
        }
    }

    #[test]
    fn sync_args_merge_precedence_and_exclude_does_not_mutate_config() {
        let args = Cli::try_parse_from([
            "GitPuller",
            "sync",
            "--mode",
            "safe-ff",
            "-w",
            "4",
            "-t",
            "15",
            "--no-clean",
            "--current-branch-only",
            "--no-init-submodules",
            "--exclude",
            "scratch",
        ])
        .unwrap();
        let Action::Sync(sync_args) = args.command.unwrap() else {
            panic!("expected sync subcommand")
        };
        let mut cfg = LibraryConfig::default();
        cfg.excluded_paths.push("keep-me".into());
        sync_args.merge(&mut cfg);
        assert_eq!(cfg.default_options.sync_mode(), SyncMode::SafeFastForward);
        assert_eq!(cfg.default_options.max_degree_of_parallelism, 4);
        assert_eq!(cfg.default_options.git_timeout_milliseconds, 15_000);
        assert!(!cfg.default_options.clean_untracked);
        assert!(!cfg.default_options.sync_all_branches);
        assert!(!cfg.default_options.init_missing_submodules);
        assert_eq!(cfg.excluded_paths, vec!["keep-me"]);
        assert_eq!(sync_args.exclude, vec!["scratch"]);
    }

    #[test]
    fn parse_timeout_and_minutes_reject_invalid_values() {
        assert!(parse_timeout("NaN").is_err());
        assert!(parse_timeout("inf").is_err());
        assert!(parse_timeout("0").is_err());
        assert!(parse_timeout("-5").is_err());
        assert_eq!(parse_timeout("1.5").unwrap(), 1500);
        assert!(parse_minutes("-1").is_err());
        assert!(parse_minutes("NaN").is_err());
        assert_eq!(parse_minutes("2").unwrap(), 120_000);
    }

    #[test]
    fn load_defaults_falls_back_when_explicit_root_and_corrupt_settings() {
        let cli = Cli::try_parse_from(["GitPuller", "--root", r"C:\missing"]).unwrap();
        let settings = load_defaults_with(
            &cli,
            || anyhow::bail!("Invalid JSON: appsettings.json"),
            || true,
        )
        .unwrap();
        assert!(settings.selected_library_root.is_none());
        let without_root = Cli::try_parse_from(["GitPuller", "scan"]).unwrap();
        assert!(load_defaults_with(&without_root, || anyhow::bail!("corrupt"), || true).is_err());
        let mut saved = AppSettings::default();
        saved.select(std::path::Path::new(r"D:\lib"));
        let loaded = load_defaults_with(&without_root, || Ok(saved.clone()), || true).unwrap();
        assert!(loaded.selected_library_root.is_some());
    }
}
