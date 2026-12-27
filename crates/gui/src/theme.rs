use gpui_kit::component::{Theme, ThemeMode};
use gpui_kit::{App, rgb};
use mygitpuller_i18n::Diagnostic;

#[derive(Clone, Copy)]
pub struct Palette {
    pub bg: u32,
    pub fg: u32,
    pub muted: u32,
    pub edge: u32,
    pub focus: u32,
    pub selected: u32,
    pub row_hover: u32,
    pub row_even: u32,
    pub head_bg: u32,
    pub row_border: u32,
    pub primary_bg: u32,
    pub primary_hover: u32,
    pub primary_active: u32,
    pub primary_fg: u32,
    pub secondary_bg: u32,
    pub secondary_hover: u32,
    pub secondary_active: u32,
    pub secondary_fg: u32,
    pub danger_bg: u32,
    pub danger_hover: u32,
    pub danger_active: u32,
    pub danger_fg: u32,
    pub danger_text: u32,
    pub scroll_thumb: u32,
    pub scroll_thumb_hover: u32,
    pub badges: [(u32, u32); 4],
    pub neutral: (u32, u32),
}

const LIGHT: Palette = Palette {
    bg: 0xffffff,
    fg: 0x182026,
    muted: 0x45525b,
    edge: 0x767676,
    focus: 0x005999,
    selected: 0xd1ebff,
    row_hover: 0xeaf4fc,
    row_even: 0xf7fafc,
    head_bg: 0xf1f5f9,
    row_border: 0xcbd5e1,
    primary_bg: 0x0f4c81,
    primary_hover: 0x0b3c68,
    primary_active: 0x082d4f,
    primary_fg: 0xffffff,
    secondary_bg: 0xe2e8f0,
    secondary_hover: 0xcbd5e1,
    secondary_active: 0x94a3b8,
    secondary_fg: 0x0f172a,
    danger_bg: 0xb91c1c,
    danger_hover: 0x991b1b,
    danger_active: 0x7f1d1d,
    danger_fg: 0xffffff,
    danger_text: 0xb91c1c,
    scroll_thumb: 0x767676,
    scroll_thumb_hover: 0x525252,
    badges: [
        (0xdff5e9, 0x17472b),
        (0xd5edff, 0x12476c),
        (0xffefc7, 0x594209),
        (0xffe1e3, 0x721623),
    ],
    neutral: (0xe8eef3, 0x2c3942),
};

const DARK: Palette = Palette {
    bg: 0x161d23,
    fg: 0xecf3f8,
    muted: 0xb2c2cc,
    edge: 0x8596a3,
    focus: 0x8ed9ff,
    selected: 0x344d62,
    row_hover: 0x222e38,
    row_even: 0x1b242c,
    head_bg: 0x1e2830,
    row_border: 0x33414e,
    primary_bg: 0x8ed9ff,
    primary_hover: 0xa8e2ff,
    primary_active: 0xc4ecff,
    primary_fg: 0x0c1922,
    secondary_bg: 0x24313c,
    secondary_hover: 0x2f404f,
    secondary_active: 0x3a4f61,
    secondary_fg: 0xecf3f8,
    danger_bg: 0xb91c1c,
    danger_hover: 0x991b1b,
    danger_active: 0x7f1d1d,
    danger_fg: 0xffffff,
    danger_text: 0xfca5a5,
    scroll_thumb: 0x7d8e9b,
    scroll_thumb_hover: 0x9fb0bd,
    badges: [
        (0x193b2b, 0xabf3c5),
        (0x193953, 0xb6e4ff),
        (0x4a3917, 0xffe59b),
        (0x512430, 0xffcfda),
    ],
    neutral: (0x26323c, 0xd5e1ea),
};

const HIGH: Palette = Palette {
    bg: 0x000000,
    fg: 0xffffff,
    muted: 0xf0f0f0,
    edge: 0xffffff,
    focus: 0xffff00,
    selected: 0x233c54,
    row_hover: 0x162636,
    row_even: 0x000000,
    head_bg: 0x000000,
    row_border: 0x767676,
    primary_bg: 0xffff00,
    primary_hover: 0xe6e600,
    primary_active: 0xcccc00,
    primary_fg: 0x000000,
    secondary_bg: 0x1f1f1f,
    secondary_hover: 0x333333,
    secondary_active: 0x474747,
    secondary_fg: 0xffffff,
    danger_bg: 0xff4d6d,
    danger_hover: 0xff758f,
    danger_active: 0xff8fa3,
    danger_fg: 0x000000,
    danger_text: 0xff8fa3,
    scroll_thumb: 0xd9d9d9,
    scroll_thumb_hover: 0xffffff,
    badges: [
        (0x000000, 0xafffbd),
        (0x000000, 0x8dedff),
        (0x000000, 0xffff90),
        (0x000000, 0xffaabc),
    ],
    neutral: (0x000000, 0xe0e0e0),
};

pub fn palette(dark: bool, high: bool) -> Palette {
    if high {
        HIGH
    } else if dark {
        DARK
    } else {
        LIGHT
    }
}

impl Palette {
    pub fn badge(self, d: Diagnostic) -> (u32, u32) {
        self.badges[match d {
            Diagnostic::Clean => 0,
            Diagnostic::Updated => 1,
            Diagnostic::Warning | Diagnostic::StaleLockRemoved | Diagnostic::Canceled => 2,
            _ => 3,
        }]
    }

    pub fn neutral_badge(self) -> (u32, u32) {
        self.neutral
    }

    pub fn active_badge(self) -> (u32, u32) {
        self.badges[1]
    }
}

/// Whether the high-contrast palette applies: chosen explicitly, or following
/// the system theme while Windows high contrast is on.
pub fn high_contrast(name: Option<&str>) -> bool {
    match name.unwrap_or("system") {
        "high-contrast" => true,
        "system" => mygitpuller_core::platform::high_contrast_enabled(),
        _ => false,
    }
}

pub fn apply(name: Option<&str>, cx: &mut App) {
    let high = high_contrast(name);
    match name.unwrap_or("system") {
        "light" => Theme::change(ThemeMode::Light, None, cx),
        "dark" | "high-contrast" => Theme::change(ThemeMode::Dark, None, cx),
        _ if high => Theme::change(ThemeMode::Dark, None, cx),
        _ => Theme::sync_system_appearance(None, cx),
    }
    let dark = Theme::global(cx).is_dark();
    let p = palette(dark, high);
    Theme::update(cx, |theme| {
        // The system UI font on Korean Windows (Malgun Gothic) draws `\` as a won
        // sign, which garbles paths. Hangul still falls back to Malgun Gothic.
        if cfg!(windows) {
            theme.font_family = "Segoe UI".into();
        }
        let c = &mut theme.colors;
        c.background = rgb(p.bg).into();
        c.foreground = rgb(p.fg).into();
        c.muted_foreground = rgb(p.muted).into();
        c.border = rgb(p.edge).into();
        c.input = rgb(p.edge).into();
        c.ring = rgb(p.focus).into();

        c.table = rgb(p.bg).into();
        c.table_even = rgb(p.row_even).into();
        c.table_hover = rgb(p.row_hover).into();
        c.table_head = rgb(p.head_bg).into();
        c.table_head_foreground = rgb(p.fg).into();
        c.table_active = rgb(p.selected).into();
        c.table_active_border = rgb(p.focus).into();
        c.table_row_border = rgb(p.row_border).into();

        c.primary = rgb(p.primary_bg).into();
        c.primary_hover = rgb(p.primary_hover).into();
        c.primary_active = rgb(p.primary_active).into();
        c.primary_foreground = rgb(p.primary_fg).into();
        c.button_primary = c.primary;
        c.button_primary_hover = c.primary_hover;
        c.button_primary_active = c.primary_active;
        c.button_primary_foreground = c.primary_foreground;

        c.secondary = rgb(p.secondary_bg).into();
        c.secondary_hover = rgb(p.secondary_hover).into();
        c.secondary_active = rgb(p.secondary_active).into();
        c.secondary_foreground = rgb(p.secondary_fg).into();
        c.button_secondary = c.secondary;
        c.button_secondary_hover = c.secondary_hover;
        c.button_secondary_active = c.secondary_active;
        c.button_secondary_foreground = c.secondary_foreground;

        c.danger = rgb(p.danger_text).into();
        c.danger_foreground = rgb(p.danger_fg).into();
        c.button_danger = rgb(p.danger_bg).into();
        c.button_danger_hover = rgb(p.danger_hover).into();
        c.button_danger_active = rgb(p.danger_active).into();
        c.button_danger_foreground = rgb(p.danger_fg).into();

        c.scrollbar_thumb = rgb(p.scroll_thumb).into();
        c.scrollbar_thumb_hover = rgb(p.scroll_thumb_hover).into();

        // Keep tokens synchronized alongside colors even if any field matched a prior solid value.
        let t = &mut theme.tokens;
        t.background = c.background.into();
        t.table = c.table.into();
        t.table_even = c.table_even.into();
        t.table_hover = c.table_hover.into();
        t.table_head = c.table_head.into();
        t.table_active = c.table_active.into();
        t.primary = c.primary.into();
        t.primary_hover = c.primary_hover.into();
        t.primary_active = c.primary_active.into();
        t.button_primary = c.button_primary.into();
        t.button_primary_hover = c.button_primary_hover.into();
        t.button_primary_active = c.button_primary_active.into();
        t.secondary = c.secondary.into();
        t.secondary_hover = c.secondary_hover.into();
        t.secondary_active = c.secondary_active.into();
        t.button_secondary = c.button_secondary.into();
        t.button_secondary_hover = c.button_secondary_hover.into();
        t.button_secondary_active = c.button_secondary_active.into();
        t.danger = c.button_danger.into();
        t.danger_hover = c.button_danger_hover.into();
        t.danger_active = c.button_danger_active.into();
        t.button_danger = c.button_danger.into();
        t.button_danger_hover = c.button_danger_hover.into();
        t.button_danger_active = c.button_danger_active.into();
        t.scrollbar_thumb = c.scrollbar_thumb.into();
        t.scrollbar_thumb_hover = c.scrollbar_thumb_hover.into();
    });
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use gpui_kit::{Hsla, Rgba, TestAppContext};

    fn rgba_to_u32(c: Rgba) -> u32 {
        let r = (c.r.clamp(0.0, 1.0) * 255.0).round() as u32;
        let g = (c.g.clamp(0.0, 1.0) * 255.0).round() as u32;
        let b = (c.b.clamp(0.0, 1.0) * 255.0).round() as u32;
        (r << 16) | (g << 8) | b
    }

    pub(crate) fn hsla_to_u32(c: Hsla) -> u32 {
        rgba_to_u32(c.into())
    }

    fn luminance(c: u32) -> f64 {
        [0.2126, 0.7152, 0.0722]
            .into_iter()
            .zip([16, 8, 0])
            .map(|(k, n)| {
                let x = f64::from((c >> n) & 255) / 255.;
                k * if x <= 0.04045 {
                    x / 12.92
                } else {
                    ((x + 0.055) / 1.055).powf(2.4)
                }
            })
            .sum()
    }

    pub(crate) fn contrast(a: u32, b: u32) -> f64 {
        let (a, b) = (luminance(a), luminance(b));
        (a.max(b) + 0.05) / (a.min(b) + 0.05)
    }

    #[test]
    fn readable_status_and_focus_tokens() {
        for p in [LIGHT, DARK, HIGH] {
            for (bg, fg) in [
                (p.bg, p.fg),
                (p.bg, p.muted),
                (p.bg, p.danger_text),
                (p.selected, p.fg),
                (p.selected, p.muted),
                (p.primary_bg, p.primary_fg),
                (p.primary_hover, p.primary_fg),
                (p.primary_active, p.primary_fg),
                (p.secondary_bg, p.secondary_fg),
                (p.secondary_hover, p.secondary_fg),
                (p.secondary_active, p.secondary_fg),
                (p.danger_bg, p.danger_fg),
                (p.danger_hover, p.danger_fg),
                (p.danger_active, p.danger_fg),
                p.neutral,
            ]
            .into_iter()
            .chain(p.badges)
            {
                assert!(
                    contrast(bg, fg) >= 4.5,
                    "failed text contrast {bg:#x}/{fg:#x}"
                );
            }
            for (bg, edge) in [
                (p.bg, p.edge),
                (p.bg, p.focus),
                (p.selected, p.focus),
                (p.bg, p.scroll_thumb),
                (p.bg, p.scroll_thumb_hover),
            ] {
                assert!(
                    contrast(bg, edge) >= 3.0,
                    "failed ui contrast {bg:#x}/{edge:#x}"
                );
            }
            assert_ne!(p.secondary_bg, p.secondary_hover);
            assert!(contrast(p.bg, p.selected) >= 1.2 || p.selected != p.bg);
        }
    }

    #[gpui_kit::test]
    fn apply_updates_runtime_tokens_and_base_contrast(cx: &mut TestAppContext) {
        cx.update(|cx| {
            gpui_kit::init(cx);
            for (mode, expected) in [("light", LIGHT), ("dark", DARK), ("high-contrast", HIGH)] {
                apply(Some(mode), cx);
                let theme = Theme::global(cx);
                let table_active = hsla_to_u32(theme.tokens.table_active.color);
                assert_eq!(
                    table_active, expected.selected,
                    "{mode} tokens.table_active"
                );
                let btn_primary = hsla_to_u32(theme.tokens.button_primary.color);
                assert_eq!(
                    btn_primary, expected.primary_bg,
                    "{mode} tokens.button_primary"
                );
                let danger_fg = hsla_to_u32(theme.colors.button_danger_foreground);
                for danger_bg in [
                    theme.tokens.button_danger.color,
                    theme.tokens.button_danger_hover.color,
                    theme.tokens.button_danger_active.color,
                ] {
                    assert!(
                        contrast(hsla_to_u32(danger_bg), danger_fg) >= 4.5,
                        "{mode} danger contrast"
                    );
                }
                let thumb = hsla_to_u32(theme.tokens.scrollbar_thumb.color);
                let bg = hsla_to_u32(theme.tokens.background.color);
                assert!(
                    contrast(bg, thumb) >= 3.0,
                    "{mode} scrollbar_thumb contrast"
                );
            }
        });
    }
}
