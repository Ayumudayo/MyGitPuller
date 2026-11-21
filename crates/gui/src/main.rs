#![cfg_attr(target_os = "windows", windows_subsystem = "windows")]

use gpui_kit::component::{
    ActiveTheme, Icon, IconName, Theme,
    input::{Input, InputState},
};
use gpui_kit::{
    App, AppContext, Context, Entity, Focusable, IntoElement, ParentElement, Render, Styled,
    TitlebarOptions, Window, WindowBounds, WindowOptions, div, px, size,
};
use mygitpuller_i18n::{Locale, Messages};

struct LibraryView {
    messages: &'static Messages,
    search: Entity<InputState>,
}

impl LibraryView {
    fn open(locale: Locale, window: &mut Window, cx: &mut App) -> Entity<Self> {
        let messages = locale.messages();
        let search =
            cx.new(|cx| InputState::new(window, cx).placeholder(messages.search_repositories));
        window.focus(&search.focus_handle(cx), cx);
        cx.new(|_| Self { messages, search })
    }
}

impl Render for LibraryView {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        div()
            .size_full()
            .flex()
            .flex_col()
            .gap_3()
            .p_6()
            .bg(cx.theme().background)
            .text_color(cx.theme().foreground)
            .child(div().text_xl().child(self.messages.library))
            .child(
                Input::new(&self.search)
                    .id("repository-search")
                    .prefix(Icon::new(IconName::Search))
                    .cleanable(true),
            )
    }
}

fn main() {
    let locale = Locale::system();
    gpui_kit::application()
        .with_assets(gpui_kit::assets::Assets)
        .run(move |cx| {
            gpui_kit::init(cx);
            Theme::sync_system_appearance(None, cx);
            gpui_kit::component::set_locale(locale.tag());
            let options = WindowOptions {
                window_bounds: Some(WindowBounds::centered(size(px(960.), px(640.)), cx)),
                titlebar: Some(TitlebarOptions {
                    title: Some("MyGitPuller".into()),
                    ..Default::default()
                }),
                ..Default::default()
            };
            gpui_kit::open_window(options, cx, |window, cx| {
                LibraryView::open(locale, window, cx)
            })
            .expect("failed to open MyGitPuller window");
        });
}

#[cfg(test)]
mod tests;
