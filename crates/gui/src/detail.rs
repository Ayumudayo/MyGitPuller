use crate::{
    AppStore, Filter, Intent, LogFilter, MONO_FONT,
    table::{LiveState, status_icon},
    theme::palette,
};
use chrono::Utc;
use gpui_kit::assets::IconName;
use gpui_kit::base::{SelectableText, TestSupportExt};
use gpui_kit::component::{
    ActiveTheme, Disableable, Icon, Sizable,
    button::{Button, ButtonVariants as _},
    spinner::Spinner,
};
use gpui_kit::{AnyElement, Context, FontWeight, IntoElement, Styled, div, prelude::*, px, rgb};
use mygitpuller_core::{
    inventory::Repository,
    redact::browser_url,
    sync::{Diagnostic, RepoResult},
};
use mygitpuller_i18n::Text;

fn chip(bg: u32, fg: u32, label: impl Into<gpui_kit::SharedString>) -> gpui_kit::Div {
    div()
        .flex()
        .items_center()
        .gap_1()
        .px(px(7.))
        .py(px(1.))
        .rounded_md()
        .text_xs()
        .bg(rgb(bg))
        .text_color(rgb(fg))
        .child(label.into())
}

fn format_duration(ms: u64) -> String {
    if ms >= 1_000 {
        format!("{:.1}s", ms as f64 / 1000.)
    } else {
        format!("{ms} ms")
    }
}

impl AppStore {
    fn palette(&self, cx: &Context<Self>) -> crate::theme::Palette {
        let high = crate::theme::high_contrast(self.settings.theme.as_deref());
        palette(cx.theme().is_dark(), high)
    }

    pub(crate) fn render_detail_content(&self, cx: &Context<Self>) -> AnyElement {
        if self.filter == Filter::Archive {
            return self.render_archive_detail(cx);
        }
        if self.selected_paths.len() > 1 {
            return self.render_multi_selection(cx).into_any_element();
        }
        let Some(repo) = self.selected_repo() else {
            return self.render_library_summary(cx).into_any_element();
        };
        let result = self.selected_result();
        match self.tab {
            0 => self.render_overview(repo, result, cx).into_any_element(),
            1 => self.render_logs(result, cx).into_any_element(),
            _ => self.render_timeline(repo, result, cx).into_any_element(),
        }
    }

    fn render_multi_selection(&self, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let p = self.palette(cx);
        let idle = !self.is_visual_busy();
        let repos = self.selected_repos();
        let count = repos.len();
        let url_count = repos.iter().filter(|r| r.remote_url.is_some()).count();
        let retry_count = self
            .loaded
            .as_ref()
            .map(|d| {
                let ids: std::collections::BTreeSet<String> = repos
                    .iter()
                    .map(|r| mygitpuller_core::path::identity(&r.path))
                    .collect();
                d.history
                    .iter()
                    .filter(|h| {
                        ids.contains(&mygitpuller_core::path::identity(&h.repo.path))
                            && h.diagnostic.retryable()
                    })
                    .count()
            })
            .unwrap_or(0);

        let mut names = div().flex().flex_wrap().gap_1();
        for repo in repos.iter().take(18) {
            names = names.child(chip(
                p.neutral_badge().0,
                p.neutral_badge().1,
                repo.name.clone(),
            ));
        }
        if count > 18 {
            names = names.child(chip(
                p.neutral_badge().0,
                p.neutral_badge().1,
                format!("+{}", count - 18),
            ));
        }

        let all_excluded =
            !repos.is_empty() && repos.iter().all(|r| self.is_repo_excluded(&r.path));
        let mut actions = div().flex().flex_wrap().gap_2();
        if all_excluded {
            actions = actions
                .child(
                    Button::new("multi-include")
                        .compact()
                        .primary()
                        .icon(Icon::new(IconName::ArchiveRestore))
                        .label(l.include_selected(count))
                        .disabled(!idle)
                        .on_click(
                            cx.listener(|s, _, w, cx| s.act(Intent::IncludeSelection, w, cx)),
                        ),
                )
                .child(
                    Button::new("multi-copy-paths")
                        .compact()
                        .ghost()
                        .icon(Icon::new(IconName::Copy))
                        .label(l.copy_paths_count(count))
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::CopyPath, w, cx))),
                )
                .child(
                    Button::new("multi-copy-urls")
                        .compact()
                        .ghost()
                        .icon(Icon::new(IconName::Copy))
                        .label(l.copy_urls_count(url_count.max(1)))
                        .disabled(url_count == 0)
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::CopyRemoteUrl, w, cx))),
                )
                .child(
                    Button::new("multi-clear")
                        .compact()
                        .ghost()
                        .label(l.text(Text::ClearSelection))
                        .on_click(cx.listener(|s, _, _, cx| s.clear_selection(cx))),
                );
        } else {
            actions = actions
                .child(
                    Button::new("multi-sync")
                        .compact()
                        .primary()
                        .icon(Icon::new(IconName::Play))
                        .label(l.sync_selected(count))
                        .disabled(!idle)
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::SyncSelection, w, cx))),
                )
                .child(
                    Button::new("multi-preview")
                        .compact()
                        .secondary()
                        .icon(Icon::new(IconName::Eye))
                        .label(l.preview_selected(count))
                        .disabled(!idle)
                        .on_click(
                            cx.listener(|s, _, w, cx| s.act(Intent::PreviewSelection, w, cx)),
                        ),
                );
            if retry_count > 0 {
                actions = actions.child(
                    Button::new("multi-retry")
                        .compact()
                        .secondary()
                        .icon(Icon::new(IconName::RotateCcw))
                        .label(l.retry_selected_subset(retry_count))
                        .disabled(!idle)
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::RetrySelection, w, cx))),
                );
            }
            actions = actions
                .child(
                    Button::new("multi-move")
                        .compact()
                        .ghost()
                        .icon(Icon::new(IconName::Folder))
                        .label(l.move_selected(count))
                        .disabled(!idle)
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::MoveSelection, w, cx))),
                )
                .child(
                    Button::new("multi-exclude")
                        .compact()
                        .ghost()
                        .icon(Icon::new(IconName::EyeOff))
                        .label(l.exclude_selected(count))
                        .disabled(!idle)
                        .on_click(
                            cx.listener(|s, _, w, cx| s.act(Intent::ExcludeSelection, w, cx)),
                        ),
                )
                .child(
                    Button::new("multi-copy-paths")
                        .compact()
                        .ghost()
                        .icon(Icon::new(IconName::Copy))
                        .label(l.copy_paths_count(count))
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::CopyPath, w, cx))),
                )
                .child(
                    Button::new("multi-copy-urls")
                        .compact()
                        .ghost()
                        .icon(Icon::new(IconName::Copy))
                        .label(l.copy_urls_count(url_count.max(1)))
                        .disabled(url_count == 0)
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::CopyRemoteUrl, w, cx))),
                )
                .child(
                    Button::new("multi-remove")
                        .compact()
                        .danger()
                        .icon(Icon::new(IconName::Trash))
                        .label(l.remove_selected(count))
                        .disabled(!idle)
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::RemoveSelection, w, cx))),
                )
                .child(
                    Button::new("multi-clear")
                        .compact()
                        .ghost()
                        .label(l.text(Text::ClearSelection))
                        .on_click(cx.listener(|s, _, _, cx| s.clear_selection(cx))),
                );
        }

        div()
            .id("multi-selection-view")
            .test_support()
            .flex()
            .flex_col()
            .gap_2()
            .child(
                div().flex().items_center().gap_2().child(
                    div()
                        .text_sm()
                        .font_weight(FontWeight::SEMIBOLD)
                        .child(l.selected_count(count)),
                ),
            )
            .child(actions)
            .child(
                div()
                    .p_2()
                    .rounded_md()
                    .border_1()
                    .border_color(cx.theme().border)
                    .bg(rgb(p.head_bg))
                    .child(names),
            )
    }

    fn render_library_summary(&self, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let p = self.palette(cx);
        let c = self.filter_counts;
        let idle = !self.is_visual_busy();
        let has_reports = self.loaded.as_ref().is_some_and(|d| !d.reports.is_empty());

        struct Kpi {
            idx: usize,
            filter: Filter,
            key: Text,
            count: usize,
            colors: (u32, u32),
        }
        let mut kpis = vec![
            Kpi {
                idx: 0,
                filter: Filter::All,
                key: Text::All,
                count: c[0],
                colors: p.neutral_badge(),
            },
            Kpi {
                idx: 1,
                filter: Filter::Failed,
                key: Text::Failed,
                count: c[1],
                colors: if c[1] > 0 {
                    p.badges[3]
                } else {
                    p.neutral_badge()
                },
            },
            Kpi {
                idx: 2,
                filter: Filter::Warning,
                key: Text::Warning,
                count: c[2],
                colors: if c[2] > 0 {
                    p.badges[2]
                } else {
                    p.neutral_badge()
                },
            },
            Kpi {
                idx: 3,
                filter: Filter::Updated,
                key: Text::Updated,
                count: c[4],
                colors: if c[4] > 0 {
                    p.badges[1]
                } else {
                    p.neutral_badge()
                },
            },
            Kpi {
                idx: 4,
                filter: Filter::Clean,
                key: Text::Clean,
                count: c[5],
                colors: if c[5] > 0 {
                    p.badges[0]
                } else {
                    p.neutral_badge()
                },
            },
        ];
        if c[6] > 0 {
            kpis.push(Kpi {
                idx: 5,
                filter: Filter::Excluded,
                key: Text::Excluded,
                count: c[6],
                colors: p.neutral_badge(),
            });
        }

        let mut cards = div().flex().flex_wrap().gap_2();
        for Kpi {
            idx,
            filter,
            key,
            count,
            colors: (bg, fg),
        } in kpis
        {
            let active = self.filter == filter;
            cards = cards.child(
                div()
                    .id(("summary-kpi", idx))
                    .test_support()
                    .min_w(px(108.))
                    .px_3()
                    .py_2()
                    .rounded_md()
                    .border_1()
                    .border_color(if active {
                        cx.theme().primary
                    } else {
                        cx.theme().border
                    })
                    .bg(rgb(p.head_bg))
                    .cursor_pointer()
                    .hover(|s| s.bg(rgb(p.row_hover)))
                    .flex()
                    .flex_col()
                    .gap_1()
                    .on_click(cx.listener(move |s, _, _, cx| {
                        s.filter = filter;
                        s.refresh_rows(cx);
                    }))
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .justify_between()
                            .gap_2()
                            .child(
                                div()
                                    .text_xs()
                                    .text_color(cx.theme().muted_foreground)
                                    .child(l.text(key)),
                            )
                            .child(chip(bg, fg, count.to_string())),
                    ),
            );
        }

        let last_run = self
            .last_run_summary
            .clone()
            .or_else(|| self.history_summary())
            .unwrap_or_else(|| l.text(Text::NeverRun).into());

        let mut info = div()
            .flex()
            .flex_wrap()
            .items_center()
            .justify_between()
            .gap_2()
            .px_3()
            .py_2()
            .rounded_md()
            .border_1()
            .border_color(cx.theme().border)
            .bg(rgb(p.head_bg))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap_2()
                    .min_w_0()
                    .child(Icon::new(IconName::Info).small())
                    .child(div().text_sm().truncate().child(last_run)),
            );

        if has_reports && idle {
            info = info.child(
                Button::new("summary-open-reports")
                    .compact()
                    .ghost()
                    .icon(Icon::new(IconName::FileText))
                    .label(l.text(Text::Reports))
                    .on_click(cx.listener(|s, _, w, cx| s.act(Intent::Reports, w, cx))),
            );
        }

        div()
            .id("summary-view")
            .flex()
            .flex_col()
            .gap_2()
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .gap_2()
                    .child(
                        div()
                            .text_sm()
                            .font_weight(FontWeight::SEMIBOLD)
                            .child(l.text(Text::LibrarySummary)),
                    )
                    .when(!self.notices.is_empty(), |row| {
                        row.child(chip(
                            p.badges[2].0,
                            p.badges[2].1,
                            format!("{} {}", l.text(Text::Notifications), self.notices.len()),
                        ))
                    }),
            )
            .child(cards)
            .child(info)
            .child(
                div()
                    .text_xs()
                    .text_color(cx.theme().muted_foreground)
                    .child(l.text(Text::SelectRepositoryPrompt)),
            )
    }

    fn render_overview(
        &self,
        repo: &Repository,
        result: Option<&RepoResult>,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let p = self.palette(cx);
        let live = self.progress.live_state(&repo.path);
        let mut root = div()
            .id("overview-view")
            .test_support()
            .flex()
            .flex_col()
            .gap_2();

        if let Some(state) = live {
            let (bg, fg) = match state {
                LiveState::Running(_) => p.active_badge(),
                LiveState::Queued => p.neutral_badge(),
            };
            let step = match state {
                LiveState::Running(s) => l.sync_step(s),
                LiveState::Queued => l.sync_step(mygitpuller_core::sync::SyncStep::Queued),
            };
            root = root.child(
                div()
                    .flex()
                    .items_center()
                    .gap_2()
                    .px_3()
                    .py_2()
                    .rounded_md()
                    .bg(rgb(bg))
                    .text_color(rgb(fg))
                    .child(Spinner::new().small())
                    .child(
                        div()
                            .text_sm()
                            .font_weight(FontWeight::SEMIBOLD)
                            .child(l.text(Text::SyncingNow)),
                    )
                    .child(div().text_sm().child(format!("· {step}"))),
            );
        }

        // Diagnostic or Excluded callout card
        if self.is_repo_excluded(&repo.path) {
            let (bg, fg) = p.neutral_badge();
            let idle = !self.is_visual_busy();
            let parent_note = self.excluded_rule_for(&repo.path).and_then(|rule| {
                let root = self.loaded.as_ref().map(|d| &d.inventory.root)?;
                (mygitpuller_core::path::identity(&root.join(&rule))
                    != mygitpuller_core::path::identity(&repo.path))
                .then(|| l.excluded_parent_rule(&rule))
            });
            let card = div()
                .id("overview-excluded-card")
                .test_support()
                .flex()
                .flex_col()
                .gap_2()
                .px_3()
                .py_2()
                .rounded_md()
                .border_1()
                .border_color(cx.theme().border)
                .bg(rgb(p.head_bg))
                .child(
                    div()
                        .flex()
                        .flex_wrap()
                        .items_center()
                        .justify_between()
                        .gap_2()
                        .child(
                            div()
                                .flex()
                                .items_center()
                                .gap_2()
                                .child(
                                    div()
                                        .flex()
                                        .items_center()
                                        .gap_1()
                                        .px_2()
                                        .py(px(2.))
                                        .rounded_md()
                                        .text_xs()
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .bg(rgb(bg))
                                        .text_color(rgb(fg))
                                        .child(Icon::new(IconName::EyeOff).xsmall())
                                        .child(l.text(Text::ExcludedStatus)),
                                )
                                .when_some(parent_note, |row, note| {
                                    row.child(
                                        div()
                                            .text_xs()
                                            .text_color(cx.theme().muted_foreground)
                                            .child(note),
                                    )
                                }),
                        )
                        .child(
                            Button::new("overview-include")
                                .compact()
                                .secondary()
                                .icon(Icon::new(IconName::ArchiveRestore))
                                .label(l.text(Text::IncludeInSync))
                                .disabled(!idle)
                                .on_click(cx.listener(|s, _, w, cx| {
                                    s.act(Intent::IncludeSelection, w, cx)
                                })),
                        ),
                )
                .child(
                    div()
                        .text_xs()
                        .text_color(cx.theme().muted_foreground)
                        .child(l.text(Text::ExcludedDetailDesc)),
                );
            root = root.child(card);
        } else if let Some(r) = result {
            let msg = l.diagnostic(r.diagnostic);
            let (bg, fg) = p.badge(r.diagnostic);
            let when = l.relative_age((Utc::now() - r.completed_at).num_seconds());
            let mut card = div()
                .flex()
                .flex_col()
                .gap_2()
                .px_3()
                .py_2()
                .rounded_md()
                .border_1()
                .border_color(cx.theme().border)
                .bg(rgb(p.head_bg))
                .child(
                    div()
                        .flex()
                        .flex_wrap()
                        .items_center()
                        .justify_between()
                        .gap_2()
                        .child(
                            div()
                                .flex()
                                .items_center()
                                .gap_2()
                                .child(
                                    div()
                                        .flex()
                                        .items_center()
                                        .gap_1()
                                        .px_2()
                                        .py(px(2.))
                                        .rounded_md()
                                        .text_xs()
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .bg(rgb(bg))
                                        .text_color(rgb(fg))
                                        .child(Icon::new(status_icon(true, r.diagnostic)).xsmall())
                                        .child(msg.title),
                                )
                                .child(div().text_sm().child(msg.description)),
                        )
                        .child(
                            div()
                                .flex()
                                .items_center()
                                .gap_2()
                                .text_xs()
                                .text_color(cx.theme().muted_foreground)
                                .when(r.new_commits_count() > 0, |row| {
                                    row.child(chip(
                                        p.badges[1].0,
                                        p.badges[1].1,
                                        format!(
                                            "+{} {}",
                                            r.new_commits_count(),
                                            l.text(Text::CommitsFilter)
                                        ),
                                    ))
                                })
                                .when(r.elapsed_ms > 0, |row| {
                                    row.child(format_duration(r.elapsed_ms))
                                })
                                .child(when),
                        ),
                );

            if !msg.action.is_empty() || r.error.is_some() {
                let mut action_row = div()
                    .flex()
                    .flex_wrap()
                    .items_center()
                    .gap_2()
                    .text_xs()
                    .text_color(cx.theme().muted_foreground);
                if !msg.action.is_empty() {
                    action_row = action_row
                        .child(
                            div()
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(cx.theme().foreground)
                                .child(format!("{}:", l.text(Text::RecommendedAction))),
                        )
                        .child(msg.action);
                }
                if r.error.is_some() {
                    let idle = !self.is_visual_busy();
                    action_row =
                        action_row
                            // Other failures need a fix first; the header syncs this row.
                            .when(r.diagnostic.retryable(), |row| {
                                row.child(
                                    Button::new("overview-retry")
                                        .compact()
                                        .secondary()
                                        .icon(Icon::new(IconName::RotateCcw))
                                        .label(l.text(Text::Retry))
                                        .disabled(!idle)
                                        .on_click(cx.listener(|s, _, w, cx| {
                                            s.act(Intent::RetrySingle, w, cx)
                                        })),
                                )
                            })
                            .child(
                                Button::new("overview-exclude")
                                    .compact()
                                    .ghost()
                                    .icon(Icon::new(IconName::EyeOff))
                                    .label(l.text(Text::ExcludeFromSync))
                                    .disabled(!idle)
                                    .on_click(cx.listener(|s, _, w, cx| {
                                        s.act(Intent::ExcludeSelection, w, cx)
                                    })),
                            );
                }
                card = card.child(action_row);
            }

            if let Some(err) = &r.error {
                card = card.child(
                    div()
                        .p_2()
                        .rounded_md()
                        .border_1()
                        .border_color(rgb(p.badges[3].1))
                        .bg(rgb(p.badges[3].0))
                        .text_color(rgb(p.badges[3].1))
                        .font_family(MONO_FONT)
                        .text_xs()
                        .child(SelectableText::new("overview-error", err.clone())),
                );
            }

            if !r.messages.is_empty() {
                let mut msgs = div().flex().flex_col().gap_1();
                for (idx, m) in r.messages.iter().enumerate() {
                    msgs = msgs.child(
                        div()
                            .px_2()
                            .py(px(3.))
                            .rounded_md()
                            .bg(rgb(p.badges[2].0))
                            .text_color(rgb(p.badges[2].1))
                            .text_xs()
                            .child(SelectableText::new(("overview-msg", idx), m.clone())),
                    );
                }
                card = card.child(msgs);
            }

            if !r.lock_events.is_empty() {
                let mut locks = div()
                    .flex()
                    .flex_col()
                    .gap_1()
                    .pt_1()
                    .border_t_1()
                    .border_color(cx.theme().border)
                    .child(
                        div()
                            .text_xs()
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(cx.theme().muted_foreground)
                            .child(l.text(Text::LockEventsHeading)),
                    );
                for (idx, ev) in r.lock_events.iter().enumerate() {
                    let outcome = l.lock_outcome(ev.outcome);
                    let line = match &ev.detail {
                        Some(d) => format!("{outcome}: {} ({d})", ev.path.display()),
                        None => format!("{outcome}: {}", ev.path.display()),
                    };
                    locks = locks.child(
                        div()
                            .font_family(MONO_FONT)
                            .text_xs()
                            .child(SelectableText::new(("overview-lock", idx), line)),
                    );
                }
                card = card.child(locks);
            }

            if (r.error.is_some()
                || matches!(
                    r.diagnostic,
                    Diagnostic::Warning | Diagnostic::StaleLockRemoved
                ))
                && let Some(op) = r.operations.iter().rev().find(|op| op.outcome != "success")
            {
                // The error box above usually quotes stderr already.
                let stderr = op.stderr.trim();
                let quoted = r.error.as_ref().is_some_and(|e| e.contains(stderr));
                let snippet = if stderr.is_empty() || quoted {
                    op.command.clone()
                } else {
                    format!("{}\n{stderr}", op.command)
                };
                card = card.child(
                    div()
                        .p_2()
                        .rounded_md()
                        .border_1()
                        .border_color(cx.theme().border)
                        .bg(rgb(p.bg))
                        .font_family(MONO_FONT)
                        .text_xs()
                        .child(SelectableText::new("overview-failed-op", snippet)),
                );
            }

            root = root.child(card);
        } else {
            let (bg, fg) = p.neutral_badge();
            root = root.child(
                div()
                    .flex()
                    .items_center()
                    .gap_2()
                    .px_3()
                    .py_2()
                    .rounded_md()
                    .border_1()
                    .border_color(cx.theme().border)
                    .bg(rgb(p.head_bg))
                    .child(chip(bg, fg, l.text(Text::NotRun)))
                    .child(
                        div()
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(l.text(Text::NoLogYet)),
                    ),
            );
        }

        // Structured repository metadata card
        let aliases = self
            .loaded
            .as_ref()
            .map(|d| &d.config.default_options.ssh_host_mappings);
        let remote_href = repo
            .remote_url
            .as_deref()
            .and_then(|u| aliases.and_then(|a| browser_url(u, a)));

        let meta_row = |label: &'static str, value: AnyElement| {
            div()
                .flex()
                .items_center()
                .gap_3()
                .px_3()
                .py(px(3.5))
                .border_b_1()
                .border_color(rgb(p.row_border))
                .child(
                    div()
                        .w(px(108.))
                        .flex_shrink_0()
                        .text_xs()
                        .text_color(cx.theme().muted_foreground)
                        .child(label),
                )
                .child(div().flex_1().min_w_0().child(value))
        };

        let branch_value = div()
            .flex()
            .flex_wrap()
            .items_center()
            .gap_2()
            .text_xs()
            .child(chip(
                p.neutral_badge().0,
                p.neutral_badge().1,
                repo.branch.as_deref().unwrap_or("HEAD").to_owned(),
            ))
            .child(
                div()
                    .font_family(MONO_FONT)
                    .text_color(cx.theme().muted_foreground)
                    .child(repo.head.as_deref().unwrap_or("—").to_owned()),
            )
            .when_some(repo.upstream.clone(), |row, up| {
                row.child(
                    div()
                        .font_family(MONO_FONT)
                        .text_color(cx.theme().muted_foreground)
                        .child(format!("→ {up}")),
                )
            })
            .into_any_element();

        let remote_value = div()
            .flex()
            .items_center()
            .gap_2()
            .min_w_0()
            .child(
                div()
                    .flex_1()
                    .min_w_0()
                    .font_family(MONO_FONT)
                    .text_xs()
                    .child(SelectableText::new(
                        "overview-remote",
                        repo.remote_url.as_deref().unwrap_or("—").to_owned(),
                    )),
            )
            .when_some(remote_href, |row, url| {
                row.child(
                    Button::new("overview-open-remote")
                        .compact()
                        .ghost()
                        .icon(Icon::new(IconName::ExternalLink))
                        .tooltip(l.text(Text::Remote))
                        .on_click(move |_, _, cx| cx.open_url(url.as_str())),
                )
            })
            .into_any_element();

        let probing_dirty = self.dirty_probe_path.as_ref().is_some_and(|path| {
            mygitpuller_core::path::identity(path) == mygitpuller_core::path::identity(&repo.path)
        });
        let worktree_value = {
            let mut row = div().flex().flex_wrap().items_center().gap_2().text_xs();
            row = match repo.dirty {
                Some(true) => row.child(chip(
                    p.badges[2].0,
                    p.badges[2].1,
                    l.text(Text::DirtyWorktree),
                )),
                Some(false) => row.child(chip(
                    p.badges[0].0,
                    p.badges[0].1,
                    l.text(Text::CleanWorktree),
                )),
                None if probing_dirty => row.child(
                    div()
                        .flex()
                        .items_center()
                        .gap_1()
                        .text_color(cx.theme().muted_foreground)
                        .child(Spinner::new().xsmall())
                        .child(l.text(Text::CheckingWorktree)),
                ),
                None => row.child(div().text_color(cx.theme().muted_foreground).child("—")),
            };
            if repo.ahead.is_some() || repo.behind.is_some() {
                row = row.child(chip(
                    p.neutral_badge().0,
                    p.neutral_badge().1,
                    format!(
                        "↑ {} / ↓ {}",
                        repo.ahead.map_or("—".into(), |n| n.to_string()),
                        repo.behind.map_or("—".into(), |n| n.to_string()),
                    ),
                ));
            }
            row.into_any_element()
        };

        let path_value = div()
            .font_family(MONO_FONT)
            .text_xs()
            .child(SelectableText::new(
                "overview-path",
                repo.path.display().to_string(),
            ))
            .into_any_element();

        let mut meta = div()
            .rounded_md()
            .border_1()
            .border_color(cx.theme().border)
            .overflow_hidden()
            .child(meta_row(l.text(Text::PathLabel), path_value))
            .child(meta_row(l.text(Text::BranchHead), branch_value))
            .child(meta_row(l.text(Text::RemoteUrlLabel), remote_value));

        if let Some(r) = result {
            let stamp = r
                .completed_at
                .with_timezone(&chrono::Local)
                .format("%Y-%m-%d %H:%M:%S")
                .to_string();
            let last_sync_value = div()
                .flex()
                .items_center()
                .gap_2()
                .text_xs()
                .child(div().font_family(MONO_FONT).child(stamp))
                .child(div().text_color(cx.theme().muted_foreground).child(format!(
                    "({})",
                    l.relative_age((Utc::now() - r.completed_at).num_seconds())
                )))
                .into_any_element();
            meta = meta
                .child(meta_row(l.text(Text::WorktreeLabel), worktree_value))
                .child(
                    div()
                        .flex()
                        .items_center()
                        .gap_3()
                        .px_3()
                        .py(px(3.5))
                        .child(
                            div()
                                .w(px(108.))
                                .flex_shrink_0()
                                .text_xs()
                                .text_color(cx.theme().muted_foreground)
                                .child(l.text(Text::LastSync)),
                        )
                        .child(div().flex_1().min_w_0().child(last_sync_value)),
                );
        } else {
            meta = meta.child(
                div()
                    .flex()
                    .items_center()
                    .gap_3()
                    .px_3()
                    .py(px(3.5))
                    .child(
                        div()
                            .w(px(108.))
                            .flex_shrink_0()
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(l.text(Text::WorktreeLabel)),
                    )
                    .child(div().flex_1().min_w_0().child(worktree_value)),
            );
        }

        root.child(meta)
    }

    fn render_logs(&self, result: Option<&RepoResult>, cx: &Context<Self>) -> AnyElement {
        let l = self.locale;
        let p = self.palette(cx);
        let Some(r) = result else {
            return div()
                .id("logs-empty")
                .text_sm()
                .text_color(cx.theme().muted_foreground)
                .child(l.text(Text::NoLogYet))
                .into_any_element();
        };

        let mut root = div()
            .id("logs-view")
            .test_support()
            .flex()
            .flex_col()
            .gap_2();
        let mut any = false;

        if matches!(self.log_filter, LogFilter::All | LogFilter::Commits) && !r.commits.is_empty() {
            any = true;
            let mut list = div()
                .rounded_md()
                .border_1()
                .border_color(cx.theme().border)
                .overflow_hidden()
                .child(
                    div()
                        .px_3()
                        .py(px(4.))
                        .bg(rgb(p.head_bg))
                        .border_b_1()
                        .border_color(cx.theme().border)
                        .flex()
                        .items_center()
                        .gap_2()
                        .child(
                            div()
                                .text_xs()
                                .font_weight(FontWeight::SEMIBOLD)
                                .child(l.text(Text::CommitsFilter)),
                        )
                        .child(chip(
                            p.badges[1].0,
                            p.badges[1].1,
                            r.commits.len().to_string(),
                        )),
                );
            for (idx, commit) in r.commits.iter().enumerate() {
                let (hash, rest) = split_commit_line(commit);
                list = list.child(
                    div()
                        .flex()
                        .items_center()
                        .gap_2()
                        .px_3()
                        .py(px(4.))
                        .when(idx > 0, |d| d.border_t_1().border_color(rgb(p.row_border)))
                        .when(idx % 2 == 1, |d| d.bg(rgb(p.row_even)))
                        .when_some(hash, |d, h| {
                            d.child(div().font_family(MONO_FONT).flex_shrink_0().child(chip(
                                p.badges[1].0,
                                p.badges[1].1,
                                h.to_owned(),
                            )))
                        })
                        .child(
                            div()
                                .flex_1()
                                .min_w_0()
                                .text_xs()
                                .child(SelectableText::new(("log-commit", idx), rest.to_owned())),
                        ),
                );
            }
            root = root.child(list);
        }

        if self.log_filter == LogFilter::All && !r.messages.is_empty() {
            any = true;
            let mut box_div = div().flex().flex_col().gap_1();
            for (idx, msg) in r.messages.iter().enumerate() {
                box_div = box_div.child(
                    div()
                        .px_3()
                        .py(px(4.))
                        .rounded_md()
                        .bg(rgb(p.badges[2].0))
                        .text_color(rgb(p.badges[2].1))
                        .text_xs()
                        .child(SelectableText::new(("log-message", idx), msg.clone())),
                );
            }
            root = root.child(box_div);
        }

        for (idx, op) in r.operations.iter().enumerate() {
            let show_stdout = matches!(self.log_filter, LogFilter::All | LogFilter::Stdout)
                && !op.stdout.is_empty();
            let show_stderr = matches!(self.log_filter, LogFilter::All | LogFilter::Stderr)
                && !op.stderr.is_empty();
            let show_card = match self.log_filter {
                LogFilter::All => true,
                LogFilter::Stdout => show_stdout,
                LogFilter::Stderr => show_stderr,
                LogFilter::Commits => false,
            };
            if !show_card {
                continue;
            }
            any = true;
            let ok = op.exit_code == 0 && op.outcome == "success";
            let (ebg, efg) = if ok { p.badges[0] } else { p.badges[3] };
            let mut card = div()
                .rounded_md()
                .border_1()
                .border_color(cx.theme().border)
                .overflow_hidden()
                .child(
                    div()
                        .flex()
                        .items_center()
                        .justify_between()
                        .gap_2()
                        .px_3()
                        .py(px(4.))
                        .bg(rgb(p.head_bg))
                        .child(
                            div()
                                .flex()
                                .items_center()
                                .gap_2()
                                .min_w_0()
                                .child(chip(
                                    p.neutral_badge().0,
                                    p.neutral_badge().1,
                                    op.category.clone(),
                                ))
                                .child(
                                    div()
                                        .flex_1()
                                        .min_w_0()
                                        .font_family(MONO_FONT)
                                        .text_xs()
                                        .truncate()
                                        .child(op.command.clone()),
                                ),
                        )
                        .child(
                            div()
                                .flex()
                                .items_center()
                                .gap_2()
                                .flex_shrink_0()
                                .text_xs()
                                .text_color(cx.theme().muted_foreground)
                                .child(format_duration(op.elapsed_milliseconds.round() as u64))
                                .child(chip(ebg, efg, format!("exit {}", op.exit_code))),
                        ),
                );
            if show_stdout {
                card =
                    card.child(
                        div()
                            .px_3()
                            .py_2()
                            .border_t_1()
                            .border_color(rgb(p.row_border))
                            .flex()
                            .flex_col()
                            .gap_1()
                            .child(
                                div()
                                    .text_xs()
                                    .text_color(cx.theme().muted_foreground)
                                    .child("stdout"),
                            )
                            .child(div().font_family(MONO_FONT).text_xs().child(
                                SelectableText::new(("log-stdout", idx), op.stdout.clone()),
                            )),
                    );
            }
            if show_stderr {
                card =
                    card.child(
                        div()
                            .px_3()
                            .py_2()
                            .border_t_1()
                            .border_color(rgb(p.row_border))
                            .bg(rgb(p.badges[3].0))
                            .text_color(rgb(p.badges[3].1))
                            .flex()
                            .flex_col()
                            .gap_1()
                            .child(
                                div()
                                    .text_xs()
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .child("stderr"),
                            )
                            .child(div().font_family(MONO_FONT).text_xs().child(
                                SelectableText::new(("log-stderr", idx), op.stderr.clone()),
                            )),
                    );
            }
            root = root.child(card);
        }

        if !any {
            return div()
                .id("logs-none")
                .text_sm()
                .text_color(cx.theme().muted_foreground)
                .child(l.text(Text::None))
                .into_any_element();
        }
        root.into_any_element()
    }

    fn render_timeline(
        &self,
        repo: &Repository,
        result: Option<&RepoResult>,
        cx: &Context<Self>,
    ) -> AnyElement {
        let l = self.locale;
        let p = self.palette(cx);
        let Some(r) = result else {
            return div()
                .id("timeline-empty")
                .text_sm()
                .text_color(cx.theme().muted_foreground)
                .child(l.text(Text::NoLogYet))
                .into_any_element();
        };
        if r.operations.is_empty() {
            return div()
                .id("timeline-none")
                .text_sm()
                .text_color(cx.theme().muted_foreground)
                .child(l.text(Text::None))
                .into_any_element();
        }

        let repo_id = mygitpuller_core::path::identity(&repo.path);
        let mut table = div()
            .id("timeline-view")
            .test_support()
            .rounded_md()
            .border_1()
            .border_color(cx.theme().border)
            .overflow_hidden()
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap_2()
                    .px_3()
                    .py(px(5.))
                    .bg(rgb(p.head_bg))
                    .border_b_1()
                    .border_color(cx.theme().border)
                    .text_xs()
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(cx.theme().muted_foreground)
                    .child(
                        div()
                            .w(px(68.))
                            .flex_shrink_0()
                            .child(l.text(Text::TimeCol)),
                    )
                    .child(
                        div()
                            .w(px(124.))
                            .flex_shrink_0()
                            .child(l.text(Text::CategoryCol)),
                    )
                    .child(
                        div()
                            .w(px(72.))
                            .flex_shrink_0()
                            .child(l.text(Text::ExitCol)),
                    )
                    .child(
                        div()
                            .w(px(74.))
                            .flex_shrink_0()
                            .text_right()
                            .child(l.text(Text::ElapsedCol)),
                    )
                    .child(div().flex_1().min_w_0().child(l.text(Text::CommandCol))),
            );

        for (idx, op) in r.operations.iter().enumerate() {
            let ok = op.exit_code == 0 && op.outcome == "success";
            let (ebg, efg) = if ok { p.badges[0] } else { p.badges[3] };
            let time = op
                .started_at
                .with_timezone(&chrono::Local)
                .format("%H:%M:%S")
                .to_string();
            let diff_cwd = mygitpuller_core::path::identity(&op.working_directory) != repo_id;
            let exit_label = if op.tree_exited {
                op.exit_code.to_string()
            } else {
                format!("{} (!)", op.exit_code)
            };
            table = table.child(
                div()
                    .flex()
                    .items_start()
                    .gap_2()
                    .px_3()
                    .py(px(5.))
                    .when(idx > 0, |d| d.border_t_1().border_color(rgb(p.row_border)))
                    .when(idx % 2 == 1, |d| d.bg(rgb(p.row_even)))
                    .text_xs()
                    .child(
                        div()
                            .w(px(68.))
                            .flex_shrink_0()
                            .font_family(MONO_FONT)
                            .text_color(cx.theme().muted_foreground)
                            .child(time),
                    )
                    .child(div().w(px(124.)).flex_shrink_0().child(chip(
                        p.neutral_badge().0,
                        p.neutral_badge().1,
                        op.category.clone(),
                    )))
                    .child(
                        div()
                            .w(px(72.))
                            .flex_shrink_0()
                            .child(chip(ebg, efg, exit_label)),
                    )
                    .child(
                        div()
                            .w(px(74.))
                            .flex_shrink_0()
                            .font_family(MONO_FONT)
                            .text_right()
                            .text_color(cx.theme().muted_foreground)
                            .child(format_duration(op.elapsed_milliseconds.round() as u64)),
                    )
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .flex()
                            .flex_col()
                            .gap(px(2.))
                            .child(div().font_family(MONO_FONT).child(SelectableText::new(
                                ("timeline-cmd", idx),
                                op.command.clone(),
                            )))
                            .when(diff_cwd, |d| {
                                d.child(
                                    div()
                                        .font_family(MONO_FONT)
                                        .text_color(cx.theme().muted_foreground)
                                        .child(op.working_directory.display().to_string()),
                                )
                            }),
                    ),
            );
        }
        table.into_any_element()
    }
}

/// Splits `"abcdef1 Subject (Author)"` into `(Some("abcdef1"), "Subject (Author)")` when prefixed by a hex hash.
fn split_commit_line(line: &str) -> (Option<&str>, &str) {
    if let Some((head, rest)) = line.split_once(' ')
        && (6..=40).contains(&head.len())
        && head.bytes().all(|b| b.is_ascii_hexdigit())
        && !rest.is_empty()
    {
        return (Some(head), rest);
    }
    (None, line)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn commit_line_parser_extracts_short_hash_chip() {
        assert_eq!(
            split_commit_line("a1b2c3d Fix sync retry (Maru)"),
            (Some("a1b2c3d"), "Fix sync retry (Maru)")
        );
        assert_eq!(
            split_commit_line("not-a-hash plain note"),
            (None, "not-a-hash plain note")
        );
    }
}
