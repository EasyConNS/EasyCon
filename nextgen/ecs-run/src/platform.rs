//! Platform system hooks.
//!
//! `BEEP` triggers a system-level tone on Windows (Win32 `Beep`); every other
//! platform is silent. The FFI surface is confined to this module and gated by
//! `#[allow(unsafe_code)]` — the rest of the crate keeps `unsafe_code` denied.

/// Plays a system tone at `freq` Hz for `duration` ms (Windows only).
#[cfg(windows)]
pub fn system_beep(freq: u32, duration: u32) {
    win::beep(freq, duration);
}

/// No-op on non-Windows platforms (silent).
#[cfg(not(windows))]
pub fn system_beep(_freq: u32, _duration: u32) {}

#[cfg(windows)]
#[allow(unsafe_code)]
mod win {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn Beep(dwFreq: u32, dwDuration: u32) -> i32;
    }

    pub fn beep(freq: u32, duration: u32) {
        unsafe {
            Beep(freq, duration);
        }
    }
}
