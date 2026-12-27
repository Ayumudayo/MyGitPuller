use crate::*;
use gpui_kit::component::scroll::ScrollableElement as _;

impl AppStore {
    pub(crate) fn notifications(&self, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let count = self.notices.len();
        let notices = self.notices.clone();
        let view = cx.weak_entity();
        let mut trigger = Button::new("bell")
            .icon(Icon::new(IconName::Bell))
            .tooltip(l.text(Text::Notifications))
            .accessibility_label(l.text(Text::Notifications))
            .compact()
            .ghost();
        if count > 0 {
            trigger = trigger.label(count.to_string());
        }
        Popover::new("notifications")
            .anchor(Anchor::TopRight)
            .trigger(trigger)
            .content(move |_, _, cx| {
                let mut list = div().flex().flex_col().gap_2().max_h(px(420.)).pr_1();
                if notices.is_empty() {
                    list = list.child(
                        div()
                            .text_color(cx.theme().muted_foreground)
                            .child(l.text(Text::NoNotifications)),
                    );
                }
                for (i, n) in notices.iter().enumerate() {
                    let icon = match n.level {
                        NoticeLevel::Info => IconName::Info,
                        NoticeLevel::Warning => IconName::TriangleAlert,
                        NoticeLevel::Error => IconName::CircleX,
                    };
                    let color = match n.level {
                        NoticeLevel::Error => cx.theme().danger,
                        _ => cx.theme().foreground,
                    };
                    let mut content_col = div().flex().flex_col().flex_1().min_w_0().gap_1().child(
                        div()
                            .font_weight(FontWeight::SEMIBOLD)
                            .child(n.title.clone()),
                    );
                    if !n.links.is_empty() {
                        let mut links_col = div().flex().flex_col().gap_1();
                        for (j, link) in n.links.iter().enumerate() {
                            let open_view = view.clone();
                            let select_view = view.clone();
                            let open_path = link.path.clone();
                            let select_path = link.path.clone();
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
                                            .text_color(cx.theme().muted_foreground)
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
                                .text_color(cx.theme().muted_foreground)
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
                            .bg(cx.theme().secondary)
                            .child(Icon::new(icon).small().text_color(color))
                            .child(content_col)
                            .test_support(),
                    );
                }
                let clear_view = view.clone();
                div()
                    .w(px(440.))
                    .flex()
                    .flex_col()
                    .gap_2()
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .justify_between()
                            .child(
                                div()
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .child(l.text(Text::Notifications)),
                            )
                            .child(
                                Button::new("clear-notices")
                                    .label(l.text(Text::ClearAll))
                                    .compact()
                                    .ghost()
                                    .disabled(notices.is_empty())
                                    .on_click(move |_, _, cx| {
                                        let _ = clear_view.update(cx, |s, cx| {
                                            s.notices.clear();
                                            cx.notify();
                                        });
                                    }),
                            ),
                    )
                    .child(
                        div()
                            .id("notice-list")
                            .test_support()
                            .child(list.overflow_y_scrollbar().id("notice-scroll")),
                    )
            })
    }
}
