//! Archive (removed repositories) view styled to match the E-plan layout:
//! left scrollable list with status filter chips and status-bar rows,
//! right 380px/wide detail panel.

use crate::map_model::GridLayout;
use crate::store::{Notice, NoticeLevel, NoticeSource};
use crate::table::{ArchiveMenuTarget, ArchiveState, archive_menu};
use crate::theme::{self, Palette};
use crate::*;
use gpui_kit::accesskit::Role;
use gpui_kit::component::{ActiveTheme, menu::ContextMenuExt, scroll::ScrollableElement as _};
#[cfg(test)]
use mygitpuller_core::management;
use mygitpuller_core::{config::RemovedRecord, path as libpath};

/// Filter segment for the archive list view.
#[derive(Clone, Copy, Default, PartialEq, Eq, Debug)]
pub enum ArchiveFilter {
    #[default]
    All,
    Restorable,
    Issues,
}

impl ArchiveFilter {
    fn matches(self, state: ArchiveState) -> bool {
        match self {
            Self::All => true,
            Self::Restorable => state == ArchiveState::Restorable,
            Self::Issues => state != ArchiveState::Restorable,
        }
    }
}

/// Which of several selected archives a bulk restore will bring back.
#[derive(Debug, Default, PartialEq, Eq)]
pub(crate) struct RestorePlan {
    /// Indices into the input, newest removal first.
    pub picks: Vec<usize>,
    /// Archives that cannot return to their original location.
    pub blocked: usize,
    /// Older archives of a location another pick already restores.
    pub superseded: usize,
}

/// Only one archive can return to a location, so the newest removal wins.
pub(crate) fn plan_restore(
    items: &[(PathBuf, Option<chrono::DateTime<chrono::Utc>>, ArchiveState)],
) -> RestorePlan {
    let mut plan = RestorePlan::default();
    let mut order: Vec<usize> = (0..items.len()).collect();
    order.sort_by_key(|&i| std::cmp::Reverse(items[i].1));
    let mut taken = BTreeSet::new();
    for i in order {
        if items[i].2 != ArchiveState::Restorable {
            plan.blocked += 1;
        } else if taken.insert(libpath::identity(&items[i].0)) {
            plan.picks.push(i);
        } else {
            plan.superseded += 1;
        }
    }
    plan
}

pub(crate) fn removed_at(record: &RemovedRecord) -> Option<chrono::DateTime<chrono::Utc>> {
    chrono::DateTime::parse_from_rfc3339(&record.removed_at)
        .ok()
        .map(|t| t.with_timezone(&chrono::Utc))
}

fn plan_records(selected: &[(RemovedRecord, ArchiveState)]) -> RestorePlan {
    let items: Vec<_> = selected
        .iter()
        .map(|(r, s)| (r.original_path.clone(), removed_at(r), *s))
        .collect();
    plan_restore(&items)
}

/// Restores each archive to its original location; a failure does not stop the
/// rest. `targets` are (name, archive path) pairs.
#[cfg(test)]
pub(crate) fn restore_all(
    root: &Path,
    targets: Vec<(String, String)>,
    cancel: &Cancellation,
) -> store::Outcome {
    let mut done = 0;
    let mut failed = vec![];
    for (name, path) in targets {
        if cancel.is_canceled() {
            break;
        }
        match management::restore(root, &path, None, None, cancel) {
            Ok(_) => done += 1,
            Err(_) if cancel.is_canceled() => break,
            Err(e) => failed.push((name, format!("{e:#}"))),
        }
    }
    store::Outcome::Restored {
        done,
        failed,
        canceled: cancel.is_canceled(),
        loaded: None,
    }
}

fn state_colors(state: ArchiveState, p: Palette) -> (u32, u32) {
    match state {
        ArchiveState::Restorable => (p.accent, p.accent),
        ArchiveState::OriginalInUse => (p.warn, p.warn_fg),
        ArchiveState::Missing | ArchiveState::PendingDelete => (p.bad, p.bad_fg),
    }
}

fn state_headline(state: ArchiveState, l: Locale) -> &'static str {
    l.text(match state {
        ArchiveState::Restorable => Text::ArchiveRestorableHeadline,
        ArchiveState::OriginalInUse => Text::ArchiveInUseHeadline,
        ArchiveState::Missing => Text::ArchiveMissingHeadline,
        ArchiveState::PendingDelete => Text::ArchivePendingDeleteHeadline,
    })
}

#[derive(Clone, Copy)]
enum ArchiveBtnTone {
    Primary,
    Outline,
    Danger,
}

fn archive_btn(
    id: impl Into<ElementId>,
    label: impl Into<SharedString>,
    tone: ArchiveBtnTone,
    enabled: bool,
    dark: bool,
    p: Palette,
) -> Stateful<Div> {
    let bg = match tone {
        ArchiveBtnTone::Danger => Some(p.bad),
        ArchiveBtnTone::Primary => Some(p.fg),
        ArchiveBtnTone::Outline => None,
    };
    let fg = match tone {
        ArchiveBtnTone::Danger => p.on_bad,
        ArchiveBtnTone::Primary => p.bg,
        ArchiveBtnTone::Outline => p.fg,
    };
    let hover_bg = match bg {
        Some(base) => theme::tile_hover(base, dark, p.is_high_contrast),
        None => p.hover,
    };
    div()
        .id(id.into())
        .role(Role::Button)
        .tab_stop(enabled)
        .h(px(38.))
        .px(px(if matches!(tone, ArchiveBtnTone::Outline) {
            14.
        } else {
            16.
        }))
        .rounded(px(6.))
        .flex()
        .items_center()
        .justify_center()
        .whitespace_nowrap()
        .text_size(px(14.))
        .text_color(rgb(fg))
        .when_some(bg, |d, fill| {
            d.bg(rgb(fill)).font_weight(FontWeight::SEMIBOLD)
        })
        .when(bg.is_none(), |d| {
            d.border_1().border_color(rgb(p.line_strong))
        })
        .when(!enabled, |d| d.opacity(0.45))
        .when(enabled, |d| {
            d.cursor_pointer()
                .hover(move |s| s.bg(rgb(hover_bg)))
                .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
        })
        .child(label.into())
}

fn archive_intent_btn(
    id: impl Into<ElementId>,
    label: impl Into<SharedString>,
    tone: ArchiveBtnTone,
    enabled: bool,
    intent: Intent,
    theme_ctx: (bool, Palette),
    cx: &Context<AppStore>,
) -> impl IntoElement {
    let (dark, p) = theme_ctx;
    archive_btn(id, label, tone, enabled, dark, p)
        .when(enabled, |d| {
            d.on_click(cx.listener(move |s, _, w, cx| s.act(intent, w, cx)))
                .on_key_down(cx.listener(move |s, e: &KeyDownEvent, w, cx| {
                    if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                        cx.stop_propagation();
                        s.act(intent, w, cx);
                    }
                }))
        })
        .test_support()
}

fn archive_meta_row(
    id: &'static str,
    label: &'static str,
    value: String,
    mono: bool,
    p: Palette,
) -> Div {
    let base = div()
        .py(px(7.))
        .border_b_1()
        .border_color(rgb(p.line))
        .flex();
    if mono {
        base.flex_col()
            .gap(px(3.))
            .child(
                div()
                    .text_size(px(12.5))
                    .text_color(rgb(p.muted))
                    .child(label),
            )
            .child(
                div()
                    .w_full()
                    .min_w_0()
                    .text_size(px(12.5))
                    .text_color(rgb(p.fg_2))
                    .font_family(MONO_FONT)
                    .child(SelectableText::new(id, value)),
            )
    } else {
        base.items_start()
            .gap(px(12.))
            .child(
                div()
                    .w(px(84.))
                    .flex_shrink_0()
                    .text_size(px(13.))
                    .text_color(rgb(p.muted))
                    .child(label),
            )
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .text_size(px(13.5))
                    .text_color(rgb(p.fg_2))
                    .child(SelectableText::new(id, value)),
            )
    }
}

impl AppStore {
    /// Switches the main view to the archive view.
    pub(crate) fn show_archive(&mut self, cx: &mut Context<Self>) {
        self.filter = Filter::Archive;
        self.archive_filter = ArchiveFilter::All;
        self.category = None;
        self.clear_selection(cx);
        self.refresh_rows(cx);
    }

    pub(crate) fn archive_count(&self) -> usize {
        self.loaded
            .as_ref()
            .map_or(0, |d| d.config.removed_repositories.len())
    }

    /// Archived records for the current selection, in table order.
    pub(crate) fn selected_archived(&self) -> Vec<(RemovedRecord, ArchiveState)> {
        let Some(data) = &self.loaded else {
            return vec![];
        };
        let mut ids: BTreeSet<String> = self
            .selected_paths
            .iter()
            .map(|p| libpath::identity(p))
            .collect();
        if let Some(p) = &self.selected {
            ids.insert(libpath::identity(p));
        }
        data.config
            .removed_repositories
            .iter()
            .filter(|r| ids.contains(&libpath::identity(&r.removed_path)))
            .map(|r| (r.clone(), ArchiveState::of(r)))
            .collect()
    }

    pub(crate) fn archive_act(&mut self, intent: Intent, w: &mut Window, cx: &mut Context<Self>) {
        let selected = self.selected_archived();
        if selected.is_empty() {
            return;
        }
        match intent {
            Intent::ArchiveRestore => {
                let targets: Vec<(String, String)> = plan_records(&selected)
                    .picks
                    .into_iter()
                    .map(|i| {
                        let r = &selected[i].0;
                        (r.name.clone(), r.removed_path.display().to_string())
                    })
                    .collect();
                self.restore_archived(targets, w, cx);
            }
            Intent::ArchiveRestoreElsewhere => {
                if let Some((record, state)) = selected.into_iter().next()
                    && state.can_restore()
                {
                    self.restore_elsewhere_dialog(record, w, cx);
                }
            }
            Intent::ArchivePurge => self.confirm_purge_archived(selected, w, cx),
            Intent::ArchiveOpenFolder => {
                if let Some((r, _)) = selected.first() {
                    self.open_folder(&r.removed_path.clone());
                }
            }
            Intent::ArchiveOpenOriginal => {
                if let Some((r, _)) = selected.first() {
                    let dir = if r.original_path.is_dir() {
                        r.original_path.clone()
                    } else {
                        r.original_path
                            .parent()
                            .map(Path::to_path_buf)
                            .unwrap_or_else(|| r.original_path.clone())
                    };
                    self.open_folder(&dir);
                }
            }
            Intent::ArchiveOpenRemote => {
                let aliases = self
                    .loaded
                    .as_ref()
                    .map(|d| d.config.default_options.ssh_host_mappings.clone())
                    .unwrap_or_default();
                match selected.first().and_then(|(r, _)| {
                    r.remote_url
                        .as_deref()
                        .and_then(|u| mygitpuller_core::redact::browser_url(u, &aliases))
                }) {
                    Some(url) => cx.open_url(url.as_str()),
                    None => {
                        self.show_info(self.locale.text(Text::NoBrowserUrl));
                    }
                }
            }
            _ => {}
        }
        cx.notify();
    }

    pub(crate) fn finish_restore(
        &mut self,
        done: usize,
        failed: Vec<(String, String)>,
        canceled: bool,
    ) {
        let l = self.locale;
        if let Some((name, error)) = failed.first() {
            tracing::error!(done, failed = failed.len(), "archive restore partly failed");
            self.show_error(l.restore_failed(done, failed.len(), name, error));
            let detail: Vec<String> = failed.iter().map(|(n, e)| format!("{n}: {e}")).collect();
            self.notices.push(Notice {
                level: NoticeLevel::Error,
                source: NoticeSource::Run,
                title: l.text(Text::OperationFailedTitle).into(),
                detail: mygitpuller_core::redact::redact(&detail.join("\n")),
                links: vec![],
            });
        } else if canceled {
            self.show_info(l.restore_canceled(done));
        } else {
            self.show_info(l.restored_notice(done));
        }
    }

    pub(crate) fn finish_purge(
        &mut self,
        done: usize,
        failed: Vec<(String, String)>,
        canceled: bool,
    ) {
        let l = self.locale;
        if let Some((name, error)) = failed.first() {
            tracing::error!(done, failed = failed.len(), "archive purge partly failed");
            self.show_error(l.purge_failed(done, failed.len(), name, error));
            let detail: Vec<String> = failed.iter().map(|(n, e)| format!("{n}: {e}")).collect();
            self.notices.push(Notice {
                level: NoticeLevel::Error,
                source: NoticeSource::Run,
                title: l.text(Text::OperationFailedTitle).into(),
                detail: mygitpuller_core::redact::redact(&detail.join("\n")),
                links: vec![],
            });
        } else if canceled {
            self.show_info(l.purge_canceled(done));
        } else {
            self.show_info(l.purged_notice(done));
        }
    }

    /// Left-hand E-plan Archive list with status filter chips and hairline rows.
    pub(crate) fn render_archive_list(
        &mut self,
        _w: &mut Window,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let dark = cx.theme().is_dark();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let p = theme::palette(dark, high);
        let busy = self.is_visual_busy();

        let table_rows = self.table.read(cx).delegate().rows.clone();
        let total_n = table_rows.len();
        let restorable_n = table_rows
            .iter()
            .filter(|r| r.archive == Some(ArchiveState::Restorable))
            .count();
        let issues_n = total_n.saturating_sub(restorable_n);

        let selected_ids: BTreeSet<String> = self
            .selected_paths
            .iter()
            .map(|path| libpath::identity(path))
            .collect();

        let seg_opt = |id: (&'static str, usize),
                       filter: ArchiveFilter,
                       label: String,
                       cx: &Context<Self>| {
            let active = self.archive_filter == filter;
            div()
                .id(id)
                .test_support()
                .role(Role::Button)
                .tab_stop(true)
                .h(px(30.))
                .px(px(12.))
                .rounded(px(6.))
                .flex()
                .items_center()
                .justify_center()
                .whitespace_nowrap()
                .text_size(px(13.))
                .when(active, |d| {
                    d.bg(rgb(p.seg_on))
                        .text_color(rgb(p.strong))
                        .font_weight(FontWeight::SEMIBOLD)
                })
                .when(!active, |d| {
                    d.text_color(rgb(p.tile_fg))
                        .hover(move |s| s.bg(rgb(p.hover)))
                })
                .cursor_pointer()
                .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                .on_click(cx.listener(move |s, _, _, cx| {
                    s.archive_filter = filter;
                    cx.notify();
                }))
                .on_key_down(cx.listener(move |s, e: &KeyDownEvent, _, cx| {
                    if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                        cx.stop_propagation();
                        s.archive_filter = filter;
                        cx.notify();
                    }
                }))
                .child(label)
        };

        let header = div()
            .flex()
            .flex_wrap()
            .items_center()
            .justify_between()
            .gap(px(12.))
            .child(
                div()
                    .flex()
                    .flex_wrap()
                    .items_center()
                    .gap(px(12.))
                    .child(
                        div()
                            .text_size(px(16.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(p.fg))
                            .child(l.archive_heading(self.archive_count())),
                    )
                    .child(
                        div()
                            .flex()
                            .gap(px(2.))
                            .p(px(3.))
                            .rounded(px(8.))
                            .bg(rgb(p.field))
                            .when(high, |d| d.border_1().border_color(rgb(p.line_strong)))
                            .child(seg_opt(
                                ("archive-filter", 0),
                                ArchiveFilter::All,
                                format!("{} {total_n}", l.text(Text::ArchiveStatusAll)),
                                cx,
                            ))
                            .child(seg_opt(
                                ("archive-filter", 1),
                                ArchiveFilter::Restorable,
                                format!("{} {restorable_n}", l.text(Text::ArchiveStatusRestorable)),
                                cx,
                            ))
                            .child(seg_opt(
                                ("archive-filter", 2),
                                ArchiveFilter::Issues,
                                format!("{} {issues_n}", l.text(Text::ArchiveNeedsAttention)),
                                cx,
                            )),
                    ),
            )
            .child(
                div()
                    .id("archive-back")
                    .test_support()
                    .role(Role::Button)
                    .tab_stop(true)
                    .h(px(34.))
                    .px(px(14.))
                    .rounded(px(6.))
                    .border_1()
                    .border_color(rgb(p.line_strong))
                    .flex()
                    .items_center()
                    .justify_center()
                    .whitespace_nowrap()
                    .text_size(px(13.))
                    .text_color(rgb(p.fg))
                    .cursor_pointer()
                    .hover(move |s| s.bg(rgb(p.hover)))
                    .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                    .on_click(cx.listener(|s, _, w, cx| s.act(Intent::ShowMap, w, cx)))
                    .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                        if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                            cx.stop_propagation();
                            s.act(Intent::ShowMap, w, cx);
                        }
                    }))
                    .child(l.text(Text::BackToRepositoryMap)),
            );

        let visible: Vec<(usize, &table::Row, ArchiveState)> = table_rows
            .iter()
            .enumerate()
            .filter_map(|(ix, r)| {
                let state = r.archive?;
                self.archive_filter.matches(state).then_some((ix, r, state))
            })
            .collect();

        let body = if visible.is_empty() {
            let has_search = !self.search.read(cx).value().is_empty();
            let filtered = has_search || self.archive_filter != ArchiveFilter::All;
            let msg = if filtered {
                l.text(Text::EmptyFiltered)
            } else {
                l.text(Text::ArchiveEmpty)
            };
            div()
                .w_full()
                .py(px(56.))
                .flex()
                .flex_col()
                .items_center()
                .justify_center()
                .gap(px(12.))
                .child(div().text_color(rgb(p.muted)).child(msg))
                .when(filtered, |d| {
                    d.child(
                        div()
                            .id("archive-clear-filter")
                            .test_support()
                            .role(Role::Button)
                            .tab_stop(true)
                            .h(px(34.))
                            .px(px(14.))
                            .rounded(px(6.))
                            .border_1()
                            .border_color(rgb(p.line_strong))
                            .flex()
                            .items_center()
                            .justify_center()
                            .text_size(px(13.))
                            .text_color(rgb(p.fg))
                            .cursor_pointer()
                            .hover(move |s| s.bg(rgb(p.hover)))
                            .on_click(cx.listener(|s, _, w, cx| {
                                s.archive_filter = ArchiveFilter::All;
                                s.search.update(cx, |i, cx| i.set_value("", w, cx));
                                s.refresh_rows(cx);
                            }))
                            .child(l.text(Text::ClearFilters)),
                    )
                })
                .into_any_element()
        } else {
            let view = cx.weak_entity();
            let mut card = div()
                .w_full()
                .flex()
                .flex_col()
                .p(px(10.))
                .rounded(px(8.))
                .bg(rgb(p.panel))
                .when(high, |d| d.border_1().border_color(rgb(p.line_strong)));

            for (disp_ix, (row_ix, row, state)) in visible.iter().enumerate() {
                let row_ix = *row_ix;
                let state = *state;
                let pid = libpath::identity(&row.repo.path);
                let is_sel = selected_ids.contains(&pid);
                let in_multi = selected_ids.len() > 1 && is_sel;
                let (bar_color, fg_tone) = state_colors(state, p);
                let cat_label = if row.repo.category.is_empty() {
                    "/".to_owned()
                } else {
                    row.repo.category.clone()
                };
                let date_label = row.last_at.map_or_else(
                    || "—".to_owned(),
                    |t| {
                        format!(
                            "{} · {}",
                            t.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M"),
                            l.relative_age((chrono::Utc::now() - t).num_seconds())
                        )
                    },
                );
                let hover_bg = if is_sel {
                    theme::tile_hover(p.label_on, dark, high)
                } else {
                    p.hover
                };

                let menu_view = view.clone();
                let menu_path = row.repo.path.clone();
                let menu_has_remote = row.repo.remote_url.is_some();
                let (restorable_picks, total_selected) = if in_multi {
                    let items: Vec<_> = table_rows
                        .iter()
                        .filter(|r| selected_ids.contains(&libpath::identity(&r.repo.path)))
                        .filter_map(|r| Some((PathBuf::from(&r.message), r.last_at, r.archive?)))
                        .collect();
                    (plan_restore(&items).picks.len(), selected_ids.len())
                } else {
                    (0, 1)
                };

                let row_el = div()
                    .id(("archive-row", disp_ix))
                    .test_support()
                    .role(Role::Button)
                    .tab_stop(true)
                    .w_full()
                    .flex()
                    .items_center()
                    .gap(px(12.))
                    .px(px(12.))
                    .py(px(10.))
                    .rounded(px(6.))
                    .when(disp_ix > 0 && !is_sel, |d| {
                        d.border_t_1().border_color(rgb(p.line))
                    })
                    .when(is_sel, |d| d.bg(rgb(p.label_on)))
                    .when(is_sel && high, |d| d.border_1().border_color(rgb(p.strong)))
                    .cursor_pointer()
                    .hover(move |s| s.bg(rgb(hover_bg)))
                    .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                    .on_click(cx.listener(move |s, event: &ClickEvent, _, cx| {
                        let m = event.modifiers();
                        s.handle_row_click(row_ix, m.control || m.platform, m.shift, cx);
                    }))
                    .on_key_down(cx.listener(move |s, e: &KeyDownEvent, _, cx| {
                        if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                            cx.stop_propagation();
                            s.handle_row_click(row_ix, false, false, cx);
                        }
                    }))
                    .child(
                        div()
                            .flex_shrink_0()
                            .w(px(10.))
                            .h(px(32.))
                            .rounded(px(3.))
                            .bg(rgb(bar_color)),
                    )
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .flex()
                            .flex_col()
                            .gap(px(2.))
                            .child(
                                div()
                                    .flex()
                                    .items_baseline()
                                    .gap(px(8.))
                                    .min_w_0()
                                    .child(
                                        div()
                                            .truncate()
                                            .text_size(px(14.))
                                            .font_weight(FontWeight::SEMIBOLD)
                                            .text_color(rgb(p.fg))
                                            .child(row.repo.name.clone()),
                                    )
                                    .child(
                                        div()
                                            .flex_shrink_0()
                                            .text_size(px(12.5))
                                            .text_color(rgb(p.muted))
                                            .child(cat_label),
                                    ),
                            )
                            .child(
                                div()
                                    .truncate()
                                    .font_family(MONO_FONT)
                                    .text_size(px(12.))
                                    .text_color(rgb(p.muted))
                                    .child(row.message.clone()),
                            ),
                    )
                    .child(
                        div()
                            .flex_shrink_0()
                            .flex()
                            .flex_col()
                            .items_end()
                            .gap(px(2.))
                            .child(
                                div()
                                    .text_size(px(13.))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .text_color(rgb(fg_tone))
                                    .child(state.label(l)),
                            )
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(p.muted))
                                    .child(date_label),
                            ),
                    )
                    .context_menu(move |menu, _, _| {
                        archive_menu(
                            menu,
                            menu_view.clone(),
                            l,
                            high,
                            busy,
                            &ArchiveMenuTarget {
                                path: menu_path.clone(),
                                state,
                                has_remote: menu_has_remote,
                                in_multi,
                                restorable_picks,
                                total_selected,
                            },
                        )
                    });

                card = card.child(row_el);
            }
            card.into_any_element()
        };

        div()
            .id("archive-list-root")
            .test_support()
            .size_full()
            .min_w_0()
            .min_h_0()
            .child(
                div()
                    .id("archive-list-scroll")
                    .size_full()
                    .min_w_0()
                    .min_h_0()
                    .overflow_y_scrollbar()
                    .child(
                        div()
                            .w_full()
                            .flex()
                            .flex_col()
                            .gap(px(12.))
                            .pt(px(6.))
                            .px(px(20.))
                            .pb(px(24.))
                            .child(header)
                            .child(body),
                    ),
            )
    }

    /// Right-hand E-plan detail panel for the Archive view.
    pub(crate) fn render_archive_panel(
        &mut self,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let dark = cx.theme().is_dark();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let p = theme::palette(dark, high);
        let panel_w = GridLayout::panel_width(w.viewport_size().width.as_f32(), self.panel_wide);
        let idle = !self.is_visual_busy();
        let selected = self.selected_archived();

        let widen_btn = div()
            .id("panel-widen")
            .test_support()
            .role(Role::Button)
            .tab_stop(true)
            .h(px(32.))
            .px(px(12.))
            .rounded(px(6.))
            .flex()
            .items_center()
            .justify_center()
            .flex_shrink_0()
            .bg(rgb(p.chip))
            .text_color(rgb(p.fg))
            .text_size(px(13.))
            .cursor_pointer()
            .hover(move |s| s.bg(rgb(p.hover)))
            .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
            .on_click(cx.listener(|s, _, w, cx| s.toggle_panel_wide(w, cx)))
            .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                    cx.stop_propagation();
                    s.toggle_panel_wide(w, cx);
                }
            }))
            .child(l.text(if self.panel_wide {
                Text::Narrow
            } else {
                Text::Widen
            }));

        let body: AnyElement = if selected.is_empty() {
            let mut counts = [0usize; 4];
            if let Some(d) = &self.loaded {
                for r in &d.config.removed_repositories {
                    counts[match ArchiveState::of(r) {
                        ArchiveState::Restorable => 0,
                        ArchiveState::OriginalInUse => 1,
                        ArchiveState::Missing => 2,
                        ArchiveState::PendingDelete => 3,
                    }] += 1;
                }
            }
            let total = counts.iter().sum::<usize>();
            let mut rows = div().w_full().flex().flex_col();
            for (state, n) in [
                ArchiveState::Restorable,
                ArchiveState::OriginalInUse,
                ArchiveState::Missing,
                ArchiveState::PendingDelete,
            ]
            .into_iter()
            .zip(counts)
            .filter(|(_, n)| *n > 0)
            {
                let (_, tone) = state_colors(state, p);
                rows = rows.child(
                    div()
                        .flex()
                        .items_baseline()
                        .justify_between()
                        .gap(px(12.))
                        .py(px(7.))
                        .border_b_1()
                        .border_color(rgb(p.line))
                        .child(div().text_color(rgb(p.fg_2)).child(state.label(l)))
                        .child(
                            div()
                                .text_size(px(13.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(tone))
                                .child(n.to_string()),
                        ),
                );
            }
            div()
                .id("archive-summary")
                .test_support()
                .flex()
                .flex_col()
                .gap(px(16.))
                .child(
                    div()
                        .flex()
                        .items_start()
                        .gap(px(12.))
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .flex()
                                .flex_col()
                                .gap(px(2.))
                                .child(
                                    div()
                                        .text_size(px(24.))
                                        .line_height(px(30.))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(rgb(p.fg))
                                        .child(l.text(Text::Removed)),
                                )
                                .child(
                                    div()
                                        .text_size(px(14.))
                                        .text_color(rgb(p.muted))
                                        .child(l.count(total)),
                                ),
                        )
                        .child(widen_btn),
                )
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(4.))
                        .child(
                            div()
                                .text_size(px(16.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(p.fg))
                                .child(l.archive_summary_headline(counts[0], total)),
                        )
                        .child(
                            div()
                                .text_size(px(14.))
                                .text_color(rgb(p.fg_2))
                                .child(l.text(Text::ArchiveSelectPrompt)),
                        ),
                )
                .when(total > 0, |d| d.child(rows))
                .into_any_element()
        } else if selected.len() > 1 {
            let plan = plan_records(&selected);
            let mut list = div().w_full().flex().flex_col();
            for (r, state) in selected.iter().take(24) {
                let (_, tone) = state_colors(*state, p);
                list = list.child(
                    div()
                        .flex()
                        .items_baseline()
                        .justify_between()
                        .gap(px(12.))
                        .py(px(7.))
                        .border_b_1()
                        .border_color(rgb(p.line))
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .truncate()
                                .text_color(rgb(p.fg))
                                .child(r.name.clone()),
                        )
                        .child(
                            div()
                                .flex_shrink_0()
                                .text_size(px(13.))
                                .text_color(rgb(tone))
                                .child(state.label(l)),
                        ),
                );
            }
            let all_missing = selected.iter().all(|(_, s)| *s == ArchiveState::Missing);
            let purge_label = if all_missing {
                l.text(Text::ArchiveCleanRecord).to_owned()
            } else {
                l.purge_selected(selected.len())
            };
            div()
                .id("archive-multi")
                .test_support()
                .flex()
                .flex_col()
                .gap(px(16.))
                .child(
                    div()
                        .flex()
                        .items_start()
                        .gap(px(12.))
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .flex()
                                .flex_col()
                                .gap(px(2.))
                                .child(
                                    div()
                                        .text_size(px(24.))
                                        .line_height(px(30.))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(rgb(p.fg))
                                        .child(l.selected_count(selected.len())),
                                ),
                        )
                        .child(widen_btn),
                )
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(4.))
                        .child(
                            div()
                                .text_size(px(16.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(p.fg))
                                .child(l.archive_multi_summary(
                                    plan.picks.len(),
                                    plan.blocked,
                                    plan.superseded,
                                )),
                        )
                        .when_some(
                            l.restore_skipped(plan.blocked, plan.superseded),
                            |d, note| {
                                d.child(
                                    div().text_size(px(14.)).text_color(rgb(p.fg_2)).child(note),
                                )
                            },
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_wrap()
                        .gap(px(8.))
                        .child(archive_intent_btn(
                            "archive-multi-restore",
                            l.restore_selected(plan.picks.len(), selected.len()),
                            ArchiveBtnTone::Primary,
                            idle && !plan.picks.is_empty(),
                            Intent::ArchiveRestore,
                            (dark, p),
                            cx,
                        ))
                        .child(archive_intent_btn(
                            "archive-multi-purge",
                            purge_label,
                            if all_missing {
                                ArchiveBtnTone::Outline
                            } else {
                                ArchiveBtnTone::Danger
                            },
                            idle,
                            Intent::ArchivePurge,
                            (dark, p),
                            cx,
                        ))
                        .child(
                            archive_btn(
                                "archive-multi-clear",
                                l.text(Text::ClearSelection),
                                ArchiveBtnTone::Outline,
                                true,
                                dark,
                                p,
                            )
                            .on_click(cx.listener(|s, _, _, cx| s.clear_selection(cx)))
                            .on_key_down(cx.listener(
                                |s, e: &KeyDownEvent, _, cx| {
                                    if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                                        cx.stop_propagation();
                                        s.clear_selection(cx);
                                    }
                                },
                            )),
                        ),
                )
                .child(list)
                .into_any_element()
        } else {
            let (record, state) = &selected[0];
            let state = *state;
            let (_, tone) = state_colors(state, p);
            let has_remote = record.remote_url.is_some();
            let category = if record.category.is_empty() {
                "/".to_owned()
            } else {
                record.category.clone()
            };
            let removed_at_str = removed_at(record)
                .map(|utc| {
                    format!(
                        "{} ({})",
                        utc.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M"),
                        l.relative_age((chrono::Utc::now() - utc).num_seconds())
                    )
                })
                .unwrap_or_else(|| "—".into());
            let purge_label = match state {
                ArchiveState::Missing => l.text(Text::ArchiveCleanRecord),
                ArchiveState::PendingDelete => l.text(Text::ArchiveFinishDelete),
                _ => l.text(Text::PurgeEllipsis),
            };
            let restore_primary = state == ArchiveState::Restorable;
            let elsewhere_primary = state == ArchiveState::OriginalInUse;
            div()
                .id("archive-detail")
                .test_support()
                .flex()
                .flex_col()
                .gap(px(16.))
                .child(
                    div()
                        .flex()
                        .items_start()
                        .gap(px(12.))
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .flex()
                                .flex_col()
                                .gap(px(2.))
                                .child(
                                    div()
                                        .text_size(px(24.))
                                        .line_height(px(30.))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(rgb(p.fg))
                                        .child(record.name.clone()),
                                )
                                .child(
                                    div()
                                        .text_size(px(14.))
                                        .text_color(rgb(p.muted))
                                        .child(format!("{category}, {}", state.label(l))),
                                ),
                        )
                        .child(widen_btn),
                )
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(4.))
                        .child(
                            div()
                                .text_size(px(16.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(tone))
                                .child(state_headline(state, l)),
                        )
                        .child(
                            div()
                                .text_size(px(14.))
                                .text_color(rgb(p.fg_2))
                                .child(state.hint(l)),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_wrap()
                        .gap(px(8.))
                        .child(archive_intent_btn(
                            "archive-restore",
                            l.text(Text::Restore),
                            if restore_primary {
                                ArchiveBtnTone::Primary
                            } else {
                                ArchiveBtnTone::Outline
                            },
                            idle && state == ArchiveState::Restorable,
                            Intent::ArchiveRestore,
                            (dark, p),
                            cx,
                        ))
                        .child(archive_intent_btn(
                            "archive-restore-elsewhere",
                            l.text(Text::RestoreElsewhere),
                            if elsewhere_primary {
                                ArchiveBtnTone::Primary
                            } else {
                                ArchiveBtnTone::Outline
                            },
                            idle && state.can_restore(),
                            Intent::ArchiveRestoreElsewhere,
                            (dark, p),
                            cx,
                        ))
                        .child(archive_intent_btn(
                            "archive-open-folder",
                            l.text(Text::OpenFolder),
                            ArchiveBtnTone::Outline,
                            state != ArchiveState::Missing,
                            Intent::ArchiveOpenFolder,
                            (dark, p),
                            cx,
                        ))
                        .when(has_remote, |d| {
                            d.child(archive_intent_btn(
                                "archive-open-remote",
                                l.text(Text::Remote),
                                ArchiveBtnTone::Outline,
                                true,
                                Intent::ArchiveOpenRemote,
                                (dark, p),
                                cx,
                            ))
                        })
                        .child(archive_intent_btn(
                            "archive-purge",
                            purge_label,
                            if state == ArchiveState::Missing {
                                ArchiveBtnTone::Outline
                            } else {
                                ArchiveBtnTone::Danger
                            },
                            idle,
                            Intent::ArchivePurge,
                            (dark, p),
                            cx,
                        )),
                )
                .child(
                    div()
                        .w_full()
                        .flex()
                        .flex_col()
                        .child(archive_meta_row(
                            "arch-orig",
                            l.text(Text::OriginalLocationCol),
                            record.original_path.display().to_string(),
                            true,
                            p,
                        ))
                        .child(archive_meta_row(
                            "arch-loc",
                            l.text(Text::ArchivedLocationLabel),
                            record.removed_path.display().to_string(),
                            true,
                            p,
                        ))
                        .child(archive_meta_row(
                            "arch-cat",
                            l.text(Text::Category),
                            category,
                            false,
                            p,
                        ))
                        .child(archive_meta_row(
                            "arch-remote",
                            l.text(Text::RemoteUrlLabel),
                            record.remote_url.clone().unwrap_or_else(|| "—".into()),
                            true,
                            p,
                        ))
                        .child(archive_meta_row(
                            "arch-date",
                            l.text(Text::RemovedAtCol),
                            removed_at_str,
                            false,
                            p,
                        )),
                )
                .into_any_element()
        };

        div()
            .id("archive-detail-panel")
            .test_support()
            .w(px(panel_w))
            .flex_shrink_0()
            .h_full()
            .min_h_0()
            .bg(rgb(p.side))
            .border_l_1()
            .border_color(rgb(if high { p.line_strong } else { p.line }))
            .child(
                div()
                    .id("archive-detail-scroll")
                    .size_full()
                    .min_h_0()
                    .overflow_y_scrollbar()
                    .child(
                        div()
                            .w_full()
                            .flex()
                            .flex_col()
                            .gap(px(16.))
                            .pt(px(20.))
                            .px(px(26.))
                            .pb(px(24.))
                            .child(body),
                    ),
            )
    }
}
