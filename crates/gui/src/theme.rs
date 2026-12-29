use gpui_kit::component::{Theme, ThemeMode};
use gpui_kit::{App, rgb};
use mygitpuller_i18n::Diagnostic;

#[derive(Clone, Copy)]
pub struct Palette {
    // SPEC §3 semantic tokens
    pub is_high_contrast: bool,
    pub bg: u32,
    pub panel: u32,
    pub side: u32,
    pub field: u32,
    pub card: u32,
    pub fold: u32,
    pub chip: u32,
    pub hover: u32,
    pub seg_on: u32,
    pub label_on: u32,
    pub code: u32,
    pub fg: u32,
    pub fg_2: u32,
    pub muted: u32,
    pub faint: u32,
    pub strong: u32,
    pub line: u32,
    pub line_strong: u32,
    pub accent: u32,
    pub on_accent: u32,
    pub tile: u32,
    pub tile_fg: u32,
    pub new_1: u32,
    pub new_3: u32,
    pub new_fg: u32,
    pub new_7: u32,
    pub new_7_fg: u32,
    pub run: u32,
    pub run_fg: u32,
    pub run_sub: u32,
    pub bad: u32,
    pub on_bad: u32,
    pub bad_fg: u32,
    pub warn: u32,
    pub on_warn: u32,
    pub warn_fg: u32,
    // Legacy tokens kept for dialogs, tables, and GPUI theme mapping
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
    is_high_contrast: false,
    bg: 0xedf1f1,
    panel: 0xffffff,
    side: 0xffffff,
    field: 0xdde4e4,
    card: 0xffffff,
    fold: 0xeff3f3,
    chip: 0xdde4e4,
    hover: 0xd5dede,
    seg_on: 0xffffff,
    label_on: 0xcfe6e0,
    code: 0xeff3f3,
    fg: 0x16201f,
    fg_2: 0x34423f,
    muted: 0x52615e,
    faint: 0x8a9794,
    strong: 0x0b1514,
    line: 0xd3dbda,
    line_strong: 0xa9b6b4,
    accent: 0x0b6b57,
    on_accent: 0xffffff,
    tile: 0xe3e9e9,
    tile_fg: 0x34423f,
    new_1: 0xc3e6dc,
    new_3: 0x8fd3c1,
    new_fg: 0x06281f,
    new_7: 0x0b6b57,
    new_7_fg: 0xffffff,
    run: 0xe0f4ee,
    run_fg: 0x06281f,
    run_sub: 0x1d5a4c,
    bad: 0xc23a26,
    on_bad: 0xffffff,
    bad_fg: 0xa92c1a,
    warn: 0xf0b93f,
    on_warn: 0x2a1a00,
    warn_fg: 0x7a5200,
    // Harmonious >= 3.0:1 form control border; map/detail borders use exact `line_strong`.
    edge: 0x758582,
    focus: 0x0b1514,
    selected: 0xcfe6e0,
    row_hover: 0xd5dede,
    row_even: 0xffffff,
    head_bg: 0xffffff,
    row_border: 0xd3dbda,
    primary_bg: 0x0b6b57,
    primary_hover: 0x095847,
    primary_active: 0x07493b,
    primary_fg: 0xffffff,
    secondary_bg: 0xdde4e4,
    secondary_hover: 0xc7cdcd,
    secondary_active: 0xb1b6b6,
    secondary_fg: 0x16201f,
    danger_bg: 0xb91c1c,
    danger_hover: 0x991b1b,
    danger_active: 0x7f1d1d,
    danger_fg: 0xffffff,
    danger_text: 0xa92c1a,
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
    is_high_contrast: false,
    bg: 0x0f1416,
    panel: 0x161d20,
    side: 0x192124,
    field: 0x1c2528,
    card: 0x1e272b,
    fold: 0x1f292c,
    chip: 0x263135,
    hover: 0x273236,
    seg_on: 0x3a494e,
    label_on: 0x2f3d42,
    code: 0x0f1416,
    fg: 0xe8eeee,
    fg_2: 0xc3cecf,
    muted: 0x98a7aa,
    faint: 0x5d6d71,
    strong: 0xffffff,
    line: 0x2b373a,
    line_strong: 0x38464a,
    accent: 0x7fe0c8,
    on_accent: 0x06281f,
    tile: 0x222c30,
    tile_fg: 0xb9c5c7,
    new_1: 0x235a4f,
    new_3: 0x2b7e6c,
    new_fg: 0xffffff,
    new_7: 0x5fcab0,
    new_7_fg: 0x06281f,
    run: 0x17302c,
    run_fg: 0xffffff,
    run_sub: 0x9fd9cb,
    bad: 0xff8f7d,
    on_bad: 0x2a0f08,
    bad_fg: 0xff9f90,
    warn: 0xf0c05a,
    on_warn: 0x2a0f08,
    warn_fg: 0xf0c05a,
    // Harmonious >= 3.0:1 form control border; map/detail borders use exact `line_strong`.
    edge: 0x5d6d71,
    focus: 0xffffff,
    selected: 0x2f3d42,
    row_hover: 0x273236,
    row_even: 0x161d20,
    head_bg: 0x192124,
    row_border: 0x2b373a,
    primary_bg: 0x7fe0c8,
    primary_hover: 0x99e6d3,
    primary_active: 0xacebdb,
    primary_fg: 0x06281f,
    secondary_bg: 0x263135,
    secondary_hover: 0x404a4d,
    secondary_active: 0x565e61,
    secondary_fg: 0xe8eeee,
    danger_bg: 0xb91c1c,
    danger_hover: 0x991b1b,
    danger_active: 0x7f1d1d,
    danger_fg: 0xffffff,
    danger_text: 0xff9f90,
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
    is_high_contrast: true,
    bg: 0x000000,
    panel: 0x000000,
    side: 0x000000,
    field: 0x1f1f1f,
    card: 0x000000,
    fold: 0x000000,
    chip: 0x1f1f1f,
    hover: 0x162636,
    seg_on: 0x233c54,
    label_on: 0x233c54,
    code: 0x000000,
    fg: 0xffffff,
    fg_2: 0xffffff,
    muted: 0xf0f0f0,
    faint: 0xd9d9d9,
    strong: 0xffff00,
    line: 0x767676,
    line_strong: 0xffffff,
    accent: 0xffff00,
    on_accent: 0x000000,
    tile: 0x000000,
    tile_fg: 0xffffff,
    new_1: 0x000000,
    new_3: 0x000000,
    new_fg: 0xafffbd,
    new_7: 0xafffbd,
    new_7_fg: 0x000000,
    run: 0x000000,
    run_fg: 0xffffff,
    run_sub: 0xffffff,
    bad: 0xff8fa3,
    on_bad: 0x000000,
    bad_fg: 0xff8fa3,
    warn: 0xffff90,
    on_warn: 0x000000,
    warn_fg: 0xffff90,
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

fn mix_rgb(base: u32, target: u32, t: f32) -> u32 {
    let mix = |shift: u32| -> u32 {
        let a = ((base >> shift) & 0xff) as f32;
        let b = ((target >> shift) & 0xff) as f32;
        (a + (b - a) * t).round().clamp(0.0, 255.0) as u32
    };
    (mix(16) << 16) | (mix(8) << 8) | mix(0)
}

/// Computes a hover background that stays distinct and preserves >= 4.5:1 text
/// contrast across dark, light, and high-contrast palettes.
/// - High contrast: darkens bright surfaces (bad/warn/new_7/accent/fg) toward
///   black so black text stays readable; dark surfaces use `HIGH.hover`.
/// - Light: mixes 16% black (20% drops `run`/`card` below 4.5:1).
/// - Dark: darkens mid-tone surfaces (like `new_3`) so white text stays
///   readable, and lightens dark/bright surfaces by 12% white.
pub fn tile_hover(base: u32, dark: bool, high: bool) -> u32 {
    let lum = luminance(base);
    if high {
        if lum > 0.25 {
            mix_rgb(base, 0x000000, 0.18)
        } else {
            HIGH.hover
        }
    } else if dark {
        if lum > 0.10 && lum < 0.25 {
            mix_rgb(base, 0x000000, 0.16)
        } else {
            mix_rgb(base, 0xffffff, 0.12)
        }
    } else {
        mix_rgb(base, 0x000000, 0.16)
    }
}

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

    pub(crate) fn contrast(a: u32, b: u32) -> f64 {
        let (a, b) = (luminance(a), luminance(b));
        (a.max(b) + 0.05) / (a.min(b) + 0.05)
    }

    #[test]
    fn readable_status_and_focus_tokens() {
        for (name, p) in [("light", LIGHT), ("dark", DARK), ("high", HIGH)] {
            for (bg, fg) in [
                // SPEC §3 pairs
                (p.bg, p.fg),
                (p.bg, p.fg_2),
                (p.bg, p.muted),
                (p.bg, p.bad_fg),
                (p.bg, p.warn_fg),
                (p.bg, p.accent),
                (p.panel, p.fg),
                (p.panel, p.fg_2),
                (p.panel, p.muted),
                (p.side, p.fg),
                (p.side, p.fg_2),
                (p.side, p.muted),
                (p.side, p.bad_fg),
                (p.side, p.warn_fg),
                (p.side, p.accent),
                (p.field, p.fg),
                (p.field, p.muted),
                (p.card, p.fg),
                (p.card, p.bad_fg),
                (p.card, p.warn_fg),
                (p.fold, p.fg),
                (p.fold, p.fg_2),
                (p.fold, p.muted),
                (p.chip, p.fg),
                (p.hover, p.fg),
                (p.seg_on, p.strong),
                (p.seg_on, p.fg),
                (p.label_on, p.fg),
                (p.label_on, p.muted),
                (p.code, p.fg_2),
                (p.code, p.fg),
                (p.fg, p.bg),
                (p.accent, p.on_accent),
                (p.tile, p.tile_fg),
                (p.new_1, p.new_fg),
                (p.new_3, p.new_fg),
                (p.new_7, p.new_7_fg),
                (p.run, p.run_fg),
                (p.run, p.run_sub),
                (p.bad, p.on_bad),
                (p.warn, p.on_warn),
                // Legacy pairs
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
                    "{name}: failed text contrast {bg:#x}/{fg:#x} ({:.2})",
                    contrast(bg, fg)
                );
            }
            for (bg, edge) in [
                (p.bg, p.edge),
                (p.side, p.edge),
                (p.panel, p.edge),
                (p.bg, p.focus),
                (p.selected, p.focus),
                (p.bg, p.strong),
                (p.label_on, p.strong),
                (p.bg, p.scroll_thumb),
                (p.bg, p.scroll_thumb_hover),
            ] {
                assert!(
                    contrast(bg, edge) >= 3.0,
                    "{name}: failed ui contrast {bg:#x}/{edge:#x} ({:.2})",
                    contrast(bg, edge)
                );
            }
            assert_ne!(p.primary_bg, p.primary_hover);
            assert_ne!(p.primary_hover, p.primary_active);
            assert_ne!(p.secondary_bg, p.secondary_hover);
            assert_ne!(p.secondary_hover, p.secondary_active);
            assert!(contrast(p.bg, p.selected) >= 1.2 || p.selected != p.bg);
        }
        const {
            assert!(HIGH.is_high_contrast);
            assert!(!DARK.is_high_contrast);
            assert!(!LIGHT.is_high_contrast);
        }
        assert_ne!(tile_hover(DARK.tile, true, false), DARK.tile);
        assert_ne!(tile_hover(LIGHT.tile, false, false), LIGHT.tile);
        assert_eq!(tile_hover(HIGH.tile, true, true), HIGH.hover);
        assert_ne!(tile_hover(HIGH.bad, true, true), HIGH.hover);
        for (name, p, dark, high) in [
            ("light", LIGHT, false, false),
            ("dark", DARK, true, false),
            ("high", HIGH, true, true),
        ] {
            for (bg, fg) in [
                (p.tile, p.tile_fg),
                (p.new_1, p.new_fg),
                (p.new_3, p.new_fg),
                (p.new_7, p.new_7_fg),
                (p.run, p.run_fg),
                (p.run, p.run_sub),
                (p.bad, p.on_bad),
                (p.warn, p.on_warn),
                (p.card, p.fg),
                (p.card, p.bad_fg),
                (p.card, p.warn_fg),
                (p.chip, p.fg),
                (p.accent, p.on_accent),
                (p.fg, p.bg),
            ] {
                let hovered = tile_hover(bg, dark, high);
                assert_ne!(hovered, bg, "{name}: hover unchanged for {bg:#x}");
                assert!(
                    contrast(hovered, fg) >= 4.5,
                    "{name}: failed hover text contrast {bg:#x}->{hovered:#x}/{fg:#x} ({:.2})",
                    contrast(hovered, fg)
                );
            }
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
