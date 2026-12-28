//! An MMCSS registration belongs to the calling OS thread. The managed
//! worker owns the token and disposes it synchronously, even on exceptions.
use crate::{com::Handle, system::SystemModule};
use std::sync::{
    OnceLock,
    atomic::{AtomicI32, Ordering::Relaxed},
};

type Register = unsafe extern "system" fn(*const u16, *mut u32) -> Handle;
type Revert = unsafe extern "system" fn(Handle) -> i32;
struct Avrt {
    _module: SystemModule,
    register: Register,
    revert: Revert,
}
#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetCurrentThreadId() -> u32;
}

fn avrt() -> Option<&'static Avrt> {
    static API: OnceLock<Option<Avrt>> = OnceLock::new();
    API.get_or_init(|| {
        let module = SystemModule::load("avrt.dll")?;
        // SAFETY: signatures match avrt.h and both exports are retained
        // together with the library until all worker threads exit.
        unsafe {
            Some(Avrt {
                register: module.export(c"AvSetMmThreadCharacteristicsW")?,
                revert: module.export(c"AvRevertMmThreadCharacteristics")?,
                _module: module,
            })
        }
    })
    .as_ref()
}

static ACTIVE: AtomicI32 = AtomicI32::new(0);
static FAILURES: AtomicI32 = AtomicI32::new(0);
#[unsafe(no_mangle)]
extern "system" fn xeno_mmcss_count(failures: i32) -> i32 {
    if failures == 0 {
        ACTIVE.load(Relaxed)
    } else {
        FAILURES.load(Relaxed)
    }
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_mmcss_enter(task: *const u16, owner: &mut u32) -> Handle {
    *owner = 0;
    let Some(api) = avrt() else {
        return std::ptr::null_mut();
    };
    let mut index = 0;
    // SAFETY: the adapter pins a terminated UTF-16 profile name for this call.
    let handle = unsafe { (api.register)(task, &mut index) };
    if !handle.is_null() {
        // SAFETY: no preconditions.
        *owner = unsafe { GetCurrentThreadId() };
        ACTIVE.fetch_add(1, Relaxed);
    }
    handle
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_mmcss_exit(handle: Handle, owner: u32) -> i32 {
    if handle.is_null() {
        return 1;
    }
    // SAFETY: no preconditions. Never consume a different thread's token.
    if unsafe { GetCurrentThreadId() } != owner {
        return 0;
    }
    let Some(api) = avrt() else { return 0 };
    // SAFETY: the worker calls this once for a successful registration.
    if unsafe { (api.revert)(handle) } == 0 {
        FAILURES.fetch_add(1, Relaxed);
    }
    ACTIVE.fetch_sub(1, Relaxed);
    1
}
