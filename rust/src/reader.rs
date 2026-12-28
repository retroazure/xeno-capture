//! Asynchronous IMFSourceReaderCallback. One pending read, one retained
//! sample at most. A late MF callback keeps the notification handles alive
//! via its own COM reference, even after the capture worker closes.
use crate::com::{Com, FAIL, Handle, INVALID, acquire, check};
use crate::windows::WaitForMultipleObjects;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::ptr::null_mut;
use std::sync::{
    Mutex, MutexGuard,
    atomic::{AtomicU32, Ordering},
};

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateEventW(attr: Handle, manual: i32, initial: i32, name: *const u16) -> Handle;
    fn SetEvent(event: Handle) -> i32;
    fn WaitForSingleObject(event: Handle, timeout: u32) -> u32;
}
fn event() -> Result<OwnedHandle, i32> {
    // SAFETY: unnamed, auto-reset, non-inheritable event owned by the callback.
    unsafe {
        let handle = CreateEventW(null_mut(), 0, 0, std::ptr::null());
        if handle.is_null() {
            Err(FAIL)
        } else {
            Ok(OwnedHandle::from_raw_handle(handle))
        }
    }
}

type Object = *mut Callback;
#[repr(C)]
struct Methods {
    query: unsafe extern "system" fn(Object, *const [u8; 16], *mut Object) -> i32,
    add: unsafe extern "system" fn(Object) -> u32,
    release: unsafe extern "system" fn(Object) -> u32,
    read: unsafe extern "system" fn(Object, i32, u32, u32, i64, Handle) -> i32,
    flush: unsafe extern "system" fn(Object, u32) -> i32,
    event: unsafe extern "system" fn(Object, u32, Handle) -> i32,
}
static METHODS: Methods = Methods {
    query,
    add,
    release,
    read: on_sample,
    flush: on_flush,
    event: on_event,
};

struct Sample(Com);
// SAFETY: only IMFSample references handed off from an MF MTA worker
// to the capture MTA enter this slot. No concurrent access to the sample.
unsafe impl Send for Sample {}

#[derive(Default)]
struct Slot {
    pending: bool,
    status: i32,
    flags: u32,
    time: i64,
    sample: Option<Sample>,
}
#[repr(C)]
struct Callback {
    methods: &'static Methods,
    refs: AtomicU32,
    slot: Mutex<Slot>,
    ready: OwnedHandle,
    flushed: OwnedHandle,
}
impl Callback {
    fn slot(&self) -> MutexGuard<'_, Slot> {
        self.slot.lock().unwrap_or_else(|e| e.into_inner())
    }
    fn create() -> Result<Box<Self>, i32> {
        Ok(Box::new(Self {
            methods: &METHODS,
            refs: AtomicU32::new(1),
            slot: Mutex::new(Slot::default()),
            ready: event()?,
            flushed: event()?,
        }))
    }
}

const UNKNOWN: [u8; 16] = [0, 0, 0, 0, 0, 0, 0, 0, 0xc0, 0, 0, 0, 0, 0, 0, 0x46];
const READER: [u8; 16] = [
    0x99, 0x8d, 0xec, 0xde, 0x1d, 0xfa, 0x82, 0x4d, 0x84, 0xc2, 0x2c, 0x89, 0x69, 0x94, 0x48, 0x67,
];

unsafe extern "system" fn query(this: Object, iid: *const [u8; 16], out: *mut Object) -> i32 {
    if iid.is_null() || out.is_null() {
        return 0x80004003u32 as i32;
    }
    // SAFETY: COM supplies a live self, REFIID and writable output pointer.
    unsafe {
        *out = null_mut();
        if *iid != UNKNOWN && *iid != READER {
            return 0x80004002u32 as i32;
        }
        add(this);
        *out = this;
    }
    0
}
unsafe extern "system" fn add(this: Object) -> u32 {
    // SAFETY: caller holds a reference throughout AddRef.
    unsafe { (*this).refs.fetch_add(1, Ordering::Relaxed).wrapping_add(1) }
}
unsafe extern "system" fn release(this: Object) -> u32 {
    // SAFETY: Release consumes exactly one COM reference. The last one
    // recovers the allocation originally handed out by xeno_callback.
    unsafe {
        let left = (*this).refs.fetch_sub(1, Ordering::AcqRel).wrapping_sub(1);
        if left == 0 {
            drop(Box::from_raw(this));
        }
        left
    }
}
unsafe extern "system" fn on_sample(
    this: Object,
    status: i32,
    _stream: u32,
    flags: u32,
    time: i64,
    sample: Handle,
) -> i32 {
    type Add = unsafe extern "system" fn(Handle) -> u32;
    // SAFETY: MF holds a callback reference. Take an independent reference
    // to the borrowed successful sample before signaling the capture worker.
    unsafe {
        let callback = &*this;
        let mut slot = callback.slot();
        if !slot.pending {
            return 0;
        }
        slot.pending = false;
        slot.status = status;
        slot.flags = flags;
        slot.time = time;
        if status >= 0 && !sample.is_null() {
            method!(sample, 1, Add)(sample);
            slot.sample = Some(Sample(Com(sample)));
        }
        SetEvent(callback.ready.as_raw_handle());
    }
    0
}
unsafe extern "system" fn on_flush(this: Object, _stream: u32) -> i32 {
    // SAFETY: the owner of the COM call keeps both events alive.
    unsafe {
        SetEvent((*this).flushed.as_raw_handle());
    }
    0
}
unsafe extern "system" fn on_event(_: Object, _stream: u32, _event: Handle) -> i32 {
    0
}

#[unsafe(no_mangle)]
extern "system" fn xeno_callback(out: &mut Object) -> i32 {
    *out = null_mut();
    match Callback::create() {
        Ok(owner) => {
            *out = Box::into_raw(owner);
            0
        }
        Err(hr) => hr,
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_read(
    callback: &Callback,
    reader: Handle,
    stream: u32,
    cancel: Handle,
    flags: &mut u32,
    time: &mut i64,
    sample: &mut Handle,
) -> i32 {
    type Read = unsafe extern "system" fn(Handle, u32, u32, Handle, Handle, Handle, Handle) -> i32;
    *sample = null_mut();
    *flags = 0;
    *time = 0;
    if reader.is_null() || cancel.is_null() {
        return INVALID;
    }
    {
        let mut slot = callback.slot();
        if slot.pending || slot.sample.is_some() {
            return FAIL;
        }
        slot.pending = true;
    }
    // SAFETY: capture worker owns the reader, callback and borrowed token
    // handle throughout. Async ReadSample requires null output arguments.
    unsafe {
        let hr = method!(reader, 9, Read)(
            reader,
            stream,
            0,
            null_mut(),
            null_mut(),
            null_mut(),
            null_mut(),
        );
        if hr < 0 {
            callback.slot().pending = false;
            return hr;
        }
        let events = [cancel, callback.ready.as_raw_handle()];
        match WaitForMultipleObjects(2, events.as_ptr(), 0, u32::MAX) {
            0 => return 1,
            1 => {}
            _ => return FAIL,
        }
    }
    let mut slot = callback.slot();
    *flags = slot.flags;
    *time = slot.time;
    if let Some(Sample(owned)) = slot.sample.take() {
        *sample = owned.0;
        std::mem::forget(owned);
    }
    slot.status
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_flush(callback: &Callback, reader: Handle, stream: u32) {
    type Flush = unsafe extern "system" fn(Handle, u32) -> i32;
    if reader.is_null() {
        return;
    }
    let pending = {
        let mut slot = callback.slot();
        std::mem::take(&mut slot.pending)
    };
    if pending {
        // SAFETY: reader still owned by the capture worker. No mutex is held
        // during the driver call. The same 250 ms cap applies on disconnect.
        unsafe {
            if method!(reader, 10, Flush)(reader, stream) >= 0 {
                WaitForSingleObject(callback.flushed.as_raw_handle(), 250);
            }
        }
    }
}

#[repr(C)]
#[derive(Default)]
struct LockedSample {
    buffer: Handle,
    data: Handle,
    length: u32,
}
const _: () = assert!(size_of::<LockedSample>() == 24);
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_lock_sample(sample: Handle, out: &mut LockedSample) -> i32 {
    type Convert = unsafe extern "system" fn(Handle, *mut Handle) -> i32;
    type Lock = unsafe extern "system" fn(Handle, *mut Handle, *mut u32, *mut u32) -> i32;
    *out = LockedSample::default();
    if sample.is_null() {
        return INVALID;
    }
    // SAFETY: the capture MTA owns a live IMFSample throughout conversion.
    // Transfer the contiguous buffer reference only when Lock succeeds.
    unsafe {
        let buffer = match acquire(|p| method!(sample, 41, Convert)(sample, p)) {
            Ok(b) => b,
            Err(hr) => return hr,
        };
        let mut capacity = 0;
        if let Err(hr) = check(method!(buffer.0, 3, Lock)(
            buffer.0,
            &mut out.data,
            &mut capacity,
            &mut out.length,
        )) {
            return hr;
        }
        out.buffer = buffer.0;
        std::mem::forget(buffer);
        if out.length > capacity || (out.length != 0 && out.data.is_null()) {
            xeno_unlock_sample(out);
            return INVALID;
        }
    }
    0
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_unlock_sample(sample: &mut LockedSample) {
    type Unlock = unsafe extern "system" fn(Handle) -> i32;
    let b = std::mem::take(sample).buffer;
    if !b.is_null() {
        // SAFETY: consume the single successful lock before releasing it.
        unsafe {
            method!(b, 4, Unlock)(b);
            drop(Com(b));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn late_notification_and_reference_lifetime() {
        let mut p = null_mut();
        assert_eq!(xeno_callback(&mut p), 0);
        // SAFETY: the returned interface and its QI references stay alive
        // until their corresponding explicit releases.
        unsafe {
            let mut other = null_mut();
            assert_eq!(query(p, &READER, &mut other), 0);
            assert_eq!(other, p);
            assert_eq!(release(p), 1);
            let cb = &*other;
            on_sample(other, 0, 0, 5, 7, null_mut());
            assert_eq!(WaitForSingleObject(cb.ready.as_raw_handle(), 0), 258);
            cb.slot().pending = true;
            on_sample(other, FAIL, 0, 3, 111, null_mut());
            assert_eq!(WaitForSingleObject(cb.ready.as_raw_handle(), 0), 0);
            assert_eq!(cb.slot().status, FAIL);
            on_sample(other, 0, 0, 5, 222, null_mut());
            assert_eq!(cb.slot().time, 111);
            on_flush(other, 0);
            assert_eq!(WaitForSingleObject(cb.flushed.as_raw_handle(), 0), 0);
            assert_eq!(release(other), 0);
        }
    }
}
