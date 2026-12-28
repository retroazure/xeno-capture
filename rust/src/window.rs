//! Shared motion curves in screen coordinates. Window clipping, animation
//! callbacks and DXGI presentation all sample the same pose.
const DURATION: f64 = 3_400_000.0;
fn smooth(p: f64) -> f64 {
    p * p * (3.0 - 2.0 * p)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_scale(elapsed: i64) -> f32 {
    let p = (elapsed as f64 / DURATION).clamp(0.0, 1.0);
    if p < 0.68 {
        let r = 1.0 - p / 0.68;
        (0.994 - 0.414 * r * r * r) as f32
    } else if p < 0.84 {
        (0.994 - 0.019 * smooth((p - 0.68) / 0.16)) as f32
    } else {
        (0.975 + 0.025 * smooth((p - 0.84) / 0.16)) as f32
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_next_pose(now: i64, interval: i64, previous: i64, paused: &mut i64) -> i64 {
    if previous == 0 {
        return now;
    }
    let step = 90000.max(interval.saturating_mul(3) / 2);
    let late = now
        .saturating_sub(*paused)
        .saturating_sub(previous)
        .saturating_sub(step);
    if late > 0 {
        *paused = 600000.min(paused.saturating_add(late))
    }
    now.saturating_sub(*paused)
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
struct Rect {
    x: i32,
    y: i32,
    w: i32,
    h: i32,
}
#[repr(C)]
struct Pose {
    window: Rect,
    clip: Rect,
    diameter: i32,
    complete: i32,
}
#[unsafe(no_mangle)]
extern "system" fn xeno_dock(
    window: Rect,
    start: Rect,
    target: Rect,
    diameter: i32,
    fixed: i32,
    elapsed: i64,
) -> Pose {
    let p = (elapsed as f64 / DURATION).clamp(0.0, 1.0);
    let t = (p / 0.82).min(1.0);
    let ease = t * t * t * (20.0 + t * (-45.0 + t * (36.0 - 10.0 * t)));
    let settle = smooth((p - 0.82).max(0.0) / (1.0 - 0.82));
    let inset = 0.008 * ease * (1.0 - settle);
    let blend = |a: i32, b: i32| (a as f64 + (b as f64 - a as f64) * ease).round_ties_even() as i32;
    let dx = (target.w as f64 * inset).round_ties_even() as i32;
    let dy = (target.h as f64 * inset).round_ties_even() as i32;
    let x = blend(start.x, target.x) + dx;
    let y = blend(start.y, target.y) + dy;
    let w = blend(start.x + start.w, target.x + target.w) - dx - x;
    let h = blend(start.y + start.h, target.y + target.h) - dy - y;
    let outer = if fixed != 0 {
        window
    } else {
        let (cw, ch) = (window.w.max(target.w), window.h.max(target.h));
        Rect {
            x: x - (cw - w) / 2,
            y: y - (ch - h) / 2,
            w: cw,
            h: ch,
        }
    };
    let clip = Rect {
        x: x - outer.x,
        y: y - outer.y,
        w,
        h,
    };
    let round = (std::f64::consts::PI * p).sin();
    Pose {
        window: outer,
        clip,
        diameter: (diameter as f64 * (1.0 - ease) + 64.0 * round * round).round_ties_even() as i32,
        complete: i32::from(p >= 1.0),
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_viewport(area: Rect, w: i32, h: i32, out: &mut [f32; 6]) {
    let scale = (area.w as f32 / w as f32).min(area.h as f32 / h as f32);
    let (width, height) = (w as f32 * scale, h as f32 * scale);
    *out = [
        area.x as f32 + (area.w as f32 - width) / 2.0,
        area.y as f32 + (area.h as f32 - height) / 2.0,
        width,
        height,
        0.0,
        1.0,
    ]
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_preview_landing() {
        let screen = Rect {
            x: 0,
            y: 0,
            w: 2560,
            h: 1440,
        };
        for x in [-1542, 323] {
            let target = Rect {
                x,
                y: 144,
                w: 887,
                h: 502,
            };
            let pose = xeno_dock(screen, screen, target, 24, i32::from(x > 0), 3400000);
            assert_eq!(pose.complete, 1);
            assert_eq!(pose.diameter, 0);
            assert_eq!(pose.window.x + pose.clip.x, target.x);
            assert_eq!(pose.window.y + pose.clip.y, target.y);
            assert_eq!((pose.clip.w, pose.clip.h), (target.w, target.h));
        }
    }
}
