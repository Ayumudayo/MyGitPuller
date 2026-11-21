use super::LibraryView;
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
            LibraryView::open(Locale::Ko, window, cx)
        })
        .unwrap()
    });

    let mut expected = String::new();
    for (scale, width, height) in [(1.5, 1280., 720.), (2., 1920., 1080.)] {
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
