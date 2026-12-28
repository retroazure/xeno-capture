//! Wire framing for an already-authorized USB session and its initial
//! handshake. Key access and transport ownership stay on the WinUSB worker.
//! This module neither opens a socket nor executes a command.
const LIMIT: u32 = 1024 * 1024;
const LEGACY: u32 = 0x01000000;
const CONNECT: u32 = u32::from_le_bytes(*b"CNXN");
const AUTH: u32 = u32::from_le_bytes(*b"AUTH");

#[repr(C)]
#[derive(Default, Debug, PartialEq, Eq)]
struct Packet {
    command: u32,
    a: u32,
    b: u32,
    size: u32,
    sum: u32,
}
fn decode(header: &[u8; 24], limit: u32) -> Option<Packet> {
    let [command, a, b, size, sum, magic] = header
        .as_chunks::<4>()
        .0
        .first_chunk::<6>()?
        .map(u32::from_le_bytes);
    if magic != !command || size > limit.min(LIMIT) {
        return None;
    }
    Some(Packet {
        command,
        a,
        b,
        size,
        sum,
    })
}
fn checksum(data: &[u8]) -> u32 {
    // Bounded by 1 MiB * 255. This is the legacy wire checksum only.
    data.iter().map(|&v| u32::from(v)).sum()
}
fn encode(command: u32, a: u32, b: u32, version: u32, data: &[u8], header: &mut [u8; 24]) {
    let sum = if version == LEGACY { checksum(data) } else { 0 };
    for (word, value) in header.as_chunks_mut::<4>().0.iter_mut().zip([
        command,
        a,
        b,
        data.len() as u32,
        sum,
        !command,
    ]) {
        *word = value.to_le_bytes()
    }
}
fn valid(p: &Packet, version: u32, data: &[u8]) -> bool {
    p.size as usize == data.len()
        && (version != LEGACY
            || p.command == AUTH
            || (p.command == CONNECT && p.a > LEGACY)
            || checksum(data) == p.sum)
}
#[unsafe(no_mangle)]
extern "system" fn xeno_usb_header(header: &[u8; 24], limit: u32, out: &mut Packet) -> i32 {
    if let Some(packet) = decode(header, limit) {
        *out = packet;
        1
    } else {
        0
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_usb_payload(
    p: &Packet,
    version: u32,
    data: *const u8,
    len: u32,
) -> i32 {
    if len == 0 {
        return i32::from(valid(p, version, &[]));
    }
    if data.is_null() || len > LIMIT || len != p.size {
        return 0;
    }
    // SAFETY: pin covers the entire array returned by ReadExactly, with
    // length checked against the validated header before allocation.
    let bytes = unsafe { std::slice::from_raw_parts(data, len as usize) };
    i32::from(valid(p, version, bytes))
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_usb_encode(
    command: u32,
    a: u32,
    b: u32,
    version: u32,
    data: *const u8,
    len: u32,
    header: &mut [u8; 24],
) -> i32 {
    if len > LIMIT || (len != 0 && data.is_null()) {
        return 0;
    }
    let bytes = if len == 0 {
        &[]
    } else {
        // SAFETY: the worker pins the nonempty source for len bytes,
        // separate from the stack-allocated header.
        unsafe { std::slice::from_raw_parts(data, len as usize) }
    };
    encode(command, a, b, version, bytes, header);
    1
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn header_roundtrip_and_bounds() {
        let mut h = [0; 24];
        let command = u32::from_le_bytes(*b"WRTE");
        encode(command, 3, 7, LEGACY, b"test", &mut h);
        let packet = decode(&h, 4).unwrap();
        assert_eq!(
            packet,
            Packet {
                command,
                a: 3,
                b: 7,
                size: 4,
                sum: 448
            }
        );
        assert!(valid(&packet, LEGACY, b"test"));
        assert!(!valid(&packet, LEGACY, b"tess"));
        assert!(decode(&h, 3).is_none());
        h[20] ^= 1;
        assert!(decode(&h, 4).is_none());
        h[20] ^= 1;
        h[12..16].copy_from_slice(&u32::MAX.to_le_bytes());
        assert!(decode(&h, u32::MAX).is_none())
    }
    #[test]
    fn version_negotiation() {
        let mut h = [0; 24];
        encode(CONNECT, LEGACY + 1, 4096, LEGACY + 1, b"device::", &mut h);
        let mut p = decode(&h, 4096).unwrap();
        assert_eq!(p.sum, 0);
        assert!(valid(&p, LEGACY, b"device::"));
        p.a = LEGACY;
        assert!(!valid(&p, LEGACY, b"device::"));
    }
}
