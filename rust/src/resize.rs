//! CPU recording fallback. Draw into the caller's pinned BGRA buffer
//! directly. No scan pointer or image handle survives a resize call.
use crate::com::{FAIL, Handle, INVALID};
use crate::system::SystemModule;
use std::ptr::null_mut;

#[repr(C)]
struct Startup {
    version: u32,
    debug: Handle,
    suppress_thread: i32,
    suppress_codecs: i32,
}
const _: () = assert!(size_of::<Startup>() == 24);
type Dispose = unsafe extern "system" fn(Handle) -> i32;
type SetMode = unsafe extern "system" fn(Handle, i32) -> i32;
type Draw = unsafe extern "system" fn(
    Handle,
    Handle,
    i32,
    i32,
    i32,
    i32,
    i32,
    i32,
    i32,
    i32,
    i32,
    Handle,
    Handle,
    Handle,
) -> i32;

struct Scaler {
    _module: SystemModule,
    token: usize,
    shutdown: unsafe extern "system" fn(usize),
    bitmap: unsafe extern "system" fn(i32, i32, i32, i32, Handle, *mut Handle) -> i32,
    drop_image: Dispose,
    graphics: unsafe extern "system" fn(Handle, *mut Handle) -> i32,
    drop_graphics: Dispose,
    attributes: unsafe extern "system" fn(*mut Handle) -> i32,
    drop_attributes: Dispose,
    wrap: unsafe extern "system" fn(Handle, i32, u32, i32) -> i32,
    interpolation: SetMode,
    offset: SetMode,
    compositing: SetMode,
    clear: unsafe extern "system" fn(Handle, u32) -> i32,
    draw: Draw,
    flush: SetMode,
}

impl Drop for Scaler {
    fn drop(&mut self) {
        if self.token != 0 {
            // SAFETY: all per-frame objects have already been released.
            unsafe { (self.shutdown)(self.token) }
        }
    }
}

struct Object(Handle, Dispose);
impl Drop for Object {
    fn drop(&mut self) {
        // SAFETY: each successful constructor supplies its own destructor.
        unsafe {
            (self.1)(self.0);
        }
    }
}
fn check(status: i32) -> Result<(), i32> {
    if status == 0 { Ok(()) } else { Err(FAIL) }
}
unsafe fn create(dispose: Dispose, f: impl FnOnce(*mut Handle) -> i32) -> Result<Object, i32> {
    let mut handle = null_mut();
    check(f(&mut handle))?;
    if handle.is_null() {
        return Err(FAIL);
    }
    Ok(Object(handle, dispose))
}

impl Scaler {
    fn start() -> Option<Self> {
        let module = SystemModule::load("gdiplus.dll")?;
        type Start = unsafe extern "system" fn(*mut usize, *const Startup, Handle) -> i32;
        // SAFETY: exact Windows GDI+ flat API signatures. Validate the entire
        // table before startup. Use no external codecs or input image files.
        unsafe {
            let start: Start = module.export(c"GdiplusStartup")?;
            let mut scaler = Self {
                token: 0,
                shutdown: module.export(c"GdiplusShutdown")?,
                bitmap: module.export(c"GdipCreateBitmapFromScan0")?,
                drop_image: module.export(c"GdipDisposeImage")?,
                graphics: module.export(c"GdipGetImageGraphicsContext")?,
                drop_graphics: module.export(c"GdipDeleteGraphics")?,
                attributes: module.export(c"GdipCreateImageAttributes")?,
                drop_attributes: module.export(c"GdipDisposeImageAttributes")?,
                wrap: module.export(c"GdipSetImageAttributesWrapMode")?,
                interpolation: module.export(c"GdipSetInterpolationMode")?,
                offset: module.export(c"GdipSetPixelOffsetMode")?,
                compositing: module.export(c"GdipSetCompositingMode")?,
                clear: module.export(c"GdipGraphicsClear")?,
                draw: module.export(c"GdipDrawImageRectRectI")?,
                flush: module.export(c"GdipFlush")?,
                _module: module,
            };
            let startup = Startup {
                version: 1,
                debug: null_mut(),
                suppress_thread: 0,
                suppress_codecs: 1,
            };
            let mut token = 0;
            check(start(&mut token, &startup, null_mut())).ok()?;
            scaler.token = token;
            Some(scaler)
        }
    }
    unsafe fn resize(&self, src: Image, dst: Image) -> Result<(), i32> {
        if !src.valid() || !dst.valid() {
            return Err(INVALID);
        }
        let (x, y, w, h) = fitted(src.width, src.height, dst.width, dst.height);
        if w == 0 || h == 0 {
            return Err(INVALID);
        }
        // SAFETY: two disjoint, aligned, size-checked pixel arrays pinned by
        // the worker. Drop runs in reverse order before the arrays unpin.
        unsafe {
            const BGRX: i32 = 0x22009;
            let wrap_bitmap = |im: Image| {
                create(self.drop_image, |p| {
                    (self.bitmap)(im.width, im.height, im.width * 4, BGRX, im.data, p)
                })
            };
            let input = wrap_bitmap(src)?;
            let target = wrap_bitmap(dst)?;
            let graphics = create(self.drop_graphics, |p| (self.graphics)(target.0, p))?;
            let attrs = create(self.drop_attributes, |p| (self.attributes)(p))?;
            let g = graphics.0;
            check((self.wrap)(attrs.0, 3, 0, 0))?; // TileFlipXY
            check((self.interpolation)(g, 7))?; // HighQualityBicubic
            check((self.offset)(g, 2))?; // HighQuality
            check((self.compositing)(g, 1))?; // SourceCopy
            check((self.clear)(g, 0xff000000))?;
            check((self.draw)(
                g,
                input.0,
                x,
                y,
                w,
                h,
                0,
                0,
                src.width,
                src.height,
                2,
                attrs.0,
                null_mut(),
                null_mut(),
            ))?;
            check((self.flush)(g, 1))
        }
    }
}
fn fitted(sw: i32, sh: i32, dw: i32, dh: i32) -> (i32, i32, i32, i32) {
    let scale = (dw as f64 / sw as f64).min(dh as f64 / sh as f64);
    let w = (sw as f64 * scale).round_ties_even() as i32;
    let h = (sh as f64 * scale).round_ties_even() as i32;
    ((dw - w) / 2, (dh - h) / 2, w, h)
}

#[repr(C)]
#[derive(Clone, Copy)]
struct Image {
    data: Handle,
    len: i32,
    width: i32,
    height: i32,
}
const _: () = assert!(size_of::<Image>() == 24);
impl Image {
    fn valid(self) -> bool {
        !self.data.is_null()
            && self.data.cast::<u32>().is_aligned()
            && self.width > 0
            && self.height > 0
            && self
                .width
                .checked_mul(self.height)
                .and_then(|n| n.checked_mul(4))
                == Some(self.len)
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_scaler() -> *mut Scaler {
    Scaler::start().map_or(null_mut(), |s| Box::into_raw(Box::new(s)))
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_cpu_resize(scaler: &mut Scaler, src: Image, dst: Image) -> i32 {
    // SAFETY: synchronous, serialized adapter pins both arrays for this call.
    unsafe { scaler.resize(src, dst) }.err().unwrap_or(0)
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_scaler_free(ptr: *mut Scaler) {
    if !ptr.is_null() {
        // SAFETY: exactly one matching SafeHandle owns the allocation.
        unsafe { drop(Box::from_raw(ptr)) }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn fit_preserves_black_borders() {
        assert_eq!(fitted(160, 120, 320, 180), (40, 0, 240, 180));
        assert_eq!(fitted(800, 300, 240, 180), (0, 45, 240, 90));
    }
    #[test]
    fn cannot_scale_a_short_or_overflowing_frame() {
        let mut data = [0u32; 4];
        let image = Image {
            data: data.as_mut_ptr().cast(),
            len: 16,
            width: 2,
            height: 2,
        };
        assert!(image.valid());
        assert!(!Image { len: 15, ..image }.valid());
        assert!(
            !Image {
                width: 1 << 30,
                ..image
            }
            .valid()
        );
    }
}
