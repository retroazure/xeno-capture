//! One owned COM reference on the current thread. Neither Send nor Sync.
use std::ffi::c_void;
use std::ptr::null_mut;
pub(crate) type Handle = *mut c_void;
pub(crate) const INVALID: i32 = 0x80070057u32 as i32;
pub(crate) const FAIL: i32 = 0x80004005u32 as i32;
pub(crate) struct Com(pub(crate) Handle);
impl Com {
    pub(crate) fn into_raw(self) -> Handle {
        let raw = self.0;
        std::mem::forget(self);
        raw
    }
}
impl Drop for Com {
    fn drop(&mut self) {
        type Release = unsafe extern "system" fn(Handle) -> u32;
        // SAFETY: every successful acquire transfers a single AddRef.
        unsafe {
            method!(self.0, 2, Release)(self.0);
        }
    }
}
pub(crate) fn check(hr: i32) -> Result<(), i32> {
    if hr < 0 { Err(hr) } else { Ok(()) }
}
/// The call must return a live, owned IUnknown-compatible reference on success.
pub(crate) unsafe fn acquire(call: impl FnOnce(*mut Handle) -> i32) -> Result<Com, i32> {
    let mut handle = null_mut();
    check(call(&mut handle))?;
    if handle.is_null() {
        Err(FAIL)
    } else {
        Ok(Com(handle))
    }
}
