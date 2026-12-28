//! Optional Windows components are resolved only from System32, never
//! from the working directory or a user-supplied path.
use crate::com::Handle;
use std::ffi::{CStr, c_char};
use std::ptr::null_mut;
#[link(name = "kernel32")]
unsafe extern "system" {
    fn LoadLibraryExW(name: *const u16, file: Handle, flags: u32) -> Handle;
    fn FreeLibrary(module: Handle) -> i32;
    fn GetProcAddress(module: Handle, name: *const c_char) -> Handle;
}
pub(super) struct SystemModule(Handle);
// SAFETY: a loader reference belongs to the process, not the opening
// thread. Lookup is thread-safe, and Drop requires exclusive ownership.
unsafe impl Send for SystemModule {}
// SAFETY: shared access can only resolve immutable module exports.
unsafe impl Sync for SystemModule {}
impl SystemModule {
    pub fn load(name: &'static str) -> Option<Self> {
        if !name.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'.') {
            return None;
        }
        let wide: Vec<u16> = name.encode_utf16().chain([0]).collect();
        // SAFETY: NUL terminated fixed module basename with LOAD_LIBRARY_SEARCH_SYSTEM32.
        let module = unsafe { LoadLibraryExW(wide.as_ptr(), null_mut(), 0x800) };
        (!module.is_null()).then_some(module).map(Self)
    }
    /// T must be the exact function pointer type of the given Windows export.
    /// The caller must retain this module for the lifetime of the pointer.
    pub unsafe fn export<T: Copy>(&self, name: &'static CStr) -> Option<T> {
        if size_of::<T>() != size_of::<Handle>() {
            return None;
        }
        // SAFETY: live module and static NUL-terminated export name.
        let p = unsafe { GetProcAddress(self.0, name.as_ptr()) };
        if p.is_null() {
            return None;
        }
        // SAFETY: the caller enforces the exported ABI and module lifetime.
        Some(unsafe { std::mem::transmute_copy(&p) })
    }
}
impl Drop for SystemModule {
    fn drop(&mut self) {
        // SAFETY: balances exactly one LoadLibraryExW reference.
        unsafe {
            FreeLibrary(self.0);
        }
    }
}
