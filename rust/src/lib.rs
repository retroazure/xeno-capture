//! In-process Windows playback engine. Calls are synchronous. All media times
//! use Media Foundation units (100 nanoseconds). Nothing retains a packet.
// Resolve a typed COM method only inside the unsafe block for its interface.
macro_rules! method {
    ($object:expr,$index:expr,$ty:ty) => {{
        let table = *$object.cast::<*const *const std::ffi::c_void>();
        std::mem::transmute::<*const std::ffi::c_void, $ty>(*table.add($index))
    }};
}

mod audio;
mod bridge;
mod clock;
mod com;
mod controls;
mod devices;
mod effects;
mod format;
mod generation;
mod gpu;
mod image;
mod input;
mod media;
mod motion;
mod output;
mod phone;
mod pipeline;
mod policy;
mod preferences;
mod provider;
mod queue;
mod reader;
mod recording;
mod resize;
mod resource;
mod scheduling;
mod system;
mod usb;
mod window;
mod windows;
