pub mod config;
pub mod git;
pub mod inventory;
pub mod locks;
pub mod logging;
pub mod management;
mod mirror;
pub mod path;
pub mod platform;
pub mod redact;
pub mod report;
pub mod runner;
pub mod submodule_auth;
pub mod sync;

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum SyncMode {
    #[default]
    ForceMirror,
    #[serde(rename = "safe-ff", alias = "safe-fast-forward")]
    SafeFastForward,
    FetchOnly,
}
