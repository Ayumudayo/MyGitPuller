use anyhow::{Context, Result};
use mygitpuller_core::{config, path, redact::redact, report};
use serde_json::json;
use std::{
    collections::BTreeMap,
    fs,
    path::{Path, PathBuf},
};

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
        {
            if ext == "md" || !records.contains_key(stamp) {
                records.insert(stamp.into(), file);
            }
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
            // Redact text values before JSON escaping. This also covers imported reports.
            let mut value = serde_json::to_value(r)?;
            redact_values(&mut value);
            config::save_json(&target, &value)?;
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
fn redact_values(v: &mut serde_json::Value) {
    match v {
        serde_json::Value::String(s) => *s = redact(s),
        serde_json::Value::Array(a) => a.iter_mut().for_each(redact_values),
        serde_json::Value::Object(o) => o.values_mut().for_each(redact_values),
        _ => (),
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn imports_legacy_worker_rows_with_their_displayed_timestamps() {
        let md = "## Worker Execution Details\n### Worker 2\n#### abc\n- Repository Path: \x60A B\x60\n- Completed At: 10:30\n## git logs\n#### neither a path nor a worker\n";
        assert_eq!(
            super::legacy_workers(md),
            vec![["abc", "A B", "", "10:30", ""].map(str::to_owned)]
        );
    }
}
