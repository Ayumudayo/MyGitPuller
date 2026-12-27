use crate::{
    config::{atomic, save_json},
    path,
    redact::{redact, redact_json_value},
    sync::RepoResult,
};
use anyhow::Result;
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::{
    collections::{BTreeMap, BTreeSet},
    fmt::Write as _,
    fs,
    path::{Path, PathBuf},
};

#[derive(Clone, Copy, Debug, PartialEq, Eq, Default)]
pub enum Format {
    #[default]
    Markdown,
    Json,
    Both,
    None,
}
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Report {
    pub results: Vec<RepoResult>,
    pub warnings: Vec<String>,
    pub total: usize,
    pub was_canceled: bool,
    pub dry_run: bool,
    pub verbose: bool,
    pub latest: Option<PathBuf>,
}
fn fence(s: &str) -> String {
    "\x60".repeat(
        s.split(|c| c != '\x60')
            .map(str::len)
            .max()
            .unwrap_or(0)
            .max(2)
            + 1,
    )
}
fn cell(s: &str) -> String {
    s.replace('|', "\\|")
        .replace(['\r', '\n'], " ")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
}
fn inline(s: &str) -> String {
    let mark = "\x60".repeat(s.split(|c| c != '\x60').map(str::len).max().unwrap_or(0) + 1);
    if s.starts_with('\x60') || s.ends_with('\x60') {
        format!("{mark} {s} {mark}")
    } else {
        format!("{mark}{s}{mark}")
    }
}
pub fn markdown(r: &Report) -> String {
    let ok = r.results.iter().filter(|r| r.error.is_none()).count();
    let mut out = format!(
        "# MyGitPuller\n\n## Run Summary\n- Total Repositories: {}\n- Successful Repositories: {ok}\n- Failed Repositories: {}\n- Total New Commits: {}\n- Canceled: {}\n",
        r.total,
        r.results.len() - ok,
        r.results
            .iter()
            .map(RepoResult::new_commits_count)
            .sum::<usize>(),
        r.was_canceled
    );
    for w in &r.warnings {
        writeln!(out, "- Warning: {}", cell(w)).unwrap();
    }
    out.push_str("\n## Worker Execution Details\n");
    for x in &r.results {
        writeln!(out,"#### {}\n- Repository Path: {}\n- Started At: {}\n- Completed At: {}\n- Total Elapsed: {:.3}s\n",cell(&x.repo.name),inline(&x.repo.path.display().to_string()),x.started_at,x.completed_at,x.elapsed_ms as f64/1000.).unwrap();
    }
    for x in &r.results {
        writeln!(
            out,
            "\n## {} {}\n- New Commits: {}\n",
            if x.error.is_some() { "❌" } else { "✅" },
            cell(&x.repo.name),
            x.new_commits_count()
        )
        .unwrap();
        let log = x
            .messages
            .iter()
            .chain(x.error.iter())
            .chain(x.commits.iter())
            .cloned()
            .collect::<Vec<_>>()
            .join("\n");
        let f = fence(&log);
        writeln!(out, "{f}\n{log}\n{f}\n").unwrap();
        out.push_str("| Category | Working Directory | Command | Elapsed (ms) | Exit | Tree exited |\n|---|---|---|---:|---:|---|\n");
        for op in &x.operations {
            writeln!(
                out,
                "| {} | {} | {} | {:.1} | {} | {} |",
                op.category,
                cell(&op.working_directory.display().to_string()),
                inline(&cell(&op.command)),
                op.elapsed_milliseconds,
                op.exit_code,
                op.tree_exited
            )
            .unwrap();
        }
        if r.verbose {
            for op in &x.operations {
                for (stream, text) in [("stdout", &op.stdout), ("stderr", &op.stderr)] {
                    if !text.is_empty() {
                        let mark = fence(text);
                        writeln!(
                            out,
                            "\n{} · {stream}\n\n{mark}\n{text}\n{mark}",
                            inline(&op.command)
                        )
                        .unwrap();
                    }
                }
            }
        }
    }
    redact(&out)
}
pub fn history(root: &Path) -> Result<Vec<PathBuf>> {
    let mut paths = vec![];
    for entry in fs::read_dir(root)? {
        let e = entry?;
        let name = e.file_name();
        let s = name.to_string_lossy();
        if s.starts_with("git_update_report-") && s.ends_with(".md") && e.file_type()?.is_file() {
            paths.push(e.path())
        }
    }
    paths.sort_by(|a, b| b.cmp(a));
    Ok(paths)
}
pub fn json_report(report: &Report) -> Result<serde_json::Value> {
    let mut value = serde_json::to_value(report)?;
    if !report.verbose {
        for result in value["results"].as_array_mut().into_iter().flatten() {
            for op in result["operations"].as_array_mut().into_iter().flatten() {
                if let Some(fields) = op.as_object_mut() {
                    fields.remove("Stdout");
                    fields.remove("Stderr");
                }
            }
        }
    }
    redact_json_value(&mut value);
    Ok(value)
}

pub fn write(root: &Path, r: &mut Report, format: Format, keep: usize) -> Result<()> {
    if r.results.is_empty() || format == Format::None {
        return Ok(());
    }
    let base = format!(
        "git_update_report-{}",
        chrono::Utc::now().format("%Y%m%dT%H%M%S%fZ")
    );
    if matches!(format, Format::Markdown | Format::Both) {
        let data = markdown(r);
        atomic(&root.join(format!("{base}.md")), data.as_bytes())?;
        let latest = root.join("git_update_report.md");
        atomic(&latest, data.as_bytes())?;
        r.latest = Some(latest);
    }
    if matches!(format, Format::Json | Format::Both) {
        let latest = root.join("git_update_report.json");
        let value = json_report(r)?;
        save_json(&root.join(format!("{base}.json")), &value)?;
        save_json(&latest, &value)?;
        if r.latest.is_none() {
            r.latest = Some(latest)
        }
    }
    if keep > 0 {
        for ext in ["md", "json"] {
            let mut files = vec![];
            for entry in fs::read_dir(root)? {
                let entry = entry?;
                let name = entry.file_name();
                let s = name.to_string_lossy();
                let Some(stamp) = s
                    .strip_prefix("git_update_report-")
                    .and_then(|s| s.strip_suffix(&format!(".{ext}")))
                else {
                    continue;
                };
                if stamp
                    .chars()
                    .all(|c| c.is_ascii_digit() || "TZ-_.".contains(c))
                    && entry.file_type()?.is_file()
                {
                    files.push(entry.path())
                }
            }
            files.sort_by(|a, b| b.cmp(a));
            for p in files.into_iter().skip(keep) {
                fs::remove_file(p)?;
            }
        }
    }
    Ok(())
}
pub fn telemetry(report: &Report) -> Result<()> {
    let trace = std::env::var_os("MYGITPULLER_COMMAND_TRACE_PATH").filter(|v| !v.is_empty());
    let summary = std::env::var_os("MYGITPULLER_COMMAND_SUMMARY_PATH").filter(|v| !v.is_empty());
    if trace.is_none() && summary.is_none() {
        return Ok(());
    }
    let ops = report
        .results
        .iter()
        .flat_map(|r| &r.operations)
        .collect::<Vec<_>>();
    if let Some(p) = summary {
        let mut categories = BTreeMap::new();
        let mut outcomes = BTreeMap::new();
        let mut logical = BTreeSet::new();
        for op in &ops {
            *categories.entry(&op.category).or_insert(0usize) += 1;
            *outcomes.entry(&op.outcome).or_insert(0usize) += 1;
            logical.insert(op.logical_operation_id);
        }
        save_json(
            Path::new(&p),
            &json!({"SchemaVersion":1,"MetricScope":"runner+inventory","AppGitInvocationCount":ops.len(),"LogicalOperationCount":logical.len(),"ProcessStartedCount":ops.iter().filter(|x|x.process_started).count(),"PeakActiveCommandCount":ops.iter().map(|x|x.active_command_count).max().unwrap_or(0),"Outcomes":outcomes,"Categories":categories}),
        )?;
    }
    if let Some(p) = trace {
        let mut out = Vec::new();
        for op in ops {
            let mut v = serde_json::to_value(op)?;
            let obj = v.as_object_mut().unwrap();
            obj.remove("Stdout");
            obj.remove("Stderr");
            obj.insert("SchemaVersion".into(), 1.into());
            obj.insert("MetricScope".into(), "runner+inventory".into());
            obj.insert("TimedOut".into(), (op.outcome == "timeout").into());
            obj.insert("Canceled".into(), (op.outcome == "canceled").into());
            serde_json::to_writer(&mut out, &v)?;
            out.push(b'\n');
        }
        atomic(Path::new(&p), &out)?;
    }
    Ok(())
}

pub fn csv(report: &Report) -> String {
    fn field(s: &str) -> String {
        let v = if s.starts_with(['=', '+', '-', '@', '\t', '\r']) {
            format!("'{s}")
        } else {
            s.into()
        };
        format!("\"{}\"", v.replace('"', "\"\""))
    }
    let mut out = String::from("Repository,Path,Status,NewCommits,ElapsedMs,Message\r\n");
    for r in &report.results {
        writeln!(
            out,
            "{},{},{:?},{},{},{}\r",
            field(&r.repo.name),
            field(&r.repo.path.display().to_string()),
            r.diagnostic,
            r.new_commits_count(),
            r.elapsed_ms,
            field(r.error.as_deref().unwrap_or(""))
        )
        .unwrap()
    }
    out
}
pub fn state_history(
    root: &Path,
    repos: &[crate::inventory::Repository],
) -> Result<Vec<RepoResult>> {
    state_history_preserving(root, repos, |_| false)
}

pub(crate) fn state_history_preserving(
    root: &Path,
    repos: &[crate::inventory::Repository],
    preserve: impl Fn(&Path) -> bool,
) -> Result<Vec<RepoResult>> {
    let file = crate::config::state_path(root, "run-state.json")?;
    let Some(st) = crate::config::read_json::<serde_json::Value>(&file)? else {
        return Ok(vec![]);
    };
    let live: BTreeMap<_, _> = repos.iter().map(|r| (path::identity(&r.path), r)).collect();
    let mut rows = vec![];
    for row in st["repositoryResults"].as_array().into_iter().flatten() {
        let Some(p) = row["path"].as_str() else {
            continue;
        };
        let path = Path::new(p);
        let live_repo = live.get(&path::identity(path));
        if live_repo.is_none() && !preserve(path) {
            continue;
        }
        let mut r = if let Some(detail) = row.get("result") {
            serde_json::from_value(detail.clone())?
        } else {
            let mut r = RepoResult::default();
            let failed = row["status"]
                .as_str()
                .is_some_and(|s| s.eq_ignore_ascii_case("failed"));
            if failed {
                r.error = Some(redact(
                    row["message"].as_str().unwrap_or("Previous run failed"),
                ));
                r.diagnostic = crate::sync::Diagnostic::UnknownGitFailure;
            }
            r.historical_commit_count = row["newCommitsCount"]
                .as_u64()
                .and_then(|n| n.try_into().ok());
            let status = row["status"].as_str().unwrap_or("").to_ascii_lowercase();
            let fallback = match status.as_str() {
                "failed" => crate::sync::Diagnostic::UnknownGitFailure,
                "updated" => crate::sync::Diagnostic::Updated,
                "warning" => crate::sync::Diagnostic::Warning,
                _ => crate::sync::Diagnostic::Clean,
            };
            r.diagnostic = row["diagnostic"]["category"]
                .as_str()
                .and_then(|name| {
                    let mut chars = name.chars();
                    let variant =
                        format!("{}{}", chars.next()?.to_ascii_uppercase(), chars.as_str());
                    serde_json::from_value(serde_json::Value::String(variant)).ok()
                })
                .unwrap_or(fallback);
            if let Some(date) = row["completedAt"].as_str().and_then(|s| s.parse().ok()) {
                r.completed_at = date;
            }
            if failed && let Some(title) = row["diagnostic"]["title"].as_str() {
                r.error = Some(redact(title));
            }
            r.elapsed_ms = row["elapsedMilliseconds"].as_u64().unwrap_or(0);
            r.messages = row["logLines"]
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(|v| v.as_str().map(redact))
                .collect();
            r
        };
        if let Some(repo) = live_repo {
            r.repo = (*repo).clone();
        } else {
            r.repo.path = path.to_owned();
            if row.get("result").is_none() {
                r.repo.name = row["name"].as_str().unwrap_or_default().into();
                r.repo.category = row["category"].as_str().unwrap_or_default().into();
                r.repo.remote_url = row["remoteUrl"].as_str().map(str::to_owned);
            }
        }
        rows.push(r)
    }
    Ok(rows)
}
pub fn save_state(
    root: &Path,
    total: usize,
    rows: &[RepoResult],
    status: &str,
    started: chrono::DateTime<chrono::Utc>,
    latest: Option<&Path>,
) -> Result<()> {
    let items=rows.iter().map(|r|json!({"path":r.repo.path,"name":r.repo.name,"category":r.repo.category,"remoteUrl":r.repo.remote_url,"status":r.status(),"newCommitsCount":r.new_commits_count(),"elapsedMilliseconds":r.elapsed_ms,"completedAt":r.completed_at,"logLines":r.messages,"result":r})).collect::<Vec<_>>();
    save_json(
        &crate::config::state_path(root, "run-state.json")?,
        &json!({"libraryRoot":root,"status":status,"startedAt":started,"completedAt":if status=="running"{None}else{Some(chrono::Utc::now())},"completedRepositories":rows.len(),"totalRepositories":total,"latestReportPath":latest,"repositoryResults":items}),
    )
}
