use crate::{AppStore, Intent};
use gpui_kit::component::{
    Disableable,
    checkbox::Checkbox,
    menu::{PopupMenu, PopupMenuItem},
    table::{Column, ColumnSort, TableDelegate, TableState},
};
use gpui_kit::{App, Context, IntoElement, WeakEntity, Window, div, prelude::*, px};
use mygitpuller_core::{inventory::Repository, sync::Diagnostic};
use mygitpuller_i18n::{Locale, Text};
use std::{cmp::Ordering, collections::BTreeSet, path::PathBuf};
#[derive(Clone)]
pub struct Row {
    pub repo: Repository,
    pub status: Diagnostic,
    pub has_result: bool,
    pub delta: usize,
    pub message: String,
    pub last: String,
}
impl Row {
    fn value(&self, col: usize, l: Locale) -> String {
        match col {
            1 => {
                if self.repo.category.is_empty() {
                    self.repo.name.clone()
                } else {
                    format!("{} / {}", self.repo.category, self.repo.name)
                }
            }
            2 if !self.has_result => (if l == Locale::Ko {
                "실행 전"
            } else {
                "Not run"
            })
            .into(),
            2 => super::status_text(l, self.status).into(),
            3 => format!(
                "{} · {}",
                self.repo.branch.as_deref().unwrap_or("HEAD"),
                self.repo.head.as_deref().unwrap_or("—")
            ),
            4 => format!(
                "{} / {}",
                self.repo.ahead.map_or("—".into(), |n| n.to_string()),
                self.repo.behind.map_or("—".into(), |n| n.to_string())
            ),
            5 => self.delta.to_string(),
            6 => self.message.clone(),
            7 => self.last.clone(),
            _ => String::new(),
        }
    }
}
pub struct Rows {
    pub high_contrast: bool,
    pub view: WeakEntity<AppStore>,
    pub locale: Locale,
    pub rows: Vec<Row>,
    pub checked: BTreeSet<PathBuf>,
    pub sort: (usize, bool),
}
impl Rows {
    pub fn order(&mut self) {
        let (col, asc) = self.sort;
        let locale = self.locale;
        self.rows.sort_by(|a, b| {
            let o = match col {
                4 => (a.repo.ahead, a.repo.behind).cmp(&(b.repo.ahead, b.repo.behind)),
                5 => a.delta.cmp(&b.delta),
                _ => a.value(col, locale).cmp(&b.value(col, locale)),
            };
            let o = if asc { o } else { o.reverse() };
            if o == Ordering::Equal {
                a.repo.path.cmp(&b.repo.path)
            } else {
                o
            }
        });
    }
}
impl TableDelegate for Rows {
    fn rows_count(&self, _: &App) -> usize {
        self.rows.len()
    }
    fn columns_count(&self, _: &App) -> usize {
        8
    }
    fn column(&self, i: usize, _: &App) -> Column {
        let l = self.locale;
        let labels = [
            "✓",
            l.text(Text::Name),
            l.text(Text::Status),
            "Branch / HEAD",
            "↑ / ↓",
            "Δ",
            if l == Locale::Ko {
                "메시지"
            } else {
                "Message"
            },
            l.text(Text::LastSync),
        ];
        let c = Column::new(format!("column-{i}"), labels[i])
            .width(px([40., 220., 110., 155., 85., 60., 260., 175.][i]));
        if i == 0 {
            c.resizable(false).fixed_left()
        } else {
            c.sortable()
        }
    }
    fn perform_sort(
        &mut self,
        col: usize,
        sort: ColumnSort,
        _: &mut Window,
        cx: &mut Context<TableState<Self>>,
    ) {
        self.sort = (col, sort != ColumnSort::Descending);
        self.order();
        cx.notify()
    }
    fn render_td(
        &mut self,
        row: usize,
        col: usize,
        _: &mut Window,
        cx: &mut Context<TableState<Self>>,
    ) -> impl IntoElement {
        let r = &self.rows[row];
        if col == 0 {
            let path = r.repo.path.clone();
            let owner = self.view.clone();
            Checkbox::new(("retry", row))
                .accessibility_label(format!(
                    "{} · {}",
                    self.locale.text(Text::Retry),
                    r.repo.name
                ))
                .checked(self.checked.contains(&path))
                .disabled(!r.status.retryable())
                .on_click(move |checked, _, cx| {
                    let _ = owner.update(cx, |s, cx| {
                        if *checked {
                            s.checked.insert(path.clone());
                        } else {
                            s.checked.remove(&path);
                        }
                        s.refresh_rows(cx)
                    });
                })
                .into_any_element()
        } else if col == 2 {
            use gpui_kit::component::ActiveTheme;
            let (bg, fg) =
                super::theme::palette(cx.theme().is_dark(), self.high_contrast).badge(r.status);
            div()
                .px_2()
                .rounded_md()
                .bg(gpui_kit::rgb(bg))
                .text_color(gpui_kit::rgb(fg))
                .child(r.value(col, self.locale))
                .into_any_element()
        } else {
            div()
                .truncate()
                .child(r.value(col, self.locale))
                .into_any_element()
        }
    }
    fn cell_label(&self, row: usize, col: usize, _: &App) -> Option<gpui_kit::SharedString> {
        self.rows.get(row).map(|r| r.value(col, self.locale).into())
    }
    fn render_empty(
        &mut self,
        _: &mut Window,
        _: &mut Context<TableState<Self>>,
    ) -> impl IntoElement {
        let view = self.view.clone();
        let l = self.locale;
        div()
            .size_full()
            .flex()
            .flex_col()
            .items_center()
            .justify_center()
            .gap_2()
            .child(l.text(Text::None))
            .child(
                gpui_kit::component::button::Button::new("clear-filter")
                    .label(l.text(Text::All))
                    .on_click(move |_, w, cx| {
                        let _ = view.update(cx, |s, cx| {
                            s.filter = crate::Filter::All;
                            s.category = None;
                            s.search.update(cx, |i, cx| i.set_value("", w, cx));
                            s.refresh_rows(cx);
                        });
                    }),
            )
    }
    fn context_menu(
        &mut self,
        row: usize,
        mut menu: PopupMenu,
        _: &mut Window,
        _: &mut Context<TableState<Self>>,
    ) -> PopupMenu {
        for (label, action) in [
            (Text::Sync, Intent::Single),
            (Text::Retry, Intent::Single),
            (Text::OpenFolder, Intent::Folder),
            (Text::Terminal, Intent::Terminal),
            (Text::Remote, Intent::Remote),
            (Text::Category, Intent::Move),
            (Text::Remove, Intent::Remove),
        ] {
            let view = self.view.clone();
            let path = self.rows[row].repo.path.clone();
            menu = menu.item(PopupMenuItem::new(self.locale.text(label)).on_click(
                move |_, w, cx| {
                    let _ = view.update(cx, |s, cx| {
                        s.selected = Some(path.clone());
                        s.act(action, w, cx)
                    });
                },
            ));
        }
        menu
    }
}
