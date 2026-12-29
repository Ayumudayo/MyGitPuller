use crate::{
    AppStore, Intent, MONO_FONT,
    dialogs::kept_summary,
    map_model::{GridLayout, IssueKind, MapSelection, classify_issue},
    theme::{self, Palette},
};
use chrono::{DateTime, Local, Utc};
use gpui_kit::accesskit::Role;
use gpui_kit::assets::IconName;
use gpui_kit::base::{SelectableText, TestSupportExt};
use gpui_kit::component::{
    ActiveTheme, Icon, Sizable, input::Input, menu::ContextMenuExt, scroll::ScrollableElement as _,
};
use gpui_kit::prelude::*;
use gpui_kit::{
    AnyElement, Context, FontWeight, IntoElement, KeyDownEvent, ListSizingBehavior, Styled, Window,
    div, list, px, rgb,
};
use mygitpuller_core::{
    SyncMode,
    inventory::Repository,
    path as libpath,
    sync::{RepoResult, SyncStep},
};
use mygitpuller_i18n::{Locale, Text};
use std::{
    cell::RefCell,
    collections::{BTreeMap, BTreeSet},
    path::PathBuf,
    rc::Rc,
};

const ALL_STEPS: [SyncStep; 6] = [
    SyncStep::LockCheck,
    SyncStep::Fetch,
    SyncStep::CommitLog,
    SyncStep::Worktree,
    SyncStep::Branches,
    SyncStep::Submodules,
];

fn panel_btn(
    id: impl Into<gpui_kit::ElementId>,
    label: impl Into<gpui_kit::SharedString>,
    primary: bool,
    enabled: bool,
    p: Palette,
) -> gpui_kit::Stateful<gpui_kit::Div> {
    let dark_hover = if primary {
        theme::tile_hover(p.fg, p.bg < p.fg, p.is_high_contrast)
    } else {
        p.hover
    };
    div()
        .id(id.into())
        .role(Role::Button)
        .tab_stop(enabled)
        .h(px(38.))
        .px(px(if primary { 16. } else { 14. }))
        .rounded(px(6.))
        .flex()
        .items_center()
        .justify_center()
        .whitespace_nowrap()
        .text_size(px(14.))
        .when(primary, |d| {
            d.bg(rgb(p.fg))
                .text_color(rgb(p.bg))
                .font_weight(FontWeight::SEMIBOLD)
        })
        .when(!primary, |d| {
            d.border_1()
                .border_color(rgb(p.line_strong))
                .text_color(rgb(p.fg))
        })
        .when(!enabled, |d| d.opacity(0.45))
        .when(enabled, |d| {
            d.cursor_pointer()
                .hover(move |s| s.bg(rgb(dark_hover)))
                .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
        })
        .child(label.into())
}

fn panel_intent_btn(
    id: impl Into<gpui_kit::ElementId>,
    label: impl Into<gpui_kit::SharedString>,
    primary: bool,
    enabled: bool,
    intent: Intent,
    p: Palette,
    cx: &Context<AppStore>,
) -> gpui_kit::Stateful<gpui_kit::Div> {
    panel_btn(id, label, primary, enabled, p).when(enabled, |d| {
        d.on_click(cx.listener(move |s, _, w, cx| s.act(intent, w, cx)))
            .on_key_down(cx.listener(move |s, e: &KeyDownEvent, w, cx| {
                if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                    cx.stop_propagation();
                    s.act(intent, w, cx);
                }
            }))
    })
}

fn format_clock(dt: DateTime<Utc>, l: Locale) -> String {
    let local = dt.with_timezone(&Local);
    let now = Local::now();
    let today = now.date_naive();
    let date = local.date_naive();
    if date == today {
        match l {
            Locale::Ko => format!("오늘 {}", local.format("%H:%M")),
            Locale::En => format!("Today {}", local.format("%H:%M")),
        }
    } else if date == today - chrono::Duration::days(1) {
        match l {
            Locale::Ko => format!("어제 {}", local.format("%H:%M")),
            Locale::En => format!("Yesterday {}", local.format("%H:%M")),
        }
    } else {
        match l {
            Locale::Ko => local.format("%m월 %d일").to_string(),
            Locale::En => local.format("%b %d").to_string(),
        }
    }
}

fn split_commit_parts(line: &str) -> (Option<&str>, &str, Option<&str>) {
    let (hash, rest) = if let Some((head, tail)) = line.split_once(' ')
        && (6..=40).contains(&head.len())
        && head.bytes().all(|b| b.is_ascii_hexdigit())
        && !tail.is_empty()
    {
        (Some(head), tail)
    } else {
        (None, line)
    };
    if let Some(open) = rest.rfind(" (")
        && rest.ends_with(')')
        && open > 0
    {
        let title = &rest[..open];
        let author = &rest[open + 2..rest.len() - 1];
        if !author.is_empty() {
            return (hash, title, Some(author));
        }
    }
    (hash, rest, None)
}

fn step_skipped(
    step: SyncStep,
    mode: SyncMode,
    sync_all_branches: bool,
    has_gitmodules: bool,
) -> bool {
    match step {
        SyncStep::Worktree => mode == SyncMode::FetchOnly,
        SyncStep::Branches => mode != SyncMode::ForceMirror || !sync_all_branches,
        SyncStep::Submodules => mode == SyncMode::FetchOnly || !has_gitmodules,
        _ => false,
    }
}

fn commit_row(idx: usize, line: &str, p: Palette) -> gpui_kit::Stateful<gpui_kit::Div> {
    let (hash, title, author) = split_commit_parts(line);
    let is_merge = title.starts_with("Merge ");
    div()
        .id(("commit-row", idx))
        .w_full()
        .flex()
        .items_baseline()
        .gap(px(12.))
        .py(px(7.))
        .border_b_1()
        .border_color(rgb(p.line))
        .when_some(hash, |d, h| {
            d.child(
                div()
                    .flex_shrink_0()
                    .font_family(MONO_FONT)
                    .text_size(px(12.5))
                    .text_color(rgb(p.accent))
                    .child(h.to_owned()),
            )
        })
        .child(
            div()
                .flex_1()
                .min_w_0()
                .text_size(px(14.))
                .text_color(rgb(if is_merge { p.muted } else { p.fg }))
                .child(title.to_owned()),
        )
        .when_some(author, |d, a| {
            d.child(
                div()
                    .flex_shrink_0()
                    .text_size(px(13.))
                    .text_color(rgb(p.muted))
                    .child(a.to_owned()),
            )
        })
}

fn log_box(id: impl Into<gpui_kit::ElementId>, text: String, p: Palette) -> impl IntoElement {
    div()
        .p(px(10.))
        .px(px(12.))
        .rounded(px(6.))
        .bg(rgb(p.code))
        .border_1()
        .border_color(rgb(if p.is_high_contrast {
            p.line_strong
        } else {
            p.line
        }))
        .font_family(MONO_FONT)
        .text_size(px(12.5))
        .line_height(px(20.))
        .text_color(rgb(p.fg_2))
        .child(SelectableText::new(id.into(), text))
}

impl AppStore {
    fn detail_palette(&self, cx: &Context<Self>) -> Palette {
        let high = theme::high_contrast(self.settings.theme.as_deref());
        theme::palette(cx.theme().is_dark(), high)
    }

    fn result_for_path(&self, path: &std::path::Path) -> Option<&RepoResult> {
        let id = libpath::identity(path);
        self.loaded
            .as_ref()?
            .history
            .iter()
            .find(|r| libpath::identity(&r.repo.path) == id)
    }

    /// Right-hand single-column detail panel (SPEC §9). No tabs!
    pub(crate) fn render_detail_panel(
        &mut self,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let p = self.detail_palette(cx);
        let width = GridLayout::panel_width(w.viewport_size().width.as_f32(), self.panel_wide);

        let body: AnyElement = match self.map_selection.clone() {
            MapSelection::Category(cat) => {
                self.render_category_detail(&cat, p, cx).into_any_element()
            }
            MapSelection::Issue(kind) => self.render_issue_detail(kind, p, cx).into_any_element(),
            MapSelection::Repos if self.selected_paths.len() > 1 => {
                self.render_multi_detail(p, cx).into_any_element()
            }
            MapSelection::Repos => {
                if let Some(repo) = self.selected_repo().cloned() {
                    self.render_single_repo_detail(&repo, p, cx)
                        .into_any_element()
                } else {
                    self.render_last_sync_detail(p, cx).into_any_element()
                }
            }
            MapSelection::None => self.render_last_sync_detail(p, cx).into_any_element(),
        };

        let widen_label = l.text(if self.panel_wide {
            Text::Narrow
        } else {
            Text::Widen
        });
        let widen_btn = div()
            .id("panel-widen")
            .test_support()
            .role(Role::Button)
            .tab_stop(true)
            .flex_shrink_0()
            .h(px(32.))
            .px(px(12.))
            .rounded(px(6.))
            .bg(rgb(p.chip))
            .text_color(rgb(p.fg))
            .text_size(px(13.))
            .flex()
            .items_center()
            .justify_center()
            .whitespace_nowrap()
            .cursor_pointer()
            .when(p.is_high_contrast, |d| {
                d.border_1().border_color(rgb(p.line_strong))
            })
            .hover(|s| s.bg(rgb(p.hover)))
            .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
            .on_click(cx.listener(|s, _, w, cx| s.toggle_panel_wide(w, cx)))
            .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                    cx.stop_propagation();
                    s.toggle_panel_wide(w, cx);
                }
            }))
            .child(widen_label);

        let (title, subtitle) = self.detail_header_text();

        let header = div()
            .flex()
            .items_start()
            .justify_between()
            .gap(px(12.))
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .flex()
                    .flex_col()
                    .child(
                        div()
                            .text_size(px(24.))
                            .line_height(px(30.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(p.fg))
                            .truncate()
                            .child(title),
                    )
                    .when(!subtitle.is_empty(), |d| {
                        d.child(
                            div()
                                .mt(px(2.))
                                .text_size(px(14.))
                                .text_color(rgb(p.muted))
                                .truncate()
                                .child(subtitle),
                        )
                    }),
            )
            .child(widen_btn);

        let content = div()
            .id("detail-content")
            .w_full()
            .flex()
            .flex_col()
            .gap(px(16.))
            .pt(px(20.))
            .px(px(26.))
            .pb(px(24.))
            .child(header)
            .child(body);

        div()
            .id("detail-body")
            .test_support()
            .w(px(width))
            .flex_shrink_0()
            .h_full()
            .min_h_0()
            .bg(rgb(p.side))
            .border_l_1()
            .border_color(rgb(if p.is_high_contrast {
                p.line_strong
            } else {
                p.line
            }))
            .child(
                content
                    .size_full()
                    .overflow_y_scrollbar()
                    .id("detail-scroll"),
            )
    }

    fn detail_header_text(&self) -> (String, String) {
        let l = self.locale;
        match &self.map_selection {
            MapSelection::Category(cat) => {
                let name = if cat.is_empty() {
                    "/".to_owned()
                } else {
                    cat.rsplit('/').next().unwrap_or(cat).to_owned()
                };
                let count = self.category_direct_repo_paths(cat).len();
                let sub = if cat.is_empty() {
                    l.count(count)
                } else {
                    format!("{cat}, {}", l.count(count))
                };
                (name, sub)
            }
            MapSelection::Issue(kind) => {
                let count = self.issue_repo_paths(*kind).len();
                (kind.title(l).to_owned(), l.count(count))
            }
            MapSelection::Repos if self.selected_paths.len() > 1 => {
                let repos = self.selected_repos();
                let mut by_cat: BTreeMap<String, usize> = BTreeMap::new();
                for r in &repos {
                    let key = if r.category.is_empty() {
                        "/".to_owned()
                    } else {
                        r.category
                            .rsplit('/')
                            .next()
                            .unwrap_or(&r.category)
                            .to_owned()
                    };
                    *by_cat.entry(key).or_default() += 1;
                }
                let sub = by_cat
                    .into_iter()
                    .map(|(k, n)| match l {
                        Locale::Ko => format!("{k} {n}개"),
                        Locale::En => format!("{k} {n}"),
                    })
                    .collect::<Vec<_>>()
                    .join(", ");
                (l.selected_count(repos.len()), sub)
            }
            MapSelection::Repos => {
                if let Some(repo) = self.selected_repo() {
                    let cat = if repo.category.is_empty() {
                        "/".to_owned()
                    } else {
                        repo.category.clone()
                    };
                    let branch = repo.branch.as_deref().unwrap_or("HEAD");
                    (repo.name.clone(), format!("{cat}, {branch}"))
                } else {
                    self.last_sync_header()
                }
            }
            MapSelection::None => self.last_sync_header(),
        }
    }

    fn last_sync_header(&self) -> (String, String) {
        let l = self.locale;
        let sub = self
            .last_run_meta
            .as_ref()
            .and_then(|meta| {
                let end = meta.completed_at.or(meta.started_at)?;
                let clock = format_clock(end, l);
                match (meta.started_at, meta.completed_at) {
                    (Some(s), Some(e)) => {
                        let secs = (e - s).num_seconds().max(0) as u64;
                        Some(format!("{clock}, {}", l.format_duration(secs)))
                    }
                    _ => Some(clock),
                }
            })
            .unwrap_or_default();
        (l.text(Text::LastSyncPanel).to_owned(), sub)
    }

    /// States 1–6: Single repository (running, queued, issue, new commits, up-to-date, never synced).
    fn render_single_repo_detail(
        &mut self,
        repo: &Repository,
        p: Palette,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let idle = !self.is_visual_busy();
        let id = libpath::identity(&repo.path);
        let result = self.result_for_path(&repo.path).cloned();
        let active = self.progress.active.get(&id).cloned();
        let is_queued = self.progress.queued.contains(&id);
        let mode = self
            .loaded
            .as_ref()
            .map(|d| d.config.default_options.sync_mode())
            .unwrap_or_default();
        let sync_all_branches = self
            .loaded
            .as_ref()
            .is_some_and(|d| d.config.default_options.sync_all_branches);
        let has_gitmodules = repo.path.join(".gitmodules").exists();
        let workers = self.loaded.as_ref().map_or(1, |d| {
            d.config.default_options.max_degree_of_parallelism.max(1) as usize
        });

        let mut col = div()
            .id("single-repo-detail")
            .test_support()
            .flex()
            .flex_col()
            .gap(px(16.));

        if let Some(active) = active {
            // State 6: Running repo
            let running_secs = active.started_at.elapsed().as_secs();
            col = col
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .gap(px(4.))
                        .child(
                            div()
                                .text_size(px(16.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(p.accent))
                                .child(l.sync_step_active(active.step)),
                        )
                        .child(
                            div()
                                .text_color(rgb(p.fg_2))
                                .child(l.running_for(running_secs)),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_wrap()
                        .gap(px(8.))
                        .child(
                            panel_intent_btn(
                                "detail-cancel",
                                l.text(Text::CancelAll),
                                true,
                                true,
                                Intent::Cancel,
                                p,
                                cx,
                            )
                            .test_support(),
                        )
                        .child(panel_intent_btn(
                            "detail-folder",
                            l.text(Text::OpenFolder),
                            false,
                            true,
                            Intent::Folder,
                            p,
                            cx,
                        ))
                        .child(panel_intent_btn(
                            "detail-remote",
                            l.text(Text::Remote),
                            false,
                            true,
                            Intent::Remote,
                            p,
                            cx,
                        )),
                )
                .child(self.render_step_list(
                    Some(&active),
                    mode,
                    sync_all_branches,
                    has_gitmodules,
                    p,
                ));
        } else if is_queued && !idle {
            // State 5: Queued repo
            col = col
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
                                .child(l.text(Text::WaitingForTurn)),
                        )
                        .child(
                            div()
                                .text_color(rgb(p.fg_2))
                                .child(l.syncing_n_at_a_time(workers)),
                        ),
                )
                .child(
                    div()
                        .flex()
                        .flex_wrap()
                        .gap(px(8.))
                        .child(
                            panel_intent_btn(
                                "detail-cancel",
                                l.text(Text::CancelAll),
                                true,
                                true,
                                Intent::Cancel,
                                p,
                                cx,
                            )
                            .test_support(),
                        )
                        .child(panel_intent_btn(
                            "detail-folder",
                            l.text(Text::OpenFolder),
                            false,
                            true,
                            Intent::Folder,
                            p,
                            cx,
                        ))
                        .child(panel_intent_btn(
                            "detail-remote",
                            l.text(Text::Remote),
                            false,
                            true,
                            Intent::Remote,
                            p,
                            cx,
                        )),
                )
                .child(self.render_step_list(None, mode, sync_all_branches, has_gitmodules, p));
        } else if let Some(r) = result.as_ref() {
            if let Some(kind) = classify_issue(r.diagnostic, r.kept.is_some()) {
                // State 3: Issue repo
                let tone = if kind.is_bad() { p.bad_fg } else { p.warn_fg };
                let snippet = if kind == IssueKind::KeptFiles {
                    r.kept
                        .as_ref()
                        .map(|k| {
                            k.files
                                .iter()
                                .take(10)
                                .cloned()
                                .collect::<Vec<_>>()
                                .join("\n")
                        })
                        .unwrap_or_default()
                } else {
                    r.error
                        .clone()
                        .or_else(|| {
                            r.operations
                                .iter()
                                .rev()
                                .find(|op| op.outcome != "success" && !op.stderr.trim().is_empty())
                                .map(|op| op.stderr.trim().to_owned())
                        })
                        .or_else(|| (!r.messages.is_empty()).then(|| r.messages.join("\n")))
                        .unwrap_or_default()
                };
                let (primary_id, primary_intent) = match kind {
                    IssueKind::KeptFiles => ("detail-review-kept", Intent::ReviewKeptFiles),
                    IssueKind::SubmoduleFailure => {
                        ("detail-switch-https", Intent::SwitchSubmodulesHttps)
                    }
                    _ => ("detail-retry-single", Intent::RetrySingle),
                };
                let mut status_block = div()
                    .flex()
                    .flex_col()
                    .gap(px(4.))
                    .child(
                        div()
                            .text_size(px(16.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(tone))
                            .child(kind.headline(l)),
                    )
                    .child(div().text_color(rgb(p.fg_2)).child(kind.reason(l)));
                if kind == IssueKind::KeptFiles
                    && let Some(kept) = &r.kept
                {
                    let summary = kept_summary(l, kept);
                    if !summary.is_empty() {
                        status_block = status_block.child(
                            div()
                                .text_size(px(13.))
                                .text_color(rgb(p.warn_fg))
                                .child(summary),
                        );
                    }
                }
                col = col.child(status_block);
                if !snippet.is_empty() {
                    col = col.child(log_box("detail-error-log", snippet, p));
                }
                col = col.child(
                    div()
                        .flex()
                        .flex_wrap()
                        .gap(px(8.))
                        .child(panel_intent_btn(
                            primary_id,
                            kind.single_action(l),
                            true,
                            idle,
                            primary_intent,
                            p,
                            cx,
                        ))
                        .child(panel_intent_btn(
                            "detail-folder",
                            l.text(Text::OpenFolder),
                            false,
                            true,
                            Intent::Folder,
                            p,
                            cx,
                        ))
                        .child(panel_intent_btn(
                            "detail-remote",
                            l.text(Text::Remote),
                            false,
                            true,
                            Intent::Remote,
                            p,
                            cx,
                        )),
                );
                if !r.commits.is_empty() {
                    col = col.child(self.render_commits_section(&id, &r.commits, p, cx));
                }
            } else if r.new_commits_count() > 0 {
                // State 1: New commits repo
                let count = r.new_commits_count();
                col = col
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(4.))
                            .child(
                                div()
                                    .text_size(px(16.))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .text_color(rgb(p.accent))
                                    .child(l.received_n_new_commits(count)),
                            )
                            .child(
                                div()
                                    .text_color(rgb(p.fg_2))
                                    .child(l.text(Text::MatchesRemote)),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_wrap()
                            .gap(px(8.))
                            .child(panel_intent_btn(
                                "detail-remote",
                                l.text(Text::Remote),
                                true,
                                true,
                                Intent::Remote,
                                p,
                                cx,
                            ))
                            .child(panel_intent_btn(
                                "detail-folder",
                                l.text(Text::OpenFolder),
                                false,
                                true,
                                Intent::Folder,
                                p,
                                cx,
                            ))
                            .child(panel_intent_btn(
                                "detail-sync",
                                l.text(Text::Sync),
                                false,
                                idle,
                                Intent::Single,
                                p,
                                cx,
                            )),
                    );
                if !r.commits.is_empty() {
                    col = col.child(self.render_commits_section(&id, &r.commits, p, cx));
                }
            } else {
                // State 2: Up-to-date repo
                col = col
                    .child(
                        div()
                            .text_size(px(16.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(p.fg))
                            .child(l.text(Text::NothingChanged)),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_wrap()
                            .gap(px(8.))
                            .child(panel_intent_btn(
                                "detail-sync",
                                l.text(Text::SyncThisRepository),
                                true,
                                idle,
                                Intent::Single,
                                p,
                                cx,
                            ))
                            .child(panel_intent_btn(
                                "detail-folder",
                                l.text(Text::OpenFolder),
                                false,
                                true,
                                Intent::Folder,
                                p,
                                cx,
                            ))
                            .child(panel_intent_btn(
                                "detail-remote",
                                l.text(Text::Remote),
                                false,
                                true,
                                Intent::Remote,
                                p,
                                cx,
                            )),
                    );
            }
        } else {
            // State 4: Never-synced repo
            col = col
                .child(
                    div()
                        .text_size(px(16.))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(rgb(p.fg))
                        .child(l.text(Text::NotSyncedYet)),
                )
                .child(
                    div()
                        .flex()
                        .flex_wrap()
                        .gap(px(8.))
                        .child(panel_intent_btn(
                            "detail-sync",
                            l.text(Text::SyncThisRepository),
                            true,
                            idle,
                            Intent::Single,
                            p,
                            cx,
                        ))
                        .child(panel_intent_btn(
                            "detail-folder",
                            l.text(Text::OpenFolder),
                            false,
                            true,
                            Intent::Folder,
                            p,
                            cx,
                        ))
                        .child(panel_intent_btn(
                            "detail-remote",
                            l.text(Text::Remote),
                            false,
                            true,
                            Intent::Remote,
                            p,
                            cx,
                        )),
                );
        }

        // Collapsible Git commands & Repository details (always present for single repo)
        if let Some(r) = result.as_ref() {
            col = col.child(self.render_ops_fold(r, p, cx));
        }
        col = col.child(self.render_info_fold(repo, result.as_ref(), p, cx));

        col
    }

    fn render_step_list(
        &self,
        active: Option<&crate::store::ActiveRepo>,
        mode: SyncMode,
        sync_all_branches: bool,
        has_gitmodules: bool,
        p: Palette,
    ) -> impl IntoElement {
        let l = self.locale;
        let mut list_el = div()
            .id("detail-step-list")
            .test_support()
            .flex()
            .flex_col();
        for step in ALL_STEPS {
            let skipped = step_skipped(step, mode, sync_all_branches, has_gitmodules);
            let done_dur = active.and_then(|a| {
                a.finished_steps
                    .iter()
                    .find(|(s, _)| *s == step)
                    .map(|(_, d)| *d)
            });
            let is_current = active.is_some_and(|a| a.step == step) && done_dur.is_none();

            let icon_el: AnyElement = if done_dur.is_some() {
                Icon::new(IconName::Check)
                    .xsmall()
                    .text_color(rgb(p.accent))
                    .into_any_element()
            } else if is_current {
                div()
                    .size(px(9.))
                    .rounded_full()
                    .bg(rgb(p.accent))
                    .border_1()
                    .border_color(rgb(p.accent))
                    .into_any_element()
            } else {
                div()
                    .size(px(9.))
                    .rounded_full()
                    .border_1()
                    .border_color(rgb(p.faint))
                    .into_any_element()
            };

            let label_color = if is_current {
                p.fg
            } else if done_dur.is_some() {
                p.fg_2
            } else {
                p.muted
            };
            let right_text = if skipped && done_dur.is_none() && !is_current {
                l.text(Text::Skipped).to_owned()
            } else if let Some(d) = done_dur {
                l.op_elapsed(d.as_secs_f32())
            } else if is_current {
                let secs = active.map_or(0, |a| a.step_started_at.elapsed().as_secs());
                l.step_elapsed_running(secs)
            } else {
                String::new()
            };

            list_el = list_el.child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(12.))
                    .py(px(7.))
                    .border_b_1()
                    .border_color(rgb(p.line))
                    .child(div().w(px(12.)).flex().justify_center().child(icon_el))
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .text_color(rgb(label_color))
                            .when(is_current, |d| d.font_weight(FontWeight::SEMIBOLD))
                            .child(l.sync_step(step)),
                    )
                    .child(
                        div()
                            .flex_shrink_0()
                            .text_size(px(13.))
                            .text_color(rgb(p.muted))
                            .child(right_text),
                    ),
            );
        }
        list_el
    }

    fn render_commits_section(
        &mut self,
        repo_id: &str,
        commits: &[String],
        p: Palette,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let many = commits.len() > 30;
        let query = if many {
            self.commit_search.read(cx).value().trim().to_lowercase()
        } else {
            String::new()
        };
        let hide_merges = many && self.commit_hide_merges;

        let filtered: Vec<String> = if many {
            commits
                .iter()
                .filter(|line| {
                    let (_, title, author) = split_commit_parts(line);
                    if hide_merges && title.starts_with("Merge ") {
                        return false;
                    }
                    if !query.is_empty() {
                        let hay_title = title.to_lowercase();
                        let hay_author = author.unwrap_or("").to_lowercase();
                        return hay_title.contains(&query) || hay_author.contains(&query);
                    }
                    true
                })
                .cloned()
                .collect()
        } else {
            commits.to_vec()
        };

        let mut sec = div()
            .id("detail-commits")
            .test_support()
            .flex()
            .flex_col()
            .gap(px(10.));

        if many {
            let toggle = div()
                .id("commit-hide-merges")
                .test_support()
                .role(Role::Button)
                .tab_stop(true)
                .h(px(36.))
                .px(px(12.))
                .rounded(px(6.))
                .flex_shrink_0()
                .flex()
                .items_center()
                .justify_center()
                .whitespace_nowrap()
                .cursor_pointer()
                .bg(rgb(if self.commit_hide_merges {
                    p.seg_on
                } else {
                    p.chip
                }))
                .text_color(rgb(if self.commit_hide_merges {
                    p.strong
                } else {
                    p.fg
                }))
                .when(p.is_high_contrast, |d| {
                    d.border_1().border_color(rgb(p.line_strong))
                })
                .hover(|s| s.bg(rgb(p.hover)))
                .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                .on_click(cx.listener(|s, _, _, cx| {
                    s.commit_hide_merges = !s.commit_hide_merges;
                    cx.notify();
                }))
                .on_key_down(cx.listener(|s, e: &KeyDownEvent, _, cx| {
                    if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                        cx.stop_propagation();
                        s.commit_hide_merges = !s.commit_hide_merges;
                        cx.notify();
                    }
                }))
                .child(l.text(Text::HideMerges));

            sec = sec.child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .h(px(36.))
                            .rounded(px(6.))
                            .bg(rgb(p.code))
                            .when(p.is_high_contrast, |d| {
                                d.border_1().border_color(rgb(p.line_strong))
                            })
                            .flex()
                            .items_center()
                            .child(
                                Input::new(&self.commit_search)
                                    .id("commit-search")
                                    .appearance(false)
                                    .bordered(false)
                                    .focus_bordered(true)
                                    .h(px(36.))
                                    .px(px(10.))
                                    .cleanable(true),
                            ),
                    )
                    .child(toggle),
            );

            // Reset virtualized ListState only when the backing list identity/filter changes.
            thread_local! {
                static LAST_COMMIT_KEY: RefCell<(String, String, bool, usize)> =
                    const { RefCell::new((String::new(), String::new(), false, 0)) };
            }
            let key = (repo_id.to_owned(), query, hide_merges, filtered.len());
            let changed = LAST_COMMIT_KEY.with(|last| {
                let mut guard = last.borrow_mut();
                if *guard != key {
                    *guard = key;
                    true
                } else {
                    false
                }
            });
            if changed || self.commit_list_state.item_count() != filtered.len() {
                self.commit_list_state.reset(filtered.len());
            }

            let rows = Rc::new(filtered);
            let list_view = list(self.commit_list_state.clone(), move |ix, _, _| {
                commit_row(ix, &rows[ix], p).into_any_element()
            })
            .with_sizing_behavior(ListSizingBehavior::Auto);

            sec = sec.child(
                div()
                    .id("commit-virtual-list")
                    .test_support()
                    .h(px(380.))
                    .w_full()
                    .child(list_view.size_full()),
            );
        } else {
            let mut rows = div().flex().flex_col();
            for (ix, line) in filtered.iter().enumerate() {
                rows = rows.child(commit_row(ix, line, p));
            }
            sec = sec.child(rows);
        }
        sec
    }

    fn render_ops_fold(&self, r: &RepoResult, p: Palette, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let open = self.panel_fold_ops;
        let total = r.operations.len();
        let failed = r
            .operations
            .iter()
            .filter(|op| op.outcome != "success" || op.exit_code != 0)
            .count();
        let summary = l.git_commands_summary(total, failed);
        let wide = self.panel_wide;

        let header = div()
            .id("fold-ops")
            .test_support()
            .role(Role::Button)
            .tab_stop(true)
            .w_full()
            .min_h(px(40.))
            .px(px(14.))
            .py(px(8.))
            .flex()
            .items_center()
            .gap(px(8.))
            .cursor_pointer()
            .hover(|s| s.bg(rgb(p.hover)))
            .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
            .on_click(cx.listener(|s, _, w, cx| s.toggle_panel_fold("ops", w, cx)))
            .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                    cx.stop_propagation();
                    s.toggle_panel_fold("ops", w, cx);
                }
            }))
            .child(
                Icon::new(if open {
                    IconName::ChevronDown
                } else {
                    IconName::ChevronRight
                })
                .xsmall()
                .text_color(rgb(p.muted)),
            )
            .child(
                div()
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(p.fg))
                    .child(l.text(Text::Timeline)),
            )
            .child(
                div()
                    .text_size(px(13.))
                    .text_color(rgb(if failed > 0 { p.bad_fg } else { p.muted }))
                    .child(summary),
            );

        let mut card = div()
            .rounded(px(6.))
            .bg(rgb(p.fold))
            .when(p.is_high_contrast, |d| {
                d.border_1().border_color(rgb(p.line_strong))
            })
            .overflow_hidden()
            .child(header);

        if open {
            let mut body = div()
                .px(px(14.))
                .pb(px(12.))
                .flex()
                .flex_col()
                .gap(px(10.))
                .border_t_1()
                .border_color(rgb(p.line));

            for (idx, ev) in r.lock_events.iter().enumerate() {
                let outcome = l.lock_outcome(ev.outcome);
                let line = match &ev.detail {
                    Some(d) => format!("{outcome}: {} ({d})", ev.path.display()),
                    None => format!("{outcome}: {}", ev.path.display()),
                };
                body = body.child(
                    div()
                        .pt(px(8.))
                        .font_family(MONO_FONT)
                        .text_size(px(12.5))
                        .text_color(rgb(p.warn_fg))
                        .child(SelectableText::new(("fold-lock", idx), line)),
                );
            }

            for (idx, op) in r.operations.iter().enumerate() {
                let ok = op.outcome == "success" && op.exit_code == 0;
                let secs = (op.elapsed_milliseconds / 1000.0) as f32;
                let right = if ok {
                    l.op_elapsed(secs)
                } else {
                    l.op_failed_elapsed(op.exit_code as i32, secs)
                };
                let mut entry = div().pt(px(8.)).flex().flex_col().gap(px(4.)).child(
                    div()
                        .flex()
                        .items_baseline()
                        .gap(px(10.))
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .font_family(MONO_FONT)
                                .text_size(px(12.5))
                                .text_color(rgb(p.fg))
                                .child(op.command.clone()),
                        )
                        .child(
                            div()
                                .flex_shrink_0()
                                .text_size(px(12.5))
                                .text_color(rgb(if ok { p.muted } else { p.bad_fg }))
                                .child(right),
                        ),
                );
                if !ok && !op.stderr.trim().is_empty() {
                    entry = entry.child(log_box(
                        ("fold-op-err", idx),
                        op.stderr.trim().to_owned(),
                        p,
                    ));
                } else if ok && wide && !op.stdout.trim().is_empty() {
                    entry = entry.child(log_box(
                        ("fold-op-out", idx),
                        op.stdout.trim().to_owned(),
                        p,
                    ));
                }
                body = body.child(entry);
            }

            if r.operations.is_empty() && r.lock_events.is_empty() {
                body = body.child(
                    div()
                        .pt(px(8.))
                        .text_size(px(13.))
                        .text_color(rgb(p.muted))
                        .child(l.text(Text::NoLogYet)),
                );
            }
            card = card.child(body);
        }
        card
    }

    fn render_info_fold(
        &self,
        repo: &Repository,
        result: Option<&RepoResult>,
        p: Palette,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let open = self.panel_fold_info;
        let branch = repo.branch.as_deref().unwrap_or("HEAD");
        let summary = match result {
            Some(r) => format!("{branch}, {}", format_clock(r.completed_at, l)),
            None => branch.to_owned(),
        };

        let header = div()
            .id("fold-info")
            .test_support()
            .role(Role::Button)
            .tab_stop(true)
            .w_full()
            .min_h(px(40.))
            .px(px(14.))
            .py(px(8.))
            .flex()
            .items_center()
            .gap(px(8.))
            .cursor_pointer()
            .hover(|s| s.bg(rgb(p.hover)))
            .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
            .on_click(cx.listener(|s, _, w, cx| s.toggle_panel_fold("info", w, cx)))
            .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                    cx.stop_propagation();
                    s.toggle_panel_fold("info", w, cx);
                }
            }))
            .child(
                Icon::new(if open {
                    IconName::ChevronDown
                } else {
                    IconName::ChevronRight
                })
                .xsmall()
                .text_color(rgb(p.muted)),
            )
            .child(
                div()
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(p.fg))
                    .child(l.text(Text::RepositoryDetails)),
            )
            .child(
                div()
                    .min_w_0()
                    .truncate()
                    .text_size(px(13.))
                    .text_color(rgb(p.muted))
                    .child(summary),
            );

        let mut card = div()
            .rounded(px(6.))
            .bg(rgb(p.fold))
            .when(p.is_high_contrast, |d| {
                d.border_1().border_color(rgb(p.line_strong))
            })
            .overflow_hidden()
            .child(header);

        if open {
            let row = |label: &'static str, value: String, mono: bool, val_id: &'static str| {
                div()
                    .flex()
                    .items_baseline()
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
                            .text_size(px(13.))
                            .text_color(rgb(p.fg_2))
                            .when(mono, |d| d.font_family(MONO_FONT).text_size(px(12.5)))
                            .child(SelectableText::new(val_id, value)),
                    )
            };
            let head_text = match repo.head.as_deref() {
                Some(h) => format!("{branch}, {h}"),
                None => branch.to_owned(),
            };
            let worktree_text = if let Some(kept) = result.and_then(|r| r.kept.as_ref()) {
                kept_summary(l, kept)
            } else {
                match repo.dirty {
                    Some(true) => l.text(Text::DirtyWorktree).to_owned(),
                    Some(false) => l.text(Text::CleanWorktree).to_owned(),
                    None => "—".to_owned(),
                }
            };
            let sync_text = match result {
                Some(r) => {
                    let secs = (r.elapsed_ms as f32) / 1000.0;
                    format!(
                        "{}, {}",
                        format_clock(r.completed_at, l),
                        l.op_elapsed(secs)
                    )
                }
                None => l.text(Text::NotRun).to_owned(),
            };
            let body = div()
                .px(px(14.))
                .py(px(10.))
                .border_t_1()
                .border_color(rgb(p.line))
                .flex()
                .flex_col()
                .gap(px(6.))
                .child(row(
                    l.text(Text::PathLabel),
                    repo.path.display().to_string(),
                    true,
                    "info-path",
                ))
                .child(row(
                    l.text(Text::BranchHead),
                    head_text,
                    false,
                    "info-branch",
                ))
                .child(row(
                    l.text(Text::RemoteUrlLabel),
                    repo.remote_url.clone().unwrap_or_else(|| "—".into()),
                    true,
                    "info-remote",
                ))
                .child(row(
                    l.text(Text::WorktreeLabel),
                    worktree_text,
                    false,
                    "info-worktree",
                ))
                .child(row(l.text(Text::LastSync), sync_text, false, "info-sync"));
            card = card.child(body);
        }
        card
    }

    /// State 7: Category summary panel.
    fn render_category_detail(
        &self,
        cat: &str,
        p: Palette,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let idle = !self.is_visual_busy();
        let paths = self.category_direct_repo_paths(cat);
        let count = paths.len();

        let mut updated_repos: Vec<(String, PathBuf, usize)> = Vec::new();
        let mut problem_names: Vec<String> = Vec::new();
        for path in &paths {
            let name = self
                .loaded
                .as_ref()
                .and_then(|d| {
                    let pid = libpath::identity(path);
                    d.inventory
                        .repos
                        .iter()
                        .find(|r| libpath::identity(&r.path) == pid)
                        .map(|r| r.name.clone())
                })
                .unwrap_or_else(|| {
                    path.file_name()
                        .map(|s| s.to_string_lossy().into_owned())
                        .unwrap_or_default()
                });
            if let Some(res) = self.result_for_path(path) {
                if classify_issue(res.diagnostic, res.kept.is_some()).is_some() {
                    problem_names.push(name.clone());
                }
                let n = res.new_commits_count();
                if n > 0 {
                    updated_repos.push((name, path.clone(), n));
                }
            }
        }
        updated_repos.sort_by(|a, b| {
            b.2.cmp(&a.2)
                .then_with(|| a.0.to_lowercase().cmp(&b.0.to_lowercase()))
        });

        let headline = if updated_repos.is_empty() {
            l.text(Text::NothingChanged).to_owned()
        } else {
            l.category_updated_headline(updated_repos.len())
        };
        let desc = if problem_names.is_empty() {
            String::new()
        } else {
            format!("{}: {}", l.text(Text::Warning), problem_names.join(", "))
        };

        let mut col = div()
            .id("category-detail")
            .test_support()
            .flex()
            .flex_col()
            .gap(px(16.))
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(4.))
                    .child(
                        div()
                            .text_size(px(16.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(if updated_repos.is_empty() {
                                p.fg
                            } else {
                                p.accent
                            }))
                            .child(headline),
                    )
                    .when(!desc.is_empty(), |d| {
                        d.child(div().text_color(rgb(p.fg_2)).child(desc))
                    }),
            )
            .child(
                div()
                    .flex()
                    .flex_wrap()
                    .gap(px(8.))
                    .child(panel_intent_btn(
                        "cat-sync",
                        l.sync_these_n(count),
                        true,
                        idle && count > 0,
                        Intent::SyncCategory,
                        p,
                        cx,
                    ))
                    .child(panel_intent_btn(
                        "cat-folder",
                        l.text(Text::OpenFolder),
                        false,
                        true,
                        Intent::OpenCategoryFolder,
                        p,
                        cx,
                    ))
                    .child(panel_intent_btn(
                        "cat-rename",
                        l.text(Text::RenameShort),
                        false,
                        idle && !cat.is_empty(),
                        Intent::RenameCategory,
                        p,
                        cx,
                    )),
            );

        if !updated_repos.is_empty() {
            let mut rows = div().flex().flex_col();
            for (i, (name, path, n)) in updated_repos.into_iter().take(8).enumerate() {
                let path_key = path.clone();
                rows = rows.child(
                    div()
                        .id(("cat-top-repo", i))
                        .role(Role::Button)
                        .tab_stop(true)
                        .flex()
                        .items_baseline()
                        .gap(px(12.))
                        .py(px(7.))
                        .border_b_1()
                        .border_color(rgb(p.line))
                        .cursor_pointer()
                        .hover(|s| s.bg(rgb(p.hover)))
                        .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                        .on_click(cx.listener(move |s, _, _, cx| {
                            s.select_single(path.clone(), cx);
                            s.map_selection = MapSelection::Repos;
                            cx.notify();
                        }))
                        .on_key_down(cx.listener(move |s, e: &KeyDownEvent, _, cx| {
                            if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                                cx.stop_propagation();
                                s.select_single(path_key.clone(), cx);
                                s.map_selection = MapSelection::Repos;
                                cx.notify();
                            }
                        }))
                        .child(div().flex_1().min_w_0().truncate().child(name))
                        .child(
                            div()
                                .flex_shrink_0()
                                .text_color(rgb(p.accent))
                                .child(format!("+{n}")),
                        ),
                );
            }
            col = col.child(rows);
        }
        col
    }

    /// State 8: Issue card summary panel.
    fn render_issue_detail(
        &self,
        kind: IssueKind,
        p: Palette,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let idle = !self.is_visual_busy();
        let paths = self.issue_repo_paths(kind);
        let count = paths.len();
        let tone = if kind.is_bad() { p.bad_fg } else { p.warn_fg };

        let mut entries: Vec<(String, String, PathBuf, String)> = Vec::new();
        for path in &paths {
            let pid = libpath::identity(path);
            let repo_meta = self.loaded.as_ref().and_then(|d| {
                d.inventory
                    .repos
                    .iter()
                    .find(|r| libpath::identity(&r.path) == pid)
            });
            let name = repo_meta.map(|r| r.name.clone()).unwrap_or_else(|| {
                path.file_name()
                    .map(|s| s.to_string_lossy().into_owned())
                    .unwrap_or_default()
            });
            let cat = repo_meta
                .map(|r| {
                    if r.category.is_empty() {
                        "/".to_owned()
                    } else {
                        r.category.clone()
                    }
                })
                .unwrap_or_default();
            let err_text = if kind == IssueKind::KeptFiles {
                self.result_for_path(path)
                    .and_then(|r| r.kept.as_ref())
                    .map(|k| {
                        k.files
                            .iter()
                            .take(10)
                            .cloned()
                            .collect::<Vec<_>>()
                            .join("\n")
                    })
                    .unwrap_or_default()
            } else {
                self.result_for_path(path)
                    .and_then(|r| {
                        r.error
                            .clone()
                            .or_else(|| (!r.messages.is_empty()).then(|| r.messages.join("\n")))
                    })
                    .unwrap_or_default()
            };
            entries.push((name, cat, path.clone(), err_text));
        }
        entries.sort_by_key(|a| a.0.to_lowercase());

        let all_same_err = entries
            .first()
            .is_some_and(|first| entries.iter().all(|e| e.3 == first.3));
        let log_text = if let Some(first) = entries.first() {
            if all_same_err || entries.len() == 1 {
                first.3.clone()
            } else if !first.3.is_empty() {
                format!("{}: {}", first.0, first.3)
            } else {
                String::new()
            }
        } else {
            String::new()
        };

        let (first_id, first_label, first_intent) = if kind == IssueKind::KeptFiles {
            (
                "issue-review-kept",
                l.text(Text::ReviewFiles).to_owned(),
                Intent::ReviewKeptFiles,
            )
        } else {
            ("issue-retry", l.try_n_again(count), Intent::RetryIssue)
        };

        let mut col = div()
            .id("issue-detail")
            .test_support()
            .flex()
            .flex_col()
            .gap(px(16.))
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
                            .child(kind.headline(l)),
                    )
                    .child(div().text_color(rgb(p.fg_2)).child(kind.reason(l))),
            );
        if !log_text.is_empty() {
            col = col.child(log_box("issue-error-log", log_text, p));
        }
        col = col.child(
            div()
                .flex()
                .flex_wrap()
                .gap(px(8.))
                .child(
                    panel_intent_btn(
                        first_id,
                        first_label,
                        true,
                        idle && count > 0,
                        first_intent,
                        p,
                        cx,
                    )
                    .test_support(),
                )
                .child(panel_intent_btn(
                    "issue-exclude",
                    l.text(Text::ExcludeFromSync),
                    false,
                    idle && count > 0,
                    Intent::ExcludeIssue,
                    p,
                    cx,
                ))
                .child(panel_intent_btn(
                    "issue-copy",
                    l.text(Text::CopyList),
                    false,
                    count > 0,
                    Intent::CopyIssueList,
                    p,
                    cx,
                )),
        );

        let mut rows = div().flex().flex_col();
        for (i, (name, cat, path, _)) in entries.into_iter().enumerate() {
            let path_key = path.clone();
            rows = rows.child(
                div()
                    .id(("issue-repo-row", i))
                    .role(Role::Button)
                    .tab_stop(true)
                    .flex()
                    .items_baseline()
                    .gap(px(12.))
                    .py(px(7.))
                    .border_b_1()
                    .border_color(rgb(p.line))
                    .cursor_pointer()
                    .hover(|s| s.bg(rgb(p.hover)))
                    .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                    .on_click(cx.listener(move |s, _, _, cx| {
                        s.select_single(path.clone(), cx);
                        s.map_selection = MapSelection::Repos;
                        cx.notify();
                    }))
                    .on_key_down(cx.listener(move |s, e: &KeyDownEvent, _, cx| {
                        if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                            cx.stop_propagation();
                            s.select_single(path_key.clone(), cx);
                            s.map_selection = MapSelection::Repos;
                            cx.notify();
                        }
                    }))
                    .child(div().flex_1().min_w_0().truncate().child(name))
                    .child(
                        div()
                            .flex_shrink_0()
                            .text_size(px(13.))
                            .text_color(rgb(p.muted))
                            .child(cat),
                    ),
            );
        }
        col.child(rows)
    }

    /// State 9: Multiple repositories selected.
    fn render_multi_detail(&self, p: Palette, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let idle = !self.is_visual_busy();
        let repos = self.selected_repos();
        let count = repos.len();

        let mut new_count = 0usize;
        let mut issue_count = 0usize;
        let mut same_count = 0usize;
        let mut never_synced = 0usize;
        let mut items: Vec<(String, PathBuf, String, u32)> = Vec::new();
        for r in &repos {
            let res = self.result_for_path(&r.path);
            let (status_label, status_color) = if let Some(res) = res {
                if let Some(kind) = classify_issue(res.diagnostic, res.kept.is_some()) {
                    issue_count += 1;
                    (
                        kind.title(l).to_owned(),
                        if kind.is_bad() { p.bad_fg } else { p.warn_fg },
                    )
                } else {
                    let n = res.new_commits_count();
                    if n > 0 {
                        new_count += 1;
                        (format!("+{n}"), p.accent)
                    } else {
                        same_count += 1;
                        (l.text(Text::Clean).to_owned(), p.muted)
                    }
                }
            } else {
                never_synced += 1;
                (l.text(Text::NotRun).to_owned(), p.muted)
            };
            items.push((r.name.clone(), r.path.clone(), status_label, status_color));
        }

        let mut rows = div().flex().flex_col();
        for (i, (name, path, status, color)) in items.into_iter().enumerate() {
            let path_key = path.clone();
            rows = rows.child(
                div()
                    .id(("multi-repo-row", i))
                    .role(Role::Button)
                    .tab_stop(true)
                    .flex()
                    .items_baseline()
                    .gap(px(12.))
                    .py(px(7.))
                    .border_b_1()
                    .border_color(rgb(p.line))
                    .cursor_pointer()
                    .hover(|s| s.bg(rgb(p.hover)))
                    .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                    .on_click(cx.listener(move |s, _, _, cx| {
                        s.select_single(path.clone(), cx);
                        s.map_selection = MapSelection::Repos;
                        cx.notify();
                    }))
                    .on_key_down(cx.listener(move |s, e: &KeyDownEvent, _, cx| {
                        if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                            cx.stop_propagation();
                            s.select_single(path_key.clone(), cx);
                            s.map_selection = MapSelection::Repos;
                            cx.notify();
                        }
                    }))
                    .child(div().flex_1().min_w_0().truncate().child(name))
                    .child(
                        div()
                            .flex_shrink_0()
                            .text_size(px(13.))
                            .text_color(rgb(color))
                            .child(status),
                    ),
            );
        }

        div()
            .id("multi-selection-view")
            .test_support()
            .flex()
            .flex_col()
            .gap(px(16.))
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
                            .child(l.multi_selection_headline(new_count, issue_count)),
                    )
                    .when(
                        (same_count > 0 || never_synced > 0) && (new_count > 0 || issue_count > 0),
                        |d| {
                            d.child(
                                div()
                                    .text_color(rgb(p.fg_2))
                                    .child(l.multi_selection_remainder(same_count, never_synced)),
                            )
                        },
                    ),
            )
            .child(
                div()
                    .flex()
                    .flex_wrap()
                    .gap(px(8.))
                    .child(panel_intent_btn(
                        "multi-sync",
                        l.sync_n_repos(count),
                        true,
                        idle,
                        Intent::SyncSelection,
                        p,
                        cx,
                    ))
                    .child(panel_intent_btn(
                        "multi-move",
                        l.text(Text::MoveCategoryTitle),
                        false,
                        idle,
                        Intent::MoveSelection,
                        p,
                        cx,
                    ))
                    .child(panel_intent_btn(
                        "multi-exclude",
                        l.text(Text::ExcludeFromSync),
                        false,
                        idle,
                        Intent::ExcludeSelection,
                        p,
                        cx,
                    )),
            )
            .child(rows)
            .child(
                div()
                    .flex()
                    .flex_wrap()
                    .gap(px(8.))
                    .child(panel_intent_btn(
                        "multi-remove",
                        l.text(Text::RemoveToArchive),
                        false,
                        idle,
                        Intent::RemoveSelection,
                        p,
                        cx,
                    ))
                    .child(
                        panel_btn("multi-clear", l.text(Text::ClearSelection), false, true, p)
                            .on_click(cx.listener(|s, _, _, cx| {
                                s.clear_selection(cx);
                                s.map_selection = MapSelection::None;
                                cx.notify();
                            }))
                            .on_key_down(cx.listener(|s, e: &KeyDownEvent, _, cx| {
                                if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                                    cx.stop_propagation();
                                    s.clear_selection(cx);
                                    s.map_selection = MapSelection::None;
                                    cx.notify();
                                }
                            })),
                    ),
            )
    }

    /// State 10: Nothing selected — Last sync summary + recent 5 reports.
    fn render_last_sync_detail(&self, p: Palette, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let mut updated_repos = 0usize;
        let mut total_commits = 0usize;
        let mut issues = 0usize;
        let mut clean = 0usize;
        if let Some(d) = &self.loaded {
            let mut by_id = BTreeMap::new();
            for r in &d.history {
                by_id.insert(libpath::identity(&r.repo.path), r);
            }
            for repo in &d.inventory.repos {
                if let Some(r) = by_id.get(&libpath::identity(&repo.path)) {
                    if classify_issue(r.diagnostic, r.kept.is_some()).is_some() {
                        issues += 1;
                    } else if r.new_commits_count() > 0 {
                        updated_repos += 1;
                        total_commits += r.new_commits_count();
                    } else {
                        clean += 1;
                    }
                }
            }
        }
        let has_reports = self.loaded.as_ref().is_some_and(|d| !d.reports.is_empty());
        let latest_report = self
            .loaded
            .as_ref()
            .and_then(|d| d.reports.first().cloned());

        let headline = if total_commits > 0 {
            l.last_sync_headline(updated_repos, total_commits)
        } else if issues == 0 && clean == 0 {
            l.text(Text::NeverRun).to_owned()
        } else {
            l.text(Text::NothingChanged).to_owned()
        };
        let desc = l.last_sync_summary_sub(issues, clean);

        let mut col = div()
            .id("summary-view")
            .test_support()
            .flex()
            .flex_col()
            .gap(px(16.))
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
                            .child(headline),
                    )
                    .when(!desc.is_empty(), |d| {
                        d.child(div().text_color(rgb(p.fg_2)).child(desc))
                    }),
            )
            .child(
                div()
                    .flex()
                    .flex_wrap()
                    .gap(px(8.))
                    .child(panel_intent_btn(
                        "summary-all-reports",
                        l.text(Text::ViewAllHistory),
                        false,
                        has_reports,
                        Intent::Reports,
                        p,
                        cx,
                    ))
                    .child(
                        panel_btn(
                            "summary-open-latest",
                            l.text(Text::OpenReport),
                            false,
                            latest_report.is_some(),
                            p,
                        )
                        .when_some(latest_report, |d, path| {
                            let path_key = path.clone();
                            d.on_click(cx.listener(move |_, _, _, cx| {
                                cx.open_with_system(&path);
                            }))
                            .on_key_down(cx.listener(
                                move |_, e: &KeyDownEvent, _, cx| {
                                    if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                                        cx.stop_propagation();
                                        cx.open_with_system(&path_key);
                                    }
                                },
                            ))
                        }),
                    ),
            );

        if !self.recent_reports.is_empty() {
            let mut rows = div().flex().flex_col();
            for (i, rep) in self.recent_reports.iter().take(5).enumerate() {
                let path = rep.path.clone();
                let when = rep
                    .completed_at
                    .or(rep.started_at)
                    .map(|dt| format_clock(dt, l))
                    .unwrap_or_else(|| rep.label.clone());
                let stat = l.report_summary_meta(rep.commits, rep.issues);
                let path_key = path.clone();
                rows = rows.child(
                    div()
                        .id(("recent-report-row", i))
                        .role(Role::Button)
                        .tab_stop(true)
                        .flex()
                        .items_baseline()
                        .gap(px(12.))
                        .py(px(7.))
                        .border_b_1()
                        .border_color(rgb(p.line))
                        .cursor_pointer()
                        .hover(|s| s.bg(rgb(p.hover)))
                        .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                        .on_click(cx.listener(move |_, _, _, cx| {
                            cx.open_with_system(&path);
                        }))
                        .on_key_down(cx.listener(move |_, e: &KeyDownEvent, _, cx| {
                            if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                                cx.stop_propagation();
                                cx.open_with_system(&path_key);
                            }
                        }))
                        .child(div().flex_1().min_w_0().truncate().child(when))
                        .child(
                            div()
                                .flex_shrink_0()
                                .text_size(px(13.))
                                .text_color(rgb(p.fg_2))
                                .child(stat),
                        ),
                );
            }
            col = col.child(rows);
        }
        col
    }

    /// Left-hand E-plan list for `Filter::Excluded`.
    pub(crate) fn render_excluded_list(
        &mut self,
        _w: &mut Window,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let dark = cx.theme().is_dark();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let p = self.detail_palette(cx);
        let busy = self.is_visual_busy();

        let table_rows = self.table.read(cx).delegate().rows.clone();
        let total = table_rows.len();
        let selected_ids: BTreeSet<String> = self
            .selected_paths
            .iter()
            .map(|path| libpath::identity(path))
            .collect();
        let url_count = table_rows
            .iter()
            .filter(|r| {
                selected_ids.contains(&libpath::identity(&r.repo.path))
                    && r.repo.remote_url.is_some()
            })
            .count();

        let header = div()
            .flex()
            .flex_wrap()
            .items_center()
            .justify_between()
            .gap(px(12.))
            .child(
                div()
                    .text_size(px(16.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(p.fg))
                    .child(
                        l.excluded_from_sync_n(
                            self.loaded
                                .as_ref()
                                .map_or(0, |d| d.inventory.excluded_repos.len()),
                        ),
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

        let body = if total == 0 {
            let has_search = !self.search.read(cx).value().is_empty();
            div()
                .w_full()
                .py(px(56.))
                .flex()
                .flex_col()
                .items_center()
                .justify_center()
                .gap(px(12.))
                .child(div().text_color(rgb(p.muted)).child(l.text(if has_search {
                    Text::EmptyFiltered
                } else {
                    Text::EmptyExcluded
                })))
                .when(has_search, |d| {
                    d.child(
                        div()
                            .id("reset-filters")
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
                                s.search.update(cx, |i, cx| i.set_value("", w, cx));
                                s.refresh_rows(cx);
                            }))
                            .child(l.text(Text::ClearSearch)),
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

            for (row_ix, row) in table_rows.iter().enumerate() {
                let pid = libpath::identity(&row.repo.path);
                let is_sel = selected_ids.contains(&pid);
                let hover_bg = if is_sel {
                    theme::tile_hover(p.label_on, dark, high)
                } else {
                    p.hover
                };
                let cat_label = if row.repo.category.is_empty() {
                    "/".to_owned()
                } else {
                    row.repo.category.clone()
                };
                let menu_view = view.clone();
                let target = crate::table::RepoMenuTarget {
                    path: row.repo.path.clone(),
                    is_excluded: true,
                    has_remote: row.repo.remote_url.is_some(),
                    has_result: false,
                    status: row.status,
                    selected_ids: selected_ids.clone(),
                    retry_count: 0,
                    url_count,
                };
                let row_el = div()
                    .id(("excluded-row", row_ix))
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
                    .when(row_ix > 0 && !is_sel, |d| {
                        d.border_t_1().border_color(rgb(p.line))
                    })
                    .when(is_sel, |d| d.bg(rgb(p.label_on)))
                    .when(is_sel && high, |d| d.border_1().border_color(rgb(p.strong)))
                    .cursor_pointer()
                    .hover(move |s| s.bg(rgb(hover_bg)))
                    .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                    .on_click(cx.listener(move |s, event: &gpui_kit::ClickEvent, _, cx| {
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
                                    .child(row.repo.path.display().to_string()),
                            ),
                    )
                    .child(
                        div()
                            .flex_shrink_0()
                            .text_size(px(12.5))
                            .text_color(rgb(p.muted))
                            .child(row.message.clone()),
                    )
                    .context_menu(move |menu, _, _| {
                        crate::table::repo_context_menu(
                            menu,
                            menu_view.clone(),
                            l,
                            high,
                            busy,
                            &target,
                        )
                    });
                card = card.child(row_el);
            }
            card.into_any_element()
        };

        div()
            .id("excluded-list-root")
            .test_support()
            .size_full()
            .min_w_0()
            .min_h_0()
            .child(
                div()
                    .id("excluded-list-scroll")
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

    /// Right-hand E-plan detail panel for `Filter::Excluded`.
    pub(crate) fn render_excluded_panel(
        &mut self,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let p = self.detail_palette(cx);
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let panel_w = GridLayout::panel_width(w.viewport_size().width.as_f32(), self.panel_wide);
        let idle = !self.is_visual_busy();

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

        let body: AnyElement =
            if let Some(repo) = self.selected_repo() {
                let parent_note = self.excluded_rule_for(&repo.path).and_then(|rule| {
                    let root = self.loaded.as_ref().map(|d| &d.inventory.root)?;
                    (libpath::identity(&root.join(&rule)) != libpath::identity(&repo.path))
                        .then(|| l.excluded_parent_rule(&rule))
                });
                let category = if repo.category.is_empty() {
                    "/".to_owned()
                } else {
                    repo.category.clone()
                };
                div()
                    .id("overview-excluded-card")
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
                                            .child(repo.name.clone()),
                                    )
                                    .child(
                                        div()
                                            .text_size(px(14.))
                                            .text_color(rgb(p.muted))
                                            .child(category),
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
                                    .child(parent_note.unwrap_or_else(|| {
                                        l.text(Text::ExcludedPreservedNote).into()
                                    })),
                            )
                            .child(
                                div()
                                    .text_size(px(14.))
                                    .text_color(rgb(p.fg_2))
                                    .child(l.text(Text::ExcludedDetailDesc)),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_wrap()
                            .gap(px(8.))
                            .child(panel_intent_btn(
                                "overview-include",
                                l.text(Text::IncludeInSync),
                                true,
                                idle,
                                Intent::IncludeSelection,
                                p,
                                cx,
                            ))
                            .child(panel_intent_btn(
                                "excluded-open-folder",
                                l.text(Text::OpenFolder),
                                false,
                                true,
                                Intent::Folder,
                                p,
                                cx,
                            )),
                    )
                    .child(
                        div()
                            .font_family(MONO_FONT)
                            .text_size(px(12.5))
                            .text_color(rgb(p.muted))
                            .py(px(7.))
                            .border_b_1()
                            .border_color(rgb(p.line))
                            .child(SelectableText::new(
                                "excluded-path",
                                repo.path.display().to_string(),
                            )),
                    )
                    .into_any_element()
            } else {
                let count = self
                    .loaded
                    .as_ref()
                    .map_or(0, |d| d.inventory.excluded_repos.len());
                div()
                    .id("excluded-empty-detail")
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
                                    .text_size(px(24.))
                                    .line_height(px(30.))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .text_color(rgb(p.fg))
                                    .child(l.text(Text::Excluded)),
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
                                    .child(l.excluded_from_sync_n(count)),
                            )
                            .child(
                                div()
                                    .text_size(px(14.))
                                    .text_color(rgb(p.fg_2))
                                    .child(l.text(Text::SelectRepositoryPrompt)),
                            ),
                    )
                    .into_any_element()
            };

        div()
            .id("excluded-detail-panel")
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
                    .id("excluded-detail-scroll")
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn commit_parts_parser_extracts_hash_title_and_author() {
        assert_eq!(
            split_commit_parts("a1b2c3d Fix sync retry (Maru)"),
            (Some("a1b2c3d"), "Fix sync retry", Some("Maru"))
        );
        assert_eq!(
            split_commit_parts("not-a-hash plain note"),
            (None, "not-a-hash plain note", None)
        );
    }
}
