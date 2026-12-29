//! Windows x64 only. All references are supplied by the version-checked,
//! in-process adapter, pinned for the call. Clock and image state starts
//! zeroed, has one writer and can be reset by the host. No pointer escapes.
use crate::clock::{self, Display, Fullscreen, Quantized, Stamp};
use crate::image::{Image, Pan, Resolution, Tracker};
use std::mem::size_of;

#[repr(C)]
pub struct Frame {
    ptr: *const u8,
    len: i32,
    width: i32,
    height: i32,
    layout: i32,
}
impl Frame {
    // SAFETY contract: the adapter constructs descriptors exclusively from
    // fixed Packet.Bytes, using Packet.Length rather than pool capacity.
    fn image(&self) -> Option<Image<'_>> {
        if self.ptr.is_null() || self.len <= 0 {
            return None;
        }
        // SAFETY: the module's private descriptor is valid for this borrow.
        let data = unsafe { std::slice::from_raw_parts(self.ptr, self.len as usize) };
        Image::new(data, self.width, self.height, self.layout)
    }
}

#[unsafe(no_mangle)]
extern "system" fn xeno_abi(
    version: i32,
    frame: i32,
    tracker: i32,
    fullscreen: i32,
    quantized: i32,
    display: i32,
    resolution: i32,
) -> i32 {
    i32::from(
        version == 15
            && frame as usize == size_of::<Frame>()
            && tracker as usize == size_of::<Tracker>()
            && fullscreen as usize == size_of::<Fullscreen>()
            && quantized as usize == size_of::<Quantized>()
            && display as usize == size_of::<Display>()
            && resolution as usize == size_of::<Resolution>(),
    )
}

#[unsafe(no_mangle)]
extern "system" fn xeno_cadence(
    state: &mut Tracker,
    frame: &Frame,
    time: i64,
    duration: i64,
) -> u32 {
    frame
        .image()
        .map_or(1, |f| state.observe(&f, time, duration))
}
#[unsafe(no_mangle)]
extern "system" fn xeno_pan(a: &Frame, b: &Frame) -> Pan {
    match (a.image(), b.image()) {
        (Some(a), Some(b)) => a.detect_pan(&b, false),
        _ => Pan::default(),
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_warp_pan(a: &Frame, b: &Frame) -> Pan {
    match (a.image(), b.image()) {
        (Some(a), Some(b)) => a.detect_pan(&b, true),
        _ => Pan::default(),
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_cut(a: &Frame, b: &Frame) -> i32 {
    match (a.image(), b.image()) {
        (Some(a), Some(b)) => i32::from(a.cuts_history(&b)),
        _ => 1,
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_same(a: &Frame, b: &Frame) -> i32 {
    i32::from(matches!((a.image(),b.image()),(Some(a),Some(b)) if a.same(&b)))
}
#[unsafe(no_mangle)]
extern "system" fn xeno_estimate(frame: &Frame, probe: u32) -> i32 {
    frame.image().map_or(0, |f| f.estimate(probe))
}
#[unsafe(no_mangle)]
extern "system" fn xeno_resolution(state: &mut Resolution, frame: &Frame) {
    if let Some(f) = frame.image() {
        state.observe(&f)
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_bgra(frame: &Frame, dst: *mut u8, len: i32, full: i32, bt601: i32) -> i32 {
    let Some(f) = frame.image() else { return 0 };
    if dst.is_null() || len <= 0 {
        return 0;
    }
    // SAFETY: a separately rented, pinned output packet is exclusively owned by the caller.
    let output = unsafe { std::slice::from_raw_parts_mut(dst, len as usize) };
    i32::from(f.convert(output, full != 0, bt601 != 0))
}
#[unsafe(no_mangle)]
extern "system" fn xeno_headroom(hz: f64, period: i64) -> i32 {
    i32::from(clock::headroom(hz, period))
}
#[unsafe(no_mangle)]
extern "system" fn xeno_refresh(period: i64, hz: f64) -> u32 {
    clock::refresh_interval(period, hz)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_hold(period: i64) -> i64 {
    clock::maximum_hold(period)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_deadline(
    previous: Stamp,
    next: Stamp,
    hz: f64,
    budget: i32,
    display: i32,
    at: i64,
    result: &mut i64,
) -> i32 {
    let due = previous.deadline(next, hz, budget != 0, (display != 0).then_some(at));
    *result = due.unwrap_or(next.arrival);
    i32::from(due.is_some())
}
#[unsafe(no_mangle)]
extern "system" fn xeno_fullscreen(
    state: &mut Fullscreen,
    next: Stamp,
    hz: f64,
    steady: i32,
) -> i64 {
    state.deadline(next, hz, steady != 0)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_quantized(state: &mut Quantized, next: Stamp) -> i64 {
    state.deadline(next)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_observe(state: &mut Display, count: u32, sync: i64, hz: f64) {
    state.observe(count, sync, hz)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_release(
    state: &Display,
    due: i64,
    interval: i64,
    hz: f64,
    previous: i64,
    source: i32,
    hold: i64,
) -> i64 {
    state.release(due, interval, hz, previous, (source != 0).then_some(hold))
}
