use super::{Field, FormAction, FormTab, TabNote};
use crate::*;
use anyhow::{Context as _, Result, ensure};
use mygitpuller_core::{config, path as libpath, platform::NamedMutex};
use std::rc::Rc;
fn parse_exclusions_input(raw: &str, l: Locale) -> Result<Vec<String>> {
    let items: Vec<String> = if raw.trim_start().starts_with('[') {
        serde_json::from_str(raw).context(l.text(Text::InvalidExclusions))?
    } else {
        raw.split([',', '\r', '\n'])
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_owned)
            .collect()
    };
    libpath::exclusions(&items).context(l.text(Text::InvalidExclusions))
}

fn parse_ssh_mappings_input(
    raw: &str,
    l: Locale,
) -> Result<std::collections::BTreeMap<String, String>> {
    let map: std::collections::BTreeMap<String, String> = if raw.trim_start().starts_with('{') {
        serde_json::from_str(raw).context(l.text(Text::InvalidSshMapping))?
    } else {
        let mut parsed = std::collections::BTreeMap::new();
        for item in raw
            .split([',', '\r', '\n'])
            .map(str::trim)
            .filter(|s| !s.is_empty())
        {
            let (host, url) = item
                .split_once('=')
                .context(l.text(Text::InvalidSshMapping))?;
            let host = host.trim();
            let url = url.trim();
            ensure!(
                !host.is_empty() && !host.contains(['/', '\\', ' ']),
                "{}",
                l.text(Text::InvalidSshMapping)
            );
            parsed.insert(host.to_owned(), url.to_owned());
        }
        parsed
    };
    for (host, mapped) in &map {
        ensure!(
            !host.trim().is_empty() && !host.contains(['/', '\\']),
            "{}",
            l.text(Text::InvalidSshMapping)
        );
        let url = url::Url::parse(mapped).context(l.text(Text::InvalidSshMapping))?;
        ensure!(
            matches!(url.scheme(), "http" | "https") && url.host().is_some(),
            "{}",
            l.text(Text::InvalidSshMapping)
        );
    }
    Ok(map)
}

impl AppStore {
    pub fn settings_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        let busy = self.busy != BusyGate::Idle;
        let scanning_initial = busy && self.loaded.is_none();
        let config = self.loaded.as_ref().map(|d| d.config.clone());
        let lib_editable = !busy && config.is_some();
        let o = config
            .as_ref()
            .map(|c| c.default_options.clone())
            .unwrap_or_default();
        let lang_opts = vec![
            ("auto".into(), l.text(Text::LangAuto).into()),
            ("ko".into(), l.text(Text::LangKo).into()),
            ("en".into(), l.text(Text::LangEn).into()),
        ];
        let theme_opts = vec![
            ("system".into(), l.text(Text::ThemeSystem).into()),
            ("dark".into(), l.text(Text::ThemeDark).into()),
            ("light".into(), l.text(Text::ThemeLight).into()),
            (
                "high-contrast".into(),
                l.text(Text::ThemeHighContrast).into(),
            ),
        ];
        let terminal_opts = vec![
            ("ask".into(), l.text(Text::TerminalAsk).into()),
            ("Windows Terminal".into(), "Windows Terminal".into()),
            ("PowerShell".into(), "PowerShell".into()),
            ("PowerShell 7".into(), "PowerShell 7 (pwsh)".into()),
            ("Git Bash".into(), "Git Bash".into()),
        ];
        let scan_workers_text = self
            .settings
            .scan_workers
            .map(|n| n.to_string())
            .unwrap_or_default();
        let tabs = vec![
            FormTab {
                group: l.text(Text::AppSettingsSection).into(),
                label: l.text(Text::SettingsGeneralTab).into(),
                icon: IconName::Settings,
            },
            FormTab {
                group: l.text(Text::LibrarySettingsSection).into(),
                label: l.text(Text::SettingsSyncTab).into(),
                icon: IconName::Play,
            },
            FormTab {
                group: l.text(Text::LibrarySettingsSection).into(),
                label: l.text(Text::SettingsPerformanceTab).into(),
                icon: IconName::Lock,
            },
            FormTab {
                group: l.text(Text::LibrarySettingsSection).into(),
                label: l.text(Text::SettingsAdvancedTab).into(),
                icon: IconName::FileText,
            },
        ];
        let log_level_opts = vec![
            ("warn".into(), l.text(Text::LogLevelWarn).into()),
            ("info".into(), l.text(Text::LogLevelInfo).into()),
            ("debug".into(), l.text(Text::LogLevelDebug).into()),
        ];
        let log_level_help = l.text(Text::LogLevelHint).to_owned();
        let log_dir_display = mygitpuller_core::logging::log_dir()
            .map(|dir| dir.display().to_string())
            .unwrap_or_default();
        let mut fields = vec![
            Field::choice(
                l.text(Text::Language),
                self.settings.language.as_deref().unwrap_or("auto"),
                lang_opts,
            )
            .tab(0)
            .card(l.text(Text::SettingsDisplayCard)),
            Field::choice(
                l.text(Text::Theme),
                self.settings.theme.as_deref().unwrap_or("system"),
                theme_opts,
            )
            .tab(0)
            .card(l.text(Text::SettingsDisplayCard)),
            Field::choice(
                l.text(Text::Density),
                self.settings.table_density.as_deref().unwrap_or("default"),
                vec![
                    ("default".into(), l.text(Text::DensityDefault).into()),
                    ("compact".into(), l.text(Text::DensityCompact).into()),
                ],
            )
            .tab(0)
            .card(l.text(Text::SettingsDisplayCard)),
            Field::choice(
                l.text(Text::DefaultTerminal),
                self.settings.default_terminal.as_deref().unwrap_or("ask"),
                terminal_opts,
            )
            .tab(0)
            .card(l.text(Text::SettingsTerminalScanCard)),
            Field::text(l.text(Text::ScanWorkers), scan_workers_text)
                .tab(0)
                .card(l.text(Text::SettingsTerminalScanCard))
                .compact_input()
                .help(l.text(Text::ScanWorkersHint)),
            Field::toggle(
                l.text(Text::ShowAheadBehind),
                self.settings.show_ahead_behind.unwrap_or(false),
            )
            .tab(0)
            .card(l.text(Text::SettingsDisplayCard)),
            Field::choice(
                l.text(Text::LogLevel),
                self.settings.effective_log_level().as_str(),
                log_level_opts,
            )
            .tab(0)
            .card(l.text(Text::SettingsDiagnosticsCard))
            .help(log_level_help),
        ];
        if let Some(c) = &config {
            let mode_opts = vec![
                ("force-mirror".into(), l.text(Text::Force).into()),
                ("safe-ff".into(), l.text(Text::Safe).into()),
                ("fetch-only".into(), l.text(Text::Fetch).into()),
            ];
            let ssh_text = o
                .ssh_host_mappings
                .iter()
                .map(|(k, v)| format!("{k}={v}"))
                .collect::<Vec<_>>()
                .join(", ");
            let ro = !lib_editable;
            fields.extend([
                Field::choice(
                    l.text(Text::Mode),
                    match o.sync_mode() {
                        SyncMode::ForceMirror => "force-mirror",
                        SyncMode::SafeFastForward => "safe-ff",
                        SyncMode::FetchOnly => "fetch-only",
                    },
                    mode_opts,
                )
                .tab(1)
                .card(l.text(Text::SettingsSyncModeCard))
                .dynamic_help(move |mode| {
                    Some(match mode {
                        "safe-ff" => (l.text(Text::ModeSafeDesc).into(), false),
                        "fetch-only" => (l.text(Text::ModeFetchDesc).into(), false),
                        _ => (l.text(Text::ModeForceDesc).into(), true),
                    })
                })
                .disabled(ro),
                Field::toggle(l.text(Text::CleanUntracked), o.clean_untracked)
                    .tab(1)
                    .card(l.text(Text::SettingsWorktreeCard))
                    .help(l.text(Text::CleanUntrackedHint))
                    .enabled_when(7, "force-mirror")
                    .disabled(ro),
                Field::toggle(l.text(Text::AllBranches), o.sync_all_branches)
                    .tab(1)
                    .card(l.text(Text::SettingsWorktreeCard))
                    .enabled_when(7, "force-mirror")
                    .disabled(ro),
                Field::toggle(l.text(Text::InitSubmodules), o.init_missing_submodules)
                    .tab(1)
                    .card(l.text(Text::SettingsWorktreeCard))
                    .help(l.text(Text::ForceOnlyHint))
                    .enabled_when(7, "force-mirror")
                    .disabled(ro),
                Field::text(l.text(Text::Workers), o.max_degree_of_parallelism)
                    .tab(2)
                    .card(l.text(Text::SettingsConcurrencyCard))
                    .compact_input()
                    .disabled(ro),
                Field::text(l.text(Text::Timeout), o.timeout().as_secs_f64())
                    .tab(2)
                    .card(l.text(Text::SettingsConcurrencyCard))
                    .compact_input()
                    .disabled(ro),
                Field::toggle(l.text(Text::CleanStaleLocks), o.stale_git_lock_cleanup)
                    .tab(2)
                    .card(l.text(Text::SettingsLockCard))
                    .disabled(ro),
                Field::text(
                    l.text(Text::MinLockAgeMinutes),
                    o.lock_age().unwrap_or_default().as_secs_f64() / 60.,
                )
                .tab(2)
                .card(l.text(Text::SettingsLockCard))
                .compact_input()
                .enabled_when(13, "✓")
                .disabled(ro),
                Field::text(l.text(Text::Exclusions), c.excluded_paths.join(", "))
                    .tab(3)
                    .card(l.text(Text::SettingsExclusionsCard))
                    .help(l.text(Text::ExclusionsHint))
                    .disabled(ro),
                Field::text(l.text(Text::KeepReports), o.keep_reports)
                    .tab(3)
                    .card(l.text(Text::SettingsReportsCard))
                    .compact_input()
                    .disabled(ro),
                Field::toggle(l.text(Text::VerboseReport), o.verbose_report)
                    .tab(3)
                    .card(l.text(Text::SettingsReportsCard))
                    .disabled(ro),
                Field::text(l.text(Text::SshMappings), ssh_text)
                    .tab(3)
                    .card(l.text(Text::SettingsSshCard))
                    .help(l.text(Text::SshMappingsHint))
                    .disabled(ro),
            ]);
        }
        let has_config = config.is_some();
        // Appended last so the positional indices used by `submit` stay unchanged.
        let mut open_logs = Field::action(
            l.text(Text::OpenLogsFolder),
            l.text(Text::OpenFolder),
            IconName::FolderOpen,
            |_, _| {
                if let Ok(dir) = mygitpuller_core::logging::log_dir()
                    && let Err(e) = std::fs::create_dir_all(&dir)
                        .map_err(anyhow::Error::from)
                        .and_then(|_| mygitpuller_core::platform::open_folder(&dir))
                {
                    tracing::error!(path = %dir.display(), error = %e, "failed to open logs directory");
                }
            },
        )
        .tab(0)
        .card(l.text(Text::SettingsDiagnosticsCard));
        if !log_dir_display.is_empty() {
            open_logs = open_logs.help(log_dir_display);
        }
        fields.push(open_logs);
        let tab_note: Option<TabNote> = if scanning_initial || !has_config {
            Some(Rc::new(move |tab| {
                (tab > 0).then(|| l.text(Text::LibrarySettingsPending).into())
            }))
        } else if busy {
            Some(Rc::new(move |tab| {
                (tab > 0).then(|| l.text(Text::LibrarySettingsReadOnly).into())
            }))
        } else {
            None
        };
        self.form_with_tabs(
            FormAction {
                title: l.text(Text::Settings),
                ok: l.text(Text::Save),
                danger: false,
            },
            fields,
            tabs,
            tab_note,
            None,
            Rc::new(move |v, s, w, cx| {
                let mut settings = s.settings.clone();
                let file = s.settings_file.clone();
                let scan_workers_raw = v[4].trim();
                let scan_workers = if scan_workers_raw.is_empty() {
                    None
                } else {
                    Some(
                        scan_workers_raw
                            .parse::<usize>()
                            .ok()
                            .filter(|n| (1..=64).contains(n))
                            .context(l.text(Text::InvalidScanWorkers))?,
                    )
                };
                let ahead_enabled_now =
                    (v[5] == "✓") && !s.settings.show_ahead_behind.unwrap_or(false);
                settings.language = Some(v[0].clone());
                settings.theme = Some(v[1].clone());
                settings.table_density = Some(v[2].clone());
                settings.default_terminal = if v[3] == "ask" {
                    None
                } else {
                    Some(v[3].clone())
                };
                settings.scan_workers = scan_workers;
                settings.show_ahead_behind = Some(v[5] == "✓");
                settings.log_level = Some(v[6].clone());
                if lib_editable
                    && s.busy == BusyGate::Idle
                    && let Some(original) = &config
                {
                    let mut opts = original.default_options.clone();
                    opts.mode = Some(match v[7].as_str() {
                        "safe-ff" => SyncMode::SafeFastForward,
                        "fetch-only" => SyncMode::FetchOnly,
                        _ => SyncMode::ForceMirror,
                    });
                    opts.clean_untracked = v[8] == "✓";
                    opts.sync_all_branches = v[9] == "✓";
                    opts.init_missing_submodules = v[10] == "✓";
                    let workers = v[11]
                        .trim()
                        .parse::<i64>()
                        .ok()
                        .filter(|n| (1..=128).contains(n))
                        .context(l.text(Text::InvalidWorkers))?;
                    opts.max_degree_of_parallelism = workers;
                    let seconds = v[12]
                        .trim()
                        .parse::<f64>()
                        .ok()
                        .filter(|n| n.is_finite() && *n > 0. && *n * 1000. <= i32::MAX as f64)
                        .context(l.text(Text::InvalidTimeout))?;
                    opts.git_timeout_milliseconds = (seconds * 1000.).round() as i64;
                    opts.stale_git_lock_cleanup = v[13] == "✓";
                    if opts.stale_git_lock_cleanup {
                        let minutes = v[14]
                            .trim()
                            .parse::<f64>()
                            .ok()
                            .filter(|n| n.is_finite() && (0.0..=5256000.).contains(n))
                            .context(l.text(Text::InvalidLockAge))?;
                        let secs = (minutes * 60.).round() as u64;
                        let days = secs / 86400;
                        opts.stale_git_lock_age = if days > 0 {
                            format!(
                                "{days}.{:02}:{:02}:{:02}",
                                secs / 3600 % 24,
                                secs / 60 % 60,
                                secs % 60
                            )
                        } else {
                            format!(
                                "{:02}:{:02}:{:02}",
                                secs / 3600 % 24,
                                secs / 60 % 60,
                                secs % 60
                            )
                        };
                    }
                    let excluded = parse_exclusions_input(&v[15], l)?;
                    opts.keep_reports = v[16]
                        .trim()
                        .parse()
                        .ok()
                        .context(l.text(Text::InvalidKeepReports))?;
                    opts.verbose_report = v[17] == "✓";
                    opts.ssh_host_mappings = parse_ssh_mappings_input(&v[18], l)?;
                    opts.validate()?;
                    let excluded_changed = excluded != original.excluded_paths;
                    let opts_changed = opts.sync_mode() != original.default_options.sync_mode()
                        || opts.clean_untracked != original.default_options.clean_untracked
                        || opts.sync_all_branches != original.default_options.sync_all_branches
                        || opts.init_missing_submodules
                            != original.default_options.init_missing_submodules
                        || opts.max_degree_of_parallelism
                            != original.default_options.max_degree_of_parallelism
                        || opts.git_timeout_milliseconds
                            != original.default_options.git_timeout_milliseconds
                        || opts.stale_git_lock_cleanup
                            != original.default_options.stale_git_lock_cleanup
                        || opts.lock_age().ok() != original.default_options.lock_age().ok()
                        || opts.keep_reports != original.default_options.keep_reports
                        || opts.verbose_report != original.default_options.verbose_report
                        || opts.ssh_host_mappings != original.default_options.ssh_host_mappings;
                    if opts_changed || excluded_changed {
                        let root = original.library_root.clone();
                        let config_path = config::state_path(&root, "config.json")?;
                        let rollback_path =
                            config::state_path(&root, "rollback-exclusions-v1.json")?;
                        let guard = s
                            .watcher
                            .as_ref()
                            .map(|watcher| watcher.begin(vec![config_path, rollback_path]));
                        let needs_rescan = excluded_changed || ahead_enabled_now;
                        s.work(BusyGate::Managing, guard, w, cx, move |cancel, _| {
                            let _lease = NamedMutex::acquire(
                                "MyGitPuller_Root_",
                                &root,
                                opts.timeout(),
                                cancel,
                            )?;
                            let mut current = LibraryConfig::load(&root)?;
                            current.default_options = opts;
                            current.excluded_paths = excluded;
                            current.save(cancel)?;
                            if let Some(file) = file {
                                config::save_json(&file, &settings)?;
                            }
                            Ok(store::Outcome::Settings {
                                settings,
                                config: Some(Box::new(current)),
                                needs_rescan,
                            })
                        })?;
                    } else {
                        if let Some(file) = file {
                            config::save_json(&file, &settings)?;
                        }
                        s.apply_settings(settings, w, cx);
                        if ahead_enabled_now && let Some(root) = s.root.clone() {
                            s.scan(root, w, cx);
                        }
                    }
                } else {
                    if let Some(file) = file {
                        config::save_json(&file, &settings)?;
                    }
                    s.apply_settings(settings, w, cx);
                    if ahead_enabled_now {
                        if s.busy == BusyGate::Idle {
                            if let Some(root) = s.root.clone() {
                                s.scan(root, w, cx);
                            }
                        } else {
                            s.pending_scan = true;
                        }
                    }
                }
                Ok(())
            }),
            Some(820.),
            w,
            cx,
        )
    }

    pub fn apply_settings(
        &mut self,
        settings: AppSettings,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let prev_locale = self.locale;
        self.settings = settings;
        let next_log_level = self.settings.effective_log_level();
        mygitpuller_core::logging::set_level(next_log_level);
        tracing::info!(
            log_level = next_log_level.as_str(),
            scan_workers = self
                .settings
                .effective_scan_workers_for(self.root.as_deref()),
            "app settings applied"
        );
        self.locale = self
            .settings
            .language
            .as_deref()
            .unwrap_or("auto")
            .parse::<LocalePreference>()
            .unwrap_or_default()
            .resolve();
        gpui_kit::component::set_locale(self.locale.tag());
        crate::theme::apply(self.settings.theme.as_deref(), cx);
        self.search.update(cx, |input, cx| {
            input.set_placeholder(self.locale.text(Text::SearchRepositories), w, cx)
        });
        if prev_locale != self.locale {
            self.refresh_rows_and_headers(cx);
        } else {
            self.refresh_rows(cx);
        }
    }
}
