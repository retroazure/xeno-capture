//! D3D11/CUDA video effects. Only the host's verified, process-lifetime
//! modules are used. A session is initialized on the loading worker, then
//! handed off once to the render thread before any texture registration.
use crate::com::{Com, Handle, INVALID};
use std::ffi::c_char;
use std::ptr::null_mut;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetProcAddress(module: Handle, name: *const c_char) -> Handle;
}

type Failure = (i32, i32);
type Result<T> = std::result::Result<T, Failure>;
fn check(stage: i32, status: i32) -> Result<()> {
    if status == 0 {
        Ok(())
    } else {
        Err((stage, status))
    }
}
fn report(result: Result<()>, status: &mut i32) -> i32 {
    let (stage, code) = result.err().unwrap_or_default();
    *status = code;
    stage
}

macro_rules! api {
    ($($module:tt $field:ident $symbol:ident ($($argument:ty),*) $(-> $ret:ty)?;)+) => {
        struct Api {
            $($field: unsafe extern "C" fn($($argument),*) $(-> $ret)?,)+
        }
        impl Api {
            unsafe fn bind(modules:[Handle;3])->Result<Self> {
                // SAFETY: the x64 ABI matches the validated CUDA, NvCVImage
                // and NvVFX exports used by Native/XenoVfgBridge.cpp.
                unsafe {
                    Ok(Self {
                        $($field: {
                            let ptr = GetProcAddress(modules[$module],
                                concat!(stringify!($symbol),"\0").as_ptr().cast());
                            if ptr.is_null() { return Err((1,127)); }
                            std::mem::transmute::<Handle,unsafe extern "C" fn($($argument),*) $(-> $ret)?>(ptr)
                        },)+
                    })
                }
            }
        }
    };
}

api! {
    0 adapter cudaD3D11GetDevice (*mut i32, Handle) -> i32;
    0 select cudaSetDevice (i32) -> i32;
    0 stream_new cudaStreamCreateWithFlags (*mut Handle, u32) -> i32;
    0 stream_wait cudaStreamSynchronize (Handle) -> i32;
    0 stream_delete cudaStreamDestroy (Handle) -> i32;
    0 allocate cudaMallocPitch (*mut Handle, *mut usize, usize, usize) -> i32;
    0 release cudaFree (Handle) -> i32;
    0 attach cudaGraphicsD3D11RegisterResource (*mut Handle, Handle, u32) -> i32;
    0 detach cudaGraphicsUnregisterResource (Handle) -> i32;
    0 map cudaGraphicsMapResources (i32, *mut Handle, Handle) -> i32;
    0 unmap cudaGraphicsUnmapResources (i32, *mut Handle, Handle) -> i32;
    0 mapped_array cudaGraphicsSubResourceGetMappedArray (*mut Handle, Handle, u32, u32) -> i32;
    0 read cudaMemcpy2DFromArrayAsync (Handle, usize, Handle, usize, usize, usize, usize, i32, Handle) -> i32;
    0 write cudaMemcpy2DToArrayAsync (Handle, usize, usize, Handle, usize, usize, usize, i32, Handle) -> i32;
    1 format NvCVImage_FromD3DFormat (u32, *mut i32, *mut i32, *mut u8) -> i32;
    1 create_image NvCVImage_Create (u32, u32, i32, i32, u32, u32, u32, *mut Handle) -> i32;
    1 clear_image NvCVImage_Dealloc (Handle);
    1 destroy_image NvCVImage_Destroy (Handle);
    1 wrap NvCVImage_Init (Handle, u32, u32, i32, Handle, i32, i32, u32, u32) -> i32;
    2 create NvVFX_CreateEffect (*const c_char, *mut Handle) -> i32;
    2 destroy NvVFX_DestroyEffect (Handle);
    2 image NvVFX_SetImage (Handle, *const c_char, Handle) -> i32;
    2 number NvVFX_SetU32 (Handle, *const c_char, u32) -> i32;
    2 stream NvVFX_SetCudaStream (Handle, *const c_char, Handle) -> i32;
    2 load NvVFX_Load (Handle) -> i32;
    2 run NvVFX_Run (Handle, i32) -> i32;
}

#[derive(Default)]
struct Picture {
    pixels: Handle,
    image: Handle,
    pitch: usize,
    width: u32,
    height: u32,
}
#[derive(Default)]
struct Effect {
    handle: Handle,
    count: u32,
}
pub(crate) struct Session {
    api: Api,
    ordinal: i32,
    stream: Handle,
    pictures: [Picture; 3],
    effects: [Effect; 3],
    resources: [Handle; 3],
    textures: [Option<Com>; 3],
    revision: u64,
    uploaded: [i64; 2],
    sr: bool,
}

impl Drop for Session {
    fn drop(&mut self) {
        let api = &self.api;
        // SAFETY: unique owner, device still retained by the textures. The
        // stream must finish before effects and pitched images are released.
        unsafe {
            if self.stream.is_null() || (api.select)(self.ordinal) != 0 {
                return;
            }
            (api.stream_wait)(self.stream);
            for e in &self.effects {
                if !e.handle.is_null() {
                    (api.destroy)(e.handle);
                }
            }
            for r in self.resources {
                if !r.is_null() {
                    (api.detach)(r);
                }
            }
            for p in &self.pictures {
                if !p.image.is_null() {
                    (api.destroy_image)(p.image);
                }
                if !p.pixels.is_null() {
                    (api.release)(p.pixels);
                }
            }
            (api.stream_delete)(self.stream);
        }
    }
}

const BGRA: u32 = 87;
const RGBA: u32 = 28;
const DEVICE_COPY: i32 = 3;

unsafe fn retain(texture: Handle) -> Com {
    type AddRef = unsafe extern "system" fn(Handle) -> u32;
    // SAFETY: caller lends a live ID3D11Texture2D. Balance this AddRef
    // through Com after CUDA has unregistered the corresponding resource.
    unsafe {
        method!(texture, 1, AddRef)(texture);
    }
    Com(texture)
}

fn dimensions(texture: &Com, format: u32) -> Result<(u32, u32)> {
    type Desc = unsafe extern "system" fn(Handle, *mut u32);
    let mut desc = [0u32; 11];
    // SAFETY: this module retains only ID3D11Texture2D instances. GetDesc
    // writes eleven 32-bit words including the two DXGI_SAMPLE_DESC fields.
    unsafe {
        method!(texture.0, 10, Desc)(texture.0, desc.as_mut_ptr());
    }
    if desc[4] != format
        || desc[5] != 1
        || !(1..=8192).contains(&desc[0])
        || !(1..=8192).contains(&desc[1])
    {
        return Err((23, INVALID));
    }
    Ok((desc[0], desc[1]))
}

impl Session {
    unsafe fn open(device: Handle, modules: [Handle; 3], sr: bool) -> Result<Box<Self>> {
        if device.is_null() || modules.iter().any(|h| h.is_null()) {
            return Err((-1, INVALID));
        }
        // SAFETY: the loading worker retains the device. DLLs stay loaded
        // through session destruction. The adapter is queried from the device.
        unsafe {
            let api = Api::bind(modules)?;
            let adapter = crate::output::device_adapter(device).map_err(|status| (2, status))?;
            let mut s = Box::new(Self {
                api,
                ordinal: -1,
                stream: null_mut(),
                pictures: Default::default(),
                effects: Default::default(),
                resources: [null_mut(); 3],
                textures: Default::default(),
                revision: 0,
                uploaded: [0; 2],
                sr,
            });
            let a = &s.api;
            check(3, (a.adapter)(&mut s.ordinal, adapter.0))?;
            check(4, (a.select)(s.ordinal))?;
            // VideoSuperRes also queues work on the legacy CUDA stream.
            check(5, (a.stream_new)(&mut s.stream, u32::from(!sr)))?;
            Ok(s)
        }
    }

    fn allocate(&mut self, sizes: &[(u32, u32)]) -> Result<()> {
        let a = &self.api;
        let (mut format, mut kind, mut layout) = (0, 0, 0);
        // SAFETY: dimensions are bounded before multiplication. Each GPU
        // allocation outlives its non-owning image descriptor.
        unsafe {
            check(
                6,
                (a.format)(
                    if self.sr { RGBA } else { BGRA },
                    &mut format,
                    &mut kind,
                    &mut layout,
                ),
            )?;
            let layout = u32::from(layout);
            for (p, &(w, h)) in self.pictures.iter_mut().zip(sizes) {
                p.width = w;
                p.height = h;
                check(
                    7,
                    (a.allocate)(&mut p.pixels, &mut p.pitch, w as usize * 4, h as usize),
                )?;
                let pitch = i32::try_from(p.pitch).map_err(|_| (7, INVALID))?;
                check(
                    8,
                    (a.create_image)(1, 1, format, kind, layout, 0, 1, &mut p.image),
                )?;
                (a.clear_image)(p.image);
                check(
                    9,
                    (a.wrap)(p.image, w, h, pitch, p.pixels, format, kind, layout, 1),
                )?;
            }
        }
        Ok(())
    }

    fn prepare_vfg(&mut self, w: u32, h: u32, mask: u32) -> Result<()> {
        self.allocate(&[(w, h); 3])?;
        let a = &self.api;
        // SAFETY: effect and image handles belong to this session. Each
        // initialized handle is owned immediately, including on load failure.
        unsafe {
            for (mode, e) in self.effects.iter_mut().enumerate() {
                if mask & (1 << mode) == 0 {
                    continue;
                }
                check(
                    10,
                    (a.create)(c"VideoFrameGeneration".as_ptr(), &mut e.handle),
                )?;
                let handle = e.handle;
                check(11, (a.stream)(handle, c"CudaStream".as_ptr(), self.stream))?;
                check(12, (a.number)(handle, c"InputWidth".as_ptr(), w))?;
                check(13, (a.number)(handle, c"InputHeight".as_ptr(), h))?;
                check(14, (a.number)(handle, c"Mode".as_ptr(), mode as u32))?;
                check(
                    15,
                    (a.number)(handle, c"AutomaticShotChangeDetectionEnabled".as_ptr(), 0),
                )?;
                check(
                    16,
                    (a.image)(handle, c"SrcImage0".as_ptr(), self.pictures[0].image),
                )?;
                check(
                    17,
                    (a.image)(handle, c"SrcImage1".as_ptr(), self.pictures[1].image),
                )?;
                check(18, (a.load)(handle))?;
                check(
                    19,
                    (a.image)(handle, c"DstImage0".as_ptr(), self.pictures[2].image),
                )?;
                check(20, (a.number)(handle, c"ShotChange".as_ptr(), 0))?;
            }
        }
        Ok(())
    }

    fn prepare_sr(&mut self, source: Com, target: Com, quality: u32) -> Result<()> {
        let input = dimensions(&source, RGBA)?;
        let output = dimensions(&target, RGBA)?;
        if quality < 16 && input != output {
            return Err((12, INVALID));
        }
        self.textures = [Some(source), Some(target), None];
        self.allocate(&[input, output])?;
        let a = &self.api;
        let effect = &mut self.effects[0].handle;
        // SAFETY: the two matching image descriptors and stream are owned
        // by the session until the SDK effect is destroyed.
        unsafe {
            check(13, (a.create)(c"VideoSuperRes".as_ptr(), effect))?;
            check(
                14,
                (a.image)(*effect, c"SrcImage0".as_ptr(), self.pictures[0].image),
            )?;
            check(
                15,
                (a.image)(*effect, c"DstImage0".as_ptr(), self.pictures[1].image),
            )?;
            check(16, (a.stream)(*effect, c"CudaStream".as_ptr(), self.stream))?;
            check(17, (a.number)(*effect, c"QualityLevel".as_ptr(), quality))?;
            check(18, (a.load)(*effect))?;
        }
        Ok(())
    }

    fn with_mapping(
        &mut self,
        first: usize,
        run: impl FnOnce(&mut Self) -> Result<()>,
    ) -> Result<()> {
        let n = if self.sr { 2 } else { 3 };
        // SAFETY: the only callers pass index zero or the last VFG texture.
        // On every successful map, unmap the same range even on SDK error.
        unsafe {
            check(
                if self.sr { 19 } else { 22 },
                (self.api.select)(self.ordinal),
            )?;
            for i in first..n {
                if self.resources[i].is_null() {
                    let t = self.textures[i].as_ref().ok_or((23, INVALID))?;
                    check(
                        if self.sr { 11 } else { 24 },
                        (self.api.attach)(&mut self.resources[i], t.0, 0),
                    )?;
                }
            }
            let count = (n - first) as i32;
            check(
                if self.sr { 20 } else { 25 },
                (self.api.map)(count, self.resources[first..].as_mut_ptr(), self.stream),
            )?;
            let result = run(self);
            let unmap = (self.api.unmap)(count, self.resources[first..].as_mut_ptr(), self.stream);
            result.and(check(if self.sr { 26 } else { 33 }, unmap))
        }
    }

    fn copy(&self, index: usize, slot: usize, output: bool) -> Result<()> {
        let mut array = null_mut();
        let p = &self.pictures[index];
        let (width, height) = (p.width as usize * 4, p.height as usize);
        // SAFETY: called only inside with_mapping for a registered, mapped
        // slot of the same dimensions as its pitched image.
        unsafe {
            check(
                if self.sr {
                    21
                } else if output {
                    31
                } else {
                    26
                },
                (self.api.mapped_array)(&mut array, self.resources[slot], 0, 0),
            )?;
            if output {
                check(
                    if self.sr { 25 } else { 32 },
                    (self.api.write)(
                        array,
                        0,
                        0,
                        p.pixels,
                        p.pitch,
                        width,
                        height,
                        DEVICE_COPY,
                        self.stream,
                    ),
                )
            } else {
                check(
                    if self.sr { 23 } else { 27 },
                    (self.api.read)(
                        p.pixels,
                        p.pitch,
                        array,
                        0,
                        0,
                        width,
                        height,
                        DEVICE_COPY,
                        self.stream,
                    ),
                )
            }
        }
    }

    fn upscale(&mut self) -> Result<()> {
        if !self.sr {
            return Err((-1, INVALID));
        }
        self.with_mapping(0, |s| {
            s.copy(0, 0, false)?;
            // SAFETY: a loaded SR effect uses the current mapped pair.
            check(24, unsafe { (s.api.run)(s.effects[0].handle, 1) })?;
            s.copy(1, 1, true)
        })
    }

    unsafe fn generate(&mut self, v: &Vfg) -> Result<()> {
        if self.sr || !v.valid() || self.effects[v.model as usize].handle.is_null() {
            return Err((21, INVALID));
        }
        let textures = [v.input[0], v.input[1], v.output];
        for (i, t) in textures.into_iter().enumerate() {
            if let Some(old) = &self.textures[i] {
                if old.0 != t {
                    return Err((23, INVALID));
                }
            } else {
                // SAFETY: the host retains the renderer textures during this call.
                let owned = unsafe { retain(t) };
                let pic = &self.pictures[i];
                if dimensions(&owned, BGRA)? != (pic.width, pic.height) {
                    return Err((23, INVALID));
                }
                self.textures[i] = Some(owned);
            }
        }
        type Copy = unsafe extern "system" fn(Handle, Handle, Handle);
        // SAFETY: copy matching D3D textures before CUDA mapping. The NVOF
        // textures stay separate from the dedicated CUDA registrations.
        unsafe {
            let copy = method!(v.context, 47, Copy);
            for (i, rev) in self.uploaded.iter_mut().enumerate() {
                if *rev != v.revision[i] {
                    copy(v.context, v.input[i], v.rgb[i]);
                    *rev = v.revision[i];
                }
            }
        }
        let fresh = self.revision != v.pair;
        let count = self.effects[v.model as usize].count;
        if count != 0 && count != v.multiplier {
            // SAFETY: the session owns this stream on the selected device.
            // Finish the previous use before changing FrameMultiplier, with
            // exclusive access to the session and no textures mapped.
            unsafe {
                check(22, (self.api.select)(self.ordinal))?;
                check(28, (self.api.stream_wait)(self.stream))?;
            }
        }
        self.with_mapping(if fresh { 0 } else { 2 }, |s| {
            if fresh {
                s.copy(0, v.previous as usize, false)?;
                s.copy(1, 1 - v.previous as usize, false)?;
            }
            let e = &mut s.effects[v.model as usize];
            // SAFETY: validated mode, multiplier and phase. The input pair
            // stays resident across all subsequent phases on the same stream.
            unsafe {
                if e.count != v.multiplier {
                    check(
                        28,
                        (s.api.number)(e.handle, c"FrameMultiplier".as_ptr(), v.multiplier),
                    )?;
                    e.count = v.multiplier;
                }
                check(29, (s.api.number)(e.handle, c"FrameIndex".as_ptr(), v.step))?;
                check(30, (s.api.run)(e.handle, 1))?;
            }
            s.copy(2, 2, true)
        })?;
        self.revision = v.pair;
        Ok(())
    }
}

#[repr(C)]
#[derive(Default)]
struct Vfg {
    context: Handle,
    session: *mut Session,
    input: [Handle; 2],
    rgb: [Handle; 2],
    output: Handle,
    revision: [i64; 2],
    pair: u64,
    previous: u32,
    model: u32,
    step: u32,
    multiplier: u32,
}
const _: () = assert!(size_of::<Vfg>() == 96);
impl Vfg {
    fn valid(&self) -> bool {
        !self.context.is_null()
            && !self.output.is_null()
            && self.input.iter().chain(&self.rgb).all(|p| !p.is_null())
            && self.previous <= 1
            && self.model <= 2
            && (2..=8).contains(&self.multiplier)
            && (1..self.multiplier).contains(&self.step)
            && self.pair != 0
            && self.revision.iter().all(|&r| r != 0)
    }
}

fn valid_vfg(w: u32, h: u32, mask: u32) -> bool {
    (1..=4096).contains(&w)
        && (1..=4096).contains(&h)
        && w * h <= 1920 * 1080
        && (1..=7).contains(&mask)
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_vfg_open(
    device: Handle,
    cuda: Handle,
    cv: Handle,
    effects: Handle,
    w: u32,
    h: u32,
    mask: u32,
    out: &mut *mut Session,
    status: &mut i32,
) -> i32 {
    *out = null_mut();
    let result = (|| {
        if !valid_vfg(w, h, mask) {
            return Err((-1, INVALID));
        }
        // SAFETY: the worker holds a device reference and the verified modules.
        let mut s = unsafe { Session::open(device, [cuda, cv, effects], false) }?;
        s.prepare_vfg(w, h, mask)?;
        *out = Box::into_raw(s);
        Ok(())
    })();
    report(result, status)
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_sr_open(
    device: Handle,
    cuda: Handle,
    cv: Handle,
    effects: Handle,
    input: Handle,
    output: Handle,
    quality: u32,
    out: &mut *mut Session,
    status: &mut i32,
) -> i32 {
    *out = null_mut();
    let result = (|| {
        if !matches!(quality, 8..=19 | 21 | 23)
            || input.is_null()
            || output.is_null()
            || input == output
        {
            return Err((-1, INVALID));
        }
        // SAFETY: the worker holds references to both textures, the device
        // and the verified modules. Retain the textures before returning.
        unsafe {
            let mut s = Session::open(device, [cuda, cv, effects], true)?;
            s.prepare_sr(retain(input), retain(output), quality)?;
            *out = Box::into_raw(s);
        }
        Ok(())
    })();
    report(result, status)
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_vfg(request: &Vfg, status: &mut i32) -> i32 {
    // SAFETY: the host submits synchronously from one renderer. Its unique
    // session came from xeno_vfg_open and is closed after the last call.
    let result = unsafe {
        request
            .session
            .as_mut()
            .ok_or((-1, INVALID))
            .and_then(|s| s.generate(request))
    };
    report(result, status)
}

#[unsafe(no_mangle)]
extern "system" fn xeno_sr_run(session: Option<&mut Session>, status: &mut i32) -> i32 {
    report(
        session.ok_or((-1, INVALID)).and_then(Session::upscale),
        status,
    )
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_effect_close(session: *mut Session) {
    if !session.is_null() {
        // SAFETY: unique transfer of a successful open, either from the
        // renderer or the canceled startup continuation, never both.
        unsafe {
            drop(Box::from_raw(session));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_invalid_surfaces_and_phases() {
        assert!(valid_vfg(1920, 1080, 7));
        assert!(valid_vfg(1080, 1920, 1));
        for (w, h, mask) in [
            (0, 1, 1),
            (u32::MAX, 2, 1),
            (1920, 1081, 1),
            (1, 1, 0),
            (1, 1, 8),
        ] {
            assert!(!valid_vfg(w, h, mask));
        }
        let p = std::ptr::dangling_mut();
        let mut frame = Vfg {
            context: p,
            input: [p; 2],
            rgb: [p; 2],
            output: p,
            revision: [1, 2],
            pair: 2,
            previous: 0,
            model: 1,
            step: 1,
            multiplier: 3,
            ..Vfg::default()
        };
        assert!(frame.valid());
        frame.step = 3;
        assert!(!frame.valid());
        frame.step = 2;
        frame.previous = 2;
        assert!(!frame.valid());
        frame.previous = 1;
        frame.revision = [1, 0];
        assert!(!frame.valid());
    }
}
