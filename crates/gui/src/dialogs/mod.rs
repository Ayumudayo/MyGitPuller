mod repo;
mod settings;
mod submodule_auth;

use crate::*;
use anyhow::Result;
use gpui_kit::component::{
    ActiveTheme, WindowExt, checkbox::Checkbox, scroll::ScrollableElement as _, text::TextView,
};
use mygitpuller_core::{platform::open_terminal, redact::redact};
use std::rc::Rc;

type DynamicHelp = Rc<dyn Fn(&str) -> Option<(String, bool)>>;
type FieldAction = Rc<dyn Fn(&mut Window, &mut App)>;

enum FieldKind {
    Text,
    Choice(Vec<(String, String)>),
    Toggle,
    ListChoice(Vec<(String, String)>),
    /// A row with a label/help on the left and an immediate-action button on the right.
    Action {
        button: String,
        icon: IconName,
        run: FieldAction,
    },
}

pub struct Field {
    label: String,
    value: String,
    kind: FieldKind,
    suggestions: Vec<String>,
    enabled_by: Option<(usize, String)>,
    read_only: bool,
    section: Option<String>,
    tab: Option<usize>,
    card: Option<String>,
    compact_input: bool,
    help: Option<String>,
    dynamic_help: Option<DynamicHelp>,
}

impl Field {
    fn text(label: &str, value: impl ToString) -> Self {
        Self {
            label: label.into(),
            value: value.to_string(),
            kind: FieldKind::Text,
            suggestions: vec![],
            enabled_by: None,
            read_only: false,
            section: None,
            tab: None,
            card: None,
            compact_input: false,
            help: None,
            dynamic_help: None,
        }
    }

    fn choice(label: &str, value: &str, options: Vec<(String, String)>) -> Self {
        Self {
            label: label.into(),
            value: value.into(),
            kind: FieldKind::Choice(options),
            suggestions: vec![],
            enabled_by: None,
            read_only: false,
            section: None,
            tab: None,
            card: None,
            compact_input: false,
            help: None,
            dynamic_help: None,
        }
    }

    fn list_choice(label: &str, value: &str, options: Vec<(String, String)>) -> Self {
        Self {
            label: label.into(),
            value: value.into(),
            kind: FieldKind::ListChoice(options),
            suggestions: vec![],
            enabled_by: None,
            read_only: false,
            section: None,
            tab: None,
            card: None,
            compact_input: false,
            help: None,
            dynamic_help: None,
        }
    }

    fn suggest(mut self, values: Vec<String>) -> Self {
        self.suggestions = values;
        self
    }

    fn enabled_when(mut self, index: usize, expected_value: impl Into<String>) -> Self {
        self.enabled_by = Some((index, expected_value.into()));
        self
    }

    fn disabled(mut self, read_only: bool) -> Self {
        self.read_only = read_only;
        self
    }

    fn tab(mut self, tab: usize) -> Self {
        self.tab = Some(tab);
        self
    }

    fn card(mut self, title: impl Into<String>) -> Self {
        self.card = Some(title.into());
        self
    }

    fn compact_input(mut self) -> Self {
        self.compact_input = true;
        self
    }

    fn help(mut self, text: impl Into<String>) -> Self {
        self.help = Some(text.into());
        self
    }

    fn dynamic_help(mut self, f: impl Fn(&str) -> Option<(String, bool)> + 'static) -> Self {
        self.dynamic_help = Some(Rc::new(f));
        self
    }

    fn action(
        label: &str,
        button: &str,
        icon: IconName,
        run: impl Fn(&mut Window, &mut App) + 'static,
    ) -> Self {
        let mut field = Self::text(label, "");
        field.kind = FieldKind::Action {
            button: button.into(),
            icon,
            run: Rc::new(run),
        };
        field
    }

    fn toggle(label: &str, value: bool) -> Self {
        Self {
            label: label.into(),
            value: if value { "✓" } else { "—" }.into(),
            kind: FieldKind::Toggle,
            suggestions: vec![],
            enabled_by: None,
            read_only: false,
            section: None,
            tab: None,
            card: None,
            compact_input: false,
            help: None,
            dynamic_help: None,
        }
    }
}

pub(super) struct FormTab {
    pub group: String,
    pub label: String,
    pub icon: IconName,
}

type Submit =
    Rc<dyn Fn(Vec<String>, &mut AppStore, &mut Window, &mut Context<AppStore>) -> Result<()>>;
type Preview = Rc<dyn Fn(&[String]) -> String>;
type TabNote = Rc<dyn Fn(usize) -> Option<String>>;

struct Draft {
    owner: WeakEntity<AppStore>,
    /// Holds the focus when a tab switch hides the focused input, so Escape
    /// still reaches the dialog.
    nav_focus: FocusHandle,
    fields: Vec<(Field, Entity<InputState>)>,
    tabs: Vec<FormTab>,
    active_tab: usize,
    tab_note: Option<TabNote>,
    submit: Submit,
    preview: Option<Preview>,
    preview_text: String,
    error: String,
    ok: String,
    locale: Locale,
    danger: bool,
    high_contrast: bool,
}

impl Draft {
    fn values(&self, cx: &App) -> Vec<String> {
        self.fields
            .iter()
            .map(|(f, input)| match f.kind {
                FieldKind::Text => input.read(cx).value().to_string(),
                _ => f.value.clone(),
            })
            .collect()
    }

    /// Applies the form; `true` when the dialog should close.
    fn commit(&mut self, w: &mut Window, cx: &mut Context<Self>) -> bool {
        let values = self.values(cx);
        let apply = self.submit.clone();
        let result = self
            .owner
            .update(cx, |owner, cx| apply(values, owner, w, cx));
        match result {
            Ok(Err(e)) => {
                self.error = redact(&e.to_string());
                cx.notify();
                false
            }
            Ok(Ok(())) | Err(_) => true,
        }
    }

    /// Enter submits short forms. Destructive prompts and the tabbed settings
    /// need their button, so there it does nothing.
    fn commit_with_enter(&mut self, w: &mut Window, cx: &mut Context<Self>) -> bool {
        !self.danger && self.tabs.is_empty() && self.commit(w, cx)
    }

    fn recompute_preview(&mut self, cx: &App) {
        if let Some(preview) = &self.preview {
            let values = self.values(cx);
            self.preview_text = preview(&values);
        }
    }

    fn render_field(&self, i: usize, cx: &mut Context<Self>) -> gpui_kit::Div {
        let (f, st) = &self.fields[i];
        let disabled = f.read_only
            || f.enabled_by
                .as_ref()
                .is_some_and(|(idx, expected)| self.fields[*idx].0.value != *expected);
        let mut field = div().flex().flex_col().gap(px(5.));
        let mut inline_help_rendered = false;
        match &f.kind {
            FieldKind::Action { button, icon, run } => {
                inline_help_rendered = true;
                let mut left = div()
                    .flex_1()
                    .min_w_0()
                    .flex()
                    .flex_col()
                    .gap(px(2.))
                    .child(
                        div()
                            .text_sm()
                            .font_weight(FontWeight::SEMIBOLD)
                            .child(f.label.clone()),
                    );
                if let Some(help) = &f.help {
                    left = left.child(
                        div()
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .font_family(MONO_FONT)
                            .child(help.clone()),
                    );
                }
                let run = run.clone();
                field = field.child(
                    div()
                        .flex()
                        .items_center()
                        .justify_between()
                        .gap_4()
                        .child(left)
                        .child(
                            Button::new(("draft-action", i))
                                .compact()
                                .outline()
                                .icon(Icon::new(*icon))
                                .label(button.clone())
                                .disabled(disabled)
                                .on_click(move |_, w, cx| run(w, cx)),
                        ),
                );
            }
            FieldKind::Toggle => {
                let checked = f.value == "✓";
                field = field.child(
                    Checkbox::new(("toggle", i))
                        .label(f.label.clone())
                        .accessibility_label(f.label.clone())
                        .checked(checked)
                        .disabled(disabled)
                        .on_click(cx.listener(move |s, next, _, cx| {
                            s.fields[i].0.value = if *next { "✓" } else { "—" }.into();
                            s.recompute_preview(cx);
                            cx.notify();
                        })),
                );
            }
            FieldKind::Text if f.compact_input => {
                inline_help_rendered = true;
                let mut left = div()
                    .flex_1()
                    .min_w_0()
                    .flex()
                    .flex_col()
                    .gap(px(2.))
                    .child(
                        div()
                            .text_sm()
                            .font_weight(FontWeight::SEMIBOLD)
                            .child(f.label.clone()),
                    );
                if let Some(help) = &f.help {
                    left = left.child(
                        div()
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(help.clone()),
                    );
                }
                field = field.child(
                    div()
                        .flex()
                        .items_center()
                        .justify_between()
                        .gap_4()
                        .child(left)
                        .child(
                            div()
                                .w(px(124.))
                                .flex_shrink_0()
                                .child(Input::new(st).id(("draft-field", i)).disabled(disabled)),
                        ),
                );
            }
            FieldKind::Text => {
                field = field
                    .child(
                        div()
                            .text_sm()
                            .font_weight(FontWeight::SEMIBOLD)
                            .child(f.label.clone()),
                    )
                    .child(Input::new(st).id(("draft-field", i)).disabled(disabled));
                if !f.suggestions.is_empty() && !disabled {
                    let mut group = div().flex().flex_wrap().gap_1();
                    for (j, text) in f.suggestions.iter().enumerate() {
                        let value = text.clone();
                        let input = st.clone();
                        group = group.child(
                            Button::new(("suggestion", i * 128 + j))
                                .compact()
                                .ghost()
                                .label(value.clone())
                                .on_click(move |_, w, cx| {
                                    input.update(cx, |s, cx| s.set_value(value.clone(), w, cx))
                                }),
                        );
                    }
                    field = field.child(group);
                }
            }
            FieldKind::Choice(options) => {
                field = field.child(
                    div()
                        .text_sm()
                        .font_weight(FontWeight::SEMIBOLD)
                        .child(f.label.clone()),
                );
                let mut opts = div().flex().flex_wrap().gap_1();
                for (j, (value, display)) in options.iter().enumerate() {
                    let v = value.clone();
                    let b = Button::new(("choice", i * 128 + j))
                        .compact()
                        .disabled(disabled)
                        .label(display.clone())
                        .on_click(cx.listener(move |s, _, _, cx| {
                            s.fields[i].0.value = v.clone();
                            s.recompute_preview(cx);
                            cx.notify()
                        }));
                    opts = opts.child(if value == &f.value {
                        b.primary()
                    } else {
                        b.outline()
                    });
                }
                field = field.child(opts);
            }
            FieldKind::ListChoice(options) => {
                field = field.child(
                    div()
                        .text_sm()
                        .font_weight(FontWeight::SEMIBOLD)
                        .child(f.label.clone()),
                );
                let mut list = div()
                    .id(("list-choice", i))
                    .max_h(px(150.))
                    .overflow_y_scroll()
                    .border_1()
                    .border_color(cx.theme().border)
                    .rounded_md()
                    .p_1()
                    .flex()
                    .flex_col()
                    .gap_1();
                for (j, (value, display)) in options.iter().enumerate() {
                    let v = value.clone();
                    let b = Button::new(("choice", i * 128 + j))
                        .compact()
                        .w_full()
                        .disabled(disabled)
                        .label(display.clone())
                        .on_click(cx.listener(move |s, _, _, cx| {
                            s.fields[i].0.value = v.clone();
                            s.recompute_preview(cx);
                            cx.notify()
                        }));
                    list = list.child(if value == &f.value {
                        b.primary()
                    } else {
                        b.ghost()
                    });
                }
                field = field.child(list);
            }
        }
        if !inline_help_rendered && let Some(help) = &f.help {
            field = field.child(
                div()
                    .text_xs()
                    .text_color(cx.theme().muted_foreground)
                    .child(help.clone()),
            );
        }
        if let Some(dyn_help) = &f.dynamic_help {
            let current = match f.kind {
                FieldKind::Text => st.read(cx).value().to_string(),
                _ => f.value.clone(),
            };
            if let Some((text, is_warn)) = dyn_help(&current) {
                if is_warn {
                    let p = crate::theme::palette(cx.theme().is_dark(), self.high_contrast);
                    field = field.child(
                        div()
                            .px_2()
                            .py(px(5.))
                            .rounded_md()
                            .bg(rgb(p.badges[2].0))
                            .text_color(rgb(p.badges[2].1))
                            .text_xs()
                            .child(text),
                    );
                } else {
                    field = field.child(
                        div()
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(text),
                    );
                }
            }
        }
        field
    }
}

impl Render for Draft {
    fn render(&mut self, w: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let max_body_h = (w.viewport_size().height - px(196.)).max(px(180.));
        let main_content = if self.tabs.is_empty() {
            let mut body = div()
                .id("form-body")
                .max_h(max_body_h)
                .overflow_y_scrollbar()
                .pr_2()
                .flex()
                .flex_col()
                .gap_2();
            for i in 0..self.fields.len() {
                if let Some(heading) = self.fields[i].0.section.clone() {
                    body = body.child(
                        div()
                            .when(i > 0, |d| {
                                d.mt_2().pt_2().border_t_1().border_color(cx.theme().border)
                            })
                            .text_xs()
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(cx.theme().muted_foreground)
                            .child(heading),
                    );
                }
                body = body.child(self.render_field(i, cx));
            }
            if !self.preview_text.is_empty() {
                body = body.child(
                    div()
                        .id("draft-preview-box")
                        .test_support()
                        .p_2()
                        .text_sm()
                        .rounded_md()
                        .bg(cx.theme().secondary)
                        .text_color(cx.theme().secondary_foreground)
                        .child(SelectableText::new(
                            "draft-preview",
                            self.preview_text.clone(),
                        )),
                );
            }
            body.into_any_element()
        } else {
            let p = crate::theme::palette(cx.theme().is_dark(), self.high_contrast);
            let mut nav = div()
                .track_focus(&self.nav_focus)
                .w(px(196.))
                .flex_shrink_0()
                .p_2()
                .rounded_lg()
                .bg(rgb(p.head_bg))
                .border_1()
                .border_color(cx.theme().border)
                .flex()
                .flex_col()
                .gap_1();
            let mut last_group: Option<String> = None;
            for (idx, tab) in self.tabs.iter().enumerate() {
                if last_group.as_deref() != Some(tab.group.as_str()) {
                    let first_group = last_group.is_none();
                    nav = nav.child(
                        div()
                            .when(!first_group, |d| {
                                d.mt_2().pt_2().border_t_1().border_color(rgb(p.row_border))
                            })
                            .px_2()
                            .pb(px(2.))
                            .text_xs()
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(cx.theme().muted_foreground)
                            .child(tab.group.clone()),
                    );
                    last_group = Some(tab.group.clone());
                }
                let active = self.active_tab == idx;
                nav = nav.child(
                    div()
                        .id(("settings-tab", idx))
                        .test_support()
                        .flex()
                        .items_center()
                        .gap_2()
                        .px_2()
                        .py(px(7.))
                        .rounded_md()
                        .cursor_pointer()
                        .text_sm()
                        .when(active, |d| {
                            d.bg(rgb(p.selected))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(cx.theme().foreground)
                        })
                        .when(!active, |d| {
                            d.text_color(cx.theme().muted_foreground).hover(|s| {
                                s.bg(cx.theme().secondary).text_color(cx.theme().foreground)
                            })
                        })
                        .child(Icon::new(tab.icon).small())
                        .child(div().truncate().child(tab.label.clone()))
                        .on_click(cx.listener(move |s, _, w, cx| {
                            s.active_tab = idx;
                            w.focus(&s.nav_focus, cx);
                            cx.notify();
                        })),
                );
            }

            let mut pane = div()
                .id("form-body")
                .flex_1()
                .min_w_0()
                // Fixed so switching tabs does not resize the dialog.
                .min_h(px(640.).min(max_body_h))
                .max_h(max_body_h)
                .overflow_y_scrollbar()
                .pr_2()
                .flex()
                .flex_col()
                .gap_3();

            if let Some(note_fn) = &self.tab_note
                && let Some(note) = note_fn(self.active_tab)
            {
                pane = pane.child(
                    div()
                        .id("settings-tab-note")
                        .flex()
                        .items_start()
                        .gap_2()
                        .p_3()
                        .rounded_lg()
                        .bg(cx.theme().secondary)
                        .border_1()
                        .border_color(cx.theme().border)
                        .text_sm()
                        .text_color(cx.theme().secondary_foreground)
                        .child(Icon::new(IconName::Info).small())
                        .child(div().flex_1().child(note)),
                );
            }

            let mut cards: Vec<(Option<String>, Vec<usize>)> = Vec::new();
            for i in 0..self.fields.len() {
                if self.fields[i].0.tab != Some(self.active_tab) {
                    continue;
                }
                let card_name = self.fields[i].0.card.clone();
                if let Some(existing) = cards.iter_mut().find(|c| c.0 == card_name) {
                    existing.1.push(i);
                } else {
                    cards.push((card_name, vec![i]));
                }
            }
            for (title, indices) in cards {
                let mut card = div()
                    .rounded_lg()
                    .border_1()
                    .border_color(cx.theme().border)
                    .overflow_hidden()
                    .flex()
                    .flex_col();
                if let Some(title) = title {
                    card = card.child(
                        div()
                            .px_3()
                            .py(px(7.))
                            .bg(rgb(p.head_bg))
                            .border_b_1()
                            .border_color(cx.theme().border)
                            .text_xs()
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(cx.theme().muted_foreground)
                            .child(title),
                    );
                }
                let mut rows = div().px_3().py_1().flex().flex_col();
                for (pos, idx) in indices.into_iter().enumerate() {
                    rows = rows.child(
                        div()
                            .py(px(8.))
                            .when(pos > 0, |d| d.border_t_1().border_color(rgb(p.row_border)))
                            .child(self.render_field(idx, cx)),
                    );
                }
                pane = pane.child(card.child(rows));
            }
            if !self.preview_text.is_empty() {
                pane = pane.child(
                    div()
                        .id("draft-preview-box")
                        .test_support()
                        .p_2()
                        .text_sm()
                        .rounded_md()
                        .bg(cx.theme().secondary)
                        .text_color(cx.theme().secondary_foreground)
                        .child(SelectableText::new(
                            "draft-preview",
                            self.preview_text.clone(),
                        )),
                );
            }
            div()
                .flex()
                .items_start()
                .gap_4()
                .child(nav)
                .child(pane)
                .into_any_element()
        };
        let ok = Button::new("commit-draft")
            .label(self.ok.clone())
            .on_click(cx.listener(|s, _, w, cx| {
                if s.commit(w, cx) {
                    w.close_dialog(cx);
                }
            }));
        let mut root = div().flex().flex_col().gap_3().child(main_content);
        if !self.error.is_empty() {
            root = root.child(
                div()
                    .id("form-error-box")
                    .test_support()
                    .p_2()
                    .rounded_md()
                    .border_1()
                    .border_color(cx.theme().danger)
                    .text_color(cx.theme().danger)
                    .child(SelectableText::new("form-error", self.error.clone())),
            );
        }
        root.child(
            div()
                .flex()
                .justify_end()
                .gap_2()
                .pt_2()
                .border_t_1()
                .border_color(cx.theme().border)
                .child(
                    Button::new("cancel-draft")
                        .label(self.locale.text(Text::Cancel))
                        .on_click(|_, w, cx| w.close_dialog(cx)),
                )
                .child(if self.danger {
                    ok.danger()
                } else {
                    ok.primary()
                }),
        )
    }
}

struct FormAction<'a> {
    title: &'a str,
    ok: &'a str,
    danger: bool,
}

struct RootDialogView {
    owner: WeakEntity<AppStore>,
    locale: Locale,
    recent: Vec<PathBuf>,
    error: Option<String>,
}

impl Render for RootDialogView {
    fn render(&mut self, _: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let mut list = div()
            .id("recent-roots")
            .max_h(px(200.))
            .overflow_y_scroll()
            .flex()
            .flex_col()
            .gap_1();
        for (i, p) in self.recent.iter().enumerate() {
            let p = p.clone();
            list = list.child(
                Button::new(("recent", i))
                    .w_full()
                    .compact()
                    .label(p.display().to_string())
                    .on_click(cx.listener(move |view, _, w, cx| {
                        if !p.is_dir() {
                            view.error =
                                Some(format!("{}: {}", l.text(Text::ChooseRoot), p.display()));
                            cx.notify();
                            return;
                        }
                        w.close_dialog(cx);
                        let _ = view.owner.update(cx, |s, cx| s.scan(p.clone(), w, cx));
                    })),
            );
        }
        let mut root = div().flex().flex_col().gap_2().child(list);
        if let Some(err) = &self.error {
            root = root.child(
                div()
                    .p_2()
                    .rounded_md()
                    .border_1()
                    .border_color(cx.theme().danger)
                    .text_color(cx.theme().danger)
                    .child(SelectableText::new("root-switch-error", err.clone())),
            );
        }
        root.child(
            div().flex().justify_end().gap_2().child(
                Button::new("browse")
                    .primary()
                    .label(l.text(Text::ChooseRoot))
                    .on_click(cx.listener(move |view, _, w, cx| {
                        let dialog_entity = cx.weak_entity();
                        let owner = view.owner.clone();
                        let rx = cx.prompt_for_paths(PathPromptOptions {
                            files: false,
                            directories: true,
                            multiple: false,
                            prompt: Some(l.text(Text::ChooseRoot).into()),
                        });
                        cx.spawn_in(w, async move |_, cx| {
                            let choice = rx.await;
                            match choice {
                                Ok(Ok(Some(v))) => {
                                    if let Some(p) = v.into_iter().next() {
                                        if !p.is_dir() {
                                            let _ = dialog_entity.update(cx, |d, cx| {
                                                d.error = Some(format!(
                                                    "{}: {}",
                                                    l.text(Text::ChooseRoot),
                                                    p.display()
                                                ));
                                                cx.notify();
                                            });
                                        } else {
                                            let _ = cx.update(|w, cx| w.close_dialog(cx));
                                            let _ =
                                                owner.update_in(cx, |s, w, cx| s.scan(p, w, cx));
                                        }
                                    }
                                }
                                Ok(Ok(None)) => (),
                                Ok(Err(e)) => {
                                    let _ = dialog_entity.update(cx, |d, cx| {
                                        d.error = Some(redact(&e.to_string()));
                                        cx.notify();
                                    });
                                }
                                Err(e) => {
                                    let _ = dialog_entity.update(cx, |d, cx| {
                                        d.error = Some(redact(&e.to_string()));
                                        cx.notify();
                                    });
                                }
                            }
                        })
                        .detach();
                    })),
            ),
        )
    }
}

struct ReportMarkdownView {
    text: SharedString,
}

impl Render for ReportMarkdownView {
    fn render(&mut self, w: &mut Window, _cx: &mut Context<Self>) -> impl IntoElement {
        let document = TextView::markdown("report-markdown", self.text.clone())
            .selectable(true)
            .link(|_, _| None)
            .image_source(|_| "icons/file.svg".into());
        div()
            .id("report-scroll")
            .max_h((w.viewport_size().height - px(180.)).max(px(120.)))
            .overflow_y_scroll()
            .child(document)
    }
}

impl AppStore {
    fn form(
        &mut self,
        action: FormAction<'_>,
        fields: Vec<Field>,
        preview: Option<Preview>,
        submit: Submit,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.form_with_tabs(action, fields, vec![], None, preview, submit, None, w, cx);
    }

    #[allow(clippy::too_many_arguments)]
    fn form_with_tabs(
        &mut self,
        action: FormAction<'_>,
        fields: Vec<Field>,
        tabs: Vec<FormTab>,
        tab_note: Option<TabNote>,
        preview: Option<Preview>,
        submit: Submit,
        preferred_width: Option<f32>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let FormAction { title, ok, danger } = action;
        if w.has_active_dialog(cx) {
            return;
        }
        let owner = cx.weak_entity();
        let locale = self.locale;
        let high_contrast = theme::high_contrast(self.settings.theme.as_deref());
        let ok = ok.to_owned();
        let title = title.to_owned();
        let first_text_input = std::cell::RefCell::new(None);
        let content = cx.new(|cx: &mut Context<Draft>| {
            let fields: Vec<_> = fields
                .into_iter()
                .map(|f| {
                    let input = cx.new(|cx| {
                        InputState::new(w, cx)
                            .placeholder(if f.compact_input {
                                String::new()
                            } else {
                                f.label.clone()
                            })
                            .default_value(f.value.clone())
                    });
                    if matches!(f.kind, FieldKind::Text)
                        && tabs.is_empty()
                        && first_text_input.borrow().is_none()
                    {
                        *first_text_input.borrow_mut() = Some(input.focus_handle(cx));
                    }
                    cx.subscribe(&input, |draft, _, e: &InputEvent, cx| {
                        if matches!(e, InputEvent::Change) {
                            draft.recompute_preview(cx);
                            cx.notify();
                        }
                    })
                    .detach();
                    (f, input)
                })
                .collect();
            let mut draft = Draft {
                owner,
                nav_focus: cx.focus_handle(),
                fields,
                tabs,
                active_tab: 0,
                tab_note,
                submit,
                preview,
                preview_text: String::new(),
                error: String::new(),
                ok,
                locale,
                danger,
                high_contrast,
            };
            draft.recompute_preview(cx);
            draft
        });
        w.open_dialog(cx, move |d, w, _| {
            let width = match preferred_width {
                Some(pref) => (w.viewport_size().width - px(64.))
                    .min(px(pref))
                    .max(px(560.)),
                None => px(560.),
            };
            let form = content.clone();
            d.title(title.clone())
                .width(width)
                .child(content.clone())
                // Without this the dialog's own Enter closes it and drops the input.
                .on_ok(move |_, w, cx| form.update(cx, |d, cx| d.commit_with_enter(w, cx)))
        });
        // Opening the dialog moves the focus to its frame, so this comes after.
        if let Some(focus) = first_text_input.into_inner() {
            w.focus(&focus, cx);
        }
    }

    pub fn close_prompt(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        self.form(
            FormAction {
                title: l.text(Text::CloseWhileRunningTitle),
                ok: l.text(Text::Confirm),
                danger: true,
            },
            vec![],
            None,
            Rc::new(|_, s, w, cx| {
                if let Some(c) = &s.token {
                    s.close_after = true;
                    c.cancel()
                } else {
                    s.persist_window_sync(w);
                    w.remove_window();
                }
                cx.notify();
                Ok(())
            }),
            w,
            cx,
        )
    }

    /// Pre-wipe review dialog shown after a sync stops repositories with local
    /// files or unpushed commits that force mirror would delete (SPEC §10).
    pub fn kept_files_dialog(
        &mut self,
        repo_paths: Vec<PathBuf>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if w.has_active_dialog(cx) {
            return;
        }
        let Some(data) = &self.loaded else {
            return;
        };
        let requested: BTreeSet<String> = repo_paths
            .iter()
            .map(|p| mygitpuller_core::path::identity(p))
            .collect();
        let total_repos = data.inventory.repos.len();
        let mut items: Vec<KeptRepoItem> = Vec::new();
        for res in &data.history {
            let id = mygitpuller_core::path::identity(&res.repo.path);
            if !requested.contains(&id) {
                continue;
            }
            if let Some(kept) = &res.kept
                && !kept.is_empty()
            {
                items.push(KeptRepoItem {
                    id,
                    path: res.repo.path.clone(),
                    name: res.repo.name.clone(),
                    kept: kept.clone(),
                    wipe: false,
                });
            }
        }
        if items.is_empty() {
            return;
        }
        items.sort_by_key(|a| a.name.to_lowercase());
        let other_done = total_repos.saturating_sub(items.len());
        let owner = cx.weak_entity();
        let locale = self.locale;
        let high = theme::high_contrast(self.settings.theme.as_deref());
        let keep_all_focus = cx.focus_handle();
        let view_focus = keep_all_focus.clone();
        let view = cx.new(|_| KeptFilesDialogView {
            owner,
            locale,
            high,
            other_done,
            items,
            keep_all_focus: view_focus,
        });
        w.open_dialog(cx, move |d, w, _| {
            let max_w = (w.viewport_size().width - px(48.)).max(px(400.));
            d.width(px(720.).min(max_w))
                .close_button(false)
                .keyboard(true)
                .overlay_closable(true)
                .child(view.clone())
                // Enter and Esc act as "Keep all" (close without syncing).
                .on_ok(|_, _, _| true)
        });
        w.focus(&keep_all_focus, cx);
    }

    pub fn root_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        if w.has_active_dialog(cx) {
            return;
        }
        let owner = cx.weak_entity();
        let recent = self.settings.recent_library_roots.clone();
        let view = cx.new(|_| RootDialogView {
            owner,
            locale: l,
            recent,
            error: None,
        });
        w.open_dialog(cx, move |d, _, _| {
            d.title(l.text(Text::ChooseRoot))
                .width(px(540.))
                .child(view.clone())
        });
    }

    pub fn terminal_dialog(&mut self, p: PathBuf, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        let opts = ["Windows Terminal", "PowerShell", "PowerShell 7", "Git Bash"]
            .into_iter()
            .map(|s| (s.to_owned(), s.to_owned()))
            .collect();
        self.form(
            FormAction {
                title: l.text(Text::Terminal),
                ok: l.text(Text::Terminal),
                danger: false,
            },
            vec![Field::choice(
                l.text(Text::Terminal),
                "Windows Terminal",
                opts,
            )],
            None,
            Rc::new(move |v, _, _, _| open_terminal(&p, &v[0])),
            w,
            cx,
        )
    }
}

struct KeptRepoItem {
    id: String,
    path: PathBuf,
    name: String,
    kept: mygitpuller_core::sync::KeptFiles,
    wipe: bool,
}

pub(crate) fn kept_summary(l: Locale, k: &mygitpuller_core::sync::KeptFiles) -> String {
    let mut parts = Vec::new();
    if k.modified > 0 {
        parts.push(l.modified_files_n(k.modified));
    }
    if k.ignored > 0 {
        parts.push(l.ignored_files_n(k.ignored));
    }
    if k.untracked > 0 {
        parts.push(l.untracked_files_n(k.untracked));
    }
    if k.unpushed_commits > 0 {
        parts.push(l.unpushed_commits_n(k.unpushed_commits));
    }
    parts.join(", ")
}

struct KeptFilesDialogView {
    owner: WeakEntity<AppStore>,
    locale: Locale,
    high: bool,
    other_done: usize,
    items: Vec<KeptRepoItem>,
    keep_all_focus: FocusHandle,
}

impl KeptFilesDialogView {
    fn submit_wipe(&self, w: &mut Window, cx: &mut Context<Self>) {
        let mut sel = Selection::default();
        let mut approved = std::collections::BTreeMap::new();
        for item in &self.items {
            if item.wipe {
                sel.repositories.insert(item.path.display().to_string());
                approved.insert(item.id.clone(), item.kept.hash.clone());
            }
        }
        if sel.repositories.is_empty() {
            return;
        }
        let owner = self.owner.clone();
        w.close_dialog(cx);
        let _ = owner.update(cx, |s, cx| {
            if let Err(e) = s.sync_with_approvals(sel, approved, false, false, w, cx) {
                s.show_error(&e);
            }
        });
    }

    fn preview_files(&self, k: &mygitpuller_core::sync::KeptFiles) -> String {
        let total = k.total_files();
        if k.files.is_empty() {
            return String::new();
        }
        let first = k.files[0].clone();
        if k.files.len() == 1 {
            let extra = total.saturating_sub(1);
            if extra > 0 {
                format!("{first} {}", self.locale.and_n_more_compact(extra))
            } else {
                first
            }
        } else {
            let second = &k.files[1];
            let extra = total.max(k.files.len()).saturating_sub(2);
            if extra > 0 {
                format!(
                    "{first}\n{second} {}",
                    self.locale.and_n_more_compact(extra)
                )
            } else {
                format!("{first}\n{second}")
            }
        }
    }
}

impl Render for KeptFilesDialogView {
    fn render(&mut self, w: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let p = theme::palette(cx.theme().is_dark(), self.high);
        let max_list_h = (w.viewport_size().height - px(260.)).max(px(140.));
        let wipe_count = self.items.iter().filter(|item| item.wipe).count();

        let mut list = div()
            .id("kept-files-list")
            .max_h(max_list_h)
            .overflow_y_scrollbar()
            .flex()
            .flex_col();

        for (i, item) in self.items.iter().enumerate() {
            let on = item.wipe;
            let files_preview = self.preview_files(&item.kept);
            let summary = kept_summary(l, &item.kept);

            let keep_btn = div()
                .id(("kept-keep", i))
                .test_support()
                .role(gpui_kit::accesskit::Role::Button)
                .tab_stop(true)
                .h(px(36.))
                .px(px(14.))
                .rounded(px(6.))
                .flex()
                .items_center()
                .justify_center()
                .whitespace_nowrap()
                .cursor_pointer()
                .bg(if on {
                    gpui_kit::transparent_black()
                } else {
                    rgb(p.fg).into()
                })
                .text_color(rgb(if on { p.fg_2 } else { p.bg }))
                .hover(|s| if on { s.bg(rgb(p.hover)) } else { s })
                .focus_visible(|s| s.border_2().border_color(rgb(p.accent)))
                .on_click(cx.listener(move |v, _, _, cx| {
                    v.items[i].wipe = false;
                    cx.notify();
                }))
                .on_key_down(cx.listener(move |v, e: &KeyDownEvent, _, cx| {
                    if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                        v.items[i].wipe = false;
                        cx.stop_propagation();
                        cx.notify();
                    }
                }))
                .child(l.text(Text::Keep));

            let wipe_btn = div()
                .id(("kept-wipe-opt", i))
                .test_support()
                .role(gpui_kit::accesskit::Role::Button)
                .tab_stop(true)
                .h(px(36.))
                .px(px(14.))
                .rounded(px(6.))
                .flex()
                .items_center()
                .justify_center()
                .whitespace_nowrap()
                .cursor_pointer()
                .bg(if on {
                    rgb(p.bad).into()
                } else {
                    gpui_kit::transparent_black()
                })
                .text_color(rgb(if on { p.on_bad } else { p.fg_2 }))
                .hover(|s| if on { s } else { s.bg(rgb(p.hover)) })
                .focus_visible(|s| s.border_2().border_color(rgb(p.accent)))
                .on_click(cx.listener(move |v, _, _, cx| {
                    v.items[i].wipe = true;
                    cx.notify();
                }))
                .on_key_down(cx.listener(move |v, e: &KeyDownEvent, _, cx| {
                    if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                        v.items[i].wipe = true;
                        cx.stop_propagation();
                        cx.notify();
                    }
                }))
                .child(l.text(Text::DeleteAndMirror));

            let toggle = div()
                .flex_shrink_0()
                .flex()
                .gap(px(4.))
                .p(px(4.))
                .rounded(px(8.))
                .bg(rgb(p.code))
                .when(p.is_high_contrast, |d| {
                    d.border_1().border_color(rgb(p.line_strong))
                })
                .child(keep_btn)
                .child(wipe_btn);

            let mut left = div()
                .flex_1()
                .min_w_0()
                .flex()
                .flex_col()
                .child(
                    div()
                        .text_size(px(16.))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(rgb(p.fg))
                        .truncate()
                        .child(item.name.clone()),
                )
                .child(
                    div()
                        .text_size(px(14.))
                        .text_color(rgb(p.warn_fg))
                        .child(summary),
                );
            if !files_preview.is_empty() {
                left = left.child(
                    div()
                        .mt(px(4.))
                        .font_family(MONO_FONT)
                        .text_size(px(12.5))
                        .line_height(px(20.))
                        .text_color(rgb(p.muted))
                        .child(files_preview),
                );
            }

            list = list.child(
                div()
                    .flex()
                    .items_start()
                    .gap(px(20.))
                    .py(px(16.))
                    .border_t_1()
                    .border_color(rgb(p.line))
                    .child(left)
                    .child(toggle),
            );
        }

        let note = if wipe_count == 0 {
            l.text(Text::NoFilesWillBeDeleted).to_owned()
        } else {
            l.files_cannot_be_recovered(wipe_count)
        };
        let go_label = if wipe_count == 0 {
            l.text(Text::DeleteAndMirror).to_owned()
        } else {
            l.delete_and_mirror_n(wipe_count)
        };

        let keep_all_btn = div()
            .id("kept-keep-all")
            .test_support()
            .track_focus(&self.keep_all_focus)
            .tab_stop(true)
            .role(gpui_kit::accesskit::Role::Button)
            .h(px(38.))
            .px(px(14.))
            .rounded(px(6.))
            .border_1()
            .border_color(rgb(p.line_strong))
            .flex()
            .items_center()
            .justify_center()
            .whitespace_nowrap()
            .cursor_pointer()
            .text_color(rgb(p.fg))
            .hover(|s| s.bg(rgb(p.hover)))
            .focus_visible(|s| s.border_2().border_color(rgb(p.accent)))
            .on_click(|_, w, cx| w.close_dialog(cx))
            .on_key_down(|e: &KeyDownEvent, w, cx| {
                if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                    cx.stop_propagation();
                    w.close_dialog(cx);
                }
            })
            .child(l.text(Text::KeepAll));

        let wipe_confirm_btn = div()
            .id("kept-wipe")
            .test_support()
            .role(gpui_kit::accesskit::Role::Button)
            .tab_stop(wipe_count > 0)
            .h(px(38.))
            .px(px(18.))
            .rounded(px(6.))
            .flex()
            .items_center()
            .justify_center()
            .whitespace_nowrap()
            .font_weight(FontWeight::SEMIBOLD)
            .when(wipe_count == 0, |d| {
                d.bg(rgb(p.chip)).text_color(rgb(p.fg)).opacity(0.45)
            })
            .when(wipe_count > 0, |d| {
                d.bg(rgb(p.bad))
                    .text_color(rgb(p.on_bad))
                    .cursor_pointer()
                    .focus_visible(|s| s.border_2().border_color(rgb(p.accent)))
                    .on_click(cx.listener(|v, _, w, cx| v.submit_wipe(w, cx)))
                    .on_key_down(cx.listener(|v, e: &KeyDownEvent, w, cx| {
                        if matches!(e.keystroke.key.as_str(), "enter" | "space") {
                            cx.stop_propagation();
                            v.submit_wipe(w, cx);
                        }
                    }))
            })
            .child(go_label);

        let footer = div()
            .flex()
            .items_center()
            .gap(px(10.))
            .pt(px(22.))
            .border_t_1()
            .border_color(rgb(p.line))
            .child(
                div()
                    .id("kept-files-note")
                    .test_support()
                    .flex_1()
                    .text_color(rgb(if wipe_count == 0 { p.muted } else { p.bad_fg }))
                    .child(note),
            )
            .child(keep_all_btn)
            .child(wipe_confirm_btn);

        div()
            .id("kept-files-dialog")
            .test_support()
            .flex()
            .flex_col()
            .bg(rgb(p.side))
            .text_color(rgb(p.fg))
            .text_size(px(14.))
            .p(px(12.))
            .when(p.is_high_contrast, |d| {
                d.rounded(px(10.))
                    .border_1()
                    .border_color(rgb(p.line_strong))
            })
            .child(
                div()
                    .text_size(px(24.))
                    .line_height(px(31.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .child(l.repos_left_as_is(self.items.len())),
            )
            .child(
                div()
                    .mt(px(6.))
                    .mb(px(20.))
                    .text_color(rgb(p.muted))
                    .child(l.kept_files_dialog_body(self.other_done)),
            )
            .child(list)
            .child(footer)
    }
}
