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
        BusyGate, Diagnostic, Filter, Intent, Inventory, LibraryConfig, RepoResult, Repository,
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
                    warnings: vec![],
                },
            });
            s.checked.extend([first.clone(), last.clone()]);
            s.refresh_rows(cx);
            s.table.update(cx, |t, cx| {
                t.scroll_to_row(239, cx);
                t.delegate_mut().sort = (1, false);
                t.delegate_mut().order();
            });
        });
        w.render_frame(cx);
        view.update(cx, |s, cx| {
            assert_eq!(s.visible_retry(cx).len(), 2);
            s.category = Some("odd".into());
            s.refresh_rows(cx);
            assert_eq!(s.visible_retry(cx), [last.display().to_string()].into());
            s.act(Intent::SelectVisible, w, cx);
            assert_eq!(s.visible_retry(cx).len(), 120);
            assert!(s.checked.contains(&first));
            s.filter = Filter::Clean;
            s.refresh_rows(cx);
            assert!(s.visible_retry(cx).is_empty());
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
            s.work(BusyGate::Managing, None, w, cx, |_, _| {
                panic!("busy operation accepted")
            });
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
