//! Replay high-refresh timing at the engine ABI without opening a display.
//! These tests exercise policy transitions, not GPU throughput.
extern crate xeno_core;

#[repr(C)]
#[derive(Default)]
struct Rate {
    start: i64,
    accepted: i32,
    short: i32,
}

#[repr(C)]
#[derive(Default)]
struct Pressure {
    since: i64,
    previous: i64,
    samples: u32,
    attempts: u32,
    replacements: u32,
}
const _: () = assert!(size_of::<Rate>() == 16 && size_of::<Pressure>() == 32);

unsafe extern "system" {
    fn xeno_rate(rate: &mut Rate, now: i64, period: i64, factor: i32);
    fn xeno_reduce(current: i32, period: i64, hz: f64, dlss: i32, sync: i32) -> i32;
    fn xeno_limit(
        state: &mut Pressure,
        current: i32,
        period: i64,
        hz: f64,
        dlss: i32,
        sync: i32,
        sustained: i32,
    ) -> i32;
    fn xeno_reduced(state: &mut Pressure);
    fn xeno_delivery(state: &mut Pressure, now: i64, period: i64, factor: i32, missed: i32);
    fn xeno_retry(state: &mut Pressure) -> i32;
}

const SECOND: i64 = 10_000_000;
const PERIOD: i64 = 166_667;

fn observe(rate: &mut Rate, now: i64) {
    // SAFETY: ABI-compatible state is exclusively borrowed for the call.
    unsafe { xeno_rate(rate, now, PERIOD, 4) }
}

#[test]
fn one_slow_window_does_not_demote_a_recovered_stream() {
    let mut rate = Rate::default();
    for i in 0..=60 {
        observe(&mut rate, 1 + i * SECOND / 120);
    }
    assert_eq!(rate.short, 1);
    for i in 1..=600 {
        observe(&mut rate, 1 + SECOND / 2 + i * SECOND / 240);
    }
    assert_eq!(rate.short, 0);
}

#[test]
fn sustained_shortfall_reduces_at_240hz_and_retries_only_after_stability() {
    let mut rate = Rate::default();
    for i in 0..=120 {
        observe(&mut rate, 1 + i * SECOND / 120);
    }
    assert_eq!(rate.short, 2);
    let mut load = Pressure::default();
    // SAFETY: same ABI as the render worker, no aliasing or retained state.
    unsafe {
        let factor = xeno_reduce(4, PERIOD, 240.0, 0, 1);
        assert_eq!(factor, 2);
        xeno_reduced(&mut load);
        let mut retry_at = None;
        for i in 1..=360 {
            let time = SECOND + i * SECOND / 120;
            xeno_delivery(&mut load, time, PERIOD, factor, 0);
            if xeno_retry(&mut load) != 0 {
                retry_at = Some(time);
                break;
            }
        }
        let retry = retry_at.expect("a stable reduced rate must allow another trial");
        assert!((35_000_000..36_000_000).contains(&retry));
        assert_eq!(xeno_retry(&mut load), 0);
        // The app samples from 1.6 to 4.1 s. It can therefore span two
        // multipliers. Keep the final factor separate from the average.
        assert!((16_000_000..41_000_000).contains(&retry));
    }
}

#[test]
fn sustained_one_flip_shortfall_needs_a_longer_clean_run() {
    // SAFETY: ABI-compatible state is exclusively borrowed for the call.
    unsafe {
        for (hz, sync, sustained, seconds) in [
            (240.0, 1, 1, 10.0),
            (239.76, 1, 1, 10.0),
            (240.0, 1, 0, 2.5),
            (240.0, 0, 1, 2.5),
            (180.0, 1, 1, 2.5),
        ] {
            let mut s = Pressure::default();
            let factor = xeno_limit(&mut s, 4, PERIOD, hz, 0, sync, sustained);
            let fps = 60 * i64::from(factor);
            let end = (seconds * fps as f64) as i64;
            for i in 1..=end + 3 {
                xeno_delivery(&mut s, SECOND + i * SECOND / fps, PERIOD, factor, 0);
                assert_eq!(xeno_retry(&mut s), i32::from(i == end + 2));
            }
        }
    }
}

#[test]
fn missed_presentations_keep_the_reduced_rate() {
    let mut load = Pressure::default();
    // SAFETY: same ABI as the render worker. Only this test owns load.
    unsafe {
        xeno_reduced(&mut load);
        for i in 1..=1200 {
            let missed = i32::from(i % 240 == 0);
            xeno_delivery(&mut load, i * SECOND / 120, PERIOD, 2, missed);
            assert_eq!(xeno_retry(&mut load), 0);
        }
    }
}
