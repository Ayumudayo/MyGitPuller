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
    pub badges: [(u32, u32); 4],
}
const LIGHT: Palette = Palette {
    bg: 0xffffff,
    fg: 0x182026,
    muted: 0x45525b,
    edge: 0x777777,
    focus: 0x005999,
    selected: 0xd1ebff,
    badges: [
        (0xdff5e9, 0x17472b),
        (0xd5edff, 0x12476c),
        (0xffefc7, 0x594209),
        (0xffe1e3, 0x721623),
    ],
};
const DARK: Palette = Palette {
    bg: 0x161d23,
    fg: 0xecf3f8,
    muted: 0xb2c2cc,
    edge: 0x8596a3,
    focus: 0x8ed9ff,
    selected: 0x344d62,
    badges: [
        (0x193b2b, 0xabf3c5),
        (0x193953, 0xb6e4ff),
        (0x4a3917, 0xffe59b),
        (0x512430, 0xffcfda),
    ],
};
const HIGH: Palette = Palette {
    bg: 0,
    fg: 0xffffff,
    muted: 0xf0f0f0,
    edge: 0xffffff,
    focus: 0xffff00,
    selected: 0x233c54,
    badges: [(0, 0xafffbd), (0, 0x8dedff), (0, 0xffff90), (0, 0xffaabc)],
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
}
pub fn apply(name: Option<&str>, cx: &mut App) {
    match name.unwrap_or("system") {
        "light" => Theme::change(ThemeMode::Light, None, cx),
        "dark" | "high-contrast" => Theme::change(ThemeMode::Dark, None, cx),
        _ => Theme::sync_system_appearance(None, cx),
    };
    let t = Theme::global_mut(cx);
    let p = palette(t.is_dark(), name == Some("high-contrast"));
    let c = &mut t.colors;
    c.background = rgb(p.bg).into();
    c.foreground = rgb(p.fg).into();
    c.muted_foreground = rgb(p.muted).into();
    c.border = rgb(p.edge).into();
    c.input = rgb(p.edge).into();
    c.ring = rgb(p.focus).into();
    c.table_active = rgb(p.selected).into();
    c.table_active_border = rgb(p.focus).into();
    c.table_head_foreground = rgb(p.fg).into();
    if name == Some("high-contrast") {
        c.table = rgb(p.bg).into();
        c.table_even = c.table;
        c.table_head = c.table;
        c.primary = rgb(p.focus).into();
        c.primary_foreground = rgb(0).into();
        c.secondary = rgb(0x242424).into();
        c.secondary_foreground = rgb(p.fg).into();
    }
}
#[cfg(test)]
mod tests {
    use super::*;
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
    fn contrast(a: u32, b: u32) -> f64 {
        let (a, b) = (luminance(a), luminance(b));
        (a.max(b) + 0.05) / (a.min(b) + 0.05)
    }
    #[test]
    fn readable_status_and_focus_tokens() {
        for p in [LIGHT, DARK, HIGH] {
            for (bg, fg) in [(p.bg, p.fg), (p.bg, p.muted), (p.selected, p.fg)]
                .into_iter()
                .chain(p.badges)
            {
                assert!(contrast(bg, fg) >= 4.5)
            }
            for (bg, edge) in [(p.bg, p.edge), (p.bg, p.focus), (p.selected, p.focus)] {
                assert!(contrast(bg, edge) >= 3.)
            }
        }
    }
}
