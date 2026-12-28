//! Capture negotiation stays on the reader's MTA. Only the successful
//! reader reference escapes. Every temporary media type is released here.
use crate::com::{Handle, INVALID, acquire, check};
use crate::format::*;
use std::ptr::null_mut;

#[link(name = "mfreadwrite")]
unsafe extern "system" {
    fn MFCreateSourceReaderFromMediaSource(
        source: Handle,
        attrs: Handle,
        reader: *mut Handle,
    ) -> i32;
}
const AUDIO_STREAM: u32 = 0xffff_fffd;
const VIDEO_STREAM: u32 = 0xffff_fffc;
const ALL_STREAMS: u32 = 0xffff_fffe;
const NO_MORE_TYPES: i32 = 0xc00d_36b9u32 as i32;
const ASYNC_CALLBACK: Guid = Guid::new(0x1e3dbeac_bb43_4c35_b507_cd644464c965);

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_open_reader(
    source: Handle,
    callback: Handle,
    processing: i32,
    out: &mut Handle,
) -> i32 {
    *out = null_mut();
    if source.is_null() || callback.is_null() {
        return INVALID;
    }
    let mut open = || -> Result<(), i32> {
        let options = Attributes::options()?;
        options.set(LOW_LATENCY, 1)?;
        options.set(READER_DOES_NOT_SHUTDOWN_SOURCE, 1)?;
        // ReaderProcessing in the host. MJPG on the Ripsaw needs RGB
        // processing without hardware transforms, even on a capable GPU.
        match processing {
            0 => {}
            1 => {
                options.set(ADVANCED_PROCESSING, 1)?;
                options.set(HARDWARE, 1)?;
            }
            2 => options.set(ADVANCED_PROCESSING, 1)?,
            _ => return Err(INVALID),
        }
        let attrs = options.raw();
        type Unknown = unsafe extern "system" fn(Handle, &Guid, Handle) -> i32;
        // SAFETY: the capture worker owns the source and callback. SetUnknown
        // adds an independent reference, as does reader creation on success.
        let reader = unsafe {
            check(method!(attrs, 27, Unknown)(
                attrs,
                &ASYNC_CALLBACK,
                callback,
            ))?;
            acquire(|p| MFCreateSourceReaderFromMediaSource(source, attrs, p))?
        };
        *out = reader.0;
        std::mem::forget(reader);
        Ok(())
    };
    open().err().unwrap_or(0)
}

type Select = unsafe extern "system" fn(Handle, u32, i32) -> i32;
type SetType = unsafe extern "system" fn(Handle, u32, Handle, Handle) -> i32;
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_select_stream(reader: Handle, stream: u32, index: i32) -> i32 {
    if reader.is_null() || !matches!(stream, VIDEO_STREAM | AUDIO_STREAM) || index < -1 {
        return INVALID;
    }
    type Native = unsafe extern "system" fn(Handle, u32, u32, *mut Handle) -> i32;
    // SAFETY: the worker borrows its live IMFSourceReader on the opening
    // thread. Selection precedes the first asynchronous read.
    unsafe {
        let select = method!(reader, 4, Select);
        let hr = select(reader, ALL_STREAMS, 0);
        if hr < 0 {
            return hr;
        }
        let hr = select(reader, stream, 1);
        if hr < 0 || index < 0 {
            return hr;
        }
        let selected =
            match acquire(|p| method!(reader, 5, Native)(reader, stream, index as u32, p)) {
                Ok(t) => t,
                Err(NO_MORE_TYPES) => return 1,
                Err(hr) => return hr,
            };
        method!(reader, 7, SetType)(reader, stream, null_mut(), selected.0)
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_convert(reader: Handle, stream: u32) -> i32 {
    if reader.is_null() {
        return INVALID;
    }
    let configure = || -> Result<(), i32> {
        let media = match stream {
            AUDIO_STREAM => {
                let t = Attributes::media(AUDIO, PCM)?;
                t.set(BITS, 16)?;
                t
            }
            VIDEO_STREAM => Attributes::media(VIDEO, RGB32)?,
            _ => return Err(INVALID),
        };
        // SAFETY: SetCurrentMediaType consumes neither reference. The
        // worker has not queued a read request yet.
        unsafe {
            check(method!(reader, 7, SetType)(
                reader,
                stream,
                null_mut(),
                media.raw(),
            ))
        }
    };
    configure().err().unwrap_or(0)
}

#[repr(C)]
#[derive(Default)]
struct Format {
    width: i32,
    height: i32,
    stride: i32,
    n: i32,
    d: i32,
    full: i32,
    bt601: i32,
    sample_rate: i32,
    channels: i32,
}
const _: () = assert!(size_of::<Format>() == 36);

fn video_shape(layout: i32, w: i32, h: i32) -> Option<(Guid, i32)> {
    if !(1..=7680).contains(&w) || !(1..=4320).contains(&h) {
        return None;
    }
    match layout {
        0 => Some((RGB32, w * 4)),
        1 if (w | h) & 1 == 0 => Some((NV12, w)),
        2 if w & 1 == 0 => Some((YUY2, w * 2)),
        _ => None,
    }
}

fn describe(actual: &Attributes, stream: u32, layout: i32) -> Result<Format, i32> {
    let subtype = actual.subtype()?;
    if stream == AUDIO_STREAM {
        let sample_rate = actual.get(SAMPLE_RATE, 0) as i32;
        let channels = actual.get(CHANNELS, 0) as i32;
        if subtype != PCM
            || actual.get(BITS, 0) != 16
            || !(1..=2).contains(&channels)
            || !matches!(sample_rate, 44100 | 48000)
        {
            return Err(1);
        }
        return Ok(Format {
            sample_rate,
            channels,
            ..Default::default()
        });
    }
    let (width, height) = actual.pair(SIZE)?;
    let (expected, row) = video_shape(layout, width, height).ok_or(2)?;
    let stride = actual.get(STRIDE, row as u32) as i32;
    if subtype != expected {
        return Err(3);
    }
    if layout != 0 && stride < row {
        return Err(4);
    }
    let (n, d) = actual.pair(RATE).unwrap_or_default();
    Ok(Format {
        width,
        height,
        stride,
        n,
        d,
        full: i32::from(actual.get(NOMINAL_RANGE, 0) == 1),
        bt601: i32::from(actual.get(YUV_MATRIX, if width < 1280 { 2 } else { 1 }) == 2),
        ..Default::default()
    })
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_format(
    reader: Handle,
    stream: u32,
    layout: i32,
    out: &mut Format,
) -> i32 {
    *out = Format::default();
    if reader.is_null() || !matches!(stream, VIDEO_STREAM | AUDIO_STREAM) {
        return INVALID;
    }
    type Current = unsafe extern "system" fn(Handle, u32, *mut Handle) -> i32;
    // SAFETY: GetCurrentMediaType transfers one IMFMediaType reference on
    // success. Only primitive fields get copied back to the caller.
    let actual = unsafe {
        match acquire(|p| method!(reader, 6, Current)(reader, stream, p)) {
            Ok(t) => Attributes::from_type(t),
            Err(hr) => return hr,
        }
    };
    match describe(&actual, stream, layout) {
        Ok(fmt) => {
            *out = fmt;
            0
        }
        Err(code) => code,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn native_layout_constraints() {
        assert_eq!(video_shape(2, 1920, 1081).unwrap().1, 3840);
        assert!(video_shape(1, 1920, 1081).is_none());
        assert!(video_shape(2, 1919, 1080).is_none());
        assert!(video_shape(0, i32::MAX, 1).is_none());
        assert_eq!(video_shape(0, 7680, 4320).unwrap().1, 30720);
        assert!(video_shape(3, 1280, 720).is_none());
    }
}
