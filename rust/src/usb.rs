//! Android USB transport. Only the single locally registered ADB interface
//! is eligible. The existing authorization flow stays above this layer.
use crate::com::Handle;
use crate::format::Guid;
use crate::system::SystemModule;
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
use std::ptr::null_mut;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn CreateFileW(
        name: *const u16,
        access: u32,
        share: u32,
        security: Handle,
        mode: u32,
        flags: u32,
        template: Handle,
    ) -> Handle;
    fn GetLastError() -> u32;
}

const ADB: Guid = Guid::new(0xf72fe0d4_cbcb_407d_8814_9ed673d0dd6b);
const MULTIPLE: i32 = -1;
const MISSING: i32 = 0;
const TIMEOUT: u32 = 121;

// The size output precedes the class identifier in cfgmgr32.h.
type GetSize = unsafe extern "system" fn(&mut u32, &Guid, *const u16, u32) -> u32;
type GetList = unsafe extern "system" fn(&Guid, *const u16, *mut u16, u32, u32) -> u32;
fn one_device(names: &[u16]) -> Result<&[u16], i32> {
    let end = names.iter().position(|&x| x == 0).ok_or(MISSING)?;
    if end == 0 || end + 1 >= names.len() {
        return Err(MISSING);
    }
    if names[end + 1..].iter().any(|&v| v != 0) {
        return Err(MULTIPLE);
    }
    if !names[..end].starts_with(&[92, 92, 63, 92]) {
        return Err(MISSING);
    }
    Ok(&names[..=end])
}
fn interfaces() -> Option<Vec<u16>> {
    let cfg = SystemModule::load("cfgmgr32.dll")?;
    let mut size = 0;
    // SAFETY: Configuration Manager fills a UTF-16 MULTI_SZ. On a device
    // change between calls a short buffer fails and the next poll retries.
    unsafe {
        let get_size: GetSize = cfg.export(c"CM_Get_Device_Interface_List_SizeW")?;
        let get_list: GetList = cfg.export(c"CM_Get_Device_Interface_ListW")?;
        if get_size(&mut size, &ADB, std::ptr::null(), 0) != 0 || !(2..=65536).contains(&size) {
            return None;
        }
        let mut names = vec![0; size as usize];
        (get_list(&ADB, std::ptr::null(), names.as_mut_ptr(), size, 0) == 0).then_some(names)
    }
}

#[derive(Default, Copy, Clone)]
#[repr(C)]
struct Pipe {
    kind: i32,
    id: u8,
    size: u16,
    interval: u8,
}
const _: () = assert!(size_of::<Pipe>() == 12);
fn bulk_pipes(desc: [u8; 9], pipes: [Pipe; 2]) -> Option<(u8, u8)> {
    if desc[4..8] != [2, 0xff, 0x42, 1] {
        return None;
    }
    let (mut input, mut output) = (0, 0);
    for pipe in pipes {
        if pipe.kind != 2 || pipe.id & 15 == 0 || pipe.id & 0x70 != 0 {
            return None;
        }
        if pipe.id & 128 != 0 {
            input = pipe.id;
        } else {
            output = pipe.id;
        }
    }
    (input != 0 && output != 0).then_some((input, output))
}

type Init = unsafe extern "system" fn(Handle, &mut Handle) -> i32;
type Free = unsafe extern "system" fn(Handle) -> i32;
type Interface = unsafe extern "system" fn(Handle, u8, &mut [u8; 9]) -> i32;
type Query = unsafe extern "system" fn(Handle, u8, u8, &mut Pipe) -> i32;
type Policy = unsafe extern "system" fn(Handle, u8, u32, u32, *const u8) -> i32;
type Read = unsafe extern "system" fn(Handle, u8, *mut u8, u32, &mut u32, Handle) -> i32;
type Write = unsafe extern "system" fn(Handle, u8, *const u8, u32, &mut u32, Handle) -> i32;
type Abort = unsafe extern "system" fn(Handle, u8) -> i32;

struct Api {
    init: Init,
    free: Free,
    interface: Interface,
    query: Query,
    policy: Policy,
    read: Read,
    write: Write,
    abort: Abort,
    _dll: SystemModule,
}
impl Api {
    fn load() -> Option<Self> {
        let dll = SystemModule::load("winusb.dll")?;
        // SAFETY: signatures follow winusb.h. All exports remain owned by Api.
        unsafe {
            Some(Self {
                init: dll.export(c"WinUsb_Initialize")?,
                free: dll.export(c"WinUsb_Free")?,
                interface: dll.export(c"WinUsb_QueryInterfaceSettings")?,
                query: dll.export(c"WinUsb_QueryPipe")?,
                policy: dll.export(c"WinUsb_SetPipePolicy")?,
                read: dll.export(c"WinUsb_ReadPipe")?,
                write: dll.export(c"WinUsb_WritePipe")?,
                abort: dll.export(c"WinUsb_AbortPipe")?,
                _dll: dll,
            })
        }
    }
}
struct Device {
    usb: Handle,
    input: u8,
    output: u8,
    _file: OwnedHandle,
    api: Api,
}
impl Drop for Device {
    fn drop(&mut self) {
        // SAFETY: the final SafeHandle release follows all active reads,
        // writes and aborts. The file and WinUSB module are still alive.
        unsafe {
            (self.api.free)(self.usb);
        }
    }
}
impl Device {
    fn open(path: &[u16]) -> Option<Self> {
        let api = Api::load()?;
        // SAFETY: one_device returns a terminated interface path. Open it
        // exclusively with FILE_FLAG_OVERLAPPED as required by WinUSB.
        unsafe {
            let raw = CreateFileW(
                path.as_ptr(),
                0xc0000000,
                0,
                null_mut(),
                3,
                0x40000000,
                null_mut(),
            );
            if raw.is_null() || raw as isize == -1 {
                return None;
            }
            let file = OwnedHandle::from_raw_handle(raw);
            let mut usb = null_mut();
            if (api.init)(file.as_raw_handle(), &mut usb) == 0 || usb.is_null() {
                return None;
            }
            let mut device = Self {
                usb,
                input: 0,
                output: 0,
                _file: file,
                api,
            };
            let mut desc = [0; 9];
            let mut pipes = [Pipe::default(); 2];
            if (device.api.interface)(usb, 0, &mut desc) == 0 {
                return None;
            }
            for (index, pipe) in pipes.iter_mut().enumerate() {
                if (device.api.query)(usb, 0, index as u8, pipe) == 0 {
                    return None;
                }
            }
            let (input, output) = bulk_pipes(desc, pipes)?;
            device.input = input;
            device.output = output;
            let set = device.api.policy;
            if set(usb, input, 3, 4, 250u32.to_ne_bytes().as_ptr()) == 0
                || set(usb, output, 3, 4, 1000u32.to_ne_bytes().as_ptr()) == 0
                || set(usb, output, 1, 1, &1) == 0
            {
                return None;
            }
            Some(device)
        }
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_android_open(out: &mut *mut Device) -> i32 {
    *out = null_mut();
    let Some(list) = interfaces() else {
        return MISSING;
    };
    let path = match one_device(&list) {
        Ok(p) => p,
        Err(status) => return status,
    };
    let Some(device) = Device::open(path) else {
        return MISSING;
    };
    *out = Box::into_raw(Box::new(device));
    1
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_android_read(
    dev: &Device,
    data: *mut u8,
    length: i32,
    transferred: &mut u32,
) -> u32 {
    *transferred = 0;
    if length <= 0 || data.is_null() {
        return 87;
    }
    // SAFETY: a synchronous call borrows one exclusive pinned span.
    let ok = unsafe {
        (dev.api.read)(
            dev.usb,
            dev.input,
            data,
            length as u32,
            transferred,
            null_mut(),
        )
    };
    if ok == 0 {
        // SAFETY: read the calling thread's last error immediately.
        let error = unsafe { GetLastError() };
        *transferred = 0;
        if error == TIMEOUT {
            return 0;
        }
        return error.max(1);
    }
    if *transferred > length as u32 {
        return 13;
    }
    0
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_android_write(dev: &Device, data: *const u8, length: i32) -> i32 {
    if length <= 0 || data.is_null() {
        return 0;
    }
    let mut transferred = 0;
    // SAFETY: the caller holds its single writer lock and pins the input
    // until the synchronous transfer returns.
    let ok = unsafe {
        (dev.api.write)(
            dev.usb,
            dev.output,
            data,
            length as u32,
            &mut transferred,
            null_mut(),
        )
    };
    i32::from(ok != 0 && transferred == length as u32)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_android_abort(dev: &Device) {
    // SAFETY: WinUsb_AbortPipe cancels pending operations on each endpoint.
    // The session owner waits for them to return before closing the handle.
    unsafe {
        (dev.api.abort)(dev.usb, dev.input);
        (dev.api.abort)(dev.usb, dev.output);
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_android_free(dev: *mut Device) {
    if !dev.is_null() {
        // SAFETY: the last SafeHandle reference returns unique ownership.
        drop(unsafe { Box::from_raw(dev) });
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn requires_exactly_one_device() {
        let one = [92, 92, 63, 92, 85, 0, 0];
        assert_eq!(one_device(&one).unwrap(), &one[..6]);
        for invalid in [&[][..], &[0, 0], &[65, 0, 0], &one[..6]] {
            assert_eq!(one_device(invalid), Err(MISSING));
        }
        assert_eq!(
            one_device(&[92, 92, 63, 92, 85, 0, 65, 0, 0]),
            Err(MULTIPLE)
        );
    }
    #[test]
    fn requires_debugging_class_and_two_bulk_directions() {
        let mut desc = [9, 4, 1, 0, 2, 255, 66, 1, 0];
        let input = Pipe {
            kind: 2,
            id: 0x81,
            ..Default::default()
        };
        let output = Pipe { id: 2, ..input };
        assert_eq!(bulk_pipes(desc, [output, input]), Some((0x81, 2)));
        assert!(bulk_pipes(desc, [input, input]).is_none());
        assert!(bulk_pipes(desc, [input, Pipe { kind: 3, ..output }]).is_none());
        desc[6] = 0;
        assert!(bulk_pipes(desc, [input, output]).is_none());
    }
    #[test]
    fn windows_exports_resolve_without_opening_a_phone() {
        assert!(Api::load().is_some());
        assert!(SystemModule::load("../winusb.dll").is_none());
    }
}
