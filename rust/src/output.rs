//! One D3D11 output per render thread. A texture and its render view never
//! outlive the corresponding flip chain. The host borrows the view only
//! until the next resize. Offscreen encoders use the same target path.
use crate::com::{Com, Handle, INVALID, acquire, check};
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::ptr::null_mut;

#[repr(C)]
struct Guid(u32, u16, u16, [u8; 8]);
const DXGI_DEVICE: Guid = Guid(
    0x54ec77fa,
    0x1377,
    0x44e6,
    [0x8c, 0x32, 0x88, 0xfd, 0x5f, 0x44, 0xc8, 0x4c],
);
const FACTORY2: Guid = Guid(
    0x50c83a1c,
    0xe072,
    0x4c48,
    [0x87, 0xb0, 0x36, 0x30, 0xfa, 0x36, 0xa6, 0xd0],
);
const SWAP2: Guid = Guid(
    0xa8be2ac4,
    0x199f,
    0x4946,
    [0xb3, 0x31, 0x79, 0x59, 0x9f, 0xb9, 0x8d, 0xe7],
);
const TEXTURE2D: Guid = Guid(
    0x6f15aaf2,
    0xd208,
    0x4e89,
    [0x9a, 0xb4, 0x48, 0x95, 0x35, 0xd3, 0x4f, 0x9c],
);
const BGRA: u32 = 87;
const RENDER_TARGET: u32 = 0x20;
const WAITABLE: u32 = 0x40;
const FLIP_DISCARD: u32 = 4;
#[repr(C)]
struct SwapDesc {
    width: u32,
    height: u32,
    format: u32,
    stereo: u32,
    samples: u32,
    quality: u32,
    usage: u32,
    count: u32,
    scaling: u32,
    effect: u32,
    alpha: u32,
    flags: u32,
}
use crate::resource::TextureDesc;
#[repr(C)]
struct Stats {
    presents: u32,
    refresh: u32,
    sync: u32,
    qpc: i64,
    gpu: i64,
}
const _: () = assert!(
    size_of::<SwapDesc>() == 48
        && size_of::<TextureDesc>() == 44
        && size_of::<Stats>() == 32
        && size_of::<Guid>() == 16
);
struct Chain {
    wait: Option<OwnedHandle>,
    swap: Com,
    gate: FrameGate,
}

// A display change can interrupt DXGI notifications. Normal output can
// probe after three full waits. Full-rate source endpoints use a shorter
// absolute deadline. An intermediate or a capture wake never grants credit.
#[derive(Default)]
struct FrameGate {
    credit: bool,
    timeouts: u8,
    probe: bool,
}

impl FrameGate {
    fn source_probe(&mut self) {
        self.timeouts = 0;
        self.probe = true;
    }

    fn timeout(&mut self, ms: u32) -> bool {
        if ms < 20 {
            return false;
        }
        self.timeouts += 1;
        if self.timeouts < 3 {
            return false;
        }
        self.source_probe();
        true
    }

    fn grant(&mut self) {
        *self = Self {
            credit: true,
            ..Self::default()
        };
    }

    fn submitted(&mut self, accepted: bool) {
        self.probe = false;
        if accepted {
            *self = Self::default();
        }
    }
}
struct Buffer {
    _view: Com,
    texture: Com,
}
struct Output {
    buffer: Option<Buffer>,
    chain: Option<Chain>,
}
type Query = unsafe extern "system" fn(Handle, &Guid, *mut Handle) -> i32;

pub(crate) unsafe fn device_adapter(device: Handle) -> Result<Com, i32> {
    type Adapter = unsafe extern "system" fn(Handle, *mut Handle) -> i32;
    // SAFETY: the caller holds ID3D11Device throughout both queries.
    unsafe {
        let dxgi = acquire(|p| method!(device, 0, Query)(device, &DXGI_DEVICE, p))?;
        acquire(|p| method!(dxgi.0, 7, Adapter)(dxgi.0, p))
    }
}

impl Chain {
    unsafe fn open(device: Handle, hwnd: Handle, width: u32, height: u32) -> Result<Self, i32> {
        type Create = unsafe extern "system" fn(
            Handle,
            Handle,
            Handle,
            &SwapDesc,
            Handle,
            Handle,
            *mut Handle,
        ) -> i32;
        type Latency = unsafe extern "system" fn(Handle, u32) -> i32;
        type Waitable = unsafe extern "system" fn(Handle) -> Handle;
        let config = SwapDesc {
            width,
            height,
            format: BGRA,
            stereo: 0,
            samples: 1,
            quality: 0,
            usage: RENDER_TARGET,
            count: 2,
            scaling: 0,
            effect: FLIP_DISCARD,
            alpha: 0,
            flags: WAITABLE,
        };
        // SAFETY: the renderer lends a live ID3D11Device and an HWND. Query
        // each exact interface before using its vtable. Every partial result
        // is owned and released on failure, including the temporary chain.
        unsafe {
            let adapter = device_adapter(device)?;
            let factory = acquire(|p| method!(adapter.0, 6, Query)(adapter.0, &FACTORY2, p))?;
            let initial = acquire(|p| {
                method!(factory.0, 15, Create)(
                    factory.0,
                    device,
                    hwnd,
                    &config,
                    null_mut(),
                    null_mut(),
                    p,
                )
            })?;
            let swap = acquire(|p| method!(initial.0, 0, Query)(initial.0, &SWAP2, p))?;
            check(method!(swap.0, 31, Latency)(swap.0, 1))?;
            let handle = method!(swap.0, 33, Waitable)(swap.0);
            let wait = (!handle.is_null()).then(|| OwnedHandle::from_raw_handle(handle));
            Ok(Self {
                swap,
                wait,
                gate: FrameGate::default(),
            })
        }
    }
}

impl Output {
    unsafe fn bind(
        &mut self,
        device: Handle,
        width: u32,
        height: u32,
        resize: bool,
    ) -> Result<Handle, i32> {
        type GetBuffer = unsafe extern "system" fn(Handle, u32, &Guid, *mut Handle) -> i32;
        type Create = unsafe extern "system" fn(Handle, &TextureDesc, Handle, *mut Handle) -> i32;
        type View = unsafe extern "system" fn(Handle, Handle, Handle, *mut Handle) -> i32;
        type Resize = unsafe extern "system" fn(Handle, u32, u32, u32, u32, u32) -> i32;
        // The adapter unbinds the previous target before calling resize.
        self.buffer = None;
        // SAFETY: ID3D11Device is live for this call. No view or texture
        // reference survives ResizeBuffers. The chain is owned by self.
        unsafe {
            let texture = if let Some(chain) = &self.chain {
                let ptr = chain.swap.0;
                if resize {
                    check(method!(ptr, 13, Resize)(ptr, 0, width, height, 0, WAITABLE))?;
                }
                acquire(|p| method!(ptr, 9, GetBuffer)(ptr, 0, &TEXTURE2D, p))?
            } else {
                let config = TextureDesc {
                    width,
                    height,
                    mips: 1,
                    layers: 1,
                    format: BGRA,
                    samples: 1,
                    quality: 0,
                    usage: 0,
                    bind: RENDER_TARGET,
                    cpu: 0,
                    misc: 0,
                };
                acquire(|p| method!(device, 5, Create)(device, &config, null_mut(), p))?
            };
            let view = acquire(|p| method!(device, 9, View)(device, texture.0, null_mut(), p))?;
            let borrowed = view.0;
            self.buffer = Some(Buffer {
                _view: view,
                texture,
            });
            Ok(borrowed)
        }
    }
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_output(
    device: Handle,
    hwnd: Handle,
    width: u32,
    height: u32,
    out: &mut *mut Output,
    view: &mut Handle,
) -> i32 {
    *out = null_mut();
    *view = null_mut();
    if device.is_null() || width == 0 || height == 0 {
        return INVALID;
    }
    // SAFETY: renderer supplies the live device. Null HWND selects the
    // offscreen target used by recording, snapshots and pixel tests.
    let chain = if hwnd.is_null() {
        None
    } else {
        // SAFETY: a non-null window belongs to the attached preview.
        match unsafe { Chain::open(device, hwnd, width, height) } {
            Ok(c) => Some(c),
            Err(e) => return e,
        }
    };
    let mut output = Box::new(Output {
        chain,
        buffer: None,
    });
    // SAFETY: fresh target on the same live device.
    match unsafe { output.bind(device, width, height, false) } {
        Ok(ptr) => {
            *view = ptr;
            *out = Box::into_raw(output);
            0
        }
        Err(e) => e,
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_resize(
    output: &mut Output,
    device: Handle,
    width: u32,
    height: u32,
    view: &mut Handle,
) -> i32 {
    *view = null_mut();
    if device.is_null() || width == 0 || height == 0 {
        return INVALID;
    }
    // SAFETY: same render thread and device, previous view unbound.
    match unsafe { output.bind(device, width, height, true) } {
        Ok(v) => {
            *view = v;
            0
        }
        Err(e) => e,
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_output_close(ptr: *mut Output) {
    if !ptr.is_null() {
        // SAFETY: the renderer exchanges its unique pointer with null before
        // this call and has already invalidated the borrowed view.
        unsafe { drop(Box::from_raw(ptr)) }
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_copy_output(
    output: &Output,
    context: Handle,
    destination: Handle,
) -> i32 {
    let Some(buffer) = &output.buffer else {
        return INVALID;
    };
    if context.is_null() || destination.is_null() {
        return INVALID;
    }
    type Copy = unsafe extern "system" fn(Handle, Handle, Handle);
    // SAFETY: caller provides a matching staging resource on this device.
    unsafe { method!(context, 47, Copy)(context, destination, buffer.texture.0) }
    0
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_ready(
    output: Option<&mut Output>,
    signal: Handle,
    timeout: u32,
    endpoint: i32,
    error: &mut u32,
) -> i32 {
    let Some(chain) = output.and_then(|o| o.chain.as_mut()) else {
        return 0;
    };
    let Some(handle) = &chain.wait else { return 0 };
    if chain.gate.credit || chain.gate.probe {
        return 0;
    }
    let handles = [handle.as_raw_handle(), signal];
    // SAFETY: chain owns the first handle and the renderer keeps the second
    // alive until the loop exits. A wakeup is distinct from a frame credit.
    match unsafe { crate::windows::WaitForMultipleObjects(2, handles.as_ptr(), 0, timeout) } {
        0 => {
            chain.gate.grant();
            0
        }
        1 => 1,
        258 if endpoint != 0 => {
            chain.gate.source_probe();
            3
        }
        258 if chain.gate.timeout(timeout) => 0,
        258 => 2,
        _ => {
            *error = std::io::Error::last_os_error().raw_os_error().unwrap_or(1) as u32;
            -1
        }
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_present(output: Option<&mut Output>, blocking: i32, sync: u32) -> i32 {
    let Some(chain) = output.and_then(|o| o.chain.as_mut()) else {
        return 0;
    };
    // SAFETY: IDXGISwapChain2 inherits the IDXGISwapChain1 presentation methods.
    let status = unsafe {
        crate::gpu::present(
            chain.swap.0,
            if chain.gate.probe { 0 } else { blocking },
            sync,
        )
    };
    // Occlusion or a busy GPU leaves the previously granted slot available.
    chain.gate.submitted(status == 0);
    status
}
#[test]
fn stalled_chain_probes_once_and_never_steals_a_credit() {
    let mut gate = FrameGate::default();
    for _ in 0..100 {
        assert!(!gate.timeout(5));
    }
    assert!(!gate.timeout(20));
    assert!(!gate.timeout(20));
    assert!(gate.timeout(20));
    assert!(gate.probe && !gate.credit);
    gate.submitted(false);
    assert!(!gate.probe && !gate.credit);
    assert!(!gate.timeout(20));
    gate.grant();
    gate.submitted(false);
    assert!(gate.credit && !gate.probe);
    gate.submitted(true);
    assert!(!gate.credit && !gate.probe);
    assert!(!gate.timeout(20));
    assert!(!gate.timeout(20));
}
#[unsafe(no_mangle)]
extern "system" fn xeno_stats(output: Option<&Output>, stats: &mut Stats) -> i32 {
    let Some(chain) = output.and_then(|o| o.chain.as_ref()) else {
        return 1;
    };
    type Read = unsafe extern "system" fn(Handle, &mut Stats) -> i32;
    let swap = chain.swap.0;
    // SAFETY: caller lends storage for DXGI_FRAME_STATISTICS.
    unsafe { method!(swap, 16, Read)(swap, stats) }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_present_count(output: Option<&Output>, count: &mut u32) -> i32 {
    let Some(chain) = output.and_then(|o| o.chain.as_ref()) else {
        return 1;
    };
    type Read = unsafe extern "system" fn(Handle, &mut u32) -> i32;
    let swap = chain.swap.0;
    // SAFETY: caller lends storage for one UINT.
    unsafe { method!(swap, 17, Read)(swap, count) }
}
