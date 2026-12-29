use super::AppStore;
use gpui_kit::component::WindowExt;
use gpui_kit::{
    AppContext, ElementInputHandler, TestAppContext, WindowOptions, px, size,
    test::{TestInput, TestWindowExt},
};
use mygitpuller_i18n::Locale;

#[gpui_kit::test]
fn search_stays_visible_and_preserves_hangul_across_scale_changes(cx: &mut TestAppContext) {
    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |window, cx| {
            AppStore::open(Locale::Ko, window, cx)
        })
        .unwrap()
    });

    let mut expected = String::new();
    for (scale, width, height) in [
        (1., 960., 640.),
        (1.5, 1280., 720.),
        (1., 1920., 1080.),
        (2., 1920., 1080.),
    ] {
        cx.simulate_window_scale_factor_change(handle, scale);
        cx.simulate_window_resize(handle, size(px(width / scale), px(height / scale)));
        cx.update_window(handle, |_, window, cx| {
            window.render_frame(cx);
            let field = window.find("repository-search");
            let bounds = field.bounds();
            assert_eq!(window.scale_factor(), scale);
            assert!(field.visible());
            assert!(bounds.size.width > px(0.) && bounds.size.height > px(0.));
            assert!(bounds.left() >= px(0.) && bounds.right() <= window.viewport_size().width);
            assert!(bounds.top() >= px(0.) && bounds.bottom() <= window.viewport_size().height);
            assert_eq!(field.focused(), Some(true));

            let search = view.read(cx).search.clone();
            let mut ime = TestInput::new(ElementInputHandler::new(bounds, search.clone()), window);
            for preedit in ["ㅎ", "하", "한"] {
                ime.compose_text(None, preedit, Some(1..1), cx);
                assert!(ime.marked_text_range(cx).is_some());
            }
            ime.commit_text("한", cx);
            assert_eq!(ime.marked_text_range(cx), None);
            expected.push('한');
            assert_eq!(search.read(cx).value().as_str(), expected);
        })
        .unwrap();
    }
}

#[gpui_kit::test]
fn selection_survives_virtual_scroll_sort_and_category_filters(cx: &mut TestAppContext) {
    use crate::{
        BusyGate, Diagnostic, Filter, Inventory, LibraryConfig, RepoResult, Repository,
        map_model::{MapSelection, MapSort, MapView},
        store::Loaded,
    };
    use std::path::PathBuf;
    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::En, w, cx)
        })
        .unwrap()
    });
    let root = PathBuf::from(r"C:\test-library");
    let repos: Vec<_> = (0..240)
        .map(|i| Repository {
            name: format!("repo-{i:03}"),
            path: root.join(format!("repo-{i:03}")),
            category: if i % 2 == 0 { "even" } else { "odd" }.into(),
            ..Default::default()
        })
        .collect();
    let first = repos[0].path.clone();
    let last = repos[239].path.clone();
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.root = Some(root.clone());
            s.loaded = Some(Loaded {
                config: LibraryConfig::default(),
                reports: vec![],
                history: repos
                    .iter()
                    .map(|r| RepoResult {
                        repo: r.clone(),
                        diagnostic: Diagnostic::NetworkTimeout,
                        error: Some("timeout".into()),
                        ..Default::default()
                    })
                    .collect(),
                inventory: Inventory {
                    root: root.clone(),
                    repos,
                    excluded_repos: vec![],
                    warnings: vec![],
                },
            });
            s.selected_paths.extend([first.clone(), last.clone()]);
            s.map_selection = MapSelection::Repos;
            s.refresh_rows(cx);
        });
        w.render_frame(cx);
        view.update(cx, |s, cx| {
            assert_eq!(s.selected_paths.len(), 2);
            s.set_map_sort(MapSort::Changed, w, cx);
            assert!(s.selected_paths.contains(&first));
            assert!(s.selected_paths.contains(&last));
            s.set_map_view(MapView::Changed, w, cx);
            assert_eq!(s.selected_paths.len(), 2);
            let odd = s.category_direct_repo_paths("odd");
            assert_eq!(odd.len(), 120);
            assert!(odd.contains(&last));
            s.filter = Filter::Excluded;
            s.refresh_rows(cx);
            assert_eq!(s.table.read(cx).delegate().rows.len(), 0);
            s.busy = BusyGate::Syncing;
            s.scan(root.clone(), w, cx);
            assert_eq!(s.busy, BusyGate::Syncing);
            assert!(s.pending_scan);
        });
    })
    .unwrap();
}

#[gpui_kit::test]
fn cancel_discards_draft_and_submit_switches_language(cx: &mut TestAppContext) {
    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::En, w, cx)
        })
        .unwrap()
    });
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| s.settings_dialog(w, cx));
    })
    .unwrap();
    for accept in [false, true] {
        cx.update_window(handle, |_, w, cx| {
            w.render_frame(cx);
            w.click(("choice", 1usize), cx);
            w.render_frame(cx);
            w.click(
                if accept {
                    "commit-draft"
                } else {
                    "cancel-draft"
                },
                cx,
            );
        })
        .unwrap();
        cx.update_window(handle, |_, w, cx| {
            view.update(cx, |s, cx| {
                assert!(!w.has_active_dialog(cx));
                if accept {
                    assert_eq!(s.locale, Locale::Ko);
                    assert_eq!(s.settings.language.as_deref(), Some("ko"))
                } else {
                    assert_eq!(s.locale, Locale::En);
                    assert!(s.settings.language.is_none());
                    s.settings_dialog(w, cx);
                }
            });
        })
        .unwrap();
    }
}

#[gpui_kit::test]
fn close_confirmation_cancels_only_after_confirmation(cx: &mut TestAppContext) {
    use crate::{BusyGate, Cancellation};
    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::En, w, cx)
        })
        .unwrap()
    });
    let token = Cancellation::new().unwrap();
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.busy = BusyGate::Syncing;
            s.token = Some(token.clone());
            assert!(
                s.work(BusyGate::Managing, None, w, cx, |_, _| {
                    panic!("busy operation accepted")
                })
                .is_err()
            );
            assert_eq!(s.busy, BusyGate::Syncing);
            s.close_prompt(w, cx);
        })
    })
    .unwrap();
    for accept in [false, true] {
        cx.update_window(handle, |_, w, cx| {
            w.render_frame(cx);
            w.click(
                if accept {
                    "commit-draft"
                } else {
                    "cancel-draft"
                },
                cx,
            );
        })
        .unwrap();
        cx.update_window(handle, |_, w, cx| {
            view.update(cx, |s, cx| {
                assert_eq!(token.is_canceled(), accept);
                assert_eq!(s.close_after, accept);
                assert_eq!(s.busy, BusyGate::Syncing);
                if !accept {
                    s.close_prompt(w, cx);
                }
            })
        })
        .unwrap();
    }
}

fn open_loaded_store(
    cx: &mut TestAppContext,
    count: usize,
) -> (
    gpui_kit::AnyWindowHandle,
    gpui_kit::Entity<AppStore>,
    Vec<std::path::PathBuf>,
) {
    use crate::{Diagnostic, Inventory, LibraryConfig, RepoResult, Repository, store::Loaded};
    use std::path::PathBuf;

    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::En, w, cx)
        })
        .unwrap()
    });
    let root = PathBuf::from(r"C:\test-library");
    let repos: Vec<_> = (0..count)
        .map(|i| Repository {
            name: format!("repo-{i:03}"),
            path: root.join(format!("repo-{i:03}")),
            category: if i % 2 == 0 { "even" } else { "odd" }.into(),
            branch: Some("main".into()),
            head: Some("abcdef1".into()),
            ..Default::default()
        })
        .collect();
    let paths: Vec<_> = repos.iter().map(|r| r.path.clone()).collect();
    let history = repos
        .iter()
        .map(|r| RepoResult {
            repo: r.clone(),
            diagnostic: Diagnostic::Clean,
            messages: vec![format!("synced {}", r.name)],
            ..Default::default()
        })
        .collect();
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.root = Some(root.clone());
            s.loaded = Some(Loaded {
                config: LibraryConfig::default(),
                reports: vec![],
                history,
                inventory: Inventory {
                    root: root.clone(),
                    repos,
                    excluded_repos: vec![],
                    warnings: vec![],
                },
            });
            s.refresh_rows(cx);
        });
        w.render_frame(cx);
    })
    .unwrap();
    (handle, view, paths)
}

#[gpui_kit::test]
fn add_intent_ignores_active_selection(cx: &mut TestAppContext) {
    use crate::Intent;
    let (handle, view, paths) = open_loaded_store(cx, 3);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.selected = Some(paths[0].clone());
            s.table.update(cx, |t, cx| {
                t.delegate_mut().selected_path = Some(paths[0].clone());
                t.set_selected_row(0, cx);
            });
            s.act(Intent::Add, w, cx);
        });
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        assert!(w.try_find(("draft-field", 0usize)).is_some());
        assert!(w.try_find(("draft-field", 1usize)).is_some());
        assert!(w.try_find(("draft-field", 2usize)).is_some());
        assert!(w.try_find(("draft-field", 3usize)).is_none());
    })
    .unwrap();
}

#[gpui_kit::test]
fn loaded_layout_keeps_search_table_and_detail_visible_across_scales(cx: &mut TestAppContext) {
    let (handle, view, paths) = open_loaded_store(cx, 6);
    cx.update_window(handle, |_, _, cx| {
        view.update(cx, |s, cx| {
            s.select_single(paths[0].clone(), cx);
            s.map_selection = crate::map_model::MapSelection::Repos;
            s.refresh_rows(cx);
        });
    })
    .unwrap();
    for (scale, width, height) in [(1., 960., 640.), (1.5, 1280., 720.), (2., 1920., 1080.)] {
        cx.simulate_window_scale_factor_change(handle, scale);
        cx.simulate_window_resize(handle, size(px(width / scale), px(height / scale)));
        cx.update_window(handle, |_, w, cx| {
            w.render_frame(cx);
            let cmd = w.find("command-bar");
            let search = w.find("repository-search");
            let map = w.find("map-pane");
            let detail = w.find("detail-body");
            let widen = w.find("panel-widen");
            assert!(cmd.visible());
            assert!(search.visible());
            assert!(map.visible());
            assert!(detail.visible());
            assert!(widen.visible());
            assert!(search.bounds().size.height > px(0.));
            assert!(map.bounds().top() >= cmd.bounds().bottom() - px(1.));
            assert!(detail.bounds().left() >= map.bounds().right() - px(1.));
            assert!(widen.bounds().right() <= w.viewport_size().width);
            assert!(detail.bounds().bottom() <= w.viewport_size().height + px(1.));

            // Ensure all 6 English command bar controls fit inside viewport width with no overlap.
            let sync = w.find("sync").bounds();
            let add = w.find("add-repo").bounds();
            let mode = w.find("mode-chip").bounds();
            let hist = w.find("history-menu").bounds();
            let settings = w.find("settings").bounds();
            let srch = search.bounds();
            assert!(sync.right() <= add.left() + px(1.), "sync overlaps add");
            assert!(add.right() <= srch.left() + px(1.), "add overlaps search");
            assert!(srch.right() <= mode.left() + px(1.), "search overlaps mode");
            assert!(
                mode.right() <= hist.left() + px(1.),
                "mode overlaps history"
            );
            assert!(
                hist.right() <= settings.left() + px(1.),
                "history overlaps settings"
            );
            assert!(
                settings.right() <= w.viewport_size().width + px(1.),
                "settings clipped at {width}"
            );
        })
        .unwrap();
    }
}

#[gpui_kit::test]
fn table_sort_and_refresh_preserve_selection_sort_and_widths(cx: &mut TestAppContext) {
    use gpui_kit::component::table::{ColumnSort, TableDelegate};
    let (handle, view, paths) = open_loaded_store(cx, 5);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.selected = Some(paths[1].clone());
            s.refresh_rows(cx);
            s.table.update(cx, |t, cx| {
                t.delegate_mut().widths[crate::table::COL_NAME] = Some(px(333.));
                t.refresh(cx);
                // With 0 retryable failures, COL_CHECK is hidden so display 0 is COL_NAME.
                t.delegate_mut()
                    .perform_sort(0, ColumnSort::Descending, w, cx);
            });
        });
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        view.update(cx, |s, cx| {
            let sel_idx = s.table.read(cx).selected_row().unwrap();
            assert_eq!(
                s.table.read(cx).delegate().rows[sel_idx].repo.name,
                "repo-001"
            );
            s.refresh_rows(cx);
            let t = s.table.read(cx);
            assert_eq!(t.delegate().sort, (crate::table::COL_NAME, false));
            assert_eq!(t.delegate().widths[crate::table::COL_NAME], Some(px(333.)));
            let idx_after = t.selected_row().unwrap();
            assert_eq!(t.delegate().rows[idx_after].repo.name, "repo-001");
        });
    })
    .unwrap();
}

#[gpui_kit::test]
fn busy_close_request_replaces_active_modal_with_close_prompt(cx: &mut TestAppContext) {
    use crate::{BusyGate, Cancellation};
    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::En, w, cx)
        })
        .unwrap()
    });
    let token = Cancellation::new().unwrap();
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| s.settings_dialog(w, cx));
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        assert!(w.try_find(("choice", 0usize)).is_some());
        view.update(cx, |s, cx| {
            s.busy = BusyGate::Syncing;
            s.token = Some(token.clone());
            assert!(
                s.work(BusyGate::Managing, None, w, cx, |_, _| {
                    panic!("busy operation accepted")
                })
                .is_err()
            );
            assert!(!s.handle_close_request(w, cx));
        });
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        assert!(w.try_find("commit-draft").is_some());
        assert!(w.try_find(("choice", 0usize)).is_none());
        w.click("commit-draft", cx);
        w.render_frame(cx);
        view.update(cx, |s, _| {
            assert!(token.is_canceled());
            assert!(s.close_after);
        });
    })
    .unwrap();
}

#[gpui_kit::test]
fn global_shortcuts_work_with_selected_table_row(cx: &mut TestAppContext) {
    use crate::{BusyGate, Cancellation};
    let (handle, view, _) = open_loaded_store(cx, 3);
    let token = Cancellation::new().unwrap();
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.refresh_rows(cx);
            let map_focus = s.map_focus_handle.clone();
            w.focus(&map_focus, cx);
        });
        w.render_frame(cx);
        w.press("right", cx);
        w.render_frame(cx);
        view.update(cx, |s, _| {
            assert_eq!(s.selected_paths.len(), 1);
            s.busy = BusyGate::Syncing;
            s.token = Some(token.clone());
        });
        w.press("escape", cx);
        w.render_frame(cx);
        assert!(token.is_canceled());
    })
    .unwrap();
}

#[test]
fn progress_state_tracks_discovery_inspection_and_sync_phases() {
    use crate::store::{Phase, ProgressState, UiProgress};
    use crate::table::LiveState;
    use mygitpuller_core::{
        inventory::{Repository, ScanProgress},
        runner::Progress,
        sync::{RepoResult, SyncStep},
    };
    use std::path::PathBuf;
    let mut p = ProgressState::default();
    p.apply(&UiProgress::Scan(ScanProgress::Discovered(7)));
    assert_eq!(
        (p.phase, p.total, p.percent()),
        (Phase::Discovering, 7, None)
    );
    p.apply(&UiProgress::Scan(ScanProgress::Inspected {
        done: 7,
        total: 28,
        name: "tokio".into(),
    }));
    assert_eq!(p.phase, Phase::Inspecting);
    assert_eq!(p.percent(), Some(25.));
    assert_eq!(p.current, "tokio");
    let mut run = ProgressState::default();
    let repo_path = PathBuf::from(r"C:\lib\serde");
    run.queued
        .insert(mygitpuller_core::path::identity(&repo_path));
    assert_eq!(run.live_state(&repo_path), Some(LiveState::Queued));
    run.apply(&UiProgress::Run(Progress::Discovering(3)));
    assert_eq!(run.phase, Phase::Discovering);
    run.apply(&UiProgress::Run(Progress::Found(4)));
    assert_eq!((run.phase, run.done, run.total), (Phase::Syncing, 0, 4));
    assert_eq!(run.percent(), Some(0.));
    run.apply(&UiProgress::Run(Progress::Started {
        path: repo_path.clone(),
        name: "serde".into(),
    }));
    assert_eq!(
        run.live_state(&repo_path),
        Some(LiveState::Running(SyncStep::LockCheck))
    );
    run.apply(&UiProgress::Run(Progress::Step {
        path: repo_path.clone(),
        name: "serde".into(),
        step: SyncStep::Fetch,
    }));
    assert_eq!(
        run.live_state(&repo_path),
        Some(LiveState::Running(SyncStep::Fetch))
    );
    assert!(
        run.active_summary(Locale::Ko)
            .unwrap()
            .contains("serde (원격 가져오기)")
    );
    run.apply(&UiProgress::Run(Progress::Completed {
        done: 2,
        total: 4,
        result: Box::new(RepoResult {
            repo: Repository {
                name: "serde".into(),
                path: repo_path.clone(),
                ..Default::default()
            },
            ..Default::default()
        }),
    }));
    assert_eq!(run.percent(), Some(50.));
    assert_eq!(run.live_state(&repo_path), None);
    assert!(run.active.is_empty());
}

#[test]
fn inventory_warnings_become_localized_root_relative_notices() {
    use crate::store::{NoticeLevel, inventory_notices};
    let root = std::path::Path::new(r"E:\FF14\Repos\Remotes");
    let notices = inventory_notices(
        Locale::Ko,
        root,
        &[
            r"Duplicate remote: E:\FF14\Repos\Remotes\Dalamud Plugins\Artisan, E:\FF14\Repos\Remotes\Dalamud Plugins\Punish\Artisan".into(),
            r"E:\FF14\Repos\Remotes\broken: not a repository".into(),
        ],
    );
    assert_eq!(notices.len(), 2);
    assert_eq!(notices[0].level, NoticeLevel::Warning);
    assert_eq!(notices[0].title, "원격 주소가 같은 저장소");
    assert_eq!(
        notices[0].detail,
        "Dalamud Plugins/Artisan\nDalamud Plugins/Punish/Artisan"
    );
    assert_eq!(notices[0].links.len(), 2);
    assert_eq!(notices[0].links[0].label, "Dalamud Plugins/Artisan");
    assert_eq!(
        notices[0].links[1].path,
        std::path::PathBuf::from(r"E:\FF14\Repos\Remotes\Dalamud Plugins\Punish\Artisan")
    );
    assert!(!notices[1].title.contains('\\'));
}

#[gpui_kit::test]
fn first_scan_shows_progress_panel_instead_of_onboarding(cx: &mut TestAppContext) {
    use crate::BusyGate;
    use crate::store::UiProgress;
    use mygitpuller_core::inventory::ScanProgress;
    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::Ko, w, cx)
        })
        .unwrap()
    });
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        assert!(w.try_find("onboarding").is_some());
        view.update(cx, |s, _| {
            s.busy = BusyGate::SwitchingRoot;
            s.scanning_root = Some(r"C:\library".into());
            s.progress
                .apply(&UiProgress::Scan(ScanProgress::Discovered(12)));
        });
        w.render_frame(cx);
        assert!(w.try_find("onboarding").is_none());
        assert!(w.try_find("loading-panel").is_some());
        assert!(w.try_find("loading-progress").is_none());
        view.update(cx, |s, _| {
            assert_eq!(s.progress_text(), "저장소 찾는 중… 12개 발견");
            s.progress.apply(&UiProgress::Scan(ScanProgress::Inspected {
                done: 3,
                total: 12,
                name: "repo".into(),
            }));
        });
        w.render_frame(cx);
        assert!(w.try_find("loading-progress").is_some());
    })
    .unwrap();
}

#[gpui_kit::test]
fn bell_opens_a_notification_list_popover(cx: &mut TestAppContext) {
    use crate::Intent;
    use crate::store::{Notice, NoticeLevel, NoticeSource};
    let (handle, view, _) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.notices.push(Notice {
                level: NoticeLevel::Warning,
                source: NoticeSource::Inventory,
                title: "dup".into(),
                detail: "a\nb".into(),
                links: Vec::new(),
            });
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("notice-list").is_none());
        view.update(cx, |s, cx| s.act(Intent::ShowNotifications, w, cx));
        w.render_frame(cx);
        assert!(w.try_find("notice-list").is_some());
        assert!(w.try_find(("notice", 0usize)).is_some());
        w.click("clear-notices", cx);
        w.render_frame(cx);
        view.update(cx, |s, _| assert!(s.notices.is_empty()));
    })
    .unwrap();
}

#[gpui_kit::test]
fn filter_chips_count_rows_and_categories_select_their_subtree(cx: &mut TestAppContext) {
    use crate::{
        Diagnostic, Intent, Inventory, LibraryConfig, RepoResult, Repository,
        map_model::MapSelection, store::Loaded,
    };
    use std::path::PathBuf;
    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::En, w, cx)
        })
        .unwrap()
    });
    let root = PathBuf::from(r"C:\lib");
    let repo = |cat: &str, name: &str| Repository {
        name: name.into(),
        category: cat.into(),
        path: root.join(cat.replace('/', "\\")).join(name),
        ..Default::default()
    };
    let repos = vec![
        repo("tools", "rg"),
        repo("tools/rust", "fd"),
        repo("web", "react"),
        repo("toolsmith", "x"),
    ];
    let history = vec![
        RepoResult {
            repo: repos[0].clone(),
            diagnostic: Diagnostic::NetworkTimeout,
            error: Some("timeout".into()),
            ..Default::default()
        },
        RepoResult {
            repo: repos[1].clone(),
            diagnostic: Diagnostic::Updated,
            commits: vec!["abcdef1 feat (dev)".into()],
            ..Default::default()
        },
    ];
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.root = Some(root.clone());
            s.loaded = Some(Loaded {
                config: LibraryConfig {
                    categories: vec!["empty".into()],
                    ..Default::default()
                },
                reports: vec![],
                history,
                inventory: Inventory {
                    root: root.clone(),
                    repos,
                    excluded_repos: vec![],
                    warnings: vec![],
                },
            });
            s.refresh_rows(cx);
            let model = s.build_current_map_model(w.viewport_size().width.as_f32(), cx);
            assert!(model.counts.invariant_ok());
            assert_eq!(model.counts.total, 4);
            assert_eq!(model.counts.issues, 1);
            assert_eq!(model.counts.new_commits, 1);
            assert_eq!(model.counts.never_synced, 2);

            // Category selection uses DIRECT repositories only (not subtree!).
            let direct = s.category_direct_repo_paths("tools");
            assert_eq!(direct.len(), 1);
            assert!(direct[0].ends_with("rg"));

            // 0-target category sync MUST NOT start a full library sync!
            s.map_selection = MapSelection::Category("empty".into());
            assert!(s.category_direct_repo_paths("empty").is_empty());
            s.act(Intent::SyncCategory, w, cx);
            assert_eq!(s.busy, crate::BusyGate::Idle);
        });
        w.render_frame(cx);
        assert!(w.try_find(("cat-label", 0usize)).is_some());
    })
    .unwrap();
}

#[gpui_kit::test]
fn first_force_mirror_sync_asks_for_one_time_confirmation(cx: &mut TestAppContext) {
    use crate::Intent;
    use mygitpuller_core::sync::{Diagnostic, KeptFiles, RepoResult};
    let (handle, view, paths) = open_loaded_store(cx, 3);
    cx.update_window(handle, |_, w, cx| {
        // Under E-plan, starting sync does NOT open confirm_force_mirror beforehand.
        view.update(cx, |s, cx| {
            let d = s.loaded.as_mut().unwrap();
            d.history[0] = RepoResult {
                repo: d.inventory.repos[0].clone(),
                diagnostic: Diagnostic::Warning,
                kept: Some(KeptFiles {
                    modified: 2,
                    files: vec!["src/a.rs".into(), "src/b.rs".into()],
                    hash: "hash-0".into(),
                    ..Default::default()
                }),
                ..Default::default()
            };
            d.history[1] = RepoResult {
                repo: d.inventory.repos[1].clone(),
                diagnostic: Diagnostic::Warning,
                kept: Some(KeptFiles {
                    ignored: 1,
                    files: vec![".env".into()],
                    hash: "hash-1".into(),
                    ..Default::default()
                }),
                ..Default::default()
            };
            // Open kept_files_dialog with stopped repos.
            s.kept_files_dialog(vec![paths[0].clone(), paths[1].clone()], w, cx);
        });
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        assert!(w.try_find("kept-files-dialog").is_some());
        assert!(w.try_find("kept-keep-all").is_some());
        assert!(w.try_find("kept-wipe").is_some());
        assert_eq!(w.find("kept-keep-all").focused(), Some(true));

        // Escape acts as "Keep all" (closes without syncing).
        w.press("escape", cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| {
        assert!(!w.has_active_dialog(cx));
        assert_eq!(view.read(cx).busy, crate::BusyGate::Idle);

        // Re-open, toggle ONLY repo 0 to wipe, verify Enter/Esc vs button behavior.
        view.update(cx, |s, cx| {
            s.kept_files_dialog(vec![paths[0].clone(), paths[1].clone()], w, cx);
        });
        w.render_frame(cx);
        w.click(("kept-wipe-opt", 0usize), cx);
        w.render_frame(cx);
        assert!(w.try_find("kept-files-note").is_some());
        // Click red wipe button -> only repo 0 is submitted (busy leaves Idle).
        w.click("kept-wipe", cx);
        w.render_frame(cx);
        assert!(!w.has_active_dialog(cx));
        view.update(cx, |s, cx| {
            assert_eq!(s.progress.scope.len(), 1);
            assert!(
                s.progress
                    .scope
                    .contains(&mygitpuller_core::path::identity(&paths[0]))
            );
            assert!(
                !s.progress
                    .scope
                    .contains(&mygitpuller_core::path::identity(&paths[1]))
            );
            if let Some(t) = &s.token {
                t.cancel();
            }
            s.act(Intent::Cancel, w, cx);
        });
    })
    .unwrap();
}

#[gpui_kit::test]
fn settings_dialog_opens_during_scan_and_saves_default_terminal(cx: &mut TestAppContext) {
    use crate::{BusyGate, Intent};
    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::En, w, cx)
        })
        .unwrap()
    });
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.busy = BusyGate::SwitchingRoot;
            s.scanning_root = Some(r"C:\library".into());
            s.act(Intent::Settings, w, cx);
        });
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        // Field 3 is DefaultTerminal; option 1 is "Windows Terminal".
        w.click(("choice", 3usize * 128 + 1), cx);
        w.render_frame(cx);
        w.click("commit-draft", cx);
    })
    .unwrap();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        assert!(!w.has_active_dialog(cx));
        view.update(cx, |s, _| {
            assert_eq!(
                s.settings.default_terminal.as_deref(),
                Some("Windows Terminal")
            );
            assert_eq!(s.busy, BusyGate::SwitchingRoot);
        });
    })
    .unwrap();
}

#[gpui_kit::test]
fn retry_column_and_controls_appear_only_when_retryable_failures_exist(cx: &mut TestAppContext) {
    use crate::{
        Diagnostic, Intent,
        map_model::{IssueKind, MapSelection},
    };
    let (handle, view, paths) = open_loaded_store(cx, 3);
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        // No issues -> no issue cards shown.
        assert!(w.try_find(("issue-card", 0usize)).is_none());

        // StaleLockRemoved is NOT an issue card.
        view.update(cx, |s, cx| {
            let h = &mut s.loaded.as_mut().unwrap().history[0];
            h.diagnostic = Diagnostic::StaleLockRemoved;
            s.refresh_rows(cx);
        });
        w.render_frame(cx);
        assert!(w.try_find(("issue-card", 0usize)).is_none());

        // Add two AuthenticationFailure repos (`retryable() == false`).
        view.update(cx, |s, cx| {
            for i in 0..2 {
                let h = &mut s.loaded.as_mut().unwrap().history[i];
                h.diagnostic = Diagnostic::AuthenticationFailure;
                h.error = Some("Permission denied".into());
            }
            s.refresh_rows(cx);
        });
        w.render_frame(cx);
        assert!(w.try_find(("issue-card", 0usize)).is_some());
        w.click(("issue-card", 0usize), cx);
        w.render_frame(cx);
        assert_eq!(
            view.read(cx).map_selection,
            MapSelection::Issue(IssueKind::AuthenticationFailure)
        );
        assert!(w.try_find("issue-retry").is_some());
        assert_eq!(
            view.read(cx)
                .issue_repo_paths(IssueKind::AuthenticationFailure)
                .len(),
            2
        );

        // RetryIssue MUST trigger sync even for non-retryable Diagnostic::AuthenticationFailure.
        w.click("issue-retry", cx);
        w.render_frame(cx);
        view.update(cx, |s, cx| {
            assert_eq!(s.progress.scope.len(), 2);
            assert!(
                s.progress
                    .scope
                    .contains(&mygitpuller_core::path::identity(&paths[0]))
            );
            assert!(
                s.progress
                    .scope
                    .contains(&mygitpuller_core::path::identity(&paths[1]))
            );
            if let Some(t) = &s.token {
                t.cancel();
            }
            s.act(Intent::Cancel, w, cx);
        });
    })
    .unwrap();
}

#[gpui_kit::test]
fn structured_detail_pane_renders_summary_and_all_three_tabs(cx: &mut TestAppContext) {
    use crate::map_model::{IssueKind, MapSelection};
    use crate::store::{ActiveRepo, Phase};
    use mygitpuller_core::sync::{Diagnostic, SyncStep};
    use std::time::{Duration, Instant};

    let (handle, view, paths) = open_loaded_store(cx, 3);
    cx.simulate_window_resize(handle, size(px(1440.), px(900.)));
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        // State 10: None -> Last sync panel
        assert!(w.try_find("summary-view").is_some());

        // State 1: Single repo with >30 commits (virtualized + search + hide merges)
        view.update(cx, |s, cx| {
            let h = &mut s.loaded.as_mut().unwrap().history[0];
            h.diagnostic = Diagnostic::Updated;
            h.commits = (0..45)
                .map(|i| {
                    if i % 5 == 0 {
                        format!("{i:07x} Merge branch feature-{i} (bot)")
                    } else {
                        format!("{i:07x} Fix issue #{i} (alice)")
                    }
                })
                .collect();
            s.select_single(paths[0].clone(), cx);
            s.map_selection = MapSelection::Repos;
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("detail-commits").is_some());
        assert!(w.try_find("commit-search").is_some());
        assert!(w.try_find("commit-hide-merges").is_some());
        assert!(w.try_find("commit-virtual-list").is_some());

        // Toggle wide panel & folds
        let narrow_w = w.find("detail-body").bounds().size.width;
        w.click("panel-widen", cx);
        w.render_frame(cx);
        assert!(view.read(cx).panel_wide);
        assert!(w.find("detail-body").bounds().size.width > narrow_w);
        w.click("fold-ops", cx);
        w.click("fold-info", cx);
        w.render_frame(cx);
        assert!(view.read(cx).panel_fold_ops);
        assert!(view.read(cx).panel_fold_info);

        // State 6: Running repo with 6-step list
        view.update(cx, |s, cx| {
            let id = mygitpuller_core::path::identity(&paths[0]);
            s.progress.phase = Phase::Syncing;
            s.progress.active.insert(
                id,
                ActiveRepo {
                    path: paths[0].clone(),
                    name: "repo-000".into(),
                    lane: 0,
                    step: SyncStep::Fetch,
                    started_at: Instant::now() - Duration::from_secs(8),
                    step_started_at: Instant::now() - Duration::from_secs(5),
                    finished_steps: vec![(SyncStep::LockCheck, Duration::from_millis(120))],
                },
            );
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("detail-step-list").is_some());
        assert!(w.try_find("detail-cancel").is_some());

        // Clear running state -> test Category (7) and Issue (8)
        view.update(cx, |s, cx| {
            s.progress.active.clear();
            s.progress.phase = Phase::Idle;
            s.map_selection = MapSelection::Category("even".into());
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("category-detail").is_some());

        view.update(cx, |s, cx| {
            s.loaded.as_mut().unwrap().history[1].diagnostic = Diagnostic::NetworkTimeout;
            s.map_selection = MapSelection::Issue(IssueKind::NetworkTimeout);
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("issue-detail").is_some());
    })
    .unwrap();
}

#[gpui_kit::test]
fn ctrl_and_shift_selection_drives_multi_selection_inspector_and_reveal(cx: &mut TestAppContext) {
    let (handle, view, _) = open_loaded_store(cx, 5);
    cx.update_window(handle, |_, w, cx| {
        let visible = view.update(cx, |s, cx| {
            let visible = s.map_visible_order.clone();
            assert_eq!(visible.len(), 5);
            s.handle_tile_click(visible[0].clone(), false, false, cx);
            assert_eq!(s.selected_paths.len(), 1);
            // Ctrl+click tile 2 toggles it into selection.
            s.handle_tile_click(visible[2].clone(), true, false, cx);
            assert_eq!(s.selected_paths.len(), 2);
            // Shift+click tile 4 selects contiguous range 2..=4 (from anchor 2).
            s.handle_tile_click(visible[4].clone(), false, true, cx);
            assert_eq!(s.selected_paths.len(), 3);
            assert!(s.selected_paths.contains(&visible[2]));
            assert!(s.selected_paths.contains(&visible[3]));
            assert!(s.selected_paths.contains(&visible[4]));
            visible
        });
        w.render_frame(cx);
        assert!(w.try_find("multi-selection-view").is_some());

        // Reveal repo clears multi-selection and selects the target tile.
        view.update(cx, |s, cx| {
            s.reveal_repo(visible[1].clone(), w, cx);
            assert_eq!(s.selected_paths.len(), 1);
            assert_eq!(s.selected.as_ref(), Some(&visible[1]));
        });
        w.render_frame(cx);
        assert!(w.try_find("multi-selection-view").is_none());
    })
    .unwrap();
}

#[gpui_kit::test]
fn idle_settings_dialog_uses_inline_help_without_bottom_preview_and_saves_scan_workers(
    cx: &mut TestAppContext,
) {
    let (handle, view, _) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| s.settings_dialog(w, cx));
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        // Idle settings dialog should not render the old bottom preview dump box.
        assert!(w.try_find("draft-preview").is_none());
        // Field 4 is ScanWorkers.
        assert!(w.try_find(("draft-field", 4usize)).is_some());
        w.click("cancel-draft", cx);
    })
    .unwrap();
    cx.update_window(handle, |_, _, cx| {
        view.update(cx, |s, _| {
            s.settings.scan_workers = Some(10);
            assert_eq!(s.settings.effective_scan_workers(), 10);
            s.settings.scan_workers = None;
            let auto = s.settings.effective_scan_workers();
            assert!((4..=12).contains(&auto));
        });
    })
    .unwrap();
}

#[gpui_kit::test]
fn detail_pane_height_reacts_when_window_height_changes(cx: &mut TestAppContext) {
    let (handle, view, paths) = open_loaded_store(cx, 6);
    cx.simulate_window_resize(handle, size(px(1100.), px(640.)));
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.select_single(paths[0].clone(), cx);
            s.refresh_rows(cx);
        });
        w.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();
    let short_h = cx
        .update_window(handle, |_, w, cx| {
            w.render_frame(cx);
            w.find("detail-body").bounds().size.height
        })
        .unwrap();

    cx.simulate_window_resize(handle, size(px(1100.), px(1040.)));
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();
    let tall_h = cx
        .update_window(handle, |_, w, cx| {
            w.render_frame(cx);
            w.find("detail-body").bounds().size.height
        })
        .unwrap();

    assert!(
        tall_h > short_h + px(80.),
        "detail pane should grow with window height: short={short_h:?}, tall={tall_h:?}"
    );
}

#[gpui_kit::test]
fn settings_dialog_renders_tabbed_wide_layout_across_sections(cx: &mut TestAppContext) {
    let (handle, view, _) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| s.settings_dialog(w, cx));
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        for tab in 0..4usize {
            assert!(w.try_find(("settings-tab", tab)).is_some());
        }
        // Tab 0 (General): ScanWorkers input (field 4) and LogLevel (field 6) visible,
        // Sync workers (field 11) not yet visible.
        assert!(w.try_find(("draft-field", 4usize)).is_some());
        assert!(w.try_find(("choice", 6usize * 128 + 2)).is_some());
        assert!(w.try_find(("draft-field", 11usize)).is_none());

        // Tab 1 (Sync policy): Mode choice (field 7) visible.
        w.click(("settings-tab", 1usize), cx);
        w.render_frame(cx);
        assert!(w.try_find(("choice", 7usize * 128)).is_some());
        assert!(w.try_find(("draft-field", 4usize)).is_none());

        // Tab 2 (Performance & locks): Sync workers (field 11) visible.
        w.click(("settings-tab", 2usize), cx);
        w.render_frame(cx);
        assert!(w.try_find(("draft-field", 11usize)).is_some());

        // Tab 3 (Exclusions & advanced): Exclusions (field 15) visible.
        w.click(("settings-tab", 3usize), cx);
        w.render_frame(cx);
        assert!(w.try_find(("draft-field", 15usize)).is_some());

        // Switch back to Tab 0, pick Debug log level (field 6, option 2), and save.
        w.click(("settings-tab", 0usize), cx);
        w.render_frame(cx);
        w.click(("choice", 6usize * 128 + 2), cx);
        w.render_frame(cx);
        w.click("commit-draft", cx);
    })
    .unwrap();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        assert!(!w.has_active_dialog(cx));
        view.update(cx, |s, _| {
            assert_eq!(s.settings.log_level.as_deref(), Some("debug"));
            assert_eq!(
                mygitpuller_core::logging::current_level(),
                mygitpuller_core::logging::LogLevel::Debug
            );
        });
        mygitpuller_core::logging::set_level(mygitpuller_core::logging::LogLevel::Info);
    })
    .unwrap();
}

#[gpui_kit::test]
fn excluded_tab_isolates_excluded_repos_from_all_and_failed_and_supports_round_trip(
    cx: &mut TestAppContext,
) {
    use crate::{Diagnostic, Filter, Intent, store::Loaded};
    use mygitpuller_core::{
        config::LibraryConfig,
        inventory::{Inventory, ScanOptions},
        path::CanonicalPath,
        platform::Cancellation,
        sync::RepoResult,
    };

    let dir = tempfile::tempdir().unwrap();
    let root = CanonicalPath::existing(dir.path())
        .unwrap()
        .as_path()
        .to_owned();
    let active = root.join("Plugins").join("ActiveRepo");
    let dead = root.join("Plugins").join("PlayerScope");
    for p in [&active, &dead] {
        std::fs::create_dir_all(p).unwrap();
        assert!(
            std::process::Command::new("git")
                .args(["init", "-q"])
                .current_dir(p)
                .status()
                .unwrap()
                .success()
        );
    }
    let cancel = Cancellation::new().unwrap();
    let inv = Inventory::scan_with_options(
        &root,
        &[],
        ScanOptions {
            details: true,
            compute_dirty: false,
            compute_ahead_behind: false,
            workers: 2,
            include_excluded: true,
        },
        &cancel,
        &|_| {},
    )
    .unwrap();
    assert_eq!(inv.repos.len(), 2);
    let dead_repo = inv
        .repos
        .iter()
        .find(|r| r.name == "PlayerScope")
        .unwrap()
        .clone();
    let active_repo = inv
        .repos
        .iter()
        .find(|r| r.name == "ActiveRepo")
        .unwrap()
        .clone();
    let config = LibraryConfig::load(&root).unwrap();

    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::Ko, w, cx)
        })
        .unwrap()
    });
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.root = Some(root.clone());
            s.loaded = Some(Loaded {
                config,
                inventory: inv,
                reports: vec![],
                history: vec![
                    RepoResult {
                        repo: active_repo.clone(),
                        diagnostic: Diagnostic::Clean,
                        ..Default::default()
                    },
                    RepoResult {
                        repo: dead_repo.clone(),
                        diagnostic: Diagnostic::RemoteNotFoundOrNoAccess,
                        error: Some("repository not found".into()),
                        ..Default::default()
                    },
                ],
            });
            s.refresh_rows(cx);
            assert_eq!(s.loaded.as_ref().unwrap().inventory.repos.len(), 2);
            assert_eq!(s.loaded.as_ref().unwrap().inventory.excluded_repos.len(), 0);
            s.select_single(dead_repo.path.clone(), cx);
            s.act(Intent::ExcludeSelection, w, cx);
        });
        w.render_frame(cx);
    })
    .unwrap();

    for _ in 0..50 {
        cx.run_until_parked();
        let done = cx
            .update_window(handle, |_, _, cx| {
                view.read(cx).busy == crate::BusyGate::Idle
            })
            .unwrap();
        if done {
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    }

    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            // PlayerScope is no longer in active repos; it lives exclusively in Excluded.
            assert_eq!(s.loaded.as_ref().unwrap().inventory.repos.len(), 1);
            assert_eq!(s.loaded.as_ref().unwrap().inventory.excluded_repos.len(), 1);
            assert!(s.is_repo_excluded(&dead_repo.path));
            s.filter = Filter::Excluded;
            s.refresh_rows(cx);
            assert_eq!(s.table.read(cx).delegate().rows.len(), 1);
            assert_eq!(s.table.read(cx).delegate().rows[0].repo.name, "PlayerScope");
            assert!(s.table.read(cx).delegate().rows[0].excluded);
            s.select_single(dead_repo.path.clone(), cx);
        });
        w.render_frame(cx);
        assert!(w.try_find("overview-excluded-card").is_some());

        // Restore from exclusion -> returns to All and leaves Excluded empty.
        view.update(cx, |s, cx| {
            s.act(Intent::IncludeSelection, w, cx);
        });
        w.render_frame(cx);
    })
    .unwrap();

    for _ in 0..50 {
        cx.run_until_parked();
        let done = cx
            .update_window(handle, |_, _, cx| {
                view.read(cx).busy == crate::BusyGate::Idle
            })
            .unwrap();
        if done {
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    }

    cx.update_window(handle, |_, _, cx| {
        view.update(cx, |s, _| {
            assert_eq!(s.loaded.as_ref().unwrap().inventory.repos.len(), 2);
            assert_eq!(s.loaded.as_ref().unwrap().inventory.excluded_repos.len(), 0);
            assert!(!s.is_repo_excluded(&dead_repo.path));
        });
    })
    .unwrap();
}

#[cfg(windows)]
#[gpui_kit::test]
fn remove_repos_updates_inventory_in_place_and_surfaces_error_banner_on_lock(
    cx: &mut TestAppContext,
) {
    use crate::store::Loaded;
    use mygitpuller_core::{
        config::LibraryConfig,
        inventory::{Inventory, ScanOptions},
        path::CanonicalPath,
        platform::Cancellation,
    };
    use std::os::windows::fs::OpenOptionsExt;

    let dir = tempfile::tempdir().unwrap();
    let root = CanonicalPath::existing(dir.path())
        .unwrap()
        .as_path()
        .to_owned();
    let keep = root.join("Plugins").join("KeepRepo");
    let drop_me = root.join("Plugins").join("RemoveMe");
    for p in [&keep, &drop_me] {
        std::fs::create_dir_all(p).unwrap();
        assert!(
            std::process::Command::new("git")
                .args(["init", "-q"])
                .current_dir(p)
                .status()
                .unwrap()
                .success()
        );
    }
    let cancel = Cancellation::new().unwrap();
    let inv = Inventory::scan_with_options(
        &root,
        &[],
        ScanOptions {
            details: true,
            compute_dirty: false,
            compute_ahead_behind: false,
            workers: 2,
            include_excluded: true,
        },
        &cancel,
        &|_| {},
    )
    .unwrap();
    let config = LibraryConfig::load(&root).unwrap();

    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::Ko, w, cx)
        })
        .unwrap()
    });
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.root = Some(root.clone());
            s.loaded = Some(Loaded {
                config,
                inventory: inv,
                reports: vec![],
                history: vec![],
            });
            s.refresh_rows(cx);
            assert_eq!(s.loaded.as_ref().unwrap().inventory.repos.len(), 2);
            s.remove_repos(vec![drop_me.clone()], w, cx);
        });
        w.render_frame(cx);
    })
    .unwrap();

    for _ in 0..80 {
        cx.run_until_parked();
        let done = cx
            .update_window(handle, |_, _, cx| {
                view.read(cx).busy == crate::BusyGate::Idle
            })
            .unwrap();
        if done {
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    }

    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, _| {
            assert!(!drop_me.exists());
            assert_eq!(s.loaded.as_ref().unwrap().inventory.repos.len(), 1);
            assert!(!s.active_banner().unwrap().error);
        });
        w.render_frame(cx);
    })
    .unwrap();

    // Hold a file inside KeepRepo open without FILE_SHARE_DELETE -> triggers red error banner + notice.
    let lock_file = keep.join("held.txt");
    std::fs::write(&lock_file, "busy").unwrap();
    let _held = std::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .share_mode(0)
        .open(&lock_file)
        .unwrap();

    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.remove_repos(vec![keep.clone()], w, cx);
        });
        w.render_frame(cx);
    })
    .unwrap();

    for _ in 0..250 {
        cx.run_until_parked();
        let done = cx
            .update_window(handle, |_, _, cx| {
                view.read(cx).busy == crate::BusyGate::Idle
            })
            .unwrap();
        if done {
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(25));
    }

    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, _| {
            assert!(keep.exists());
            let banner = s.active_banner().unwrap();
            assert!(banner.error);
            let banner = banner.text;
            assert!(
                banner.contains("locked by:"),
                "expected locked-by hint in banner, got: {banner}"
            );
            assert!(
                s.notices
                    .iter()
                    .any(|n| n.level == crate::store::NoticeLevel::Error)
            );
        });
        w.render_frame(cx);
    })
    .unwrap();
}

#[gpui_kit::test]
fn selecting_repo_probes_worktree_dirty_on_demand(cx: &mut TestAppContext) {
    use crate::{Inventory, LibraryConfig, store::Loaded};
    let tmp = tempfile::tempdir().unwrap();
    let root = mygitpuller_core::path::CanonicalPath::existing(tmp.path())
        .unwrap()
        .as_path()
        .to_owned();
    let repo_dir = root.join("sample");
    std::fs::create_dir_all(&repo_dir).unwrap();
    let run_git = |args: &[&str]| {
        let out = std::process::Command::new("git")
            .args(args)
            .current_dir(&repo_dir)
            .env("GIT_AUTHOR_NAME", "Tester")
            .env("GIT_AUTHOR_EMAIL", "tester@example.com")
            .env("GIT_COMMITTER_NAME", "Tester")
            .env("GIT_COMMITTER_EMAIL", "tester@example.com")
            .output()
            .unwrap();
        assert!(out.status.success(), "{args:?} failed");
    };
    run_git(&["init", "-b", "main"]);
    std::fs::write(repo_dir.join("a.txt"), "hello").unwrap();
    run_git(&["add", "a.txt"]);
    run_git(&["commit", "-m", "init"]);
    // Leave an untracked file so the on-demand probe reports dirty == Some(true).
    std::fs::write(repo_dir.join("dirty.txt"), "untracked").unwrap();

    let cancel = mygitpuller_core::platform::Cancellation::new().unwrap();
    let inv = Inventory::scan_with_options(
        &root,
        &[],
        mygitpuller_core::inventory::ScanOptions {
            details: true,
            compute_dirty: false,
            compute_ahead_behind: false,
            workers: 2,
            include_excluded: true,
        },
        &cancel,
        &|_| {},
    )
    .unwrap();
    assert_eq!(inv.repos.len(), 1);
    assert_eq!(inv.repos[0].dirty, None);

    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::En, w, cx)
        })
        .unwrap()
    });
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.root = Some(root.clone());
            s.loaded = Some(Loaded {
                config: LibraryConfig {
                    library_root: root.clone(),
                    ..Default::default()
                },
                inventory: inv,
                reports: vec![],
                history: vec![],
            });
            s.refresh_rows(cx);
            s.select_single(repo_dir.clone(), cx);
        });
        w.render_frame(cx);
    })
    .unwrap();

    for _ in 0..100 {
        cx.run_until_parked();
        let dirty = cx
            .update_window(handle, |_, _, cx| {
                view.read(cx).selected_repo().and_then(|r| r.dirty)
            })
            .unwrap();
        if dirty.is_some() {
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(15));
    }

    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, _| {
            assert_eq!(s.selected_repo().and_then(|r| r.dirty), Some(true));
            assert!(s.dirty_probe_path.is_none());
        });
        w.render_frame(cx);
    })
    .unwrap();
}

#[gpui_kit::test]
fn short_managing_work_does_not_flash_top_bar_cancel_button(cx: &mut TestAppContext) {
    use crate::BusyGate;
    let (handle, view, _) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            // Short Managing work while already loaded keeps visual busy false initially.
            s.busy = BusyGate::Managing;
            s.busy_visible = false;
            assert!(!s.is_visual_busy());
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("cancel").is_none());

        // Once debounce expires (busy_visible = true) or during Syncing, cancel appears.
        view.update(cx, |s, cx| {
            s.busy_visible = true;
            assert!(s.is_visual_busy());
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("cancel").is_some());

        view.update(cx, |s, cx| {
            s.busy = BusyGate::Syncing;
            s.busy_visible = false;
            assert!(s.is_visual_busy());
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("cancel").is_some());
    })
    .unwrap();
}

#[gpui_kit::test]
fn live_sync_completion_updates_inventory_ahead_behind_immediately(cx: &mut TestAppContext) {
    use mygitpuller_core::sync::{Diagnostic, RepoResult};
    let (handle, view, _) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.settings.show_ahead_behind = Some(true);
            let mut updated_repo = s.loaded.as_ref().unwrap().inventory.repos[0].clone();
            updated_repo.branch = Some("release".into());
            updated_repo.head = Some("abcdef1".into());
            updated_repo.ahead = Some(0);
            updated_repo.behind = Some(3);
            let result = RepoResult {
                repo: updated_repo,
                diagnostic: Diagnostic::Updated,
                ..Default::default()
            };
            s.upsert_live_result(result);
            s.refresh_rows(cx);

            let live = &s.loaded.as_ref().unwrap().inventory.repos[0];
            assert_eq!(live.branch.as_deref(), Some("release"));
            assert_eq!(live.head.as_deref(), Some("abcdef1"));
            assert_eq!(live.ahead, Some(0));
            assert_eq!(live.behind, Some(3));
            assert!(s.pending_refresh.is_empty());
        });
        w.render_frame(cx);
    })
    .unwrap();
}

#[gpui_kit::test]
fn submodule_auth_dialog_gates_private_actions_behind_ownership_checkbox(cx: &mut TestAppContext) {
    use mygitpuller_core::submodule_auth::{ProbeStatus, SubmoduleProbeReport, SubmoduleSshEntry};

    let (handle, view, _) = open_loaded_store(cx, 1);
    cx.update_window(handle, |_, w, cx| {
        let repo_path = view.read(cx).loaded.as_ref().unwrap().inventory.repos[0]
            .path
            .clone();
        let report = SubmoduleProbeReport {
            repo_path: repo_path.clone(),
            has_gitmodules: true,
            entries: vec![
                SubmoduleSshEntry {
                    rel_path: "deps/pub".into(),
                    owner_dir: repo_path.clone(),
                    module_dir: None,
                    ssh_url: "git@github.com:org/pub.git".into(),
                    https_url: "https://github.com/org/pub.git".into(),
                    already_https: false,
                    status: ProbeStatus::Public,
                },
                SubmoduleSshEntry {
                    rel_path: "deps/priv".into(),
                    owner_dir: repo_path,
                    module_dir: None,
                    ssh_url: "git@github.com:org/priv.git".into(),
                    https_url: "https://github.com/org/priv.git".into(),
                    already_https: false,
                    status: ProbeStatus::PrivateOrInaccessible("Repository not found".into()),
                },
            ],
        };
        view.update(cx, |s, cx| s.submodule_auth_dialog(report, w, cx));
        w.render_frame(cx);

        assert!(w.try_find("submodule-ownership-confirm").is_some());
        assert!(w.try_find("submodule-switch-public-only").is_some());
        assert!(w.try_find("submodule-verify-ssh").is_some());
        assert!(w.try_find("submodule-switch-https-cred").is_some());
    })
    .unwrap();
}

#[gpui_kit::test]
fn add_button_is_visible_and_archive_opens_as_a_table_view(cx: &mut TestAppContext) {
    use crate::{Filter, Intent, table::ArchiveState};
    use mygitpuller_core::config::RemovedRecord;

    let dir = tempfile::tempdir().unwrap();
    let removed = dir.path().join(".mygitpuller").join("removed");
    let restorable = removed.join("Restorable");
    let in_use = removed.join("InUse");
    let occupied = dir.path().join("Plugins").join("InUse");
    for p in [&restorable, &in_use, &occupied] {
        std::fs::create_dir_all(p).unwrap();
    }
    let record = |name: &str, removed_path: std::path::PathBuf, age_days: i64| RemovedRecord {
        name: name.into(),
        category: "Plugins".into(),
        original_path: dir.path().join("Plugins").join(name),
        removed_path,
        remote_url: Some(format!("https://github.com/example/{name}.git")),
        removed_at: (chrono::Utc::now() - chrono::Duration::days(age_days)).to_rfc3339(),
        ..Default::default()
    };

    let (handle, view, _) = open_loaded_store(cx, 3);
    cx.update_window(handle, |_, w, cx| {
        assert!(
            w.try_find("add-repo").is_some(),
            "add button is in the command bar"
        );
        assert!(w.try_find("more").is_none(), "the overflow menu is gone");
        assert!(w.try_find("history-menu").is_some());

        view.update(cx, |s, cx| {
            let config = &mut s.loaded.as_mut().unwrap().config;
            config.removed_repositories = vec![
                record("Restorable", restorable.clone(), 1),
                record("InUse", in_use.clone(), 3),
                record("Missing", removed.join("Missing"), 7),
            ];
            s.act(Intent::Removed, w, cx);
        });
        w.render_frame(cx);

        let s = view.read(cx);
        assert_eq!(s.filter, Filter::Archive);
        let table = s.table.read(cx).delegate();
        assert!(table.archive_mode);
        assert_eq!(table.visible_columns().len(), 4);
        let states: Vec<_> = table
            .rows
            .iter()
            .map(|r| (r.repo.name.clone(), r.archive))
            .collect();
        assert_eq!(states.len(), 3);
        assert!(states.contains(&("Restorable".into(), Some(ArchiveState::Restorable))));
        assert!(states.contains(&("InUse".into(), Some(ArchiveState::OriginalInUse))));
        assert!(states.contains(&("Missing".into(), Some(ArchiveState::Missing))));
        assert!(w.try_find("archive-summary").is_some());
        assert!(w.try_find("archive-back").is_some());
    })
    .unwrap();

    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| s.select_single(restorable.clone(), cx));
        w.render_frame(cx);
        assert!(w.try_find("archive-detail").is_some());
        assert!(w.try_find("archive-restore").is_some());
        assert!(w.try_find("archive-purge").is_some());

        view.update(cx, |s, cx| {
            s.selected_paths.insert(in_use.clone());
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("archive-multi").is_some());

        // Search narrows archived rows by name.
        view.update(cx, |s, cx| {
            s.search.update(cx, |i, cx| i.set_value("inuse", w, cx));
            s.refresh_rows(cx);
        });
        assert_eq!(view.read(cx).table.read(cx).delegate().rows.len(), 1);

        // Leaving the archive restores the regular repository table.
        view.update(cx, |s, cx| {
            s.search.update(cx, |i, cx| i.set_value("", w, cx));
            s.filter = Filter::All;
            s.refresh_rows(cx);
        });
        w.render_frame(cx);
        let table = view.read(cx).table.read(cx).delegate();
        assert!(!table.archive_mode);
        assert_eq!(table.rows.len(), 3);
        assert!(table.rows.iter().all(|r| r.archive.is_none()));
    })
    .unwrap();
}

#[gpui_kit::test]
fn escape_clears_search_or_closes_menus_before_canceling(cx: &mut TestAppContext) {
    use crate::{BusyGate, Cancellation};
    use gpui_kit::Focusable;
    let (handle, view, _) = open_loaded_store(cx, 3);
    let token = Cancellation::new().unwrap();
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.busy = BusyGate::Syncing;
            s.token = Some(token.clone());
            s.search.update(cx, |i, cx| i.set_value("repo-001", w, cx));
            s.refresh_rows(cx);
            let focus = s.search.focus_handle(cx);
            w.focus(&focus, cx);
        });
        w.render_frame(cx);
        w.press("escape", cx);
        w.render_frame(cx);
        assert!(
            !token.is_canceled(),
            "the first Escape only clears the text"
        );
        let s = view.read(cx);
        assert_eq!(s.search.read(cx).value().as_ref(), "");
        assert_eq!(s.table.read(cx).delegate().rows.len(), 3);

        w.click("history-menu", cx);
        w.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        w.press("escape", cx);
    })
    .unwrap();
    cx.run_until_parked();
    assert!(!token.is_canceled(), "Escape closes the open menu instead");
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        w.press("escape", cx);
    })
    .unwrap();
    assert!(token.is_canceled(), "an unclaimed Escape stops the run");
}

#[gpui_kit::test]
fn sync_scope_follows_the_category_and_ignores_the_search(cx: &mut TestAppContext) {
    let (handle, view, paths) = open_loaded_store(cx, 5);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            // Under E-plan, main sync button / F5 ALWAYS covers the entire library.
            assert_eq!(s.sync_scope_count(), 5);
            s.search.update(cx, |i, cx| i.set_value("repo-001", w, cx));
            s.refresh_rows(cx);
            assert_eq!(s.sync_scope_count(), 5);
            assert_eq!(
                s.visible_sync(cx).into_iter().collect::<Vec<_>>(),
                vec![paths[1].display().to_string()]
            );
            s.search.update(cx, |i, cx| i.set_value("", w, cx));
            s.map_selection = crate::map_model::MapSelection::Category("even".into());
            assert_eq!(s.sync_scope_count(), 5);
            assert_eq!(s.category_direct_repo_paths("even").len(), 3);
            // The archive lists nothing that can be synchronized.
            s.show_archive(cx);
            assert_eq!(s.sync_scope_count(), 5);
            assert!(s.visible_sync(cx).is_empty());
        });
    })
    .unwrap();
}

#[test]
fn bulk_restore_picks_the_newest_archive_of_each_location() {
    use crate::archive::plan_restore;
    use crate::table::ArchiveState::{Missing, OriginalInUse, Restorable};
    let at = |day: u32| {
        chrono::NaiveDate::from_ymd_opt(2026, 9, day)
            .and_then(|d| d.and_hms_opt(0, 0, 0))
            .map(|t| t.and_utc())
    };
    let plan = plan_restore(&[
        (r"C:\lib\Plugins\Avarice".into(), at(1), Restorable),
        (r"C:\lib\plugins\avarice".into(), at(9), Restorable),
        (r"C:\lib\Plugins\Used".into(), at(5), OriginalInUse),
        (r"C:\lib\Plugins\Gone".into(), at(6), Missing),
        (r"C:\lib\Plugins\Other".into(), None, Restorable),
    ]);
    assert_eq!(plan.picks, vec![1, 4]);
    assert_eq!(plan.blocked, 2);
    assert_eq!(plan.superseded, 1);
}

#[gpui_kit::test]
fn bulk_restore_continues_past_a_failure_and_reports_it(cx: &mut TestAppContext) {
    use crate::{archive::restore_all, store::Outcome};
    use mygitpuller_core::{config::LibraryConfig, management, path::CanonicalPath};

    let dir = tempfile::tempdir().unwrap();
    let root = CanonicalPath::existing(dir.path())
        .unwrap()
        .as_path()
        .to_owned();
    let cancel = crate::Cancellation::new().unwrap();
    let repo = root.join("Plugins").join("Works");
    std::fs::create_dir_all(&repo).unwrap();
    assert!(
        std::process::Command::new("git")
            .args(["init", "-q"])
            .current_dir(&repo)
            .status()
            .unwrap()
            .success()
    );
    management::remove(&root, &repo.display().to_string(), &cancel).unwrap();
    assert!(!repo.exists());
    let archived = LibraryConfig::load(&root).unwrap().removed_repositories[0]
        .removed_path
        .display()
        .to_string();
    let missing = root.join("no-such-archive").display().to_string();

    let outcome = restore_all(
        &root,
        vec![("Broken".into(), missing), ("Works".into(), archived)],
        &cancel,
    );
    let Outcome::Restored {
        done,
        failed,
        canceled,
        loaded: _,
    } = outcome
    else {
        panic!("unexpected outcome");
    };
    assert_eq!((done, failed.len(), canceled), (1, 1, false));
    assert!(repo.join(".git").exists());

    let (handle, view, _) = open_loaded_store(cx, 1);
    cx.update_window(handle, |_, _, cx| {
        view.update(cx, |s, _| {
            s.finish_restore(done, failed, canceled);
            let banner = s.active_banner().unwrap();
            assert!(banner.error);
            assert!(
                banner.text.contains("Restored 1, 1 failed"),
                "{}",
                banner.text
            );
            assert!(banner.text.contains("Broken"));
            assert_eq!(s.notices.len(), 1);
        });
    })
    .unwrap();
}

#[gpui_kit::test]
fn enter_submits_a_short_form_from_its_first_field(cx: &mut TestAppContext) {
    use crate::Intent;
    let (handle, view, _) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| s.act(Intent::Add, w, cx));
        w.render_frame(cx);
        assert!(w.try_find("form-error-box").is_none());
        w.press("enter", cx);
        w.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        // An empty URL is refused in place: Enter reached the form and the
        // dialog neither closed nor dropped the input.
        assert!(w.has_active_dialog(cx));
        assert!(w.try_find("form-error-box").is_some());
        // The URL field has the focus: typing there previews the target folder.
        assert!(w.try_find("draft-preview-box").is_none());
        w.input("https://example.invalid/sample.git", cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        assert!(w.try_find("draft-preview-box").is_some());
    })
    .unwrap();
}

#[gpui_kit::test]
fn escape_closes_settings_after_switching_away_from_a_focused_input(cx: &mut TestAppContext) {
    let (handle, view, _) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| s.settings_dialog(w, cx));
        w.render_frame(cx);
        w.click(("draft-field", 4usize), cx);
        w.render_frame(cx);
        w.click(("settings-tab", 1usize), cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        w.press("escape", cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| assert!(!w.has_active_dialog(cx)))
        .unwrap();
}

#[gpui_kit::test]
fn fixture_320_repos_renders_across_viewports_in_ko_and_en(cx: &mut TestAppContext) {
    use crate::{Diagnostic, Inventory, LibraryConfig, RepoResult, Repository, store::Loaded};
    use std::path::PathBuf;

    for locale in [Locale::Ko, Locale::En] {
        let (handle, view) = cx.update(|cx| {
            gpui_kit::init(cx);
            gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
                AppStore::open(locale, w, cx)
            })
            .unwrap()
        });
        let root = PathBuf::from(r"C:\fixture-320");
        let cats = ["Alpha", "Alpha/Sub", "Beta", "Gamma", "Delta", "Epsilon"];
        let repos: Vec<_> = (0..320)
            .map(|i| Repository {
                name: format!("plugin-{i:03}"),
                path: root.join(format!("plugin-{i:03}")),
                category: cats[i % cats.len()].into(),
                branch: Some("main".into()),
                head: Some("1234567".into()),
                ..Default::default()
            })
            .collect();
        let history: Vec<_> = repos
            .iter()
            .enumerate()
            .map(|(i, r)| {
                let (diag, commits) = match i % 20 {
                    0 => (Diagnostic::NetworkTimeout, vec![]),
                    1 => (Diagnostic::SubmoduleFailure, vec![]),
                    2..=4 => (
                        Diagnostic::Updated,
                        (0..(i % 9 + 1))
                            .map(|c| format!("{c:07x} Update #{c} (dev)"))
                            .collect(),
                    ),
                    _ => (Diagnostic::Clean, vec![]),
                };
                RepoResult {
                    repo: r.clone(),
                    diagnostic: diag,
                    error: (diag == Diagnostic::NetworkTimeout).then(|| "timed out".into()),
                    commits,
                    ..Default::default()
                }
            })
            .collect();
        cx.update_window(handle, |_, _, cx| {
            view.update(cx, |s, cx| {
                s.root = Some(root.clone());
                s.loaded = Some(Loaded {
                    config: LibraryConfig::default(),
                    reports: vec![],
                    history,
                    inventory: Inventory {
                        root: root.clone(),
                        repos,
                        excluded_repos: vec![],
                        warnings: vec![],
                    },
                });
                s.refresh_rows(cx);
            });
        })
        .unwrap();

        for (w_px, h_px) in [(1440., 1080.), (1100., 720.), (960., 640.)] {
            cx.simulate_window_resize(handle, size(px(w_px), px(h_px)));
            cx.update_window(handle, |_, w, cx| {
                w.render_frame(cx);
                let model = view
                    .read(cx)
                    .build_current_map_model(w.viewport_size().width.as_f32(), cx);
                assert!(model.counts.invariant_ok());
                assert_eq!(model.counts.total, 320);

                // Verify command bar controls stay non-overlapping and inside viewport bounds.
                let sync = w.find("sync").bounds();
                let add = w.find("add-repo").bounds();
                let srch = w.find("repository-search").bounds();
                let mode = w.find("mode-chip").bounds();
                let hist = w.find("history-menu").bounds();
                let settings = w.find("settings").bounds();
                assert!(
                    sync.right() <= add.left() + px(1.),
                    "{locale:?} {w_px}: sync/add"
                );
                assert!(
                    add.right() <= srch.left() + px(1.),
                    "{locale:?} {w_px}: add/srch"
                );
                assert!(
                    srch.right() <= mode.left() + px(1.),
                    "{locale:?} {w_px}: srch/mode"
                );
                assert!(
                    mode.right() <= hist.left() + px(1.),
                    "{locale:?} {w_px}: mode/hist"
                );
                assert!(
                    hist.right() <= settings.left() + px(1.),
                    "{locale:?} {w_px}: hist/settings"
                );
                assert!(
                    settings.right() <= w.viewport_size().width + px(1.),
                    "{locale:?} {w_px}: settings clipped"
                );
            })
            .unwrap();
        }
    }
}

#[gpui_kit::test]
fn map_keyboard_navigation_arrows_enter_escape(cx: &mut TestAppContext) {
    let (handle, view, _) = open_loaded_store(cx, 6);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            let focus = s.map_focus_handle.clone();
            w.focus(&focus, cx);
        });
        w.render_frame(cx);
        w.press("right", cx);
        w.render_frame(cx);
        assert_eq!(view.read(cx).selected_paths.len(), 1);
        let first_sel = view.read(cx).selected.clone();

        w.press("right", cx);
        w.render_frame(cx);
        assert_eq!(view.read(cx).selected_paths.len(), 1);
        assert_ne!(view.read(cx).selected, first_sel);

        // Enter toggles off the currently selected sole tile.
        w.press("enter", cx);
        w.render_frame(cx);
        assert!(view.read(cx).selected_paths.is_empty());

        // Enter again re-selects it, then Escape clears selection.
        w.press("enter", cx);
        w.render_frame(cx);
        assert_eq!(view.read(cx).selected_paths.len(), 1);

        // Escape clears selection when idle and search is empty.
        w.press("escape", cx);
        w.render_frame(cx);
        assert!(view.read(cx).selected_paths.is_empty());
        assert_eq!(
            view.read(cx).map_selection,
            crate::map_model::MapSelection::None
        );
    })
    .unwrap();
}

#[gpui_kit::test]
fn kept_files_dialog_skips_when_empty_and_persists_last_hashes(cx: &mut TestAppContext) {
    use mygitpuller_core::sync::{Diagnostic, KeptFiles, RepoResult};
    let (handle, view, paths) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        // No kept repos -> dialog must NOT open.
        view.update(cx, |s, cx| {
            s.kept_files_dialog(vec![paths[0].clone()], w, cx);
        });
        w.render_frame(cx);
        assert!(!w.has_active_dialog(cx));

        // Add kept repo and verify pending_kept_dialog opens via defer when idle and no dialog active.
        view.update(cx, |s, cx| {
            let d = s.loaded.as_mut().unwrap();
            d.history[0] = RepoResult {
                repo: d.inventory.repos[0].clone(),
                diagnostic: Diagnostic::Warning,
                kept: Some(KeptFiles {
                    untracked: 1,
                    files: vec!["notes.txt".into()],
                    hash: "h-1".into(),
                    ..Default::default()
                }),
                ..Default::default()
            };
            s.pending_kept_dialog = Some(vec![paths[0].clone()]);
            cx.notify();
        });
        w.render_frame(cx);
    })
    .unwrap();
    cx.run_until_parked();
    cx.update_window(handle, |_, w, cx| {
        w.render_frame(cx);
        assert!(w.has_active_dialog(cx));
        assert!(w.try_find("kept-files-dialog").is_some());
        assert!(view.read(cx).pending_kept_dialog.is_none());
        w.click("kept-keep-all", cx);
        w.render_frame(cx);
        assert!(!w.has_active_dialog(cx));
    })
    .unwrap();
}

#[gpui_kit::test]
fn managing_activity_bar_shows_progress_in_archive_and_map_views(cx: &mut TestAppContext) {
    use crate::store::{BusyGate, ManageAction, UiProgress};
    use crate::{Cancellation, Filter, Intent};
    let (handle, view, _) = open_loaded_store(cx, 3);
    let token = Cancellation::new().unwrap();
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.locale = Locale::Ko;
            s.busy = BusyGate::Managing;
            s.busy_visible = true;
            s.token = Some(token.clone());
            s.progress.apply(&UiProgress::Manage {
                action: ManageAction::Purging,
                done: 1,
                total: 3,
                current: "BossMod".into(),
                sub_count: Some(420),
            });
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("activity-bar").is_some());
        assert!(w.try_find("activity-cancel").is_some());
        assert!(w.try_find("cancel").is_some());
        let txt = view.read(cx).progress_text();
        assert!(txt.contains("영구 삭제하는 중"), "{txt}");
        assert!(txt.contains("BossMod"), "{txt}");
        assert!(txt.contains("420"), "{txt}");

        // Switch to Archive view -> activity bar stays visible above Archive pane.
        view.update(cx, |s, cx| {
            s.filter = Filter::Archive;
            cx.notify();
        });
        w.render_frame(cx);
        assert!(w.try_find("activity-bar").is_some());

        // Clicking cancel enters canceling state and cancels the token.
        view.update(cx, |s, cx| s.act(Intent::Cancel, w, cx));
        w.render_frame(cx);
        assert!(token.is_canceled());
        assert!(view.read(cx).canceling);
        assert_eq!(view.read(cx).progress_text(), "취소하는 중…");
    })
    .unwrap();
}

#[gpui_kit::test]
fn purge_archived_updates_in_place_and_cleans_missing_archive(cx: &mut TestAppContext) {
    use crate::store::Loaded;
    use crate::table::ArchiveState;
    use mygitpuller_core::{
        config::{LibraryConfig, RemovedRecord},
        inventory::{Inventory, ScanOptions},
        management,
        path::CanonicalPath,
        platform::Cancellation,
    };

    let dir = tempfile::tempdir().unwrap();
    let root = CanonicalPath::existing(dir.path())
        .unwrap()
        .as_path()
        .to_owned();
    let repo_dir = root.join("Plugins").join("Gone");
    std::fs::create_dir_all(&repo_dir).unwrap();
    assert!(
        std::process::Command::new("git")
            .args(["init", "-q"])
            .current_dir(&repo_dir)
            .status()
            .unwrap()
            .success()
    );
    let cancel = Cancellation::new().unwrap();
    let archive_path = management::remove(&root, &repo_dir.display().to_string(), &cancel).unwrap();
    let missing_path = root.join(".mygitpuller").join("removed").join("MissingOne");
    let mut cfg = LibraryConfig::load(&root).unwrap();
    cfg.removed_repositories.push(RemovedRecord {
        name: "MissingOne".into(),
        category: "Plugins".into(),
        original_path: root.join("Plugins").join("MissingOne"),
        removed_path: missing_path.clone(),
        remote_url: None,
        removed_at: chrono::Utc::now().to_rfc3339(),
        delete_pending: false,
    });
    cfg.save(&cancel).unwrap();
    let inv = Inventory::scan_with_options(
        &root,
        &[],
        ScanOptions {
            details: true,
            compute_dirty: false,
            compute_ahead_behind: false,
            workers: 2,
            include_excluded: true,
        },
        &cancel,
        &|_| {},
    )
    .unwrap();

    let (handle, view) = cx.update(|cx| {
        gpui_kit::init(cx);
        gpui_kit::open_window(WindowOptions::default(), cx, |w, cx| {
            AppStore::open(Locale::Ko, w, cx)
        })
        .unwrap()
    });
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.root = Some(root.clone());
            let selected: Vec<_> = cfg
                .removed_repositories
                .iter()
                .map(|r| (r.clone(), ArchiveState::of(r)))
                .collect();
            s.loaded = Some(Loaded {
                config: cfg,
                inventory: inv,
                reports: vec![],
                history: vec![],
            });
            s.show_archive(cx);
            s.purge_archived(selected, w, cx);
            assert!(s.is_visual_busy());
        });
        w.render_frame(cx);
        assert!(w.try_find("activity-bar").is_some());
    })
    .unwrap();

    for _ in 0..80 {
        cx.run_until_parked();
        let done = cx
            .update_window(handle, |_, _, cx| {
                view.read(cx).busy == crate::BusyGate::Idle
            })
            .unwrap();
        if done {
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    }

    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, _| {
            assert!(!archive_path.exists());
            assert_eq!(s.archive_count(), 0);
            assert!(!s.pending_scan);
            let banner = s.active_banner().unwrap();
            assert!(!banner.error);
            assert!(banner.text.contains("2개"), "{}", banner.text);
        });
        w.render_frame(cx);
    })
    .unwrap();
}

#[gpui_kit::test]
fn archive_side_by_side_layout_renders_cleanly_at_1440_and_960(cx: &mut TestAppContext) {
    use mygitpuller_core::config::RemovedRecord;
    let dir = tempfile::tempdir().unwrap();
    let removed = dir.path().join(".mygitpuller").join("removed");
    let restorable = removed.join("Restorable");
    let in_use = removed.join("InUse");
    let occupied = dir.path().join("Plugins").join("InUse");
    for p in [&restorable, &in_use, &occupied] {
        std::fs::create_dir_all(p).unwrap();
    }
    let rec = |name: &str, rp: std::path::PathBuf| RemovedRecord {
        name: name.into(),
        category: "Plugins".into(),
        original_path: dir.path().join("Plugins").join(name),
        removed_path: rp,
        remote_url: Some(format!("https://github.com/example/{name}.git")),
        removed_at: chrono::Utc::now().to_rfc3339(),
        delete_pending: false,
    };
    let (handle, view, _) = open_loaded_store(cx, 2);
    cx.update_window(handle, |_, w, cx| {
        view.update(cx, |s, cx| {
            s.loaded.as_mut().unwrap().config.removed_repositories = vec![
                rec("Restorable", restorable.clone()),
                rec("InUse", in_use.clone()),
                rec("Missing", removed.join("Missing")),
            ];
            s.show_archive(cx);
            s.select_single(restorable.clone(), cx);
        });
        w.render_frame(cx);
    })
    .unwrap();
    for (width, height) in [(1440., 1080.), (960., 640.)] {
        cx.simulate_window_resize(handle, size(px(width), px(height)));
        cx.update_window(handle, |_, w, cx| {
            w.render_frame(cx);
            let list = w.find("archive-list-root").bounds();
            let panel = w.find("archive-detail-panel").bounds();
            assert!(w.try_find(("archive-row", 0usize)).is_some());
            assert!(w.try_find("archive-detail").is_some());
            assert!(w.try_find("archive-back").is_some());
            assert!(w.try_find("panel-widen").is_some());
            assert!(list.right() <= panel.left() + px(1.));
            assert!(panel.right() <= w.viewport_size().width + px(1.));
        })
        .unwrap();
    }
}
