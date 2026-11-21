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
    cli_about: "MyGitPuller Rust 미리보기. 동기화는 기존 C# CLI를 사용하세요.",
};

const EN: Messages = Messages {
    library: "Repository library",
    search_repositories: "Search repositories",
    cli_about: "MyGitPuller Rust preview. Use the existing C# CLI to sync repositories.",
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
}
