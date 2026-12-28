//! Offline integration test for the capture ABI. Feed --reader-only's
//! generated 640x360 MP4 through the same IMFMediaSource path as a device.
//! No input device, desktop pixels or live microphone are accessed.
extern crate xeno_core;

use std::ffi::c_void;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::ptr::null_mut;
type Ptr = *mut c_void;
const VIDEO: u32 = 0xffff_fffc;
const AUDIO: u32 = 0xffff_fffd;

#[repr(C)]
#[derive(Default)]
struct Format {
    width: i32,
    height: i32,
    stride: i32,
    n: i32,
    d: i32,
    full: i32,
    bt601: i32,
    sample_rate: i32,
    channels: i32,
}
#[repr(C)]
#[derive(Default)]
struct Locked {
    buffer: Ptr,
    data: Ptr,
    length: u32,
}

#[link(name = "ole32")]
unsafe extern "system" {
    fn CoInitializeEx(reserved: Ptr, flags: u32) -> i32;
    fn CoUninitialize();
}
#[link(name = "mfplat")]
unsafe extern "system" {
    fn MFStartup(version: u32, flags: u32) -> i32;
    fn MFShutdown() -> i32;
}
#[link(name = "mf")]
unsafe extern "system" {
    fn MFCreateSourceResolver(out: &mut Ptr) -> i32;
}
#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateWaitableTimerW(attrs: Ptr, manual: i32, name: Ptr) -> Ptr;
    fn WaitForSingleObject(handle: Ptr, timeout_ms: u32) -> u32;
    fn SetWaitableTimer(
        timer: Ptr,
        due: &i64,
        period: i32,
        callback: Ptr,
        arg: Ptr,
        resume: i32,
    ) -> i32;
}
// Test the exported interfaces used by the adapter, including ownership.
unsafe extern "system" {
    fn xeno_callback(out: &mut Ptr) -> i32;
    fn xeno_open_reader(source: Ptr, callback: Ptr, rgb: i32, out: &mut Ptr) -> i32;
    fn xeno_select_stream(reader: Ptr, stream: u32, index: i32) -> i32;
    fn xeno_convert(reader: Ptr, stream: u32) -> i32;
    fn xeno_format(reader: Ptr, stream: u32, layout: i32, out: &mut Format) -> i32;
    fn xeno_read(
        cb: Ptr,
        reader: Ptr,
        stream: u32,
        cancel: Ptr,
        flags: &mut u32,
        time: &mut i64,
        sample: &mut Ptr,
    ) -> i32;
    fn xeno_flush(cb: Ptr, reader: Ptr, stream: u32);
    fn xeno_lock_sample(sample: Ptr, out: &mut Locked) -> i32;
    fn xeno_unlock_sample(view: &mut Locked);
}

fn success(hr: i32) {
    assert!(hr >= 0, "HRESULT {hr:#010x}");
}

struct Mf;
impl Drop for Mf {
    fn drop(&mut self) {
        // SAFETY: constructed once after both initializations on this thread.
        unsafe {
            MFShutdown();
            CoUninitialize();
        }
    }
}
struct Com(Ptr);
impl Com {
    fn take(hr: i32, ptr: Ptr) -> Self {
        success(hr);
        assert!(!ptr.is_null());
        Self(ptr)
    }
    unsafe fn slot(&self, index: usize) -> Ptr {
        // SAFETY: callers specify a valid method of the acquired interface.
        unsafe { *(*self.0.cast::<*const Ptr>()).add(index) }
    }
}
impl Drop for Com {
    fn drop(&mut self) {
        type Release = unsafe extern "system" fn(Ptr) -> u32;
        // SAFETY: Com owns one IUnknown reference.
        unsafe {
            std::mem::transmute::<Ptr, Release>(self.slot(2))(self.0);
        }
    }
}
struct Source(Com);
impl Drop for Source {
    fn drop(&mut self) {
        type Shutdown = unsafe extern "system" fn(Ptr) -> i32;
        // SAFETY: the source reference was queried for IMFMediaSource.
        unsafe {
            std::mem::transmute::<Ptr, Shutdown>(self.0.slot(12))(self.0.0);
        }
    }
}

fn resolve(path: &[u16]) -> Source {
    type Create = unsafe extern "system" fn(Ptr, *const u16, u32, Ptr, &mut i32, &mut Ptr) -> i32;
    type Query = unsafe extern "system" fn(Ptr, &[u32; 4], &mut Ptr) -> i32;
    let iid = [0x279a808d, 0x40c8aec7, 0xb4a66b9c, 0x668ac792];
    let mut p = null_mut();
    let mut kind = -1;
    // SAFETY: MF is started, path is a NUL-terminated fixture name.
    // CreateObjectFromURL returns IUnknown, so query the source explicitly.
    unsafe {
        let resolver = Com::take(MFCreateSourceResolver(&mut p), p);
        let create = std::mem::transmute::<Ptr, Create>(resolver.slot(3));
        let unknown = Com::take(
            create(resolver.0, path.as_ptr(), 1, null_mut(), &mut kind, &mut p),
            p,
        );
        assert_eq!(kind, 0);
        let query = std::mem::transmute::<Ptr, Query>(unknown.slot(0));
        Source(Com::take(query(unknown.0, &iid, &mut p), p))
    }
}

fn verify(path: &[u16], stream: u32, processing: i32) {
    let source = resolve(path);
    let mut p = null_mut();
    let video = stream == VIDEO;
    // SAFETY: each owner lives through its last call on this MTA. Both
    // readers retain their callback while requests are outstanding. Timer
    // expiry cancels a missing sample instead of leaving an unbounded wait.
    unsafe {
        let cb = Com::take(xeno_callback(&mut p), p);
        let reader = Com::take(xeno_open_reader(source.0.0, cb.0, processing, &mut p), p);
        assert_eq!(
            xeno_select_stream(reader.0, stream, if video { 0 } else { -1 }),
            0
        );
        success(xeno_convert(reader.0, stream));
        let mut fmt = Format::default();
        assert_eq!(xeno_format(reader.0, stream, 0, &mut fmt), 0);
        if video {
            assert_eq!((fmt.width, fmt.height), (640, 360));
            assert!(fmt.stride.unsigned_abs() >= 640 * 4);
        } else {
            assert_eq!((fmt.sample_rate, fmt.channels), (48000, 2));
        }
        let timer = CreateWaitableTimerW(null_mut(), 1, null_mut());
        assert!(!timer.is_null());
        let cancel = OwnedHandle::from_raw_handle(timer);
        let mut time = -1;
        let mut flags = 0;
        for _ in 0..8 {
            assert_ne!(
                SetWaitableTimer(timer, &-50_000_000, 0, null_mut(), null_mut(), 0),
                0
            );
            let prev = time;
            let hr = xeno_read(
                cb.0,
                reader.0,
                stream,
                cancel.as_raw_handle(),
                &mut flags,
                &mut time,
                &mut p,
            );
            if hr != 0 {
                xeno_flush(cb.0, reader.0, stream);
            }
            let sample = Com::take(hr, p);
            assert!(time >= prev && flags & 3 == 0);
            let mut view = Locked::default();
            success(xeno_lock_sample(sample.0, &mut view));
            let size = view.length;
            xeno_unlock_sample(&mut view);
            assert!(view.buffer.is_null() && view.data.is_null() && view.length == 0);
            assert!(if video {
                size >= 640 * 360 * 4
            } else {
                size > 0 && size % 4 == 0
            });
        }
        // The cancellation event has precedence even if a sample is ready.
        assert_ne!(
            SetWaitableTimer(timer, &-1, 0, null_mut(), null_mut(), 0),
            0
        );
        assert_eq!(WaitForSingleObject(timer, 1000), 0);
        let result = xeno_read(
            cb.0,
            reader.0,
            stream,
            cancel.as_raw_handle(),
            &mut flags,
            &mut time,
            &mut p,
        );
        xeno_flush(cb.0, reader.0, stream);
        if !p.is_null() {
            drop(Com(p));
        }
        assert_eq!(result, 1);
    }
}

#[test]
#[ignore = "set XENO_READER_FIXTURE to the local MP4 produced by --reader-only"]
fn capture_from_media_source() {
    let path =
        std::path::PathBuf::from(std::env::var_os("XENO_READER_FIXTURE").expect("missing fixture"));
    assert!(
        matches!(path.components().next(),Some(std::path::Component::Prefix(p)) if matches!(p.kind(),std::path::Prefix::Disk(_)))
    );
    assert!(path.is_absolute() && path.extension() == Some("mp4".as_ref()) && path.is_file());
    let path: Vec<_> = path.as_os_str().encode_wide().chain([0]).collect();
    // SAFETY: the test thread owns this MTA and media runtime until all
    // source readers and callbacks are released.
    let _mf = unsafe {
        success(CoInitializeEx(null_mut(), 0));
        let hr = MFStartup(0x20070, 0);
        if hr < 0 {
            CoUninitialize();
            success(hr);
        }
        Mf
    };
    for _ in 0..4 {
        verify(&path, VIDEO, 1);
        verify(&path, VIDEO, 2);
        verify(&path, AUDIO, 0);
    }
}
