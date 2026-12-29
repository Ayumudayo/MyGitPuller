use crate::{
    map_model::{
        self, CategoryPanelModel, CategoryRowModel, GridLayout, IssueCardModel, IssueKind,
        MapBuildInput, MapModel, MapSelection, MapSort, MapView, RunningInfo, TileLive, TileModel,
        TileSettled,
    },
    store::{AppStore, BusyGate, Phase},
    table::{self, RepoMenuTarget},
    theme,
};
use gpui_kit::base::TestSupportExt;
use gpui_kit::component::{
    ActiveTheme, menu::ContextMenuExt, scroll::ScrollableElement as _, tooltip::Tooltip,
};
use gpui_kit::prelude::FluentBuilder;
use gpui_kit::{
    AnyElement, App, BoxShadow, Context, FontWeight, IntoElement, ParentElement, Role,
    SharedString, Styled, Window, div, point, prelude::*, px, rgb,
};
use mygitpuller_core::{
    path as libpath,
    sync::{Diagnostic, RepoResult},
};
use mygitpuller_i18n::{Locale, Text};
use std::{
    collections::{BTreeMap, BTreeSet},
    path::PathBuf,
    rc::Rc,
};

fn outer_ring(p: theme::Palette) -> Vec<BoxShadow> {
    vec![
        BoxShadow {
            color: rgb(p.bg).into(),
            offset: point(px(0.), px(0.)),
            blur_radius: px(0.),
            spread_radius: px(2.),
            inset: false,
        },
        BoxShadow {
            color: rgb(p.strong).into(),
            offset: point(px(0.), px(0.)),
            blur_radius: px(0.),
            spread_radius: px(4.),
            inset: false,
        },
    ]
}

fn inset_ring(color: u32) -> Vec<BoxShadow> {
    vec![BoxShadow {
        color: rgb(color).into(),
        offset: point(px(0.), px(0.)),
        blur_radius: px(0.),
        spread_radius: px(1.),
        inset: true,
    }]
}

fn settled_status_line(l: Locale, settled: TileSettled) -> String {
    match settled {
        TileSettled::Bad(kind) | TileSettled::Warn(kind) => kind.headline(l).to_string(),
        TileSettled::NewCommits(n) => l.received_n_new_commits(n),
        TileSettled::UpToDate => l.text(Text::Clean).to_string(),
        TileSettled::NeverSynced => l.text(Text::NotSyncedYet).to_string(),
    }
}

fn tile_aria_label(l: Locale, tile: &TileModel) -> String {
    let status = match tile.state {
        TileLive::Running { step, .. } => l.sync_step(step).to_string(),
        TileLive::Waiting => l.text(Text::WaitingForTurn).to_string(),
        TileLive::OutOfScope(s) | TileLive::Settled(s) => match s {
            TileSettled::Bad(kind) | TileSettled::Warn(kind) => kind.headline(l).to_string(),
            TileSettled::NewCommits(n) => l.new_commits_n(n),
            TileSettled::UpToDate => l.text(Text::Clean).to_string(),
            TileSettled::NeverSynced => l.text(Text::NotSyncedYet).to_string(),
        },
    };
    format!("{}, {status}", tile.name)
}

fn tile_tooltip_text(l: Locale, tile: &TileModel) -> String {
    let cat = if tile.category.is_empty() {
        "/"
    } else {
        tile.category.as_str()
    };
    let status = match tile.state {
        TileLive::Running {
            elapsed_secs, step, ..
        } => format!(
            "{} ({})",
            l.sync_step(step),
            l.format_duration(elapsed_secs)
        ),
        TileLive::Waiting => l.text(Text::WaitingForTurn).to_string(),
        TileLive::OutOfScope(s) | TileLive::Settled(s) => settled_status_line(l, s),
    };
    let mut lines = vec![format!("{} · {cat}", tile.name), status];
    if let Some(commit) = &tile.latest_commit
        && !commit.trim().is_empty()
    {
        lines.push(commit.clone());
    }
    lines.join("\n")
}

impl AppStore {
    pub(crate) fn build_current_map_model(&self, _window_w: f32, cx: &App) -> MapModel {
        let Some(data) = &self.loaded else {
            return MapModel::default();
        };
        let results: BTreeMap<String, &RepoResult> = data
            .history
            .iter()
            .map(|r| (libpath::identity(&r.repo.path), r))
            .collect();
        let kept_ids: BTreeSet<String> = data
            .history
            .iter()
            .filter(|r| r.kept.is_some())
            .map(|r| libpath::identity(&r.repo.path))
            .collect();
        let running: BTreeMap<String, RunningInfo> = self
            .progress
            .active
            .iter()
            .map(|(id, entry)| {
                (
                    id.clone(),
                    RunningInfo {
                        elapsed_secs: entry.started_at.elapsed().as_secs(),
                        step: entry.step,
                    },
                )
            })
            .collect();
        let sync_active = matches!(self.busy, BusyGate::Syncing | BusyGate::Retrying)
            && !self.progress.scope.is_empty();
        let search_query = self.search.read(cx).value().to_string();
        map_model::build_map_model(&MapBuildInput {
            repos: &data.inventory.repos,
            results: &results,
            kept_ids: &kept_ids,
            configured_categories: &data.config.categories,
            search_query: &search_query,
            view: self.map_view,
            sort: self.map_sort,
            expanded_categories: &self.map_expanded,
            sync_active,
            scope_ids: &self.progress.scope,
            completed_ids: &self.progress.completed,
            running: &running,
            locale: self.locale,
        })
    }

    pub(crate) fn kept_repo_paths_for_review(&self) -> Vec<PathBuf> {
        let Some(data) = &self.loaded else {
            return Vec::new();
        };
        let kept_ids: BTreeSet<String> = data
            .history
            .iter()
            .filter(|r| r.kept.is_some())
            .map(|r| libpath::identity(&r.repo.path))
            .collect();
        data.inventory
            .repos
            .iter()
            .filter(|r| kept_ids.contains(&libpath::identity(&r.path)))
            .map(|r| r.path.clone())
            .collect()
    }

    pub(crate) fn category_direct_repo_paths(&self, cat: &str) -> Vec<PathBuf> {
        let Some(data) = &self.loaded else {
            return Vec::new();
        };
        let target = cat.to_lowercase();
        data.inventory
            .repos
            .iter()
            .filter(|r| r.category.to_lowercase() == target)
            .map(|r| r.path.clone())
            .collect()
    }

    pub(crate) fn issue_repo_paths(&self, kind: IssueKind) -> Vec<PathBuf> {
        let Some(data) = &self.loaded else {
            return Vec::new();
        };
        let results: BTreeMap<String, &RepoResult> = data
            .history
            .iter()
            .map(|r| (libpath::identity(&r.repo.path), r))
            .collect();
        data.inventory
            .repos
            .iter()
            .filter(|r| {
                let id = libpath::identity(&r.path);
                let Some(res) = results.get(&id).copied() else {
                    return false;
                };
                map_model::classify_issue(res.diagnostic, res.kept.is_some()) == Some(kind)
            })
            .map(|r| r.path.clone())
            .collect()
    }

    pub(crate) fn render_map(&mut self, w: &mut Window, cx: &mut Context<Self>) -> AnyElement {
        let window_w = w.viewport_size().width.as_f32();
        let map_w = GridLayout::map_width(window_w, self.panel_wide);
        let model = self.build_current_map_model(window_w, cx);
        self.map_visible_order = model.visible_order.clone();
        if let Some(sel) = &self.selected {
            let sid = libpath::identity(sel);
            self.map_focus_index = self
                .map_visible_order
                .iter()
                .position(|p| libpath::identity(p) == sid);
        }

        let dark = cx.theme().is_dark();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let p = theme::palette(dark, high);
        let l = self.locale;
        let is_syncing = self.busy != BusyGate::Idle
            && matches!(
                self.progress.phase,
                Phase::Syncing | Phase::Discovering | Phase::Inspecting
            );
        let stack_labels = GridLayout::stack_category_labels(map_w);
        let tile_cols = GridLayout::tile_cols(map_w);
        let issue_cols = GridLayout::issue_cols(map_w);
        let lane_cols = GridLayout::lane_cols(map_w);

        let selected_ids: BTreeSet<String> = self
            .selected_paths
            .iter()
            .map(|path| libpath::identity(path))
            .collect();
        let active_issue = match &self.map_selection {
            MapSelection::Issue(kind) => Some(*kind),
            _ => None,
        };
        let selected_category = match &self.map_selection {
            MapSelection::Category(cat) => Some(cat.to_lowercase()),
            _ => None,
        };
        let busy = self.is_visual_busy();

        let (result_by_id, retry_selected_count, url_selected_count) =
            if let Some(data) = &self.loaded {
                let res_map: BTreeMap<String, (Diagnostic, bool)> = data
                    .history
                    .iter()
                    .map(|r| {
                        (
                            libpath::identity(&r.repo.path),
                            (r.diagnostic, r.kept.is_some()),
                        )
                    })
                    .collect();
                let mut retry_n = 0usize;
                let mut url_n = 0usize;
                for repo in &data.inventory.repos {
                    let rid = libpath::identity(&repo.path);
                    if selected_ids.contains(&rid) {
                        if repo.remote_url.is_some() {
                            url_n += 1;
                        }
                        if res_map.get(&rid).is_some_and(|(d, _)| d.retryable()) {
                            retry_n += 1;
                        }
                    }
                }
                (res_map, retry_n, url_n)
            } else {
                (BTreeMap::new(), 0, 0)
            };

        let remote_by_id: BTreeMap<String, bool> = self
            .loaded
            .as_ref()
            .map(|d| {
                d.inventory
                    .repos
                    .iter()
                    .map(|r| (libpath::identity(&r.path), r.remote_url.is_some()))
                    .collect()
            })
            .unwrap_or_default();

        let mut content = div()
            .w_full()
            .flex()
            .flex_col()
            .gap(px(10.))
            .pt(px(6.))
            .px(px(20.))
            .pb(px(24.));

        // 1. Syncing progress + worker lanes
        if is_syncing {
            content = content.child(self.render_sync_section(
                p,
                dark,
                high,
                lane_cols,
                &selected_ids,
                cx,
            ));
        }

        // 2. Issues section (hidden completely when 0 issues)
        if !model.issues.is_empty() {
            content = content.child(self.render_issues_section(
                p,
                dark,
                high,
                issue_cols,
                &model.issues,
                active_issue,
                &selected_ids,
                cx,
            ));
        }

        // 3. Counts & segmented controls row
        content = content.child(self.render_counts_and_controls(p, &model, cx));

        // 4. Category panels or empty search state
        if model.is_search_active && model.panels.is_empty() {
            let empty = div()
                .id("map-empty-search")
                .test_support()
                .w_full()
                .py(px(48.))
                .flex()
                .flex_col()
                .items_center()
                .justify_center()
                .gap(px(12.))
                .child(
                    div()
                        .text_size(px(14.))
                        .text_color(rgb(p.muted))
                        .child(l.text(Text::NoMatchingRepositories)),
                )
                .child(
                    div()
                        .id("map-search-clear")
                        .test_support()
                        .role(Role::Button)
                        .aria_label(l.text(Text::ClearSearch))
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
                        .focus_visible(move |s| s.border_2().border_color(rgb(p.strong)))
                        .on_click(cx.listener(|s, _, w, cx| {
                            s.search.update(cx, |i, cx| i.set_value("", w, cx));
                            s.refresh_rows(cx);
                        }))
                        .on_key_down(cx.listener(|s, event: &gpui_kit::KeyDownEvent, w, cx| {
                            if matches!(event.keystroke.key.as_str(), "enter" | "space")
                                && !event.keystroke.modifiers.modified()
                            {
                                s.search.update(cx, |i, cx| i.set_value("", w, cx));
                                s.refresh_rows(cx);
                                cx.stop_propagation();
                            }
                        }))
                        .child(l.text(Text::ClearSearch)),
                );
            content = content.child(empty);
        } else {
            let mut global_tile_ix = 0usize;
            let mut global_cat_ix = 0usize;
            for (panel_ix, panel) in model.panels.iter().enumerate() {
                content = content.child(self.render_category_panel(
                    p,
                    dark,
                    high,
                    panel_ix,
                    panel,
                    stack_labels,
                    tile_cols,
                    is_syncing,
                    &selected_ids,
                    selected_category.as_deref(),
                    active_issue,
                    busy,
                    &result_by_id,
                    &remote_by_id,
                    retry_selected_count,
                    url_selected_count,
                    &mut global_tile_ix,
                    &mut global_cat_ix,
                    cx,
                ));
            }
        }

        let handle = self.map_focus_handle.clone();
        div()
            .id("map-root")
            .test_support()
            .size_full()
            .min_w_0()
            .min_h_0()
            .track_focus(&handle)
            .tab_stop(true)
            .focus_visible(move |s| s.border_2().border_color(rgb(p.strong)))
            .overflow_y_scrollbar()
            .on_key_down(
                cx.listener(move |s, event: &gpui_kit::KeyDownEvent, w, cx| {
                    let k = &event.keystroke;
                    if k.modifiers.alt || k.modifiers.platform {
                        return;
                    }
                    match k.key.as_str() {
                        "left" | "right" | "up" | "down" | "home" | "end" | "enter" | "space" => {
                            s.handle_map_key(
                                k.key.as_str(),
                                tile_cols as usize,
                                k.modifiers.control,
                                k.modifiers.shift,
                                w,
                                cx,
                            );
                            cx.stop_propagation();
                        }
                        _ => (),
                    }
                }),
            )
            .child(content)
            .into_any_element()
    }

    fn render_sync_section(
        &self,
        p: theme::Palette,
        dark: bool,
        high: bool,
        lane_cols: u16,
        selected_ids: &BTreeSet<String>,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let prog = &self.progress;
        let discovering = matches!(prog.phase, Phase::Discovering | Phase::Inspecting);
        let pct = if prog.total > 0 {
            (prog.done.min(prog.total) as f32 / prog.total as f32).clamp(0.0, 1.0)
        } else {
            0.0
        };
        let header_text = if discovering {
            l.checking_repos_progress(prog.done, prog.total)
        } else {
            l.done_of_total(prog.done, prog.total)
        };
        let elapsed_secs = prog.elapsed_secs();

        let mut section = div()
            .id("sync-progress-section")
            .test_support()
            .w_full()
            .flex()
            .flex_col()
            .gap(px(8.))
            .mb(px(8.))
            .child(
                div()
                    .w_full()
                    .flex()
                    .items_center()
                    .gap(px(14.))
                    .child(
                        div()
                            .flex_none()
                            .text_size(px(14.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(p.fg))
                            .child(header_text),
                    )
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .h(px(6.))
                            .rounded(px(3.))
                            .bg(rgb(p.chip))
                            .overflow_hidden()
                            .child(
                                div()
                                    .h_full()
                                    .w(gpui_kit::relative(pct))
                                    .rounded(px(3.))
                                    .bg(rgb(p.accent)),
                            ),
                    )
                    .child(
                        div()
                            .flex_none()
                            .text_size(px(14.))
                            .text_color(rgb(p.muted))
                            .child(l.elapsed_label(elapsed_secs)),
                    ),
            );

        if !discovering {
            let lanes = prog.lanes_sorted();
            if !lanes.is_empty() {
                let max_slots = (lane_cols as usize).max(1) * 2;
                let overflow = lanes.len() > max_slots;
                let shown_count = if overflow {
                    max_slots.saturating_sub(1)
                } else {
                    lanes.len()
                };
                let mut grid = div()
                    .w_full()
                    .grid()
                    .grid_cols(lane_cols.max(1))
                    .gap(px(6.));
                for (i, entry) in lanes.iter().take(shown_count).enumerate() {
                    let id = libpath::identity(&entry.path);
                    let is_selected = matches!(self.map_selection, MapSelection::Repos)
                        && selected_ids.contains(&id);
                    let path = entry.path.clone();
                    let sub = format!(
                        "{} {}",
                        l.sync_step(entry.step),
                        l.format_duration(entry.step_started_at.elapsed().as_secs())
                    );
                    let hover_bg = theme::tile_hover(p.run, dark, high);
                    let aria = format!("{}, {sub}", entry.name);
                    let lane_el = div()
                        .id(("lane-card", i))
                        .test_support()
                        .role(Role::Button)
                        .aria_label(aria)
                        .tab_stop(false)
                        .min_w_0()
                        .min_h(px(50.))
                        .px(px(12.))
                        .py(px(6.))
                        .rounded(px(6.))
                        .bg(rgb(p.run))
                        .cursor_pointer()
                        .flex()
                        .flex_col()
                        .justify_center()
                        .when(high, |d| d.border_1().border_color(rgb(p.line_strong)))
                        .when(is_selected, |d| d.shadow(outer_ring(p)))
                        .hover(move |s| s.bg(rgb(hover_bg)))
                        .on_click(cx.listener(move |s, e: &gpui_kit::ClickEvent, _, cx| {
                            let m = e.modifiers();
                            s.handle_tile_click(path.clone(), m.control || m.platform, m.shift, cx);
                        }))
                        .child(
                            div()
                                .min_w_0()
                                .overflow_hidden()
                                .truncate()
                                .text_size(px(14.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(p.run_fg))
                                .child(entry.name.clone()),
                        )
                        .child(
                            div()
                                .min_w_0()
                                .overflow_hidden()
                                .truncate()
                                .text_size(px(13.))
                                .text_color(rgb(p.run_sub))
                                .child(sub),
                        );
                    grid = grid.child(lane_el);
                }
                if overflow {
                    let more = lanes.len() - shown_count;
                    grid = grid.child(
                        div()
                            .min_w_0()
                            .min_h(px(50.))
                            .px(px(12.))
                            .py(px(6.))
                            .rounded(px(6.))
                            .bg(rgb(p.run))
                            .when(high, |d| d.border_1().border_color(rgb(p.line_strong)))
                            .flex()
                            .items_center()
                            .text_size(px(13.))
                            .text_color(rgb(p.run_sub))
                            .child(l.n_more_running(more)),
                    );
                }
                section = section.child(grid);
            }
        }
        section
    }

    #[allow(clippy::too_many_arguments)]
    fn render_issues_section(
        &self,
        p: theme::Palette,
        dark: bool,
        high: bool,
        issue_cols: u16,
        issues: &[IssueCardModel],
        active_issue: Option<IssueKind>,
        selected_ids: &BTreeSet<String>,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let total_issue_repos: usize = issues.iter().map(|c| c.count).sum();
        let mut grid = div()
            .w_full()
            .grid()
            .grid_cols(issue_cols.max(1))
            .gap(px(6.));
        for (i, card) in issues.iter().enumerate() {
            let is_bad = card.kind.is_bad();
            let bar_color = if is_bad { p.bad } else { p.warn };
            let tone_color = if is_bad { p.bad_fg } else { p.warn_fg };
            let is_single = card.count == 1;
            let single_path = is_single.then(|| card.repo_paths[0].clone());
            let is_selected = if let Some(ref sp) = single_path {
                matches!(self.map_selection, MapSelection::Repos)
                    && selected_ids.len() == 1
                    && selected_ids.contains(&libpath::identity(sp))
            } else {
                active_issue == Some(card.kind)
            };
            let hover_bg = theme::tile_hover(p.card, dark, high);
            let kind = card.kind;
            let count_text = if is_single {
                String::new()
            } else {
                format!("{}", card.count)
            };
            let aria = if is_single {
                format!("{}, {}", card.heading, card.short_label)
            } else {
                format!("{}, {}, {}", card.heading, card.count, card.short_label)
            };
            let single_path_click = single_path.clone();
            let card_el = div()
                .id(("issue-card", i))
                .test_support()
                .role(Role::Button)
                .aria_label(aria)
                .tab_stop(true)
                .min_w_0()
                .min_h(px(56.))
                .px(px(14.))
                .py(px(8.))
                .rounded(px(6.))
                .bg(rgb(p.card))
                .cursor_pointer()
                .flex()
                .items_center()
                .gap(px(12.))
                .when(high, |d| d.border_1().border_color(rgb(p.line_strong)))
                .when(is_selected, |d| d.shadow(outer_ring(p)))
                .hover(move |s| s.bg(rgb(hover_bg)))
                .focus_visible(move |s| s.border_2().border_color(rgb(p.strong)))
                .on_click(cx.listener(move |s, _, _, cx| {
                    if let Some(ref path) = single_path_click {
                        s.select_single(path.clone(), cx);
                    } else {
                        s.select_issue(kind, cx);
                    }
                }))
                .on_key_down(
                    cx.listener(move |s, event: &gpui_kit::KeyDownEvent, _, cx| {
                        if matches!(event.keystroke.key.as_str(), "enter" | "space")
                            && !event.keystroke.modifiers.modified()
                        {
                            if let Some(ref path) = single_path {
                                s.select_single(path.clone(), cx);
                            } else {
                                s.select_issue(kind, cx);
                            }
                            cx.stop_propagation();
                        }
                    }),
                )
                .child(
                    div()
                        .flex_none()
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
                        .child(
                            div()
                                .min_w_0()
                                .flex()
                                .items_center()
                                .gap(px(8.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_size(px(14.))
                                .text_color(rgb(p.fg))
                                .child(
                                    div()
                                        .flex_1()
                                        .min_w_0()
                                        .overflow_hidden()
                                        .truncate()
                                        .child(card.heading.clone()),
                                )
                                .when(!count_text.is_empty(), |d| {
                                    d.child(div().flex_none().child(count_text))
                                }),
                        )
                        .child(
                            div()
                                .min_w_0()
                                .overflow_hidden()
                                .truncate()
                                .text_size(px(13.))
                                .text_color(rgb(tone_color))
                                .child(card.short_label.clone()),
                        ),
                );
            grid = grid.child(card_el);
        }

        div()
            .w_full()
            .flex()
            .flex_col()
            .gap(px(10.))
            .child(
                div()
                    .text_size(px(14.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(p.fg))
                    .child(l.needs_attention_n(total_issue_repos)),
            )
            .child(grid)
    }

    fn render_counts_and_controls(
        &self,
        p: theme::Palette,
        model: &MapModel,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let c = model.counts;
        let mut muted_tail = l.up_to_date_n(c.up_to_date);
        if c.remaining > 0 {
            muted_tail.push_str(", ");
            muted_tail.push_str(&l.n_left(c.remaining));
        }
        if c.never_synced > 0 {
            muted_tail.push_str(", ");
            muted_tail.push_str(&l.never_synced_n(c.never_synced));
        }

        type SegActivate = Rc<dyn Fn(&mut Window, &mut App)>;
        let seg_button = |id: (&'static str, usize),
                          label: &'static str,
                          active: bool,
                          activate: SegActivate| {
            let bg = if active { p.seg_on } else { 0 };
            let fg = if active { p.strong } else { p.tile_fg };
            let on_click = activate.clone();
            let on_key = activate;
            div()
                .id(id)
                .test_support()
                .role(Role::Button)
                .aria_label(label)
                .tab_stop(true)
                .h(px(30.))
                .px(px(12.))
                .rounded(px(6.))
                .flex()
                .items_center()
                .justify_center()
                .text_size(px(13.))
                .text_color(rgb(fg))
                .when(active, |d| d.bg(rgb(bg)))
                .cursor_pointer()
                .when(!active, |d| d.hover(move |s| s.bg(rgb(p.hover))))
                .focus_visible(move |s| s.border_2().border_color(rgb(p.strong)))
                .on_click(move |_, w, cx| on_click(w, cx))
                .on_key_down(move |event: &gpui_kit::KeyDownEvent, w, cx| {
                    if matches!(event.keystroke.key.as_str(), "enter" | "space")
                        && !event.keystroke.modifiers.modified()
                    {
                        on_key(w, cx);
                        cx.stop_propagation();
                    }
                })
                .child(label)
        };

        let weak_all = cx.weak_entity();
        let weak_changed = cx.weak_entity();
        let view_toggle = div()
            .flex()
            .items_center()
            .gap(px(2.))
            .p(px(3.))
            .rounded(px(8.))
            .bg(rgb(p.field))
            .child(seg_button(
                ("map-view-opt", 0),
                l.text(Text::ShowAll),
                self.map_view == MapView::All,
                Rc::new(move |w, cx| {
                    let _ = weak_all.update(cx, |s, cx| s.set_map_view(MapView::All, w, cx));
                }),
            ))
            .child(seg_button(
                ("map-view-opt", 1),
                l.text(Text::ChangedOnly),
                self.map_view == MapView::Changed,
                Rc::new(move |w, cx| {
                    let _ =
                        weak_changed.update(cx, |s, cx| s.set_map_view(MapView::Changed, w, cx));
                }),
            ));

        let weak_name = cx.weak_entity();
        let weak_sort_changed = cx.weak_entity();
        let sort_toggle = div()
            .flex()
            .items_center()
            .gap(px(2.))
            .p(px(3.))
            .rounded(px(8.))
            .bg(rgb(p.field))
            .child(seg_button(
                ("map-sort-opt", 0),
                l.text(Text::ByName),
                self.map_sort == MapSort::Name,
                Rc::new(move |w, cx| {
                    let _ = weak_name.update(cx, |s, cx| s.set_map_sort(MapSort::Name, w, cx));
                }),
            ))
            .child(seg_button(
                ("map-sort-opt", 1),
                l.text(Text::ChangedFirst),
                self.map_sort == MapSort::Changed,
                Rc::new(move |w, cx| {
                    let _ = weak_sort_changed
                        .update(cx, |s, cx| s.set_map_sort(MapSort::Changed, w, cx));
                }),
            ));

        div()
            .w_full()
            .mt(px(8.))
            .flex()
            .flex_wrap()
            .items_center()
            .gap_x(px(18.))
            .gap_y(px(8.))
            .child(
                div()
                    .flex_1()
                    .min_w(px(240.))
                    .flex()
                    .flex_wrap()
                    .items_baseline()
                    .gap_x(px(8.))
                    .child(
                        div()
                            .text_size(px(14.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(p.fg))
                            .child(l.new_commits_n(c.new_commits)),
                    )
                    .child(
                        div()
                            .text_size(px(14.))
                            .text_color(rgb(p.muted))
                            .child(muted_tail),
                    ),
            )
            .child(view_toggle)
            .child(sort_toggle)
    }

    #[allow(clippy::too_many_arguments)]
    fn render_category_panel(
        &self,
        p: theme::Palette,
        dark: bool,
        high: bool,
        panel_ix: usize,
        panel: &CategoryPanelModel,
        stack_labels: bool,
        tile_cols: u16,
        is_syncing: bool,
        selected_ids: &BTreeSet<String>,
        selected_category: Option<&str>,
        active_issue: Option<IssueKind>,
        busy: bool,
        result_by_id: &BTreeMap<String, (Diagnostic, bool)>,
        remote_by_id: &BTreeMap<String, bool>,
        retry_selected_count: usize,
        url_selected_count: usize,
        global_tile_ix: &mut usize,
        global_cat_ix: &mut usize,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let mut box_el = div()
            .id(("cat-panel", panel_ix))
            .test_support()
            .w_full()
            .flex_none()
            .px(px(12.))
            .py(px(10.))
            .rounded(px(8.))
            .bg(rgb(p.panel))
            .when(high, |d| d.border_1().border_color(rgb(p.line_strong)))
            .flex()
            .flex_col()
            .gap(px(10.));

        for row in &panel.rows {
            let cat_ix = *global_cat_ix;
            *global_cat_ix += 1;
            box_el = box_el.child(self.render_category_row(
                p,
                dark,
                high,
                cat_ix,
                row,
                stack_labels,
                tile_cols,
                is_syncing,
                selected_ids,
                selected_category,
                active_issue,
                busy,
                result_by_id,
                remote_by_id,
                retry_selected_count,
                url_selected_count,
                global_tile_ix,
                cx,
            ));
        }

        box_el
    }

    #[allow(clippy::too_many_arguments)]
    fn render_category_row(
        &self,
        p: theme::Palette,
        dark: bool,
        high: bool,
        cat_ix: usize,
        row: &CategoryRowModel,
        stack_labels: bool,
        tile_cols: u16,
        is_syncing: bool,
        selected_ids: &BTreeSet<String>,
        selected_category: Option<&str>,
        active_issue: Option<IssueKind>,
        busy: bool,
        result_by_id: &BTreeMap<String, (Diagnostic, bool)>,
        remote_by_id: &BTreeMap<String, bool>,
        retry_selected_count: usize,
        url_selected_count: usize,
        global_tile_ix: &mut usize,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let is_top = row.depth == 0;
        let is_cat_selected = selected_category.is_some_and(|c| c.eq_ignore_ascii_case(&row.path));
        let count_text = if is_syncing && row.scope_total > 0 && row.scope_done < row.scope_total {
            format!("{}/{}", row.scope_done, row.scope_total)
        } else {
            format!("{}", row.total_count)
        };
        let cat_path = row.path.clone();
        let cat_aria = format!("{} {count_text}", row.display_name);

        let cat_path_click = cat_path.clone();
        let label_btn = div()
            .id(("cat-label", cat_ix))
            .test_support()
            .role(Role::Button)
            .aria_label(cat_aria)
            .tab_stop(true)
            .when(!stack_labels, |d| d.flex_none().w(px(168.)))
            .when(stack_labels, |d| d.w_full())
            .min_w_0()
            .min_h(px(34.))
            .px(px(8.))
            .py(px(6.))
            .rounded(px(4.))
            .when(is_cat_selected, |d| d.bg(rgb(p.label_on)))
            .cursor_pointer()
            .flex()
            .items_center()
            .gap(px(6.))
            .when(!is_cat_selected, |d| d.hover(move |s| s.bg(rgb(p.hover))))
            .focus_visible(move |s| s.border_2().border_color(rgb(p.strong)))
            .on_click(cx.listener(move |s, _, _, cx| {
                s.select_category(cat_path_click.clone(), cx);
            }))
            .on_key_down(
                cx.listener(move |s, event: &gpui_kit::KeyDownEvent, _, cx| {
                    if matches!(event.keystroke.key.as_str(), "enter" | "space")
                        && !event.keystroke.modifiers.modified()
                    {
                        s.select_category(cat_path.clone(), cx);
                        cx.stop_propagation();
                    }
                }),
            )
            .child(
                div()
                    .min_w_0()
                    .overflow_hidden()
                    .truncate()
                    .text_size(px(14.))
                    .font_weight(if is_top {
                        FontWeight::SEMIBOLD
                    } else {
                        FontWeight::NORMAL
                    })
                    .text_color(rgb(if is_top { p.fg } else { p.fg_2 }))
                    .child(row.display_name.clone()),
            )
            .child(
                div()
                    .flex_none()
                    .text_size(px(14.))
                    .text_color(rgb(p.muted))
                    .child(count_text),
            );

        let mut grid = div()
            .flex_1()
            .min_w_0()
            .grid()
            .grid_cols(tile_cols.max(1))
            .gap(px(4.));

        for tile in &row.tiles {
            let tile_ix = *global_tile_ix;
            *global_tile_ix += 1;
            let is_selected = matches!(self.map_selection, MapSelection::Repos)
                && selected_ids.contains(&tile.id);
            let faded_by_issue = active_issue.is_some_and(|k| tile.issue != Some(k));
            let (diag, _has_kept) = result_by_id
                .get(&tile.id)
                .copied()
                .unwrap_or((Diagnostic::Clean, false));
            let has_result = result_by_id.contains_key(&tile.id);
            let has_remote = remote_by_id.get(&tile.id).copied().unwrap_or(false);
            let target = RepoMenuTarget {
                path: tile.path.clone(),
                is_excluded: false,
                has_remote,
                has_result,
                status: diag,
                selected_ids: selected_ids.clone(),
                retry_count: retry_selected_count,
                url_count: url_selected_count,
            };
            grid = grid.child(self.render_tile(
                p,
                dark,
                high,
                tile_ix,
                tile,
                is_selected,
                faded_by_issue,
                busy,
                target,
                cx,
            ));
        }

        let expand_label = if row.hidden_count > 0 {
            Some(if is_syncing {
                l.show_n_others(row.hidden_count)
            } else {
                l.show_n_up_to_date(row.hidden_count)
            })
        } else if self.map_view == MapView::Changed
            && row.expanded
            && row.tiles.iter().any(|t| !t.state.is_changed())
        {
            Some(l.text(Text::HideUpToDate).to_string())
        } else {
            None
        };

        if let Some(label) = expand_label {
            let cat_key = row.path.to_lowercase();
            let cat_key_click = cat_key.clone();
            let expand_btn = div()
                .id(("cat-expand", cat_ix))
                .test_support()
                .role(Role::Button)
                .aria_label(label.clone())
                .tab_stop(true)
                .h(px(34.))
                .px(px(9.))
                .rounded(px(4.))
                .flex()
                .items_center()
                .text_size(px(13.))
                .text_color(rgb(p.muted))
                .cursor_pointer()
                .hover(move |s| s.bg(rgb(p.hover)))
                .focus_visible(move |s| s.border_2().border_color(rgb(p.strong)))
                .on_click(cx.listener(move |s, _, _, cx| {
                    if !s.map_expanded.remove(&cat_key_click) {
                        s.map_expanded.insert(cat_key_click.clone());
                    }
                    cx.notify();
                }))
                .on_key_down(
                    cx.listener(move |s, event: &gpui_kit::KeyDownEvent, _, cx| {
                        if matches!(event.keystroke.key.as_str(), "enter" | "space")
                            && !event.keystroke.modifiers.modified()
                        {
                            if !s.map_expanded.remove(&cat_key) {
                                s.map_expanded.insert(cat_key.clone());
                            }
                            cx.notify();
                            cx.stop_propagation();
                        }
                    }),
                )
                .child(label);
            grid = grid.child(expand_btn);
        }

        div()
            .w_full()
            .flex()
            .when(stack_labels, |d| d.flex_col().gap(px(4.)))
            .when(!stack_labels, |d| d.flex_row().items_start().gap(px(12.)))
            .child(label_btn)
            .child(grid)
    }

    #[allow(clippy::too_many_arguments)]
    fn render_tile(
        &self,
        p: theme::Palette,
        dark: bool,
        high: bool,
        tile_ix: usize,
        tile: &TileModel,
        is_selected: bool,
        faded_by_issue: bool,
        busy: bool,
        menu_target: RepoMenuTarget,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let (bg_hex, fg_hex, bold, mark, inset_color, bar_fraction, fade) = match tile.state {
            TileLive::Running {
                elapsed_secs,
                step_index,
                ..
            } => (
                Some(p.run),
                p.run_fg,
                true,
                l.format_duration(elapsed_secs),
                Some(p.accent),
                Some((step_index.clamp(1, 6) as f32) / 6.0),
                if faded_by_issue { 0.35 } else { 1.0 },
            ),
            TileLive::Waiting => (
                None,
                p.muted,
                false,
                String::new(),
                Some(p.line),
                None,
                if faded_by_issue { 0.35 } else { 1.0 },
            ),
            TileLive::OutOfScope(s) => {
                let (b, f, w, m, i) = settled_visual(p, s);
                (b, f, w, m, i, None, 0.35)
            }
            TileLive::Settled(s) => {
                let (b, f, w, m, i) = settled_visual(p, s);
                (b, f, w, m, i, None, if faded_by_issue { 0.35 } else { 1.0 })
            }
        };

        let hover_bg = match bg_hex {
            Some(hex) => theme::tile_hover(hex, dark, high),
            None => p.hover,
        };
        let aria = tile_aria_label(l, tile);
        let tip: SharedString = tile_tooltip_text(l, tile).into();
        let path = tile.path.clone();
        let weak = cx.weak_entity();
        let view_for_menu = cx.weak_entity();
        let menu_locale = self.locale;

        let mut el = div()
            .id(("tile", tile_ix))
            .test_support()
            .role(Role::Button)
            .aria_label(aria)
            .relative()
            .h(px(34.))
            .min_w_0()
            .px(px(9.))
            .rounded(px(4.))
            .flex()
            .items_center()
            .gap(px(6.))
            .text_size(px(13.))
            .text_color(rgb(fg_hex))
            .cursor_pointer()
            .when_some(bg_hex, |d, hex| d.bg(rgb(hex)))
            .when(high, |d| d.border_1().border_color(rgb(p.line_strong)))
            .when(fade < 1.0, |d| d.opacity(fade))
            .hover(move |s| s.bg(rgb(hover_bg)))
            .tooltip(move |w, cx| Tooltip::new(tip.clone()).build(w, cx))
            .on_click(move |e: &gpui_kit::ClickEvent, _, cx| {
                let m = e.modifiers();
                let _ = weak.update(cx, |s, cx| {
                    s.handle_tile_click(path.clone(), m.control || m.platform, m.shift, cx);
                });
            })
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .overflow_hidden()
                    .truncate()
                    .font_weight(if bold {
                        FontWeight::SEMIBOLD
                    } else {
                        FontWeight::NORMAL
                    })
                    .child(tile.name.clone()),
            )
            .when(!mark.is_empty(), |d| {
                d.child(
                    div()
                        .flex_none()
                        .font_weight(FontWeight::SEMIBOLD)
                        .child(mark),
                )
            });

        if is_selected {
            el = el.shadow(outer_ring(p));
        } else if let Some(ic) = inset_color {
            el = el.shadow(inset_ring(ic));
        }

        if let Some(frac) = bar_fraction {
            el = el.child(
                div()
                    .absolute()
                    .left_0()
                    .bottom_0()
                    .h(px(3.))
                    .w(gpui_kit::relative(frac))
                    .rounded_bl(px(4.))
                    .rounded_r(px(2.))
                    .bg(rgb(p.accent)),
            );
        }

        el.context_menu(move |menu, _, _| {
            table::repo_context_menu(
                menu,
                view_for_menu.clone(),
                menu_locale,
                high,
                busy,
                &menu_target,
            )
        })
    }
}

fn settled_visual(
    p: theme::Palette,
    s: TileSettled,
) -> (Option<u32>, u32, bool, String, Option<u32>) {
    match s {
        TileSettled::Bad(_) => (Some(p.bad), p.on_bad, true, "!".to_string(), None),
        TileSettled::Warn(_) => (Some(p.warn), p.on_warn, true, "!".to_string(), None),
        TileSettled::NewCommits(n) if n >= 7 => {
            (Some(p.new_7), p.new_7_fg, true, format!("+{n}"), None)
        }
        TileSettled::NewCommits(n) if n >= 3 => {
            (Some(p.new_3), p.new_fg, true, format!("+{n}"), None)
        }
        TileSettled::NewCommits(n) => (Some(p.new_1), p.new_fg, true, format!("+{n}"), None),
        TileSettled::UpToDate => (Some(p.tile), p.tile_fg, false, String::new(), None),
        TileSettled::NeverSynced => (None, p.muted, false, String::new(), Some(p.line)),
    }
}
