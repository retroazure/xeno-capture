//! Event-driven shared WASAPI playback. Only the startup notification
//! crosses back into the UI runtime. The device and render client are
//! created, stopped and released on the same thread.
use crate::com::{Com, FAIL, Handle, INVALID, acquire, check};
use crate::format::Guid;
use std::collections::VecDeque;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::ptr::null_mut;
use std::sync::{
    Mutex,
    atomic::{AtomicBool, AtomicI64, Ordering},
};
type Action = unsafe extern "system" fn(Handle) -> i32;
type Started = extern "system" fn() -> i32;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn WaitForSingleObject(event: Handle, ms: u32) -> u32;
    fn CreateEventW(attrs: Handle, manual: i32, initial: i32, name: *const u16) -> Handle;
    fn SetEvent(event: Handle) -> i32;
}
#[link(name = "ole32")]
unsafe extern "system" {
    fn CoCreateInstance(
        id: &Guid,
        outer: Handle,
        context: u32,
        iid: &Guid,
        object: *mut Handle,
    ) -> i32;
}

const ENUMERATOR: Guid = Guid::new(0xbcde0395_e52f_467c_8e3d_c4579291692e);
const DEVICE_LIST: Guid = Guid::new(0xa95664d2_9614_4f35_a746_de8db63617e6);
const CLIENT: Guid = Guid::new(0x1cb9ad4c_dbfa_4c32_b178_c2f568a703b2);
const RENDER: Guid = Guid::new(0xf294acfc_3146_4483_a7bf_addca7c260e2);

#[derive(Default)]
struct Pcm {
    pending: VecDeque<Vec<u8>>,
    remaining: usize,
    current: Vec<u8>,
    offset: usize,
    spare: Vec<Vec<u8>>,
}
impl Pcm {
    fn recycle(&mut self, mut block: Vec<u8>) {
        block.fill(0);
        if block.capacity() <= 65536 && self.spare.len() < 16 {
            block.clear();
            self.spare.push(block);
        }
    }

    fn push(&mut self, bytes: &[u8], limit: usize) {
        // Keep the partially played block. The 40 ms backlog limit
        // applies only to entire packets waiting for their first sample.
        while self.remaining > limit {
            let Some(old) = self.pending.pop_front() else {
                break;
            };
            self.remaining -= old.len();
            self.recycle(old);
        }
        let mut block = self.spare.pop().unwrap_or_default();
        block.extend_from_slice(bytes);
        self.remaining += block.len();
        self.pending.push_back(block);
    }

    fn fill(&mut self, target: &mut [std::mem::MaybeUninit<u8>]) -> usize {
        let mut written = 0;
        while written < target.len() {
            if self.offset == self.current.len() {
                let Some(next) = self.pending.pop_front() else {
                    break;
                };
                self.remaining -= next.len();
                self.current = next;
                self.offset = 0;
            }
            let count = (self.current.len() - self.offset).min(target.len() - written);
            target[written..written + count]
                .write_copy_of_slice(&self.current[self.offset..self.offset + count]);
            written += count;
            self.offset += count;
            if self.offset == self.current.len() {
                let used = std::mem::take(&mut self.current);
                self.offset = 0;
                self.recycle(used);
            }
        }
        target[written..].fill(std::mem::MaybeUninit::new(0));
        written
    }
}
impl Drop for Pcm {
    fn drop(&mut self) {
        self.current.fill(0);
        for pending in &mut self.pending {
            pending.fill(0);
        }
    }
}

struct Playback {
    queue: Mutex<Pcm>,
    event: OwnedHandle,
    stopping: AtomicBool,
    frames: AtomicI64,
    rate: u32,
    channels: u32,
}
impl Playback {
    fn stopped(&self) -> bool {
        self.stopping.load(Ordering::Acquire)
    }
    fn queue(&self) -> std::sync::MutexGuard<'_, Pcm> {
        self.queue.lock().unwrap_or_else(|e| e.into_inner())
    }
}

#[unsafe(no_mangle)]
extern "system" fn xeno_pcm_create(rate: u32, channels: u32) -> *mut Playback {
    if !(8000..=384000).contains(&rate) || !(1..=8).contains(&channels) {
        return null_mut();
    }
    // SAFETY: unnamed, auto-reset, non-inheritable event owned by the session.
    let event = unsafe { CreateEventW(null_mut(), 0, 0, std::ptr::null()) };
    if event.is_null() {
        return null_mut();
    }
    // SAFETY: ownership of the successful CreateEventW result transfers once.
    let event = unsafe { OwnedHandle::from_raw_handle(event) };
    Box::into_raw(Box::new(Playback {
        queue: Mutex::default(),
        event,
        stopping: AtomicBool::new(false),
        frames: AtomicI64::new(0),
        rate,
        channels,
    }))
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_pcm_submit(
    playback: &Playback,
    data: *const u8,
    length: i32,
) -> i32 {
    if data.is_null()
        || !(1..=4 * 1024 * 1024).contains(&length)
        || !(length as u32).is_multiple_of(playback.channels * 2)
    {
        return INVALID;
    }
    let mut queue = playback.queue();
    if !playback.stopped() {
        // SAFETY: the source is pinned through this synchronous copy.
        let bytes = unsafe { std::slice::from_raw_parts(data, length as usize) };
        queue.push(bytes, (playback.rate * playback.channels * 2 / 25) as usize);
    }
    0
}
#[unsafe(no_mangle)]
extern "system" fn xeno_pcm_stop(playback: &Playback) {
    playback.stopping.store(true, Ordering::Release);
    // SAFETY: a SafeHandle borrow keeps the session and event alive.
    unsafe {
        SetEvent(playback.event.as_raw_handle());
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_pcm_written(playback: &Playback) -> i64 {
    playback.frames.load(Ordering::Relaxed)
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_pcm_free(playback: *mut Playback) {
    if !playback.is_null() {
        // SAFETY: the final SafeHandle release follows all active calls.
        drop(unsafe { Box::from_raw(playback) });
    }
}
#[repr(C, packed(2))]
struct Format {
    tag: u16,
    channels: u16,
    rate: u32,
    per_second: u32,
    align: u16,
    bits: u16,
    extra: u16,
}
const _: () = assert!(size_of::<Format>() == 18);
struct Playing<'a>(&'a Com);
impl Drop for Playing<'_> {
    fn drop(&mut self) {
        let client = self.0.0;
        // SAFETY: successful Start; stop then reset on the opening thread before Release.
        unsafe {
            method!(client, 11, Action)(client);
            method!(client, 12, Action)(client);
        }
    }
}

fn monitor(playback: &Playback, ready: Started) -> Result<(), i32> {
    if playback.stopped() {
        return Ok(());
    }
    let event = playback.event.as_raw_handle();
    let (rate, channels) = (playback.rate, playback.channels);
    let align = channels * 2;
    let format = Format {
        tag: 1,
        channels: channels as u16,
        rate,
        per_second: rate.checked_mul(align).ok_or(INVALID)?,
        align: align as u16,
        bits: 16,
        extra: 0,
    };
    type DefaultEndpoint = unsafe extern "system" fn(Handle, i32, i32, *mut Handle) -> i32;
    type Activate = unsafe extern "system" fn(Handle, *const Guid, u32, Handle, *mut Handle) -> i32;
    type Init =
        unsafe extern "system" fn(Handle, u32, u32, i64, i64, *const Format, *const Guid) -> i32;
    type SetEvent = unsafe extern "system" fn(Handle, Handle) -> i32;
    type ReadCount = unsafe extern "system" fn(Handle, *mut u32) -> i32;
    type Service = unsafe extern "system" fn(Handle, *const Guid, *mut Handle) -> i32;
    type Buffer = unsafe extern "system" fn(Handle, u32, *mut *mut u8) -> i32;
    type Submit = unsafe extern "system" fn(Handle, u32, u32) -> i32;
    // SAFETY: the initialized audio thread holds its enumerator and event
    // throughout the call. Each owned COM interface is released in reverse order.
    unsafe {
        let enumerator =
            acquire(|out| CoCreateInstance(&ENUMERATOR, null_mut(), 1, &DEVICE_LIST, out))?;
        let devices = enumerator.0;
        let device = acquire(|out| method!(devices, 4, DefaultEndpoint)(devices, 0, 0, out))?;
        let client =
            acquire(|out| method!(device.0, 3, Activate)(device.0, &CLIENT, 23, null_mut(), out))?;
        let cp = client.0;
        let flags = 0x40000 | 0x80000000 | 0x08000000;
        check(method!(cp, 3, Init)(
            cp,
            0,
            flags,
            0,
            0,
            &format,
            std::ptr::null(),
        ))?;
        check(method!(cp, 13, SetEvent)(cp, event))?;
        let mut frames = 0;
        check(method!(cp, 4, ReadCount)(cp, &mut frames))?;
        let output = acquire(|out| method!(cp, 14, Service)(cp, &RENDER, out))?;
        let rp = output.0;
        check(method!(cp, 10, Action)(cp))?;
        let _started = Playing(&client);
        if ready() < 0 {
            return Err(FAIL);
        }
        while !playback.stopped() {
            if !matches!(WaitForSingleObject(event, 30), 0 | 258) {
                return Err(FAIL);
            }
            if playback.stopped() {
                break;
            }
            let mut padding = 0;
            check(method!(cp, 6, ReadCount)(cp, &mut padding))?;
            let available = frames.saturating_sub(padding);
            if available == 0 {
                continue;
            }
            let len = available
                .checked_mul(align)
                .filter(|n| *n <= i32::MAX as u32)
                .ok_or(INVALID)?;
            let mut data = null_mut();
            check(method!(rp, 3, Buffer)(rp, available, &mut data))?;
            if data.is_null() {
                method!(rp, 4, Submit)(rp, available, 2);
                return Err(FAIL);
            }
            // WASAPI can return uninitialized memory. Fill a borrowed
            // output region and silence the tail before releasing it.
            let written = playback.queue().fill(std::slice::from_raw_parts_mut(
                data.cast::<std::mem::MaybeUninit<u8>>(),
                len as usize,
            ));
            check(method!(rp, 4, Submit)(
                rp,
                available,
                if written == 0 { 2 } else { 0 },
            ))?;
            playback
                .frames
                .fetch_add((written / align as usize) as i64, Ordering::Relaxed);
        }
    }
    Ok(())
}
#[unsafe(no_mangle)]
extern "system" fn xeno_audio(playback: &Playback, ready: Started) -> i32 {
    monitor(playback, ready).err().unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;
    fn fill(q: &mut Pcm, buf: &mut [u8]) -> usize {
        // SAFETY: MaybeUninit<u8> has the same layout, and fill initializes all bytes.
        q.fill(unsafe { std::slice::from_raw_parts_mut(buf.as_mut_ptr().cast(), buf.len()) })
    }
    #[test]
    fn partial_audio_preserves_order_and_clears_underrun() {
        let mut q = Pcm::default();
        q.push(&[1, 2, 3, 4], 10);
        q.push(&[5, 6], 10);
        let mut out = [9; 5];
        assert_eq!(fill(&mut q, &mut out), 5);
        assert_eq!(out, [1, 2, 3, 4, 5]);
        assert_eq!(fill(&mut q, &mut out), 1);
        assert_eq!(out, [6, 0, 0, 0, 0]);
        assert_eq!(fill(&mut q, &mut out), 0);
        assert_eq!(out, [0; 5]);
    }
    #[test]
    fn overflow_skips_only_unplayed_blocks() {
        let mut q = Pcm::default();
        q.push(&[1, 2, 3, 4], 2);
        fill(&mut q, &mut [0; 2]);
        for x in 5..=8 {
            q.push(&[x, x], 2);
        }
        let mut out = [0; 6];
        assert_eq!(fill(&mut q, &mut out), 6);
        assert_eq!(out, [3, 4, 7, 7, 8, 8]);
        assert_eq!(q.remaining, 0);
    }
}
