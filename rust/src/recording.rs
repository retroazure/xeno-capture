//! The MP4 writer lives entirely on the recording MTA. Submitted samples
//! own a copy of the input, so the pool may recycle it on return.
use crate::com::{Com, Handle, INVALID, acquire, check};
use crate::format::*;
use crate::media::xeno_sample;
use std::ptr::null_mut;

#[link(name = "mfplat")]
unsafe extern "system" {
    fn MFCreateFile(
        access: u32,
        open: u32,
        flags: u32,
        path: *const u16,
        stream: *mut Handle,
    ) -> i32;
    fn MFCreateSample(sample: *mut Handle) -> i32;
    fn MFCreateMemoryBuffer(size: u32, buffer: *mut Handle) -> i32;
}

#[link(name = "mfreadwrite")]
unsafe extern "system" {
    fn MFCreateSinkWriterFromURL(
        path: *const u16,
        stream: Handle,
        attrs: Handle,
        writer: *mut Handle,
    ) -> i32;
}

#[repr(C)]
struct Settings {
    width: u32,
    height: u32,
    n: u32,
    d: u32,
    bitrate: u32,
    sample_rate: u32,
    channels: u32,
    nv12: u32,
}
const _: () = assert!(size_of::<Settings>() == 32);

impl Settings {
    fn valid(&self) -> bool {
        (1..=7680).contains(&self.width)
            && (1..=4320).contains(&self.height)
            && self.n > 0
            && self.d > 0
            && self.bitrate > 0
            && self.nv12 <= 1
            && (self.nv12 == 0 || (self.width | self.height) & 1 == 0)
            && (self.sample_rate == 0
                || ((1..=2).contains(&self.channels) && matches!(self.sample_rate, 44100 | 48000)))
    }
    fn video(&self, encoded: bool) -> Result<Attributes, i32> {
        let subtype = if encoded {
            H264
        } else if self.nv12 != 0 {
            NV12
        } else {
            RGB32
        };
        let t = Attributes::media(VIDEO, subtype)?;
        t.set_pair(SIZE, self.width, self.height)?;
        t.set_pair(RATE, self.n, self.d)?;
        t.set_pair(ASPECT, 1, 1)?;
        t.set(INTERLACE, 2)?;
        if encoded {
            t.set(BITRATE, self.bitrate)?;
            t.set(PROFILE, 100)?;
        } else {
            t.set(STRIDE, self.width * if self.nv12 != 0 { 1 } else { 4 })?;
        }
        Ok(t)
    }
    fn audio(&self, encoded: bool) -> Result<Attributes, i32> {
        let t = Attributes::media(AUDIO, if encoded { AAC } else { PCM })?;
        t.set(CHANNELS, self.channels)?;
        t.set(SAMPLE_RATE, self.sample_rate)?;
        t.set(BITS, 16)?;
        if encoded {
            t.set(BYTES_PER_SECOND, 24000)?;
        } else {
            t.set(BYTES_PER_SECOND, self.sample_rate * self.channels * 2)?;
            t.set(BLOCK_ALIGN, self.channels * 2)?;
        }
        Ok(t)
    }
}

// Release order matters. The sink may use its byte stream during Release.
struct Encoder {
    writer: Com,
    _stream: Com,
    video: u32,
    audio: Option<u32>,
    origin: i64,
    last: [i64; 2],
    video_len: usize,
    audio_align: usize,
}

type Command = unsafe extern "system" fn(Handle) -> i32;
impl Encoder {
    fn open(path: &[u16], s: &Settings, origin: i64) -> Result<Self, i32> {
        if !s.valid()
            || path.len() < 2
            || path.last() != Some(&0)
            || path[..path.len() - 1].contains(&0)
        {
            return Err(INVALID);
        }
        let attrs = Attributes::options()?;
        for key in [HARDWARE, LOW_LATENCY, NO_THROTTLE] {
            attrs.set(key, 1)?;
        }
        // SAFETY: the UTF-16 path is terminated and borrowed for both calls.
        // MF_OPENMODE_FAIL_IF_EXISTING creates the stream exclusively. The
        // URL selects the MP4 container, and both interfaces stay on this MTA.
        let (stream, writer) = unsafe {
            let stream = acquire(|p| MFCreateFile(3, 1, 0, path.as_ptr(), p))?;
            let writer =
                acquire(|p| MFCreateSinkWriterFromURL(path.as_ptr(), stream.0, attrs.raw(), p))?;
            (stream, writer)
        };
        let add = |out: Attributes, input: Attributes| -> Result<u32, i32> {
            type Add = unsafe extern "system" fn(Handle, Handle, &mut u32) -> i32;
            type Input = unsafe extern "system" fn(Handle, u32, Handle, Handle) -> i32;
            let mut id = 0;
            let w = writer.0;
            // SAFETY: two owned IMFMediaTypes are live through AddStream
            // and SetInputMediaType. The writer owns subsequent references.
            unsafe {
                check(method!(w, 3, Add)(w, out.raw(), &mut id))?;
                check(method!(w, 4, Input)(w, id, input.raw(), null_mut()))?;
            }
            Ok(id)
        };
        let video = add(s.video(true)?, s.video(false)?)?;
        let audio = if s.sample_rate != 0 {
            Some(add(s.audio(true)?, s.audio(false)?)?)
        } else {
            None
        };
        // SAFETY: IMFSinkWriter::BeginWriting follows all stream setup.
        unsafe {
            check(method!(writer.0, 5, Command)(writer.0))?;
        }
        let pixels = (s.width * s.height) as usize;
        Ok(Self {
            writer,
            _stream: stream,
            video,
            audio,
            origin,
            last: [-1, -1],
            video_len: if s.nv12 != 0 {
                pixels * 3 / 2
            } else {
                pixels * 4
            },
            audio_align: if audio.is_some() {
                s.channels as usize * 2
            } else {
                1
            },
        })
    }

    fn write(&mut self, audio: bool, bytes: &[u8], time: i64, duration: i64) -> Result<(), i32> {
        let id = if audio {
            if !bytes.len().is_multiple_of(self.audio_align) {
                return Err(INVALID);
            }
            self.audio.ok_or(INVALID)?
        } else {
            if bytes.len() != self.video_len {
                return Err(INVALID);
            }
            self.video
        };
        let stamp = xeno_sample(&mut self.last[audio as usize], time, self.origin);
        // SAFETY: the sink owns both stream IDs and is borrowed exclusively.
        unsafe { submit(self.writer.0, id, bytes, stamp, duration) }
    }
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_encoder(
    path: *const u16,
    length: i32,
    s: &Settings,
    origin: i64,
    out: &mut *mut Encoder,
) -> i32 {
    *out = null_mut();
    if path.is_null() || !(1..=32767).contains(&length) {
        return INVALID;
    }
    // SAFETY: a fixed .NET string includes its trailing NUL.
    let path = unsafe { std::slice::from_raw_parts(path, length as usize + 1) };
    match Encoder::open(path, s, origin) {
        Ok(e) => {
            *out = Box::into_raw(Box::new(e));
            0
        }
        Err(hr) => hr,
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_encoder_close(encoder: *mut Encoder, finish: i32) -> i32 {
    if encoder.is_null() {
        return INVALID;
    }
    // SAFETY: the recording thread transfers its unique ownership back
    // exactly once. Drop also runs when IMFSinkWriter::Finalize fails.
    let e = unsafe { Box::from_raw(encoder) };
    if finish == 0 {
        return 0;
    }
    let w = e.writer.0;
    // SAFETY: the recording worker already drained both queues.
    unsafe { method!(w, 11, Command)(w) }
}

unsafe fn submit(
    writer: Handle,
    index: u32,
    bytes: &[u8],
    time: i64,
    duration: i64,
) -> Result<(), i32> {
    type Lock = unsafe extern "system" fn(Handle, *mut *mut u8, *mut u32, *mut u32) -> i32;
    type Unlock = unsafe extern "system" fn(Handle) -> i32;
    type Length = unsafe extern "system" fn(Handle, u32) -> i32;
    type Attach = unsafe extern "system" fn(Handle, Handle) -> i32;
    type Stamp = unsafe extern "system" fn(Handle, i64) -> i32;
    type Write = unsafe extern "system" fn(Handle, u32, Handle) -> i32;
    let length = bytes.len() as u32;
    // SAFETY: mfplat supplies both interfaces. Lock is paired with Unlock
    // even if the buffer is smaller than requested. The sink holds its own
    // reference to the sample if it uses it after WriteSample returns.
    unsafe {
        let sample = acquire(|out| MFCreateSample(out))?;
        let buffer = acquire(|out| MFCreateMemoryBuffer(length, out))?;
        let (s, b) = (sample.0, buffer.0);
        let mut data = null_mut();
        let mut capacity = 0;
        let mut used = 0;
        check(method!(b, 3, Lock)(b, &mut data, &mut capacity, &mut used))?;
        let valid = !data.is_null() && capacity >= length;
        if valid {
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), data, bytes.len())
        }
        check(method!(b, 4, Unlock)(b))?;
        if !valid {
            return Err(INVALID);
        }
        check(method!(b, 6, Length)(b, length))?;
        check(method!(s, 42, Attach)(s, b))?;
        check(method!(s, 36, Stamp)(s, time))?;
        check(method!(s, 38, Stamp)(s, duration))?;
        check(method!(writer, 6, Write)(writer, index, s))
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_write(
    encoder: &mut Encoder,
    audio: i32,
    src: *const u8,
    len: i32,
    time: i64,
    duration: i64,
) -> i32 {
    if src.is_null() || len <= 0 {
        return INVALID;
    }
    // SAFETY: the recorder passes a fixed ReadOnlySpan and owns the writer
    // exclusively until the final call completes.
    let bytes = unsafe { std::slice::from_raw_parts(src, len as usize) };
    encoder
        .write(audio != 0, bytes, time, duration)
        .err()
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_invalid_media_and_embedded_nuls_before_creating_a_file() {
        let mut settings = Settings {
            width: 1920,
            height: 1080,
            n: 60000,
            d: 1001,
            bitrate: 24_000_000,
            sample_rate: 48000,
            channels: 2,
            nv12: 1,
        };
        assert!(settings.valid());
        assert!(Encoder::open(&[65, 0, 66, 0], &settings, 0).is_err());
        assert!(Encoder::open(&[65, 66], &settings, 0).is_err());
        settings.channels = 0;
        assert!(!settings.valid());
        settings.sample_rate = 0;
        assert!(settings.valid());
        settings.width = 1919;
        assert!(!settings.valid());
        settings.width = 1920;
        settings.d = 0;
        assert!(!settings.valid());
    }
}
