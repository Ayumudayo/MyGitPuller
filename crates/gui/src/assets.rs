//! Application asset source.
//!
//! `gpui_kit::assets::Assets` only embeds the icons used by the component library
//! itself. Icons the app needs beyond that set are embedded here and consulted
//! first, so a missing glyph never renders as an empty button slot.
use gpui_kit::{AssetSource, SharedString};
use std::borrow::Cow;

gpui_kit::assets::icon_assets!(
    ExtraIcons,
    [ArchiveRestore, EyeOff, RotateCcw, Trash, Terminal, Lock, X]
);

#[derive(Clone, Copy, Debug, Default)]
pub struct AppAssets;

impl AssetSource for AppAssets {
    fn load(&self, path: &str) -> gpui_kit::Result<Option<Cow<'static, [u8]>>> {
        if let Some(bytes) = ExtraIcons.load(path)? {
            return Ok(Some(bytes));
        }
        gpui_kit::assets::Assets.load(path)
    }

    fn list(&self, path: &str) -> gpui_kit::Result<Vec<SharedString>> {
        let mut all = ExtraIcons.list(path)?;
        for item in gpui_kit::assets::Assets.list(path)? {
            if !all.contains(&item) {
                all.push(item);
            }
        }
        Ok(all)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use gpui_kit::assets::IconName;

    /// Every icon the UI references must resolve to SVG bytes.
    #[test]
    fn every_icon_used_by_the_app_is_embedded() {
        for icon in crate::USED_ICONS {
            let path = icon.path();
            assert!(
                AppAssets
                    .load(&path)
                    .unwrap()
                    .is_some_and(|b| !b.is_empty()),
                "{path} is not embedded"
            );
        }
        assert!(
            AppAssets
                .load(&IconName::RotateCcw.path())
                .unwrap()
                .is_some()
        );
    }
}
