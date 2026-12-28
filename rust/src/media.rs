//! Checked capture planes, Android media profiles and independent recording
//! clocks. Source buffers are borrowed only while MF or WGC holds the lock.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(C)]
struct Plane {
    row: i32,
    rows: i32,
    pitch: i32,
}
impl Plane {
    fn fits(self, length: u32) -> bool {
        let pitch = self.pitch.unsigned_abs() as u64;
        self.row > 0
            && self.rows > 0
            && pitch >= self.row as u64
            && pitch * (self.rows - 1) as u64 + self.row as u64 <= length as u64
    }
    fn plan(id: i32, w: i32, h: i32, stride: i32, length: u32) -> Option<Self> {
        if !(1..=7680).contains(&w) || !(1..=4320).contains(&h) {
            return None;
        }
        let (row, rows) = match id {
            0 => (w * 4, h),
            1 if (w | h) & 1 == 0 => (w, h * 3 / 2),
            2 if w & 1 == 0 => (2 * w, h),
            _ => return None,
        };
        if id != 0 && stride < row {
            return None;
        }
        let pitch = if id != 0 && length == (row * rows) as u32 {
            row
        } else {
            stride
        };
        let result = Self { row, rows, pitch };
        result.fits(length).then_some(result)
    }
    fn copy<T: Copy>(self, src: &[T], dst: &mut [T]) {
        if self.pitch == self.row {
            dst.copy_from_slice(&src[..dst.len()]);
            return;
        }
        let stride = self.pitch.unsigned_abs() as usize;
        for (i, row) in dst.chunks_exact_mut(self.row as usize).enumerate() {
            let y = if self.pitch < 0 {
                self.rows as usize - i - 1
            } else {
                i
            };
            let offset = y * stride;
            row.copy_from_slice(&src[offset..offset + row.len()]);
        }
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_plane(
    id: i32,
    w: i32,
    h: i32,
    stride: i32,
    length: u32,
    result: &mut Plane,
) -> i32 {
    let plan = Plane::plan(id, w, h, stride, length);
    *result = plan.unwrap_or_default();
    i32::from(plan.is_some())
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_copy(
    plane: Plane,
    input: *const u8,
    len: u32,
    output: *mut u8,
    size: i32,
) -> i32 {
    if input.is_null()
        || output.is_null()
        || !plane.fits(len)
        || plane.row.checked_mul(plane.rows) != Some(size)
    {
        return 0;
    }
    // SAFETY: driver buffer is locked with validated length, destination
    // packet pinned and exclusive. The two allocations are disjoint. A
    // driver need not initialize padding between visible scanlines.
    unsafe {
        plane.copy(
            std::slice::from_raw_parts(input.cast::<std::mem::MaybeUninit<u8>>(), len as usize),
            std::slice::from_raw_parts_mut(
                output.cast::<std::mem::MaybeUninit<u8>>(),
                size as usize,
            ),
        )
    }
    1
}
#[repr(C)]
struct Profile {
    size: i32,
    fps: i32,
    mbps: i32,
}
#[unsafe(no_mangle)]
extern "system" fn xeno_phone(profile: i32) -> Profile {
    let (size, fps, mbps) = match profile {
        1 => (1280, 60, 5),
        2 => (1920, 60, 8),
        3 => (1280, 0, 8),
        _ => (1280, 30, 4),
    };
    Profile { size, fps, mbps }
}
pub(super) fn xeno_sample(last: &mut i64, time: i64, origin: i64) -> i64 {
    *last = time
        .saturating_sub(origin)
        .max(0)
        .max(last.saturating_add(1));
    *last
}
pub(super) fn xeno_queue(audio: i32, count: i32, time: i64, duration: i64, origin: i64) -> i32 {
    if time.saturating_add(duration) < origin {
        return 1;
    }
    if audio != 0 {
        if count >= 128 {
            return 3;
        }
    } else if count >= 3 {
        return 2;
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn padded_and_bottom_up() {
        let p = Plane::plan(0, 1, 2, -6, 10).unwrap();
        let mut dest = [0u8; 8];
        p.copy(&[1, 2, 3, 4, 0, 0, 5, 6, 7, 8], &mut dest);
        assert_eq!(dest, [5, 6, 7, 8, 1, 2, 3, 4]);
        assert!(Plane::plan(0, 1, 2, -6, 9).is_none());
        assert!(Plane::plan(1, 8, 8, 10, 95).is_none());
        assert_eq!(Plane::plan(1, 8, 8, 10, 96).unwrap().pitch, 8);
        assert!(Plane::plan(2, 7, 8, 16, 128).is_none());
    }
    #[test]
    fn recording_tracks_source() {
        for rate in [30, 60, 120, 240] {
            let mut last = -1;
            for n in 0..1000 {
                let t = n * 10_000_000 / rate;
                assert_eq!(xeno_sample(&mut last, t + 50, 50), t);
            }
        }
        assert_eq!(xeno_queue(0, 3, 0, 100, 0), 2);
        assert_eq!(xeno_queue(1, 127, 0, 100, 0), 0);
        assert_eq!(xeno_queue(1, 128, 0, 100, 0), 3);
    }
}
