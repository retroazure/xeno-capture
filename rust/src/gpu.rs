//! Windows x64 D3D11 submission. The renderer owns the immediate context,
//! swap chain and all views. Borrows end before the call returns. No COM
//! object is retained, used off the render thread or stored across resize.
use std::ffi::c_void;
use std::ptr::{self, null_mut};

type Handle = *mut c_void;
const INVALID: i32 = 0x80070057u32 as i32;
#[repr(C)]
#[derive(Default)]
struct Map {
    data: *mut u8,
    pitch: u32,
    depth: u32,
}
#[repr(C)]
#[derive(Default)]
struct Present {
    count: u32,
    rects: Handle,
    scroll: Handle,
    offset: Handle,
}
#[repr(C)]
struct Viewport {
    x: f32,
    y: f32,
    width: f32,
    height: f32,
    min: f32,
    max: f32,
}
const _: () =
    assert!(size_of::<Map>() == 16 && size_of::<Present>() == 32 && size_of::<Viewport>() == 24);

// A single transition covers an entire motion pass and clears all read/write
// bindings before another pass can repurpose a texture.
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_compute(
    context: Handle,
    shader: Handle,
    constants: Handle,
    linear: Handle,
    params: &[u8; 32],
    sources: &[Handle; 5],
    targets: &[Handle; 3],
    x: u32,
    y: u32,
) -> i32 {
    type Bind = unsafe extern "system" fn(Handle, u32, u32, *const Handle);
    type RenderTargets = unsafe extern "system" fn(Handle, u32, *const Handle, Handle);
    type Uav = unsafe extern "system" fn(Handle, u32, u32, *const Handle, *const u32);
    type Shader = unsafe extern "system" fn(Handle, Handle, Handle, u32);
    type Dispatch = unsafe extern "system" fn(Handle, u32, u32, u32);
    let empty = [null_mut(); 5];
    if context.is_null() || constants.is_null() || shader.is_null() || x > 65535 || y > 65535 {
        return INVALID;
    }
    // SAFETY: pinned stack arrays have the exact sizes declared in the ABI.
    // The host owns all views through dispatch. The dynamic constant buffer
    // is 32 bytes and is mapped only for the copy, not for submission.
    unsafe {
        method!(context, 8, Bind)(context, 0, 2, empty.as_ptr());
        method!(context, 33, RenderTargets)(context, 0, ptr::null(), null_mut());
        let hr = xeno_upload(context, constants, params.as_ptr(), 32, 32, 1);
        if hr < 0 {
            return hr;
        }
        let read = method!(context, 67, Bind);
        let write = method!(context, 68, Uav);
        let set = method!(context, 69, Shader);
        method!(context, 71, Bind)(context, 0, 1, &constants);
        method!(context, 70, Bind)(context, 0, 1, &linear);
        read(context, 0, 5, sources.as_ptr());
        write(context, 0, 3, targets.as_ptr(), ptr::null());
        set(context, shader, null_mut(), 0);
        method!(context, 41, Dispatch)(context, x, y, 1);
        read(context, 0, 5, empty.as_ptr());
        write(context, 0, 3, empty.as_ptr(), ptr::null());
        set(context, null_mut(), null_mut(), 0);
    }
    0
}

struct Mapping {
    context: Handle,
    texture: Handle,
}
impl Drop for Mapping {
    fn drop(&mut self) {
        type Unmap = unsafe extern "system" fn(Handle, Handle, u32);
        // SAFETY: constructed only after successful Map for this subresource.
        unsafe { method!(self.context, 15, Unmap)(self.context, self.texture, 0) }
    }
}

pub(crate) unsafe fn xeno_upload(
    context: Handle,
    texture: Handle,
    bytes: *const u8,
    len: i32,
    pitch: i32,
    rows: i32,
) -> i32 {
    if context.is_null()
        || texture.is_null()
        || bytes.is_null()
        || rows <= 0
        || pitch <= 0
        || pitch.checked_mul(rows).is_none_or(|n| n > len)
    {
        return INVALID;
    }
    let mut mapped = Map::default();
    type MapFn = unsafe extern "system" fn(Handle, Handle, u32, u32, u32, *mut Map) -> i32;
    // SAFETY: caller provides a dynamic texture created for exactly this plane.
    let result = unsafe { method!(context, 14, MapFn)(context, texture, 0, 4, 0, &mut mapped) };
    if result < 0 {
        return result;
    }
    let _mapping = Mapping { context, texture };
    let (row, step) = (pitch as usize, mapped.pitch as usize);
    if mapped.data.is_null() || step < row {
        return INVALID;
    }
    // SAFETY: source packet is pinned and checked. D3D owns the distinct
    // destination for rows scanlines until the guard unmaps it.
    unsafe {
        if step == row {
            ptr::copy_nonoverlapping(bytes, mapped.data, row * rows as usize)
        } else {
            for y in 0..rows as usize {
                ptr::copy_nonoverlapping(bytes.add(y * row), mapped.data.add(y * step), row)
            }
        }
    }
    0
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_draw(
    context: Handle,
    target: Handle,
    viewport: &Viewport,
    shader: Handle,
    restore: Handle,
    raw: i32,
) {
    type Clear = unsafe extern "system" fn(Handle, Handle, *const f32);
    type SetViewport = unsafe extern "system" fn(Handle, u32, *const Viewport);
    type Shader = unsafe extern "system" fn(Handle, Handle, Handle, u32);
    type Draw = unsafe extern "system" fn(Handle, u32, u32);
    type Resources = unsafe extern "system" fn(Handle, u32, u32, *const Handle);
    // SAFETY: the renderer supplies its owned immediate context and bound views,
    // a valid viewport and a matching restore shader for each override.
    unsafe {
        if !target.is_null() {
            method!(context, 50, Clear)(context, target, [0.0, 0.0, 0.0, 1.0].as_ptr())
        }
        method!(context, 44, SetViewport)(context, 1, viewport);
        let bind = method!(context, 9, Shader);
        if !shader.is_null() {
            bind(context, shader, null_mut(), 0)
        }
        method!(context, 13, Draw)(context, 3, 0);
        if !shader.is_null() {
            bind(context, restore, null_mut(), 0)
        }
        if raw != 0 {
            method!(context, 8, Resources)(context, 2, 2, [null_mut(); 2].as_ptr())
        }
    }
}

pub(crate) unsafe fn present(swap: Handle, blocking: i32, sync: u32) -> i32 {
    if swap.is_null() {
        return INVALID;
    }
    type Flip = unsafe extern "system" fn(Handle, u32, u32) -> i32;
    type TryFlip = unsafe extern "system" fn(Handle, u32, u32, *const Present) -> i32;
    // SAFETY: the live IDXGISwapChain1 stays bound on the same thread.
    unsafe {
        if blocking != 0 {
            method!(swap, 8, Flip)(swap, sync, 0)
        } else {
            method!(swap, 22, TryFlip)(swap, sync, 8, &Present::default())
        }
    }
}
