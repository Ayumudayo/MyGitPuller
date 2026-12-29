use super::{Field, FormAction, ReportMarkdownView};
use crate::table::ArchiveState;
use crate::*;
use anyhow::ensure;
use gpui_kit::component::WindowExt;
use mygitpuller_core::config::RemovedRecord;
use mygitpuller_core::{management, path as libpath, platform::NamedMutex};
use std::rc::Rc;

impl AppStore {
    pub fn confirm_remove(&mut self, r: Repository, w: &mut Window, cx: &mut Context<Self>) {
        self.confirm_remove_many(vec![r], w, cx);
    }

    pub fn confirm_remove_many(
        &mut self,
        repos: Vec<Repository>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if repos.is_empty() {
            return;
        }
        let l = self.locale;
        let paths: Vec<PathBuf> = repos.iter().map(|r| r.path.clone()).collect();
        let preview = paths
            .iter()
            .map(|p| p.display().to_string())
            .collect::<Vec<_>>()
            .join("\n");
        let title = if repos.len() == 1 {
            l.text(Text::Remove).to_owned()
        } else {
            l.remove_selected(repos.len())
                .trim_end_matches('…')
                .to_owned()
        };
        self.form(
            FormAction {
                title: &title,
                ok: l.text(Text::Remove),
                danger: true,
            },
            vec![],
            Some(Rc::new(move |_| {
                format!("{}\n\n{preview}", l.text(Text::RemoveNote))
            })),
            Rc::new(move |_, s, w, cx| {
                s.remove_repos(paths.clone(), w, cx);
                Ok(())
            }),
            w,
            cx,
        )
    }

    pub fn move_many_dialog(
        &mut self,
        repos: Vec<Repository>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if repos.is_empty() {
            return;
        }
        let l = self.locale;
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
        let initial = repos
            .first()
            .map(|r| r.category.clone())
            .unwrap_or_default();
        let paths: Vec<String> = repos.iter().map(|r| r.path.display().to_string()).collect();
        let names: Vec<String> = repos.iter().map(|r| r.name.clone()).collect();
        let title = l.move_selected(repos.len());
        let preview_names = names.clone();
        self.form(
            FormAction {
                title: title.trim_end_matches('…'),
                ok: l.text(Text::Move),
                danger: false,
            },
            vec![Field::text(l.text(Text::Category), initial).suggest(categories)],
            Some(Rc::new(move |v| {
                let dest = v[0].trim();
                let header = if dest.is_empty() {
                    "(root)".to_owned()
                } else {
                    dest.to_owned()
                };
                format!("{header}\n{}", preview_names.join(", "))
            })),
            Rc::new(move |v, s, w, cx| {
                let cat = v[0].clone();
                let paths = paths.clone();
                let total = paths.len();
                let names_bg = names.clone();
                let first_name = names_bg.first().cloned().unwrap_or_default();
                s.manage_with_progress(
                    store::ManageAction::Moving,
                    first_name,
                    w,
                    cx,
                    move |root, c, tx| {
                        for (idx, p) in paths.iter().enumerate() {
                            c.check()?;
                            let name = names_bg.get(idx).cloned().unwrap_or_default();
                            let _ = tx.try_send(store::UiProgress::Manage {
                                action: store::ManageAction::Moving,
                                done: idx,
                                total,
                                current: name,
                                sub_count: None,
                            });
                            management::move_repository(root, p, &cat, c)?;
                        }
                        Ok(())
                    },
                )
            }),
            w,
            cx,
        )
    }

    pub fn rename_category_dialog(
        &mut self,
        category: String,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let l = self.locale;
        if category.trim().is_empty() {
            return;
        }
        let old = category.clone();
        self.form(
            FormAction {
                title: l.text(Text::RenameShort),
                ok: l.text(Text::Rename),
                danger: false,
            },
            vec![Field::text(l.text(Text::NewName), category)],
            None,
            Rc::new(move |v, s, w, cx| {
                let new_name = v[0].trim().to_owned();
                ensure!(!new_name.is_empty(), "{}", l.text(Text::CategoryRequired));
                let old_name = old.clone();
                s.manage_with_progress(
                    store::ManageAction::Moving,
                    old_name.clone(),
                    w,
                    cx,
                    move |root, c, _| management::rename_category(root, &old_name, &new_name, c),
                )
            }),
            w,
            cx,
        );
    }

    pub fn edit_repo(&mut self, intent: Intent, w: &mut Window, cx: &mut Context<Self>) {
        let Some(root) = self.root.clone() else {
            return;
        };
        let current = self.category.clone().unwrap_or_default();
        let l = self.locale;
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

        if intent == Intent::ManageCategory {
            let ops = vec![
                ("create".into(), l.text(Text::Create).into()),
                ("rename".into(), l.text(Text::Rename).into()),
                ("delete".into(), l.text(Text::DeleteEmpty).into()),
            ];
            self.form(
                FormAction {
                    title: l.text(Text::Category),
                    ok: l.text(Text::Save),
                    danger: false,
                },
                vec![
                    Field::choice(l.text(Text::Manage), "create", ops),
                    Field::text(l.text(Text::Category), current).suggest(categories),
                    Field::text(l.text(Text::NewName), "").enabled_when(0, "rename"),
                ],
                None,
                Rc::new(move |v, s, w, cx| {
                    ensure!(
                        !v[1].trim().is_empty(),
                        "{}",
                        l.text(Text::CategoryRequired)
                    );
                    let op = v[0].clone();
                    let cat = v[1].clone();
                    let new = v[2].clone();
                    if op == "rename" {
                        ensure!(!new.trim().is_empty(), "{}", l.text(Text::CategoryRequired));
                    }
                    s.manage_with_progress(
                        store::ManageAction::Moving,
                        cat.clone(),
                        w,
                        cx,
                        move |root, c, _| match op.as_str() {
                            "create" => management::create_category(root, &cat, c),
                            "rename" => management::rename_category(root, &cat, &new, c),
                            _ => management::delete_empty_category(root, &cat, c),
                        },
                    )
                }),
                w,
                cx,
            );
            return;
        }

        let selected = if intent == Intent::Move {
            let Some(repo) = self.selected_repo().cloned() else {
                return;
            };
            Some(repo)
        } else {
            None
        };
        let (title, ok) = if intent == Intent::Move {
            (l.text(Text::MoveCategoryTitle), l.text(Text::Move))
        } else {
            (l.text(Text::Add), l.text(Text::Add))
        };
        // The URL comes first and takes the focus: it is the only required field.
        let fields = match &selected {
            Some(repo) => {
                vec![Field::text(l.text(Text::Category), &repo.category).suggest(categories)]
            }
            None => vec![
                Field::text("URL", ""),
                Field::text(l.text(Text::Category), current).suggest(categories),
                Field::text(l.text(Text::FolderNameOptional), "").help(l.text(Text::OptionalBadge)),
            ],
        };
        let excluded_paths = self
            .loaded
            .as_ref()
            .map(|d| d.config.excluded_paths.clone())
            .unwrap_or_default();
        let prev = selected.clone();
        self.form(
            FormAction {
                title,
                ok,
                danger: false,
            },
            fields,
            Some(Rc::new(move |v| {
                let cat = if prev.is_some() { &v[0] } else { &v[1] };
                let name = if let Some(r) = &prev {
                    &r.name
                } else if v[2].trim().is_empty() {
                    v[0].trim()
                        .trim_end_matches(['\\', '/'])
                        .rsplit(['/', ':', '\\'])
                        .next()
                        .unwrap_or("")
                        .trim_end_matches(".git")
                } else {
                    v[2].trim()
                };
                if name.is_empty() {
                    return String::new();
                }
                match management::target(&root, cat, name) {
                    Ok(p) => {
                        let pid = libpath::identity(&p);
                        let is_excluded = excluded_paths.iter().any(|x| {
                            let ex = libpath::identity(&root.join(x));
                            pid == ex
                                || pid.starts_with(&(ex.clone() + "/"))
                                || ex.starts_with(&(pid.clone() + "/"))
                        });
                        if is_excluded {
                            format!("{} · {}", p.display(), l.text(Text::InvalidExclusions))
                        } else if p.exists() {
                            format!("{} · {}", p.display(), l.text(Text::AlreadyExists))
                        } else {
                            p.display().to_string()
                        }
                    }
                    Err(e) => e.to_string(),
                }
            })),
            Rc::new(move |v, s, w, cx| {
                if let Some(r) = &selected {
                    let cat = v[0].clone();
                    let p = r.path.display().to_string();
                    let label = r.name.clone();
                    s.manage_with_progress(
                        store::ManageAction::Moving,
                        label,
                        w,
                        cx,
                        move |root, c, _| management::move_repository(root, &p, &cat, c).map(drop),
                    )
                } else {
                    let cat = v[1].clone();
                    let url = v[0].trim().to_owned();
                    ensure!(!url.is_empty(), "{}", l.text(Text::UrlRequired));
                    let name = v[2].trim().to_owned();
                    let label = if name.is_empty() {
                        url.clone()
                    } else {
                        name.clone()
                    };
                    s.manage_with_progress(
                        store::ManageAction::Cloning,
                        label,
                        w,
                        cx,
                        move |root, c, _| {
                            management::clone_repo(
                                root,
                                &url,
                                &cat,
                                (!name.is_empty()).then_some(name.as_str()),
                                c,
                            )
                            .map(drop)
                        },
                    )
                }
            }),
            w,
            cx,
        )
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
            vec![Field::toggle(l.text(Text::RemoveStaleOrphanLocks), false)],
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
                        l.text(Text::NoLocksFound).into()
                    } else {
                        rows.into_iter()
                            .map(|e| {
                                let label = l.lock_outcome(e.outcome);
                                if let Some(detail) = e.detail {
                                    format!("{label} · {} ({detail})", e.path.display())
                                } else {
                                    format!("{label} · {}", e.path.display())
                                }
                            })
                            .collect::<Vec<_>>()
                            .join("\n")
                    }))
                })
            }),
            w,
            cx,
        )
    }

    pub(crate) fn restore_elsewhere_dialog(
        &mut self,
        record: RemovedRecord,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let l = self.locale;
        let Some(root) = self.root.clone() else {
            return;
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
        let selector = record.removed_path.display().to_string();
        let default_cat = record.category.clone();
        let default_name = record.name.clone();
        self.form(
            FormAction {
                title: l.text(Text::RestoreElsewhereTitle),
                ok: l.text(Text::Restore),
                danger: false,
            },
            vec![
                Field::text(l.text(Text::Category), &record.category).suggest(categories),
                Field::text(l.text(Text::NewFolderNameOptional), ""),
            ],
            Some(Rc::new(move |v| {
                let cat = v[0].trim();
                let name = if v[1].trim().is_empty() {
                    default_name.as_str()
                } else {
                    v[1].trim()
                };
                match management::target(&root, cat, name) {
                    Ok(p) if p.exists() => {
                        format!("→ {}\n{}", p.display(), l.text(Text::AlreadyExists))
                    }
                    Ok(p) => format!("→ {}", p.display()),
                    Err(e) => e.to_string(),
                }
            })),
            Rc::new(move |v, s, w, cx| {
                let cat = v[0].trim().to_owned();
                let name = v[1].trim().to_owned();
                let selector = selector.clone();
                let cat_arg = (cat != default_cat).then_some(cat);
                let label = if name.is_empty() {
                    record.name.clone()
                } else {
                    name.clone()
                };
                s.manage_with_progress(
                    store::ManageAction::Restoring,
                    label,
                    w,
                    cx,
                    move |root, c, _| {
                        management::restore(
                            root,
                            &selector,
                            cat_arg.as_deref(),
                            (!name.is_empty()).then_some(name.as_str()),
                            c,
                        )
                        .map(drop)
                    },
                )
            }),
            w,
            cx,
        );
    }

    pub(crate) fn confirm_purge_archived(
        &mut self,
        selected: Vec<(RemovedRecord, ArchiveState)>,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        let l = self.locale;
        let all_missing = !selected.is_empty()
            && selected
                .iter()
                .all(|(_, state)| *state == ArchiveState::Missing);
        let targets: Vec<String> = selected
            .iter()
            .map(|(r, _)| r.removed_path.display().to_string())
            .collect();
        let summary = if all_missing {
            format!(
                "{}\n{}",
                l.text(Text::ArchiveMissingHeadline),
                targets.join("\n")
            )
        } else {
            format!(
                "{}\n{}",
                l.text(Text::PurgeWarningSummary),
                targets.join("\n")
            )
        };
        let title = if all_missing {
            l.text(Text::ArchiveCleanRecord).to_owned()
        } else if targets.len() == 1 {
            l.text(Text::Purge).to_owned()
        } else {
            l.purge_selected(targets.len())
                .trim_end_matches('…')
                .to_owned()
        };
        let ok = if all_missing {
            l.text(Text::ArchiveCleanRecord)
        } else {
            l.text(Text::Purge)
        };
        self.form(
            FormAction {
                title: &title,
                ok,
                danger: !all_missing,
            },
            vec![],
            Some(Rc::new(move |_| summary.clone())),
            Rc::new(move |_, s, w, cx| {
                s.purge_archived(selected.clone(), w, cx);
                Ok(())
            }),
            w,
            cx,
        );
    }

    pub fn reports_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let Some(data) = &self.loaded else { return };
        let l = self.locale;
        let root = data.inventory.root.clone();
        if data.reports.is_empty() {
            self.show_info(self.locale.text(Text::NoReportsSaved));
            cx.notify();
            return;
        }
        let files: Vec<(String, String)> = data
            .reports
            .iter()
            .filter_map(|p| {
                let name = p.file_name()?.to_str()?.to_owned();
                Some((name.clone(), name))
            })
            .collect();
        let first_file = files[0].0.clone();
        let ops = vec![
            ("view".into(), l.text(Text::ViewReport).into()),
            ("json".into(), "JSON".into()),
            ("csv".into(), "CSV".into()),
            ("system".into(), l.text(Text::OpenInDefaultApp).into()),
        ];
        self.form(
            FormAction {
                title: l.text(Text::Reports),
                ok: l.text(Text::Confirm),
                danger: false,
            },
            vec![
                Field::list_choice(l.text(Text::Reports), &first_file, files),
                Field::choice(l.text(Text::Manage), "view", ops),
            ],
            None,
            Rc::new(move |v, s, w, cx| {
                let path = libpath::below(&root, Path::new(&v[0]))?;
                match v[1].as_str() {
                    "system" => {
                        cx.open_with_system(&path);
                        Ok(())
                    }
                    "view" => {
                        let title = v[0].clone();
                        let task =
                            cx.background_spawn(async move { crate::reports::preview(&path) });
                        let weak = cx.weak_entity();
                        cx.spawn_in(w, async move |_, cx| {
                            let res = task.await;
                            let _ = cx.update(|w, cx| match res {
                                Ok(text) => {
                                    let modal =
                                        cx.new(|_| ReportMarkdownView { text: text.into() });
                                    w.open_dialog(cx, move |d, _, _| {
                                        d.title(title.clone()).width(px(760.)).child(modal.clone())
                                    });
                                }
                                Err(e) => {
                                    let _ = weak.update(cx, |s, cx| {
                                        s.show_error(&e);
                                        cx.notify();
                                    });
                                }
                            });
                        })
                        .detach();
                        Ok(())
                    }
                    other => {
                        let csv = other == "csv";
                        s.work(BusyGate::Managing, None, w, cx, move |_, _| {
                            let target = crate::reports::export(&path, csv)?;
                            Ok(store::Outcome::Info(target.display().to_string()))
                        })
                    }
                }
            }),
            w,
            cx,
        )
    }
}
