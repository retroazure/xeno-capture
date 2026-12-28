//! Bounded recording interleave. The encoder adapter holds packet leases
//! in a fixed array. Only slot numbers and timestamps cross this boundary.
use crate::media::xeno_queue;

#[repr(C)]
#[derive(Clone, Copy)]
struct Lane<const N: usize> {
    times: [i64; N],
    head: u32,
    len: u32,
}
impl<const N: usize> Lane<N> {
    fn first(&self) -> Option<i64> {
        (self.len != 0).then(|| self.times[self.head as usize])
    }
    fn push(&mut self, time: i64) -> i32 {
        let slot = (self.head as usize + self.len as usize) % N;
        self.times[slot] = time;
        self.len += 1;
        slot as i32
    }
    fn take(&mut self) -> i32 {
        let slot = self.head;
        self.head = (slot + 1) % N as u32;
        self.len -= 1;
        slot as i32
    }
}
const VIDEO: usize = 3;
const AUDIO: usize = 128;
#[repr(C)]
struct Queues {
    video: Lane<VIDEO>,
    audio: Lane<AUDIO>,
}
const _: () = assert!(size_of::<Queues>() == 1064);

// The owner serializes all access under the recorder lock. A negative
// result is an admission decision and never consumes a lease slot.
#[unsafe(no_mangle)]
extern "system" fn xeno_enqueue(
    q: &mut Queues,
    audio: i32,
    time: i64,
    duration: i64,
    origin: i64,
) -> i32 {
    let count = if audio != 0 { q.audio.len } else { q.video.len };
    let action = xeno_queue(audio, count as i32, time, duration, origin);
    if action != 0 {
        return -action;
    }
    if audio != 0 {
        VIDEO as i32 + q.audio.push(time)
    } else {
        q.video.push(time)
    }
}

#[unsafe(no_mangle)]
extern "system" fn xeno_dequeue(q: &mut Queues) -> i32 {
    match (q.audio.first(), q.video.first()) {
        (None, None) => -1,
        (Some(a), Some(v)) if a > v => q.video.take(),
        (Some(_), _) => VIDEO as i32 + q.audio.take(),
        (None, Some(_)) => q.video.take(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn empty() -> Queues {
        Queues {
            video: Lane {
                times: [0; VIDEO],
                head: 0,
                len: 0,
            },
            audio: Lane {
                times: [0; AUDIO],
                head: 0,
                len: 0,
            },
        }
    }
    #[test]
    fn interleaves_and_reuses_all_slots_without_overwriting() {
        let mut q = empty();
        assert_eq!(xeno_enqueue(&mut q, 0, 0, 1, 2), -1);
        for _ in 0..50 {
            for i in 0..3 {
                assert_eq!(xeno_enqueue(&mut q, 0, i * 2, 1, 0), i as i32);
            }
            assert_eq!(xeno_enqueue(&mut q, 0, 6, 1, 0), -2);
            for i in 0..128 {
                assert_eq!(xeno_enqueue(&mut q, 1, i, 1, 0), 3 + i as i32);
            }
            assert_eq!(xeno_enqueue(&mut q, 1, 128, 1, 0), -3);
            for slot in [3, 0, 4, 5, 1, 6, 7, 2] {
                assert_eq!(xeno_dequeue(&mut q), slot);
            }
            for i in 8..131 {
                assert_eq!(xeno_dequeue(&mut q), i);
            }
            assert_eq!(xeno_dequeue(&mut q), -1);
        }
    }
    #[test]
    fn wraps_after_a_partial_drain() {
        let mut q = empty();
        for i in 0..1000 {
            let slot = xeno_enqueue(&mut q, 0, i, 10, 0);
            assert_eq!(slot, (i % 3) as i32);
            if i >= 2 {
                assert_eq!(xeno_dequeue(&mut q), ((i - 2) % 3) as i32);
            }
        }
    }
}
