use crate::{AppStore, Intent};
use chrono::{DateTime, Utc};
use gpui_kit::assets::IconName;
use gpui_kit::component::{
    ActiveTheme, Disableable, Icon, Sizable,
    checkbox::Checkbox,
    menu::{PopupMenu, PopupMenuItem},
    spinner::Spinner,
    table::{Column, ColumnSort, TableDelegate, TableState},
};
use gpui_kit::{
    App, Context, Div, ElementId, FontWeight, IntoElement, Pixels, SharedString, Stateful,
    WeakEntity, Window, div, prelude::*, px, rgb,
};
use mygitpuller_core::{
    inventory::Repository,
    path as libpath,
    sync::{Diagnostic, SyncStep},
};
use mygitpuller_i18n::{Locale, Text};
use std::{cmp::Ordering, collections::BTreeSet, path::PathBuf};

/// Logical column identifiers. Sorting state and user widths are keyed by these
/// so hiding a column never shifts another column's width or sort arrow.
pub const COL_CHECK: usize = 0;
pub const COL_NAME: usize = 1;
pub const COL_STATUS: usize = 2;
pub const COL_BRANCH: usize = 3;
pub const COL_AHEAD: usize = 4;
pub const COL_DELTA: usize = 5;
pub const COL_MESSAGE: usize = 6;
pub const COL_LAST: usize = 7;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LiveState {
    Queued,
    Running(SyncStep),
}

/// Restore readiness of an archived (removed) repository.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ArchiveState {
    Restorable,
    OriginalInUse,
    Missing,
    PendingDelete,
}

impl ArchiveState {
    pub fn of(record: &mygitpuller_core::config::RemovedRecord) -> Self {
        if record.delete_pending {
            Self::PendingDelete
        } else if !record.removed_path.is_dir() {
            Self::Missing
        } else if record.original_path.exists() {
            Self::OriginalInUse
        } else {
            Self::Restorable
        }
    }

    pub fn label(self, l: Locale) -> &'static str {
        l.text(match self {
            Self::Restorable => Text::ArchiveStatusRestorable,
            Self::OriginalInUse => Text::ArchiveStatusOriginalInUse,
            Self::Missing => Text::ArchiveStatusMissing,
            Self::PendingDelete => Text::ArchiveStatusPendingDelete,
        })
    }

    /// Longer explanation shown in the detail pane.
    pub fn hint(self, l: Locale) -> &'static str {
        l.text(match self {
            Self::Restorable => Text::RestoreOriginalAvailable,
            Self::OriginalInUse => Text::RestoreOriginalExists,
            Self::Missing => Text::RestoreArchiveMissing,
            Self::PendingDelete => Text::RestorePendingDelete,
        })
    }

    pub fn icon(self) -> IconName {
        match self {
            Self::Restorable => IconName::ArchiveRestore,
            Self::OriginalInUse => IconName::TriangleAlert,
            Self::Missing => IconName::CircleX,
            Self::PendingDelete => IconName::Trash,
        }
    }

    /// Index into `Palette::badges`.
    pub fn badge_index(self) -> usize {
        match self {
            Self::Restorable => 0,
            Self::OriginalInUse => 2,
            Self::Missing | Self::PendingDelete => 3,
        }
    }

    /// Whether a restore (to the original or another location) is possible.
    pub fn can_restore(self) -> bool {
        matches!(self, Self::Restorable | Self::OriginalInUse)
    }

    fn rank(self) -> u8 {
        match self {
            Self::PendingDelete => 0,
            Self::Missing => 1,
            Self::OriginalInUse => 2,
            Self::Restorable => 3,
        }
    }
}

#[derive(Clone, Copy)]
enum MenuTone {
    Normal,
    Primary,
    Warning,
    Danger,
}

fn styled_menu_item(
    label: impl Into<SharedString>,
    icon: IconName,
    tone: MenuTone,
    high_contrast: bool,
    disabled: bool,
    on_click: impl Fn(&gpui_kit::ClickEvent, &mut Window, &mut App) + 'static,
) -> PopupMenuItem {
    let label: SharedString = label.into();
    PopupMenuItem::element(move |_, cx| {
        let p = super::theme::palette(cx.theme().is_dark(), high_contrast);
        let mut row = div()
            .w_full()
            .flex()
            .items_center()
            .gap_2()
            .px_2()
            .py(px(3.))
            .my(px(1.))
            .rounded_md();
        // Text and icon colour only: a filled row reads as the hovered one.
        match tone {
            MenuTone::Normal => {}
            MenuTone::Primary => row = row.font_weight(FontWeight::SEMIBOLD),
            MenuTone::Warning => row = row.text_color(rgb(p.badges[2].1)),
            MenuTone::Danger => row = row.text_color(rgb(p.danger_text)),
        }
        row.child(Icon::new(icon).xsmall())
            .child(div().flex_1().truncate().child(label.clone()))
    })
    .disabled(disabled)
    .on_click(on_click)
}

/// Context menu shared between the table rows and the repository map tiles.
#[derive(Clone)]
pub(crate) struct RepoMenuTarget {
    pub path: PathBuf,
    pub is_excluded: bool,
    pub has_remote: bool,
    pub has_result: bool,
    pub status: Diagnostic,
    pub selected_ids: BTreeSet<String>,
    pub retry_count: usize,
    pub url_count: usize,
}

pub(crate) fn repo_context_menu(
    mut menu: PopupMenu,
    view: WeakEntity<AppStore>,
    locale: Locale,
    high_contrast: bool,
    busy: bool,
    target: &RepoMenuTarget,
) -> PopupMenu {
    let l = locale;
    let path = target.path.clone();
    let pid = libpath::identity(&path);
    let is_excluded = target.is_excluded;
    let in_multi = target.selected_ids.len() > 1 && target.selected_ids.contains(&pid);

    if in_multi {
        let count = target.selected_ids.len();
        let retry_count = target.retry_count;
        let url_count = target.url_count;
        let item =
            |label: String, icon: IconName, tone: MenuTone, action: Intent, disabled: bool| {
                let view = view.clone();
                styled_menu_item(
                    label,
                    icon,
                    tone,
                    high_contrast,
                    disabled,
                    move |_, w, cx| {
                        let _ = view.update(cx, |s, cx| s.act(action, w, cx));
                    },
                )
            };
        if is_excluded {
            return menu
                .item(item(
                    l.include_selected(count),
                    IconName::ArchiveRestore,
                    MenuTone::Primary,
                    Intent::IncludeSelection,
                    busy,
                ))
                .separator()
                .item(item(
                    l.copy_paths_count(count),
                    IconName::Copy,
                    MenuTone::Normal,
                    Intent::CopyPath,
                    false,
                ))
                .item(item(
                    l.copy_urls_count(url_count.max(1)),
                    IconName::Copy,
                    MenuTone::Normal,
                    Intent::CopyRemoteUrl,
                    url_count == 0,
                ));
        }
        menu = menu
            .item(item(
                l.sync_selected(count),
                IconName::Play,
                MenuTone::Primary,
                Intent::SyncSelection,
                busy,
            ))
            .item(item(
                l.preview_selected(count),
                IconName::Eye,
                MenuTone::Normal,
                Intent::PreviewSelection,
                busy,
            ));
        if retry_count > 0 {
            menu = menu.item(item(
                l.retry_selected_subset(retry_count),
                IconName::RotateCcw,
                MenuTone::Normal,
                Intent::RetrySelection,
                busy,
            ));
        }
        return menu
            .separator()
            .item(item(
                l.copy_paths_count(count),
                IconName::Copy,
                MenuTone::Normal,
                Intent::CopyPath,
                false,
            ))
            .item(item(
                l.copy_urls_count(url_count.max(1)),
                IconName::Copy,
                MenuTone::Normal,
                Intent::CopyRemoteUrl,
                url_count == 0,
            ))
            .separator()
            .item(item(
                l.move_selected(count),
                IconName::Folder,
                MenuTone::Normal,
                Intent::MoveSelection,
                busy,
            ))
            .separator()
            .item(item(
                l.exclude_selected(count),
                IconName::EyeOff,
                MenuTone::Warning,
                Intent::ExcludeSelection,
                busy,
            ))
            .item(item(
                l.remove_selected(count),
                IconName::Trash,
                MenuTone::Danger,
                Intent::RemoveSelection,
                busy,
            ));
    }

    let retryable = !is_excluded && target.has_result && target.status.retryable();
    let has_remote = target.has_remote;
    let item =
        |label: &'static str, icon: IconName, tone: MenuTone, action: Intent, disabled: bool| {
            let view = view.clone();
            let path = path.clone();
            styled_menu_item(
                label,
                icon,
                tone,
                high_contrast,
                disabled,
                move |_, w, cx| {
                    let _ = view.update(cx, |s, cx| {
                        s.select_single(path.clone(), cx);
                        s.act(action, w, cx);
                    });
                },
            )
        };
    if is_excluded {
        return menu
            .item(item(
                l.text(Text::IncludeInSync),
                IconName::ArchiveRestore,
                MenuTone::Primary,
                Intent::IncludeSelection,
                busy,
            ))
            .separator()
            .item(item(
                l.text(Text::OpenFolder),
                IconName::FolderOpen,
                MenuTone::Normal,
                Intent::Folder,
                false,
            ))
            .item(item(
                l.text(Text::Terminal),
                IconName::Terminal,
                MenuTone::Normal,
                Intent::Terminal,
                false,
            ))
            .item(item(
                l.text(Text::OtherTerminal),
                IconName::Terminal,
                MenuTone::Normal,
                Intent::TerminalPick,
                false,
            ))
            .item(item(
                l.text(Text::Remote),
                IconName::ExternalLink,
                MenuTone::Normal,
                Intent::Remote,
                !has_remote,
            ))
            .separator()
            .item(item(
                l.text(Text::CopyPath),
                IconName::Copy,
                MenuTone::Normal,
                Intent::CopyPath,
                false,
            ))
            .item(item(
                l.text(Text::CopyRemoteUrl),
                IconName::Copy,
                MenuTone::Normal,
                Intent::CopyRemoteUrl,
                !has_remote,
            ));
    }
    let is_sub_fail = target.has_result && target.status == Diagnostic::SubmoduleFailure;
    let show_sub_https = is_sub_fail
        || (target.has_result && target.status == Diagnostic::AuthenticationFailure)
        || path.join(".gitmodules").is_file();
    menu = menu.item(item(
        l.text(Text::SyncThisRepository),
        IconName::Play,
        MenuTone::Primary,
        Intent::Single,
        busy,
    ));
    if retryable {
        menu = menu.item(item(
            l.text(Text::Retry),
            IconName::RotateCcw,
            MenuTone::Normal,
            Intent::RetrySingle,
            busy,
        ));
    }
    if is_sub_fail {
        menu = menu.item(item(
            l.text(Text::SwitchSubmodulesHttps),
            IconName::RefreshCw,
            MenuTone::Warning,
            Intent::SwitchSubmodulesHttps,
            busy,
        ));
    }
    menu = menu
        .item(item(
            l.text(Text::Preview),
            IconName::Eye,
            MenuTone::Normal,
            Intent::PreviewSelection,
            busy,
        ))
        .separator()
        .item(item(
            l.text(Text::OpenFolder),
            IconName::FolderOpen,
            MenuTone::Normal,
            Intent::Folder,
            false,
        ))
        .item(item(
            l.text(Text::Terminal),
            IconName::Terminal,
            MenuTone::Normal,
            Intent::Terminal,
            false,
        ))
        .item(item(
            l.text(Text::OtherTerminal),
            IconName::Terminal,
            MenuTone::Normal,
            Intent::TerminalPick,
            false,
        ))
        .item(item(
            l.text(Text::Remote),
            IconName::ExternalLink,
            MenuTone::Normal,
            Intent::Remote,
            !has_remote,
        ))
        .separator()
        .item(item(
            l.text(Text::CopyPath),
            IconName::Copy,
            MenuTone::Normal,
            Intent::CopyPath,
            false,
        ))
        .item(item(
            l.text(Text::CopyRemoteUrl),
            IconName::Copy,
            MenuTone::Normal,
            Intent::CopyRemoteUrl,
            !has_remote,
        ))
        .separator()
        .item(item(
            l.text(Text::MoveCategory),
            IconName::Folder,
            MenuTone::Normal,
            Intent::Move,
            busy,
        ))
        .item(item(
            l.text(Text::CheckLocks),
            IconName::Lock,
            MenuTone::Normal,
            Intent::Locks,
            busy,
        ));
    if show_sub_https && !is_sub_fail {
        menu = menu.item(item(
            l.text(Text::SwitchSubmodulesHttps),
            IconName::RefreshCw,
            MenuTone::Normal,
            Intent::SwitchSubmodulesHttps,
            busy,
        ));
    }
    menu.separator()
        .item(item(
            l.text(Text::ExcludeFromSync),
            IconName::EyeOff,
            MenuTone::Warning,
            Intent::ExcludeSelection,
            busy,
        ))
        .item(item(
            l.text(Text::Remove),
            IconName::Trash,
            MenuTone::Danger,
            Intent::Remove,
            busy,
        ))
}

#[derive(Clone)]
pub struct Row {
    pub repo: Repository,
    pub status: Diagnostic,
    pub has_result: bool,
    pub excluded: bool,
    pub live: Option<LiveState>,
    pub delta: usize,
    pub message: String,
    pub last_at: Option<DateTime<Utc>>,
    /// `Some` for rows shown in the archive view.
    pub archive: Option<ArchiveState>,
}

/// Icon shown inside a status badge so state never depends on color alone.
pub fn status_icon(has_result: bool, d: Diagnostic) -> IconName {
    if !has_result {
        return IconName::Minus;
    }
    match d {
        Diagnostic::Clean => IconName::Check,
        Diagnostic::Updated => IconName::ArrowDown,
        Diagnostic::Warning | Diagnostic::StaleLockRemoved | Diagnostic::Canceled => {
            IconName::TriangleAlert
        }
        _ => IconName::CircleX,
    }
}

impl Row {
    fn value(&self, col: usize, l: Locale) -> String {
        match col {
            COL_NAME => {
                if self.repo.category.is_empty() {
                    self.repo.name.clone()
                } else {
                    format!("{} / {}", self.repo.category, self.repo.name)
                }
            }
            COL_STATUS => {
                if let Some(a) = self.archive {
                    a.label(l).into()
                } else if self.excluded {
                    l.text(Text::ExcludedStatus).into()
                } else {
                    match self.live {
                        Some(LiveState::Running(step)) => l.sync_step(step).into(),
                        Some(LiveState::Queued) => l.sync_step(SyncStep::Queued).into(),
                        None if !self.has_result => l.text(Text::NotRun).into(),
                        None => super::status_text(l, self.status).into(),
                    }
                }
            }
            COL_BRANCH => format!(
                "{} · {}",
                self.repo.branch.as_deref().unwrap_or("HEAD"),
                self.repo.head.as_deref().unwrap_or("—")
            ),
            COL_AHEAD => format!(
                "{} / {}",
                self.repo.ahead.map_or("—".into(), |n| n.to_string()),
                self.repo.behind.map_or("—".into(), |n| n.to_string())
            ),
            COL_DELTA => {
                if self.excluded {
                    "—".into()
                } else {
                    self.delta.to_string()
                }
            }
            COL_MESSAGE => {
                if self.excluded || self.archive.is_some() {
                    self.message.clone()
                } else {
                    match self.live {
                        Some(LiveState::Running(step)) => l.sync_step(step).into(),
                        Some(LiveState::Queued) => l.sync_step(SyncStep::Queued).into(),
                        None => self.message.clone(),
                    }
                }
            }
            // Archives of one repository are told apart by when they were removed.
            COL_LAST if self.archive.is_some() => self.last_at.map_or_else(String::new, |t| {
                t.with_timezone(&chrono::Local)
                    .format("%Y-%m-%d %H:%M")
                    .to_string()
            }),
            COL_LAST => self.last_at.map_or_else(String::new, |t| {
                l.relative_age((Utc::now() - t).num_seconds())
            }),
            _ => String::new(),
        }
    }

    fn status_rank(&self) -> u8 {
        if let Some(a) = self.archive {
            a.rank()
        } else if self.excluded {
            7
        } else if !self.has_result {
            6
        } else {
            self.status.severity_rank()
        }
    }
}

pub struct Rows {
    pub high_contrast: bool,
    pub busy: bool,
    pub view: WeakEntity<AppStore>,
    pub locale: Locale,
    pub rows: Vec<Row>,
    pub checked: BTreeSet<PathBuf>,
    pub selected_path: Option<PathBuf>,
    pub selected_paths: BTreeSet<PathBuf>,
    /// `(logical column, ascending)`.
    pub sort: (usize, bool),
    /// User widths keyed by logical column.
    pub widths: [Option<Pixels>; 8],
    pub show_check: bool,
    pub show_ahead_behind: bool,
    /// Archive view: shows name, restore state, original location and removal date.
    pub archive_mode: bool,
    pub suppressed_select_events: usize,
}

impl Rows {
    pub fn take_suppressed_select_event(&mut self) -> bool {
        if self.suppressed_select_events > 0 {
            self.suppressed_select_events -= 1;
            true
        } else {
            false
        }
    }

    /// Display order of logical columns.
    pub fn visible_columns(&self) -> Vec<usize> {
        if self.archive_mode {
            return vec![COL_NAME, COL_STATUS, COL_MESSAGE, COL_LAST];
        }
        (0..8)
            .filter(|&c| {
                (c != COL_CHECK || self.show_check) && (c != COL_AHEAD || self.show_ahead_behind)
            })
            .collect()
    }

    fn logical(&self, display: usize) -> usize {
        self.visible_columns()
            .get(display)
            .copied()
            .unwrap_or(COL_NAME)
    }

    pub fn order(&mut self) {
        let (col, asc) = self.sort;
        let locale = self.locale;
        self.rows.sort_by(|a, b| {
            let o = match col {
                COL_NAME => a
                    .value(COL_NAME, locale)
                    .to_lowercase()
                    .cmp(&b.value(COL_NAME, locale).to_lowercase()),
                COL_STATUS => a.status_rank().cmp(&b.status_rank()),
                COL_AHEAD => (a.repo.ahead, a.repo.behind).cmp(&(b.repo.ahead, b.repo.behind)),
                COL_DELTA => a.delta.cmp(&b.delta),
                COL_LAST => a.last_at.cmp(&b.last_at),
                _ => a.value(col, locale).cmp(&b.value(col, locale)),
            };
            let o = if asc { o } else { o.reverse() };
            if o == Ordering::Equal {
                libpath::identity(&a.repo.path).cmp(&libpath::identity(&b.repo.path))
            } else {
                o
            }
        });
    }
}

impl TableDelegate for Rows {
    fn rows_count(&self, _: &App) -> usize {
        self.rows.len()
    }

    fn columns_count(&self, _: &App) -> usize {
        self.visible_columns().len()
    }

    fn column(&self, display: usize, _: &App) -> Column {
        let l = self.locale;
        let i = self.logical(display);
        let label = match i {
            COL_CHECK => l.text(Text::RetrySelectCol),
            COL_NAME => l.text(Text::Name),
            COL_STATUS => l.text(Text::Status),
            COL_BRANCH => l.text(Text::BranchHead),
            COL_AHEAD => "↑ / ↓",
            COL_DELTA => l.text(Text::NewCommitsCol),
            COL_MESSAGE if self.archive_mode => l.text(Text::OriginalLocationCol),
            COL_MESSAGE => l.text(Text::Message),
            _ if self.archive_mode => l.text(Text::RemovedAtCol),
            _ => l.text(Text::LastSync),
        };
        let default_w = [40., 260., 160., 165., 85., 76., 250., 110.][i];
        // Archive columns use fixed defaults so they never overwrite the main view's widths.
        let width = if self.archive_mode {
            px([40., 300., 170., 165., 85., 76., 430., 150.][i])
        } else {
            self.widths[i].unwrap_or(px(default_w))
        };
        let mut c = Column::new(format!("column-{i}"), label).width(width);
        if i == COL_CHECK {
            c.resizable(false).fixed_left().text_center()
        } else {
            c = c.sortable();
            if i == COL_DELTA {
                c = c.text_right();
            }
            if self.sort.0 == i {
                c = if self.sort.1 {
                    c.ascending()
                } else {
                    c.descending()
                };
            }
            c
        }
    }

    fn render_th(
        &mut self,
        display: usize,
        _: &mut Window,
        cx: &mut Context<TableState<Self>>,
    ) -> impl IntoElement {
        if self.logical(display) == COL_CHECK {
            div()
                .size_full()
                .flex()
                .items_center()
                .justify_center()
                .text_color(cx.theme().muted_foreground)
                .child(Icon::new(IconName::RotateCcw).xsmall())
        } else {
            div().w_full().child(self.column(display, cx).name)
        }
    }

    fn perform_sort(
        &mut self,
        display: usize,
        sort: ColumnSort,
        _: &mut Window,
        cx: &mut Context<TableState<Self>>,
    ) {
        self.sort = (self.logical(display), sort != ColumnSort::Descending);
        self.order();
        let weak = cx.entity().downgrade();
        cx.defer(move |cx| {
            let _ = weak.update(cx, |table, cx| {
                let pos = table.delegate().selected_path.as_ref().and_then(|sel| {
                    let target_id = libpath::identity(sel);
                    table
                        .delegate()
                        .rows
                        .iter()
                        .position(|r| libpath::identity(&r.repo.path) == target_id)
                });
                if table.selected_row() != pos {
                    table.delegate_mut().suppressed_select_events += 1;
                    if let Some(idx) = pos {
                        table.set_selected_row(idx, cx);
                    } else {
                        table.clear_selection(cx);
                    }
                }
            });
        });
        cx.notify()
    }

    fn render_td(
        &mut self,
        row: usize,
        display: usize,
        _: &mut Window,
        cx: &mut Context<TableState<Self>>,
    ) -> impl IntoElement {
        let col = self.logical(display);
        let r = &self.rows[row];
        if col == COL_CHECK {
            if r.excluded || !r.has_result || !r.status.retryable() {
                return div().size_full().into_any_element();
            }
            let path = r.repo.path.clone();
            let owner = self.view.clone();
            let check_id = ElementId::Name(SharedString::from(format!(
                "retry:{}",
                libpath::identity(&path)
            )));
            div()
                .size_full()
                .flex()
                .items_center()
                .justify_center()
                .child(
                    Checkbox::new(check_id)
                        .accessibility_label(format!(
                            "{} · {}",
                            self.locale.text(Text::Retry),
                            r.repo.name
                        ))
                        .checked(self.checked.contains(&path))
                        .disabled(self.busy)
                        .on_click(move |checked, _, cx| {
                            let _ = owner.update(cx, |s, cx| {
                                if *checked {
                                    s.checked.insert(path.clone());
                                } else {
                                    s.checked.remove(&path);
                                }
                                s.table.update(cx, |t, cx| {
                                    t.delegate_mut().checked = s.checked.clone();
                                    cx.notify();
                                });
                                cx.notify();
                            });
                        }),
                )
                .into_any_element()
        } else if col == COL_STATUS {
            let p = super::theme::palette(cx.theme().is_dark(), self.high_contrast);
            if let Some(a) = r.archive {
                let (bg, fg) = p.badges[a.badge_index()];
                return div()
                    .flex()
                    .items_center()
                    .gap_1()
                    .px_2()
                    .rounded_md()
                    .bg(rgb(bg))
                    .text_color(rgb(fg))
                    .child(Icon::new(a.icon()).xsmall())
                    .child(div().truncate().child(a.label(self.locale)))
                    .into_any_element();
            }
            if r.excluded {
                let (bg, fg) = p.neutral_badge();
                return div()
                    .flex()
                    .items_center()
                    .gap_1()
                    .px_2()
                    .rounded_md()
                    .bg(rgb(bg))
                    .text_color(rgb(fg))
                    .child(Icon::new(IconName::EyeOff).xsmall())
                    .child(div().truncate().child(r.value(col, self.locale)))
                    .into_any_element();
            }
            match r.live {
                Some(LiveState::Running(_)) => {
                    let (bg, fg) = p.active_badge();
                    div()
                        .flex()
                        .items_center()
                        .gap_1()
                        .px_2()
                        .rounded_md()
                        .bg(rgb(bg))
                        .text_color(rgb(fg))
                        .child(Spinner::new().xsmall())
                        .child(div().truncate().child(r.value(col, self.locale)))
                        .into_any_element()
                }
                Some(LiveState::Queued) => {
                    let (bg, fg) = p.neutral_badge();
                    div()
                        .flex()
                        .items_center()
                        .gap_1()
                        .px_2()
                        .rounded_md()
                        .bg(rgb(bg))
                        .text_color(rgb(fg))
                        .child(Icon::new(IconName::Minus).xsmall())
                        .child(div().truncate().child(r.value(col, self.locale)))
                        .into_any_element()
                }
                None => {
                    let (bg, fg) = if !r.has_result {
                        p.neutral_badge()
                    } else {
                        p.badge(r.status)
                    };
                    div()
                        .flex()
                        .items_center()
                        .gap_1()
                        .px_2()
                        .rounded_md()
                        .bg(rgb(bg))
                        .text_color(rgb(fg))
                        .child(Icon::new(status_icon(r.has_result, r.status)).xsmall())
                        .child(div().truncate().child(r.value(col, self.locale)))
                        .into_any_element()
                }
            }
        } else if col == COL_NAME && !r.repo.category.is_empty() {
            div()
                .flex()
                .min_w_0()
                .gap_1()
                .child(
                    div()
                        .flex_shrink_0()
                        .text_color(cx.theme().muted_foreground)
                        .child(format!("{} /", r.repo.category)),
                )
                .child(div().truncate().child(r.repo.name.clone()))
                .into_any_element()
        } else if col == COL_MESSAGE && r.archive.is_some() {
            div()
                .truncate()
                .font_family(crate::MONO_FONT)
                .text_color(cx.theme().muted_foreground)
                .child(r.message.clone())
                .into_any_element()
        } else {
            div()
                .truncate()
                .child(r.value(col, self.locale))
                .into_any_element()
        }
    }

    fn render_tr(
        &mut self,
        row_ix: usize,
        _: &mut Window,
        cx: &mut Context<TableState<Self>>,
    ) -> Stateful<Div> {
        let mut tr = div().id(("row", row_ix));
        let Some(row) = self.rows.get(row_ix) else {
            return tr;
        };
        let pid = libpath::identity(&row.repo.path);
        let in_selection = self
            .selected_paths
            .iter()
            .any(|p| libpath::identity(p) == pid);
        if in_selection {
            let p = super::theme::palette(cx.theme().is_dark(), self.high_contrast);
            tr = tr.bg(rgb(p.selected));
        }
        let owner = self.view.clone();
        tr.on_click(move |event, _, cx| {
            let m = event.modifiers();
            if m.control || m.platform || m.shift {
                let _ = owner.update(cx, |s, cx| {
                    s.handle_row_click(row_ix, m.control || m.platform, m.shift, cx)
                });
            }
        })
    }

    fn cell_label(&self, row: usize, display: usize, _: &App) -> Option<SharedString> {
        let col = self.logical(display);
        self.rows.get(row).map(|r| r.value(col, self.locale).into())
    }

    fn context_menu(
        &mut self,
        row: usize,
        menu: PopupMenu,
        _: &mut Window,
        _: &mut Context<TableState<Self>>,
    ) -> PopupMenu {
        let Some(row_data) = self.rows.get(row) else {
            return menu;
        };
        let path = row_data.repo.path.clone();
        let pid = libpath::identity(&path);
        let in_multi = self.selected_paths.len() > 1
            && self
                .selected_paths
                .iter()
                .any(|p| libpath::identity(p) == pid);

        if let Some(state) = row_data.archive {
            return self.archive_context_menu(menu, row, state, in_multi);
        }

        let selected_ids: BTreeSet<String> = self
            .selected_paths
            .iter()
            .map(|p| libpath::identity(p))
            .collect();
        let retry_count = if in_multi {
            self.rows
                .iter()
                .filter(|r| {
                    !r.excluded
                        && selected_ids.contains(&libpath::identity(&r.repo.path))
                        && r.has_result
                        && r.status.retryable()
                })
                .count()
        } else {
            0
        };
        let url_count = if in_multi {
            self.rows
                .iter()
                .filter(|r| {
                    selected_ids.contains(&libpath::identity(&r.repo.path))
                        && r.repo.remote_url.is_some()
                })
                .count()
        } else {
            0
        };
        let target = RepoMenuTarget {
            path,
            is_excluded: row_data.excluded,
            has_remote: row_data.repo.remote_url.is_some(),
            has_result: row_data.has_result,
            status: row_data.status,
            selected_ids,
            retry_count,
            url_count,
        };
        repo_context_menu(
            menu,
            self.view.clone(),
            self.locale,
            self.high_contrast,
            self.busy,
            &target,
        )
    }
}

impl Rows {
    fn archive_context_menu(
        &self,
        menu: PopupMenu,
        row: usize,
        state: ArchiveState,
        in_multi: bool,
    ) -> PopupMenu {
        let Some(row_data) = self.rows.get(row) else {
            return menu;
        };
        let (restorable_picks, total_selected) = if in_multi {
            let ids: BTreeSet<String> = self
                .selected_paths
                .iter()
                .map(|p| libpath::identity(p))
                .collect();
            let selected: Vec<&Row> = self
                .rows
                .iter()
                .filter(|r| ids.contains(&libpath::identity(&r.repo.path)))
                .collect();
            let items: Vec<_> = selected
                .iter()
                .filter_map(|r| Some((PathBuf::from(&r.message), r.last_at, r.archive?)))
                .collect();
            (
                crate::archive::plan_restore(&items).picks.len(),
                selected.len(),
            )
        } else {
            (0, 1)
        };
        archive_menu(
            menu,
            self.view.clone(),
            self.locale,
            self.high_contrast,
            self.busy,
            &ArchiveMenuTarget {
                path: row_data.repo.path.clone(),
                state,
                has_remote: row_data.repo.remote_url.is_some(),
                in_multi,
                restorable_picks,
                total_selected,
            },
        )
    }
}

pub(crate) struct ArchiveMenuTarget {
    pub path: PathBuf,
    pub state: ArchiveState,
    pub has_remote: bool,
    pub in_multi: bool,
    pub restorable_picks: usize,
    pub total_selected: usize,
}

pub(crate) fn archive_menu(
    menu: PopupMenu,
    view: WeakEntity<AppStore>,
    l: Locale,
    high_contrast: bool,
    busy: bool,
    target: &ArchiveMenuTarget,
) -> PopupMenu {
    if target.in_multi {
        let item = |label: String, icon: IconName, tone: MenuTone, action: Intent, disabled| {
            let view = view.clone();
            styled_menu_item(
                label,
                icon,
                tone,
                high_contrast,
                disabled,
                move |_, w, cx| {
                    let _ = view.update(cx, |s, cx| s.act(action, w, cx));
                },
            )
        };
        return menu
            .item(item(
                l.restore_selected(target.restorable_picks, target.total_selected),
                IconName::ArchiveRestore,
                MenuTone::Primary,
                Intent::ArchiveRestore,
                busy || target.restorable_picks == 0,
            ))
            .separator()
            .item(item(
                l.purge_selected(target.total_selected),
                IconName::Trash,
                MenuTone::Danger,
                Intent::ArchivePurge,
                busy,
            ));
    }
    let path = target.path.clone();
    let item = |label: &'static str, icon: IconName, tone: MenuTone, action: Intent, disabled| {
        let view = view.clone();
        let path = path.clone();
        styled_menu_item(
            label,
            icon,
            tone,
            high_contrast,
            disabled,
            move |_, w, cx| {
                let _ = view.update(cx, |s, cx| {
                    s.select_single(path.clone(), cx);
                    s.act(action, w, cx);
                });
            },
        )
    };
    let purge_label = match target.state {
        ArchiveState::Missing => l.text(Text::ArchiveCleanRecord),
        ArchiveState::PendingDelete => l.text(Text::ArchiveFinishDelete),
        _ => l.text(Text::PurgeEllipsis),
    };
    let purge_tone = if target.state == ArchiveState::Missing {
        MenuTone::Normal
    } else {
        MenuTone::Danger
    };
    menu.item(item(
        l.text(Text::Restore),
        IconName::ArchiveRestore,
        MenuTone::Primary,
        Intent::ArchiveRestore,
        busy || target.state != ArchiveState::Restorable,
    ))
    .item(item(
        l.text(Text::RestoreElsewhere),
        IconName::Folder,
        MenuTone::Normal,
        Intent::ArchiveRestoreElsewhere,
        busy || !target.state.can_restore(),
    ))
    .separator()
    .item(item(
        l.text(Text::OpenFolder),
        IconName::FolderOpen,
        MenuTone::Normal,
        Intent::ArchiveOpenFolder,
        target.state == ArchiveState::Missing,
    ))
    .item(item(
        l.text(Text::Remote),
        IconName::ExternalLink,
        MenuTone::Normal,
        Intent::ArchiveOpenRemote,
        !target.has_remote,
    ))
    .item(item(
        l.text(Text::OpenOriginalFolder),
        IconName::FolderOpen,
        MenuTone::Normal,
        Intent::ArchiveOpenOriginal,
        false,
    ))
    .separator()
    .item(item(
        purge_label,
        IconName::Trash,
        purge_tone,
        Intent::ArchivePurge,
        busy,
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn optional_columns_hide_by_default_and_widths_stay_keyed_by_logical_id() {
        let mut rows = Rows {
            high_contrast: false,
            busy: false,
            view: WeakEntity::new_invalid(),
            locale: Locale::En,
            rows: vec![],
            checked: BTreeSet::new(),
            selected_path: None,
            selected_paths: BTreeSet::new(),
            sort: (COL_NAME, true),
            widths: [None; 8],
            show_check: false,
            show_ahead_behind: false,
            archive_mode: false,
            suppressed_select_events: 0,
        };
        assert_eq!(
            rows.visible_columns(),
            vec![
                COL_NAME,
                COL_STATUS,
                COL_BRANCH,
                COL_DELTA,
                COL_MESSAGE,
                COL_LAST
            ]
        );
        assert_eq!(rows.logical(3), COL_DELTA);
        rows.show_check = true;
        assert_eq!(rows.visible_columns()[0], COL_CHECK);
        assert_eq!(rows.logical(4), COL_DELTA);
        rows.show_ahead_behind = true;
        assert_eq!(rows.logical(4), COL_AHEAD);
        assert_eq!(rows.visible_columns().len(), 8);
    }

    #[test]
    fn status_icons_cover_every_state_without_relying_on_color() {
        assert_eq!(status_icon(false, Diagnostic::Clean), IconName::Minus);
        assert_eq!(status_icon(true, Diagnostic::Clean), IconName::Check);
        assert_eq!(status_icon(true, Diagnostic::Updated), IconName::ArrowDown);
        assert_eq!(
            status_icon(true, Diagnostic::Warning),
            IconName::TriangleAlert
        );
        assert_eq!(
            status_icon(true, Diagnostic::NetworkTimeout),
            IconName::CircleX
        );
    }
}
