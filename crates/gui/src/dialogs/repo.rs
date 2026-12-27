use super::{Field, FormAction, ReportMarkdownView};
use crate::*;
use anyhow::{Context as _, ensure};
use gpui_kit::component::WindowExt;
use mygitpuller_core::{management, path as libpath, platform::NamedMutex, redact::redact};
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
        };
        self.form(
            FormAction {
                title: &title,
                ok: l.text(Text::Remove),
                danger: true,
            },
            vec![],
            Some(Rc::new(move |_| preview.clone())),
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
        self.form(
            FormAction {
                title: &title,
                ok: l.text(Text::Save),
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
                format!("{header}\n{}", names.join(", "))
            })),
            Rc::new(move |v, s, w, cx| {
                let cat = v[0].clone();
                let paths = paths.clone();
                s.manage(w, cx, move |root, c| {
                    for p in &paths {
                        c.check()?;
                        management::move_repository(root, p, &cat, c)?;
                    }
                    Ok(())
                })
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
                    s.manage(w, cx, move |root, c| match op.as_str() {
                        "create" => management::create_category(root, &cat, c),
                        "rename" => management::rename_category(root, &cat, &new, c),
                        _ => management::delete_empty_category(root, &cat, c),
                    })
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
        let title = if intent == Intent::Move {
            l.text(Text::Category)
        } else {
            l.text(Text::Add)
        };
        let mut fields = vec![Field::text(l.text(Text::Category), current).suggest(categories)];
        if intent == Intent::Add {
            fields.push(Field::text("URL", ""));
            fields.push(Field::text(l.text(Text::FolderNameOptional), ""));
        }
        let excluded_paths = self
            .loaded
            .as_ref()
            .map(|d| d.config.excluded_paths.clone())
            .unwrap_or_default();
        let prev = selected.clone();
        let opt_hint = l.text(Text::OptionalBadge);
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
                } else if v[2].trim().is_empty() {
                    v[1].trim()
                        .trim_end_matches(['\\', '/'])
                        .rsplit(['/', ':', '\\'])
                        .next()
                        .unwrap_or("")
                        .trim_end_matches(".git")
                } else {
                    v[2].trim()
                };
                if name.is_empty() {
                    return if prev.is_none() {
                        opt_hint.to_owned()
                    } else {
                        String::new()
                    };
                }
                match management::target(&root, &v[0], name) {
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
                let cat = v[0].clone();
                if let Some(r) = &selected {
                    let p = r.path.display().to_string();
                    s.manage(w, cx, move |root, c| {
                        management::move_repository(root, &p, &cat, c).map(drop)
                    })
                } else {
                    let url = v[1].trim().to_owned();
                    ensure!(!url.is_empty(), "{}", l.text(Text::UrlRequired));
                    let name = v[2].trim().to_owned();
                    s.manage(w, cx, move |root, c| {
                        management::clone_repo(
                            root,
                            &url,
                            &cat,
                            (!name.is_empty()).then_some(name.as_str()),
                            c,
                        )
                        .map(drop)
                    })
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

    pub fn removed_dialog(&mut self, w: &mut Window, cx: &mut Context<Self>) {
        let Some(data) = &self.loaded else { return };
        let l = self.locale;
        let root = data.inventory.root.clone();
        let rows = data.config.removed_repositories.clone();
        if rows.is_empty() {
            self.banner = Some(l.text(Text::ArchiveEmpty).into());
            cx.notify();
            return;
        }
        let list_options: Vec<(String, String)> = rows
            .iter()
            .map(|r| {
                let key = r.removed_path.display().to_string();
                let cat = if r.category.is_empty() {
                    "/"
                } else {
                    r.category.as_str()
                };
                let status = if r.delete_pending {
                    format!(" [{}]", l.text(Text::Purge))
                } else {
                    String::new()
                };
                (key, format!("{} ({cat}){status}", r.name))
            })
            .collect();
        let first_id = list_options[0].0.clone();
        let ops = vec![
            ("restore".into(), l.text(Text::Restore).into()),
            ("open-archive".into(), l.text(Text::OpenFolder).into()),
            ("open-remote".into(), l.text(Text::Remote).into()),
            (
                "open-original".into(),
                l.text(Text::OpenOriginalFolder).into(),
            ),
            ("purge".into(), l.text(Text::Purge).into()),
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
                Field::list_choice(l.text(Text::Name), &first_id, list_options),
                Field::choice(l.text(Text::Manage), "restore", ops),
                Field::text(l.text(Text::RestoreCategoryOptional), "")
                    .suggest(categories)
                    .enabled_when(1, "restore"),
                Field::text(l.text(Text::NewFolderNameOptional), "").enabled_when(1, "restore"),
            ],
            Some(Rc::new(move |v| {
                preview
                    .iter()
                    .find(|r| r.removed_path.to_string_lossy() == v[0])
                    .map_or_else(String::new, |r| {
                        let custom = v[1] == "restore"
                            && (!v[2].trim().is_empty() || !v[3].trim().is_empty());
                        let dest_note = if custom {
                            let target_cat = if v[2].trim().is_empty() {
                                r.category.as_str()
                            } else {
                                v[2].trim()
                            };
                            let target_name = if v[3].trim().is_empty() {
                                r.name.as_str()
                            } else {
                                v[3].trim()
                            };
                            match management::target(&root, target_cat, target_name) {
                                Ok(p) => format!("\n→ {}", p.display()),
                                Err(e) => format!("\n{e}"),
                            }
                        } else {
                            String::new()
                        };
                        format!(
                            "{}\n{}{dest_note}",
                            r.original_path.display(),
                            if r.delete_pending {
                                l.text(Text::RestorePendingDelete)
                            } else if !r.removed_path.is_dir() {
                                l.text(Text::RestoreArchiveMissing)
                            } else if !custom && r.original_path.exists() {
                                l.text(Text::RestoreOriginalExists)
                            } else {
                                l.text(Text::RestoreOriginalAvailable)
                            }
                        )
                    })
            })),
            Rc::new(move |v, s, w, cx| {
                let r = rows
                    .iter()
                    .find(|r| r.removed_path.to_string_lossy() == v[0])
                    .context(l.text(Text::NoArchiveSelected))?
                    .clone();
                let p = v[0].clone();
                match v[1].as_str() {
                    "restore" => {
                        ensure!(
                            !r.delete_pending && r.removed_path.is_dir(),
                            "{}",
                            l.text(Text::CannotRestoreArchive)
                        );
                        let cat = v[2].trim().to_owned();
                        let name = v[3].trim().to_owned();
                        s.manage(w, cx, move |root, c| {
                            management::restore(
                                root,
                                &p,
                                (!cat.is_empty()).then_some(cat.as_str()),
                                (!name.is_empty()).then_some(name.as_str()),
                                c,
                            )
                            .map(drop)
                        })?;
                    }
                    "open-archive" => mygitpuller_core::platform::open_folder(&r.removed_path)?,
                    "open-remote" => {
                        let url = r
                            .remote_url
                            .and_then(|s| mygitpuller_core::redact::browser_url(&s, &aliases))
                            .context(l.text(Text::NoBrowserUrl))?;
                        cx.open_url(url.as_str());
                    }
                    "open-original" => {
                        let dir = if r.original_path.is_dir() {
                            r.original_path.as_path()
                        } else {
                            r.original_path
                                .parent()
                                .unwrap_or(r.original_path.as_path())
                        };
                        mygitpuller_core::platform::open_folder(dir)?;
                    }
                    _ => {
                        cx.defer_in(w, move |s, w, cx| {
                            let summary = format!("{}\n{p}", l.text(Text::PurgeWarningSummary));
                            s.form(
                                FormAction {
                                    title: l.text(Text::Purge),
                                    ok: l.text(Text::Purge),
                                    danger: true,
                                },
                                vec![],
                                Some(Rc::new(move |_| summary.clone())),
                                Rc::new(move |_, s, w, cx| {
                                    let p = p.clone();
                                    s.manage(w, cx, move |root, c| management::purge(root, &p, c))
                                }),
                                w,
                                cx,
                            )
                        });
                    }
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
            self.banner = Some(l.text(Text::NoReportsSaved).into());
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
                                        s.banner = Some(redact(&e.to_string()));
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
