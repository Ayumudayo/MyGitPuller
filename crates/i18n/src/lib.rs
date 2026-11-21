mod catalog;
mod diagnostic;
pub use catalog::Text;
pub use diagnostic::{Diagnostic, DiagnosticMessage};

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
        match s {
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
            .as_deref()
            .map_or(Self::En, Self::from_tag)
    }

    pub fn from_tag(tag: &str) -> Self {
        match tag.split(['-', '_', '.']).next() {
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

    pub fn messages(self) -> &'static Messages {
        match self {
            Self::Ko => &KO,
            Self::En => &EN,
        }
    }
}

pub struct Messages {
    pub library: &'static str,
    pub search_repositories: &'static str,
    pub cli_about: &'static str,
}

const KO: Messages = Messages {
    library: "저장소 라이브러리",
    search_repositories: "저장소 검색",
    cli_about: "Git 저장소 라이브러리를 스캔하고 동기화합니다.",
};

const EN: Messages = Messages {
    library: "Repository library",
    search_repositories: "Search repositories",
    cli_about: "Scan and synchronize a local library of Git repositories.",
};

#[cfg(test)]
mod tests {
    use super::Locale;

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
    fn repository_counts_follow_the_selected_language() {
        assert_eq!(Locale::Ko.count(0), "저장소 0개");
        assert_eq!(Locale::Ko.count(2), "저장소 2개");
        assert_eq!(Locale::En.count(1), "1 repository");
        assert_eq!(Locale::En.count(2), "2 repositories");
    }
}
