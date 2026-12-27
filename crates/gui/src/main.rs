#![cfg_attr(target_os = "windows", windows_subsystem = "windows")]
mod actions;
mod archive;
mod assets;
mod categories;
mod chrome;
mod detail;
mod dialogs;
mod notifications;
mod reports;
mod sidebar;
mod store;
mod table;
#[cfg(test)]
mod tests;
mod theme;
mod watcher;

use categories::category_contains;
use gpui_kit::assets::IconName;
use gpui_kit::base::{SelectableText, TestSupportExt};
use gpui_kit::component::{
    ActiveTheme, Disableable, Icon, Sizable, WindowExt,
    button::{Button, ButtonVariants, DropdownButton},
    input::{Input, InputEvent, InputState},
    menu::{DropdownMenu, PopupMenuItem},
    popover::Popover,
    progress::Progress,
    resizable::{ResizableState, h_resizable, resizable_panel, v_resizable},
    spinner::Spinner,
    table::{DataTable, TableEvent, TableState},
};
use gpui_kit::prelude::FluentBuilder;
use gpui_kit::*;
use mygitpuller_core::{
    SyncMode,
    config::{AppSettings, LibraryConfig},
    inventory::{Inventory, Repository},
    platform::Cancellation,
    redact::redact,
    report,
    sync::{Diagnostic, RepoResult, Selection},
};
use mygitpuller_i18n::{Locale, LocalePreference, Text};
use std::{
    collections::BTreeSet,
    path::{Path, PathBuf},
    sync::{Arc, LazyLock},
};
use store::{AppStore, BusyGate, NoticeLevel, Phase};
use table::Rows;

/// Font for paths, hashes and command output. Unlike the Korean UI fallback
/// font it renders `\` as a backslash instead of a won sign.
const MONO_FONT: &str = "Consolas";

/// Every icon referenced by the UI; `assets::tests` proves each one is embedded.
pub const USED_ICONS: &[IconName] = &[
    IconName::ArchiveRestore,
    IconName::ArrowDown,
    IconName::Bell,
    IconName::Check,
    IconName::ChevronDown,
    IconName::ChevronRight,
    IconName::CircleX,
    IconName::Copy,
    IconName::Ellipsis,
    IconName::ExternalLink,
    IconName::Eye,
    IconName::EyeOff,
    IconName::FileText,
    IconName::Folder,
    IconName::FolderOpen,
    IconName::Info,
    IconName::Lock,
    IconName::Minus,
    IconName::PanelLeft,
    IconName::Play,
    IconName::Plus,
    IconName::RefreshCw,
    IconName::RotateCcw,
    IconName::Search,
    IconName::Settings,
    IconName::Square,
    IconName::Terminal,
    IconName::Trash,
    IconName::TriangleAlert,
    IconName::X,
];

static LOGO: LazyLock<Arc<Image>> = LazyLock::new(|| {
    Arc::new(Image::from_bytes(
        ImageFormat::Svg,
        include_bytes!("../../../assets/icon.svg").to_vec(),
    ))
});

pub const FILTERS: [Filter; 6] = [
    Filter::All,
    Filter::Failed,
    Filter::Warning,
    Filter::Retry,
    Filter::Updated,
    Filter::Clean,
];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Filter {
    All,
    Failed,
    Warning,
    Retry,
    Updated,
    Clean,
    Excluded,
    /// Archived (removed) repositories from `LibraryConfig.removed_repositories`.
    Archive,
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
            Self::Excluded | Self::Archive => false,
        }
    }
}

fn status_text(l: Locale, d: Diagnostic) -> &'static str {
    l.diagnostic(d).title
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Intent {
    Root,
    Rescan,
    Sync,
    SyncSelection,
    SyncVisible,
    Retry,
    RetrySelection,
    Single,
    RetrySingle,
    Preview,
    PreviewSelection,
    Cancel,
    Add,
    Removed,
    Settings,
    Reports,
    OpenLogs,
    Folder,
    Terminal,
    TerminalPick,
    Remote,
    Move,
    MoveSelection,
    ExcludeSelection,
    IncludeSelection,
    Remove,
    RemoveSelection,
    ToggleSidebar,
    SelectVisible,
    Copy,
    CopyPath,
    CopyRemoteUrl,
    Locks,
    SwitchSubmodulesHttps,
    ManageCategory,
    ArchiveRestore,
    ArchiveRestoreElsewhere,
    ArchivePurge,
    ArchiveOpenFolder,
    ArchiveOpenRemote,
    ArchiveOpenOriginal,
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
            Self::Commits => l.text(Text::CommitsFilter),
            Self::Stdout => "stdout",
            Self::Stderr => "stderr",
        }
    }
}

fn clamp_ratio(value: Option<f32>, min: f32, max: f32, default: f32) -> f32 {
    value
        .filter(|v| v.is_finite())
        .unwrap_or(default)
        .clamp(min, max)
}

impl Render for AppStore {
    fn render(&mut self, w: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let loaded = self.loaded.is_some();
        let idle = !self.is_visual_busy();
        let repo_total = self.loaded.as_ref().map_or(0, |d| d.inventory.repos.len());
        let banner = self.active_banner();

        let mut root = div()
            .id("app-root")
            .size_full()
            .flex()
            .flex_col()
            .track_focus(&self.focus_handle)
            .bg(cx.theme().background)
            .text_color(cx.theme().foreground)
            .child(self.command_bar(cx));

        if let Some(store::Banner {
            text: msg,
            error: is_err,
        }) = banner.clone()
        {
            let p = theme::palette(
                cx.theme().is_dark(),
                theme::high_contrast(self.settings.theme.as_deref()),
            );
            let bar = div()
                .id("banner-bar")
                .flex()
                .items_center()
                .gap_2()
                .px_2()
                .py_1()
                .when(is_err, |d| {
                    d.bg(rgb(p.badges[3].0))
                        .text_color(rgb(p.badges[3].1))
                        .border_b_1()
                        .border_color(rgb(p.badges[3].1))
                })
                .when(!is_err, |d| {
                    d.bg(cx.theme().secondary)
                        .text_color(cx.theme().secondary_foreground)
                })
                .child(
                    Icon::new(if is_err {
                        IconName::CircleX
                    } else {
                        IconName::Info
                    })
                    .small(),
                )
                .child(
                    div()
                        .id("banner")
                        .max_h(px(64.))
                        .flex_1()
                        .overflow_y_scroll()
                        .child(SelectableText::new("notice", msg)),
                )
                .child(
                    Button::new("dismiss")
                        .icon(Icon::new(IconName::X))
                        .tooltip(l.text(Text::Close))
                        .accessibility_label(l.text(Text::Close))
                        .compact()
                        .ghost()
                        .on_click(cx.listener(|s, _, _, cx| {
                            s.clear_banners();
                            cx.notify()
                        })),
                );
            root = root.child(bar);
        }

        let mut filters = div()
            .id("filter-bar")
            .flex()
            .flex_wrap()
            .items_center()
            .gap_1()
            .px_2()
            .py_1()
            .child(self.icon_btn(
                "sidebar",
                IconName::PanelLeft,
                l.text(Text::SidebarShortcut),
                Intent::ToggleSidebar,
                true,
                cx,
            ));
        for (i, (f, key)) in FILTERS
            .into_iter()
            .zip([
                Text::All,
                Text::Failed,
                Text::Warning,
                Text::Retryable,
                Text::Updated,
                Text::Clean,
            ])
            .enumerate()
        {
            let b = Button::new(("filter", i))
                .label(format!("{} {}", l.text(key), self.filter_counts[i]))
                .compact()
                .on_click(cx.listener(move |s, _, _, cx| {
                    s.filter = f;
                    s.refresh_rows(cx)
                }));
            filters = filters.child(if f == self.filter {
                b.secondary()
            } else {
                b.ghost()
            })
        }
        let excluded_btn = Button::new(("filter", 6usize))
            .icon(Icon::new(IconName::EyeOff))
            .label(format!(
                "{} {}",
                l.text(Text::Excluded),
                self.filter_counts[6]
            ))
            .compact()
            .on_click(cx.listener(|s, _, _, cx| {
                s.filter = Filter::Excluded;
                s.refresh_rows(cx);
            }));
        filters = filters
            .child(div().w(px(1.)).h(px(16.)).mx_1().bg(cx.theme().border))
            .child(if self.filter == Filter::Excluded {
                excluded_btn.secondary()
            } else {
                excluded_btn.ghost()
            });
        let (visible_retryable, all_retryable_checked) = {
            let rows = &self.table.read(cx).delegate().rows;
            let mut total = 0usize;
            let mut all_checked = true;
            for r in rows.iter().filter(|r| r.has_result && r.status.retryable()) {
                total += 1;
                if !self.checked.contains(&r.repo.path) {
                    all_checked = false;
                }
            }
            (total, total > 0 && all_checked)
        };
        let checked_retry_count = self.visible_retry(cx).len();
        filters = filters
            .child(
                div().min_w(px(160.)).flex_1().child(
                    Input::new(&self.search)
                        .id("repository-search")
                        .prefix(Icon::new(IconName::Search))
                        .cleanable(true),
                ),
            )
            .when(visible_retryable > 0, |bar| {
                let label = if all_retryable_checked {
                    l.text(Text::ClearRetryable)
                } else {
                    l.text(Text::SelectRetryable)
                };
                bar.child(
                    self.btn(
                        "check-visible",
                        label,
                        None,
                        Intent::SelectVisible,
                        idle,
                        cx,
                    )
                    .ghost(),
                )
                .when(checked_retry_count > 0, |bar| {
                    bar.child(
                        Button::new("retry-checked")
                            .compact()
                            .secondary()
                            .icon(Icon::new(IconName::RotateCcw))
                            .label(l.retry_selected(checked_retry_count))
                            .disabled(!idle)
                            .on_click(cx.listener(|s, _, w, cx| s.act(Intent::Retry, w, cx))),
                    )
                })
            });

        let scanning = matches!(self.busy, BusyGate::Scanning | BusyGate::SwitchingRoot);
        let mut main = div()
            .id("main-content")
            .flex_1()
            .min_h_0()
            .min_w_0()
            .overflow_hidden();
        if loaded {
            let panel = self.pane(w, banner.is_some(), cx).into_any_element();
            let side = self.sidebar_tree(cx);
            let view = cx.weak_entity();
            let sidebar_ratio = clamp_ratio(self.settings.sidebar_ratio, 0.12, 0.40, 0.18);
            main = main.child(
                h_resizable("library-split")
                    .with_state(&self.library_split)
                    .child(
                        resizable_panel()
                            .visible(self.sidebar)
                            .size(w.viewport_size().width * sidebar_ratio)
                            .size_range(px(140.)..px(420.))
                            .child(side),
                    )
                    .child(resizable_panel().min_h_0().child(panel))
                    .on_resize(move |state, w, cx| {
                        if let [a, b] = state.read(cx).sizes().as_slice() {
                            let ratio =
                                (a.as_f32() / (a.as_f32() + b.as_f32()).max(1.)).clamp(0.12, 0.40);
                            let _ = view.update(cx, |s, cx| {
                                if s.sidebar {
                                    s.settings.sidebar_ratio = Some(ratio);
                                    s.persist_window(w, cx);
                                }
                            });
                        }
                    }),
            );
        } else if scanning || (!idle && (self.root.is_some() || self.scanning_root.is_some())) {
            main = main.child(self.loading_panel(cx));
        } else {
            main = main
                .flex()
                .flex_col()
                .gap_3()
                .justify_center()
                .items_center()
                .child(
                    div()
                        .text_color(cx.theme().muted_foreground)
                        .child(l.text(Text::NoRoot)),
                )
                .child(
                    self.btn(
                        "onboarding",
                        l.text(Text::ChooseRoot),
                        Some(IconName::Folder),
                        Intent::Root,
                        idle,
                        cx,
                    )
                    .primary(),
                )
                .when(!self.settings.recent_library_roots.is_empty(), |m| {
                    let mut recent = div().flex().flex_col().items_center().gap_1();
                    for (i, p) in self
                        .settings
                        .recent_library_roots
                        .iter()
                        .take(5)
                        .enumerate()
                    {
                        let target = p.clone();
                        recent = recent.child(
                            Button::new(("onboarding-recent", i))
                                .compact()
                                .ghost()
                                .label(p.display().to_string())
                                .on_click(
                                    cx.listener(move |s, _, w, cx| s.scan(target.clone(), w, cx)),
                                ),
                        );
                    }
                    m.child(recent)
                });
        }

        let percent = if idle { None } else { self.progress.percent() };
        let status = if idle {
            let lead = format!("{} · {}", l.text(Text::Idle), l.count(repo_total));
            match self
                .last_run_summary
                .clone()
                .or_else(|| self.history_summary())
            {
                Some(run) => format!("{lead} · {run}"),
                None => lead,
            }
        } else {
            self.progress_text()
        };
        let has_reports = self.loaded.as_ref().is_some_and(|d| !d.reports.is_empty());
        let active_detail = if !idle {
            self.progress.active_summary(l).or_else(|| {
                (!self.progress.current.is_empty()).then(|| self.progress.current.clone())
            })
        } else {
            None
        };
        let footer = div()
            .id("status-footer")
            .flex()
            .items_center()
            .gap_2()
            .px_2()
            .py_1()
            .border_t_1()
            .border_color(cx.theme().border)
            .text_sm()
            .when(!idle, |bar| bar.child(Spinner::new()))
            .child(
                div()
                    .id("status-text")
                    .truncate()
                    .when(idle && has_reports, |t| {
                        t.cursor_pointer()
                            .hover(|s| s.underline())
                            .on_click(cx.listener(|s, _, w, cx| s.act(Intent::Reports, w, cx)))
                    })
                    .child(status),
            )
            .when_some(active_detail, |bar, text| {
                bar.child(
                    div()
                        .id("active-workers")
                        .min_w_0()
                        .truncate()
                        .text_color(cx.theme().muted_foreground)
                        .child(text),
                )
            })
            .child(div().flex_1())
            .when_some(percent, |bar, percent| {
                bar.child(
                    div().w(px(240.)).child(
                        Progress::new("run-progress")
                            .accessibility_label(l.text(Text::Running))
                            .value(percent),
                    ),
                )
            });

        root.child(filters).child(main).child(footer)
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
    let _log_guard = if check_startup {
        None
    } else {
        let level = initial.map(|s| s.effective_log_level()).unwrap_or_default();
        mygitpuller_core::logging::init(mygitpuller_core::logging::LogStream::Gui, level).ok()
    };
    let locale = initial
        .and_then(|s| s.language.as_ref())
        .and_then(|s| s.parse::<LocalePreference>().ok())
        .unwrap_or_default()
        .resolve();
    if !check_startup {
        tracing::info!(
            version = env!("CARGO_PKG_VERSION"),
            locale = locale.tag(),
            log_level = mygitpuller_core::logging::current_level().as_str(),
            "gui startup"
        );
        if let Err(err) = &settings {
            tracing::error!(error = %redact(&format!("{err:#}")), "failed to load appsettings.json");
        }
    }
    gpui_kit::application()
        .with_assets(assets::AppAssets)
        .run(move |cx| {
            gpui_kit::init(cx);
            gpui_kit::component::set_locale(locale.tag());
            let (settings, error) = match settings {
                Ok(s) => (s, None),
                Err(e) => (AppSettings::default(), Some(redact(&e.to_string()))),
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
                    s.show_error(e);
                    cx.notify()
                })
            }
        });
}
