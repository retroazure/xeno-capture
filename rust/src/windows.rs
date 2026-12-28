//! Windows-only scheduling and power management. Windows SafeHandles in the
//! adapter ensure a concurrent shutdown cannot free a handle borrowed here.
use std::ffi::c_void;
use std::ptr::{null, null_mut};
type Handle = *mut c_void;
#[repr(C)]
struct Reason {
    version: u32,
    flags: u32,
    text: *const u16,
    reserved: [usize; 2],
}
#[derive(Default)]
#[repr(C)]
struct Monitor {
    size: u32,
    rectangles: [i32; 8],
    flags: u32,
    name: [u16; 32],
}
#[repr(C)]
struct Mode {
    prefix: [u16; 34],
    size: u16,
    padding: [u16; 57],
    hz: u32,
    suffix: [u32; 8],
}
const _: () =
    assert!(size_of::<Reason>() == 32 && size_of::<Monitor>() == 104 && size_of::<Mode>() == 220);

#[link(name = "kernel32")]
unsafe extern "system" {
    fn PowerCreateRequest(reason: *const Reason) -> Handle;
    fn PowerSetRequest(handle: Handle, kind: u32) -> i32;
    fn PowerClearRequest(handle: Handle, kind: u32) -> i32;
    fn CloseHandle(handle: Handle) -> i32;
    fn GetLastError() -> u32;
    fn CreateWaitableTimerExW(
        attributes: Handle,
        name: *const u16,
        flags: u32,
        access: u32,
    ) -> Handle;
    fn SetWaitableTimer(
        handle: Handle,
        due: *const i64,
        period: i32,
        callback: Handle,
        arg: Handle,
        resume: i32,
    ) -> i32;
    pub(crate) fn WaitForMultipleObjects(
        count: u32,
        handles: *const Handle,
        all: i32,
        timeout: u32,
    ) -> u32;
    fn QueryPerformanceCounter(ticks: *mut i64) -> i32;
}
#[link(name = "user32")]
unsafe extern "system" {
    fn MonitorFromWindow(hwnd: Handle, flags: u32) -> Handle;
    fn GetMonitorInfoW(handle: Handle, info: *mut Monitor) -> i32;
    fn EnumDisplaySettingsW(device: *const u16, index: u32, mode: *mut Mode) -> i32;
}

#[derive(Clone, Copy, Default)]
#[repr(C)]
struct Placement {
    size: u32,
    flags: u32,
    show: u32,
    points: [i32; 4],
    normal: [i32; 4],
}
const _: () = assert!(size_of::<Placement>() == 44);
#[link(name = "user32")]
unsafe extern "system" {
    fn GetWindowPlacement(hwnd: Handle, placement: *mut Placement) -> i32;
    fn SetWindowPlacement(hwnd: Handle, placement: *const Placement) -> i32;
    fn SetWindowPos(hwnd: Handle, after: Handle, x: i32, y: i32, w: i32, h: i32, flags: u32)
    -> i32;
    fn EnumDisplayMonitors(
        dc: Handle,
        clip: Handle,
        visitor: unsafe extern "system" fn(Handle, Handle, Handle, isize) -> i32,
        data: isize,
    ) -> i32;
}

fn status(result: i32) -> u32 {
    if result != 0 {
        return 0;
    }
    // SAFETY: reads only the calling thread's last error. Some drivers leave
    // this unset on failure, so preserve a distinct failure code in that case.
    match unsafe { GetLastError() } {
        0 => 31,
        err => err,
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_save_window(hwnd: Handle, result: &mut Placement) -> u32 {
    result.size = size_of::<Placement>() as u32;
    // SAFETY: write to a full WINDOWPLACEMENT for the calling window.
    status(unsafe { GetWindowPlacement(hwnd, result) })
}

impl Placement {
    fn restored(mut self, minimized: bool) -> Self {
        if minimized {
            if self.show == 3 {
                self.flags |= 2;
            } // WPF_RESTORETOMAXIMIZED
            self.show = 7; // SW_SHOWMINNOACTIVE
        } else if self.show == 1 {
            self.show = 4;
        } // SW_SHOWNOACTIVATE
        self
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_restore_window(hwnd: Handle, saved: Placement, minimized: i32) -> u32 {
    if saved.size != size_of::<Placement>() as u32 {
        return 87;
    }
    let placement = saved.restored(minimized != 0);
    // SAFETY: a local copy is stable across reentrant layout messages.
    status(unsafe { SetWindowPlacement(hwnd, &placement) })
}

#[unsafe(no_mangle)]
extern "system" fn xeno_position(hwnd: Handle, x: i32, y: i32, w: i32, h: i32) -> u32 {
    // SAFETY: only moves the host window. Keep owner, focus and Z ordering.
    status(unsafe { SetWindowPos(hwnd, null_mut(), x, y, w, h, 0x214) })
}

fn monitor_info(handle: Handle) -> Option<Monitor> {
    let mut info = Monitor {
        size: size_of::<Monitor>() as u32,
        ..Monitor::default()
    };
    // SAFETY: this is a full MONITORINFOEXW. The handle can go stale on hotplug.
    if unsafe { GetMonitorInfoW(handle, &mut info) } == 0 {
        return None;
    }
    info.name[31] = 0;
    Some(info)
}

struct Displays<'a> {
    entries: &'a mut [Monitor],
    count: usize,
    failed: bool,
}
unsafe extern "system" fn collect_display(
    handle: Handle,
    _dc: Handle,
    _clip: Handle,
    data: isize,
) -> i32 {
    // SAFETY: EnumDisplayMonitors calls this visitor synchronously with our
    // stack-owned state. It retains neither the visitor nor the slice.
    let state = unsafe { &mut *(data as *mut Displays<'_>) };
    if let Some(info) = monitor_info(handle) {
        if let Some(entry) = state.entries.get_mut(state.count) {
            *entry = info;
        }
        state.count += 1;
    } else {
        state.failed = true;
    }
    1
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_displays(entries: *mut Monitor, capacity: i32) -> i32 {
    if entries.is_null() || !(1..=256).contains(&capacity) {
        return 0;
    }
    let mut state = Displays {
        // SAFETY: adapter pins capacity initialized entries throughout the call.
        entries: unsafe { std::slice::from_raw_parts_mut(entries, capacity as usize) },
        count: 0,
        failed: false,
    };
    // SAFETY: the unfiltered desktop enumeration is synchronous.
    let ok = unsafe {
        EnumDisplayMonitors(
            null_mut(),
            null_mut(),
            collect_display,
            (&mut state as *mut Displays<'_>) as isize,
        )
    };
    if ok == 0 || state.failed {
        0
    } else {
        state.count as i32
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_app_display(hwnd: Handle, result: &mut Monitor) -> i32 {
    // SAFETY: MONITOR_DEFAULTTONEAREST also handles windows between displays.
    let Some(info) = monitor_info(unsafe { MonitorFromWindow(hwnd, 2) }) else {
        return 0;
    };
    *result = info;
    1
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_refresh_rate(hwnd: Handle, name: *const u16) -> f64 {
    let info;
    let mut mode = Mode {
        prefix: [0; 34],
        size: 220,
        padding: [0; 57],
        hz: 0,
        suffix: [0; 8],
    };
    // SAFETY: name is either null or a pinned, terminated UTF-16 device name.
    // The local structures match MONITORINFOEXW and DEVMODEW on x64.
    unsafe {
        let device = if name.is_null() {
            let Some(found) = monitor_info(MonitorFromWindow(hwnd, 2)) else {
                return 0.0;
            };
            info = found;
            info.name.as_ptr()
        } else {
            name
        };
        if EnumDisplaySettingsW(device, u32::MAX, &mut mode) != 0 && (2..1000).contains(&mode.hz) {
            mode.hz as f64
        } else {
            0.0
        }
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_power_start(error: &mut u32) -> Handle {
    let text: Vec<u16> = "Xeno Capture is displaying live video.\0"
        .encode_utf16()
        .collect();
    let reason = Reason {
        version: 0,
        flags: 1,
        text: text.as_ptr(),
        reserved: [0; 2],
    };
    // SAFETY: the string outlives creation. Both requests are scoped to
    // this newly created handle, closed on every failed initialization.
    unsafe {
        let h = PowerCreateRequest(&reason);
        if h.is_null() || h as isize == -1 {
            *error = GetLastError();
            return null_mut();
        }
        if PowerSetRequest(h, 1) == 0 || PowerSetRequest(h, 0) == 0 {
            *error = GetLastError();
            CloseHandle(h);
            return null_mut();
        }
        h
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_power_clear(request: Handle) {
    // SAFETY: the caller passes a live request handle and closes it afterwards.
    unsafe {
        PowerClearRequest(request, 0);
        PowerClearRequest(request, 1);
    }
}
#[unsafe(no_mangle)]
extern "system" fn xeno_timer(error: &mut u32) -> Handle {
    // SAFETY: unnamed high-resolution timer with synchronization and modify rights.
    unsafe {
        let h = CreateWaitableTimerExW(null_mut(), null(), 2, 0x100002);
        if h.is_null() {
            *error = GetLastError()
        }
        h
    }
}
fn now(scale: f64) -> i64 {
    let mut ticks = 0;
    // SAFETY: QPC writes one signed 64-bit tick sample.
    unsafe {
        QueryPerformanceCounter(&mut ticks);
    }
    (ticks as f64 * scale) as i64
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_wait(
    signal: Handle,
    timer: Handle,
    deadline: i64,
    scale: f64,
    precise: i32,
) -> u32 {
    let remaining = deadline.saturating_sub(now(scale));
    if remaining <= 0 {
        return 0;
    }
    // Only the final release of an already-rendered phase gets a guard.
    // Never busy-wait on a delayed source, GPU fence, idle window or USB.
    let guard = if precise != 0 { 650 } else { 0 };
    let due = guard - remaining;
    if due < 0 {
        // SAFETY: the adapter borrows both live handles for the synchronous
        // wait and the stack array is not retained. No APC callback.
        unsafe {
            if SetWaitableTimer(timer, &due, 0, null_mut(), null_mut(), 0) == 0 {
                return GetLastError().max(1);
            }
            match WaitForMultipleObjects(2, [signal, timer].as_ptr(), 0, 20) {
                0 | 258 => return 0,
                1 => {}
                _ => return GetLastError().max(1),
            }
        }
    }
    if precise != 0 {
        let start = now(scale);
        let until = deadline.min(start.saturating_add(guard));
        while now(scale) < until {
            std::hint::spin_loop()
        }
    }
    0
}

#[cfg(test)]
mod placement_tests {
    use super::*;
    #[test]
    fn preserve_workspace_and_restore_without_activation() {
        let saved = Placement {
            flags: 1,
            show: 3,
            normal: [-1200, 19, -20, 950],
            ..Placement::default()
        };
        let minimized = saved.restored(true);
        assert_eq!((minimized.show, minimized.flags), (7, 3));
        assert_eq!(minimized.normal, saved.normal);
        assert_eq!(saved.restored(false).show, 3);
        assert_eq!(Placement { show: 1, ..saved }.restored(false).show, 4);
    }
}
