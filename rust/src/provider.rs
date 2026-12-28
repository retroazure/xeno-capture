//! Vendor model choice and delivery feedback. Media times use 100 ns units.
use crate::policy::xeno_quality;

#[derive(Default)]
#[repr(C)]
struct Pressure {
    since: i64,
    previous: i64,
    samples: u32,
    attempts: u32,
    replacements: u32,
}
#[repr(C)]
struct Model {
    index: i32,
    mask: i32,
    flow: i32,
}
const _: () = assert!(size_of::<Pressure>() == 32 && size_of::<Model>() == 12);

#[unsafe(no_mangle)]
extern "system" fn xeno_model(quality: i32, step: i32, factor: i32, flow: i32) -> Model {
    let index = |phase| match xeno_quality(quality, phase, factor) {
        1 => 0,
        3 => 2,
        _ => 1,
    };
    let mask = (1 << index(1)) | (1 << index(factor.saturating_add(1) / 2));
    Model {
        index: index(step),
        mask,
        flow: if mask & 2 != 0 && matches!(flow, 720 | 864 | 1080) {
            flow
        } else {
            540
        },
    }
}

#[unsafe(no_mangle)]
extern "system" fn xeno_limit(
    s: &mut Pressure,
    current: i32,
    period: i64,
    hz: f64,
    dlss: i32,
    sync: i32,
    sustained: i32,
) -> i32 {
    let next = crate::policy::xeno_reduce(current, period, hz, dlss, sync);
    xeno_reduced(s);
    // Two consecutive short throughput windows on a one-flip-per-refresh
    // display are stronger evidence than a burst of overwritten captures.
    // Avoid re-entering the same overload every 2.5 seconds. A change to
    // source, display or generation settings clears this history.
    if current == 4
        && next == 2
        && sync != 0
        && sustained != 0
        && crate::clock::refresh_interval(period, hz) == 4
    {
        s.attempts = s.attempts.max(3);
    }
    next
}

// Only observe distinct, motion-eligible pairs after the provider has
// actually started. A slow readback alone is not proof of GPU overload.
#[unsafe(no_mangle)]
extern "system" fn xeno_recover_delivery(
    misses: &mut u32,
    delivered: i32,
    losing_input: i32,
    high_vfg: i32,
    heavy_sr: i32,
) -> i32 {
    if delivered >= 0 {
        *misses = ((*misses << 1) | u32::from(delivered == 0)) & 0xfff;
    }
    if losing_input == 0 && misses.count_ones() < 4 {
        return 0;
    }
    *misses = 0;
    if high_vfg != 0 {
        1
    } else if heavy_sr != 0 {
        2
    } else {
        0
    }
}

// Debt comes from late DXGI slots, not the age of an HDMI timestamp.
// Two late waits trigger earlier preparation. On-time delivery drains the
// debt. The latest-capture path still handles a whole missed pair.
pub(crate) fn xeno_source_due(
    debt: &mut i32,
    now: i64,
    arrival: i64,
    due: i64,
    period: i64,
    interval: i64,
) -> i32 {
    if arrival <= 0 || period <= 0 || interval <= 0 {
        return 0;
    }
    let late = now.saturating_sub(due);
    let age = now.saturating_sub(arrival);
    if late > interval / 4 {
        *debt = debt.saturating_add(2).min(8);
    } else {
        *debt = debt.saturating_sub(1).max(0);
    }
    let urgent = age >= period - period / 4 && late > interval / 4;
    let congested = *debt >= 4 && late > interval / 8 && age >= period / 2;
    i32::from(late < period - interval / 10 && (urgent || congested))
}

#[unsafe(no_mangle)]
extern "system" fn xeno_capture_pressure(
    s: &mut Pressure,
    active: i32,
    replaced: i32,
    debt: i32,
) -> i32 {
    // A non-overlapping window can hide a burst that straddles its boundary.
    // Count actual overwritten capture packets only. Rate-converted streams,
    // startup, layout motion and isolated misses must never trigger this.
    if active == 0 {
        s.replacements = 0;
        return 0;
    }
    s.replacements = ((s.replacements << 1) | u32::from(replaced != 0)) & 0xff;
    let lost = s.replacements.count_ones();
    if lost >= 3 || (lost >= 2 && debt >= 4) {
        s.replacements = 0;
        return 1;
    }
    0
}

#[unsafe(no_mangle)]
extern "system" fn xeno_reduced(s: &mut Pressure) {
    *s = Pressure {
        attempts: s.attempts.saturating_add(1).min(4),
        ..Pressure::default()
    };
}

// A retry that immediately stalls repeatedly on a saturated GPU needs
// more breathing room. A single stall keeps the normal two-second retry.
// Times are measured relative to the previous restart, excluding the pause.
#[unsafe(no_mangle)]
extern "system" fn xeno_vfg_pause(now: i64, previous_end: i64, level: &mut u32) -> i64 {
    let active = now.saturating_sub(previous_end);
    *level = if previous_end > 0 && (0..25_000_000).contains(&active) {
        level.saturating_add(1).min(2)
    } else {
        0
    };
    now.saturating_add(20_000_000_i64 << *level)
}

// The requested multiplier gets another trial only after a sustained run
// at the reduced rate, with no pending replacements or duplicate output.
// Back off when the same display keeps failing the higher rate.
#[unsafe(no_mangle)]
extern "system" fn xeno_delivery(
    s: &mut Pressure,
    now: i64,
    period: i64,
    factor: i32,
    missed: i32,
) {
    let interval = period / factor.max(1) as i64;
    let gap = now.saturating_sub(s.previous);
    if missed != 0 || interval <= 0 || gap <= 0 || gap > interval.saturating_mul(7) / 4 {
        s.since = 0;
        s.samples = 0;
    } else if s.since == 0 {
        s.since = now;
    } else {
        s.samples = s.samples.saturating_add(1);
        let elapsed = now.saturating_sub(s.since);
        if elapsed > 5_000_000
            && (s.samples as i64).saturating_mul(interval) < elapsed - elapsed / 40
        {
            s.since = now;
            s.samples = 0;
        }
    }
    s.previous = now;
}

#[unsafe(no_mangle)]
extern "system" fn xeno_retry(s: &mut Pressure) -> i32 {
    let required = 25_000_000_i64 << s.attempts.saturating_sub(1).min(3);
    if s.since == 0 || s.previous.saturating_sub(s.since) < required {
        return 0;
    }
    s.since = 0;
    s.samples = 0;
    1
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn recovery_needs_delivery_evidence_and_preserves_the_requested_rate() {
        let mut missed = 0;
        for i in 0..100 {
            assert_eq!(
                xeno_recover_delivery(&mut missed, i32::from(i % 6 != 0), 0, 1, 1),
                0
            );
        }
        missed = 0;
        for _ in 0..3 {
            assert_eq!(xeno_recover_delivery(&mut missed, 0, 0, 1, 1), 0);
            assert_eq!(xeno_recover_delivery(&mut missed, -1, 0, 1, 1), 0);
        }
        assert_eq!(xeno_recover_delivery(&mut missed, 0, 0, 1, 1), 1);
        assert_eq!(missed, 0);
        assert_eq!(xeno_recover_delivery(&mut missed, -1, 1, 0, 1), 2);
        assert_eq!(xeno_recover_delivery(&mut missed, -1, 1, 0, 0), 0);
    }
    #[test]
    fn limits_only_rapid_vfg_retries() {
        let mut level = 0;
        let mut end = 0;
        for seconds in [2, 4, 8, 8] {
            let now = end + 1_000_000;
            end = xeno_vfg_pause(now, end, &mut level);
            assert_eq!(end - now, seconds * 10_000_000);
        }
        assert_eq!(
            xeno_vfg_pause(end + 25_000_000, end, &mut level),
            end + 45_000_000
        );
        assert_eq!(level, 0);
    }

    #[test]
    fn provider_models_cover_every_phase() {
        for quality in 0..=6 {
            for factor in 2..=8 {
                let first = xeno_model(quality, 1, factor, 720);
                for step in 1..factor {
                    let m = xeno_model(quality, step, factor, 720);
                    assert_eq!(m.mask, first.mask);
                    assert_ne!(m.mask & (1 << m.index), 0);
                    assert_eq!(m.flow, if m.mask & 2 != 0 { 720 } else { 540 });
                }
            }
        }
        assert_eq!(xeno_model(4, 2, 3, 900).flow, 540);
    }

    #[test]
    fn protects_only_late_intermediates() {
        assert_eq!(xeno_source_due(&mut 0, 135000, 1, 100000, 166667, 83333), 1);
        assert_eq!(xeno_source_due(&mut 0, 110000, 1, 100000, 166667, 83333), 0);
        let mut debt = 0;
        assert_eq!(
            xeno_source_due(&mut debt, 135000, 40000, 100000, 166667, 83333),
            0
        );
        assert_eq!(
            xeno_source_due(&mut debt, 135000, 40000, 100000, 166667, 83333),
            1
        );
        assert_eq!(
            xeno_source_due(&mut debt, 300000, 1, 100000, 166667, 83333),
            0
        );
        for _ in 0..8 {
            assert_eq!(
                xeno_source_due(&mut debt, 99000, 1, 100000, 166667, 83333),
                0
            );
        }
        assert_eq!(debt, 0);
    }

    #[test]
    fn burst_requires_real_lost_captures() {
        let mut s = Pressure::default();
        for i in 0..64 {
            assert_eq!(
                xeno_capture_pressure(&mut s, 1, i32::from(i % 8 == 0), 8),
                0
            );
        }
        assert_eq!(xeno_capture_pressure(&mut s, 0, 1, 8), 0);
        assert_eq!(xeno_capture_pressure(&mut s, 1, 1, 6), 0);
        assert_eq!(xeno_capture_pressure(&mut s, 1, 1, 6), 1);
        assert_eq!(xeno_capture_pressure(&mut s, 1, 1, 0), 0);
        assert_eq!(xeno_capture_pressure(&mut s, 1, 1, 0), 0);
        assert_eq!(xeno_capture_pressure(&mut s, 1, 1, 0), 1);
    }

    #[test]
    fn multiplier_retry_requires_sustained_delivery_and_backs_off() {
        let mut s = Pressure::default();
        xeno_reduced(&mut s);
        for i in 1..=600 {
            xeno_delivery(&mut s, i * 83333, 166667, 2, i32::from(i % 120 == 0));
            assert_eq!(xeno_retry(&mut s), 0);
        }
        for i in 601..=905 {
            xeno_delivery(&mut s, i * 83333, 166667, 2, 0);
        }
        assert_eq!(xeno_retry(&mut s), 1);
        assert_eq!(xeno_retry(&mut s), 0);
        xeno_reduced(&mut s);
        for i in 906..=1210 {
            xeno_delivery(&mut s, i * 83333, 166667, 2, 0);
        }
        assert_eq!(xeno_retry(&mut s), 0);
        for i in 1211..=1520 {
            xeno_delivery(&mut s, i * 83333, 166667, 2, 0);
        }
        assert_eq!(xeno_retry(&mut s), 1);
    }
}
