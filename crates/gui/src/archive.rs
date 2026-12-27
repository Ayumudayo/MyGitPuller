//! Archive (removed repositories) view: table rows come from
//! `LibraryConfig.removed_repositories` via `Filter::Archive`; this module owns
//! the detail pane and the restore / purge / open actions.

use crate::store::{Notice, NoticeLevel, NoticeSource};
use crate::table::ArchiveState;
use crate::*;
use gpui_kit::component::ActiveTheme;
use mygitpuller_core::{config::RemovedRecord, management, path as libpath};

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
    }
}

impl AppStore {
    /// Switches the main table to the archive view.
    pub(crate) fn show_archive(&mut self, cx: &mut Context<Self>) {
        self.filter = Filter::Archive;
        self.category = None;
        self.clear_selection(cx);
        self.refresh_rows(cx);
    }

    pub(crate) fn archive_count(&self) -> usize {
        self.loaded
            .as_ref()
            .map_or(0, |d| d.config.removed_repositories.len())
    }

    /// Archived records for the current table selection, in table order.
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
                let Some(root) = self.root.clone().filter(|_| !targets.is_empty()) else {
                    return;
                };
                let guard = self.watcher.as_ref().map(|w| w.begin(vec![root.clone()]));
                let result = self.work(BusyGate::Managing, guard, w, cx, move |c, _| {
                    Ok(restore_all(&root, targets, c))
                });
                if let Err(e) = result {
                    self.show_error(&e);
                }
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

    /// Header shown above the detail pane while the archive view is active.
    pub(crate) fn archive_header(&self, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        div()
            .flex()
            .flex_1()
            .items_center()
            .justify_between()
            .gap_2()
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap_2()
                    .text_sm()
                    .font_weight(FontWeight::SEMIBOLD)
                    .child(Icon::new(IconName::Trash).small())
                    .child(l.archive_heading(self.archive_count())),
            )
            .child(
                Button::new("archive-back")
                    .compact()
                    .ghost()
                    .label(l.text(Text::BackToRepositories))
                    .on_click(cx.listener(|s, _, _, cx| {
                        s.filter = Filter::All;
                        s.clear_selection(cx);
                        s.refresh_rows(cx);
                    })),
            )
    }

    pub(crate) fn render_archive_detail(&self, cx: &Context<Self>) -> AnyElement {
        let l = self.locale;
        let p = theme::palette(
            cx.theme().is_dark(),
            theme::high_contrast(self.settings.theme.as_deref()),
        );
        let idle = !self.is_visual_busy();
        let selected = self.selected_archived();
        let action_btn = |id: &'static str, label: String, icon: IconName, intent: Intent| {
            Button::new(id)
                .compact()
                .icon(Icon::new(icon))
                .label(label)
                .on_click(cx.listener(move |s, _, w, cx| s.act(intent, w, cx)))
        };

        if selected.is_empty() {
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
            let mut chips = div().flex().flex_wrap().gap_2();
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
                let (bg, fg) = p.badges[state.badge_index()];
                chips = chips.child(
                    div()
                        .flex()
                        .items_center()
                        .gap_1()
                        .px_2()
                        .py(px(2.))
                        .rounded_md()
                        .text_xs()
                        .bg(rgb(bg))
                        .text_color(rgb(fg))
                        .child(Icon::new(state.icon()).xsmall())
                        .child(format!("{} {n}", state.label(l))),
                );
            }
            return div()
                .id("archive-summary")
                .test_support()
                .flex()
                .flex_col()
                .gap_2()
                .child(chips)
                .child(
                    div()
                        .text_xs()
                        .text_color(cx.theme().muted_foreground)
                        .child(l.text(Text::ArchiveSelectPrompt)),
                )
                .into_any_element();
        }

        if selected.len() > 1 {
            let plan = plan_records(&selected);
            let (nbg, nfg) = p.neutral_badge();
            let mut names = div().flex().flex_wrap().gap_1();
            for (r, _) in selected.iter().take(24) {
                names = names.child(
                    div()
                        .px(px(7.))
                        .py(px(1.))
                        .rounded_md()
                        .text_xs()
                        .bg(rgb(nbg))
                        .text_color(rgb(nfg))
                        .child(r.name.clone()),
                );
            }
            return div()
                .id("archive-multi")
                .test_support()
                .flex()
                .flex_col()
                .gap_2()
                .child(
                    div()
                        .text_sm()
                        .font_weight(FontWeight::SEMIBOLD)
                        .child(l.selected_count(selected.len())),
                )
                .child(
                    div()
                        .flex()
                        .flex_wrap()
                        .gap_2()
                        .child(
                            action_btn(
                                "archive-multi-restore",
                                l.restore_selected(plan.picks.len(), selected.len()),
                                IconName::ArchiveRestore,
                                Intent::ArchiveRestore,
                            )
                            .primary()
                            .disabled(!idle || plan.picks.is_empty()),
                        )
                        .child(
                            action_btn(
                                "archive-multi-purge",
                                l.purge_selected(selected.len()),
                                IconName::Trash,
                                Intent::ArchivePurge,
                            )
                            .danger()
                            .disabled(!idle),
                        )
                        .child(
                            Button::new("archive-multi-clear")
                                .compact()
                                .ghost()
                                .label(l.text(Text::ClearSelection))
                                .on_click(cx.listener(|s, _, _, cx| s.clear_selection(cx))),
                        ),
                )
                .when_some(
                    l.restore_skipped(plan.blocked, plan.superseded),
                    |panel, note| {
                        panel.child(
                            div()
                                .text_xs()
                                .text_color(cx.theme().muted_foreground)
                                .child(note),
                        )
                    },
                )
                .child(
                    div()
                        .p_2()
                        .rounded_md()
                        .border_1()
                        .border_color(cx.theme().border)
                        .bg(rgb(p.head_bg))
                        .child(names),
                )
                .into_any_element();
        }

        let (record, state) = &selected[0];
        let state = *state;
        let (bg, fg) = p.badges[state.badge_index()];
        let has_remote = record.remote_url.is_some();
        let restore_btn = action_btn(
            "archive-restore",
            l.text(Text::Restore).into(),
            IconName::ArchiveRestore,
            Intent::ArchiveRestore,
        )
        .disabled(!idle || state != ArchiveState::Restorable);
        let elsewhere_btn = action_btn(
            "archive-restore-elsewhere",
            l.text(Text::RestoreElsewhere).into(),
            IconName::Folder,
            Intent::ArchiveRestoreElsewhere,
        )
        .disabled(!idle || !state.can_restore());
        // The primary action follows the state: restore in place when possible,
        // otherwise restore elsewhere when the original path is occupied.
        let (restore_btn, elsewhere_btn) = if state == ArchiveState::OriginalInUse {
            (restore_btn.ghost(), elsewhere_btn.primary())
        } else {
            (restore_btn.primary(), elsewhere_btn.ghost())
        };
        let actions = div()
            .flex()
            .flex_wrap()
            .items_center()
            .gap_2()
            .child(restore_btn)
            .child(elsewhere_btn)
            .child(
                action_btn(
                    "archive-open-folder",
                    l.text(Text::OpenFolder).into(),
                    IconName::FolderOpen,
                    Intent::ArchiveOpenFolder,
                )
                .ghost()
                .disabled(state == ArchiveState::Missing),
            )
            .child(
                action_btn(
                    "archive-open-remote",
                    l.text(Text::Remote).into(),
                    IconName::ExternalLink,
                    Intent::ArchiveOpenRemote,
                )
                .ghost()
                .disabled(!has_remote),
            )
            .child(div().flex_1())
            .child(
                action_btn(
                    "archive-purge",
                    l.text(Text::PurgeEllipsis).into(),
                    IconName::Trash,
                    Intent::ArchivePurge,
                )
                .danger()
                .disabled(!idle),
            );

        let meta_row = |label: &'static str, value: String, mono: bool| {
            div()
                .flex()
                .items_center()
                .gap_3()
                .px_3()
                .py(px(4.))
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
                .child(
                    div()
                        .flex_1()
                        .min_w_0()
                        .text_xs()
                        .when(mono, |d| d.font_family(MONO_FONT))
                        .child(SelectableText::new(label, value)),
                )
        };
        let removed_at = removed_at(record)
            .map(|utc| {
                format!(
                    "{} ({})",
                    utc.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M"),
                    l.relative_age((chrono::Utc::now() - utc).num_seconds())
                )
            })
            .unwrap_or_else(|| "—".into());
        let category = if record.category.is_empty() {
            "/".to_owned()
        } else {
            record.category.clone()
        };

        div()
            .id("archive-detail")
            .test_support()
            .flex()
            .flex_col()
            .gap_2()
            .child(
                div()
                    .flex()
                    .flex_wrap()
                    .items_center()
                    .gap_2()
                    .child(
                        div()
                            .text_sm()
                            .font_weight(FontWeight::SEMIBOLD)
                            .child(record.name.clone()),
                    )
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
                            .child(Icon::new(state.icon()).xsmall())
                            .child(state.label(l)),
                    )
                    .child(
                        div()
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(state.hint(l)),
                    ),
            )
            .child(actions)
            .child(
                div()
                    .rounded_md()
                    .border_1()
                    .border_color(cx.theme().border)
                    .overflow_hidden()
                    .child(meta_row(
                        l.text(Text::OriginalLocationCol),
                        record.original_path.display().to_string(),
                        true,
                    ))
                    .child(meta_row(
                        l.text(Text::ArchivedLocationLabel),
                        record.removed_path.display().to_string(),
                        true,
                    ))
                    .child(meta_row(l.text(Text::Category), category, false))
                    .child(meta_row(
                        l.text(Text::RemoteUrlLabel),
                        record.remote_url.clone().unwrap_or_else(|| "—".into()),
                        true,
                    ))
                    .child(meta_row(l.text(Text::RemovedAtCol), removed_at, false)),
            )
            .into_any_element()
    }
}
