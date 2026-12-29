#![cfg_attr(target_os = "windows", windows_subsystem = "windows")]
mod actions;
mod archive;
mod assets;
mod categories;
mod chrome;
mod detail;
mod dialogs;
mod map;
mod map_model;
mod reports;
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
    button::{Button, ButtonVariants},
    input::{Input, InputEvent, InputState},
    menu::{DropdownMenu, PopupMenuItem},
    progress::Progress,
    spinner::Spinner,
    table::{TableEvent, TableState},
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
    cell::RefCell,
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

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Filter {
    All,
    Excluded,
    /// Archived (removed) repositories from `LibraryConfig.removed_repositories`.
    Archive,
}

fn status_text(l: Locale, d: Diagnostic) -> &'static str {
    l.diagnostic(d).title
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Intent {
    Root,
    Rescan,
    Sync,
    SyncSelection,
    SyncVisible,
    SyncCategory,
    OpenCategoryFolder,
    RenameCategory,
    Retry,
    RetrySelection,
    RetryIssue,
    ExcludeIssue,
    CopyIssueList,
    ReviewKeptFiles,
    Single,
    RetrySingle,
    Preview,
    PreviewSelection,
    Cancel,
    Add,
    Removed,
    ShowExcluded,
    ShowMap,
    ShowNotifications,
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

fn update_window_title(w: &mut Window, root: Option<&Path>) {
    thread_local! {
        static LAST_TITLE: RefCell<String> = const { RefCell::new(String::new()) };
    }
    let title = match root
        .and_then(|p| p.file_name())
        .and_then(|n| n.to_str())
        .filter(|n| !n.is_empty())
    {
        Some(name) => format!("MyGitPuller — {name}"),
        None => "MyGitPuller".to_owned(),
    };
    LAST_TITLE.with(|last| {
        let mut last = last.borrow_mut();
        if *last != title {
            w.set_window_title(&title);
            *last = title;
        }
    });
}

impl Render for AppStore {
    fn render(&mut self, w: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        update_window_title(w, self.root.as_deref().or(self.scanning_root.as_deref()));

        if self.pending_kept_dialog.is_some() && !w.has_active_dialog(cx) && !self.close_after {
            cx.defer_in(w, |s, w, cx| {
                if !w.has_active_dialog(cx)
                    && !s.close_after
                    && let Some(paths) = s.pending_kept_dialog.take()
                {
                    s.kept_files_dialog(paths, w, cx);
                }
            });
        }

        let l = self.locale;
        let loaded = self.loaded.is_some();
        let idle = !self.is_visual_busy();
        let banner = self.active_banner();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let p = theme::palette(cx.theme().is_dark(), high);

        let mut root = div()
            .id("app-root")
            .size_full()
            .flex()
            .flex_col()
            .track_focus(&self.focus_handle)
            .bg(rgb(p.bg))
            .text_color(rgb(p.fg))
            .text_size(px(14.))
            .child(self.command_bar(cx))
            .when_some(self.activity_bar(cx), |r, bar| r.child(bar));

        if let Some(store::Banner {
            text: msg,
            error: is_err,
        }) = banner.clone()
        {
            let bar = div()
                .id("banner-bar")
                .flex()
                .items_center()
                .gap_2()
                .px(px(20.))
                .py(px(6.))
                .when(is_err, |d| {
                    d.bg(rgb(p.badges[3].0))
                        .text_color(rgb(p.badges[3].1))
                        .border_b_1()
                        .border_color(rgb(p.badges[3].1))
                })
                .when(!is_err, |d| {
                    d.bg(rgb(p.fold))
                        .text_color(rgb(p.fg))
                        .border_b_1()
                        .border_color(rgb(p.line))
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

        let scanning = matches!(self.busy, BusyGate::Scanning | BusyGate::SwitchingRoot);
        let mut main = div()
            .id("main-content")
            .flex_1()
            .min_h_0()
            .min_w_0()
            .overflow_hidden()
            .flex();

        if loaded {
            if self.filter == Filter::Archive {
                let list = self.render_archive_list(w, cx).into_any_element();
                let panel = self.render_archive_panel(w, cx);
                main = main
                    .child(
                        div()
                            .id("archive-pane")
                            .test_support()
                            .flex_1()
                            .min_w_0()
                            .min_h_0()
                            .h_full()
                            .overflow_hidden()
                            .child(list),
                    )
                    .child(panel);
            } else if self.filter == Filter::Excluded {
                let list = self.render_excluded_list(w, cx).into_any_element();
                let panel = self.render_excluded_panel(w, cx);
                main = main
                    .child(
                        div()
                            .id("excluded-pane")
                            .test_support()
                            .flex_1()
                            .min_w_0()
                            .min_h_0()
                            .h_full()
                            .overflow_hidden()
                            .child(list),
                    )
                    .child(panel);
            } else {
                let map = self.render_map(w, cx).into_any_element();
                let detail = self.render_detail_panel(w, cx);
                main = main
                    .child(
                        div()
                            .id("map-pane")
                            .test_support()
                            .flex_1()
                            .min_w_0()
                            .min_h_0()
                            .h_full()
                            .overflow_hidden()
                            .child(map),
                    )
                    .child(detail);
            }
        } else if scanning || (!idle && (self.root.is_some() || self.scanning_root.is_some())) {
            main = main.child(self.loading_panel(cx));
        } else {
            main = main
                .flex_col()
                .gap_3()
                .justify_center()
                .items_center()
                .child(
                    img(LOGO.clone())
                        .id("onboarding-logo")
                        .size(px(48.))
                        .flex_shrink_0(),
                )
                .child(div().text_color(rgb(p.muted)).child(l.text(Text::NoRoot)))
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
                    for (i, rp) in self
                        .settings
                        .recent_library_roots
                        .iter()
                        .take(5)
                        .enumerate()
                    {
                        let target = rp.clone();
                        recent = recent.child(
                            Button::new(("onboarding-recent", i))
                                .compact()
                                .ghost()
                                .label(rp.display().to_string())
                                .on_click(
                                    cx.listener(move |s, _, w, cx| s.scan(target.clone(), w, cx)),
                                ),
                        );
                    }
                    m.child(recent)
                });
        }

        root.child(main)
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
