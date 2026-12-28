//! Render-thread resources. Acquire all state before exposing any of it to
//! the host. A failed initialization drops all partial COM references.
use crate::com::{Com, Handle, INVALID, acquire};
use std::ptr::null_mut;

#[repr(C)]
struct Sampler {
    filter: u32,
    address: [u32; 3],
    bias: f32,
    anisotropy: u32,
    comparison: u32,
    color: [f32; 4],
    min: f32,
    max: f32,
}
const _: () = assert!(size_of::<Sampler>() == 52);

unsafe fn graphics(
    device: Handle,
    context: Handle,
    vertex: Handle,
    pixel: Handle,
) -> Result<(Com, Com), i32> {
    type NewSampler = unsafe extern "system" fn(Handle, &Sampler, *mut Handle) -> i32;
    type NewBuffer = unsafe extern "system" fn(Handle, &[u32; 6], Handle, *mut Handle) -> i32;
    type Topology = unsafe extern "system" fn(Handle, u32);
    type Shader = unsafe extern "system" fn(Handle, Handle, Handle, u32);
    type Bind = unsafe extern "system" fn(Handle, u32, u32, *const Handle);
    let desc = Sampler {
        filter: 0x15,
        address: [3; 3],
        bias: 0.,
        anisotropy: 0,
        comparison: 1,
        color: [0.; 4],
        min: 0.,
        max: f32::MAX,
    };
    // 64-byte Preview constants, dynamic, D3D11_BIND_CONSTANT_BUFFER, CPU_WRITE.
    let config = [64, 2, 4, 0x10000, 0, 0];
    // SAFETY: the preview lends a live ID3D11Device, immediate context,
    // vertex and pixel shaders from that device. The context retains its
    // own references to all bindings, independent of the returned owners.
    unsafe {
        let sampler = acquire(|p| method!(device, 23, NewSampler)(device, &desc, p))?;
        let constants = acquire(|p| method!(device, 3, NewBuffer)(device, &config, null_mut(), p))?;
        method!(context, 24, Topology)(context, 4);
        method!(context, 11, Shader)(context, vertex, null_mut(), 0);
        method!(context, 9, Shader)(context, pixel, null_mut(), 0);
        method!(context, 10, Bind)(context, 0, 1, &sampler.0);
        method!(context, 16, Bind)(context, 0, 1, &constants.0);
        Ok((sampler, constants))
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_graphics(
    device: Handle,
    context: Handle,
    vertex: Handle,
    pixel: Handle,
    bytes: i32,
    sampler: &mut Handle,
    constants: &mut Handle,
) -> i32 {
    *sampler = null_mut();
    *constants = null_mut();
    if bytes != 64 || [device, context, vertex, pixel].iter().any(|h| h.is_null()) {
        return INVALID;
    }
    // SAFETY: the render-thread adapter keeps all four objects alive and
    // consumes both transferred references on success.
    match unsafe { graphics(device, context, vertex, pixel) } {
        Ok((s, c)) => {
            *sampler = s.0;
            *constants = c.0;
            std::mem::forget((s, c));
            0
        }
        Err(hr) => hr,
    }
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_shader(
    device: Handle,
    slot: u32,
    data: *const u8,
    bytes: usize,
    out: &mut Handle,
) -> i32 {
    type Create = unsafe extern "system" fn(Handle, *const u8, usize, Handle, *mut Handle) -> i32;
    *out = null_mut();
    if device.is_null() || data.is_null() || bytes == 0 || !matches!(slot, 12 | 15 | 18) {
        return INVALID;
    }
    // SAFETY: fixed embedded shader bytecode. The only allowed slots are
    // CreateVertexShader, CreatePixelShader and CreateComputeShader.
    unsafe { method!(device, slot as usize, Create)(device, data, bytes, null_mut(), out) }
}

fn shape(layout: i32, w: i32, h: i32) -> Option<(i32, i32)> {
    if !(1..=16384).contains(&w) || !(1..=16384).contains(&h) {
        return None;
    }
    match layout {
        0 => Some((w * 4, 0)),
        1 if (w | h) & 1 == 0 => Some((w, h / 2)),
        2 if w & 1 == 0 => Some((w * 2, 0)),
        _ => None,
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_upload_frame(
    context: Handle,
    image: Handle,
    chroma: Handle,
    data: *const u8,
    length: i32,
    layout: i32,
    w: i32,
    h: i32,
) -> i32 {
    let Some((stride, extra)) = shape(layout, w, h) else {
        return INVALID;
    };
    if data.is_null() || (extra == 0) != chroma.is_null() || length < stride * (h + extra) {
        return INVALID;
    }
    // SAFETY: the checked dimensions fit the pinned packet. Map/unmap the
    // dynamic D3D textures sequentially. Only NV12 has a second plane.
    unsafe {
        let hr = crate::gpu::xeno_upload(context, image, data, length, stride, h);
        if hr < 0 || extra == 0 {
            return hr;
        }
        let offset = stride * h;
        crate::gpu::xeno_upload(
            context,
            chroma,
            data.add(offset as usize),
            length - offset,
            stride,
            extra,
        )
    }
}
#[test]
fn rejects_partial_planes() {
    assert_eq!(shape(0, 3840, 2160), Some((15360, 0)));
    assert_eq!(shape(1, 1920, 1080), Some((1920, 540)));
    assert_eq!(shape(2, 1920, 1080), Some((3840, 0)));
    assert_eq!(shape(1, 1920, 1079), None);
    assert_eq!(shape(2, 1919, 1080), None);
    assert_eq!(shape(1, i32::MAX, i32::MAX), None);
}
