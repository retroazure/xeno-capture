//! Persisted choices, provider selection, GPU quality and resolution. A saved
//! mode is an ID, not a row number. Rows 4.. map past four retired IDs.
pub(crate) const HEIGHTS: [i32; 9] = [0, 720, 1080, 1440, 2160, 2880, 3456, 4032, 4320];
const FACTORS: [i32; 30] = [
    1, 2, 3, 4, 1, 1, 1, 1, 5, 6, 7, 8, 2, 2, 2, 3, 2, 3, 4, 6, 2, 3, 4, 5, 6, 7, 8, 2, 2, 1,
];

#[unsafe(no_mangle)]
pub(crate) extern "system" fn xeno_index(id: i32) -> i32 {
    match id {
        0..=3 => id,
        8..=29 => id - 4,
        _ => 0,
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_mode(index: i32) -> i32 {
    match index {
        0..=3 => index,
        4..=25 => index + 4,
        _ => 0,
    }
}
#[unsafe(no_mangle)]
pub(crate) extern "system" fn xeno_multiplier(id: i32) -> i32 {
    FACTORS.get(id as usize).copied().unwrap_or(1)
}
#[unsafe(no_mangle)]
pub(crate) extern "system" fn xeno_quality(quality: i32, step: i32, factor: i32) -> i32 {
    let central = step == factor.saturating_add(1) / 2;
    match quality {
        1..=3 => quality,
        4 | 5 if central => 3,
        4 => 2,
        6 if central => 2,
        5 | 6 => 1,
        _ => 0,
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_fit_display(period: i64, hz: f64, ceiling: i32) -> i32 {
    if !hz.is_finite() {
        return 1;
    }
    let slots = period as f64 * hz / 10_000_000.0;
    let mut best = 1;
    for factor in (2..=ceiling.min(8)).rev() {
        let refreshes = slots / factor as f64;
        if refreshes < 0.99 {
            continue;
        }
        if best == 1 {
            best = factor
        }
        if (refreshes - refreshes.round_ties_even()).abs() <= 0.015 {
            return factor;
        }
    }
    best
}
#[unsafe(no_mangle)]
extern "system" fn xeno_can_generate(
    period: i64,
    hz: f64,
    width: i32,
    height: i32,
    factor: i32,
) -> i32 {
    i32::from(
        (2..=8).contains(&factor)
            && (80000..=700000).contains(&period)
            && hz > 1.0
            && hz.is_finite()
            && 10_000_000.0 * factor as f64 / period as f64 <= hz + 1.1_f64.max(hz * 0.01)
            && width > 0
            && height > 0
            && width as i64 * height as i64 <= 1920 * 1080,
    )
}
#[unsafe(no_mangle)]
extern "system" fn xeno_fallback(period: i64, hz: f64, sync: i32) -> i32 {
    let slots = period as f64 * hz / 10_000_000.0;
    let even = |factor: f64| {
        let n = slots / factor;
        n >= 0.98 && (n - n.round_ties_even()).abs() < 0.02
    };
    if sync != 0 && even(2.0) && !even(3.0) {
        2
    } else {
        3
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_lead(period: i64, factor: i32, analysis_ms: f64) -> i64 {
    let maximum = (period / (2 * factor.max(1) as i64)).clamp(10000, 40000);
    (analysis_ms * 10000.0 + 2500.0).clamp(10000.0, maximum as f64) as i64
}
#[unsafe(no_mangle)]
pub(crate) extern "system" fn xeno_missed(now: i64, due: i64, period: i64, factor: i32) -> i32 {
    if !(1..=8).contains(&factor) {
        return 0;
    }
    let interval = period / factor as i64;
    let late = now.saturating_sub(due);
    if interval <= 0 || late <= interval.saturating_mul(9) / 10 {
        return 0;
    }
    (late.saturating_add(interval / 10) / interval).min(factor as i64) as i32
}
#[derive(Default)]
#[repr(C)]
struct Load {
    samples: i32,
    replaced: i32,
}
#[unsafe(no_mangle)]
extern "system" fn xeno_load(state: &mut Load, replaced: i32, capture: i64, content: i64) -> i32 {
    if capture != content {
        *state = Load::default();
        return 0;
    }
    state.samples += 1;
    state.replaced += i32::from(replaced != 0);
    if state.samples < 12 {
        return 0;
    }
    let overloaded = state.replaced >= 4;
    *state = Load::default();
    i32::from(overloaded)
}
#[repr(C)]
struct HighRate {
    start: i64,
    accepted: i32,
    short: i32,
}
#[unsafe(no_mangle)]
extern "system" fn xeno_rate(state: &mut HighRate, now: i64, period: i64, factor: i32) {
    if state.short >= 2 {
        return;
    }
    if state.start == 0 {
        state.start = now;
        return;
    }
    state.accepted = state.accepted.saturating_add(1);
    let elapsed = now.saturating_sub(state.start);
    if elapsed < 5_000_000 {
        return;
    }
    state.short = if state.accepted as f64 * (period as f64) < elapsed as f64 * 0.9 * factor as f64
    {
        state.short + 1
    } else {
        0
    };
    state.start = now;
    state.accepted = 0;
}

pub(crate) fn bounded(value: i32, maximum: i32, fallback: i32) -> i32 {
    if (0..=maximum).contains(&value) {
        value
    } else {
        fallback
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_prescale(value: i32) -> i32 {
    match value {
        0..=4 | 50..=90 => value,
        _ => 0,
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_dlss(settings: &mut [i32; 7]) {
    let [model, target, quality, scaling, generation, dlaa, prescale] = *settings;
    *settings = [
        bounded(model, 2, 0),
        bounded(target, 6, 0),
        bounded(quality, 3, 0),
        bounded(scaling, 2, 1),
        bounded(generation, 2, 0),
        bounded(dlaa, 8, 0),
        xeno_prescale(prescale),
    ];
}
#[unsafe(no_mangle)]
extern "system" fn xeno_ai(settings: &mut [i32; 7]) {
    let [height, quality, model, prescale, second, tier, streaming] = *settings;
    let level = |n: i32, fallback: i32, stream: bool| {
        let valid = if (1..=4).contains(&n) { n } else { fallback };
        match (stream, valid) {
            (true, 1 | 2) => 2,
            (true, _) => 4,
            _ => valid,
        }
    };
    *settings = [
        if HEIGHTS.contains(&height) { height } else { 0 },
        level(quality, 3, model == 2),
        bounded(model, 5, 0),
        xeno_prescale(prescale),
        if HEIGHTS[3..].contains(&second) {
            second
        } else {
            0
        },
        level(tier, 2, streaming != 0),
        streaming,
    ];
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(C)]
struct Size {
    w: i32,
    h: i32,
}
impl Size {
    fn scaled(self, scale: f64, minimum: Self) -> Self {
        let fit = |n: i32, min: i32| min.max((n as f64 * scale).round_ties_even() as i32);
        Self {
            w: fit(self.w, minimum.w),
            h: fit(self.h, minimum.h),
        }
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_input(src: Size, prescale: i32) -> Size {
    let Size { w, h } = src;
    if w <= 0 || h <= 0 {
        return src;
    }
    let height = match prescale {
        1 => 720.0,
        2 => 900.0,
        3 => 1080.0,
        4 => 1440.0,
        _ => 0.0,
    };
    let scale = if height > 0.0 {
        (height / w.min(h) as f64).min(height * 16.0 / (9.0 * w.max(h) as f64))
    } else {
        prescale as f64 / 100.0
    };
    if scale <= 0.0 || scale >= 1.0 {
        return src;
    }
    let even = |n: i32| 2.max((n as f64 * scale + 1e-6) as i32 & !1);
    Size {
        w: even(w),
        h: even(h),
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_target(src: Size, height: i32, vw: f64, vh: f64) -> Size {
    if src.w <= 0 || src.h <= 0 {
        return src;
    }
    let (w, h) = if height == 0 {
        (vw, vh)
    } else {
        (height as f64 * 16.0 / 9.0, height as f64)
    };
    src.scaled((w / src.w as f64).min(h / src.h as f64).max(1.0), src)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_ngx_target(src: Size, fit: Size, target: i32, dlaa: i32) -> Size {
    if src.w <= 0 || src.h <= 0 {
        return src;
    }
    if target == 0 {
        return if dlaa != 0 { src } else { fit };
    }
    let preset = if dlaa != 0 {
        target
    } else {
        target.saturating_add(2)
    };
    let Some(&height) = HEIGHTS.get(preset as usize) else {
        return src;
    };
    if height == 0 {
        return src;
    }
    let width = height * 16 / 9;
    let scale =
        (width as f64 / src.w.max(src.h) as f64).min(height as f64 / src.w.min(src.h) as f64);
    if dlaa != 0 {
        src.scaled(scale, Size { w: 1, h: 1 })
    } else {
        src.scaled(scale.max(1.0), src)
    }
}

#[repr(C)]
struct Playback {
    multiplier: i32,
    target: i32,
    recovery: i32,
    warp: i32,
    pace: i32,
    steady: i32,
    refresh: i32,
}

// Keep the user's choice independent of the current pair. The source path
// remains available during GPU cooldown and through the entry animation.
#[unsafe(no_mangle)]
extern "system" fn xeno_playback(
    id: i32,
    sync: i32,
    steady: i32,
    fullscreen: i32,
    animating: i32,
    available: i32,
) -> Playback {
    let multiplier = xeno_multiplier(id);
    let target = match id {
        4 => 60,
        5 => 120,
        6 => 180,
        _ => 0,
    };
    let recovery = id == 7;
    let warp = id == 29;
    let pace = (id == 0 || recovery) && sync != 0;
    let refresh = available != 0 && (multiplier > 1 || target > 0 || recovery || warp || pace);
    Playback {
        multiplier,
        target,
        recovery: recovery.into(),
        warp: warp.into(),
        pace: pace.into(),
        steady: (pace && fullscreen != 0 && steady != 0 && animating == 0).into(),
        refresh: refresh.into(),
    }
}

#[unsafe(no_mangle)]
extern "system" fn xeno_prediction(
    period: i64,
    hz: f64,
    target: i32,
    recovery: i32,
    warp: i32,
) -> i64 {
    if warp != 0 {
        if !(80000..=700000).contains(&period) || !hz.is_finite() || hz < 50.0 {
            return 0;
        }
        let interval = (10_000_000.0 / hz.min(240.0)).round_ties_even() as i64;
        return if interval <= 166667.min(period * 4 / 5) {
            interval
        } else {
            0
        };
    }
    if recovery != 0 {
        return if crate::clock::headroom(hz, period) {
            period
        } else {
            0
        };
    }
    if target <= 0 || hz <= 1.0 || !(80000..=700000).contains(&period) {
        return 0;
    }
    let interval = (10_000_000.0 / hz.min(target as f64)).round_ties_even() as i64;
    if period >= interval + interval / 4 {
        interval
    } else {
        0
    }
}

#[repr(C)]
struct Selection {
    factor: i32,
    active: i32,
    reset: i32,
    reduce: i32,
}

#[unsafe(no_mangle)]
extern "system" fn xeno_select(
    id: i32,
    period: i64,
    hz: f64,
    width: i32,
    height: i32,
    ready: i32,
    changed: i32,
    overloaded: i32,
) -> Selection {
    let factor = if matches!(id, 12 | 28) {
        xeno_fit_display(period, hz, 8).max(2)
    } else {
        xeno_multiplier(id)
    };
    let active = ready != 0 && xeno_can_generate(period, hz, width, height, factor) != 0;
    let reset = changed != 0 || !active;
    Selection {
        factor,
        active: active.into(),
        reset: reset.into(),
        reduce: (!reset && overloaded != 0).into(),
    }
}

#[unsafe(no_mangle)]
pub(crate) extern "system" fn xeno_reduce(
    current: i32,
    period: i64,
    hz: f64,
    dlss: i32,
    sync: i32,
) -> i32 {
    match current {
        3 => 2,
        5.. => xeno_fit_display(period, hz, if dlss != 0 { 4 } else { current - 1 }).max(2),
        _ => xeno_fallback(period, hz, sync),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn provider_selection_and_cooldown() {
        let off = xeno_playback(0, 1, 1, 1, 0, 1);
        assert_eq!(
            (off.multiplier, off.pace, off.steady, off.refresh),
            (1, 1, 1, 1)
        );
        assert_eq!(xeno_playback(29, 1, 1, 1, 0, 1).warp, 1);
        assert_eq!(xeno_prediction(166667, 240.0, 0, 0, 1), 41667);
        let qhd = xeno_select(28, 166667, 180.0, 1920, 1080, 1, 0, 1);
        assert_eq!(
            (qhd.factor, qhd.active, qhd.reset, qhd.reduce),
            (3, 1, 0, 1)
        );
        let blocked = xeno_select(21, 166667, 120.0, 1920, 1080, 1, 0, 1);
        assert_eq!((blocked.active, blocked.reset, blocked.reduce), (0, 1, 0));
        assert_eq!(xeno_reduce(3, 166667, 180.0, 0, 1), 2);
    }
    #[test]
    fn settings_round_trip() {
        for n in 0..26 {
            assert_eq!(xeno_index(xeno_mode(n)), n)
        }
        for id in [-1, 4, 5, 6, 7, 30, i32::MAX] {
            assert_eq!(xeno_index(id), 0)
        }
        let mut a = [9, -1, 50, 5, 9, 10, 49];
        xeno_dlss(&mut a);
        assert_eq!(a, [0, 0, 0, 1, 0, 0, 0]);
        assert_eq!(xeno_multiplier(29), 1);
    }
    #[test]
    fn native_and_portrait() {
        let src = Size { w: 1080, h: 1920 };
        assert_eq!(xeno_ngx_target(src, src, 0, 1), src);
        assert_eq!(xeno_ngx_target(src, src, 1, 1), Size { w: 720, h: 1280 });
        assert_eq!(xeno_ngx_target(src, src, 1, 0), Size { w: 1440, h: 2560 });
        assert_eq!(xeno_input(src, 50), Size { w: 540, h: 960 });
    }
    #[test]
    fn phase_and_overload() {
        assert_eq!(xeno_fit_display(166667, 240.0, 8), 4);
        assert_eq!(xeno_fit_display(166833, 180.0, 8), 3);
        assert_eq!(xeno_quality(5, 2, 3), 3);
        assert_eq!(xeno_quality(5, 1, 3), 1);
        let mut load = Load::default();
        for n in 0..12 {
            assert_eq!(xeno_load(&mut load, 1, 166667, 333334), 0);
            assert_eq!(load.samples, 0);
            assert_eq!(xeno_missed(n, 0, 166667, 3), 0)
        }
    }
}
