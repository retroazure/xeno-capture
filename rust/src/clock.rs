//! Capture and refresh clocks. A bad observation bypasses the hold instead of
//! pushing latency into subsequent frames. Arithmetic stays in 100 ns units.
const SECOND: f64 = 10_000_000.0;
const TICK: i64 = 160_000;
pub const MAX_HOLD: i64 = TICK - 25_000;

#[derive(Default, Clone, Copy)]
#[repr(C)]
pub struct Stamp {
    pub time: i64,
    pub duration: i64,
    pub arrival: i64,
}

pub fn headroom(hz: f64, period: i64) -> bool {
    (80_000..=500_000).contains(&period)
        && hz.is_finite()
        && hz + (hz * 0.01).max(1.1) >= 2.0 * SECOND / period as f64
}

pub fn refresh_interval(period: i64, hz: f64) -> u32 {
    if !headroom(hz, period) {
        return 0;
    }
    let slots = period as f64 * hz / SECOND;
    let whole = slots.round_ties_even();
    if (2.0..=4.0).contains(&whole) && (slots - whole).abs() <= 0.05 {
        whole as u32
    } else {
        0
    }
}

fn display_hold(duration: i64, refresh: f64) -> i64 {
    60_000.min(duration / 3).min(refresh as i64)
}
impl Stamp {
    pub fn deadline(self, next: Self, hz: f64, budget: bool, display: Option<i64>) -> Option<i64> {
        let Stamp {
            time,
            duration,
            arrival,
        } = next;
        let gap = time.saturating_sub(self.time);
        let elapsed = arrival.saturating_sub(self.arrival);
        if !headroom(hz, duration)
            || self.duration.abs_diff(duration) > (duration / 16) as u64
            || gap < duration - duration / 12
            || gap > duration + duration / 12
            || elapsed < gap * 3 / 4
        {
            return None;
        }
        let refresh = SECOND / hz;
        if let Some(at) = display {
            let slots = duration as f64 / refresh;
            let whole = slots.round_ties_even();
            if whole < 2.0
                || (slots - whole).abs() > 0.08
                || at < self.arrival
                || at.saturating_sub(self.arrival) as f64 > 2.0 * refresh
                || at > arrival
            {
                return None;
            }
            let guard = if budget {
                (refresh / 4.0).round_ties_even() as i64
            } else {
                3500
            };
            let start =
                at.saturating_add(((whole - 1.0) * refresh).round_ties_even() as i64 + guard);
            return Some(
                if start > arrival && start - arrival <= display_hold(duration, refresh) {
                    start
                } else {
                    arrival
                },
            );
        }
        if self.arrival == 0 || elapsed > gap - 7500 {
            return None;
        }
        let limit = if budget {
            display_hold(duration, refresh)
        } else {
            20_000.min(duration / 8).min((5_000_000.0 / hz) as i64)
        };
        Some(arrival.saturating_add((gap - elapsed).min(limit)))
    }
}

#[derive(Default)]
#[repr(C)]
pub struct Quantized {
    previous: Stamp,
    anchor: i64,
    singles: i64,
}

impl Quantized {
    pub fn deadline(&mut self, next: Stamp) -> i64 {
        let Stamp {
            time,
            duration,
            arrival,
        } = next;
        let step = time.saturating_sub(self.previous.time);
        let elapsed = arrival.saturating_sub(self.previous.arrival);
        let single = step.abs_diff(TICK) <= 2000;
        let locked = self.anchor != 0;
        let offset = arrival.saturating_sub(self.anchor.saturating_add((self.singles + 1) * TICK));
        let on_grid = locked && single && (-40000..=100000).contains(&offset);
        if !(166500..=167000).contains(&duration)
            || duration.abs_diff(self.previous.duration) > 1
            || self.previous.arrival == 0
            || elapsed <= 0
            || (!on_grid && elapsed.abs_diff(step) > 40000)
        {
            *self = Self {
                previous: next,
                ..Self::default()
            };
            return arrival;
        }
        self.previous.time = time;
        self.previous.arrival = arrival;
        if single {
            self.singles = (self.singles + 1).min(27);
            if self.singles > 25 {
                self.anchor = 0
            }
        } else {
            let min = if locked { 21 } else { 10 };
            self.anchor = if step.abs_diff(2 * TICK) <= 2000 && (min..=25).contains(&self.singles) {
                let expected = self.anchor.saturating_add((self.singles + 1) * duration);
                if locked && expected.abs_diff(arrival) < 20000 {
                    expected + (arrival - expected) / 4
                } else {
                    arrival
                }
            } else {
                0
            };
            self.singles = 0;
        }
        if self.anchor == 0 {
            return arrival;
        }
        self.anchor
            .saturating_add(self.singles * duration - 12500)
            .clamp(arrival, arrival.saturating_add(MAX_HOLD))
    }
}

#[derive(Default)]
#[repr(C)]
pub struct Fullscreen {
    previous: Stamp,
    offset: f64,
    drift: f64,
    jitter: f64,
    samples: i32,
    quiet: i32,
    excursion: i32,
    active: i32,
    target: i64,
    desired: i64,
}

pub fn maximum_hold(duration: i64) -> i64 {
    80000.min(duration / 2)
}

impl Fullscreen {
    pub fn deadline(&mut self, next: Stamp, hz: f64, steady: bool) -> i64 {
        let Stamp {
            time,
            duration,
            arrival,
        } = next;
        if arrival <= 0 || !headroom(hz, duration) {
            *self = Self::default();
            return arrival;
        }
        let elapsed = arrival.saturating_sub(self.previous.arrival);
        let step = time.saturating_sub(self.previous.time);
        let phase = arrival.saturating_sub(time);
        let budget = maximum_hold(duration);
        let error = phase as f64 - self.offset;
        let outside = if error.abs() > budget as f64 {
            error.signum() as i32
        } else {
            0
        };
        if self.previous.arrival == 0
            || duration.abs_diff(self.previous.duration) > (duration / 32) as u64
            || step < duration - duration / 10
            || step > duration + duration / 10
            || elapsed <= 0
            || elapsed > 2 * duration
            || (outside != 0 && outside == self.excursion)
        {
            *self = Self {
                previous: next,
                offset: phase as f64,
                ..Self::default()
            };
            return arrival;
        }
        self.previous = next;
        self.excursion = outside;
        self.samples = (self.samples + 1).min(24);
        if outside == 0 {
            self.offset += self.drift + error / (self.samples + 1).min(10) as f64;
            if self.samples >= 10 {
                self.drift += error / 400.0
            }
        }
        let deviation = budget.min((elapsed - step).abs());
        self.jitter += (deviation as f64 - self.jitter) / 25.0;
        self.quiet = if deviation < 4500 {
            (self.quiet + 1).min(3)
        } else {
            0
        };
        let active = self.active != 0;
        let threshold = if active { 4500.0 } else { 10000.0 };
        if self.samples < 24 || self.jitter < threshold {
            self.active = 0;
            return arrival;
        }
        let limit = if steady && refresh_interval(duration, hz) != 0 {
            budget
        } else {
            20000.min(budget)
        };
        let desired =
            (self.offset + ((limit / 2) as f64).min(self.jitter * 0.55)).round_ties_even() as i64;
        let paired = if active {
            self.desired
                .saturating_add(desired.saturating_sub(self.desired) / 2)
        } else {
            desired
        };
        self.desired = desired;
        if !active {
            self.target = desired
        }
        if self.quiet >= 3 {
            self.target = self.target.saturating_sub(5000);
            if self.target <= phase {
                self.jitter = 0.0;
                self.active = 0;
                return arrival;
            }
        } else {
            let slew = duration / 200;
            self.target = self
                .target
                .saturating_add(paired.saturating_sub(self.target).clamp(-slew, slew));
        }
        self.active = 1;
        arrival.saturating_add(self.target.saturating_sub(phase).clamp(0, limit))
    }
}

#[derive(Default)]
#[repr(C)]
pub struct Display {
    sync: i64,
    count: u32,
    stable: i32,
}
impl Display {
    pub fn observe(&mut self, count: u32, sync: i64, hz: f64) {
        if sync == self.sync && count == self.count {
            return;
        }
        let ticks = count.wrapping_sub(self.count);
        let period = ticks as f64 * SECOND / hz;
        self.stable = if self.sync > 0
            && (1..=12).contains(&ticks)
            && period.is_finite()
            && (sync.saturating_sub(self.sync) as f64 - period).abs() <= period * 0.02
        {
            (self.stable + 1).min(4)
        } else {
            0
        };
        self.sync = sync;
        self.count = count;
    }
    pub fn release(
        &self,
        due: i64,
        interval: i64,
        hz: f64,
        previous: i64,
        source_hold: Option<i64>,
    ) -> i64 {
        if self.stable < 4 || !hz.is_finite() || hz <= 1.0 || due < self.sync || interval <= 0 {
            return due;
        }
        let refresh = SECOND / hz;
        let age = due.saturating_sub(self.sync) as f64;
        let candidate = if let Some(hold) = source_hold {
            if refresh_interval(interval, hz) == 0 || age > 10.0 * refresh {
                return due;
            }
            let room = (MAX_HOLD.saturating_sub(hold) / 2).clamp(0, 16000);
            due.saturating_sub((age % refresh - 0.38 * refresh).clamp(0.0, room as f64) as i64)
        } else {
            if !(0.9..=2.6).contains(&(interval as f64 / refresh))
                || refresh < 30000.0
                || age > 6.0 * refresh
            {
                return due;
            }
            let edge = self.sync.saturating_add(
                ((age / refresh).round_ties_even() * refresh).round_ties_even() as i64,
            );
            let start = edge.saturating_sub(9000.min((refresh * 0.20) as i64));
            if due < start || due > edge.saturating_add(1500) {
                return due;
            }
            start
        };
        candidate
            .max(previous.saturating_add(interval.saturating_mul(3) / 4))
            .min(due)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn quantized_lock_and_loss() {
        let mut clock = Quantized::default();
        for n in 0..=24 {
            let stamp = Stamp {
                time: n * TICK,
                duration: 166667,
                arrival: 1 + n * TICK,
            };
            assert_eq!(clock.deadline(stamp), stamp.arrival);
        }
        for n in 26..=50 {
            let stamp = Stamp {
                time: n * TICK,
                duration: 166667,
                arrival: 1 + n * TICK,
            };
            assert_eq!(
                clock.deadline(stamp) - stamp.arrival,
                ((n - 26) * 6667 - 12500).clamp(0, MAX_HOLD)
            );
        }
        clock.deadline(Stamp::default());
        assert_eq!(clock.anchor, 0)
    }
    #[test]
    fn no_drift_or_overshoot() {
        for hz in [0.0, 60.0, 120.0, 144.0, 180.0, 240.0, f64::NAN] {
            let mut clock = Fullscreen::default();
            for n in 0..50000 {
                let time = n * 166833;
                let arrival = time + 1000000 + 35000 * (n % 2);
                let due = clock.deadline(
                    Stamp {
                        time,
                        duration: 166833,
                        arrival,
                    },
                    hz,
                    true,
                );
                assert!((0..=maximum_hold(166833)).contains(&(due - arrival)));
                if !headroom(hz, 166833) {
                    assert_eq!(due, arrival)
                }
            }
        }
    }
}
