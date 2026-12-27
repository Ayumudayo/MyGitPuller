use crate::*;
use gpui_kit::component::scroll::ScrollableElement as _;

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

    pub(crate) fn icon_btn(
        &self,
        id: &'static str,
        icon: IconName,
        tooltip: &'static str,
        intent: Intent,
        enabled: bool,
        cx: &Context<Self>,
    ) -> Button {
        Button::new(id)
            .icon(Icon::new(icon))
            .tooltip(tooltip)
            .accessibility_label(tooltip)
            .compact()
            .ghost()
            .disabled(!enabled)
            .on_click(cx.listener(move |s, _, w, cx| s.act(intent, w, cx)))
    }

    /// Footer / loading-panel description of the current background work.
    pub(crate) fn progress_text(&self) -> String {
        let l = self.locale;
        let p = &self.progress;
        match p.phase {
            Phase::Discovering => l.discovering(p.total),
            Phase::Inspecting => l.inspecting(p.done, p.total),
            Phase::Syncing => l.syncing(p.done, p.total),
            Phase::Idle => match self.busy {
                BusyGate::Idle => l.text(Text::Idle).into(),
                BusyGate::Scanning if self.loaded.is_some() => {
                    l.text(Text::RefreshingLibrary).into()
                }
                BusyGate::Scanning | BusyGate::SwitchingRoot => {
                    l.text(Text::ScanningLibrary).into()
                }
                BusyGate::Managing => l.text(Text::Manage).into(),
                BusyGate::Syncing | BusyGate::Retrying => l.text(Text::Preparing).into(),
            },
        }
    }

    pub(crate) fn pane(
        &self,
        w: &Window,
        has_banner: bool,
        cx: &Context<Self>,
    ) -> impl IntoElement {
        let l = self.locale;
        let idle = !self.is_visual_busy();
        let selected = self.selected_repo().is_some();
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let p = theme::palette(cx.theme().is_dark(), high);
        let mut tabs = div().flex().flex_wrap().items_center().gap_1();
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
                btn.secondary()
            } else {
                btn.ghost()
            });
        }
        let mut stream_filters = div().flex().flex_wrap().gap_1().px_2().pt_1();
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
        let row_btn = |id, label, icon, intent, enabled| {
            self.btn(id, label, Some(icon), intent, enabled, cx).ghost()
        };
        let terminal_tip = match self
            .settings
            .default_terminal
            .as_deref()
            .filter(|s| !s.is_empty() && *s != "ask")
        {
            Some(kind) => format!("{} · {kind}", l.text(Text::Terminal)),
            None => l.text(Text::Terminal).into(),
        };
        let actions = div()
            .flex()
            .flex_wrap()
            .items_center()
            .gap_1()
            .child(row_btn(
                "row-sync",
                l.text(Text::SyncThisRepository),
                IconName::Play,
                Intent::Single,
                idle && selected,
            ))
            .child(row_btn(
                "folder",
                l.text(Text::OpenFolder),
                IconName::FolderOpen,
                Intent::Folder,
                selected,
            ))
            .child(
                row_btn(
                    "terminal",
                    l.text(Text::Terminal),
                    IconName::Terminal,
                    Intent::Terminal,
                    selected,
                )
                .tooltip(terminal_tip),
            )
            .child(row_btn(
                "remote",
                l.text(Text::Remote),
                IconName::ExternalLink,
                Intent::Remote,
                selected,
            ))
            .child(row_btn(
                "locks",
                l.text(Text::CheckLocks),
                IconName::Lock,
                Intent::Locks,
                idle && selected,
            ))
            .child(row_btn(
                "copy",
                l.text(Text::Copy),
                IconName::Copy,
                Intent::Copy,
                selected,
            ));
        let archive = self.filter == Filter::Archive;
        let single_selected = selected && self.selected_paths.len() <= 1;
        let header = div()
            .flex()
            .flex_wrap()
            .items_center()
            .justify_between()
            .gap_2()
            .px_2()
            .py(px(5.))
            .bg(rgb(p.head_bg))
            .border_b_1()
            .border_color(cx.theme().border)
            .when(archive, |h| h.child(self.archive_header(cx)))
            .when(!archive, |h| h.child(tabs))
            .when(!archive && single_selected, |h| h.child(actions));
        let body = div()
            .id("detail-body")
            .test_support()
            .flex_1()
            .min_h_0()
            .size_full()
            .child(
                div()
                    .size_full()
                    .p_2()
                    .child(self.render_detail_content(cx))
                    .overflow_y_scrollbar()
                    .id("detail-scroll"),
            );
        let detail = div()
            .size_full()
            .min_h_0()
            .overflow_hidden()
            .flex()
            .flex_col()
            .child(header)
            .when(self.tab == 1 && single_selected && !archive, |panel| {
                panel.child(stream_filters)
            })
            .child(body);
        let compact = self.settings.table_density.as_deref() == Some("compact");
        let mut list = div()
            .size_full()
            .min_h_0()
            .flex()
            .flex_col()
            .border_t_1()
            .border_color(cx.theme().border);
        if self.table.read(cx).delegate().rows.is_empty() {
            let has_scope_filter =
                self.category.is_some() || !self.search.read(cx).value().is_empty();
            let filtered = self.filter != Filter::All || has_scope_filter;
            let (msg, show_reset) = if archive {
                if self.search.read(cx).value().is_empty() {
                    (l.text(Text::ArchiveEmpty), false)
                } else {
                    (l.text(Text::EmptyFiltered), true)
                }
            } else if self.filter == Filter::Excluded && !has_scope_filter {
                (l.text(Text::EmptyExcluded), false)
            } else if filtered {
                (l.text(Text::EmptyFiltered), true)
            } else {
                (l.text(Text::EmptyLibrary), false)
            };
            list = list.items_center().justify_center().gap_2().child(msg);
            if show_reset {
                list = list.child(
                    Button::new("reset-filters")
                        .label(l.text(Text::ClearFilters))
                        .on_click(cx.listener(|s, _, w, cx| {
                            s.category = None;
                            if s.filter != Filter::Archive {
                                s.filter = Filter::All;
                            }
                            s.search.update(cx, |i, cx| i.set_value("", w, cx));
                            s.refresh_rows(cx);
                        })),
                );
            }
        } else {
            list = list.child(
                DataTable::new(&self.table)
                    .bordered(false)
                    .when(compact, |t| t.small()),
            );
        }
        let view = cx.weak_entity();
        let chrome = px(120.) + if has_banner { px(68.) } else { px(0.) };
        let available = (w.viewport_size().height - chrome).max(px(240.));
        let ratio = clamp_ratio(self.settings.detail_ratio, 0.25, 0.80, 0.62);
        v_resizable("detail-split")
            .with_state(&self.detail_split)
            .child(
                resizable_panel()
                    .size(available * ratio)
                    .size_range(px(120.)..px(4000.))
                    .child(list),
            )
            .child(
                resizable_panel()
                    .size_range(px(130.)..px(4000.))
                    .child(detail),
            )
            .on_resize(move |state, w, cx| {
                if let [one, two] = state.read(cx).sizes().as_slice() {
                    let ratio =
                        (one.as_f32() / (one.as_f32() + two.as_f32()).max(1.)).clamp(0.25, 0.80);
                    let _ = view.update(cx, |s, cx| {
                        s.settings.detail_ratio = Some(ratio);
                        s.persist_window(w, cx)
                    });
                }
            })
    }

    pub(crate) fn command_bar(&self, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let idle = !self.is_visual_busy();
        let loaded = self.loaded.is_some();
        let retry_count = self.visible_retry(cx).len();
        let mode = self
            .loaded
            .as_ref()
            .map(|d| d.config.default_options.sync_mode())
            .unwrap_or_default();
        let pal = theme::palette(
            cx.theme().is_dark(),
            theme::high_contrast(self.settings.theme.as_deref()),
        );

        let menu_view = cx.weak_entity();
        let scope_count = self.sync_scope_count();
        let visible_count = self.visible_sync(cx).len();
        let sync_label = if loaded {
            l.sync_scope(self.category.as_deref(), scope_count)
        } else {
            l.text(Text::Sync).into()
        };
        let sync = DropdownButton::new("sync-split")
            .button(
                self.btn(
                    "sync",
                    l.text(Text::Sync),
                    Some(IconName::Play),
                    Intent::Sync,
                    idle && loaded,
                    cx,
                )
                .label(sync_label)
                .tooltip(if loaded {
                    l.sync_scope_tip(self.category.as_deref(), scope_count)
                } else {
                    l.text(Text::SyncShortcut).into()
                }),
            )
            .primary()
            .disabled(!idle || !loaded)
            .menu_accessibility_label(l.text(Text::More))
            .dropdown_menu(move |menu, _, _| {
                let preview_view = menu_view.clone();
                let retry_view = menu_view.clone();
                let visible_view = menu_view.clone();
                // Only offered when the search or a filter narrows the list.
                let menu = if visible_count > 0 && visible_count < scope_count {
                    menu.item(
                        PopupMenuItem::new(l.sync_visible(visible_count))
                            .icon(IconName::Play)
                            .on_click(move |_, w, cx| {
                                let _ = visible_view
                                    .update(cx, |s, cx| s.act(Intent::SyncVisible, w, cx));
                            }),
                    )
                } else {
                    menu
                };
                menu.item(
                    PopupMenuItem::new(l.text(Text::Preview))
                        .icon(IconName::Eye)
                        .on_click(move |_, w, cx| {
                            let _ = preview_view.update(cx, |s, cx| s.act(Intent::Preview, w, cx));
                        }),
                )
                .item(
                    PopupMenuItem::new(format!(
                        "{} ({retry_count})",
                        l.text(Text::RetryFailedOnly)
                    ))
                    .icon(IconName::RotateCcw)
                    .disabled(retry_count == 0)
                    .on_click(move |_, w, cx| {
                        let _ = retry_view.update(cx, |s, cx| s.act(Intent::Retry, w, cx));
                    }),
                )
            });

        let (mode_label, (mode_bg, _)) = match mode {
            SyncMode::ForceMirror => (Text::Force, pal.badge(Diagnostic::Warning)),
            SyncMode::SafeFastForward => (Text::Safe, pal.badge(Diagnostic::Updated)),
            SyncMode::FetchOnly => (Text::Fetch, pal.neutral_badge()),
        };
        let mode_view = cx.weak_entity();
        let mode_chip = div()
            .id("mode-chip-wrap")
            .rounded_md()
            .bg(rgb(mode_bg))
            .child(
                Button::new("mode-chip")
                    .compact()
                    .ghost()
                    .when(mode == SyncMode::ForceMirror, |b| {
                        b.icon(Icon::new(IconName::TriangleAlert))
                    })
                    .label(format!(
                        "{}: {}",
                        l.text(Text::ModeLabel),
                        l.text(mode_label)
                    ))
                    .tooltip(l.text(Text::Mode))
                    .disabled(!idle || !loaded)
                    .dropdown_menu(move |mut menu, _, _| {
                        for (m, key) in [
                            (SyncMode::ForceMirror, Text::Force),
                            (SyncMode::SafeFastForward, Text::Safe),
                            (SyncMode::FetchOnly, Text::Fetch),
                        ] {
                            let view = mode_view.clone();
                            menu = menu.item(
                                PopupMenuItem::new(l.text(key)).checked(m == mode).on_click(
                                    move |_, w, cx| {
                                        let _ = view.update(cx, |s, cx| s.set_mode(m, w, cx));
                                    },
                                ),
                            );
                        }
                        menu
                    }),
            );

        let root_text = self
            .root
            .as_ref()
            .or(self.scanning_root.as_ref())
            .map(|p| p.display().to_string())
            .unwrap_or_else(|| l.text(Text::ChooseRoot).into());
        let current_root = self.root.clone();
        let recent: Vec<PathBuf> = self
            .settings
            .recent_library_roots
            .iter()
            .filter(|p| {
                current_root.as_ref().is_none_or(|r| {
                    mygitpuller_core::path::identity(r) != mygitpuller_core::path::identity(p)
                })
            })
            .take(5)
            .cloned()
            .collect();
        let root_view = cx.weak_entity();
        let root_button = Button::new("root")
            .compact()
            .ghost()
            .dropdown_caret(true)
            .icon(Icon::new(IconName::Folder))
            .tooltip(root_text.clone())
            .accessibility_label(root_text.clone())
            .child(
                div()
                    .min_w_0()
                    .truncate()
                    .font_family(MONO_FONT)
                    .child(root_text),
            )
            .dropdown_menu(move |mut menu, _, _| {
                let open_view = root_view.clone();
                let open_root = current_root.clone();
                menu = menu.item(
                    PopupMenuItem::new(l.text(Text::OpenLibraryFolder))
                        .icon(IconName::FolderOpen)
                        .disabled(open_root.is_none())
                        .on_click(move |_, _, cx| {
                            if let Some(p) = &open_root {
                                let _ = open_view.update(cx, |s, cx| {
                                    s.open_folder(p);
                                    cx.notify();
                                });
                            }
                        }),
                );
                if !recent.is_empty() {
                    menu = menu.separator().label(l.text(Text::RecentLibraries));
                    for p in &recent {
                        let label = p.display().to_string();
                        let target = p.clone();
                        let view = root_view.clone();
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
                                let _ = view.update(cx, |s, cx| s.scan(target.clone(), w, cx));
                            }),
                        );
                    }
                }
                let other_view = root_view.clone();
                menu.separator().item(
                    PopupMenuItem::new(l.text(Text::OpenAnotherLibrary))
                        .icon(IconName::Folder)
                        .disabled(!idle)
                        .on_click(move |_, w, cx| {
                            let _ = other_view.update(cx, |s, cx| s.act(Intent::Root, w, cx));
                        }),
                )
            });

        div()
            .id("command-bar")
            .flex()
            .items_center()
            .gap_2()
            .px_2()
            .py_1()
            .border_b_1()
            .border_color(cx.theme().border)
            .child(
                img(LOGO.clone())
                    .id("app-logo")
                    .size(px(22.))
                    .flex_shrink_0(),
            )
            .child(sync)
            .child(
                self.btn(
                    "add-repo",
                    l.text(Text::AddShort),
                    Some(IconName::Plus),
                    Intent::Add,
                    idle && loaded,
                    cx,
                )
                .tooltip(l.text(Text::AddShortcut))
                .outline(),
            )
            .when(!idle, |bar| {
                bar.child(
                    self.btn(
                        "cancel",
                        l.text(Text::Cancel),
                        Some(IconName::Square),
                        Intent::Cancel,
                        true,
                        cx,
                    )
                    .tooltip(l.text(Text::CancelShortcut))
                    .danger(),
                )
            })
            .child(mode_chip)
            .child(
                div()
                    .id("root-wrap")
                    .flex_1()
                    .min_w_0()
                    .flex()
                    .child(root_button),
            )
            .child(self.icon_btn(
                "rescan",
                IconName::RefreshCw,
                l.text(Text::RescanShortcut),
                Intent::Rescan,
                idle && loaded,
                cx,
            ))
            .child(self.notifications(cx))
            .child(self.icon_btn(
                "settings",
                IconName::Settings,
                l.text(Text::SettingsShortcut),
                Intent::Settings,
                true,
                cx,
            ))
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
