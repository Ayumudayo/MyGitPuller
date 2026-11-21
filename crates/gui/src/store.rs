use super::*;
use crate::watcher::{InventoryWatcher, MutationGuard};
use async_channel::Sender;
use mygitpuller_core::{
    config::AppSettings,
    report::Format,
    runner::{self, Progress},
    sync::Selection,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BusyGate {
    Idle,
    Scanning,
    Syncing,
    Retrying,
    Managing,
    SwitchingRoot,
}
pub struct Loaded {
    pub config: LibraryConfig,
    pub inventory: Inventory,
    pub history: Vec<RepoResult>,
    pub reports: Vec<PathBuf>,
}
impl Loaded {
    fn read(root: &Path, cancel: &Cancellation) -> anyhow::Result<Self> {
        let config = LibraryConfig::load(root)?;
        let mut inventory =
            Inventory::scan(&config.library_root, &config.excluded_paths, true, cancel)?;
        let history =
            report::state_history(&inventory.root, &inventory.repos).unwrap_or_else(|e| {
                inventory.warnings.push(e.to_string());
                Vec::new()
            });
        let reports = crate::reports::history(&inventory.root)?;
        Ok(Self {
            config,
            inventory,
            history,
            reports,
        })
    }
}
pub enum Outcome {
    Loaded(Box<Loaded>),
    Run(report::Report),
    Changed,
    Info(String),
    Settings(AppSettings),
}
pub struct AppStore {
    pub locale: Locale,
    pub settings: AppSettings,
    pub settings_file: Option<PathBuf>,
    pub search: Entity<InputState>,
    pub table: Entity<TableState<Rows>>,
    pub root: Option<PathBuf>,
    pub loaded: Option<Loaded>,
    pub selected: Option<PathBuf>,
    pub checked: BTreeSet<PathBuf>,
    pub category: Option<String>,
    pub filter: Filter,
    pub tab: usize,
    pub(super) log_filter: LogFilter,
    pub sidebar: bool,
    pub busy: BusyGate,
    pub banner: Option<String>,
    pub progress: (usize, usize, String),
    pub token: Option<Cancellation>,
    pub close_after: bool,
    pub pending_scan: bool,
    watcher: Option<InventoryWatcher>,
    pub last_report: Option<report::Report>,
}
impl Drop for AppStore {
    fn drop(&mut self) {
        if let Some(t) = &self.token {
            t.cancel()
        }
    }
}
impl AppStore {
    #[cfg(test)]
    pub fn open(locale: Locale, window: &mut Window, cx: &mut App) -> Entity<Self> {
        Self::build(locale, AppSettings::default(), None, window, cx)
    }
    pub fn build(
        locale: Locale,
        settings: AppSettings,
        settings_file: Option<PathBuf>,
        window: &mut Window,
        cx: &mut App,
    ) -> Entity<Self> {
        let start = settings.selected_library_root.clone();
        let store = cx.new(|cx: &mut Context<Self>| {
            let view = cx.weak_entity();
            cx.observe_window_appearance(window, |s, _, cx| {
                if s.settings.theme.as_deref().unwrap_or("system") == "system" {
                    crate::theme::apply(None, cx);
                    cx.notify();
                }
            })
            .detach();
            let table = cx.new(|cx| {
                TableState::new(
                    Rows {
                        high_contrast: settings.theme.as_deref() == Some("high-contrast"),
                        view,
                        locale,
                        rows: vec![],
                        checked: BTreeSet::new(),
                        sort: (1, true),
                    },
                    window,
                    cx,
                )
            });
            let search = cx.new(|cx| {
                InputState::new(window, cx).placeholder(locale.messages().search_repositories)
            });
            window.focus(&search.focus_handle(cx), cx);
            cx.subscribe(&table, |s, t, e: &TableEvent, cx| {
                if let TableEvent::SelectRow(i) = e {
                    s.selected = t
                        .read(cx)
                        .delegate()
                        .rows
                        .get(*i)
                        .map(|r| r.repo.path.clone());
                    cx.notify()
                }
            })
            .detach();
            cx.subscribe(&search, |s, _, e: &InputEvent, cx| {
                if matches!(e, InputEvent::Change) {
                    s.refresh_rows(cx)
                }
            })
            .detach();
            Self {
                locale,
                settings,
                settings_file,
                search,
                table,
                root: None,
                loaded: None,
                selected: None,
                checked: BTreeSet::new(),
                category: None,
                filter: Filter::All,
                tab: 0,
                log_filter: LogFilter::default(),
                sidebar: true,
                busy: BusyGate::Idle,
                banner: None,
                progress: (0, 0, String::new()),
                token: None,
                close_after: false,
                pending_scan: false,
                watcher: None,
                last_report: None,
            }
        });
        let weak = store.downgrade();
        window.on_window_should_close(cx, move |window, cx| {
            weak.update(cx, |s, cx| {
                if s.busy == BusyGate::Idle {
                    s.persist_window(window);
                    true
                } else {
                    if !s.close_after {
                        s.close_prompt(window, cx)
                    }
                    false
                }
            })
            .unwrap_or(true)
        });
        if let Some(p) = start {
            store.update(cx, |s, cx| s.scan(p, window, cx));
        }
        store
    }
    pub fn persist_window(&mut self, window: &Window) {
        let s = window.viewport_size();
        self.settings.window_size = Some([s.width.as_f32(), s.height.as_f32()]);
        if let Some(file) = &self.settings_file
            && let Err(e) = mygitpuller_core::config::save_json(file, &self.settings)
        {
            self.banner = Some(e.to_string())
        }
    }
    pub fn refresh_rows(&mut self, cx: &mut Context<Self>) {
        let query = self.search.read(cx).value().to_lowercase();
        let mut rows = vec![];
        if let Some(data) = &self.loaded {
            let history: BTreeMap<_, _> = data.history.iter().map(|r| (&r.repo.path, r)).collect();
            for repo in &data.inventory.repos {
                let h = history.get(&repo.path);
                let status = h.map_or(Diagnostic::Clean, |r| r.diagnostic);
                if (h.is_none() && self.filter != Filter::All)
                    || !self.filter.matches(status)
                    || self.category.as_ref().is_some_and(|c| &repo.category != c)
                    || !format!(
                        "{} {} {}",
                        repo.name,
                        repo.category,
                        repo.branch.as_deref().unwrap_or("")
                    )
                    .to_lowercase()
                    .contains(&query)
                {
                    continue;
                }
                rows.push(table::Row {
                    repo: repo.clone(),
                    status,
                    has_result: h.is_some(),
                    delta: h.map_or(0, |r| r.new_commits_count()),
                    message: h.map_or_else(String::new, |r| {
                        r.error
                            .clone()
                            .or_else(|| r.messages.last().cloned())
                            .unwrap_or_default()
                    }),
                    last: h.map_or_else(String::new, |r| {
                        r.completed_at
                            .with_timezone(&chrono::Local)
                            .format("%Y-%m-%d %H:%M")
                            .to_string()
                    }),
                });
            }
        }
        self.table.update(cx, |table, cx| {
            let d = table.delegate_mut();
            d.locale = self.locale;
            d.high_contrast = self.settings.theme.as_deref() == Some("high-contrast");
            d.rows = rows;
            d.checked = self.checked.clone();
            d.order();
            let selected = d
                .rows
                .iter()
                .position(|r| Some(&r.repo.path) == self.selected.as_ref());
            if selected.is_none() {
                self.selected = None;
            }
            table.refresh(cx);
            if table.selected_row() != selected {
                if let Some(index) = selected {
                    table.set_selected_row(index, cx)
                } else {
                    table.clear_selection(cx)
                }
            }
            cx.notify();
        });
        cx.notify()
    }
    pub fn scan(&mut self, root: PathBuf, w: &mut Window, cx: &mut Context<Self>) {
        let switch = self.root.as_ref() != Some(&root);
        if self.busy != BusyGate::Idle {
            if !switch {
                self.pending_scan = true
            }
            return;
        }
        self.work(
            if switch {
                BusyGate::SwitchingRoot
            } else {
                BusyGate::Scanning
            },
            None,
            w,
            cx,
            move |c, _| Ok(Outcome::Loaded(Box::new(Loaded::read(&root, c)?))),
        );
    }
    fn watch(&mut self, root: &Path, w: &mut Window, cx: &mut Context<Self>) {
        match InventoryWatcher::new(root) {
            Ok((watch, rx)) => {
                self.watcher = Some(watch);
                let root = root.to_owned();
                cx.spawn_in(w, async move |view, cx| {
                    while let Ok(event) = rx.recv().await {
                        if view
                            .update_in(cx, |s, w, cx| {
                                if s.root.as_ref() != Some(&root) {
                                    return;
                                }
                                match event {
                                    Ok(()) => s.scan(root.clone(), w, cx),
                                    Err(e) => {
                                        s.banner = Some(e);
                                        s.scan(root.clone(), w, cx)
                                    }
                                }
                            })
                            .is_err()
                        {
                            break;
                        }
                    }
                })
                .detach();
            }
            Err(e) => {
                self.watcher = None;
                self.banner = Some(format!("Watcher: {e:#}"));
            }
        }
    }
    pub fn work(
        &mut self,
        kind: BusyGate,
        guard: Option<MutationGuard>,
        w: &mut Window,
        cx: &mut Context<Self>,
        job: impl FnOnce(&Cancellation, &Sender<Progress>) -> anyhow::Result<Outcome> + Send + 'static,
    ) {
        if self.busy != BusyGate::Idle {
            return;
        }
        let token = match Cancellation::new() {
            Ok(c) => c,
            Err(e) => {
                self.banner = Some(e.to_string());
                cx.notify();
                return;
            }
        };
        self.busy = kind;
        self.token = Some(token.clone());
        self.progress = (0, 0, String::new());
        cx.notify();
        let (tx, rx) = async_channel::unbounded();
        let task = cx.background_spawn(async move {
            let _guard = guard;
            std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| job(&token, &tx)))
                .map_err(|_| anyhow::anyhow!("Background operation panicked"))?
        });
        cx.spawn_in(w, async move |view, cx| {
            while let Ok(event) = rx.recv().await {
                let _ = view.update(cx, |s, cx| {
                    match event {
                        Progress::Mode(_) => (),
                        Progress::Found(n) => s.progress.1 = n,
                        Progress::Started(name) => s.progress.2 = name,
                        Progress::Completed(n, t, name) => s.progress = (n, t, name),
                    }
                    cx.notify()
                });
            }
            let outcome = task.await;
            let _ = view.update_in(cx, |s, w, cx| {
                s.busy = BusyGate::Idle;
                s.token = None;
                if s.close_after {
                    s.persist_window(w);
                    w.remove_window();
                    return;
                }
                match outcome {
                    Err(e) => {
                        s.banner = Some(mygitpuller_core::redact::redact(&format!("{e:#}")));
                        s.pending_scan |= matches!(
                            kind,
                            BusyGate::Managing | BusyGate::Syncing | BusyGate::Retrying
                        );
                    }
                    Ok(Outcome::Info(text)) => s.banner = Some(text),
                    Ok(Outcome::Loaded(data)) => {
                        let root = data.inventory.root.clone();
                        let changed = s.root.as_ref() != Some(&root);
                        if changed {
                            s.banner = None;
                            s.log_filter = LogFilter::default();
                            s.selected = None;
                            s.checked.clear();
                            s.category = None;
                            s.last_report = None;
                            s.settings.select(&root);
                            if let Some(file) = &s.settings_file
                                && let Err(e) =
                                    mygitpuller_core::config::save_json(file, &s.settings)
                            {
                                s.banner = Some(e.to_string())
                            }
                        }
                        if !data.inventory.warnings.is_empty() {
                            s.banner = Some(data.inventory.warnings.join("\n"))
                        }
                        s.root = Some(root.clone());
                        s.checked.retain(|p| {
                            data.history
                                .iter()
                                .any(|r| r.repo.path == *p && r.diagnostic.retryable())
                        });
                        if s.selected
                            .as_ref()
                            .is_some_and(|p| !data.inventory.repos.iter().any(|r| &r.path == p))
                        {
                            s.selected = None
                        }
                        s.loaded = Some(*data);
                        s.refresh_rows(cx);
                        if changed {
                            s.watch(&root, w, cx);
                            s.pending_scan = true;
                        }
                    }
                    Ok(Outcome::Run(r)) => {
                        if let Some(first) = r.results.iter().find_map(|x| x.error.clone()) {
                            s.banner = Some(first)
                        }
                        if r.was_canceled {
                            s.banner = Some(s.locale.text(Text::Cancel).into())
                        }
                        if r.dry_run {
                            s.banner = Some(
                                r.results
                                    .iter()
                                    .map(|r| format!("{}: {}", r.repo.name, r.messages.join(", ")))
                                    .collect::<Vec<_>>()
                                    .join("\n"),
                            )
                        } else {
                            s.pending_scan = true
                        }
                        s.last_report = Some(r);
                    }
                    Ok(Outcome::Settings(settings)) => {
                        s.apply_settings(settings, w, cx);
                        s.pending_scan = true;
                    }
                    Ok(Outcome::Changed) => s.pending_scan = true,
                }
                if std::mem::take(&mut s.pending_scan)
                    && let Some(root) = s.root.clone()
                {
                    s.scan(root, w, cx)
                }
                cx.notify()
            });
        })
        .detach()
    }
    pub fn sync(
        &mut self,
        selection: Selection,
        dry: bool,
        retry: bool,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let Some(root) = self.root.clone() else {
            return;
        };
        let Some(data) = self.loaded.as_ref() else {
            return;
        };
        let targets = match selection.select(&data.inventory.repos, &data.history) {
            Ok(rows) => rows,
            Err(e) => {
                self.banner = Some(e.to_string());
                return;
            }
        };
        if targets.is_empty() {
            return;
        }
        let guard = self
            .watcher
            .as_ref()
            .map(|w| w.begin(targets.iter().map(|r| r.path.clone()).collect()));
        self.work(
            if retry {
                BusyGate::Retrying
            } else {
                BusyGate::Syncing
            },
            guard,
            w,
            cx,
            move |c, tx| {
                Ok(Outcome::Run(runner::run(
                    &root,
                    &selection,
                    dry,
                    Format::Both,
                    c,
                    |_| Ok(()),
                    |event| {
                        let _ = tx.try_send(event);
                    },
                )?))
            },
        );
    }
    pub fn manage(
        &mut self,
        w: &mut Window,
        cx: &mut Context<Self>,
        job: impl FnOnce(&Path, &Cancellation) -> anyhow::Result<()> + Send + 'static,
    ) {
        let Some(root) = self.root.clone() else {
            return;
        };
        let guard = self.watcher.as_ref().map(|w| w.begin(vec![root.clone()]));
        self.work(BusyGate::Managing, guard, w, cx, move |c, _| {
            job(&root, c)?;
            Ok(Outcome::Changed)
        });
    }
    pub fn selected_repo(&self) -> Option<&Repository> {
        let p = self.selected.as_ref()?;
        self.loaded
            .as_ref()?
            .inventory
            .repos
            .iter()
            .find(|r| &r.path == p)
    }
    pub fn selected_result(&self) -> Option<&RepoResult> {
        let p = self.selected.as_ref()?;
        self.loaded
            .as_ref()?
            .history
            .iter()
            .find(|r| &r.repo.path == p)
    }
}
