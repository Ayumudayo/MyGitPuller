#![cfg_attr(target_os = "windows", windows_subsystem = "windows")]
mod dialogs;
mod reports;
mod store;
mod table;
#[cfg(test)]
mod tests;
mod theme;
mod watcher;
use gpui_kit::base::SelectableText;
use gpui_kit::component::{
    ActiveTheme, Disableable, Icon, IconName, WindowExt,
    button::{Button, ButtonVariants},
    input::{Input, InputEvent, InputState},
    resizable::{h_resizable, resizable_panel, v_resizable},
    table::{DataTable, TableEvent, TableState},
};
use gpui_kit::prelude::FluentBuilder;
use gpui_kit::*;
use mygitpuller_core::{
    SyncMode,
    config::{AppSettings, LibraryConfig},
    inventory::{Inventory, Repository},
    platform::Cancellation,
    report,
    sync::{Diagnostic, RepoResult, Selection},
};
use mygitpuller_i18n::{Locale, LocalePreference, Text};
use std::{
    collections::{BTreeMap, BTreeSet},
    path::{Path, PathBuf},
};
use store::{AppStore, BusyGate};
use table::Rows;
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Filter {
    All,
    Failed,
    Warning,
    Retry,
    Updated,
    Clean,
}
impl Filter {
    fn matches(self, d: Diagnostic) -> bool {
        match self {
            Self::All => true,
            Self::Failed => !matches!(
                d,
                Diagnostic::Clean
                    | Diagnostic::Updated
                    | Diagnostic::StaleLockRemoved
                    | Diagnostic::Warning
            ),
            Self::Warning => matches!(d, Diagnostic::Warning | Diagnostic::StaleLockRemoved),
            Self::Retry => d.retryable(),
            Self::Updated => d == Diagnostic::Updated,
            Self::Clean => d == Diagnostic::Clean,
        }
    }
}
fn status_text(l: Locale, d: Diagnostic) -> &'static str {
    l.diagnostic(d).title
}
#[derive(Clone, Copy, PartialEq, Eq)]
enum Intent {
    Root,
    Rescan,
    Sync,
    Retry,
    Single,
    Preview,
    Cancel,
    Add,
    Removed,
    Settings,
    Reports,
    Folder,
    Terminal,
    Remote,
    Move,
    Remove,
    ToggleSidebar,
    SelectVisible,
    Copy,
    Locks,
    ManageCategory,
}
#[derive(Clone, Copy, Default, PartialEq, Eq)]
enum LogFilter {
    #[default]
    All,
    Commits,
    Stdout,
    Stderr,
}
impl LogFilter {
    fn label(self, l: Locale) -> &'static str {
        match self {
            Self::All => l.text(Text::All),
            Self::Commits => {
                if l == Locale::Ko {
                    "커밋"
                } else {
                    "Commits"
                }
            }
            Self::Stdout => "stdout",
            Self::Stderr => "stderr",
        }
    }
}
impl AppStore {
    fn visible_retry(&self, cx: &App) -> BTreeSet<String> {
        self.table
            .read(cx)
            .delegate()
            .rows
            .iter()
            .filter(|r| r.status.retryable() && self.checked.contains(&r.repo.path))
            .map(|r| r.repo.path.display().to_string())
            .collect()
    }
    fn btn(
        &self,
        id: &'static str,
        label: &'static str,
        intent: Intent,
        enabled: bool,
        cx: &Context<Self>,
    ) -> Button {
        Button::new(id)
            .label(label)
            .tooltip(label)
            .compact()
            .disabled(!enabled)
            .on_click(cx.listener(move |s, _, w, cx| s.act(intent, w, cx)))
    }
    fn act(&mut self, intent: Intent, w: &mut Window, cx: &mut Context<Self>) {
        if self.busy != BusyGate::Idle
            && !matches!(
                intent,
                Intent::Cancel | Intent::Copy | Intent::ToggleSidebar
            )
        {
            return;
        }
        let selected = self.selected_repo().cloned();
        match intent {
            Intent::Cancel => {
                if let Some(t) = &self.token {
                    t.cancel()
                }
            }
            Intent::ToggleSidebar => self.sidebar = !self.sidebar,
            Intent::Rescan => {
                if let Some(p) = self.root.clone() {
                    self.scan(p, w, cx)
                }
            }
            Intent::Root => self.root_dialog(w, cx),
            Intent::Sync | Intent::Single | Intent::Retry | Intent::Preview => {
                let mut sel = Selection::default();
                match intent {
                    Intent::Single => {
                        if let Some(p) = &self.selected {
                            sel.repositories.insert(p.display().to_string());
                        } else {
                            return;
                        }
                    }
                    Intent::Retry => {
                        sel.repositories = self.visible_retry(cx);
                        if sel.repositories.is_empty() {
                            return;
                        }
                    }
                    _ => sel.category = self.category.clone(),
                }
                self.sync(
                    sel,
                    intent == Intent::Preview,
                    intent == Intent::Retry,
                    w,
                    cx,
                )
            }
            Intent::SelectVisible => {
                let paths: Vec<_> = self
                    .table
                    .read(cx)
                    .delegate()
                    .rows
                    .iter()
                    .filter(|r| r.status.retryable())
                    .map(|r| r.repo.path.clone())
                    .collect();
                let clear = paths.iter().all(|p| self.checked.contains(p));
                for p in paths {
                    if clear {
                        self.checked.remove(&p);
                    } else {
                        self.checked.insert(p);
                    }
                }
                self.refresh_rows(cx);
            }
            Intent::Folder => {
                if let Some(p) = selected.map(|r| r.path).or(self.root.clone()) {
                    self.open_folder(&p)
                }
            }
            Intent::Remote => {
                if let Some(url) = selected.and_then(|r| r.remote_url).and_then(|url| {
                    mygitpuller_core::redact::browser_url(
                        &url,
                        &self
                            .loaded
                            .as_ref()?
                            .config
                            .default_options
                            .ssh_host_mappings,
                    )
                }) {
                    cx.open_url(url.as_str())
                } else {
                    self.banner = Some(self.locale.text(Text::Remote).into())
                }
            }
            Intent::Terminal => {
                if let Some(r) = selected {
                    self.terminal_dialog(r.path, w, cx);
                }
            }
            Intent::Settings => self.settings_dialog(w, cx),
            Intent::Add | Intent::Move | Intent::ManageCategory => self.edit_repo(intent, w, cx),
            Intent::Remove => {
                if let Some(r) = selected {
                    self.confirm_remove(r, w, cx)
                }
            }
            Intent::Removed => self.removed_dialog(w, cx),
            Intent::Reports => self.reports_dialog(w, cx),
            Intent::Copy => cx.write_to_clipboard(ClipboardItem::new_string(self.detail())),
            Intent::Locks => {
                if let Some(r) = selected {
                    self.lock_dialog(r, w, cx)
                }
            }
        }
        cx.notify()
    }
    fn open_folder(&mut self, p: &Path) {
        if let Err(e) = mygitpuller_core::platform::open_folder(p) {
            self.banner = Some(e.to_string())
        }
    }
    fn detail(&self) -> String {
        let Some(repo) = self.selected_repo() else {
            return String::new();
        };
        let result = self.selected_result();
        match self.tab {
            0 => {
                let mut out = format!(
                    "{}\n{}  {}  →  {}\n{}",
                    repo.path.display(),
                    repo.branch.as_deref().unwrap_or("HEAD"),
                    repo.head.as_deref().unwrap_or("—"),
                    repo.upstream.as_deref().unwrap_or("—"),
                    repo.remote_url.as_deref().unwrap_or("—")
                );
                let changes = match (self.locale, repo.dirty) {
                    (Locale::Ko, Some(true)) => "로컬 변경 있음",
                    (Locale::Ko, Some(false)) => "작업 트리 깨끗함",
                    (Locale::En, Some(true)) => "Local changes",
                    (Locale::En, Some(false)) => "Clean worktree",
                    _ => "—",
                };
                out.push_str(&format!(
                    "\n{changes} · ↑ {} / ↓ {}",
                    repo.ahead.map_or("—".into(), |n| n.to_string()),
                    repo.behind.map_or("—".into(), |n| n.to_string())
                ));
                if let Some(r) = result {
                    let msg = self.locale.diagnostic(r.diagnostic);
                    out.push_str(&format!(
                        "\n{}\n{}\n{}\n{}\n",
                        msg.title,
                        msg.description,
                        msg.action,
                        r.error.as_deref().unwrap_or("")
                    ));
                    out.push_str(&r.messages.join("\n"));
                    if r.error.is_some() {
                        let policy = match (self.locale, r.diagnostic.retryable()) {
                            (Locale::Ko, true) => "재시도 가능",
                            (Locale::En, true) => "Retry available",
                            (Locale::Ko, false) => "원인 해결 후 단일 동기화",
                            (Locale::En, false) => "Resolve the issue, then sync this repository",
                        };
                        out.push_str(&format!("\n{policy}"));
                        if let Some(op) =
                            r.operations.iter().rev().find(|op| op.outcome != "success")
                        {
                            out.push_str(&format!("\n{}\n{}", op.command, op.stderr));
                        }
                    }
                }
                out
            }
            1 => result
                .map(|r| {
                    let mut parts = vec![];
                    if matches!(self.log_filter, LogFilter::All | LogFilter::Commits) {
                        parts.extend(r.commits.iter().cloned());
                    }
                    if self.log_filter == LogFilter::All {
                        parts.extend(r.messages.iter().cloned());
                    }
                    for op in &r.operations {
                        match self.log_filter {
                            LogFilter::All => parts.push(format!(
                                "{}\nstdout\n{}\nstderr\n{}",
                                op.command, op.stdout, op.stderr
                            )),
                            LogFilter::Stdout if !op.stdout.is_empty() => {
                                parts.push(format!("{}\n{}", op.command, op.stdout))
                            }
                            LogFilter::Stderr if !op.stderr.is_empty() => {
                                parts.push(format!("{}\n{}", op.command, op.stderr))
                            }
                            _ => (),
                        }
                    }
                    parts.join("\n")
                })
                .unwrap_or_default(),
            _ => result
                .map(|r| {
                    r.operations
                        .iter()
                        .map(|o| {
                            format!(
                                "{} · {} · {:.0} ms · exit {} · tree {}\n{} > {}",
                                o.started_at,
                                o.category,
                                o.elapsed_milliseconds,
                                o.exit_code,
                                o.tree_exited,
                                o.working_directory.display(),
                                o.command
                            )
                        })
                        .collect::<Vec<_>>()
                        .join("\n")
                })
                .unwrap_or_default(),
        }
    }
    fn pane(&self, w: &Window, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let mut tabs = div().flex().flex_wrap().gap_1();
        for (i, key) in [Text::Overview, Text::Log, Text::Timeline]
            .into_iter()
            .enumerate()
        {
            let btn = Button::new(("detail-tab", i))
                .label(l.text(key))
                .compact()
                .on_click(cx.listener(move |s, _, _, cx| {
                    s.tab = i;
                    cx.notify()
                }));
            tabs = tabs.child(if i == self.tab {
                btn.primary()
            } else {
                btn.ghost()
            });
        }
        let mut stream_filters = div().flex().flex_wrap().gap_1();
        if self.tab == 1 {
            for (i, filter) in [
                LogFilter::All,
                LogFilter::Commits,
                LogFilter::Stdout,
                LogFilter::Stderr,
            ]
            .into_iter()
            .enumerate()
            {
                let b = Button::new(("log-filter", i))
                    .compact()
                    .label(filter.label(l))
                    .on_click(cx.listener(move |s, _, _, cx| {
                        s.log_filter = filter;
                        cx.notify();
                    }));
                stream_filters = stream_filters.child(if filter == self.log_filter {
                    b.secondary()
                } else {
                    b.ghost()
                });
            }
        }
        let selected = self.selected_repo().is_some();
        tabs = tabs.child(self.btn("copy", l.text(Text::Copy), Intent::Copy, selected, cx));
        let actions = div()
            .flex()
            .flex_wrap()
            .gap_1()
            .child(self.btn("row-sync", l.text(Text::Sync), Intent::Single, selected, cx))
            .child(self.btn(
                "folder",
                l.text(Text::OpenFolder),
                Intent::Folder,
                selected,
                cx,
            ))
            .child(self.btn(
                "terminal",
                l.text(Text::Terminal),
                Intent::Terminal,
                selected,
                cx,
            ))
            .child(self.btn("remote", l.text(Text::Remote), Intent::Remote, selected, cx))
            .child(self.btn(
                "locks",
                l.text(Text::CheckLocks),
                Intent::Locks,
                selected,
                cx,
            ));
        let body = div()
            .id("detail-scroll")
            .flex_1()
            .min_h_0()
            .overflow_y_scroll()
            .child(SelectableText::new("detail-text", self.detail()));
        let detail = div()
            .size_full()
            .flex()
            .flex_col()
            .gap_1()
            .p_2()
            .child(tabs)
            .when(self.tab == 1, |panel| panel.child(stream_filters))
            .child(body)
            .child(actions);
        let mut list = div().size_full().flex().flex_col();
        if self.table.read(cx).delegate().rows.is_empty() {
            let filtered = self.filter != Filter::All
                || self.category.is_some()
                || !self.search.read(cx).value().is_empty();
            let msg = match (l, filtered) {
                (Locale::Ko, true) => "조건에 맞는 저장소가 없습니다.",
                (Locale::En, true) => "No repositories match these filters.",
                (Locale::Ko, false) => "이 라이브러리에 저장소가 없습니다.",
                (Locale::En, false) => "This library contains no repositories.",
            };
            list = list.items_center().justify_center().gap_2().child(msg);
            if filtered {
                list = list.child(
                    Button::new("reset-filters")
                        .label(if l == Locale::Ko {
                            "필터 초기화"
                        } else {
                            "Clear filters"
                        })
                        .on_click(cx.listener(|s, _, w, cx| {
                            s.category = None;
                            s.filter = Filter::All;
                            s.search.update(cx, |i, cx| i.set_value("", w, cx));
                            s.refresh_rows(cx);
                        })),
                );
            }
        } else {
            list = list.child(DataTable::new(&self.table));
        }
        let view = cx.weak_entity();
        let height = w.viewport_size().height;
        v_resizable("detail-split")
            .child(
                resizable_panel()
                    .size(height * self.settings.detail_ratio.unwrap_or(0.45))
                    .child(list),
            )
            .child(resizable_panel().child(detail))
            .on_resize(move |state, w, cx| {
                if let [one, two] = state.read(cx).sizes().as_slice() {
                    let ratio = one.as_f32() / (one.as_f32() + two.as_f32()).max(1.);
                    let _ = view.update(cx, |s, _| {
                        s.settings.detail_ratio = Some(ratio);
                        s.persist_window(w)
                    });
                }
            })
    }
}
impl Render for AppStore {
    fn render(&mut self, w: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let loaded = self.loaded.is_some();
        let idle = self.busy == BusyGate::Idle;
        let mode = self
            .loaded
            .as_ref()
            .map(|d| d.config.default_options.sync_mode())
            .unwrap_or_default();
        let mode_key = match mode {
            SyncMode::ForceMirror => Text::Force,
            SyncMode::SafeFastForward => Text::Safe,
            SyncMode::FetchOnly => Text::Fetch,
        };
        let header = div()
            .flex()
            .items_center()
            .flex_wrap()
            .gap_2()
            .p_2()
            .child(
                svg()
                    .data(include_bytes!("../../../assets/icon.svg"))
                    .size(px(24.)),
            )
            .child(div().text_xl().child("MyGitPuller"))
            .child(self.btn("root", l.text(Text::ChooseRoot), Intent::Root, idle, cx))
            .child(
                div().flex_1().truncate().child(
                    self.root
                        .as_ref()
                        .map(|p| p.display().to_string())
                        .unwrap_or_default(),
                ),
            )
            .child(
                Button::new("root-folder")
                    .compact()
                    .label(l.text(Text::OpenFolder))
                    .disabled(!idle || !loaded)
                    .on_click(cx.listener(|s, _, _, _| {
                        if let Some(p) = s.root.clone() {
                            s.open_folder(&p)
                        }
                    })),
            )
            .child(self.btn(
                "rescan",
                l.text(Text::Rescan),
                Intent::Rescan,
                idle && loaded,
                cx,
            ))
            .child(self.btn(
                "settings",
                l.text(Text::Settings),
                Intent::Settings,
                idle,
                cx,
            ));
        let mut root = div()
            .size_full()
            .flex()
            .flex_col()
            .bg(cx.theme().background)
            .text_color(cx.theme().foreground)
            .child(header);
        if let Some(msg) = self.banner.clone() {
            root = root.child(
                div()
                    .flex()
                    .items_center()
                    .gap_2()
                    .p_2()
                    .bg(cx.theme().secondary)
                    .child(
                        div()
                            .id("banner")
                            .max_h(px(76.))
                            .flex_1()
                            .overflow_y_scroll()
                            .child(SelectableText::new("notice", msg)),
                    )
                    .child(
                        Button::new("dismiss")
                            .label("×")
                            .tooltip(l.text(Text::Close))
                            .on_click(cx.listener(|s, _, _, cx| {
                                s.banner = None;
                                cx.notify()
                            })),
                    ),
            );
        }
        let sync = self
            .btn("sync", l.text(Text::Sync), Intent::Sync, idle && loaded, cx)
            .primary();
        let actions = div()
            .flex()
            .flex_wrap()
            .items_center()
            .p_2()
            .gap_2()
            .child(sync)
            .child(div().text_sm().child(l.text(mode_key)))
            .child(self.btn(
                "preview",
                l.text(Text::Preview),
                Intent::Preview,
                idle && loaded,
                cx,
            ))
            .child(self.btn("cancel", l.text(Text::Cancel), Intent::Cancel, !idle, cx))
            .child(
                self.btn(
                    "retry",
                    l.text(Text::Retry),
                    Intent::Retry,
                    idle && !self.visible_retry(cx).is_empty(),
                    cx,
                )
                .label(format!(
                    "{} ({})",
                    l.text(Text::Retry),
                    self.visible_retry(cx).len()
                )),
            )
            .child(self.btn("add", l.text(Text::Add), Intent::Add, idle && loaded, cx))
            .child(self.btn(
                "removed",
                l.text(Text::Removed),
                Intent::Removed,
                idle && loaded,
                cx,
            ))
            .child(self.btn(
                "reports",
                l.text(Text::Reports),
                Intent::Reports,
                idle && loaded,
                cx,
            ));
        let mut filters = div()
            .flex()
            .flex_wrap()
            .items_center()
            .gap_1()
            .px_2()
            .pb_2()
            .child(self.btn(
                "sidebar",
                l.text(Text::Category),
                Intent::ToggleSidebar,
                true,
                cx,
            ));
        for (i, (f, key)) in [
            (Filter::All, Text::All),
            (Filter::Failed, Text::Failed),
            (Filter::Warning, Text::Warning),
            (Filter::Retry, Text::Retryable),
            (Filter::Updated, Text::Updated),
            (Filter::Clean, Text::Clean),
        ]
        .into_iter()
        .enumerate()
        {
            let b = Button::new(("filter", i))
                .label(l.text(key))
                .compact()
                .on_click(cx.listener(move |s, _, _, cx| {
                    s.filter = f;
                    s.refresh_rows(cx)
                }));
            filters = filters.child(if f == self.filter {
                b.primary()
            } else {
                b.ghost()
            })
        }
        filters = filters
            .child(
                div().min_w(px(125.)).flex_1().child(
                    Input::new(&self.search)
                        .id("repository-search")
                        .prefix(Icon::new(IconName::Search))
                        .cleanable(true),
                ),
            )
            .child(self.btn(
                "check-visible",
                l.text(Text::SelectVisible),
                Intent::SelectVisible,
                loaded,
                cx,
            ));
        let mut main = div().flex_1().min_h_0().min_w_0().overflow_hidden();
        if loaded {
            let panel = self.pane(w, cx).into_any_element();
            if self.sidebar {
                let mut cats = BTreeSet::new();
                let d = self.loaded.as_ref().unwrap();
                cats.extend(d.config.categories.iter().cloned());
                cats.extend(d.inventory.repos.iter().map(|r| r.category.clone()));
                let mut side = div()
                    .id("categories")
                    .size_full()
                    .overflow_y_scroll()
                    .p_2()
                    .flex()
                    .flex_col()
                    .gap_1()
                    .child(self.btn(
                        "manage-category",
                        l.text(Text::Manage),
                        Intent::ManageCategory,
                        idle,
                        cx,
                    ));
                for (i, cat) in std::iter::once(None)
                    .chain(cats.into_iter().map(Some))
                    .enumerate()
                {
                    let label = cat
                        .as_deref()
                        .map_or(l.text(Text::All), |s| if s.is_empty() { "/" } else { s })
                        .to_owned();
                    let active = self.category == cat;
                    let b = Button::new(("category", i))
                        .label(label)
                        .compact()
                        .on_click(cx.listener(move |s, _, _, cx| {
                            s.category = cat.clone();
                            s.refresh_rows(cx)
                        }));
                    side = side.child(if active { b.secondary() } else { b.ghost() })
                }
                let view = cx.weak_entity();
                main = main.child(
                    h_resizable("library-split")
                        .child(
                            resizable_panel()
                                .size(
                                    w.viewport_size().width
                                        * self.settings.sidebar_ratio.unwrap_or(0.18),
                                )
                                .child(side),
                        )
                        .child(resizable_panel().child(panel))
                        .on_resize(move |state, w, cx| {
                            if let [a, b] = state.read(cx).sizes().as_slice() {
                                let ratio = a.as_f32() / (a.as_f32() + b.as_f32()).max(1.);
                                let _ = view.update(cx, |s, _| {
                                    s.settings.sidebar_ratio = Some(ratio);
                                    s.persist_window(w)
                                });
                            }
                        }),
                )
            } else {
                main = main.child(panel)
            }
        } else {
            main = main.flex().justify_center().items_center().child(
                self.btn(
                    "onboarding",
                    l.text(Text::ChooseRoot),
                    Intent::Root,
                    idle,
                    cx,
                )
                .primary(),
            );
        }
        let percent = if self.progress.1 == 0 {
            0.
        } else {
            100. * self.progress.0 as f32 / self.progress.1 as f32
        };
        if !idle {
            root = root.child(
                div()
                    .flex()
                    .items_center()
                    .gap_1()
                    .px_2()
                    .child(gpui_kit::component::spinner::Spinner::new())
                    .child(match (self.busy, l) {
                        (BusyGate::Scanning | BusyGate::SwitchingRoot, _) => l.text(Text::Scan),
                        (BusyGate::Managing, _) => l.text(Text::Manage),
                        _ => l.text(Text::Running),
                    }),
            );
            root = root.child(
                gpui_kit::component::progress::Progress::new("run-progress")
                    .accessibility_label(l.text(Text::Running))
                    .value(percent),
            );
        }
        let footer = format!(
            "{}   {} / {} · {:.0}%   {}",
            if idle {
                l.text(Text::Idle)
            } else {
                l.text(Text::Running)
            },
            self.progress.0,
            self.progress.1,
            percent,
            self.progress.2
        );
        root.child(actions)
            .child(filters)
            .child(main)
            .child(div().px_2().py_1().text_sm().child(footer))
            .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                if w.has_active_dialog(cx) {
                    return;
                }
                let k = &e.keystroke;
                let intent = match (k.modifiers.control, k.key.as_str()) {
                    (false, "f5") => Intent::Sync,
                    (false, "escape") => Intent::Cancel,
                    (true, "r") => Intent::Rescan,
                    (true, "n") => Intent::Add,
                    (true, ",") => Intent::Settings,
                    (true, "b") => Intent::ToggleSidebar,
                    (true, "f") => {
                        w.focus(&s.search.focus_handle(cx), cx);
                        cx.stop_propagation();
                        return;
                    }
                    _ => return,
                };
                s.act(intent, w, cx);
                cx.stop_propagation()
            }))
    }
}
fn main() {
    let check_startup = std::env::args_os()
        .nth(1)
        .is_some_and(|a| a == "--check-startup");
    let settings = if check_startup {
        Ok(AppSettings::default())
    } else {
        AppSettings::load()
    };
    let initial = settings.as_ref().ok();
    let locale = initial
        .and_then(|s| s.language.as_ref())
        .and_then(|s| s.parse::<LocalePreference>().ok())
        .unwrap_or_default()
        .resolve();
    gpui_kit::application()
        .with_assets(gpui_kit::assets::Assets)
        .run(move |cx| {
            gpui_kit::init(cx);
            gpui_kit::component::set_locale(locale.tag());
            let (settings, error) = match settings {
                Ok(s) => (s, None),
                Err(e) => (AppSettings::default(), Some(e.to_string())),
            };
            theme::apply(settings.theme.as_deref(), cx);
            let [width, height] = settings.window_size.unwrap_or([1100., 720.]);
            let display = cx
                .primary_display()
                .map(|d| d.bounds().size)
                .unwrap_or(size(px(960.), px(640.)));
            let options = WindowOptions {
                window_min_size: Some(size(
                    px(960.).min(display.width),
                    px(640.).min(display.height),
                )),
                show: !check_startup,
                focus: !check_startup,
                window_bounds: Some(WindowBounds::centered(
                    size(
                        px(width.max(960.)).min(display.width),
                        px(height.max(640.)).min(display.height),
                    ),
                    cx,
                )),
                titlebar: Some(TitlebarOptions {
                    title: Some("MyGitPuller".into()),
                    ..Default::default()
                }),
                ..Default::default()
            };
            let (_, view) = gpui_kit::open_window(options, cx, |w, cx| {
                AppStore::build(
                    locale,
                    settings,
                    if check_startup {
                        None
                    } else {
                        AppSettings::file().ok()
                    },
                    w,
                    cx,
                )
            })
            .expect("MyGitPuller window");
            if check_startup {
                eprintln!("MyGitPuller window initialized");
                cx.quit();
            }
            if let Some(e) = error {
                view.update(cx, |s, cx| {
                    s.banner = Some(e);
                    cx.notify()
                })
            }
        });
}
