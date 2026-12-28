//! Decision rules shared between providers. No simulated interpolation is
//! reported as a successful SDK call. Ambiguous motion stays on real images.
#[repr(C)]
#[derive(Default)]
struct Statistics {
    changed: u32,
    large: u32,
    sum: u32,
    samples: u32,
    active: u32,
    trusted: u32,
    generated: u32,
}
#[repr(C)]
struct Decision {
    confidence: f64,
    kind: i32,
    pause: i32,
}
#[repr(C)]
struct Budget {
    samples: i32,
    overruns: i32,
}
const _: () = assert!(size_of::<Statistics>() == 28 && size_of::<Decision>() == 16);

#[unsafe(no_mangle)]
extern "system" fn xeno_motion(
    s: &Statistics,
    budget: &mut Budget,
    period: i64,
    cost: f64,
    hardware: i32,
    capped: i32,
    pan: i32,
    unlimited: i32,
) -> Decision {
    let confidence = if pan != 0 {
        1.0
    } else if s.active == 0 {
        0.0
    } else {
        s.trusted as f64 / s.active as f64
    };
    let mean = s.sum as f64 / (s.samples.max(1) as f64 * 4095.0);
    let still = pan == 0
        && (s.changed == 0 || (hardware == 0 && mean < if capped != 0 { 0.00005 } else { 0.001 }));
    let cut = (mean > 0.35 && s.large as f64 > s.samples as f64 * 0.8)
        || (mean > 0.12 && confidence < 0.15);
    let threshold = if hardware != 0 {
        0.2
    } else if capped != 0 {
        0.35
    } else {
        0.75
    };
    let kind = if still {
        1
    } else if cut {
        2
    } else if pan == 0 && (s.active == 0 || confidence < threshold) {
        3
    } else {
        0
    };
    let limit = if hardware != 0 {
        10.0_f64.min(period as f64 / 20000.0)
    } else {
        6.0_f64.min(period as f64 / 40000.0)
    };
    if unlimited == 0 {
        budget.samples = budget.samples.saturating_add(1)
    }
    budget.overruns = if unlimited == 0 && budget.samples > 3 && cost > limit {
        budget.overruns.saturating_add(1)
    } else {
        0
    };
    Decision {
        confidence,
        kind,
        pause: i32::from(budget.overruns >= 3),
    }
}

#[unsafe(no_mangle)]
extern "system" fn xeno_unsafe_motion(
    changed: u32,
    generated: u32,
    pixels: u32,
    multiplier: i32,
    hardware: i32,
) -> i32 {
    let enough = if multiplier >= 4 {
        generated as u64 >= changed as u64 * 2
    } else {
        hardware != 0 && changed <= pixels / 5 && generated as u64 >= changed as u64 * 4
    };
    i32::from(changed > pixels / 8 && !enough)
}

#[repr(C)]
struct Preset {
    generation: i32,
    duplicates: i32,
    sync: i32,
    steady: i32,
}

pub(crate) const CONSOLE_30: i32 = 4;

#[unsafe(no_mangle)]
extern "system" fn xeno_preset(id: i32) -> Preset {
    if id == CONSOLE_30 {
        return Preset {
            generation: 20, // Vfg2x
            duplicates: 2,  // HalfRate
            sync: 1,
            steady: 0,
        };
    }
    let sync = i32::from(id != 1);
    Preset {
        generation: 0,
        duplicates: sync,
        sync,
        steady: i32::from(id == 3),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn playback_presets_keep_their_ids_and_timing() {
        let expected = [(0, 0, 0, 0), (0, 1, 1, 0), (0, 1, 1, 1), (20, 2, 1, 0)];
        for (index, settings) in expected.into_iter().enumerate() {
            let p = xeno_preset(index as i32 + 1);
            assert_eq!((p.generation, p.duplicates, p.sync, p.steady), settings);
        }
    }

    #[test]
    fn cuts_stills_and_overload() {
        let mut budget = Budget {
            samples: 0,
            overruns: 0,
        };
        let mut s = Statistics::default();
        assert_eq!(
            xeno_motion(&s, &mut budget, 166667, 0.0, 1, 0, 0, 0).kind,
            1
        );
        s.changed = 150;
        s.samples = 150;
        s.large = 150;
        s.sum = 150 * 4095;
        assert_eq!(
            xeno_motion(&s, &mut budget, 166667, 0.0, 1, 0, 0, 0).kind,
            2
        );
        s.sum = 150;
        s.large = 1;
        assert_eq!(
            xeno_motion(&s, &mut budget, 166667, 0.0, 1, 0, 0, 0).kind,
            3
        );
        s.active = 120;
        s.trusted = 103;
        for i in 0..3 {
            let d = xeno_motion(&s, &mut budget, 166667, 10.0, 1, 0, 0, 0);
            assert_eq!(d.kind, 0);
            assert_eq!(d.pause, i32::from(i == 2));
        }
        assert_eq!(xeno_unsafe_motion(180, 720, 1000, 3, 1), 0);
        assert_eq!(xeno_unsafe_motion(180, 719, 1000, 3, 1), 1);
    }
}
