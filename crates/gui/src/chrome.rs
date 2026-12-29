use crate::*;
use gpui_kit::component::{
    button::{ButtonCustomVariant, ButtonVariants as _},
    scroll::ScrollableElement as _,
    tooltip::Tooltip,
};

fn ghost_variant(fg: u32, hover_bg: u32, cx: &App) -> ButtonCustomVariant {
    ButtonCustomVariant::new(cx)
        .color(gpui_kit::transparent_black())
        .foreground(rgb(fg).into())
        .hover(rgb(hover_bg).into())
        .active(rgb(hover_bg).into())
        .shadow(false)
}

impl AppStore {
    pub(crate) fn btn(
        &self,
        id: &'static str,
        label: &'static str,
        icon: Option<IconName>,
        intent: Intent,
        enabled: bool,
        cx: &Context<Self>,
    ) -> Button {
        let mut b = Button::new(id)
            .label(label)
            .tooltip(label)
            .compact()
            .disabled(!enabled)
            .on_click(cx.listener(move |s, _, w, cx| s.act(intent, w, cx)));
        if let Some(icon) = icon {
            b = b.icon(Icon::new(icon));
        }
        b
    }

    /// Loading-panel and status description of the current background work.
    pub(crate) fn progress_text(&self) -> String {
        let l = self.locale;
        if self.canceling {
            return l.text(Text::Canceling).into();
        }
        let p = &self.progress;
        match p.phase {
            Phase::Discovering => l.discovering(p.total),
            Phase::Inspecting => l.inspecting(p.done, p.total),
            Phase::Syncing => l.syncing(p.done, p.total),
            Phase::Managing => {
                let label = p
                    .manage_action
                    .unwrap_or(store::ManageAction::Updating)
                    .label(l);
                l.managing_progress(label, &p.current, p.done, p.total, p.sub_count)
            }
            Phase::Idle => match self.busy {
                BusyGate::Idle => l.text(Text::Idle).into(),
                BusyGate::Scanning if self.loaded.is_some() => {
                    l.text(Text::RefreshingLibrary).into()
                }
                BusyGate::Scanning | BusyGate::SwitchingRoot => {
                    l.text(Text::ScanningLibrary).into()
                }
                BusyGate::Managing => l.text(Text::ManageUpdating).into(),
                BusyGate::Syncing | BusyGate::Retrying => l.text(Text::Preparing).into(),
            },
        }
    }

    /// Global activity strip displayed directly beneath the command bar whenever
    /// a background management/scan job is running, or when a sync is running
    /// while the user is browsing the Archive or Excluded view.
    pub(crate) fn activity_bar(&self, cx: &Context<Self>) -> Option<AnyElement> {
        if !self.is_visual_busy() || self.loaded.is_none() {
            return None;
        }
        let in_secondary_view = matches!(self.filter, Filter::Archive | Filter::Excluded);
        let show = matches!(
            self.busy,
            BusyGate::Managing | BusyGate::Scanning | BusyGate::SwitchingRoot
        ) || (in_secondary_view
            && matches!(self.busy, BusyGate::Syncing | BusyGate::Retrying));
        if !show {
            return None;
        }
        let l = self.locale;
        let dark = cx.theme().is_dark();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let p = theme::palette(dark, high);
        let elapsed_secs = self.progress.elapsed_secs();
        let status = self.progress_text();
        let cancel_label = if self.canceling {
            l.text(Text::Canceling)
        } else {
            l.text(Text::CancelOperation)
        };
        let pct = self.progress.percent();
        let bar_fill = if let Some(percent) = pct {
            let frac = (percent / 100.0).clamp(0.0, 1.0);
            div()
                .relative()
                .flex_1()
                .min_w(px(80.))
                .h(px(6.))
                .rounded(px(3.))
                .bg(rgb(p.chip))
                .overflow_hidden()
                .child(
                    div()
                        .h_full()
                        .w(relative(frac))
                        .rounded(px(3.))
                        .bg(rgb(p.accent)),
                )
        } else {
            // Indeterminate sliding indicator driven by elapsed seconds and sub-file progress.
            let step =
                (elapsed_secs as usize).wrapping_add(self.progress.sub_count.unwrap_or(0) / 64) % 5;
            let offset = (step as f32) * 0.175;
            div()
                .relative()
                .flex_1()
                .min_w(px(80.))
                .h(px(6.))
                .rounded(px(3.))
                .bg(rgb(p.chip))
                .overflow_hidden()
                .child(
                    div()
                        .absolute()
                        .top_0()
                        .left(relative(offset))
                        .h_full()
                        .w(relative(0.30))
                        .rounded(px(3.))
                        .bg(rgb(p.accent)),
                )
        };
        let canceling = self.canceling;
        let cancel_btn = div()
            .id("activity-cancel")
            .test_support()
            .role(gpui_kit::accesskit::Role::Button)
            .tab_stop(!canceling)
            .h(px(28.))
            .px(px(12.))
            .rounded(px(5.))
            .border_1()
            .border_color(rgb(p.line_strong))
            .flex()
            .items_center()
            .justify_center()
            .flex_shrink_0()
            .whitespace_nowrap()
            .text_size(px(12.5))
            .text_color(rgb(p.run_fg))
            .when(canceling, |d| d.opacity(0.55))
            .when(!canceling, |d| {
                d.cursor_pointer()
                    .hover(move |s| s.bg(rgb(p.hover)))
                    .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                    .on_click(cx.listener(|s, _, w, cx| s.act(Intent::Cancel, w, cx)))
                    .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                        if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                            cx.stop_propagation();
                            s.act(Intent::Cancel, w, cx);
                        }
                    }))
            })
            .child(cancel_label);

        Some(
            div()
                .id("activity-bar")
                .test_support()
                .w_full()
                .flex()
                .items_center()
                .gap(px(14.))
                .px(px(20.))
                .py(px(10.))
                .bg(rgb(p.run))
                .border_b_1()
                .border_color(rgb(p.accent))
                .text_color(rgb(p.run_fg))
                .child(
                    div()
                        .flex()
                        .items_center()
                        .gap(px(8.))
                        .min_w_0()
                        .flex_shrink_0()
                        .child(Spinner::new().small())
                        .child(
                            div()
                                .id("activity-text")
                                .test_support()
                                .max_w(px(460.))
                                .truncate()
                                .text_size(px(13.5))
                                .font_weight(FontWeight::SEMIBOLD)
                                .child(status),
                        ),
                )
                .child(bar_fill)
                .child(
                    div()
                        .flex_shrink_0()
                        .text_size(px(13.))
                        .text_color(rgb(p.run_sub))
                        .child(l.elapsed_label(elapsed_secs)),
                )
                .child(cancel_btn)
                .into_any_element(),
        )
    }

    /// Top command bar with EXACTLY 6 controls (SPEC §2, §11).
    pub(crate) fn command_bar(&self, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let idle = !self.is_visual_busy();
        let loaded = self.loaded.is_some();
        let dark = cx.theme().is_dark();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let p = theme::palette(dark, high);
        let total_count = self.sync_scope_count();

        // 1. Primary action: solid opaque Sync all N (accent/on_accent) or Cancel sync (fg/bg).
        // Avoid `Button::custom`: gpui-component blends custom fill colors with transparent via
        // `mix_oklab(..., 0.2)`, leaving the primary button translucent.
        let primary_btn = if !idle {
            let hover_bg = theme::tile_hover(p.fg, dark, high);
            let tip: SharedString = l.text(Text::CancelShortcut).into();
            let canceling = self.canceling;
            let cancel_text = if canceling {
                l.text(Text::Canceling)
            } else if matches!(self.busy, BusyGate::Syncing | BusyGate::Retrying) {
                l.text(Text::CancelSync)
            } else {
                l.text(Text::CancelOperation)
            };
            div()
                .id("cancel")
                .test_support()
                .role(gpui_kit::accesskit::Role::Button)
                .tab_stop(!canceling)
                .h(px(38.))
                .px(px(16.))
                .rounded(px(6.))
                .flex()
                .items_center()
                .justify_center()
                .flex_shrink_0()
                .whitespace_nowrap()
                .bg(rgb(p.fg))
                .text_color(rgb(p.bg))
                .font_weight(FontWeight::SEMIBOLD)
                .tooltip(move |w, cx| Tooltip::new(tip.clone()).build(w, cx))
                .when(canceling, |d| d.opacity(0.6))
                .when(!canceling, |d| {
                    d.cursor_pointer()
                        .hover(move |s| s.bg(rgb(hover_bg)))
                        .focus_visible(|s| s.border_2().border_color(rgb(p.accent)))
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::Cancel, w, cx)))
                        .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                            if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                                cx.stop_propagation();
                                s.act(Intent::Cancel, w, cx);
                            }
                        }))
                })
                .child(cancel_text)
        } else {
            let hover_bg = theme::tile_hover(p.accent, dark, high);
            let tip: SharedString = if loaded {
                l.sync_scope_tip(None, total_count).into()
            } else {
                l.text(Text::SyncShortcut).into()
            };
            div()
                .id("sync")
                .test_support()
                .role(gpui_kit::accesskit::Role::Button)
                .tab_stop(loaded)
                .h(px(38.))
                .px(px(16.))
                .rounded(px(6.))
                .flex()
                .items_center()
                .justify_center()
                .flex_shrink_0()
                .whitespace_nowrap()
                .bg(rgb(p.accent))
                .text_color(rgb(p.on_accent))
                .font_weight(FontWeight::SEMIBOLD)
                .tooltip(move |w, cx| Tooltip::new(tip.clone()).build(w, cx))
                .when(!loaded, |d| d.opacity(0.45))
                .when(loaded, |d| {
                    d.cursor_pointer()
                        .hover(move |s| s.bg(rgb(hover_bg)))
                        .focus_visible(|s| s.border_2().border_color(rgb(p.strong)))
                        .on_click(cx.listener(|s, _, w, cx| s.act(Intent::Sync, w, cx)))
                        .on_key_down(cx.listener(|s, e: &KeyDownEvent, w, cx| {
                            if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                                cx.stop_propagation();
                                s.act(Intent::Sync, w, cx);
                            }
                        }))
                })
                .child(l.sync_all_n(total_count))
        };

        // 2. Outline button: Add.
        let add_btn = Button::new("add-repo")
            .h(px(38.))
            .px(px(14.))
            .rounded(gpui_kit::component::button::ButtonRounded::Medium)
            .custom(ghost_variant(p.fg, p.hover, cx))
            .border_1()
            .border_color(rgb(p.line_strong))
            .whitespace_nowrap()
            .flex_shrink_0()
            .disabled(!idle || !loaded)
            .label(l.text(Text::AddShort))
            .tooltip(l.text(Text::AddShortcut))
            .on_click(cx.listener(|s, _, w, cx| s.act(Intent::Add, w, cx)));

        // 3. Search input (flex_1, min_w_0, bg `field`, h 38, rounded 6).
        let search_box = div()
            .flex_1()
            .min_w(px(140.))
            .h(px(38.))
            .rounded(px(6.))
            .bg(rgb(p.field))
            .when(high, |d| d.border_1().border_color(rgb(p.line_strong)))
            .flex()
            .items_center()
            .child(
                Input::new(&self.search)
                    .id("repository-search")
                    .appearance(false)
                    .bordered(false)
                    .focus_bordered(true)
                    .h(px(38.))
                    .px(px(10.))
                    .cleanable(true),
            );

        // 4. Mode menu button (`warn_fg` ONLY when ForceMirror).
        let mode = self
            .loaded
            .as_ref()
            .map(|d| d.config.default_options.sync_mode())
            .unwrap_or_default();
        let mode_short = match (l, mode) {
            (Locale::Ko, SyncMode::ForceMirror) => "강제 미러",
            (Locale::En, SyncMode::ForceMirror) => "Force mirror",
            (Locale::Ko, SyncMode::SafeFastForward) => "안전 모드",
            (Locale::En, SyncMode::SafeFastForward) => "Safe mode",
            (Locale::Ko, SyncMode::FetchOnly) => "가져오기만",
            (Locale::En, SyncMode::FetchOnly) => "Fetch only",
        };
        let mode_fg = if mode == SyncMode::ForceMirror {
            p.warn_fg
        } else {
            p.fg_2
        };
        let mode_view = cx.weak_entity();
        let mode_btn = Button::new("mode-chip")
            .h(px(38.))
            .px(px(12.))
            .custom(ghost_variant(mode_fg, p.hover, cx))
            .whitespace_nowrap()
            .flex_shrink_0()
            .label(mode_short)
            .tooltip(l.text(Text::Mode))
            .disabled(!idle || !loaded)
            .dropdown_menu(move |mut menu, _, _| {
                for (m, key) in [
                    (SyncMode::ForceMirror, Text::Force),
                    (SyncMode::SafeFastForward, Text::Safe),
                    (SyncMode::FetchOnly, Text::Fetch),
                ] {
                    let view = mode_view.clone();
                    menu = menu.item(PopupMenuItem::new(l.text(key)).checked(m == mode).on_click(
                        move |_, w, cx| {
                            let _ = view.update(cx, |s, cx| s.set_mode(m, w, cx));
                        },
                    ));
                }
                let preview_view = mode_view.clone();
                menu.separator().item(
                    PopupMenuItem::new(l.text(Text::Preview))
                        .icon(IconName::Eye)
                        .on_click(move |_, w, cx| {
                            let _ = preview_view.update(cx, |s, cx| s.act(Intent::Preview, w, cx));
                        }),
                )
            });

        // 5. History and archive menu button.
        let notice_count = self.notices.len();
        let archive_count = self.archive_count();
        let excluded_count = self
            .loaded
            .as_ref()
            .map_or(0, |d| d.inventory.excluded_repos.len());
        let reports_count = self.loaded.as_ref().map_or(0, |d| d.reports.len());
        let current_root = self.root.clone();
        let recent: Vec<PathBuf> = self
            .settings
            .recent_library_roots
            .iter()
            .filter(|rp| {
                current_root.as_ref().is_none_or(|r| {
                    mygitpuller_core::path::identity(r) != mygitpuller_core::path::identity(rp)
                })
            })
            .take(5)
            .cloned()
            .collect();
        let hist_label = if notice_count > 0 {
            format!("{} {notice_count}", l.text(Text::HistoryAndArchive))
        } else {
            l.text(Text::HistoryAndArchive).to_owned()
        };
        let hist_view = cx.weak_entity();
        let hist_btn = Button::new("history-menu")
            .h(px(38.))
            .px(px(12.))
            .custom(ghost_variant(p.fg, p.hover, cx))
            .whitespace_nowrap()
            .flex_shrink_0()
            .label(hist_label)
            .dropdown_menu(move |mut menu, _, _| {
                let v_arch = hist_view.clone();
                let v_excl = hist_view.clone();
                let v_rep = hist_view.clone();
                let v_not = hist_view.clone();
                let v_cat = hist_view.clone();
                let v_scan = hist_view.clone();
                let v_open = hist_view.clone();
                let v_other = hist_view.clone();
                let v_logs = hist_view.clone();
                let open_root = current_root.clone();

                menu = menu
                    .item(
                        PopupMenuItem::new(format!("{} ({archive_count})", l.text(Text::Removed)))
                            .icon(IconName::Trash)
                            .disabled(!idle || !loaded)
                            .on_click(move |_, w, cx| {
                                let _ = v_arch.update(cx, |s, cx| s.act(Intent::Removed, w, cx));
                            }),
                    )
                    .item(
                        PopupMenuItem::new(l.excluded_from_sync_n(excluded_count))
                            .icon(IconName::EyeOff)
                            .disabled(!idle || !loaded)
                            .on_click(move |_, w, cx| {
                                let _ =
                                    v_excl.update(cx, |s, cx| s.act(Intent::ShowExcluded, w, cx));
                            }),
                    )
                    .item(
                        PopupMenuItem::new(format!("{} ({reports_count})", l.text(Text::Reports)))
                            .icon(IconName::FileText)
                            .disabled(!idle || !loaded)
                            .on_click(move |_, w, cx| {
                                let _ = v_rep.update(cx, |s, cx| s.act(Intent::Reports, w, cx));
                            }),
                    )
                    .item(
                        PopupMenuItem::new(l.notifications_n(notice_count))
                            .icon(IconName::Bell)
                            .on_click(move |_, w, cx| {
                                let _ = v_not
                                    .update(cx, |s, cx| s.act(Intent::ShowNotifications, w, cx));
                            }),
                    )
                    .separator()
                    .item(
                        PopupMenuItem::new(l.text(Text::Category))
                            .icon(IconName::Folder)
                            .disabled(!idle || !loaded)
                            .on_click(move |_, w, cx| {
                                let _ =
                                    v_cat.update(cx, |s, cx| s.act(Intent::ManageCategory, w, cx));
                            }),
                    )
                    .item(
                        PopupMenuItem::new(l.text(Text::Rescan))
                            .icon(IconName::RefreshCw)
                            .disabled(!idle || !loaded)
                            .on_click(move |_, w, cx| {
                                let _ = v_scan.update(cx, |s, cx| s.act(Intent::Rescan, w, cx));
                            }),
                    )
                    .separator()
                    .item(
                        PopupMenuItem::new(l.text(Text::OpenLibraryFolder))
                            .icon(IconName::FolderOpen)
                            .disabled(open_root.is_none())
                            .on_click(move |_, _, cx| {
                                if let Some(path) = &open_root {
                                    let _ = v_open.update(cx, |s, cx| {
                                        s.open_folder(path);
                                        cx.notify();
                                    });
                                }
                            }),
                    );

                if !recent.is_empty() {
                    menu = menu.label(l.text(Text::RecentLibraries));
                    for rp in &recent {
                        let label = rp.display().to_string();
                        let target = rp.clone();
                        let rv = hist_view.clone();
                        menu = menu.item(
                            PopupMenuItem::element(move |_, _| {
                                div()
                                    .flex()
                                    .items_center()
                                    .gap_2()
                                    .child(Icon::new(IconName::Folder).xsmall())
                                    .child(div().font_family(MONO_FONT).child(label.clone()))
                            })
                            .disabled(!idle)
                            .on_click(move |_, w, cx| {
                                let _ = rv.update(cx, |s, cx| s.scan(target.clone(), w, cx));
                            }),
                        );
                    }
                }

                menu.item(
                    PopupMenuItem::new(l.text(Text::OpenAnotherLibrary))
                        .icon(IconName::Folder)
                        .disabled(!idle)
                        .on_click(move |_, w, cx| {
                            let _ = v_other.update(cx, |s, cx| s.act(Intent::Root, w, cx));
                        }),
                )
                .item(
                    PopupMenuItem::new(l.text(Text::OpenLogsFolder))
                        .icon(IconName::FileText)
                        .on_click(move |_, w, cx| {
                            let _ = v_logs.update(cx, |s, cx| s.act(Intent::OpenLogs, w, cx));
                        }),
                )
            });

        // 6. Settings button.
        let settings_btn = Button::new("settings")
            .h(px(38.))
            .px(px(12.))
            .custom(ghost_variant(p.fg, p.hover, cx))
            .whitespace_nowrap()
            .flex_shrink_0()
            .label(l.text(Text::Settings))
            .tooltip(l.text(Text::SettingsShortcut))
            .on_click(cx.listener(|s, _, w, cx| s.act(Intent::Settings, w, cx)));

        div()
            .id("command-bar")
            .test_support()
            .flex()
            .items_center()
            .gap(px(8.))
            .px(px(20.))
            .py(px(12.))
            .bg(rgb(p.bg))
            .when(high, |d| d.border_b_1().border_color(rgb(p.line_strong)))
            .child(primary_btn)
            .child(add_btn)
            .child(search_box)
            .child(mode_btn)
            .child(hist_btn)
            .child(settings_btn)
    }

    pub fn notifications_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        if w.has_active_dialog(cx) {
            return;
        }
        let l = self.locale;
        let owner = cx.weak_entity();
        let notices = self.notices.clone();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let view = cx.new(|_| NotificationsDialogView {
            owner,
            locale: l,
            high,
            notices,
        });
        w.open_dialog(cx, move |d, w, _| {
            let max_w = (w.viewport_size().width - px(64.)).max(px(400.));
            d.title(l.text(Text::Notifications))
                .width(px(520.).min(max_w))
                .child(view.clone())
        });
    }

    pub(crate) fn loading_panel(&self, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let path = self
            .scanning_root
            .as_ref()
            .or(self.root.as_ref())
            .map(|p| p.display().to_string())
            .unwrap_or_default();
        div()
            .id("loading-panel")
            .size_full()
            .flex()
            .flex_col()
            .items_center()
            .justify_center()
            .gap_3()
            .child(Spinner::new().large())
            .child(div().text_lg().child(l.text(Text::ScanningLibrary)))
            .child(
                div()
                    .font_family(MONO_FONT)
                    .text_sm()
                    .text_color(cx.theme().muted_foreground)
                    .child(path),
            )
            .child(
                div()
                    .id("loading-progress-text")
                    .child(self.progress_text()),
            )
            .when_some(self.progress.percent(), |panel, percent| {
                panel.child(
                    div().w(px(320.)).child(
                        Progress::new("loading-progress")
                            .accessibility_label(l.text(Text::ScanningLibrary))
                            .value(percent),
                    ),
                )
            })
            .test_support()
    }
}

struct NotificationsDialogView {
    owner: WeakEntity<AppStore>,
    locale: Locale,
    high: bool,
    notices: Vec<store::Notice>,
}

impl Render for NotificationsDialogView {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let p = theme::palette(cx.theme().is_dark(), self.high);
        let list = div().flex().flex_col().gap_2().max_h(px(420.)).pr_1();
        let mut list = list;
        if self.notices.is_empty() {
            list = list.child(
                div()
                    .py_4()
                    .text_color(rgb(p.muted))
                    .child(l.text(Text::NoNotifications)),
            );
        }
        for (i, n) in self.notices.iter().enumerate() {
            let icon = match n.level {
                NoticeLevel::Info => IconName::Info,
                NoticeLevel::Warning => IconName::TriangleAlert,
                NoticeLevel::Error => IconName::CircleX,
            };
            let color = match n.level {
                NoticeLevel::Error => rgb(p.bad_fg),
                NoticeLevel::Warning => rgb(p.warn_fg),
                NoticeLevel::Info => rgb(p.fg),
            };
            let mut content_col = div().flex().flex_col().flex_1().min_w_0().gap_1().child(
                div()
                    .font_weight(FontWeight::SEMIBOLD)
                    .child(n.title.clone()),
            );
            if !n.links.is_empty() {
                let mut links_col = div().flex().flex_col().gap_1();
                for (j, link) in n.links.iter().enumerate() {
                    let select_view = self.owner.clone();
                    let open_view = self.owner.clone();
                    let select_path = link.path.clone();
                    let open_path = link.path.clone();
                    links_col = links_col.child(
                        div()
                            .flex()
                            .items_center()
                            .gap_1()
                            .min_w_0()
                            .child(
                                div()
                                    .flex_1()
                                    .min_w_0()
                                    .truncate()
                                    .font_family(MONO_FONT)
                                    .text_xs()
                                    .text_color(rgb(p.muted))
                                    .child(link.label.clone()),
                            )
                            .child(
                                Button::new(("notice-select", i * 128 + j))
                                    .icon(Icon::new(IconName::Search))
                                    .tooltip(l.text(Text::SelectInList))
                                    .accessibility_label(l.text(Text::SelectInList))
                                    .compact()
                                    .ghost()
                                    .on_click(move |_, w, cx| {
                                        w.close_dialog(cx);
                                        let _ = select_view.update(cx, |s, cx| {
                                            s.reveal_repo(select_path.clone(), w, cx);
                                        });
                                    }),
                            )
                            .child(
                                Button::new(("notice-open-folder", i * 128 + j))
                                    .icon(Icon::new(IconName::FolderOpen))
                                    .tooltip(l.text(Text::OpenFolder))
                                    .accessibility_label(l.text(Text::OpenFolder))
                                    .compact()
                                    .ghost()
                                    .on_click(move |_, _, cx| {
                                        let _ = open_view.update(cx, |s, cx| {
                                            s.open_folder(&open_path);
                                            cx.notify();
                                        });
                                    }),
                            ),
                    );
                }
                content_col = content_col.child(links_col);
            } else if !n.detail.is_empty() {
                content_col = content_col.child(
                    div()
                        .font_family(MONO_FONT)
                        .text_sm()
                        .text_color(rgb(p.muted))
                        .child(SelectableText::new(("notice-detail", i), n.detail.clone())),
                );
            }
            list = list.child(
                div()
                    .id(("notice", i))
                    .flex()
                    .gap_2()
                    .p_2()
                    .rounded_md()
                    .bg(rgb(p.fold))
                    .when(p.is_high_contrast, |d| {
                        d.border_1().border_color(rgb(p.line_strong))
                    })
                    .child(Icon::new(icon).small().text_color(color))
                    .child(content_col)
                    .test_support(),
            );
        }

        div()
            .flex()
            .flex_col()
            .gap_3()
            .child(
                div()
                    .id("notice-list")
                    .test_support()
                    .child(list.overflow_y_scrollbar().id("notice-scroll")),
            )
            .child(
                div()
                    .flex()
                    .justify_end()
                    .gap_2()
                    .pt_2()
                    .border_t_1()
                    .border_color(rgb(p.line))
                    .child(
                        Button::new("clear-notices")
                            .label(l.text(Text::ClearAll))
                            .compact()
                            .outline()
                            .disabled(self.notices.is_empty())
                            .on_click(cx.listener(|v, _, _, cx| {
                                v.notices.clear();
                                let _ = v.owner.update(cx, |s, cx| {
                                    s.notices.clear();
                                    cx.notify();
                                });
                                cx.notify();
                            })),
                    )
                    .child(
                        Button::new("close-notices")
                            .label(l.text(Text::Close))
                            .compact()
                            .primary()
                            .on_click(|_, w, cx| w.close_dialog(cx)),
                    ),
            )
    }
}
