/// How a library sync may update local repositories.
#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub enum SyncMode {
    #[default]
    ForceMirror,
    SafeFastForward,
    FetchOnly,
}
