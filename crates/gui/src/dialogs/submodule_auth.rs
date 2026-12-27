use super::*;
use mygitpuller_core::submodule_auth::{
    ProbeStatus, SshAuthCheck, SubmoduleProbeReport, SubmoduleSshEntry,
};

struct SubmoduleAuthDialogView {
    owner: WeakEntity<AppStore>,
    root: PathBuf,
    report: SubmoduleProbeReport,
    locale: Locale,
    high_contrast: bool,
    ownership_confirmed: bool,
    checking_ssh: bool,
    ssh_checks: Option<Vec<SshAuthCheck>>,
    error: Option<String>,
}

impl SubmoduleAuthDialogView {
    fn public_entries(&self) -> Vec<SubmoduleSshEntry> {
        self.report
            .entries
            .iter()
            .filter(|e| e.status == ProbeStatus::Public)
            .cloned()
            .collect()
    }

    fn private_entries(&self) -> Vec<SubmoduleSshEntry> {
        self.report
            .entries
            .iter()
            .filter(|e| e.status != ProbeStatus::Public)
            .cloned()
            .collect()
    }
}

impl Render for SubmoduleAuthDialogView {
    fn render(&mut self, w: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let l = self.locale;
        let p = crate::theme::palette(cx.theme().is_dark(), self.high_contrast);
        let public_entries = self.public_entries();
        let private_entries = self.private_entries();
        let has_public = !public_entries.is_empty();
        let all_ssh_ok = self
            .ssh_checks
            .as_ref()
            .is_some_and(|checks| !checks.is_empty() && checks.iter().all(|c| c.ok));
        let any_ssh_failed = self
            .ssh_checks
            .as_ref()
            .is_some_and(|checks| checks.iter().any(|c| !c.ok));

        let mut body = div()
            .id("submodule-auth-scroll")
            .max_h((w.viewport_size().height - px(250.)).max(px(220.)))
            .overflow_y_scroll()
            .flex()
            .flex_col()
            .gap_3()
            .pr_1();

        body = body.child(
            div()
                .text_sm()
                .text_color(cx.theme().muted_foreground)
                .child(l.text(Text::SubmoduleAuthIntro)),
        );

        if has_public {
            let (badge_bg, badge_fg) = p.badges[1];
            let mut card = div()
                .rounded_md()
                .border_1()
                .border_color(rgb(p.row_border))
                .bg(rgb(p.row_even))
                .p_3()
                .flex()
                .flex_col()
                .gap_2()
                .child(
                    div()
                        .text_xs()
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(cx.theme().foreground)
                        .child(l.text(Text::SubmodulePublicHeading)),
                );
            for (i, entry) in public_entries.iter().enumerate() {
                card = card.child(
                    div()
                        .pt(if i > 0 { px(6.) } else { px(0.) })
                        .when(i > 0, |d| d.border_t_1().border_color(rgb(p.row_border)))
                        .flex()
                        .flex_col()
                        .gap(px(3.))
                        .child(
                            div()
                                .flex()
                                .items_center()
                                .justify_between()
                                .gap_2()
                                .child(
                                    div()
                                        .text_xs()
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .child(entry.rel_path.clone()),
                                )
                                .child(
                                    div()
                                        .px_2()
                                        .py(px(1.))
                                        .rounded_sm()
                                        .bg(rgb(badge_bg))
                                        .text_color(rgb(badge_fg))
                                        .text_xs()
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .child(if entry.already_https {
                                            l.text(Text::SubmoduleAlreadyHttpsBadge)
                                        } else {
                                            l.text(Text::SubmodulePublicBadge)
                                        }),
                                ),
                        )
                        .child(
                            div()
                                .font_family(MONO_FONT)
                                .text_xs()
                                .text_color(cx.theme().muted_foreground)
                                .child(format!("{} → {}", entry.ssh_url, entry.https_url)),
                        ),
                );
            }
            body = body.child(card);
        }

        if !private_entries.is_empty() {
            let mut card = div()
                .rounded_md()
                .border_1()
                .border_color(rgb(p.row_border))
                .bg(rgb(p.row_even))
                .p_3()
                .flex()
                .flex_col()
                .gap_2()
                .child(
                    div()
                        .text_xs()
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(cx.theme().foreground)
                        .child(l.text(Text::SubmodulePrivateHeading)),
                );
            for (i, entry) in private_entries.iter().enumerate() {
                let (badge_bg, badge_fg, badge_label, detail) = match &entry.status {
                    ProbeStatus::PrivateOrInaccessible(msg) => (
                        p.badges[3].0,
                        p.badges[3].1,
                        l.text(Text::SubmodulePrivateBadge),
                        msg.as_str(),
                    ),
                    ProbeStatus::NetworkError(msg) => (
                        p.badges[2].0,
                        p.badges[2].1,
                        l.text(Text::SubmoduleNetworkBadge),
                        msg.as_str(),
                    ),
                    ProbeStatus::Public => (
                        p.badges[1].0,
                        p.badges[1].1,
                        l.text(Text::SubmodulePublicBadge),
                        "",
                    ),
                };
                let mut item = div()
                    .pt(if i > 0 { px(6.) } else { px(0.) })
                    .when(i > 0, |d| d.border_t_1().border_color(rgb(p.row_border)))
                    .flex()
                    .flex_col()
                    .gap(px(3.))
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .justify_between()
                            .gap_2()
                            .child(
                                div()
                                    .text_xs()
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .child(entry.rel_path.clone()),
                            )
                            .child(
                                div()
                                    .px_2()
                                    .py(px(1.))
                                    .rounded_sm()
                                    .bg(rgb(badge_bg))
                                    .text_color(rgb(badge_fg))
                                    .text_xs()
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .child(badge_label),
                            ),
                    )
                    .child(
                        div()
                            .font_family(MONO_FONT)
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(entry.ssh_url.clone()),
                    );
                if !detail.is_empty() {
                    item = item.child(
                        div()
                            .font_family(MONO_FONT)
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(detail.lines().next().unwrap_or(detail).to_owned()),
                    );
                }
                card = card.child(item);
            }
            body = body.child(card);
        }

        // Explicit ownership confirmation gate before touching SSH keys or private credentials.
        body = body.child(
            div()
                .p_3()
                .rounded_md()
                .border_1()
                .border_color(rgb(p.row_border))
                .bg(cx.theme().secondary)
                .child(
                    Checkbox::new("submodule-ownership-confirm")
                        .label(l.text(Text::SubmoduleOwnershipConfirm))
                        .accessibility_label(l.text(Text::SubmoduleOwnershipConfirm))
                        .checked(self.ownership_confirmed)
                        .disabled(self.checking_ssh)
                        .on_click(cx.listener(|view, next, _, cx| {
                            view.ownership_confirmed = *next;
                            if !view.ownership_confirmed {
                                view.ssh_checks = None;
                            }
                            cx.notify();
                        })),
                ),
        );

        if self.checking_ssh {
            body = body.child(
                div()
                    .flex()
                    .items_center()
                    .gap_2()
                    .text_xs()
                    .text_color(cx.theme().muted_foreground)
                    .child(Spinner::new().xsmall())
                    .child(l.text(Text::SubmoduleCheckingSsh)),
            );
        } else if let Some(checks) = &self.ssh_checks {
            let mut box_div = div()
                .p_3()
                .rounded_md()
                .border_1()
                .border_color(if all_ssh_ok {
                    rgb(p.badges[1].1)
                } else {
                    rgb(p.badges[3].1)
                })
                .flex()
                .flex_col()
                .gap_2();
            for check in checks {
                let (bg, fg, title) = if check.ok {
                    (p.badges[1].0, p.badges[1].1, l.text(Text::SubmoduleSshOk))
                } else {
                    (
                        p.badges[3].0,
                        p.badges[3].1,
                        l.text(Text::SubmoduleSshFailed),
                    )
                };
                let mut row = div().flex().flex_col().gap(px(2.)).child(
                    div()
                        .flex()
                        .items_center()
                        .justify_between()
                        .gap_2()
                        .child(
                            div()
                                .font_family(MONO_FONT)
                                .text_xs()
                                .child(check.ssh_url.clone()),
                        )
                        .child(
                            div()
                                .px_2()
                                .py(px(1.))
                                .rounded_sm()
                                .bg(rgb(bg))
                                .text_color(rgb(fg))
                                .text_xs()
                                .font_weight(FontWeight::SEMIBOLD)
                                .child(title),
                        ),
                );
                if !check.detail.is_empty() {
                    row = row.child(
                        div()
                            .font_family(MONO_FONT)
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(
                                check
                                    .detail
                                    .lines()
                                    .next()
                                    .unwrap_or(&check.detail)
                                    .to_owned(),
                            ),
                    );
                }
                if !check.ok
                    && let Some(host) = &check.host
                {
                    row = row.child(
                        div()
                            .font_family(MONO_FONT)
                            .text_xs()
                            .text_color(cx.theme().foreground)
                            .child(format!("ssh -T {host}")),
                    );
                }
                box_div = box_div.child(row);
            }
            if any_ssh_failed {
                let repo_path = self.report.repo_path.clone();
                box_div = box_div
                    .child(
                        div()
                            .text_xs()
                            .text_color(cx.theme().muted_foreground)
                            .child(l.text(Text::SubmoduleSshTerminalHint)),
                    )
                    .child(
                        div().flex().justify_end().child(
                            Button::new("submodule-open-ssh-terminal")
                                .icon(IconName::Terminal)
                                .label(l.text(Text::SubmoduleOpenTerminalSsh))
                                .on_click(cx.listener(move |view, _, _, cx| {
                                    let kind = view
                                        .owner
                                        .read_with(cx, |s, _| {
                                            s.settings
                                                .default_terminal
                                                .as_deref()
                                                .filter(|t| !t.is_empty() && *t != "ask")
                                                .unwrap_or("PowerShell")
                                                .to_owned()
                                        })
                                        .unwrap_or_else(|_| "PowerShell".into());
                                    if let Err(e) = open_terminal(&repo_path, &kind) {
                                        view.error = Some(redact(&e.to_string()));
                                        cx.notify();
                                    }
                                })),
                        ),
                    );
            }
            body = body.child(box_div);
        }

        if let Some(err) = &self.error {
            body = body.child(
                div()
                    .p_2()
                    .rounded_md()
                    .border_1()
                    .border_color(cx.theme().danger)
                    .text_color(cx.theme().danger)
                    .text_xs()
                    .child(SelectableText::new("submodule-auth-err", err.clone())),
            );
        }

        let mut footer = div()
            .flex()
            .flex_wrap()
            .justify_end()
            .gap_2()
            .pt_2()
            .border_t_1()
            .border_color(cx.theme().border)
            .child(
                Button::new("submodule-auth-close")
                    .label(l.text(Text::Close))
                    .on_click(|_, w, cx| w.close_dialog(cx)),
            );

        if has_public {
            let repo_path = self.report.repo_path.clone();
            let pub_only = public_entries.clone();
            footer = footer.child(
                Button::new("submodule-switch-public-only")
                    .label(l.text(Text::SubmoduleSwitchPublicOnly))
                    .disabled(self.checking_ssh)
                    .on_click(cx.listener(move |view, _, w, cx| {
                        w.close_dialog(cx);
                        let _ = view.owner.update(cx, |s, cx| {
                            s.apply_submodules_https(
                                repo_path.clone(),
                                pub_only.clone(),
                                false,
                                w,
                                cx,
                            );
                        });
                    })),
            );
        }

        {
            let repo_path = self.report.repo_path.clone();
            let all_entries = self.report.entries.clone();
            footer = footer.child(
                Button::new("submodule-switch-https-cred")
                    .label(l.text(Text::SubmoduleSwitchHttpsCredentials))
                    .disabled(!self.ownership_confirmed || self.checking_ssh)
                    .on_click(cx.listener(move |view, _, w, cx| {
                        w.close_dialog(cx);
                        let _ = view.owner.update(cx, |s, cx| {
                            s.apply_submodules_https(
                                repo_path.clone(),
                                all_entries.clone(),
                                true,
                                w,
                                cx,
                            );
                        });
                    })),
            );
        }

        if all_ssh_ok {
            let repo_path = self.report.repo_path.clone();
            let pub_only = public_entries.clone();
            footer = footer.child(
                Button::new("submodule-sync-after-ssh")
                    .primary()
                    .icon(IconName::Play)
                    .label(l.text(Text::SubmoduleSyncNow))
                    .on_click(cx.listener(move |view, _, w, cx| {
                        w.close_dialog(cx);
                        let _ = view.owner.update(cx, |s, cx| {
                            if !pub_only.is_empty() {
                                s.apply_submodules_https(
                                    repo_path.clone(),
                                    pub_only.clone(),
                                    true,
                                    w,
                                    cx,
                                );
                            } else {
                                let mut sel = Selection::default();
                                sel.repositories.insert(repo_path.display().to_string());
                                if let Err(e) = s.sync(sel, false, false, w, cx) {
                                    s.banner = Some(redact(&e.to_string()));
                                    s.banner_is_error = true;
                                }
                            }
                        });
                    })),
            );
        } else {
            let root = self.root.clone();
            let repo_path = self.report.repo_path.clone();
            let priv_list = private_entries.clone();
            footer = footer.child(
                Button::new("submodule-verify-ssh")
                    .primary()
                    .label(l.text(Text::SubmoduleVerifySsh))
                    .disabled(
                        !self.ownership_confirmed || self.checking_ssh || priv_list.is_empty(),
                    )
                    .on_click(cx.listener(move |view, _, w, cx| {
                        if !view.ownership_confirmed || view.checking_ssh {
                            return;
                        }
                        view.checking_ssh = true;
                        view.error = None;
                        cx.notify();
                        let root = root.clone();
                        let repo_path = repo_path.clone();
                        let entries = priv_list.clone();
                        let dialog = cx.weak_entity();
                        let task = cx.background_spawn(async move {
                            let cancel = Cancellation::new()?;
                            mygitpuller_core::submodule_auth::probe_ssh_auth(
                                &root, &repo_path, &entries, &cancel,
                            )
                        });
                        cx.spawn_in(w, async move |_, cx| {
                            let res = task.await;
                            let _ = dialog.update(cx, |v, cx| {
                                v.checking_ssh = false;
                                match res {
                                    Ok(checks) => v.ssh_checks = Some(checks),
                                    Err(e) => v.error = Some(redact(&format!("{e:#}"))),
                                }
                                cx.notify();
                            });
                        })
                        .detach();
                    })),
            );
        }

        div().flex().flex_col().gap_3().child(body).child(footer)
    }
}

impl AppStore {
    pub(crate) fn submodule_auth_dialog(
        &mut self,
        report: SubmoduleProbeReport,
        w: &mut Window,
        cx: &mut Context<Self>,
    ) {
        if w.has_active_dialog(cx) {
            return;
        }
        let Some(root) = self.root.clone() else {
            return;
        };
        let owner = cx.weak_entity();
        let locale = self.locale;
        let high_contrast = crate::theme::high_contrast(self.settings.theme.as_deref());
        let title = locale.text(Text::SubmoduleAuthTitle).to_owned();
        let content = cx.new(|_| SubmoduleAuthDialogView {
            owner,
            root,
            report,
            locale,
            high_contrast,
            ownership_confirmed: false,
            checking_ssh: false,
            ssh_checks: None,
            error: None,
        });
        w.open_dialog(cx, move |d, w, _| {
            let width = (w.viewport_size().width - px(64.))
                .min(px(640.))
                .max(px(520.));
            d.title(title.clone()).width(width).child(content.clone())
        });
    }
}
