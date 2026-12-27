use crate::*;

impl AppStore {
    pub(crate) fn sidebar_tree(&self, cx: &Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let idle = !self.is_visual_busy();
        let Some(d) = self.loaded.as_ref() else {
            return div();
        };
        let repo_cats: Vec<&str> = d
            .inventory
            .repos
            .iter()
            .map(|r| r.category.as_str())
            .collect();
        let nodes = categories::tree(d.config.categories.iter().map(String::as_str), &repo_cats);
        let collapsed = &self.settings.collapsed_categories;
        let selected_bg = cx.theme().secondary;
        let muted = cx.theme().muted_foreground;
        let row = |id: ElementId, depth: usize, active: bool| {
            div()
                .id(id)
                .flex()
                .items_center()
                .gap_1()
                .pl(px(6. + depth as f32 * 14.))
                .pr_2()
                .py(px(3.))
                .rounded_md()
                .cursor_pointer()
                .when(active, |r| r.bg(selected_bg))
                .hover(|s| s.bg(selected_bg))
        };
        let mut side = div()
            .id("categories")
            .size_full()
            .overflow_y_scroll()
            .p_2()
            .pr(px(8.))
            .flex()
            .flex_col()
            .gap(px(1.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .pb_1()
                    .child(
                        div()
                            .text_sm()
                            .text_color(muted)
                            .child(l.text(Text::Category)),
                    )
                    .child(self.icon_btn(
                        "manage-category",
                        IconName::Settings,
                        l.text(Text::Manage),
                        Intent::ManageCategory,
                        idle,
                        cx,
                    )),
            )
            .child(
                row(
                    "category-all".into(),
                    0,
                    self.category.is_none() && self.filter != Filter::Archive,
                )
                .child(div().w(px(16.)))
                .child(div().flex_1().truncate().child(l.text(Text::All)))
                .child(
                    div()
                        .text_sm()
                        .text_color(muted)
                        .child(repo_cats.len().to_string()),
                )
                .on_click(cx.listener(|s, _, _, cx| {
                    s.category = None;
                    if s.filter == Filter::Archive {
                        s.filter = Filter::All;
                    }
                    s.refresh_rows(cx)
                })),
            );
        for (i, node) in categories::visible(&nodes, collapsed)
            .into_iter()
            .enumerate()
        {
            let path = node.path.clone();
            let active = self
                .category
                .as_deref()
                .is_some_and(|c| c.eq_ignore_ascii_case(&path));
            let is_collapsed = collapsed.iter().any(|c| c.eq_ignore_ascii_case(&path));
            let toggle_path = path.clone();
            let chevron = if node.has_children {
                div()
                    .id(("category-toggle", i))
                    .w(px(16.))
                    .flex()
                    .justify_center()
                    .child(
                        Icon::new(if is_collapsed {
                            IconName::ChevronRight
                        } else {
                            IconName::ChevronDown
                        })
                        .xsmall(),
                    )
                    .on_click(cx.listener(move |s, _, w, cx| {
                        cx.stop_propagation();
                        s.toggle_category(&toggle_path, w, cx);
                    }))
            } else {
                div().id(("category-toggle", i)).w(px(16.))
            };
            let label = if node.path.is_empty() {
                "/".to_owned()
            } else {
                node.label.clone()
            };
            side = side.child(
                row(("category", i).into(), node.depth, active)
                    .child(chevron)
                    .child(div().flex_1().min_w_0().truncate().child(label))
                    .child(
                        div()
                            .text_sm()
                            .text_color(muted)
                            .child(node.count.to_string()),
                    )
                    .on_click(cx.listener(move |s, _, _, cx| {
                        s.category = Some(path.clone());
                        if s.filter == Filter::Archive {
                            s.filter = Filter::All;
                        }
                        s.refresh_rows(cx)
                    }))
                    .test_support(),
            );
        }
        let archive_active = self.filter == Filter::Archive;
        let report_count = d.reports.len();
        let footer = div()
            .flex()
            .flex_col()
            .gap(px(1.))
            .p_2()
            .border_t_1()
            .border_color(cx.theme().border)
            .child(
                row("sidebar-archive".into(), 0, archive_active)
                    .child(
                        div()
                            .w(px(16.))
                            .flex()
                            .justify_center()
                            .child(Icon::new(IconName::Trash).xsmall()),
                    )
                    .child(div().flex_1().truncate().child(l.text(Text::Removed)))
                    .child(
                        div()
                            .text_sm()
                            .text_color(muted)
                            .child(self.archive_count().to_string()),
                    )
                    .on_click(cx.listener(|s, _, _, cx| s.show_archive(cx)))
                    .test_support(),
            )
            .child(
                row("sidebar-reports".into(), 0, false)
                    .child(
                        div()
                            .w(px(16.))
                            .flex()
                            .justify_center()
                            .child(Icon::new(IconName::FileText).xsmall()),
                    )
                    .child(div().flex_1().truncate().child(l.text(Text::Reports)))
                    .child(
                        div()
                            .text_sm()
                            .text_color(muted)
                            .child(report_count.to_string()),
                    )
                    .when(idle, |r| {
                        r.on_click(cx.listener(|s, _, w, cx| s.act(Intent::Reports, w, cx)))
                    })
                    .test_support(),
            );
        div()
            .size_full()
            .flex()
            .flex_col()
            .child(div().flex_1().min_h_0().child(side))
            .child(footer)
    }
}
