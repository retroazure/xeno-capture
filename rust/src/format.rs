//! IMFAttributes shared by capture negotiation and the MP4 sink.
use crate::com::{Com, Handle, acquire, check};

#[repr(C)]
#[derive(Clone, Copy, Default, PartialEq, Eq)]
pub(super) struct Guid(u32, u16, u16, [u8; 8]);
impl Guid {
    // The last eight bytes stay in printed order in a Windows GUID.
    pub(super) const fn new(id: u128) -> Self {
        Self(
            (id >> 96) as u32,
            (id >> 80) as u16,
            (id >> 64) as u16,
            (id as u64).to_be_bytes(),
        )
    }
}
const _: () = assert!(size_of::<Guid>() == 16);
pub(super) const MAJOR: Guid = Guid::new(0x48eba18e_f8c9_4687_bf11_0a74c9f96a8f);
pub(super) const SUBTYPE: Guid = Guid::new(0xf7e34c9a_42e8_4714_b74b_cb29d72c35e5);
pub(super) const VIDEO: Guid = Guid::new(0x73646976_0000_0010_8000_00aa00389b71);
pub(super) const AUDIO: Guid = Guid::new(0x73647561_0000_0010_8000_00aa00389b71);
pub(super) const YUY2: Guid = Guid::new(0x32595559_0000_0010_8000_00aa00389b71);
pub(super) const NV12: Guid = Guid::new(0x3231564e_0000_0010_8000_00aa00389b71);
pub(super) const NOMINAL_RANGE: Guid = Guid::new(0xc21b8ee5_b956_4071_8daf_325edf5cab11);
pub(super) const YUV_MATRIX: Guid = Guid::new(0x3e23d450_2c75_4d25_a00e_b91670d12327);
pub(super) const RGB32: Guid = Guid::new(0x00000016_0000_0010_8000_00aa00389b71);
pub(super) const H264: Guid = Guid::new(0x34363248_0000_0010_8000_00aa00389b71);
pub(super) const PCM: Guid = Guid::new(0x00000001_0000_0010_8000_00aa00389b71);
pub(super) const AAC: Guid = Guid::new(0x00001610_0000_0010_8000_00aa00389b71);
pub(super) const SIZE: Guid = Guid::new(0x1652c33d_d6b2_4012_b834_72030849a37d);
pub(super) const RATE: Guid = Guid::new(0xc459a2e8_3d2c_4e44_b132_fee5156c7bb0);
pub(super) const ASPECT: Guid = Guid::new(0xc6376a1e_8d0a_4027_be45_6d9a0ad39bb6);
pub(super) const INTERLACE: Guid = Guid::new(0xe2724bb8_e676_4806_b4b2_a8d6efb44ccd);
pub(super) const BITRATE: Guid = Guid::new(0x20332624_fb0d_4d9e_bd0d_cbf6786c102e);
pub(super) const STRIDE: Guid = Guid::new(0x644b4e48_1e02_4516_b0eb_c01ca9d49ac6);
pub(super) const PROFILE: Guid = Guid::new(0xad76a80b_2d5c_4e0b_b375_64e520137036);
pub(super) const CHANNELS: Guid = Guid::new(0x37e48bf5_645e_4c5b_89de_ada9e29b696a);
pub(super) const SAMPLE_RATE: Guid = Guid::new(0x5faeeae7_0290_4c31_9e8a_c534f68d9dba);
pub(super) const BYTES_PER_SECOND: Guid = Guid::new(0x1aab75c8_cfef_451c_ab95_ac034b8e1731);
pub(super) const BLOCK_ALIGN: Guid = Guid::new(0x322de230_9eeb_43bd_ab7a_ff412251541d);
pub(super) const BITS: Guid = Guid::new(0xf2deb57f_40fa_4764_aa33_ed4f2d1ff669);
pub(super) const READER_DOES_NOT_SHUTDOWN_SOURCE: Guid =
    Guid::new(0x56b67165_219e_456d_a22e_2d3004c7fe56);
pub(super) const LOW_LATENCY: Guid = Guid::new(0x9c27891a_ed7a_40e1_88e8_b22727a024ee);
pub(super) const ADVANCED_PROCESSING: Guid = Guid::new(0x0f81da2c_b537_4672_a8b2_a681b17307a3);
pub(super) const HARDWARE: Guid = Guid::new(0xa634a91c_822b_41b9_a494_4de4643612b0);
pub(super) const NO_THROTTLE: Guid = Guid::new(0x08b845d8_2b74_4afe_9d53_be16d2d5ae4f);

#[link(name = "mfplat")]
unsafe extern "system" {
    fn MFCreateAttributes(attrs: *mut Handle, count: u32) -> i32;
    fn MFCreateMediaType(media: *mut Handle) -> i32;
}

pub(super) struct Attributes(Com);
impl Attributes {
    pub fn raw(&self) -> Handle {
        self.0.0
    }

    /// Requires an owned IMFMediaType reference from the source reader.
    pub unsafe fn from_type(media: Com) -> Self {
        Self(media)
    }

    pub fn options() -> Result<Self, i32> {
        // SAFETY: MF creates an owned IMFAttributes on the worker apartment.
        unsafe { acquire(|p| MFCreateAttributes(p, 8)).map(Self) }
    }
    pub fn media(major: Guid, subtype: Guid) -> Result<Self, i32> {
        // SAFETY: IMFMediaType derives from IMFAttributes.
        let t = Self(unsafe { acquire(|p| MFCreateMediaType(p))? });
        t.set_guid(MAJOR, major)?;
        t.set_guid(SUBTYPE, subtype)?;
        Ok(t)
    }
    pub fn set(&self, key: Guid, value: u32) -> Result<(), i32> {
        type Set = unsafe extern "system" fn(Handle, &Guid, u32) -> i32;
        // SAFETY: IMFAttributes::SetUINT32 borrows the key during the call.
        unsafe { check(method!(self.raw(), 21, Set)(self.raw(), &key, value)) }
    }
    pub fn set_pair(&self, key: Guid, hi: u32, lo: u32) -> Result<(), i32> {
        type Set = unsafe extern "system" fn(Handle, &Guid, u64) -> i32;
        let value = (hi as u64) << 32 | lo as u64;
        // SAFETY: IMFAttributes::SetUINT64 borrows the key during the call.
        unsafe { check(method!(self.raw(), 22, Set)(self.raw(), &key, value)) }
    }
    fn set_guid(&self, key: Guid, value: Guid) -> Result<(), i32> {
        type Set = unsafe extern "system" fn(Handle, &Guid, &Guid) -> i32;
        // SAFETY: IMFAttributes::SetGUID copies the value.
        unsafe { check(method!(self.raw(), 24, Set)(self.raw(), &key, &value)) }
    }
    pub fn get(&self, key: Guid, default: u32) -> u32 {
        type Get = unsafe extern "system" fn(Handle, &Guid, &mut u32) -> i32;
        let mut v = 0;
        // SAFETY: IMFAttributes::GetUINT32 writes one value on success.
        let hr = unsafe { method!(self.raw(), 7, Get)(self.raw(), &key, &mut v) };
        if hr < 0 { default } else { v }
    }
    pub fn pair(&self, key: Guid) -> Result<(i32, i32), i32> {
        type Get = unsafe extern "system" fn(Handle, &Guid, &mut u64) -> i32;
        let mut v = 0;
        // SAFETY: IMFAttributes::GetUINT64 writes one value on success.
        unsafe { check(method!(self.raw(), 8, Get)(self.raw(), &key, &mut v))? };
        Ok(((v >> 32) as i32, v as i32))
    }
    pub fn subtype(&self) -> Result<Guid, i32> {
        type Get = unsafe extern "system" fn(Handle, &Guid, &mut Guid) -> i32;
        let mut v = Guid::default();
        // SAFETY: IMFAttributes::GetGUID writes an aligned 16-byte GUID.
        unsafe { check(method!(self.raw(), 10, Get)(self.raw(), &SUBTYPE, &mut v))? };
        Ok(v)
    }
}
