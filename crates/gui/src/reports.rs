use anyhow::{Context, Result};
use chrono::{DateTime, NaiveDateTime, Utc};
use mygitpuller_core::{
    config, path,
    redact::redact,
    report,
    sync::{Diagnostic, RepoResult},
};
use serde_json::json;
use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
};

#[derive(Clone, Debug, Default)]
pub struct ReportSummary {
    pub path: PathBuf,
    pub label: String,
    pub commits: Option<usize>,
    pub issues: Option<usize>,
    pub started_at: Option<DateTime<Utc>>,
    pub completed_at: Option<DateTime<Utc>>,
}

fn stamp_label_from_path(source: &Path) -> String {
    let stem = source
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or_default();
    if let Some(stamp) = stem.strip_prefix("git_update_report-") {
        if let Ok(dt) = DateTime::parse_from_rfc3339(stamp) {
            return dt
                .with_timezone(&chrono::Local)
                .format("%Y-%m-%d %H:%M")
                .to_string();
        }
        // Compact UTC timestamp written by report::write: YYYYMMDDTHHMMSSffffffZ
        if stamp.len() >= 15
            && stamp.as_bytes().get(8) == Some(&b'T')
            && let Ok(naive) = NaiveDateTime::parse_from_str(&stamp[..15], "%Y%m%dT%H%M%S")
        {
            let utc = DateTime::<Utc>::from_naive_utc_and_offset(naive, Utc);
            return utc
                .with_timezone(&chrono::Local)
                .format("%Y-%m-%d %H:%M")
                .to_string();
        }
        return stamp.to_owned();
    }
    stem.to_owned()
}

/// Reads up to `limit` recent reports (preferring each report's sibling `.json`)
/// without running on the UI thread. Reports without readable JSON fall back to
/// a timestamp-only summary.
pub fn summarize_recent(paths: &[PathBuf], limit: usize) -> Vec<ReportSummary> {
    let mut out = Vec::with_capacity(paths.len().min(limit));
    for source in paths.iter().take(limit) {
        let json_path = if source.extension().is_some_and(|e| e == "json") {
            Ok(source.clone())
        } else {
            sibling(source, "json")
        };
        let parsed = json_path
            .ok()
            .and_then(|p| config::read_json::<report::Report>(&p).ok().flatten());
        if let Some(r) = parsed {
            let commits = r.results.iter().map(RepoResult::new_commits_count).sum();
            let issues = r
                .results
                .iter()
                .filter(|x| {
                    x.error.is_some()
                        || x.kept.is_some()
                        || !matches!(
                            x.diagnostic,
                            Diagnostic::Clean | Diagnostic::Updated | Diagnostic::StaleLockRemoved
                        )
                })
                .count();
            let started_at = r.results.iter().map(|x| x.started_at).min();
            let completed_at = r.results.iter().map(|x| x.completed_at).max();
            let label = completed_at
                .map(|t| {
                    t.with_timezone(&chrono::Local)
                        .format("%Y-%m-%d %H:%M")
                        .to_string()
                })
                .unwrap_or_else(|| stamp_label_from_path(source));
            out.push(ReportSummary {
                path: source.clone(),
                label,
                commits: Some(commits),
                issues: Some(issues),
                started_at,
                completed_at,
            });
        } else {
            out.push(ReportSummary {
                path: source.clone(),
                label: stamp_label_from_path(source),
                commits: None,
                issues: None,
                started_at: None,
                completed_at: None,
            });
        }
    }
    out
}

pub fn history(root: &Path) -> Result<Vec<PathBuf>> {
    let mut records: BTreeMap<String, PathBuf> = BTreeMap::new();
    let mut latest = None;
    for entry in fs::read_dir(root)? {
        let entry = entry?;
        if !entry.file_type()?.is_file() {
            continue;
        }
        let file = entry.path();
        let Some(ext @ ("md" | "json")) = file.extension().and_then(|s| s.to_str()) else {
            continue;
        };
        let stem = file
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or_default();
        if stem == "git_update_report" {
            if latest.is_none() || ext == "md" {
                latest = Some(file)
            }
        } else if let Some(stamp) = stem.strip_prefix("git_update_report-")
            && !stamp.is_empty()
            && stamp
                .chars()
                .all(|c| c.is_ascii_digit() || "-_TZ.".contains(c))
            && (ext == "md" || !records.contains_key(stamp))
        {
            records.insert(stamp.into(), file);
        }
    }
    if records.is_empty() {
        return Ok(latest.into_iter().collect());
    }
    Ok(records.into_values().rev().collect())
}
fn sibling(source: &Path, ext: &str) -> Result<PathBuf> {
    let root = source.parent().context("Missing library root")?;
    let base = Path::new(source.file_name().context("Missing report name")?);
    path::below(root, &base.with_extension(ext))
}
pub fn preview(source: &Path) -> Result<String> {
    if source.extension().is_some_and(|s| s == "json") {
        let r = config::read_json::<report::Report>(source)?.context("Report is missing")?;
        Ok(report::markdown(&r))
    } else {
        Ok(redact(
            fs::read_to_string(source)?.trim_start_matches('\u{feff}'),
        ))
    }
}
fn legacy_workers(markdown: &str) -> Vec<[String; 5]> {
    let mut workers = Vec::new();
    let mut section = false;
    for line in markdown.lines() {
        if line.starts_with("## ") {
            section = line == "## Worker Execution Details";
            continue;
        }
        if !section {
            continue;
        }
        if let Some(name) = line.strip_prefix("#### ") {
            workers.push([
                name.to_owned(),
                String::new(),
                String::new(),
                String::new(),
                String::new(),
            ]);
        }
        if let Some(worker) = workers.last_mut() {
            for (index, label) in [
                "- Repository Path: ",
                "- Started At: ",
                "- Completed At: ",
                "- Total Elapsed: ",
            ]
            .iter()
            .enumerate()
            {
                if let Some(val) = line.strip_prefix(label) {
                    worker[index + 1] = val.trim_matches('\x60').to_owned();
                }
            }
        }
    }
    workers
}
pub fn export(source: &Path, csv: bool) -> Result<PathBuf> {
    let target = sibling(source, if csv { "csv" } else { "export.json" })?;
    let structured: Option<report::Report> = config::read_json(&sibling(source, "json")?)?;
    if let Some(r) = structured {
        if csv {
            config::atomic(&target, redact(&report::csv(&r)).as_bytes())?;
        } else {
            config::save_json(&target, &report::json_report(&r)?)?;
        }
    } else {
        let markdown = preview(source)?;
        let rows = legacy_workers(&markdown);
        if csv {
            let mut out = "Repository,Path,StartedAt,CompletedAt,Elapsed\r\n".to_owned();
            for row in rows {
                let fields = row.map(|s| {
                    let prefix = if s.starts_with(['=', '+', '-', '@', '\t', '\r']) {
                        "'"
                    } else {
                        ""
                    };
                    format!("\"{prefix}{}\"", s.replace('"', "\"\""))
                });
                out.push_str(&fields.join(","));
                out.push_str("\r\n");
            }
            config::atomic(&target, out.as_bytes())?;
        } else {
            let workers:Vec<_>=rows.into_iter().map(|[name,path,started,completed,elapsed]|json!({"name":name,"path":path,"startedAt":started,"completedAt":completed,"elapsed":elapsed})).collect();
            config::save_json(
                &target,
                &json!({"sourceFormat":"markdown","workers":workers,"markdown":markdown}),
            )?;
        }
    }
    Ok(target)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn imports_legacy_worker_rows_with_their_displayed_timestamps() {
        let md = "## Worker Execution Details\n### Worker 2\n#### abc\n- Repository Path: \x60A B\x60\n- Completed At: 10:30\n## git logs\n#### neither a path nor a worker\n";
        assert_eq!(
            super::legacy_workers(md),
            vec![["abc", "A B", "", "10:30", ""].map(str::to_owned)]
        );
    }

    #[test]
    fn summarize_recent_reads_json_and_falls_back_for_md_only() {
        let dir = tempfile::tempdir().unwrap();
        let md_with_json = dir
            .path()
            .join("git_update_report-20261228T101500123456Z.md");
        let json_path = dir
            .path()
            .join("git_update_report-20261228T101500123456Z.json");
        let md_only = dir
            .path()
            .join("git_update_report-20261227T090000000000Z.md");
        let extra = dir
            .path()
            .join("git_update_report-20261226T080000000000Z.md");

        let r1 = RepoResult {
            diagnostic: Diagnostic::Updated,
            commits: vec!["aaa one".into(), "bbb two".into()],
            ..RepoResult::default()
        };
        let r2 = RepoResult {
            diagnostic: Diagnostic::NetworkTimeout,
            error: Some("timed out".into()),
            ..RepoResult::default()
        };
        let r3 = RepoResult {
            diagnostic: Diagnostic::StaleLockRemoved,
            ..RepoResult::default()
        };
        let rep = report::Report {
            results: vec![r1, r2, r3],
            total: 3,
            ..report::Report::default()
        };
        fs::write(&md_with_json, "# report").unwrap();
        config::save_json(&json_path, &rep).unwrap();
        fs::write(&md_only, "# legacy").unwrap();
        fs::write(&extra, "# older").unwrap();

        let summaries = summarize_recent(&[md_with_json, md_only, extra], 2);
        assert_eq!(summaries.len(), 2);
        assert_eq!(summaries[0].commits, Some(2));
        assert_eq!(summaries[0].issues, Some(1));
        assert_eq!(summaries[1].commits, None);
        assert_eq!(summaries[1].issues, None);
        assert!(!summaries[1].label.is_empty());
    }
}
