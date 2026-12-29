//! Validated, tightly packed images. Only the logical packet length is visible.
#[derive(PartialEq, Eq, Clone, Copy)]
pub enum Layout {
    Bgra,
    Nv12,
    Yuy2,
}
pub struct Image<'a> {
    pub data: &'a [u8],
    w: usize,
    h: usize,
    layout: Layout,
    pitch: usize,
}
impl<'a> Image<'a> {
    pub fn new(data: &'a [u8], width: i32, height: i32, id: i32) -> Option<Self> {
        if !(1..=16384).contains(&width) || !(1..=16384).contains(&height) {
            return None;
        }
        let (w, h) = (width as usize, height as usize);
        let (layout, pitch, len) = match id {
            0 => (Layout::Bgra, 4, w * h * 4),
            1 if (w | h) & 1 == 0 => (Layout::Nv12, 1, w * h * 3 / 2),
            2 if w & 1 == 0 => (Layout::Yuy2, 2, w * h * 2),
            _ => return None,
        };
        (data.len() >= len).then_some(Self {
            data,
            w,
            h,
            layout,
            pitch,
        })
    }
    pub fn cuts_history(&self, next: &Self) -> bool {
        if !self.compatible(next) {
            return true;
        }
        let mut brighter = 0;
        let mut darker = 0;
        for row in 0..9 {
            let y = (2 * row + 1) * self.h / 18;
            for col in 0..16 {
                let x = (2 * col + 1) * self.w / 32;
                let i = (y * self.w + x) * self.pitch;
                let luma = |d: &[u8]| {
                    if self.pitch != 4 {
                        d[i] as i32
                    } else {
                        (19 * d[i] as i32 + 183 * d[i + 1] as i32 + 54 * d[i + 2] as i32) >> 8
                    }
                };
                let delta = luma(next.data) - luma(self.data);
                brighter += i32::from(delta > 64);
                darker += i32::from(delta < -64);
            }
            if brighter.max(darker) + (8 - row as i32) * 16 < 108 {
                return false;
            }
        }
        true
    }
    pub fn same(&self, other: &Self) -> bool {
        if self.data.len() != other.data.len() || !self.compatible(other) {
            return false;
        }
        let length = self.data.len();
        if length >= 4096 {
            let center =
                length / if self.layout == Layout::Nv12 { 3 } else { 2 } + self.w * self.pitch / 2;
            if center <= length - 64
                && self.data[center..center + 64] != other.data[center..center + 64]
            {
                return false;
            }
        }
        self.data == other.data
    }
    fn compatible(&self, other: &Self) -> bool {
        self.layout == other.layout && self.w == other.w && self.h == other.h
    }
    fn uv(&self, x: usize, y: usize) -> usize {
        match self.layout {
            Layout::Yuy2 => (y * self.w + (x & !1)) * 2 + 1,
            _ => self.w * self.h + y / 2 * self.w + (x & !1),
        }
    }
    pub fn convert(&self, out: &mut [u8], full: bool, bt601: bool) -> bool {
        if self.layout == Layout::Bgra || out.len() != self.w * self.h * 4 {
            return false;
        }
        let (black, ys, cs) = if full {
            (0.0, 1.0, 1.0)
        } else {
            (16.0, 255.0 / 219.0, 255.0 / 224.0)
        };
        let (red, gu, gv, blue) = if bt601 {
            (1.402, 0.344136, 0.714136, 1.772)
        } else {
            (1.5748, 0.187324, 0.468124, 1.8556)
        };
        let byte = |v: f64| v.round_ties_even() as u8;
        for (y, row) in out.chunks_exact_mut(self.w * 4).enumerate() {
            for (x, pair) in row.as_chunks_mut::<8>().0.iter_mut().enumerate() {
                let x = x * 2;
                let uv = self.uv(x, y);
                let mut u = self.data[uv] as f64;
                let mut v = self.data[uv + self.pitch] as f64;
                for (n, pixel) in pair.as_chunks_mut::<4>().0.iter_mut().enumerate() {
                    if n == 1 && self.layout == Layout::Yuy2 && x + 2 < self.w {
                        u = (u + self.data[uv + 4] as f64) * 0.5;
                        v = (v + self.data[uv + 6] as f64) * 0.5;
                    }
                    let l = (self.data[(y * self.w + x + n) * self.pitch] as f64 - black) * ys;
                    let (u, v) = ((u - 128.0) * cs, (v - 128.0) * cs);
                    pixel.copy_from_slice(&[
                        byte(l + blue * u),
                        byte(l - gu * u - gv * v),
                        byte(l + red * v),
                        255,
                    ]);
                }
            }
        }
        true
    }
    pub fn detect_pan(&self, next: &Self, warp: bool) -> Pan {
        if self.w < 320 || self.h < 180 || !self.compatible(next) {
            return Pan::default();
        }
        let (mx, my) = (160.min(self.w / 6), 160.min(self.h / 6));
        let mut positions = [0usize; 512];
        let mut moving = 0;
        // Store positions in the visitation order, avoiding a permutation for
        // every candidate. Check both axes and retain the runner-up.
        for (index, p) in positions.iter_mut().enumerate() {
            let i = (index * 73) & 511;
            let x = mx + (((i % 32 * 32 + ((i * 13 + i / 32 * 7) & 31)) * (self.w - 2 * mx)) >> 10);
            let y = my + (((i / 32 * 32 + ((i * 23) & 31)) * (self.h - 2 * my)) >> 9);
            *p = (y * self.w + x) * self.pitch + usize::from(self.pitch == 4);
            moving += usize::from(self.data[*p].abs_diff(next.data[*p]) >= 12);
        }
        if moving < 192 {
            return Pan::default();
        }
        let mismatches = |samples: &[usize], offset: isize, cutoff: usize| {
            let mut misses = 0;
            for &p in samples {
                if self.data[p].abs_diff(next.data[p.wrapping_add_signed(offset)]) > 4 {
                    misses += 1;
                    if misses >= cutoff {
                        break;
                    }
                }
            }
            misses
        };
        let mut best = 28;
        let mut second = 28;
        let mut candidate = Pan::default();
        for (horizontal, range, step) in [(true, mx, self.pitch), (false, my, self.w * self.pitch)]
        {
            // Nearby translations are common. Once a candidate wins, only
            // offsets within three misses can change the ambiguity decision.
            // Still test every signed offset on both axes.
            for delta in (1..=range as i32).flat_map(|d| [d, -d]) {
                let offset = delta as isize * step as isize;
                let misses = mismatches(&positions, offset, second.min(best + 4));
                if misses < best {
                    second = best;
                    best = misses;
                    candidate = if horizontal {
                        Pan { x: delta, y: 0 }
                    } else {
                        Pan { x: 0, y: delta }
                    };
                } else {
                    second = second.min(misses)
                }
                if second < 4 {
                    return Pan::default();
                }
            }
        }
        if warp && best > 24 {
            // The samples are at least 53 columns and 30 rows from the edge.
            // Reject unlikely diagonals on a short prefix. Only an unambiguous
            // full-grid match can advance to the independent colour check.
            let mut finalists = 0;
            for y in -12..=12 {
                for x in -16..=16 {
                    if x == 0 || y == 0 {
                        continue;
                    }
                    let offset = (y * self.w as i32 + x) as isize * self.pitch as isize;
                    if mismatches(&positions[..16], offset, 4) == 4 {
                        continue;
                    }
                    finalists += 1;
                    if finalists > 32 {
                        return Pan::default();
                    }
                    let misses = mismatches(&positions, offset, second.min(best + 4));
                    if misses < best {
                        second = best;
                        best = misses;
                        candidate = Pan { x, y };
                    } else {
                        second = second.min(misses);
                    }
                }
            }
        }
        if best > 24 || second - best < 4 || !self.verify(next, candidate) {
            Pan::default()
        } else {
            candidate
        }
    }
    fn verify(&self, next: &Self, pan: Pan) -> bool {
        let mut misses = 0;
        let position = |index: usize, delta: i32, extent: usize, count: usize| {
            let length = extent - delta.unsigned_abs() as usize;
            let p = (-delta).max(0) as usize + (2 * index + 1) * length / (2 * count);
            (p, p.wrapping_add_signed(delta as isize))
        };
        for row in 0..18 {
            let (y, ty) = position(row, pan.y, self.h, 18);
            for col in 0..32 {
                let (x, tx) = position(col, pan.x, self.w, 32);
                let a = (y * self.w + x) * self.pitch;
                let b = (ty * self.w + tx) * self.pitch;
                let matches = if self.pitch == 4 {
                    (0..3).all(|c| self.data[a + c].abs_diff(next.data[b + c]) <= 12)
                } else {
                    let u = self.uv(x, y);
                    let v = next.uv(tx, ty);
                    self.data[a].abs_diff(next.data[b]) <= 8
                        && self.data[u].abs_diff(next.data[v]) <= 16
                        && self.data[u + self.pitch].abs_diff(next.data[v + self.pitch]) <= 16
                };
                if !matches {
                    misses += 1;
                    if misses > 28 {
                        return false;
                    }
                }
            }
        }
        true
    }
    pub fn estimate(&self, probe: u32) -> i32 {
        if !matches!(self.h, 720 | 1080 | 1440 | 2160) || self.w != self.h * 16 / 9 {
            return 0;
        }
        let mut across = [0u32; 12];
        let mut down = [0u32; 12];
        let mut active = 0;
        let probe = probe as usize;
        for tile in 0..12 {
            let x = (2 * (tile % 4) + 1) * self.w / 8 - 24 + ((probe * 13 + tile * 7) & 31);
            let y = (2 * (tile / 4) + 1) * self.h / 6 - 24 + ((probe * 7 + tile * 13) & 31);
            let mut energy = 0;
            for row in y..y + 24 {
                for col in x..x + 24 {
                    let i = (row * self.w + col) * self.pitch + usize::from(self.pitch == 4);
                    let difference =
                        |stride| self.data[i].abs_diff(self.data[i - stride]).min(112) as u32;
                    let dx = difference(self.pitch);
                    let dy = difference(self.w * self.pitch);
                    across[col % 12] += dx * dx;
                    down[row % 12] += dy * dy;
                    energy += dx + dy;
                }
            }
            if energy > 24 * 24 * 5 {
                active += 1
            }
        }
        if active < 6 {
            return 0;
        }
        let factor = scale(across);
        if factor == 0
            || factor != scale(down)
            || !(self.w * factor).is_multiple_of(24)
            || !(self.h * factor).is_multiple_of(24)
        {
            return 0;
        }
        (self.h * factor / 12) as i32
    }
}

fn scale(bins: [u32; 12]) -> usize {
    let energy = bins.iter().sum::<u32>() as f64;
    if energy < 6912.0 * 9.0 {
        return 0;
    }
    let (mut best, mut second, mut result) = (0.0, 0.0_f64, 0);
    for factor in [6, 8, 9, 10] {
        let response = bins
            .iter()
            .enumerate()
            .map(|(i, &v)| {
                v as f64 * (std::f64::consts::TAU * i as f64 * factor as f64 / 12.0).cos()
            })
            .sum::<f64>()
            / energy;
        if response > best {
            second = best;
            best = response;
            result = factor
        } else {
            second = second.max(response)
        }
    }
    if best >= 0.18 && best - second >= 0.10 {
        result
    } else {
        0
    }
}

#[derive(Default, Debug, PartialEq, Eq, Clone, Copy)]
#[repr(C)]
pub struct Pan {
    x: i32,
    y: i32,
}

#[derive(Default)]
#[repr(C)]
pub struct Resolution {
    width: i32,
    height: i32,
    wait: i32,
    candidate: i32,
    confirmations: i32,
    probe: u32,
    result: i32,
}
impl Resolution {
    pub fn observe(&mut self, frame: &Image) {
        if self.width != frame.w as i32 || self.height != frame.h as i32 {
            *self = Self {
                width: frame.w as i32,
                height: frame.h as i32,
                ..Self::default()
            };
        }
        if self.wait > 0 {
            self.wait -= 1;
            return;
        }
        let value = frame.estimate(self.probe);
        self.probe = self.probe.wrapping_add(1);
        if value != self.candidate {
            self.candidate = value;
            self.confirmations = 0
        }
        self.confirmations = (self.confirmations + 1).min(3);
        if self.confirmations >= 3 {
            self.result = value
        }
        self.wait = if value == self.result { 11 } else { 3 };
    }
}

#[repr(C)]
pub struct Tracker {
    distinct: i64,
    period: i64,
    width: u32,
    height: u32,
    pitch: u32,
    initialized: u32,
    seen: u32,
    next: u32,
    ratio: u32,
    votes: [u32; 7],
    columns: [u32; 64],
    rows: [u32; 36],
    prior: [u8; 2304],
}
impl Tracker {
    pub fn observe(&mut self, frame: &Image, time: i64, duration: i64) -> u32 {
        if duration <= 0 {
            return self.ratio.max(1);
        }
        let shape = (frame.w as u32, frame.h as u32, frame.pitch as u32);
        let changed = shape != (self.width, self.height, self.pitch);
        if changed || duration.abs_diff(self.period) > (duration / 100).max(1) as u64 {
            self.initialized = 0;
            self.seen = 0;
            self.next = 0;
            self.ratio = 1;
            self.period = duration;
            if changed {
                (self.width, self.height, self.pitch) = shape;
                for (x, c) in self.columns.iter_mut().enumerate() {
                    *c = (2 * x as u32 + 1) * self.width / 128 * self.pitch
                }
                for (y, r) in self.rows.iter_mut().enumerate() {
                    *r = (2 * y as u32 + 1) * self.height / 72 * self.width * self.pitch
                }
            }
        }
        let mut changes = 0;
        for (&row, samples) in self.rows.iter().zip(self.prior.as_chunks_mut::<64>().0) {
            for (&col, prior) in self.columns.iter().zip(samples) {
                let i = (row + col) as usize;
                let d = frame.data;
                let value = if frame.pitch == 4 {
                    ((d[i] as u32 * 19 + d[i + 1] as u32 * 183 + d[i + 2] as u32 * 54) >> 8) as u8
                } else {
                    d[i]
                };
                changes += usize::from(value.abs_diff(*prior) > 3);
                *prior = value;
            }
        }
        if self.initialized != 0 {
            if changes < 3 {
                return self.ratio;
            }
            let delta = time.saturating_sub(self.distinct);
            let ratio = (delta as f64 / duration as f64).round_ties_even() as u32;
            if (1..=4).contains(&ratio)
                && delta.abs_diff(duration.saturating_mul(ratio as i64)) < (duration / 4) as u64
            {
                self.votes[self.next as usize] = ratio;
                self.next = (self.next + 1) % 7;
                self.seen = (self.seen + 1).min(7);
                if self.votes[..self.seen as usize]
                    .iter()
                    .filter(|&&r| r == ratio)
                    .count()
                    >= 3
                {
                    self.ratio = ratio
                }
            }
        }
        self.initialized = 1;
        self.distinct = time;
        self.ratio
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn rejects_incomplete_chroma_and_odd_sizes() {
        for (w, h, id) in [
            (2, 2, 1),
            (3, 2, 2),
            (2, 3, 1),
            (16385, 2, 0),
            (-1, 1, 1),
            (1, 1, 3),
        ] {
            assert!(Image::new(&[1; 5], w, h, id).is_none());
        }
    }
    #[test]
    fn neutral_limited_range() {
        for (id, source) in [
            (1, &[16, 235, 16, 235, 128, 128][..]),
            (2, &[16, 128, 235, 128, 16, 128, 235, 128][..]),
        ] {
            let frame = Image::new(source, 2, 2, id).unwrap();
            let mut result = [0; 16];
            assert!(frame.convert(&mut result, false, false));
            assert_eq!(
                result,
                [0, 0, 0, 255, 255, 255, 255, 255].repeat(2).as_slice()
            );
        }
    }
    #[test]
    fn repeating_diagonal_texture_has_no_unique_motion() {
        let mut a = vec![128; 320 * 180 * 3 / 2];
        let mut b = a.clone();
        for i in 0..320 * 180 {
            let x = i % 320;
            let y = i / 320;
            a[i] = ((x % 8) * 32 + (y % 8) * 4) as u8;
            b[i] = (((x + 3) % 8) * 32 + ((y + 4) % 8) * 4) as u8;
        }
        let before = Image::new(&a, 320, 180, 1).unwrap();
        let after = Image::new(&b, 320, 180, 1).unwrap();
        assert_eq!(before.detect_pan(&after, true), Pan::default());
    }

    #[test]
    fn diagonal_prediction_requires_unique_matching_pixels_and_chroma() {
        const W: usize = 320;
        const H: usize = 180;
        for (layout, stride, size) in [(0, 4, W * H * 4), (1, 1, W * H * 3 / 2), (2, 2, W * H * 2)]
        {
            let mut a = vec![128; size];
            let mut b = a.clone();
            let mut seed = 41_u32;
            for y in 0..H - 12 {
                for x in 16..W {
                    seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
                    let channel = usize::from(layout == 0);
                    let i = (y * W + x) * stride + channel;
                    let j = ((y + 12) * W + x - 16) * stride + channel;
                    a[i] = (seed >> 24) as u8;
                    b[j] = a[i];
                }
            }
            let before = Image::new(&a, W as i32, H as i32, layout).unwrap();
            let after = Image::new(&b, W as i32, H as i32, layout).unwrap();
            assert_eq!(before.detect_pan(&after, false), Pan::default());
            assert_eq!(before.detect_pan(&after, true), Pan { x: -16, y: 12 });
            assert_eq!(after.detect_pan(&before, true), Pan { x: 16, y: -12 });
            if layout == 1 {
                b[W * H..].fill(0);
            } else {
                let channel = usize::from(layout == 2);
                b.iter_mut()
                    .skip(channel)
                    .step_by(stride)
                    .for_each(|v| *v = 0);
            }
            let cut = Image::new(&b, W as i32, H as i32, layout).unwrap();
            assert_eq!(before.detect_pan(&cut, true), Pan::default());
        }
    }

    #[test]
    fn pan_requires_color_agreement() {
        let mut a = vec![128; 320 * 180 * 3 / 2];
        let mut b = a.clone();
        let mut seed = 19_u32;
        for i in 0..320 * 180 - 9 {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            a[i] = (seed >> 24) as u8;
            b[i + 9] = a[i];
        }
        let before = Image::new(&a, 320, 180, 1).unwrap();
        assert_eq!(
            before.detect_pan(&Image::new(&b, 320, 180, 1).unwrap(), false),
            Pan { x: 9, y: 0 }
        );
        b[320 * 180..].fill(0);
        assert_eq!(
            before.detect_pan(&Image::new(&b, 320, 180, 1).unwrap(), false),
            Pan::default()
        );
    }
}
