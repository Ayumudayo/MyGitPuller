use regex::Regex;
use std::collections::BTreeMap;
use std::sync::LazyLock;

static FILTERS: LazyLock<Vec<(Regex, &str)>> = LazyLock::new(|| {
    [
        (r"(?i)([a-z][a-z0-9+.-]*://)[^\s/]+@", "$1[REDACTED]@"),
        (
            r#"(?i)((?:^|[\s?&"'])(?:access[_-]?token|oauth[_-]?token|refresh[_-]?token|id[_-]?token|token|api[_-]?key|password|client[_-]?secret|secret|credential|signature|x-amz-signature)=)[^\s&"']+"#,
            "$1[REDACTED]",
        ),
        (
            r"(?im)((?:proxy-)?authorization\s*[:=]\s*)[^\r\n]+",
            "$1[REDACTED]",
        ),
        (
            r"(?i)\b(?:gh[pousr]_[a-z0-9]+|github_pat_[a-z0-9_]+|glpat-[a-z0-9_-]+|gldt-[a-z0-9_-]+|glrt-[a-z0-9_-]+|sk-[a-z0-9_-]{12,})\b",
            "[REDACTED]",
        ),
        (r"(?i)\b(bearer)\s+[a-z0-9._~+/=-]{8,}", "$1 [REDACTED]"),
    ]
    .into_iter()
    .map(|(p, s)| (Regex::new(p).unwrap(), s))
    .collect()
});

pub fn redact(text: &str) -> String {
    FILTERS
        .iter()
        .fold(text.to_owned(), |s, (regex, replacement)| {
            regex.replace_all(&s, *replacement).into_owned()
        })
}

pub fn redact_json_value(v: &mut serde_json::Value) {
    match v {
        serde_json::Value::String(s) => *s = redact(s),
        serde_json::Value::Array(a) => a.iter_mut().for_each(redact_json_value),
        serde_json::Value::Object(o) => o.values_mut().for_each(redact_json_value),
        _ => (),
    }
}

fn resolve_http_url(
    raw: &str,
    aliases: &BTreeMap<String, String>,
    strip_dot_git: bool,
) -> Option<url::Url> {
    let mut url = if let Ok(u) = url::Url::parse(raw) {
        u
    } else {
        let (host, path) = raw.split_once(':')?;
        if host.contains(['\\', '/']) || host.len() == 1 || path.is_empty() {
            return None;
        }
        let host = host.rsplit('@').next()?;
        url::Url::parse(&format!("ssh://{host}/{}", path.trim_start_matches('/'))).ok()?
    };
    if !matches!(url.scheme(), "https" | "http" | "ssh" | "git") {
        return None;
    }
    let host = url.host_str()?.to_owned();
    let alias = aliases
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(&host))
        .map(|(_, v)| v.as_str());
    let mut base = if let Some(mapped) = alias {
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
    let raw_path = url.path();
    let repo_path = if strip_dot_git {
        raw_path
            .strip_suffix(".git")
            .or_else(|| raw_path.strip_suffix(".GIT"))
            .unwrap_or(raw_path)
    } else {
        raw_path
    };
    let joined = if alias.is_some() {
        let prefix = base.path().trim_end_matches('/');
        if prefix.is_empty() {
            format!("/{}", repo_path.trim_start_matches('/'))
        } else {
            format!("{prefix}/{}", repo_path.trim_start_matches('/'))
        }
    } else {
        repo_path.to_owned()
    };
    base.set_path(&joined);
    Some(base)
}

pub fn browser_url(raw: &str, aliases: &BTreeMap<String, String>) -> Option<url::Url> {
    resolve_http_url(raw, aliases, true)
}

pub fn https_fallback_url(raw: &str, aliases: &BTreeMap<String, String>) -> Option<url::Url> {
    resolve_http_url(raw, aliases, false)
}
