use crate::*;

impl AppStore {
    pub(crate) fn visible_retry(&self, cx: &App) -> BTreeSet<String> {
        self.table
            .read(cx)
            .delegate()
            .rows
            .iter()
            .filter(|r| r.has_result && r.status.retryable() && self.checked.contains(&r.repo.path))
            .map(|r| r.repo.path.display().to_string())
            .collect()
    }

    /// Synchronizable repositories the search and filters currently show.
    pub(crate) fn visible_sync(&self, cx: &App) -> BTreeSet<String> {
        self.table
            .read(cx)
            .delegate()
            .rows
            .iter()
            .filter(|r| !r.excluded && r.archive.is_none())
            .map(|r| r.repo.path.display().to_string())
            .collect()
    }

    /// Repositories the main sync button and F5 cover: the selected category's
    /// subtree or the whole library, regardless of the search text and filters.
    pub(crate) fn sync_scope_count(&self) -> usize {
        self.loaded.as_ref().map_or(0, |d| {
            d.inventory
                .repos
                .iter()
                .filter(|r| {
                    self.category
                        .as_ref()
                        .is_none_or(|c| category_contains(c, &r.category))
                })
                .count()
        })
    }

    pub(crate) fn act(&mut self, intent: Intent, w: &mut Window, cx: &mut Context<Self>) {
        if self.busy != BusyGate::Idle
            && !matches!(
                intent,
                Intent::Cancel
                    | Intent::Copy
                    | Intent::CopyPath
                    | Intent::CopyRemoteUrl
                    | Intent::ToggleSidebar
                    | Intent::Settings
                    | Intent::OpenLogs
                    | Intent::Folder
                    | Intent::Terminal
                    | Intent::TerminalPick
                    | Intent::Remote
                    | Intent::ArchiveOpenFolder
                    | Intent::ArchiveOpenRemote
                    | Intent::ArchiveOpenOriginal
            )
        {
            return;
        }
        let selected = self.selected_repo().cloned();
        match intent {
            Intent::Cancel => {
                if let Some(t) = &self.token {
                    t.cancel()
                }
            }
            Intent::ToggleSidebar => self.sidebar = !self.sidebar,
            Intent::Rescan => {
                if let Some(p) = self.root.clone() {
                    self.scan(p, w, cx)
                }
            }
            Intent::Root => self.root_dialog(w, cx),
            Intent::Sync
            | Intent::SyncSelection
            | Intent::SyncVisible
            | Intent::Single
            | Intent::RetrySingle
            | Intent::Retry
            | Intent::RetrySelection
            | Intent::Preview
            | Intent::PreviewSelection => {
                let mut sel = Selection::default();
                let mut retry_mode = false;
                match intent {
                    Intent::Single | Intent::RetrySingle => {
                        if let Some(p) = &self.selected
                            && !self.is_repo_excluded(p)
                        {
                            sel.repositories.insert(p.display().to_string());
                            retry_mode = intent == Intent::RetrySingle;
                        } else {
                            return;
                        }
                    }
                    Intent::SyncSelection | Intent::PreviewSelection => {
                        let repos: Vec<_> = self
                            .selected_repos()
                            .into_iter()
                            .filter(|r| !self.is_repo_excluded(&r.path))
                            .collect();
                        if repos.is_empty() {
                            return;
                        }
                        sel.repositories = repos
                            .into_iter()
                            .map(|r| r.path.display().to_string())
                            .collect();
                    }
                    Intent::SyncVisible => {
                        sel.repositories = self.visible_sync(cx);
                        if sel.repositories.is_empty() {
                            return;
                        }
                    }
                    Intent::RetrySelection => {
                        let ids: BTreeSet<String> = self
                            .selected_paths
                            .iter()
                            .map(|p| mygitpuller_core::path::identity(p))
                            .collect();
                        if let Some(data) = &self.loaded {
                            sel.repositories = data
                                .history
                                .iter()
                                .filter(|h| {
                                    ids.contains(&mygitpuller_core::path::identity(&h.repo.path))
                                        && h.diagnostic.retryable()
                                })
                                .map(|h| h.repo.path.display().to_string())
                                .collect();
                        }
                        if sel.repositories.is_empty() {
                            return;
                        }
                        retry_mode = true;
                    }
                    Intent::Retry => {
                        sel.repositories = self.visible_retry(cx);
                        if sel.repositories.is_empty() {
                            return;
                        }
                        retry_mode = true;
                    }
                    _ => sel.category = self.category.clone(),
                }
                let preview = matches!(intent, Intent::Preview | Intent::PreviewSelection);
                let force = self
                    .loaded
                    .as_ref()
                    .is_some_and(|d| d.config.default_options.sync_mode() == SyncMode::ForceMirror);
                if !preview && force && !self.settings.force_mirror_acknowledged {
                    self.confirm_force_mirror(sel, retry_mode, w, cx);
                    return;
                }
                if let Err(e) = self.sync(sel, preview, retry_mode, w, cx) {
                    self.show_error(&e);
                }
            }
            Intent::SelectVisible => {
                let paths: Vec<_> = self
                    .table
                    .read(cx)
                    .delegate()
                    .rows
                    .iter()
                    .filter(|r| r.has_result && r.status.retryable())
                    .map(|r| r.repo.path.clone())
                    .collect();
                let clear = !paths.is_empty() && paths.iter().all(|p| self.checked.contains(p));
                for p in paths {
                    if clear {
                        self.checked.remove(&p);
                    } else {
                        self.checked.insert(p);
                    }
                }
                self.refresh_rows(cx);
            }
            Intent::Folder => {
                if let Some(p) = selected.map(|r| r.path).or(self.root.clone()) {
                    self.open_folder(&p)
                }
            }
            Intent::Remote => {
                if let Some(url) = selected.and_then(|r| r.remote_url).and_then(|url| {
                    mygitpuller_core::redact::browser_url(
                        &url,
                        &self
                            .loaded
                            .as_ref()?
                            .config
                            .default_options
                            .ssh_host_mappings,
                    )
                }) {
                    cx.open_url(url.as_str())
                } else {
                    self.show_info(self.locale.text(Text::NoBrowserUrl))
                }
            }
            Intent::Terminal => {
                if let Some(r) = selected {
                    match self
                        .settings
                        .default_terminal
                        .as_deref()
                        .filter(|s| !s.is_empty() && *s != "ask")
                    {
                        Some(kind) => {
                            if let Err(e) = mygitpuller_core::platform::open_terminal(&r.path, kind)
                            {
                                self.show_error(&e);
                            }
                        }
                        None => self.terminal_dialog(r.path, w, cx),
                    }
                }
            }
            Intent::TerminalPick => {
                if let Some(r) = selected {
                    self.terminal_dialog(r.path, w, cx);
                }
            }
            Intent::Settings => self.settings_dialog(w, cx),
            Intent::Add | Intent::ManageCategory => self.edit_repo(intent, w, cx),
            Intent::Move => {
                if selected
                    .as_ref()
                    .is_some_and(|r| !self.is_repo_excluded(&r.path))
                {
                    self.edit_repo(Intent::Move, w, cx);
                }
            }
            Intent::MoveSelection => {
                let repos: Vec<_> = self
                    .selected_repos()
                    .into_iter()
                    .filter(|r| !self.is_repo_excluded(&r.path))
                    .collect();
                if repos.len() == 1 {
                    self.edit_repo(Intent::Move, w, cx);
                } else if !repos.is_empty() {
                    self.move_many_dialog(repos, w, cx);
                }
            }
            Intent::ExcludeSelection => {
                let paths: Vec<PathBuf> = self
                    .selected_repos()
                    .into_iter()
                    .filter(|r| !self.is_repo_excluded(&r.path))
                    .map(|r| r.path)
                    .collect();
                if !paths.is_empty() {
                    self.set_exclusions(paths, true, w, cx);
                }
            }
            Intent::IncludeSelection => {
                let paths: Vec<PathBuf> = self
                    .selected_repos()
                    .into_iter()
                    .filter(|r| self.is_repo_excluded(&r.path))
                    .map(|r| r.path)
                    .collect();
                if !paths.is_empty() {
                    self.set_exclusions(paths, false, w, cx);
                }
            }
            Intent::Remove => {
                if let Some(r) = selected
                    && !self.is_repo_excluded(&r.path)
                {
                    self.confirm_remove(r, w, cx)
                }
            }
            Intent::RemoveSelection => {
                let repos: Vec<_> = self
                    .selected_repos()
                    .into_iter()
                    .filter(|r| !self.is_repo_excluded(&r.path))
                    .collect();
                if !repos.is_empty() {
                    self.confirm_remove_many(repos, w, cx);
                }
            }
            Intent::Removed => self.show_archive(cx),
            Intent::ArchiveRestore
            | Intent::ArchiveRestoreElsewhere
            | Intent::ArchivePurge
            | Intent::ArchiveOpenFolder
            | Intent::ArchiveOpenRemote
            | Intent::ArchiveOpenOriginal => self.archive_act(intent, w, cx),
            Intent::Reports => self.reports_dialog(w, cx),
            Intent::OpenLogs => match mygitpuller_core::logging::log_dir() {
                Ok(dir) => {
                    if let Err(e) = std::fs::create_dir_all(&dir) {
                        tracing::error!(path = %dir.display(), error = %e, "failed to create logs directory");
                        self.show_error(&e);
                    } else {
                        self.open_folder(&dir);
                    }
                }
                Err(e) => {
                    tracing::error!(error = %e, "failed to resolve logs directory");
                    self.show_error(&e);
                }
            },
            Intent::Copy => cx.write_to_clipboard(ClipboardItem::new_string(self.detail())),
            Intent::CopyPath => {
                let text = self
                    .selected_repos()
                    .into_iter()
                    .map(|r| r.path.display().to_string())
                    .collect::<Vec<_>>()
                    .join("\n");
                if !text.is_empty() {
                    cx.write_to_clipboard(ClipboardItem::new_string(text));
                }
            }
            Intent::CopyRemoteUrl => {
                let text = self
                    .selected_repos()
                    .into_iter()
                    .filter_map(|r| r.remote_url)
                    .collect::<Vec<_>>()
                    .join("\n");
                if !text.is_empty() {
                    cx.write_to_clipboard(ClipboardItem::new_string(text));
                }
            }
            Intent::Locks => {
                if let Some(r) = selected {
                    self.lock_dialog(r, w, cx)
                }
            }
            Intent::SwitchSubmodulesHttps => {
                if let Some(r) = selected
                    && !self.is_repo_excluded(&r.path)
                {
                    let failed_submodule = self
                        .selected_result()
                        .is_some_and(|res| res.diagnostic == Diagnostic::SubmoduleFailure);
                    self.probe_submodules_https(r.path, failed_submodule, w, cx);
                }
            }
        }
        cx.notify()
    }

    pub(crate) fn open_folder(&mut self, p: &Path) {
        if let Err(e) = mygitpuller_core::platform::open_folder(p) {
            self.show_error(&e)
        }
    }

    pub(crate) fn detail(&self) -> String {
        let l = self.locale;
        let Some(repo) = self.selected_repo() else {
            return l.text(Text::SelectRepositoryPrompt).into();
        };
        let result = self.selected_result();
        match self.tab {
            0 => {
                let mut out = format!(
                    "{}\n{}  {}  →  {}\n{}",
                    repo.path.display(),
                    repo.branch.as_deref().unwrap_or("HEAD"),
                    repo.head.as_deref().unwrap_or("—"),
                    repo.upstream.as_deref().unwrap_or("—"),
                    repo.remote_url.as_deref().unwrap_or("—")
                );
                let changes = match repo.dirty {
                    Some(true) => l.text(Text::DirtyWorktree),
                    Some(false) => l.text(Text::CleanWorktree),
                    None => "—",
                };
                out.push_str(&format!(
                    "\n{changes} · ↑ {} / ↓ {}",
                    repo.ahead.map_or("—".into(), |n| n.to_string()),
                    repo.behind.map_or("—".into(), |n| n.to_string())
                ));
                if let Some(r) = result {
                    let msg = l.diagnostic(r.diagnostic);
                    out.push_str(&format!("\n\n[{}] {}", msg.title, msg.description));
                    if !msg.action.is_empty() {
                        out.push_str(&format!("\n{}", msg.action));
                    }
                    if let Some(err) = &r.error {
                        out.push_str(&format!("\n{err}"));
                    }
                    if !r.messages.is_empty() {
                        out.push('\n');
                        out.push_str(&r.messages.join("\n"));
                    }
                    if !r.lock_events.is_empty() {
                        out.push_str(&format!("\n\n{}", l.text(Text::LockEventsHeading)));
                        for ev in &r.lock_events {
                            let outcome = l.lock_outcome(ev.outcome);
                            if let Some(detail) = &ev.detail {
                                out.push_str(&format!(
                                    "\n- {outcome}: {} ({detail})",
                                    ev.path.display()
                                ));
                            } else {
                                out.push_str(&format!("\n- {outcome}: {}", ev.path.display()));
                            }
                        }
                    }
                    if r.error.is_some()
                        || matches!(
                            r.diagnostic,
                            Diagnostic::Warning | Diagnostic::StaleLockRemoved
                        )
                    {
                        if r.error.is_some() {
                            let policy = if r.diagnostic.retryable() {
                                l.text(Text::RetryAvailable)
                            } else {
                                l.text(Text::ResolveAndSyncOne)
                            };
                            out.push_str(&format!("\n{policy}"));
                        }
                        if let Some(op) =
                            r.operations.iter().rev().find(|op| op.outcome != "success")
                        {
                            out.push_str(&format!("\n{}\n{}", op.command, op.stderr));
                        }
                    }
                } else {
                    out.push_str(&format!("\n\n{}", l.text(Text::NotRun)));
                }
                out
            }
            1 => match result {
                None => l.text(Text::NoLogYet).into(),
                Some(r) => {
                    let mut parts = vec![];
                    if matches!(self.log_filter, LogFilter::All | LogFilter::Commits) {
                        parts.extend(r.commits.iter().cloned());
                    }
                    if self.log_filter == LogFilter::All {
                        parts.extend(r.messages.iter().cloned());
                    }
                    for op in &r.operations {
                        match self.log_filter {
                            LogFilter::All => {
                                let mut chunk = op.command.clone();
                                if !op.stdout.is_empty() {
                                    chunk.push_str(&format!("\n[stdout]\n{}", op.stdout));
                                }
                                if !op.stderr.is_empty() {
                                    chunk.push_str(&format!("\n[stderr]\n{}", op.stderr));
                                }
                                parts.push(chunk);
                            }
                            LogFilter::Stdout if !op.stdout.is_empty() => {
                                parts.push(format!("{}\n{}", op.command, op.stdout))
                            }
                            LogFilter::Stderr if !op.stderr.is_empty() => {
                                parts.push(format!("{}\n{}", op.command, op.stderr))
                            }
                            _ => (),
                        }
                    }
                    if parts.is_empty() {
                        l.text(Text::None).into()
                    } else {
                        parts.join("\n\n")
                    }
                }
            },
            _ => match result {
                None => l.text(Text::NoLogYet).into(),
                Some(r) if r.operations.is_empty() => l.text(Text::None).into(),
                Some(r) => {
                    let header = format!(
                        "{} | {} | {} | {} | {} | {} | {}",
                        l.text(Text::CategoryCol),
                        l.text(Text::ElapsedCol),
                        l.text(Text::ExitCol),
                        l.text(Text::TreeExitedCol),
                        l.text(Text::WorkingDirCol),
                        l.text(Text::CommandCol),
                        l.text(Text::LastSync),
                    );
                    let mut lines = vec![header];
                    for o in &r.operations {
                        lines.push(format!(
                            "{} | {:.0} ms | {} | {} | {} | {} | {}",
                            o.category,
                            o.elapsed_milliseconds,
                            o.exit_code,
                            if o.tree_exited {
                                l.text(Text::Yes)
                            } else {
                                l.text(Text::No)
                            },
                            o.working_directory.display(),
                            o.command,
                            o.started_at
                                .with_timezone(&chrono::Local)
                                .format("%H:%M:%S")
                        ));
                    }
                    lines.join("\n")
                }
            },
        }
    }
}
