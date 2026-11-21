use regex::Regex;
use std::sync::LazyLock;

static FILTERS: LazyLock<Vec<(Regex, &str)>> = LazyLock::new(|| {
    [
    (r"(?i)([a-z][a-z0-9+.-]*://)[^\s/@]+@", "$1[REDACTED]@"),
    (r#"(?i)((?:^|[\s?&])(?:access[_-]?token|oauth[_-]?token|refresh[_-]?token|id[_-]?token|token|api[_-]?key|password|client[_-]?secret|secret|credential|signature|x-amz-signature)=)[^\s&"']+"#, "$1[REDACTED]"),
    (r"(?im)((?:proxy-)?authorization\s*[:=]\s*)[^\r\n]+","$1[REDACTED]"),
    (r"(?i)\b(?:gh[pousr]_[a-z0-9]+|github_pat_[a-z0-9_]+|sk-[a-z0-9_-]{12,})\b","[REDACTED]"),
].into_iter().map(|(p,s)|(Regex::new(p).unwrap(),s)).collect()
});

pub fn redact(text: &str) -> String {
    FILTERS
        .iter()
        .fold(text.to_owned(), |s, (regex, replacement)| {
            regex.replace_all(&s, *replacement).into_owned()
        })
}

pub fn browser_url(
    raw: &str,
    aliases: &std::collections::BTreeMap<String, String>,
) -> Option<url::Url> {
    let mut url = if let Ok(u) = url::Url::parse(raw) {
        u
    } else {
        let (host, path) = raw.split_once(':')?;
        if host.contains(['\\', '/']) || host.len() == 1 {
            return None;
        }
        let host = host.rsplit('@').next()?;
        url::Url::parse(&format!("ssh://{host}/{}", path.trim_start_matches('/'))).ok()?
    };
    if !matches!(url.scheme(), "https" | "http" | "ssh" | "git") {
        return None;
    }
    let host = url.host_str()?.to_owned();
    let mut base = if let Some(mapped) = aliases.get(&host) {
        url::Url::parse(mapped).ok()?
    } else if matches!(url.scheme(), "http" | "https") {
        url.clone()
    } else {
        url::Url::parse(&format!("https://{host}")).ok()?
    };
    if !matches!(base.scheme(), "https" | "http") || base.host().is_none() {
        return None;
    }
    base.set_username("").ok()?;
    base.set_password(None).ok()?;
    base.set_query(None);
    base.set_fragment(None);
    url.set_query(None);
    base.set_path(url.path().trim_end_matches(".git"));
    Some(base)
}
