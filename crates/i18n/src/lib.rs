mod catalog;
mod diagnostic;
pub use catalog::Text;
pub use diagnostic::{Diagnostic, DiagnosticMessage, LockOutcome, SyncStep};

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub enum LocalePreference {
    #[default]
    Auto,
    Ko,
    En,
}
impl std::str::FromStr for LocalePreference {
    type Err = String;
    fn from_str(s: &str) -> Result<Self, String> {
        match s.trim().to_ascii_lowercase().as_str() {
            "auto" => Ok(Self::Auto),
            "ko" => Ok(Self::Ko),
            "en" => Ok(Self::En),
            _ => Err(format!("Unknown language {s} (auto, ko, en)")),
        }
    }
}
impl LocalePreference {
    pub fn resolve(self) -> Locale {
        match self {
            Self::Auto => Locale::system(),
            Self::En => Locale::En,
            Self::Ko => Locale::Ko,
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum Locale {
    Ko,
    En,
}

impl Locale {
    pub fn system() -> Self {
        sys_locale::get_locale()
            .or_else(|| std::env::var("LC_ALL").ok().filter(|s| !s.is_empty()))
            .or_else(|| std::env::var("LANG").ok().filter(|s| !s.is_empty()))
            .as_deref()
            .map_or(Self::En, Self::from_tag)
    }

    pub fn from_tag(tag: &str) -> Self {
        match tag.trim().split(['-', '_', '.']).next() {
            Some(language) if language.eq_ignore_ascii_case("ko") => Self::Ko,
            _ => Self::En,
        }
    }

    pub fn tag(self) -> &'static str {
        match self {
            Self::Ko => "ko",
            Self::En => "en",
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{Diagnostic, Locale, LocalePreference, LockOutcome, SyncStep, Text};
    use std::str::FromStr;

    #[test]
    fn resolves_korean_tags_and_defaults_to_english() {
        for tag in ["ko", "ko-KR", "KO_KR.UTF-8"] {
            assert_eq!(Locale::from_tag(tag), Locale::Ko);
        }
        for tag in ["en-US", "ja-JP", "kok-IN", ""] {
            assert_eq!(Locale::from_tag(tag), Locale::En);
        }
    }

    #[test]
    fn locale_preference_from_str_is_case_insensitive() {
        assert_eq!(
            LocalePreference::from_str("AUTO"),
            Ok(LocalePreference::Auto)
        );
        assert_eq!(LocalePreference::from_str(" Ko "), Ok(LocalePreference::Ko));
        assert_eq!(LocalePreference::from_str("EN"), Ok(LocalePreference::En));
        assert!(LocalePreference::from_str("fr").is_err());
    }

    #[test]
    fn repository_counts_and_found_messages_follow_selected_language() {
        assert_eq!(Locale::Ko.count(0), "저장소 0개");
        assert_eq!(Locale::Ko.count(2), "저장소 2개");
        assert_eq!(Locale::En.count(1), "1 repository");
        assert_eq!(Locale::En.count(2), "2 repositories");
        assert_eq!(Locale::En.found_repositories(1), "Found 1 repository.");
        assert_eq!(Locale::En.found_repositories(3), "Found 3 repositories.");
        assert_eq!(Locale::Ko.found_repositories(1), "저장소 1개를 찾았습니다.");
        assert_eq!(Locale::En.more_commits(2), "  +2 more commits");
        assert_eq!(Locale::Ko.more_commits(2), "  외 2개 커밋");
    }

    #[test]
    fn diagnostics_and_lock_outcomes_are_localized_without_raw_tab_drift() {
        let updated_ko = Locale::Ko.diagnostic(Diagnostic::Updated);
        assert!(updated_ko.action.contains(Locale::Ko.text(Text::Log)));
        let lock_en = Locale::En.diagnostic(Diagnostic::StaleLockRemoved);
        assert!(lock_en.action.contains(Locale::En.text(Text::Timeline)));
        for outcome in [
            LockOutcome::Candidate,
            LockOutcome::Removed,
            LockOutcome::RetainedActiveOwner,
            LockOutcome::RetainedAgeGated,
            LockOutcome::RetainedUnknownOwner,
            LockOutcome::IncompleteScan,
        ] {
            assert!(!Locale::Ko.lock_outcome(outcome).is_empty());
            assert!(!Locale::En.lock_outcome(outcome).is_empty());
        }
    }

    #[test]
    fn progress_relative_age_and_last_run_texts_are_localized() {
        assert_eq!(Locale::Ko.discovering(12), "저장소 찾는 중… 12개 발견");
        assert_eq!(Locale::En.discovering(1), "Finding repositories… 1 found");
        assert_eq!(Locale::En.inspecting(3, 9), "Checking status 3/9");
        assert_eq!(Locale::Ko.syncing(2, 5), "동기화 중 2/5");
        assert_eq!(Locale::Ko.relative_age(30), "방금");
        assert_eq!(Locale::Ko.relative_age(-5), "방금");
        assert_eq!(Locale::Ko.relative_age(3 * 3_600), "3시간 전");
        assert_eq!(Locale::Ko.relative_age(21 * 86_400), "3주 전");
        assert_eq!(Locale::En.relative_age(400 * 86_400), "1y ago");
        assert_eq!(
            Locale::Ko.last_run("23:01", "요약", Some(72)),
            "마지막 실행 23:01 · 요약 · 1분 12초"
        );
        assert_eq!(
            Locale::En.last_run("3w ago", "Summary", None),
            "Last run 3w ago · Summary"
        );
    }

    #[test]
    fn sync_steps_active_workers_and_clear_status_labels_are_localized() {
        assert_eq!(Locale::Ko.text(Text::Updated), "갱신됨");
        assert_eq!(Locale::Ko.text(Text::Clean), "최신");
        assert_eq!(Locale::En.text(Text::Clean), "Up to date");
        assert_eq!(Locale::Ko.text(Text::NewCommitsCol), "새 커밋");
        assert_eq!(Locale::Ko.retry_selected(3), "선택 재시도 (3)");
        assert_eq!(Locale::En.retry_selected(2), "Retry selected (2)");
        for step in [
            SyncStep::Queued,
            SyncStep::LockCheck,
            SyncStep::Fetch,
            SyncStep::CommitLog,
            SyncStep::Worktree,
            SyncStep::Branches,
            SyncStep::Submodules,
        ] {
            assert!(!Locale::Ko.sync_step(step).is_empty());
            assert!(!Locale::En.sync_step(step).is_empty());
        }
        assert_eq!(
            Locale::Ko.active_workers(4, &["a (원격 가져오기)".into(), "b (서브모듈 갱신)".into()]),
            "동시 4개 · a (원격 가져오기), b (서브모듈 갱신) 외 2개"
        );
    }

    #[test]
    fn redesign_strings_handle_korean_and_english_plurals() {
        assert_eq!(Locale::Ko.sync_all_n(93), "전체 93개 동기화");
        assert_eq!(Locale::En.sync_all_n(93), "Sync all 93");
        assert_eq!(Locale::Ko.needs_attention_n(3), "확인 필요 3");
        assert_eq!(Locale::En.needs_attention_n(3), "Needs attention 3");
        assert_eq!(
            Locale::Ko.name_and_n_more("Accountant", 18),
            "Accountant 외 18개"
        );
        assert_eq!(
            Locale::En.name_and_n_more("Accountant", 18),
            "Accountant and 18 more"
        );
        assert_eq!(Locale::En.name_and_n_more("Solo", 0), "Solo");
        assert_eq!(Locale::Ko.done_of_total(30, 93), "93개 중 30개 완료");
        assert_eq!(Locale::En.done_of_total(30, 93), "30 of 93 done");
        assert_eq!(Locale::Ko.elapsed_label(96), "1분 36초 경과");
        assert_eq!(Locale::En.elapsed_label(96), "1m 36s elapsed");
        assert_eq!(Locale::Ko.format_duration(8), "8초");
        assert_eq!(Locale::En.format_duration(8), "8s");
        assert_eq!(Locale::Ko.step_elapsed_running(8), "8초째");
        assert_eq!(Locale::En.step_elapsed_running(8), "8s");
        assert_eq!(Locale::Ko.running_for(91), "시작한 지 1분 31초 지났습니다.");
        assert_eq!(Locale::En.running_for(91), "Running for 1m 31s.");
        assert_eq!(Locale::Ko.n_more_running(4), "외 4개 진행 중");
        assert_eq!(Locale::En.n_more_running(4), "4 more running");
        assert_eq!(
            Locale::En.received_n_new_commits(1),
            "Received 1 new commit"
        );
        assert_eq!(
            Locale::En.received_n_new_commits(12),
            "Received 12 new commits"
        );
        assert_eq!(
            Locale::Ko.received_n_new_commits(12),
            "새 커밋 12개를 받았습니다"
        );
        assert_eq!(Locale::Ko.git_commands_summary(3, 0), "3개, 모두 성공");
        assert_eq!(Locale::En.git_commands_summary(3, 0), "3, all succeeded");
        assert_eq!(Locale::Ko.git_commands_summary(4, 1), "4개, 실패 1개");
        assert_eq!(Locale::En.git_commands_summary(4, 1), "4, 1 failed");
        assert_eq!(Locale::En.modified_files_n(1), "1 modified file");
        assert_eq!(Locale::En.modified_files_n(3), "3 modified files");
        assert_eq!(Locale::En.ignored_files_n(1), "1 ignored file");
        assert_eq!(Locale::En.ignored_files_n(2), "2 ignored files");
        assert_eq!(Locale::En.untracked_files_n(1), "1 untracked file");
        assert_eq!(Locale::En.untracked_files_n(2), "2 untracked files");
        assert_eq!(Locale::En.unpushed_commits_n(1), "1 unpushed commit");
        assert_eq!(Locale::En.unpushed_commits_n(2), "2 unpushed commits");
        assert_eq!(
            Locale::En.repos_left_as_is(1),
            "1 repository was left as it is"
        );
        assert_eq!(
            Locale::En.repos_left_as_is(2),
            "2 repositories were left as they are"
        );
        assert_eq!(
            Locale::En.files_cannot_be_recovered(1),
            "Files in 1 repository cannot be recovered"
        );
        assert_eq!(
            Locale::En.files_cannot_be_recovered(3),
            "Files in 3 repositories cannot be recovered"
        );
        assert_eq!(
            Locale::Ko.files_cannot_be_recovered(1),
            "1개 저장소의 파일은 되돌릴 수 없습니다"
        );
        assert_eq!(Locale::Ko.text(Text::CancelAll), "전체 취소");
        assert_eq!(Locale::En.text(Text::CancelAll), "Cancel sync");
        assert_eq!(Locale::En.show_n_others(1), "Show 1 other");
        assert_eq!(Locale::En.show_n_others(3), "Show 3 others");
        assert_eq!(Locale::En.sync_these_n(1), "Sync this 1");
        assert_eq!(Locale::En.sync_these_n(16), "Sync these 16");
        assert_eq!(Locale::En.copy_urls_count(1), "Copy 1 remote URL");
        assert_eq!(Locale::En.copy_urls_count(3), "Copy 3 remote URLs");
        assert_eq!(
            Locale::En.last_sync_headline(1, 1),
            "1 repository received 1 new commit"
        );
        assert_eq!(
            Locale::En.last_sync_headline(2, 5),
            "2 repositories received 5 new commits"
        );
        assert_eq!(
            Locale::Ko.last_sync_headline(2, 5),
            "저장소 2개에서 새 커밋 5개를 받았습니다"
        );
        assert_eq!(Locale::En.last_sync_headline(0, 0), "No new commits");
        assert_eq!(
            Locale::En.last_sync_summary_sub(1, 10),
            "1 needs attention, 10 up to date"
        );
        assert_eq!(Locale::En.last_sync_summary_sub(0, 5), "5 up to date");
        assert_eq!(Locale::Ko.last_sync_summary_sub(2, 0), "확인 필요 2개");
        assert_eq!(Locale::En.report_summary_meta(Some(0), Some(1)), "1 issue");
        assert_eq!(
            Locale::En.report_summary_meta(Some(1), Some(2)),
            "1 commit, 2 issues"
        );
        assert_eq!(
            Locale::En.report_summary_meta(Some(0), Some(0)),
            "Up to date"
        );
        assert_eq!(
            Locale::Ko.report_summary_meta(Some(3), Some(0)),
            "새 커밋 3개"
        );
        assert_eq!(Locale::En.report_summary_meta(None, None), "");
        assert_eq!(
            Locale::En.multi_selection_remainder(2, 1),
            "2 up to date, 1 never synced"
        );
        assert_eq!(Locale::Ko.multi_selection_remainder(0, 3), "기록 없음 3개");
        assert_eq!(Locale::Ko.text(Text::CancelOperation), "작업 취소");
        assert_eq!(Locale::En.text(Text::CancelOperation), "Cancel");
        assert_eq!(Locale::Ko.text(Text::Canceling), "취소하는 중…");
        assert_eq!(Locale::En.text(Text::Canceling), "Canceling…");
        assert_eq!(
            Locale::Ko.managing_progress("영구 삭제하는 중", "BossMod", 1, 3, Some(420)),
            "영구 삭제하는 중 · BossMod (1/3 · 파일 420개)"
        );
        assert_eq!(
            Locale::En.managing_progress("Deleting permanently", "BossMod", 1, 1, Some(1)),
            "Deleting permanently · BossMod (1 file)"
        );
        assert_eq!(
            Locale::En.purged_notice(1),
            "Permanently deleted 1 archived item."
        );
        assert_eq!(
            Locale::Ko.purged_notice(2),
            "보관 항목 2개를 영구 삭제했습니다."
        );
        assert_eq!(
            Locale::Ko.archive_summary_headline(2, 3),
            "3개 중 2개를 복구할 수 있습니다"
        );
        assert_eq!(
            Locale::En.archive_multi_summary(2, 1, 0),
            "2 restorable, 1 skipped"
        );
        for step in [
            SyncStep::LockCheck,
            SyncStep::Fetch,
            SyncStep::CommitLog,
            SyncStep::Worktree,
            SyncStep::Branches,
            SyncStep::Submodules,
        ] {
            assert!(!Locale::Ko.sync_step_active(step).is_empty());
            assert!(!Locale::En.sync_step_active(step).is_empty());
        }
    }
}
