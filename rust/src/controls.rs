//! Pure view state for the Windows options panel. Persisted IDs and the
//! control indices they map to have different meanings. Translate once
//! before applying a saved profile to avoid changing hidden selections.
use crate::policy::{HEIGHTS, bounded, xeno_index, xeno_multiplier};

#[repr(C)]
#[derive(Default, Clone, Copy)]
struct Choices {
    resolution: i32,
    bitrate: i32,
    hud: i32,
    regions: i32,
    upscaler: i32,
    generation: i32,
    quality: i32,
    flow: i32,
    duplicates: i32,
    first: i32,
    second: i32,
    tier: i32,
    level: i32,
    model: i32,
    profile: i32,
}
const _: () = assert!(size_of::<Choices>() == 60);

#[unsafe(no_mangle)]
extern "system" fn xeno_choices(saved: &Choices, capped: i32) -> Choices {
    let height = |value| HEIGHTS.iter().position(|&h| h == value).unwrap_or(0) as i32;
    Choices {
        resolution: saved.resolution.clamp(0, 3),
        bitrate: saved.bitrate.clamp(0, 3),
        hud: bounded(saved.hud, 6, 0),
        regions: bounded(saved.regions, 31, 0),
        upscaler: bounded(saved.upscaler, 5, 0),
        generation: xeno_index(saved.generation),
        quality: bounded(saved.quality, 6, 0),
        flow: match saved.flow {
            720 => 1,
            864 => 2,
            1080 => 3,
            _ => 0,
        },
        duplicates: bounded(saved.duplicates, 3, if capped != 0 { 2 } else { 1 }),
        first: height(saved.first),
        second: (height(saved.second) - 2).max(0),
        tier: bounded(saved.tier, 5, 1),
        level: if (1..=4).contains(&saved.level) {
            saved.level - 1
        } else {
            2
        },
        model: bounded(saved.model, 5, 0),
        profile: bounded(saved.profile, crate::motion::CONSOLE_30, 0),
    }
}

// Order and values match MotionControls in the view adapter.
const HUD: u32 = 1;
const AUTO_HUD: u32 = 2;
const REGIONS: u32 = 4;
const FLOW: u32 = 8;
const REPAIR: u32 = 16;
const REFINE: u32 = 32;
const DLSS: u32 = 64;
const MOTION: u32 = 128;
const WARP: u32 = 256;
const VFG_AUTO: i32 = 28;
const RECOVER_GAPS: i32 = 7;

#[unsafe(no_mangle)]
extern "system" fn xeno_controls(
    mode: i32,
    quality: i32,
    restore: i32,
    hud: i32,
    lite: i32,
    zero_motion: i32,
) -> u32 {
    let dlss = matches!(mode, 16..=19);
    let rife = matches!(mode, 14 | 15);
    let vfg = matches!(mode, 20..=VFG_AUTO);
    let multiplier = xeno_multiplier(mode);
    let generating = mode != 0 && mode != RECOVER_GAPS;
    let medium =
        matches!(quality, 0 | 2 | 6) || (quality == 4 && (multiplier > 2 || mode == VFG_AUTO));
    let mut flags = 0;
    if generating || restore != 0 {
        flags |= HUD
    }
    if generating {
        flags |= AUTO_HUD
    }
    if hud == 6 {
        flags |= REGIONS
    }
    if vfg && medium {
        flags |= FLOW
    }
    if dlss || vfg || rife {
        flags |= REPAIR
    }
    if !dlss || (lite != 0 && zero_motion == 0) {
        flags |= REFINE
    }
    if dlss {
        flags |= DLSS
    }
    if multiplier > 1 {
        flags |= WARP;
        if !dlss && !rife {
            flags |= MOTION
        }
    }
    flags
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn playback_profile_round_trip() {
        for (profile, expected) in [(-1, 0), (0, 0), (3, 3), (4, 4), (5, 0)] {
            let saved = Choices {
                profile,
                ..Choices::default()
            };
            assert_eq!(xeno_choices(&saved, 0).profile, expected);
        }
    }

    #[test]
    fn disabled_generation_and_standalone_prediction_hide_warp() {
        for id in 0..30 {
            let state = xeno_controls(id, 0, 0, 0, 0, 0);
            assert_eq!(state & WARP != 0, matches!(id,1..=3|8..=28));
        }
        assert_eq!(xeno_controls(0, 0, 1, 6, 0, 0), HUD | REGIONS | REFINE);
    }
    #[test]
    fn legacy_defaults_and_reserved_modes() {
        for id in 4..=7 {
            let saved = Choices {
                generation: id,
                duplicates: -1,
                flow: 864,
                first: 2160,
                second: 2880,
                ..Choices::default()
            };
            let rows = xeno_choices(&saved, 1);
            assert_eq!((rows.generation, rows.duplicates, rows.flow), (0, 2, 2));
            assert_eq!((rows.first, rows.second), (4, 3));
        }
    }
}
