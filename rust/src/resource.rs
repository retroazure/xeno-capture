//! Resource ownership for the immediate D3D11 renderer. Publish references
//! only after every requested view is ready. Temporary owners roll back any
//! partial allocation on error.
use crate::com::{Com, FAIL, Handle, INVALID, acquire};
use crate::system::SystemModule;
use std::ptr::null_mut;
use std::sync::OnceLock;

#[repr(C)]
#[derive(Default)]
pub(super) struct TextureDesc {
    pub width: u32,
    pub height: u32,
    pub mips: u32,
    pub layers: u32,
    pub format: u32,
    pub samples: u32,
    pub quality: u32,
    pub usage: u32,
    pub bind: u32,
    pub cpu: u32,
    pub misc: u32,
}
const _: () = assert!(size_of::<TextureDesc>() == 44);

#[unsafe(no_mangle)]
extern "system" fn xeno_device(device: &mut Handle, context: &mut Handle) -> i32 {
    type Create = unsafe extern "system" fn(
        Handle,
        u32,
        Handle,
        u32,
        Handle,
        u32,
        u32,
        &mut Handle,
        Handle,
        &mut Handle,
    ) -> i32;
    static LIB: OnceLock<Option<SystemModule>> = OnceLock::new();
    *device = null_mut();
    *context = null_mut();
    let Some(dll) = LIB.get_or_init(|| SystemModule::load("d3d11.dll")) else {
        return FAIL;
    };
    // SAFETY: D3D11CreateDevice uses SDK version 7, hardware driver,
    // implicit feature-level list and BGRA support for Windows capture.
    unsafe {
        let Some(create) = dll.export::<Create>(c"D3D11CreateDevice") else {
            return FAIL;
        };
        let hr = create(
            null_mut(),
            1,
            null_mut(),
            0x20,
            null_mut(),
            0,
            7,
            device,
            null_mut(),
            context,
        );
        if hr >= 0 && (device.is_null() || context.is_null()) {
            for out in [device, context] {
                if !out.is_null() {
                    drop(Com(std::mem::replace(out, null_mut())));
                }
            }
            return FAIL;
        }
        hr
    }
}

#[repr(C)]
struct Surface {
    texture: Handle,
    view: Handle,
    attachment: Handle,
}
const _: () = assert!(size_of::<Surface>() == 24);

unsafe fn view(device: Handle, texture: Handle, slot: usize) -> Result<Com, i32> {
    type Make = unsafe extern "system" fn(Handle, Handle, Handle, *mut Handle) -> i32;
    // SAFETY: a typed texture on this device with bind flags matching
    // the requested SRV, UAV or RTV. D3D infers the default descriptor.
    unsafe { acquire(|out| method!(device, slot, Make)(device, texture, null_mut(), out)) }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_view(device: Handle, texture: Handle, out: &mut Handle) -> i32 {
    *out = null_mut();
    if device.is_null() || texture.is_null() {
        return INVALID;
    }
    // SAFETY: the owner holds both references until the call returns.
    match unsafe { view(device, texture, 7) } {
        Ok(v) => {
            *out = v.into_raw();
            0
        }
        Err(hr) => hr,
    }
}

unsafe fn create_surface(device: Handle, desc: &TextureDesc, views: bool) -> Result<Surface, i32> {
    type Create = unsafe extern "system" fn(Handle, &TextureDesc, Handle, *mut Handle) -> i32;
    if device.is_null()
        || !(1..=16384).contains(&desc.width)
        || !(1..=16384).contains(&desc.height)
        || desc.layers != 1
        || desc.mips != 1
        || desc.samples != 1
        || desc.quality != 0
        || desc.misc != 0
        || views && !matches!(desc.bind, 0x28 | 0x88)
    {
        return Err(INVALID);
    }
    // SAFETY: the device stays alive through creation. Every acquired
    // reference drops locally if the next step fails.
    unsafe {
        let texture = acquire(|out| method!(device, 5, Create)(device, desc, null_mut(), out))?;
        let (srv, target) = if views {
            let srv = view(device, texture.0, 7)?;
            let target = view(device, texture.0, if desc.bind == 0x28 { 9 } else { 8 })?;
            (srv.into_raw(), target.into_raw())
        } else {
            (null_mut(), null_mut())
        };
        Ok(Surface {
            texture: texture.into_raw(),
            view: srv,
            attachment: target,
        })
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_surface(
    device: Handle,
    desc: &TextureDesc,
    views: i32,
    out: &mut Surface,
) -> i32 {
    *out = Surface {
        texture: null_mut(),
        view: null_mut(),
        attachment: null_mut(),
    };
    // SAFETY: synchronous render-thread call with matching C layout.
    match unsafe { create_surface(device, desc, views != 0) } {
        Ok(s) => {
            *out = s;
            0
        }
        Err(hr) => hr,
    }
}

#[repr(C)]
#[derive(Default)]
struct Mapped {
    data: *const u8,
    pitch: u32,
    depth: u32,
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_readback(
    ctx: Handle,
    staging: Handle,
    output: *mut u8,
    len: i32,
) -> i32 {
    type Describe = unsafe extern "system" fn(Handle, &mut TextureDesc);
    type Map = unsafe extern "system" fn(Handle, Handle, u32, u32, u32, &mut Mapped) -> i32;
    type Unmap = unsafe extern "system" fn(Handle, Handle, u32);
    if ctx.is_null() || staging.is_null() || output.is_null() || len <= 0 {
        return INVALID;
    }
    // SAFETY: the staging texture and context are borrowed on their owning
    // render thread. The adapter pins a disjoint allocation for exactly len
    // bytes. Read only visible scanlines, never driver padding.
    unsafe {
        let mut desc = TextureDesc::default();
        method!(staging, 10, Describe)(staging, &mut desc);
        if desc.usage != 3
            || !matches!(desc.format, 28 | 87)
            || desc.width == 0
            || desc.height == 0
            || desc
                .width
                .checked_mul(desc.height)
                .and_then(|n| n.checked_mul(4))
                != Some(len as u32)
        {
            return INVALID;
        }
        let mut map = Mapped::default();
        let hr = method!(ctx, 14, Map)(ctx, staging, 0, 1, 0, &mut map);
        if hr < 0 {
            return hr;
        }
        let row = desc.width as usize * 4;
        let pitch = map.pitch as usize;
        let valid = !map.data.is_null() && pitch >= row;
        if valid {
            if pitch == row {
                std::ptr::copy_nonoverlapping(map.data, output, len as usize);
            } else {
                for y in 0..desc.height as usize {
                    std::ptr::copy_nonoverlapping(
                        map.data.add(pitch * y),
                        output.add(row * y),
                        row,
                    );
                }
            }
        }
        method!(ctx, 15, Unmap)(ctx, staging, 0);
        if !valid {
            return INVALID;
        }
        if desc.format == 28 {
            for px in std::slice::from_raw_parts_mut(output, len as usize)
                .as_chunks_mut::<4>()
                .0
            {
                px.swap(0, 2);
            }
        }
        0
    }
}
