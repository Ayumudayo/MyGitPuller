use crate::*;
use anyhow::{Context as _, Result, ensure};
use gpui_kit::component::WindowExt;
use mygitpuller_core::{
    config, management, path as libpath,
    platform::{NamedMutex, open_terminal},
};
use std::rc::Rc;

fn tr(l: Locale, ko: &'static str, en: &'static str) -> &'static str {
    if l == Locale::Ko { ko } else { en }
}
pub struct Field {
    label: String,
    value: String,
    choices: Vec<String>,
    suggestions: Vec<String>,
    enabled_by: Option<usize>,
}
impl Field {
    fn text(label: &str, value: impl ToString) -> Self {
        Self {
            label: label.into(),
            value: value.to_string(),
            choices: vec![],
            suggestions: vec![],
            enabled_by: None,
        }
    }
    fn choice(label: &str, value: &str, choices: &[&str]) -> Self {
        Self {
            label: label.into(),
            value: value.into(),
            choices: choices.iter().map(|x| x.to_string()).collect(),
            suggestions: vec![],
            enabled_by: None,
        }
    }
    fn suggest(mut self, values: Vec<String>) -> Self {
        self.suggestions = values;
        self
    }
    fn enabled_by(mut self, index: usize) -> Self {
        self.enabled_by = Some(index);
        self
    }
    fn toggle(label: &str, value: bool) -> Self {
        Self::choice(label, if value { "✓" } else { "—" }, &["✓", "—"])
    }
}
type Submit =
    Rc<dyn Fn(Vec<String>, &mut AppStore, &mut Window, &mut Context<AppStore>) -> Result<()>>;
type Preview = Rc<dyn Fn(&[String]) -> String>;
struct Draft {
    owner: WeakEntity<AppStore>,
    fields: Vec<(Field, Entity<InputState>)>,
    submit: Submit,
    preview: Option<Preview>,
    error: String,
    ok: String,
    locale: Locale,
    danger: bool,
}
impl Draft {
    fn values(&self, cx: &App) -> Vec<String> {
        self.fields
            .iter()
            .map(|(f, input)| {
                if f.choices.is_empty() {
                    input.read(cx).value().to_string()
                } else {
                    f.value.clone()
                }
            })
            .collect()
    }
}
impl Render for Draft {
    fn render(&mut self, w: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let mut body = div()
            .id("form-body")
            .max_h((w.viewport_size().height - px(180.)).max(px(120.)))
            .overflow_y_scroll()
            .flex()
            .flex_col()
            .gap_2();
        for (i, (f, st)) in self.fields.iter().enumerate() {
            let mut field = div()
                .flex()
                .flex_col()
                .gap_1()
                .child(div().text_sm().child(f.label.clone()));
            if f.choices.is_empty() {
                let disabled = f.enabled_by.is_some_and(|n| self.fields[n].0.value != "✓");
                field = field.child(Input::new(st).id(("draft-field", i)).disabled(disabled));
                if !f.suggestions.is_empty() {
                    let mut group = div().flex().flex_wrap().gap_1();
                    for (j, text) in f.suggestions.iter().enumerate() {
                        let value = text.clone();
                        let input = st.clone();
                        group = group.child(
                            Button::new(("suggestion", j))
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
            } else {
                let mut opts = div().flex().flex_wrap().gap_1();
                for (j, value) in f.choices.iter().enumerate() {
                    let v = value.clone();
                    let b = Button::new(("choice", i * 128 + j))
                        .compact()
                        .label(v.clone())
                        .on_click(cx.listener(move |s, _, _, cx| {
                            s.fields[i].0.value = v.clone();
                            cx.notify()
                        }));
                    opts = opts.child(if value == &f.value {
                        b.primary()
                    } else {
                        b.ghost()
                    })
                }
                field = field.child(opts)
            }
            body = body.child(field)
        }
        if let Some(preview) = &self.preview {
            let p = preview(&self.values(cx));
            if !p.is_empty() {
                body = body.child(SelectableText::new("draft-preview", p));
            }
        }
        if !self.error.is_empty() {
            body = body.child(SelectableText::new("form-error", self.error.clone()))
        }
        let ok = Button::new("commit-draft")
            .label(self.ok.clone())
            .on_click(cx.listener(|s, _, w, cx| {
                let values = s.values(cx);
                let apply = s.submit.clone();
                let result = s.owner.update(cx, |owner, cx| apply(values, owner, w, cx));
                match result {
                    Ok(Ok(())) => w.close_dialog(cx),
                    Ok(Err(e)) => {
                        s.error = e.to_string();
                        cx.notify()
                    }
                    Err(_) => w.close_dialog(cx),
                }
            }));
        div().flex().flex_col().gap_3().child(body).child(
            div()
                .flex()
                .justify_end()
                .gap_2()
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
        let FormAction { title, ok, danger } = action;
        if self.modal_open {
            return;
        }
        self.modal_open = true;
        let owner = cx.weak_entity();
        let locale = self.locale;
        let ok = ok.to_owned();
        let title = title.to_owned();
        let watch = owner.clone();
        let content = cx.new(|cx: &mut Context<Draft>| {
            let fields = fields
                .into_iter()
                .map(|f| {
                    let input = cx.new(|cx| {
                        InputState::new(w, cx)
                            .placeholder(f.label.clone())
                            .default_value(f.value.clone())
                    });
                    cx.subscribe(&input, |_, _, _: &InputEvent, cx| cx.notify())
                        .detach();
                    (f, input)
                })
                .collect();
            Draft {
                owner: watch,
                fields,
                submit,
                preview,
                error: String::new(),
                ok,
                locale,
                danger,
            }
        });
        w.open_dialog(cx, move |d, _, _| {
            let owner = owner.clone();
            d.title(title.clone())
                .width(px(550.))
                .child(content.clone())
                .on_close(move |_, _, cx| {
                    let _ = owner.update(cx, |s, cx| {
                        s.modal_open = false;
                        cx.notify()
                    });
                })
        });
    }
    pub fn close_prompt(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        self.form(
            FormAction {
                title: tr(
                    l,
                    "실행 중인 작업을 취소하고 종료할까요?",
                    "Cancel the current operation and quit?",
                ),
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
                    w.remove_window()
                }
                cx.notify();
                Ok(())
            }),
            w,
            cx,
        )
    }
    pub fn root_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        if self.modal_open {
            return;
        }
        self.modal_open = true;
        let owner = cx.weak_entity();
        let recent = self.settings.recent_library_roots.clone();
        w.open_dialog(cx, move |d, _, _| {
            let mut list = div().flex().flex_col().gap_1();
            for (i, p) in recent.iter().enumerate() {
                let owner = owner.clone();
                let p = p.clone();
                list = list.child(
                    Button::new(("recent", i))
                        .label(p.display().to_string())
                        .on_click(move |_, w, cx| {
                            w.close_dialog(cx);
                            let _ = owner.update(cx, |s, cx| s.scan(p.clone(), w, cx));
                        }),
                )
            }
            let browse = owner.clone();
            let close = owner.clone();
            d.title(l.text(Text::ChooseRoot))
                .child(list)
                .child(
                    Button::new("browse")
                        .primary()
                        .label(l.text(Text::ChooseRoot))
                        .on_click(move |_, w, cx| {
                            w.close_dialog(cx);
                            let _ = browse.update(cx, |_, cx| {
                                let rx = cx.prompt_for_paths(PathPromptOptions {
                                    files: false,
                                    directories: true,
                                    multiple: false,
                                    prompt: Some(l.text(Text::ChooseRoot).into()),
                                });
                                cx.spawn_in(w, async move |view, cx| {
                                    let choice = rx.await;
                                    let _ = view.update_in(cx, |s, w, cx| match choice {
                                        Ok(Ok(Some(v))) => {
                                            if let Some(p) = v.into_iter().next() {
                                                s.scan(p, w, cx)
                                            }
                                        }
                                        Ok(Ok(None)) => (),
                                        other => {
                                            s.banner = Some(format!("{other:?}"));
                                            cx.notify()
                                        }
                                    });
                                })
                                .detach();
                            });
                        }),
                )
                .on_close(move |_, _, cx| {
                    let _ = close.update(cx, |s, _| s.modal_open = false);
                })
        });
    }
    pub fn terminal_dialog(&mut self, p: PathBuf, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        self.form(
            FormAction {
                title: l.text(Text::Terminal),
                ok: l.text(Text::Terminal),
                danger: false,
            },
            vec![Field::choice(
                l.text(Text::Terminal),
                "Windows Terminal",
                &["Windows Terminal", "PowerShell", "Git Bash"],
            )],
            None,
            Rc::new(move |v, _, _, _| open_terminal(&p, &v[0])),
            w,
            cx,
        )
    }
    pub fn confirm_remove(&mut self, r: Repository, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        let p = r.path.display().to_string();
        let preview = p.clone();
        self.form(
            FormAction {
                title: l.text(Text::Remove),
                ok: l.text(Text::Remove),
                danger: true,
            },
            vec![],
            Some(Rc::new(move |_| preview.clone())),
            Rc::new(move |_, s, w, cx| {
                let p = p.clone();
                s.manage(w, cx, move |root, c| {
                    management::remove(root, &p, c).map(drop)
                });
                Ok(())
            }),
            w,
            cx,
        )
    }
    pub fn edit_repo(&mut self, intent: Intent, w: &mut Window, cx: &mut Context<Self>) {
        let Some(root) = self.root.clone() else {
            return;
        };
        let current = self.category.clone().unwrap_or_default();
        let l = self.locale;
        if intent == Intent::ManageCategory {
            let ops = [
                tr(l, "생성", "Create"),
                tr(l, "이름 변경", "Rename"),
                tr(l, "빈 폴더 삭제", "Delete empty"),
            ];
            self.form(
                FormAction {
                    title: l.text(Text::Category),
                    ok: l.text(Text::Save),
                    danger: false,
                },
                vec![
                    Field::choice(l.text(Text::Manage), ops[0], &ops),
                    Field::text(l.text(Text::Category), current),
                    Field::text(tr(l, "새 이름", "New name"), ""),
                ],
                None,
                Rc::new(move |v, s, w, cx| {
                    ensure!(!v[1].trim().is_empty(), "Category is required");
                    let op = v[0].clone();
                    let cat = v[1].clone();
                    let new = v[2].clone();
                    s.manage(w, cx, move |root, c| {
                        if op == ops[0] {
                            management::create_category(root, &cat, c)
                        } else if op == ops[1] {
                            management::rename_category(root, &cat, &new, c)
                        } else {
                            management::delete_empty_category(root, &cat, c)
                        }
                    });
                    Ok(())
                }),
                w,
                cx,
            );
            return;
        }
        let selected = self.selected_repo().cloned();
        if intent == Intent::Move && selected.is_none() {
            return;
        }
        let title = if intent == Intent::Move {
            l.text(Text::Category)
        } else {
            l.text(Text::Add)
        };
        let categories = self
            .loaded
            .as_ref()
            .map(|d| {
                d.config
                    .categories
                    .iter()
                    .cloned()
                    .chain(d.inventory.repos.iter().map(|r| r.category.clone()))
                    .filter(|s| !s.is_empty())
                    .collect::<BTreeSet<_>>()
                    .into_iter()
                    .collect::<Vec<_>>()
            })
            .unwrap_or_default();
        let mut fields =
            vec![Field::text(l.text(Text::Category), current).suggest(categories.clone())];
        if intent == Intent::Add {
            fields.push(Field::text("URL", ""));
            fields.push(Field::text(
                tr(l, "폴더 이름 (선택)", "Folder name (optional)"),
                "",
            ));
        }
        let categories = categories.join(", ");
        let prev = selected.clone();
        self.form(
            FormAction {
                title,
                ok: title,
                danger: false,
            },
            fields,
            Some(Rc::new(move |v| {
                let name = if let Some(r) = &prev {
                    &r.name
                } else if v[2].is_empty() {
                    v[1].trim_end_matches('/')
                        .rsplit(['/', ':', '\\'])
                        .next()
                        .unwrap_or("")
                        .trim_end_matches(".git")
                } else {
                    &v[2]
                };
                if name.is_empty() {
                    return categories.clone();
                }
                match management::target(&root, &v[0], name) {
                    Ok(p) if p.exists() => {
                        format!("{} · {}", p.display(), tr(l, "이미 존재", "Already exists"))
                    }
                    Ok(p) => p.display().to_string(),
                    Err(e) => e.to_string(),
                }
            })),
            Rc::new(move |v, s, w, cx| {
                let cat = v[0].clone();
                if let Some(r) = &selected {
                    let p = r.path.display().to_string();
                    s.manage(w, cx, move |root, c| {
                        management::move_repository(root, &p, &cat, c).map(drop)
                    });
                } else {
                    ensure!(!v[1].is_empty(), "URL");
                    let url = v[1].clone();
                    let name = v[2].clone();
                    s.manage(w, cx, move |root, c| {
                        management::clone_repo(
                            root,
                            &url,
                            &cat,
                            (!name.is_empty()).then_some(name.as_str()),
                            c,
                        )
                        .map(drop)
                    });
                }
                Ok(())
            }),
            w,
            cx,
        )
    }
    pub fn settings_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        let config = self.loaded.as_ref().map(|d| d.config.clone());
        let o = config
            .as_ref()
            .map(|c| c.default_options.clone())
            .unwrap_or_default();
        let mut fields = vec![
            Field::choice(
                l.text(Text::Language),
                self.settings.language.as_deref().unwrap_or("auto"),
                &["auto", "ko", "en"],
            ),
            Field::choice(
                l.text(Text::Theme),
                self.settings.theme.as_deref().unwrap_or("system"),
                &["system", "dark", "light", "high-contrast"],
            ),
        ];
        if let Some(c) = &config {
            fields.extend([
                Field::choice(
                    l.text(Text::Mode),
                    match o.sync_mode() {
                        SyncMode::ForceMirror => "force-mirror",
                        SyncMode::SafeFastForward => "safe-ff",
                        SyncMode::FetchOnly => "fetch-only",
                    },
                    &["force-mirror", "safe-ff", "fetch-only"],
                ),
                Field::toggle(l.text(Text::NoClean), o.clean_untracked),
                Field::toggle(tr(l, "모든 브랜치", "All branches"), o.sync_all_branches),
                Field::toggle(
                    tr(l, "서브모듈 초기화", "Initialize submodules"),
                    o.init_missing_submodules,
                ),
                Field::text(l.text(Text::Workers), o.max_degree_of_parallelism),
                Field::text(l.text(Text::Timeout), o.timeout().as_secs_f64()),
                Field::toggle(
                    tr(l, "오래된 Git 잠금 정리", "Clean stale Git locks"),
                    o.stale_git_lock_cleanup,
                ),
                Field::text(
                    tr(l, "잠금 최소 경과 시간(분)", "Minimum lock age (minutes)"),
                    o.lock_age().unwrap_or_default().as_secs_f64() / 60.,
                )
                .enabled_by(8),
                Field::text(
                    l.text(Text::Exclusions),
                    serde_json::to_string(&c.excluded_paths).unwrap(),
                ),
                Field::text(tr(l, "보존할 리포트 수", "Reports to keep"), o.keep_reports),
                Field::text(
                    tr(l, "SSH 호스트 매핑 (JSON)", "SSH host mappings (JSON)"),
                    serde_json::to_string(&o.ssh_host_mappings).unwrap(),
                ),
            ]);
        }
        self.form(
            FormAction {
                title: l.text(Text::Settings),
                ok: l.text(Text::Save),
                danger: false,
            },
            fields,
            None,
            Rc::new(move |v, s, w, cx| {
                let mut settings = s.settings.clone();
                let file = s.settings_file.clone();
                settings.language = Some(v[0].clone());
                settings.theme = Some(v[1].clone());
                if let Some(original) = &config {
                    let mut opts = original.default_options.clone();
                    opts.mode = Some(match v[2].as_str() {
                        "safe-ff" => SyncMode::SafeFastForward,
                        "fetch-only" => SyncMode::FetchOnly,
                        _ => SyncMode::ForceMirror,
                    });
                    opts.clean_untracked = v[3] == "✓";
                    opts.sync_all_branches = v[4] == "✓";
                    opts.init_missing_submodules = v[5] == "✓";
                    opts.max_degree_of_parallelism = v[6].parse()?;
                    let seconds = v[7].parse::<f64>()?;
                    ensure!(
                        seconds.is_finite() && seconds > 0. && seconds * 1000. <= i32::MAX as f64,
                        "Invalid timeout"
                    );
                    opts.git_timeout_milliseconds = (seconds * 1000.).round() as i64;
                    opts.stale_git_lock_cleanup = v[8] == "✓";
                    if opts.stale_git_lock_cleanup {
                        let minutes = v[9].parse::<f64>()?;
                        ensure!(
                            minutes.is_finite() && (0.0..=5256000.).contains(&minutes),
                            "Invalid lock age"
                        );
                        let secs = (minutes * 60.).round() as u64;
                        opts.stale_git_lock_age = format!(
                            "{}.{:02}:{:02}:{:02}",
                            secs / 86400,
                            secs / 3600 % 24,
                            secs / 60 % 60,
                            secs % 60
                        );
                    }
                    let excluded: Vec<String> = serde_json::from_str(&v[10])?;
                    let excluded = libpath::exclusions(&excluded)?;
                    opts.keep_reports = v[11].parse()?;
                    opts.ssh_host_mappings = serde_json::from_str(&v[12])?;
                    opts.validate()?;
                    let root = original.library_root.clone();
                    s.work(BusyGate::Managing, None, w, cx, move |cancel, _| {
                        let _lease = NamedMutex::acquire(
                            "MyGitPuller_Root_",
                            &root,
                            opts.timeout(),
                            cancel,
                        )?;
                        let mut current = LibraryConfig::load(&root)?;
                        current.default_options = opts;
                        current.excluded_paths = excluded;
                        current.save(cancel)?;
                        if let Some(file) = file {
                            config::save_json(&file, &settings)?;
                        }
                        Ok(store::Outcome::Settings(settings))
                    });
                } else {
                    if let Some(file) = file {
                        config::save_json(&file, &settings)?;
                    }
                    s.apply_settings(settings, w, cx);
                }
                Ok(())
            }),
            w,
            cx,
        )
    }
    pub fn apply_settings(
        &mut self,
        settings: AppSettings,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        self.settings = settings;
        self.locale = self
            .settings
            .language
            .as_deref()
            .unwrap_or("auto")
            .parse::<LocalePreference>()
            .unwrap_or_default()
            .resolve();
        gpui_kit::component::set_locale(self.locale.tag());
        crate::theme::apply(self.settings.theme.as_deref(), cx);
        self.search.update(cx, |input, cx| {
            input.set_placeholder(self.locale.messages().search_repositories, w, cx)
        });
        self.refresh_rows(cx)
    }
    pub fn lock_dialog(&mut self, r: Repository, w: &mut Window, cx: &mut Context<Self>) {
        let l = self.locale;
        let Some(data) = &self.loaded else { return };
        let timeout = data.config.default_options.timeout();
        let age = data.config.default_options.lock_age().unwrap_or_default();
        let root = data.inventory.root.clone();
        self.form(
            FormAction {
                title: l.text(Text::CheckLocks),
                ok: l.text(Text::Confirm),
                danger: false,
            },
            vec![Field::toggle(
                tr(
                    l,
                    "소유자가 없는 오래된 잠금 해제",
                    "Remove stale orphan locks",
                ),
                false,
            )],
            Some(Rc::new({
                let p = r.path.clone();
                move |_| p.display().to_string()
            })),
            Rc::new(move |v, s, w, cx| {
                let cleanup = v[0] == "✓";
                let root = root.clone();
                let p = r.path.clone();
                s.work(BusyGate::Managing, None, w, cx, move |cancel, _| {
                    let _root = NamedMutex::acquire("MyGitPuller_Root_", &root, timeout, cancel)?;
                    let repo = mygitpuller_core::inventory::safe_repository(&root, &p)?;
                    let _repo =
                        NamedMutex::acquire("MyGitPuller_", repo.common_dir(), timeout, cancel)?;
                    let rows = mygitpuller_core::locks::inspect(&repo, age, cleanup, cancel)?;
                    Ok(store::Outcome::Info(if rows.is_empty() {
                        tr(l, "잠금 파일이 없습니다.", "No lock files found.").into()
                    } else {
                        rows.into_iter()
                            .map(|e| format!("{:?} {}", e.outcome, e.path.display()))
                            .collect::<Vec<_>>()
                            .join("\n")
                    }))
                });
                Ok(())
            }),
            w,
            cx,
        )
    }
    pub fn removed_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let Some(data) = &self.loaded else { return };
        let l = self.locale;
        let rows = data.config.removed_repositories.clone();
        if rows.is_empty() {
            self.banner = Some(tr(l, "보관한 저장소가 없습니다.", "The archive is empty.").into());
            cx.notify();
            return;
        }
        let ids = rows
            .iter()
            .map(|r| r.removed_path.display().to_string())
            .collect::<Vec<_>>();
        let refs = ids.iter().map(String::as_str).collect::<Vec<_>>();
        let ops = [
            l.text(Text::Restore),
            l.text(Text::OpenFolder),
            l.text(Text::Remote),
            l.text(Text::Purge),
            tr(l, "원래 폴더 열기", "Open original folder"),
        ];
        let categories = data.config.categories.clone();
        let preview = rows.clone();
        let aliases = data.config.default_options.ssh_host_mappings.clone();
        self.form(
            FormAction {
                title: l.text(Text::Removed),
                ok: l.text(Text::Confirm),
                danger: false,
            },
            vec![
                Field::choice(l.text(Text::Name), &ids[0], &refs),
                Field::choice(l.text(Text::Manage), ops[0], &ops),
                Field::text(
                    tr(l, "복구 카테고리 (선택)", "Restore category (optional)"),
                    "",
                )
                .suggest(categories),
                Field::text(
                    tr(l, "새 폴더 이름 (선택)", "New folder name (optional)"),
                    "",
                ),
            ],
            Some(Rc::new(move |v| {
                preview
                    .iter()
                    .find(|r| r.removed_path.to_string_lossy() == v[0])
                    .map_or_else(String::new, |r| {
                        format!(
                            "{}\n{}",
                            r.original_path.display(),
                            if r.original_path.exists() {
                                tr(
                                    l,
                                    "원래 경로가 사용 중입니다. 다른 위치를 선택하세요.",
                                    "The original path exists. Choose another location.",
                                )
                            } else {
                                tr(l, "원래 위치로 복구 가능", "Original path available")
                            }
                        )
                    })
            })),
            Rc::new(move |v, s, w, cx| {
                let r = rows
                    .iter()
                    .find(|r| r.removed_path.to_string_lossy() == v[0])
                    .context("No archive selected")?
                    .clone();
                let p = v[0].clone();
                if v[1] == ops[0] {
                    let cat = v[2].clone();
                    let name = v[3].clone();
                    s.manage(w, cx, move |root, c| {
                        management::restore(
                            root,
                            &p,
                            (!cat.is_empty()).then_some(cat.as_str()),
                            (!name.is_empty()).then_some(name.as_str()),
                            c,
                        )
                        .map(drop)
                    })
                } else if v[1] == ops[1] {
                    mygitpuller_core::platform::open_folder(&r.removed_path)?
                } else if v[1] == ops[2] {
                    let url = r
                        .remote_url
                        .and_then(|s| mygitpuller_core::redact::browser_url(&s, &aliases))
                        .context("No browser URL")?;
                    cx.open_url(url.as_str())
                } else if v[1] == ops[4] {
                    mygitpuller_core::platform::open_folder(&r.original_path)?;
                } else {
                    cx.defer_in(w, move |s, w, cx| {
                        let path = p.clone();
                        s.form(
                            FormAction {
                                title: l.text(Text::Purge),
                                ok: l.text(Text::Purge),
                                danger: true,
                            },
                            vec![],
                            Some(Rc::new(move |_| path.clone())),
                            Rc::new(move |_, s, w, cx| {
                                let p = p.clone();
                                s.manage(w, cx, move |root, c| management::purge(root, &p, c));
                                Ok(())
                            }),
                            w,
                            cx,
                        )
                    })
                }
                Ok(())
            }),
            w,
            cx,
        )
    }
    pub fn reports_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let Some(data) = &self.loaded else { return };
        let l = self.locale;
        let root = data.inventory.root.clone();
        if data.reports.is_empty() {
            self.banner = Some(tr(l, "저장된 리포트가 없습니다.", "No reports saved.").into());
            cx.notify();
            return;
        }
        let files = data
            .reports
            .iter()
            .filter_map(|p| p.file_name()?.to_str().map(str::to_owned))
            .collect::<Vec<_>>();
        let refs = files.iter().map(String::as_str).collect::<Vec<_>>();
        let view_label = tr(l, "리포트 보기", "View report");
        let ops = [
            view_label,
            "JSON",
            "CSV",
            tr(l, "기본 앱으로 열기", "Open in default app"),
        ];
        self.form(
            FormAction {
                title: l.text(Text::Reports),
                ok: l.text(Text::Confirm),
                danger: false,
            },
            vec![
                Field::choice(l.text(Text::Reports), refs[0], &refs),
                Field::choice(l.text(Text::Manage), ops[0], &ops),
            ],
            None,
            Rc::new(move |v, s, w, cx| {
                let path = libpath::below(&root, Path::new(&v[0]))?;
                if v[1] == ops[3] {
                    cx.open_with_system(&path);
                } else if v[1] == ops[0] {
                    let text = mygitpuller_core::redact::redact(&std::fs::read_to_string(&path)?);
                    let title = v[0].clone();
                    cx.defer_in(w, move |s, w, cx| {
                        s.modal_open = true;
                        let owner = cx.weak_entity();
                        w.open_dialog(cx, move |d, w, _| {
                            let owner = owner.clone();
                            let document = gpui_kit::component::text::TextView::markdown(
                                "report-markdown",
                                text.clone(),
                            )
                            .selectable(true)
                            .link(|_, _| None)
                            .image_source(|_| "icons/file.svg".into());
                            d.title(title.clone())
                                .width(px(760.))
                                .child(
                                    div()
                                        .id("report-scroll")
                                        .max_h((w.viewport_size().height - px(180.)).max(px(120.)))
                                        .overflow_y_scroll()
                                        .child(document),
                                )
                                .on_close(move |_, _, cx| {
                                    let _ = owner.update(cx, |s, cx| {
                                        s.modal_open = false;
                                        cx.notify()
                                    });
                                })
                        });
                    });
                } else {
                    let p = path.with_extension("json");
                    let r: report::Report = config::read_json(&p)?
                        .context("No structured data for this legacy report")?;
                    let target = if v[1] == "CSV" {
                        path.with_extension("csv")
                    } else {
                        path.with_extension("export.json")
                    };
                    if v[1] == "CSV" {
                        config::atomic(&target, report::csv(&r).as_bytes())?
                    } else {
                        config::save_json(&target, &r)?
                    }
                    s.banner = Some(target.display().to_string())
                }
                Ok(())
            }),
            w,
            cx,
        )
    }
}
