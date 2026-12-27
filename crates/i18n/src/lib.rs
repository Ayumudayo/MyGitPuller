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
}
