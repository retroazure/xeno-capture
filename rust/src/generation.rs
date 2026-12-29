//! One media clock per preview. Use an epoch plus an integer subframe index
//! to keep fractional source rates exact at every pair boundary.
use crate::clock::{Display, refresh_interval};

#[repr(C)]
#[derive(Default)]
struct Timeline {
    epoch: i64,
    due: i64,
    period: i64,
    lead: i64,
    phase: i32,
}
#[repr(C)]
struct Arrival {
    time: i64,
    deadline: i64,
    last_present: i64,
    period: i64,
    measured: i64,
    hz: f64,
    multiplier: i32,
    reserve: i32,
    synced_vfg_pan: i32,
}
#[derive(Default)]
#[repr(C)]
struct Draw {
    due: i64,
    previous: i64,
    interval: i64,
    draw: i64,
    first: i64,
    hz: f64,
    step: i32,
    multiplier: i32,
    sync: i32,
    vfg: i32,
    verified: i32,
    wait_source: i32,
}
#[derive(Default)]
#[repr(C)]
struct Slot {
    release: i64,
    prepare: i64,
    endpoint_deadline: i64,
    locked_pan: i32,
}
#[repr(C)]
#[derive(Debug, PartialEq, Eq)]
struct Phase {
    release: i64,
    step: i32,
    action: i32,
}
const _: () = assert!(
    size_of::<Timeline>() == 40
        && size_of::<Arrival>() == 64
        && size_of::<Draw>() == 72
        && size_of::<Slot>() == 32
        && size_of::<Phase>() == 16
);

impl Timeline {
    fn start(&mut self, epoch: i64, period: i64, multiplier: i32) {
        self.epoch = epoch;
        self.period = period;
        self.phase = 1;
        self.due = epoch.saturating_add(period / multiplier.max(1) as i64);
    }
    fn advance(&mut self, period: i64, multiplier: i32, steps: i32) {
        let n = multiplier.max(1);
        let pos = self.phase.saturating_sub(1).saturating_add(steps);
        self.epoch = self.epoch.saturating_add((pos / n) as i64 * period);
        self.phase = pos % n + 1;
        self.due = self
            .epoch
            .saturating_add(period * self.phase as i64 / n as i64);
    }
    fn align(&mut self, a: &Arrival) {
        let interval = a.period / a.multiplier.max(1) as i64;
        if interval <= 0 {
            return;
        }
        // CPU analysis excludes CUDA work. Budget the first phase only for
        // verified fullscreen pans with a matching display cadence.
        let measured = match (
            a.synced_vfg_pan,
            a.multiplier,
            refresh_interval(a.period, a.hz),
        ) {
            (1, 2, 3 | 4) => a.measured.max(11_000),
            _ => a.measured,
        };
        self.lead = if measured >= self.lead {
            measured
        } else {
            self.lead + (measured - self.lead) / 4
        };
        let arrival = if a.deadline > 0 && refresh_interval(a.period, a.hz) != 0 {
            a.deadline
        } else {
            a.time
        };
        let desired = arrival
            .saturating_add(self.lead)
            .saturating_add(if a.reserve != 0 { interval } else { 0 });
        if self.period != a.period || desired.abs_diff(self.due) > (interval / 2) as u64 {
            let first = desired.max(a.last_present.saturating_add(interval * 3 / 4));
            self.start(first - interval, a.period, a.multiplier);
        } else {
            let correction = ((desired - self.due) / 8).clamp(-2000, 2000);
            self.epoch = self.epoch.saturating_add(correction);
            self.due = self.due.saturating_add(correction);
        }
    }
}

#[unsafe(no_mangle)]
extern "system" fn xeno_start(state: &mut Timeline, epoch: i64, period: i64, multiplier: i32) {
    state.start(epoch, period, multiplier)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_advance(state: &mut Timeline, period: i64, multiplier: i32, steps: i32) {
    state.advance(period, multiplier, steps)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_align(state: &mut Timeline, arrival: &Arrival) {
    state.align(arrival)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_slot(display: &Display, d: &Draw) -> Slot {
    let draw = if d.step == 1 && d.vfg != 0 && d.first > 0 {
        d.first
    } else {
        d.draw
    };
    let limit = (d.interval / 4).clamp(2500, 15000);
    let mut lead = if d.step == 0 {
        0
    } else {
        draw.saturating_add(2500).clamp(2500, limit)
    };
    let mut release = if d.sync != 0 {
        display.release(d.due, d.interval, d.hz, d.previous, None)
    } else {
        d.due
    };
    // At 120 FPS on 180 Hz, only every other deadline is near a vblank.
    // Moving that deadline alone creates a short/long pair. Prepare CUDA
    // early but keep both releases on the same media clock.
    let refreshes = d.interval as f64 * d.hz / 10_000_000.0;
    let locked = (refreshes - 1.5).abs() < 0.01 || (refreshes - 2.0).abs() < 0.01;
    if d.verified != 0 && d.multiplier == 2 && locked {
        if d.step == 1 {
            lead = 20000.min(d.interval / 4)
        }
        release = d.due;
    }
    if d.vfg > 1 && (1..d.multiplier).contains(&d.step) {
        // After repeated stalls, overlap the next draw with the remaining
        // display interval. Release still follows the original clock.
        lead = lead.max(d.interval / 2);
    }
    // At one submission per refresh a single late wake consumes the next
    // phase. Start the draw early, without advancing the media clock or
    // delaying the source. Keep 2x and fractional refresh patterns intact.
    let full_rate = d.sync != 0
        && d.step > 0
        && d.wait_source == 0
        && ((d.vfg != 0 && d.multiplier == 3) || d.multiplier == 4)
        && (30_000..=60_000).contains(&d.interval)
        && (refreshes - 1.0).abs() <= 0.01;
    if full_rate {
        let guard = if d.verified != 0 && d.multiplier == 3 && d.step < d.multiplier {
            d.interval / 2
        } else if d.vfg != 0 && d.step < d.multiplier {
            d.interval / 3
        } else {
            d.interval / 5
        };
        lead = lead.max(guard);
    }
    // An absolute deadline survives input notifications. Only a source
    // endpoint may probe DXGI, never an intermediate or a redraw.
    let endpoint_deadline = if full_rate && d.step == d.multiplier {
        d.due.saturating_add(d.interval.saturating_mul(2))
    } else {
        0
    };
    let prepare = if d.wait_source != 0 {
        d.due.saturating_add(15000.min(d.interval / 4))
    } else {
        release.saturating_sub(lead)
    };
    // At full refresh, hand off slightly before the deadline. The
    // waitable flip chain and SyncInterval 1 already pace presentation.
    // Keep three quarters of an interval between submissions when the
    // original deadline allows it.
    let locked_pan = full_rate && d.multiplier == 3 && d.verified != 0;
    if full_rate && d.sync == 2 {
        release = prepare
            .max(d.previous.saturating_add(d.interval * 3 / 4))
            .min(release);
    }
    Slot {
        release,
        prepare,
        endpoint_deadline,
        locked_pan: i32::from(locked_pan),
    }
}

const DRAW: i32 = 0;
const WAIT: i32 = 1;
const RESTART: i32 = 2;

// Reconcile the media clock once, after DXGI wakes the render worker. The
// host owns packet leases and can replace a stale pair only on RESTART.
#[unsafe(no_mangle)]
extern "system" fn xeno_resolve_phase(
    t: &mut Timeline,
    slot: &Slot,
    debt: &mut i32,
    now: i64,
    vfg_arrival: i64,
    step: i32,
    steps: i32,
    factor: i32,
) -> Phase {
    let period = t.period;
    let interval = period / factor.max(1) as i64;
    // A 3x pan can still complete its second phase if an entire
    // refresh plus a guard remains before the next capture.
    let spare_slot = slot.locked_pan != 0
        && step == 2
        && now.saturating_sub(vfg_arrival) < period - interval - interval / 8;
    if vfg_arrival > 0
        && (1..steps).contains(&step)
        && crate::provider::xeno_source_due(debt, now, vfg_arrival, t.due, period, interval) != 0
        && !spare_slot
    {
        t.advance(period, factor, steps - step);
        return Phase {
            release: now.min(t.due),
            step: steps,
            action: DRAW,
        };
    }
    let missed = crate::policy::xeno_missed(now, t.due, period, factor);
    if missed >= factor {
        return Phase {
            release: now,
            step: factor,
            action: RESTART,
        };
    }
    // A real endpoint has an absolute timeout. Advancing its deadline on
    // each wake could postpone it indefinitely behind new capture events.
    if missed == 0 || slot.endpoint_deadline > 0 {
        return Phase {
            release: slot.release,
            step,
            action: DRAW,
        };
    }
    t.advance(period, factor, missed);
    Phase {
        release: t.due,
        step: if step == 0 {
            0
        } else {
            step.saturating_add(missed).min(steps)
        },
        action: if now < t.due { WAIT } else { DRAW },
    }
}

#[repr(C)]
#[derive(Clone, Copy, PartialEq, Default)]
struct Pan {
    x: i32,
    y: i32,
}
impl Pan {
    fn stable(self, other: Self) -> bool {
        let speed = self.x.unsigned_abs().saturating_add(self.y.unsigned_abs());
        speed <= 96
            && self.x as i64 * other.x as i64 + self.y as i64 * other.y as i64 > 0
            && self
                .x
                .abs_diff(other.x)
                .saturating_add(self.y.abs_diff(other.y))
                <= 1.max(speed / 4)
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_consistent(old: Pan, current: Pan) -> i32 {
    i32::from(current.stable(old))
}
#[unsafe(no_mangle)]
extern "system" fn xeno_warp_lead(
    old: &mut Pan,
    pan: Pan,
    valid: &mut i32,
    period: i64,
    delta: i64,
    confidence: f64,
    multiplier: i32,
    can_generate: i32,
) -> f32 {
    let stable = can_generate != 0
        && (2..=8).contains(&multiplier)
        && (80_000..=700_000).contains(&period)
        && delta.abs_diff(period) <= (period / 8) as u64;
    let flow = stable && pan == Pan::default() && (0.35..=1.0).contains(&confidence);
    let translation = stable && pan.stable(*old);
    let lead = if translation && pan == *old {
        // Two identical, colour-verified displacements. Apply one lead to
        // every phase, never more than half a slot, 4.17 ms or four pixels.
        let speed = pan.x.unsigned_abs() + pan.y.unsigned_abs();
        (0.5 / multiplier as f32)
            .min(41_667.0 / period as f32)
            .min(4.0 / speed as f32)
    } else if (flow && *valid != 0) || translation {
        (0.25 / multiplier as f32).min(25_000.0 / period as f32)
    } else {
        0.0
    };
    *old = if stable { pan } else { Pan::default() };
    *valid = i32::from(flow);
    lead
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn late_wake_keeps_the_endpoint_deadline_and_restarts_a_lost_pair() {
        for factor in [3, 4] {
            let mut t = Timeline::default();
            let period = 166_667;
            let interval = period / factor as i64;
            t.start(100, period, factor);
            let first = t.due;
            let mut slot = Slot {
                release: first,
                ..Slot::default()
            };
            let next = xeno_resolve_phase(
                &mut t,
                &slot,
                &mut 0,
                first + interval * 95 / 100,
                0,
                1,
                factor,
                factor,
            );
            assert_eq!((next.step, next.action), (2, WAIT));
            t.advance(period, factor, factor - 2);
            let endpoint = t.due;
            slot.release = endpoint;
            slot.endpoint_deadline = endpoint + 2 * interval;
            for gap in [interval, 2 * interval, period] {
                let ready = xeno_resolve_phase(
                    &mut t,
                    &slot,
                    &mut 0,
                    endpoint + gap,
                    0,
                    factor,
                    factor,
                    factor,
                );
                assert_eq!(ready.action, if gap == period { RESTART } else { DRAW });
                assert_eq!(t.due, endpoint);
            }
        }
    }
    #[test]
    fn overdue_vfg_prioritizes_source_and_does_not_skip_the_next_pair() {
        let mut t = Timeline::default();
        t.start(1, 166_667, 3);
        t.advance(166_667, 3, 1);
        let mut debt = 0;
        let p = xeno_resolve_phase(&mut t, &Slot::default(), &mut debt, 140_000, 1, 2, 3, 3);
        assert_eq!(
            p,
            Phase {
                release: 140_000,
                step: 3,
                action: DRAW
            }
        );
        assert_eq!((debt, t.due), (2, 166_668));
        t.advance(166_667, 3, 1);
        assert_eq!(t.due, 166_668 + 166_667 / 3);
    }
    #[test]
    fn cuda_budget_is_specific_to_locked_pans() {
        for (verified, hz, expected) in [(1, 180.0, 11000), (1, 240.0, 11000), (0, 180.0, 10000)] {
            let mut t = Timeline::default();
            t.align(&Arrival {
                time: 500_000,
                deadline: 0,
                last_present: 0,
                period: 166667,
                measured: 10000,
                hz,
                multiplier: 2,
                reserve: 0,
                synced_vfg_pan: verified,
            });
            assert_eq!(t.due, 500_000 + expected);
        }
    }
    #[test]
    fn fullscreen_release_is_bounded_and_only_for_matching_rates() {
        for (multiplier, hz) in [(3, 180.0), (4, 240.0)] {
            let interval = 166_667 / i64::from(multiplier);
            let mut draw = Draw {
                due: 1_000_000,
                previous: 1_000_000 - interval,
                interval,
                hz,
                step: 2,
                multiplier,
                sync: 2,
                vfg: i32::from(multiplier == 3),
                verified: i32::from(multiplier == 3),
                ..Draw::default()
            };
            let slot = xeno_slot(&Display::default(), &draw);
            assert!(slot.prepare <= slot.release && slot.release < draw.due);
            assert!(slot.release >= draw.previous + interval * 3 / 4);
            draw.verified = 0;
            let mixed = xeno_slot(&Display::default(), &draw);
            assert_eq!(mixed.locked_pan, 0);
            assert!(mixed.release >= draw.previous + interval * 3 / 4);
            assert!(mixed.prepare <= mixed.release && mixed.release < draw.due);
            draw.sync = 1;
            assert_eq!(xeno_slot(&Display::default(), &draw).release, draw.due);
            draw.sync = 2;
            draw.hz = 144.0;
            assert_eq!(xeno_slot(&Display::default(), &draw).release, draw.due);
        }
    }

    #[test]
    fn vfg_does_not_drop_a_valid_second_phase_to_pay_past_debt() {
        for (locked_pan, now, expected) in [(1, 96000, 2), (0, 96000, 3), (1, 108000, 3)] {
            let mut t = Timeline {
                period: 166667,
                due: 80000,
                phase: 2,
                ..Timeline::default()
            };
            let slot = Slot {
                locked_pan,
                ..Slot::default()
            };
            let p = xeno_resolve_phase(&mut t, &slot, &mut 4, now, 1, 2, 3, 3);
            assert_eq!((p.action, p.step), (DRAW, expected));
        }
    }
    #[test]
    fn full_rate_draws_start_early_and_only_sources_can_probe() {
        for (factor, hz) in [(3, 180.0), (4, 240.0)] {
            for period in [166667, 166833] {
                let interval = period / factor as i64;
                let mut d = Draw {
                    due: 1_000_000,
                    interval,
                    hz,
                    multiplier: factor,
                    vfg: i32::from(factor == 3),
                    sync: 1,
                    ..Draw::default()
                };
                let display = Display::default();
                for step in 1..=factor {
                    d.step = step;
                    let slot = xeno_slot(&display, &d);
                    assert_eq!(slot.release, d.due);
                    assert!(
                        slot.prepare <= d.due - interval / 5
                            && slot.prepare >= d.due - interval / 2
                    );
                    if step != factor {
                        assert_eq!(slot.endpoint_deadline, 0)
                    } else {
                        assert_eq!(slot.endpoint_deadline, d.due + 2 * interval);
                        assert!(slot.endpoint_deadline < d.due + period);
                    }
                }
                d.sync = 0;
                assert_eq!(xeno_slot(&display, &d).endpoint_deadline, 0);
                d.sync = 1;
                d.hz = 144.0;
                assert_eq!(xeno_slot(&display, &d).endpoint_deadline, 0);
            }
        }
    }
    #[test]
    fn two_phase_pan_keeps_even_deadlines() {
        for hz in [180.0, 240.0] {
            let mut display = Display::default();
            let refresh = (10_000_000.0_f64 / hz).round() as i64;
            for count in 1..=6 {
                display.observe(count, i64::from(count) * refresh, hz);
            }
            let mut frame = Draw {
                due: 8 * refresh,
                interval: 83_333,
                hz,
                step: 1,
                multiplier: 2,
                vfg: 1,
                sync: 1,
                ..Draw::default()
            };
            // An unverified pan still uses ordinary display correction.
            assert!(xeno_slot(&display, &frame).release < frame.due);
            frame.verified = 1;
            let slot = xeno_slot(&display, &frame);
            assert_eq!(slot.release, frame.due);
            assert_eq!(slot.prepare, frame.due - 20_000);
            frame.step = 2;
            frame.due += frame.interval;
            assert_eq!(
                xeno_slot(&display, &frame).release - slot.release,
                frame.interval
            );
        }
    }
    #[test]
    fn integer_epoch_does_not_drift() {
        for multiplier in 2..=8 {
            let mut t = Timeline::default();
            t.start(17, 166833, multiplier);
            for step in 1..=100000 {
                assert_eq!(t.due, 17 + step * 166833 / multiplier as i64);
                t.advance(166833, multiplier, 1);
            }
        }
    }
    #[test]
    fn warp_limits_lead_and_rejects_bad_timing() {
        let pan = Pan { x: 12, y: 0 };
        let mut old = pan;
        let mut flow = 0;
        for n in 2..=8 {
            let lead = xeno_warp_lead(&mut old, pan, &mut flow, 166667, 166667, 1.0, n, 1);
            assert_eq!(lead, 0.5 / n as f32);
        }
        let fast = Pan { x: 96, y: 0 };
        old = fast;
        let lead = xeno_warp_lead(&mut old, fast, &mut flow, 166667, 166667, 1.0, 2, 1);
        assert!(lead * 96.0 <= 4.0);
        for (period, delta, n) in [(0, 0, 3), (166667, i64::MIN, 2), (166667, 166667, 9)] {
            old = pan;
            assert_eq!(
                xeno_warp_lead(&mut old, pan, &mut flow, period, delta, 1.0, n, 1),
                0.0
            );
            assert!(old == Pan::default());
        }
        old = Pan::default();
        flow = 1;
        for confidence in [f64::INFINITY, f64::NAN, 1.1] {
            let lead = xeno_warp_lead(
                &mut old,
                Pan::default(),
                &mut flow,
                166667,
                166667,
                confidence,
                2,
                1,
            );
            assert_eq!((lead, flow), (0.0, 0));
        }
    }

    #[test]
    fn warp_stops_on_reversal_and_cut() {
        let mut old = Pan::default();
        let mut flow = 0;
        for (x, expected) in [
            (12, false),
            (12, true),
            (-12, false),
            (-12, true),
            (0, false),
        ] {
            let lead = xeno_warp_lead(
                &mut old,
                Pan { x, y: 0 },
                &mut flow,
                166667,
                166667,
                0.0,
                3,
                1,
            );
            assert_eq!(lead > 0.0, expected)
        }
    }
}
