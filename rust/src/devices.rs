//! Media Foundation input discovery. The caller has started MF and entered
//! an apartment. No device is opened when listing activations. An input
//! reader used for format discovery is borrowed only on its capture thread.
use crate::com::{Com, FAIL, Handle, INVALID, acquire, check};
use crate::format::Guid;
use std::ptr::null_mut;

#[link(name = "ole32")]
unsafe extern "system" {
    fn CoTaskMemFree(ptr: Handle);
}
#[link(name = "mf")]
unsafe extern "system" {
    fn MFEnumDeviceSources(attrs: Handle, devices: *mut *mut Handle, count: *mut u32) -> i32;
    fn MFCreateDeviceSource(attrs: Handle, source: *mut Handle) -> i32;
}

struct Activations {
    items: *mut Handle,
    count: u32,
}
impl Drop for Activations {
    fn drop(&mut self) {
        if self.items.is_null() {
            return;
        }
        // SAFETY: MFEnumDeviceSources transfers the CoTaskMem array and
        // one reference per slot. The iteration code only borrows them.
        unsafe {
            for i in 0..self.count {
                let ptr = *self.items.add(i as usize);
                if !ptr.is_null() {
                    drop(Com(ptr));
                }
            }
            CoTaskMemFree(self.items.cast());
        }
    }
}

struct Text {
    ptr: *mut u16,
    len: u32,
}
impl Drop for Text {
    fn drop(&mut self) {
        // SAFETY: only constructed for GetAllocatedString's owned allocation.
        unsafe { CoTaskMemFree(self.ptr.cast()) }
    }
}
impl Activations {
    fn read(&self, index: u32, key: &Guid) -> Result<Text, i32> {
        if self.items.is_null() || index >= self.count {
            return Err(INVALID);
        }
        type GetText = unsafe extern "system" fn(Handle, &Guid, *mut *mut u16, *mut u32) -> i32;
        // SAFETY: IMFActivate inherits IMFAttributes. The array owns the
        // object for the entire call. No text is retained by the callback.
        unsafe {
            let obj = *self.items.add(index as usize);
            if obj.is_null() {
                return Err(FAIL);
            }
            let mut s = Text {
                ptr: null_mut(),
                len: 0,
            };
            check(method!(obj, 13, GetText)(obj, key, &mut s.ptr, &mut s.len))?;
            if s.ptr.is_null() || s.len > 65535 {
                return Err(INVALID);
            }
            Ok(s)
        }
    }
}
type Add = extern "system" fn(*const u16, u32, *const u16, u32) -> i32;
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_devices(attrs: Handle, name: &Guid, id: &Guid, add: Add) -> i32 {
    if attrs.is_null() {
        return INVALID;
    }
    let mut list = Activations {
        items: null_mut(),
        count: 0,
    };
    // SAFETY: caller provides a live IMFAttributes with a source-type filter.
    let hr = unsafe { MFEnumDeviceSources(attrs, &mut list.items, &mut list.count) };
    if hr < 0 {
        return hr;
    }
    for i in 0..list.count {
        let label = match list.read(i, name) {
            Ok(x) => x,
            Err(hr) => return hr,
        };
        let link = match list.read(i, id) {
            Ok(x) => x,
            Err(hr) => return hr,
        };
        if add(label.ptr, label.len, link.ptr, link.len) == 0 {
            return FAIL;
        }
    }
    0
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_source(attrs: Handle, source: &mut Handle) -> i32 {
    *source = null_mut();
    if attrs.is_null() {
        return INVALID;
    }
    // SAFETY: the source filter contains the user's selected symbolic link.
    // The capture worker takes the sole reference and calls Shutdown and
    // Release on its usual path, including cancellation during startup.
    let hr = unsafe { MFCreateDeviceSource(attrs, source) };
    if hr >= 0 && source.is_null() {
        FAIL
    } else {
        hr
    }
}

const VIDEO_STREAM: u32 = 0xffff_fffc;
const NO_MORE_TYPES: i32 = 0xc00d_36b9u32 as i32;
const MAX_TYPES: usize = 1024;
#[repr(C)]
#[derive(Clone, Copy, Default)]
struct Mode {
    index: u32,
    width: i32,
    height: i32,
    n: i32,
    d: i32,
    subtype: Guid,
}
const _: () = assert!(size_of::<Mode>() == 36);

impl Mode {
    fn parse(index: u32, size: u64, rate: u64) -> Option<Self> {
        let width = (size >> 32) as i32;
        let height = size as i32;
        let n = (rate >> 32) as i32;
        let d = rate as i32;
        if !(1..=7680).contains(&width) || !(1..=4320).contains(&height) || n <= 0 || d <= 0 {
            return None;
        }
        Some(Self {
            index,
            width,
            height,
            n,
            d,
            subtype: Guid::default(),
        })
    }
}
fn order(modes: &mut [Mode]) {
    // Stable sort preserves driver preference among equivalent formats.
    modes.sort_by(|a, b| {
        (b.width * b.height)
            .cmp(&(a.width * a.height))
            .then_with(|| (b.n as f64 / b.d as f64).total_cmp(&(a.n as f64 / a.d as f64)))
    });
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_modes(
    reader: Handle,
    size: &Guid,
    rate: &Guid,
    subtype: &Guid,
    storage: *mut Mode,
    capacity: u32,
    count: &mut u32,
) -> i32 {
    *count = 0;
    if reader.is_null() || storage.is_null() || capacity as usize != MAX_TYPES {
        return INVALID;
    }
    type GetType = unsafe extern "system" fn(Handle, u32, u32, *mut Handle) -> i32;
    type Pair = unsafe extern "system" fn(Handle, &Guid, &mut u64) -> i32;
    type Subtype = unsafe extern "system" fn(Handle, &Guid, &mut Guid) -> i32;
    // SAFETY: the reader is a live IMFSourceReader. The adapter pins
    // MAX_TYPES writable records for the duration of this call. Each
    // returned IMFMediaType is released on every iteration or failure.
    unsafe {
        let output = std::slice::from_raw_parts_mut(storage, MAX_TYPES);
        for i in 0..capacity {
            let media = match acquire(|p| method!(reader, 5, GetType)(reader, VIDEO_STREAM, i, p)) {
                Ok(t) => t,
                Err(NO_MORE_TYPES) => break,
                Err(hr) => return hr,
            };
            let get = method!(media.0, 8, Pair);
            let (mut pixels, mut fps) = (0, 0);
            let hr = get(media.0, size, &mut pixels);
            if hr < 0 {
                return hr;
            }
            let hr = get(media.0, rate, &mut fps);
            if hr < 0 {
                return hr;
            }
            let Some(mut item) = Mode::parse(i, pixels, fps) else {
                continue;
            };
            let hr = method!(media.0, 10, Subtype)(media.0, subtype, &mut item.subtype);
            if hr < 0 {
                return hr;
            }
            output[*count as usize] = item;
            *count += 1;
        }
        order(&mut output[..*count as usize]);
    }
    0
}

fn peaks(bytes: &[u8], channels: i32) -> [f64; 2] {
    let mut levels = [0u16; 2];
    let channels = channels.clamp(1, 2) as usize;
    for frame in bytes.chunks_exact(2 * channels) {
        let left = i16::from_le_bytes([frame[0], frame[1]]).unsigned_abs();
        let right = if channels == 1 {
            left
        } else {
            i16::from_le_bytes([frame[2], frame[3]]).unsigned_abs()
        };
        levels[0] = levels[0].max(left);
        levels[1] = levels[1].max(right);
    }
    levels.map(|v| v as f64 / 32768.0)
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_peaks(
    data: *const u8,
    len: i32,
    channels: i32,
    levels: &mut [f64; 2],
) {
    *levels = [0.0; 2];
    if data.is_null() || len <= 0 {
        return;
    }
    // SAFETY: the capture callback pins exactly len initialized bytes.
    *levels = peaks(
        unsafe { std::slice::from_raw_parts(data, len as usize) },
        channels,
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    fn pair(a: u32, b: u32) -> u64 {
        (a as u64) << 32 | b as u64
    }
    #[test]
    fn original_indices_and_driver_ties() {
        let nv = pair(1920, 1080);
        let mut modes = [
            Mode::parse(9, nv, pair(60000, 1001)).unwrap(),
            Mode::parse(10, nv, pair(60, 1)).unwrap(),
            Mode::parse(11, nv, pair(120, 2)).unwrap(),
            Mode::parse(12, pair(2560, 1440), pair(30, 1)).unwrap(),
        ];
        order(&mut modes);
        assert_eq!(modes.map(|m| m.index), [12, 10, 11, 9]);
        assert!(Mode::parse(0, nv, pair(60, 0)).is_none());
        assert!(Mode::parse(0, pair(7681, 1), pair(1, 1)).is_none());
    }
    #[test]
    fn pcm_handles_minimum_and_partial_frames() {
        assert_eq!(peaks(&[0, 128, 0, 64, 255, 127], 2), [1.0, 0.5]);
        assert_eq!(peaks(&[0, 64, 255], 1), [0.5, 0.5]);
        assert_eq!(peaks(&[0, 128, 0], 2), [0.0, 0.0]);
    }
}
