use anyhow::{Context, Result};
use clap::{Args, Parser, Subcommand, ValueEnum};
use mygitpuller_core::{
    SyncMode,
    config::{AppSettings, LibraryConfig},
    inventory::Inventory,
    management,
    platform::{Cancellation, NamedMutex},
    report::Format,
    runner::{self, Progress},
    sync::Selection,
};
use mygitpuller_i18n::{Locale, LocalePreference, Text};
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
    #[arg(long, global = true)]
    root: Option<PathBuf>,
    #[arg(long,global=true,env="MYGITPULLER_LANG",value_parser=["auto","ko","en"])]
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
        #[arg(long)]
        json: bool,
        #[arg(long)]
        exclude: Vec<String>,
    },
    /// Clone into a library category.
    Add {
        url: String,
        #[arg(long, default_value = "")]
        category: String,
        #[arg(long)]
        name: Option<String>,
    },
    /// Move the selected checkout into the library archive.
    Remove { repo: String },
    /// Restore an archived checkout.
    Restore {
        repo: String,
        #[arg(long)]
        category: Option<String>,
        #[arg(long)]
        name: Option<String>,
    },
    /// Inspect repository locks, or remove proven orphan locks with --cleanup.
    Doctor {
        #[arg(long)]
        repo: Option<String>,
        #[arg(long)]
        cleanup: bool,
    },
}
#[derive(Args, Default, Debug, PartialEq)]
struct SyncArgs {
    #[arg(short='w',long,value_parser=clap::value_parser!(i64).range(1..=128))]
    workers: Option<i64>,
    #[arg(short='t',long,value_parser=parse_timeout)]
    timeout: Option<u64>,
    #[arg(long,value_enum,conflicts_with_all=["force_sync","no_pull"])]
    mode: Option<Mode>,
    #[arg(long, hide = true, conflicts_with = "no_pull")]
    force_sync: bool,
    #[arg(long, help = "Fetch only (legacy alias)")]
    no_pull: bool,
    #[arg(long, conflicts_with = "clean")]
    no_clean: bool,
    #[arg(long, hide = true)]
    clean: bool,
    #[arg(long, conflicts_with = "all_branches")]
    current_branch_only: bool,
    #[arg(long, hide = true)]
    all_branches: bool,
    #[arg(long, conflicts_with = "init_missing_submodules")]
    no_init_submodules: bool,
    #[arg(long, hide = true)]
    init_missing_submodules: bool,
    #[arg(long)]
    no_stale_lock_cleanup: bool,
    #[arg(long,value_parser=parse_minutes)]
    stale_lock_minutes: Option<u64>,
    #[arg(long)]
    dry_run: bool,
    #[arg(long, hide = true)]
    rescan: bool,
    #[arg(long)]
    repo: Vec<String>,
    #[arg(long)]
    category: Option<String>,
    #[arg(long)]
    retry_failed: bool,
    #[arg(long)]
    exclude: Vec<String>,
    #[arg(long, value_enum)]
    report: Option<ReportMode>,
    #[arg(long)]
    verbose_report: bool,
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
        c.excluded_paths.extend(self.exclude.iter().cloned());
    }
}
fn run(cli: Cli, cancel: Cancellation) -> Result<ExitCode> {
    use std::io::IsTerminal;
    let color = std::io::stdout().is_terminal() && std::env::var_os("NO_COLOR").is_none();
    let defaults = if cli.root.is_none() || cli.lang.is_none() {
        AppSettings::load()?
    } else {
        AppSettings::default()
    };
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
    if cli.command.is_some() && cli.legacy != SyncArgs::default() {
        use clap::CommandFactory;
        Cli::command()
            .error(
                clap::error::ErrorKind::ArgumentConflict,
                "Place sync options after the sync subcommand",
            )
            .exit();
    }
    match cli.command.unwrap_or(Action::Sync(cli.legacy)) {
        Action::Sync(args) => {
            let select = Selection {
                repositories: args.repo.iter().cloned().collect(),
                category: args.category.clone(),
                retry_failed: args.retry_failed,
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
                    Progress::Found(n) => match locale {
                        Locale::En => println!("Found {n} repositories."),
                        Locale::Ko => println!("저장소 {n}개를 찾았습니다."),
                    },
                    Progress::Completed(n, t, name) => {
                        if color {
                            println!("\x1b[36m[{n}/{t}]\x1b[0m {name}")
                        } else {
                            println!("[{n}/{t}] {name}")
                        }
                    }
                    Progress::Started(_) => (),
                },
            )?;
            for w in r.warnings {
                eprintln!("{}", mygitpuller_core::redact::redact(&w))
            }
            for x in &r.results {
                if let Some(e) = &x.error {
                    let m = locale.diagnostic(x.diagnostic);
                    eprintln!("{} · {}\n{}\n{e}", x.repo.name, m.title, m.action)
                }
                for msg in &x.messages {
                    println!("{}: {msg}", x.repo.name)
                }
                for c in x.commits.iter().take(10) {
                    println!("  ├─ {c}")
                }
                if x.commits.len() > 10 {
                    println!("  +{}", x.commits.len() - 10)
                }
            }
            if let Some(p) = r.latest {
                println!("{}", p.display())
            }
            if r.was_canceled {
                return Ok(ExitCode::from(130));
            }
            if r.results.iter().any(|r| r.error.is_some()) {
                return Ok(ExitCode::FAILURE);
            }
        }
        Action::Scan { json, exclude } => {
            let mut cfg = LibraryConfig::load(&root)?;
            cfg.excluded_paths.extend(exclude);
            let inv = Inventory::scan(&cfg.library_root, &cfg.excluded_paths, true, &cancel)?;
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
                eprintln!("{w}")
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
            for r in sel.select(&inv.repos, &[])? {
                let git = mygitpuller_core::inventory::safe_repository(&inv.root, &r.path)?;
                let _repo = NamedMutex::acquire(
                    "MyGitPuller_",
                    git.common_dir(),
                    c.default_options.timeout(),
                    &cancel,
                )?;
                println!("{}", r.path.display());
                for event in mygitpuller_core::locks::inspect(
                    &git,
                    c.default_options.lock_age()?,
                    cleanup,
                    &cancel,
                )? {
                    println!("{:?}\t{}", event.outcome, event.path.display());
                }
            }
        }
    }
    Ok(ExitCode::SUCCESS)
}
fn main() -> ExitCode {
    let cli = Cli::parse();
    let execute = || -> Result<ExitCode> {
        let token = Cancellation::new()?;
        let signal = token.clone();
        ctrlc::set_handler(move || signal.cancel())?;
        let result = run(cli, token.clone());
        if token.is_canceled() {
            Ok(ExitCode::from(130))
        } else {
            result
        }
    };
    execute().unwrap_or_else(|e| {
        eprintln!("{}", mygitpuller_core::redact::redact(&format!("{e:#}")));
        ExitCode::FAILURE
    })
}
