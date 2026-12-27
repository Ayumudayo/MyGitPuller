//! Application-level runtime diagnostic logging, redaction, rolling files, and panic hooks.
//!
//! Uses only `tracing` and `log` (already in the workspace graph) so every emitted line
//! passes through [`crate::redact::redact`] before hitting disk and rolls without renaming
//! active files (preventing Windows `ERROR_SHARING_VIOLATION` / `ERROR_ACCESS_DENIED`).

use crate::{platform, redact::redact};
use anyhow::{Context, Result};
use chrono::Local;
use std::{
    any::Any,
    backtrace::Backtrace,
    fmt::{self, Write as _},
    fs::{self, File, OpenOptions},
    io::{BufWriter, Write},
    path::PathBuf,
    str::FromStr,
    sync::{
        Arc, Mutex, OnceLock,
        atomic::{AtomicU8, AtomicU64, Ordering},
    },
};
use tracing::{
    Event, Id, Level, Metadata, Subscriber,
    field::{Field, Visit},
    span::{Attributes, Record},
};

const MAX_LOG_BYTES: u64 = 10 * 1024 * 1024;
const MAX_LOG_FILES: usize = 14;
const ENV_LOG_DIRECTIVE: &str = "MYGITPULLER_LOG";

/// Separates GUI and CLI log streams so concurrent runs never contend on one file.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LogStream {
    Gui,
    Cli,
}

impl LogStream {
    pub fn prefix(self) -> &'static str {
        match self {
            Self::Gui => "gui",
            Self::Cli => "cli",
        }
    }
}

/// Application diagnostic verbosity persisted in `AppSettings.log_level`.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord)]
#[repr(u8)]
pub enum LogLevel {
    Error = 1,
    Warn = 2,
    #[default]
    Info = 3,
    Debug = 4,
    Trace = 5,
}

impl LogLevel {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Error => "error",
            Self::Warn => "warn",
            Self::Info => "info",
            Self::Debug => "debug",
            Self::Trace => "trace",
        }
    }

    fn from_u8(v: u8) -> Self {
        match v {
            1 => Self::Error,
            2 => Self::Warn,
            4 => Self::Debug,
            5 => Self::Trace,
            _ => Self::Info,
        }
    }

    fn from_tracing(level: Level) -> Self {
        match level {
            Level::ERROR => Self::Error,
            Level::WARN => Self::Warn,
            Level::INFO => Self::Info,
            Level::DEBUG => Self::Debug,
            Level::TRACE => Self::Trace,
        }
    }

    fn from_log(level: log::Level) -> Self {
        match level {
            log::Level::Error => Self::Error,
            log::Level::Warn => Self::Warn,
            log::Level::Info => Self::Info,
            log::Level::Debug => Self::Debug,
            log::Level::Trace => Self::Trace,
        }
    }

    fn label(self) -> &'static str {
        match self {
            Self::Error => "ERROR",
            Self::Warn => "WARN ",
            Self::Info => "INFO ",
            Self::Debug => "DEBUG",
            Self::Trace => "TRACE",
        }
    }
}

impl FromStr for LogLevel {
    type Err = String;

    fn from_str(s: &str) -> std::result::Result<Self, Self::Err> {
        match s.trim().to_ascii_lowercase().as_str() {
            "error" => Ok(Self::Error),
            "warn" | "warning" => Ok(Self::Warn),
            "info" => Ok(Self::Info),
            "debug" => Ok(Self::Debug),
            "trace" => Ok(Self::Trace),
            other => Err(format!("Unknown log level: {other}")),
        }
    }
}

/// Returns `%LOCALAPPDATA%\MyGitPuller\logs` (or the OS equivalent config dir).
pub fn log_dir() -> Result<PathBuf> {
    Ok(platform::app_config_dir()?.join("logs"))
}

static RUNTIME_LEVEL: AtomicU8 = AtomicU8::new(LogLevel::Info as u8);
static GLOBAL_SINK: OnceLock<Arc<Mutex<RollingSink>>> = OnceLock::new();

/// Updates the runtime log level immediately without restarting the process.
pub fn set_level(level: LogLevel) {
    RUNTIME_LEVEL.store(level as u8, Ordering::Relaxed);
}

/// Returns the current runtime log level.
pub fn current_level() -> LogLevel {
    LogLevel::from_u8(RUNTIME_LEVEL.load(Ordering::Relaxed))
}

#[derive(Clone, Debug, Default)]
struct FilterSpec {
    /// If set via `MYGITPULLER_LOG`, overrides the default runtime level.
    env_default: Option<LogLevel>,
    /// Per-target prefix overrides parsed from `MYGITPULLER_LOG`, sorted longest-first.
    targets: Vec<(String, LogLevel)>,
}

impl FilterSpec {
    fn parse(raw: Option<&str>) -> Self {
        let mut spec = Self::default();
        let Some(raw) = raw.map(str::trim).filter(|s| !s.is_empty()) else {
            return spec;
        };
        for part in raw.split(',').map(str::trim).filter(|s| !s.is_empty()) {
            if let Some((target, lvl)) = part.split_once('=') {
                let target = target.trim();
                if !target.is_empty()
                    && let Ok(level) = lvl.parse::<LogLevel>()
                {
                    spec.targets.push((target.to_owned(), level));
                }
            } else if let Ok(level) = part.parse::<LogLevel>() {
                spec.env_default = Some(level);
            }
        }
        // Longest target prefixes win when matching nested module paths.
        spec.targets.sort_by_key(|b| std::cmp::Reverse(b.0.len()));
        spec
    }

    fn allows(&self, target: &str, level: LogLevel, runtime: LogLevel) -> bool {
        for (prefix, max) in &self.targets {
            if target == prefix
                || target
                    .strip_prefix(prefix.as_str())
                    .is_some_and(|rest| rest.starts_with("::"))
            {
                return level <= *max;
            }
        }
        if let Some(default) = self.env_default {
            return level <= default;
        }
        if target.starts_with("mygitpuller")
            || target.starts_with("MyGitPuller")
            || target == "GitPuller"
        {
            level <= runtime
        } else {
            // Keep third-party crates quiet unless they emit warnings or errors.
            level <= LogLevel::Warn
        }
    }
}

struct RollingSink {
    dir: PathBuf,
    prefix: &'static str,
    max_bytes: u64,
    max_files: usize,
    active_date: String,
    active_seq: u32,
    active_bytes: u64,
    writer: Option<BufWriter<File>>,
}

impl RollingSink {
    fn new(dir: PathBuf, prefix: &'static str, max_bytes: u64, max_files: usize) -> Result<Self> {
        fs::create_dir_all(&dir)
            .with_context(|| format!("Creating log directory {}", dir.display()))?;
        let mut sink = Self {
            dir,
            prefix,
            max_bytes: max_bytes.max(128),
            max_files: max_files.max(1),
            active_date: String::new(),
            active_seq: 0,
            active_bytes: 0,
            writer: None,
        };
        let today = Local::now().format("%Y-%m-%d").to_string();
        sink.open_for_date(&today)?;
        Ok(sink)
    }

    fn file_path(&self, date: &str, seq: u32) -> PathBuf {
        if seq == 0 {
            self.dir.join(format!("{}-{date}.log", self.prefix))
        } else {
            self.dir.join(format!("{}-{date}.{seq}.log", self.prefix))
        }
    }

    fn open_for_date(&mut self, date: &str) -> Result<()> {
        self.writer = None;
        let mut seq = 0u32;
        loop {
            let candidate = self.file_path(date, seq);
            match fs::metadata(&candidate) {
                Ok(meta) if meta.len() >= self.max_bytes && seq < 999 => {
                    seq += 1;
                }
                Ok(meta) => {
                    let file = OpenOptions::new()
                        .create(true)
                        .append(true)
                        .open(&candidate)
                        .with_context(|| format!("Opening log file {}", candidate.display()))?;
                    self.active_date = date.to_owned();
                    self.active_seq = seq;
                    self.active_bytes = meta.len();
                    self.writer = Some(BufWriter::new(file));
                    break;
                }
                Err(_) => {
                    let file = OpenOptions::new()
                        .create(true)
                        .append(true)
                        .open(&candidate)
                        .with_context(|| format!("Creating log file {}", candidate.display()))?;
                    self.active_date = date.to_owned();
                    self.active_seq = seq;
                    self.active_bytes = 0;
                    self.writer = Some(BufWriter::new(file));
                    break;
                }
            }
        }
        self.prune_old_files();
        Ok(())
    }

    fn prune_old_files(&self) {
        let Ok(entries) = fs::read_dir(&self.dir) else {
            return;
        };
        let head = format!("{}-", self.prefix);
        let mut matching: Vec<(String, u32, PathBuf)> = Vec::new();
        for entry in entries.flatten() {
            let path = entry.path();
            if !entry.file_type().is_ok_and(|t| t.is_file()) {
                continue;
            }
            let name = entry.file_name();
            let Some(name) = name.to_str() else { continue };
            let Some(rest) = name
                .strip_prefix(&head)
                .and_then(|s| s.strip_suffix(".log"))
            else {
                continue;
            };
            let (date, seq) = match rest.split_once('.') {
                Some((d, s)) => match s.parse::<u32>() {
                    Ok(n) => (d, n),
                    Err(_) => continue,
                },
                None => (rest, 0),
            };
            if date.len() == 10 && date.bytes().all(|b| b.is_ascii_digit() || b == b'-') {
                matching.push((date.to_owned(), seq, path));
            }
        }
        if matching.len() <= self.max_files {
            return;
        }
        // Sort newest first by (date desc, seq desc), then remove anything beyond max_files.
        matching.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| b.1.cmp(&a.1)));
        for (_, _, old) in matching.into_iter().skip(self.max_files) {
            let _ = fs::remove_file(old);
        }
    }

    fn write_line(&mut self, raw: &str) {
        let safe = redact(raw);
        let needed = safe.len() as u64 + 1;
        let today = Local::now().format("%Y-%m-%d").to_string();
        if self.active_date != today || self.writer.is_none() {
            let _ = self.open_for_date(&today);
        } else if self.active_bytes > 0 && self.active_bytes + needed > self.max_bytes {
            let next_seq = self.active_seq.saturating_add(1);
            let next_path = self.file_path(&today, next_seq);
            if let Ok(file) = OpenOptions::new()
                .create(true)
                .append(true)
                .open(&next_path)
            {
                self.active_seq = next_seq;
                self.active_bytes = 0;
                self.writer = Some(BufWriter::new(file));
                self.prune_old_files();
            }
        }
        if let Some(w) = &mut self.writer
            && w.write_all(safe.as_bytes()).is_ok()
            && w.write_all(b"\n").is_ok()
            && w.flush().is_ok()
        {
            self.active_bytes = self.active_bytes.saturating_add(needed);
        }
    }

    fn flush(&mut self) {
        if let Some(w) = &mut self.writer {
            let _ = w.flush();
        }
    }
}

struct FieldVisitor {
    message: String,
    fields: String,
}

impl FieldVisitor {
    fn new() -> Self {
        Self {
            message: String::new(),
            fields: String::new(),
        }
    }

    fn push_kv(&mut self, name: &str, value: fmt::Arguments<'_>) {
        if name == "message" {
            let _ = write!(&mut self.message, "{value}");
        } else {
            if !self.fields.is_empty() {
                self.fields.push(' ');
            }
            let _ = write!(&mut self.fields, "{name}={value}");
        }
    }
}

impl Visit for FieldVisitor {
    fn record_str(&mut self, field: &Field, value: &str) {
        self.push_kv(field.name(), format_args!("{value}"));
    }

    fn record_debug(&mut self, field: &Field, value: &dyn fmt::Debug) {
        self.push_kv(field.name(), format_args!("{value:?}"));
    }

    fn record_i64(&mut self, field: &Field, value: i64) {
        self.push_kv(field.name(), format_args!("{value}"));
    }

    fn record_u64(&mut self, field: &Field, value: u64) {
        self.push_kv(field.name(), format_args!("{value}"));
    }

    fn record_bool(&mut self, field: &Field, value: bool) {
        self.push_kv(field.name(), format_args!("{value}"));
    }

    fn record_error(&mut self, field: &Field, value: &(dyn std::error::Error + 'static)) {
        self.push_kv(field.name(), format_args!("{value}"));
    }
}

struct AppSubscriber {
    sink: Arc<Mutex<RollingSink>>,
    filter: FilterSpec,
    next_id: AtomicU64,
}

impl AppSubscriber {
    fn emit(&self, level: LogLevel, target: &str, message: &str, fields: &str) {
        let ts = Local::now().format("%Y-%m-%dT%H:%M:%S%.3f%:z");
        let thread = std::thread::current();
        let tname = thread.name().unwrap_or("worker");
        let line = match (message.is_empty(), fields.is_empty()) {
            (false, false) => format!(
                "{ts} [{}] [{tname}] {target}: {message} | {fields}",
                level.label()
            ),
            (false, true) => format!("{ts} [{}] [{tname}] {target}: {message}", level.label()),
            (true, false) => format!("{ts} [{}] [{tname}] {target}: {fields}", level.label()),
            (true, true) => format!("{ts} [{}] [{tname}] {target}", level.label()),
        };
        if let Ok(mut guard) = self.sink.lock() {
            guard.write_line(&line);
        }
    }
}

impl Subscriber for AppSubscriber {
    fn enabled(&self, metadata: &Metadata<'_>) -> bool {
        let level = LogLevel::from_tracing(*metadata.level());
        self.filter
            .allows(metadata.target(), level, current_level())
    }

    fn new_span(&self, _span: &Attributes<'_>) -> Id {
        Id::from_u64(self.next_id.fetch_add(1, Ordering::Relaxed))
    }

    fn record(&self, _span: &Id, _values: &Record<'_>) {}

    fn record_follows_from(&self, _span: &Id, _follows: &Id) {}

    fn event(&self, event: &Event<'_>) {
        let meta = event.metadata();
        let level = LogLevel::from_tracing(*meta.level());
        if !self.filter.allows(meta.target(), level, current_level()) {
            return;
        }
        let mut visitor = FieldVisitor::new();
        event.record(&mut visitor);
        self.emit(level, meta.target(), &visitor.message, &visitor.fields);
    }

    fn enter(&self, _span: &Id) {}

    fn exit(&self, _span: &Id) {}
}

struct LogBridge {
    subscriber: Arc<AppSubscriber>,
}

impl log::Log for LogBridge {
    fn enabled(&self, metadata: &log::Metadata<'_>) -> bool {
        let level = LogLevel::from_log(metadata.level());
        self.subscriber
            .filter
            .allows(metadata.target(), level, current_level())
    }

    fn log(&self, record: &log::Record<'_>) {
        if !self.enabled(record.metadata()) {
            return;
        }
        let level = LogLevel::from_log(record.level());
        let msg = record.args().to_string();
        self.subscriber.emit(level, record.target(), &msg, "");
    }

    fn flush(&self) {
        if let Ok(mut guard) = self.subscriber.sink.lock() {
            guard.flush();
        }
    }
}

/// Flushes the diagnostic log file cleanly when dropped on normal process exit.
pub struct LogGuard {
    sink: Arc<Mutex<RollingSink>>,
}

impl Drop for LogGuard {
    fn drop(&mut self) {
        if let Ok(mut guard) = self.sink.lock() {
            guard.flush();
        }
    }
}

/// Extracts a human-readable string from a panic payload caught by `catch_unwind`.
pub fn extract_panic_message(payload: &(dyn Any + Send)) -> String {
    if let Some(s) = payload.downcast_ref::<&str>() {
        (*s).to_owned()
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.clone()
    } else {
        "<non-string panic payload>".to_owned()
    }
}

/// Logs a panic payload caught in a background task so its message is never discarded.
pub fn log_panic_payload(context: &str, payload: &(dyn Any + Send)) {
    let msg = extract_panic_message(payload);
    tracing::error!(context, payload = %msg, "background task panicked");
}

fn install_panic_hook(sink: Arc<Mutex<RollingSink>>) {
    let prev = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |info| {
        let ts = Local::now().format("%Y-%m-%dT%H:%M:%S%.3f%:z");
        let thread = std::thread::current();
        let tname = thread.name().unwrap_or("unnamed");
        let loc = info
            .location()
            .map(|l| format!("{}:{}:{}", l.file(), l.line(), l.column()))
            .unwrap_or_else(|| "<unknown>".into());
        let payload = extract_panic_message(info.payload());
        let bt = Backtrace::force_capture();
        let record = format!("{ts} [PANIC] [{tname}] panic at {loc}: {payload}\nbacktrace:\n{bt}");
        if let Ok(mut guard) = sink.lock() {
            guard.write_line(&record);
            guard.flush();
        }
        prev(info);
    }));
}

/// Initializes global `tracing`, `log` bridge, rolling redacted file sink, and panic hook.
///
/// Safe to call once at binary startup; subsequent calls update the runtime level only.
pub fn init(stream: LogStream, level: LogLevel) -> Result<LogGuard> {
    set_level(level);
    if let Some(existing) = GLOBAL_SINK.get() {
        return Ok(LogGuard {
            sink: existing.clone(),
        });
    }
    let dir = log_dir()?;
    let sink = Arc::new(Mutex::new(RollingSink::new(
        dir,
        stream.prefix(),
        MAX_LOG_BYTES,
        MAX_LOG_FILES,
    )?));
    let _ = GLOBAL_SINK.set(sink.clone());
    let env_val = std::env::var(ENV_LOG_DIRECTIVE).ok();
    let filter = FilterSpec::parse(env_val.as_deref());
    let subscriber = Arc::new(AppSubscriber {
        sink: sink.clone(),
        filter,
        next_id: AtomicU64::new(1),
    });
    let _ = tracing::subscriber::set_global_default(subscriber.clone());
    let bridge = Box::new(LogBridge {
        subscriber: subscriber.clone(),
    });
    if log::set_boxed_logger(bridge).is_ok() {
        log::set_max_level(log::LevelFilter::Trace);
    }
    install_panic_hook(sink.clone());
    Ok(LogGuard { sink })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn redacts_credentials_and_writes_structured_lines() {
        let dir = tempfile::tempdir().unwrap();
        let mut sink = RollingSink::new(dir.path().to_path_buf(), "gui", 1024 * 1024, 5).unwrap();
        sink.write_line(
            "2026-11-22T03:00:00.000+09:00 [ERROR] [main] mygitpuller_core: clone failed url=https://alice:supersecret@github.com/org/repo.git Authorization: Bearer tok123",
        );
        sink.flush();

        let files: Vec<_> = fs::read_dir(dir.path())
            .unwrap()
            .flatten()
            .map(|e| e.path())
            .collect();
        assert_eq!(files.len(), 1);
        let content = fs::read_to_string(&files[0]).unwrap();
        assert!(!content.contains("supersecret"), "secret leaked: {content}");
        assert!(!content.contains("tok123"), "token leaked: {content}");
        assert!(content.contains("github.com/org/repo.git"));
    }

    #[test]
    fn rolls_by_size_without_renaming_and_prunes_old_files() {
        let dir = tempfile::tempdir().unwrap();
        let mut sink = RollingSink::new(dir.path().to_path_buf(), "gui", 160, 3).unwrap();
        for i in 0..15 {
            sink.write_line(&format!(
                "2026-11-22T03:00:00.000+09:00 [INFO ] [main] test: rolling line number {i:03} padding-0123456789"
            ));
        }
        sink.flush();

        let files: Vec<_> = fs::read_dir(dir.path())
            .unwrap()
            .flatten()
            .map(|e| e.file_name().to_string_lossy().into_owned())
            .collect();
        assert!(
            files.len() <= 3,
            "expected at most 3 retained log files, found: {files:?}"
        );
        assert!(
            files.iter().any(|f| f.contains('.')),
            "expected rolled sequence file: {files:?}"
        );
    }

    #[test]
    fn filter_respects_runtime_level_and_env_directives() {
        let default = FilterSpec::parse(None);
        assert!(default.allows("mygitpuller_core::sync", LogLevel::Info, LogLevel::Info));
        assert!(!default.allows("mygitpuller_core::sync", LogLevel::Debug, LogLevel::Info));
        assert!(default.allows("mygitpuller_core::sync", LogLevel::Debug, LogLevel::Debug));
        // Third-party crates stay capped at Warn by default.
        assert!(!default.allows("notify::windows", LogLevel::Info, LogLevel::Debug));
        assert!(default.allows("notify::windows", LogLevel::Warn, LogLevel::Info));

        let env = FilterSpec::parse(Some("warn,mygitpuller_core=debug,notify=info"));
        assert!(env.allows("mygitpuller_core::git", LogLevel::Debug, LogLevel::Warn));
        assert!(!env.allows("mygitpuller_gui::main", LogLevel::Info, LogLevel::Debug));
        assert!(env.allows("mygitpuller_gui::main", LogLevel::Warn, LogLevel::Debug));
        assert!(env.allows("notify::windows", LogLevel::Info, LogLevel::Warn));
        assert!(!env.allows("notify::windows", LogLevel::Debug, LogLevel::Warn));
    }

    #[test]
    fn extract_panic_message_handles_str_string_and_other() {
        let a: Box<dyn Any + Send> = Box::new("boom");
        let b: Box<dyn Any + Send> = Box::new(String::from("owned boom"));
        let c: Box<dyn Any + Send> = Box::new(42usize);
        assert_eq!(extract_panic_message(&*a), "boom");
        assert_eq!(extract_panic_message(&*b), "owned boom");
        assert_eq!(extract_panic_message(&*c), "<non-string panic payload>");
    }
}
