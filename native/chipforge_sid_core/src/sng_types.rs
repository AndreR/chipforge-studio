use crate::gt2_tables::{NTSC_FPS, PAL_FPS};

/// Flat GT2 tracker cell (`4` bytes, align `1`).
/// Passed as a channel-major array of length `num_ch * total_rows` (`rows[ch * total_rows + row]`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct NativeTrackerPreviewRow {
    pub note: u8,
    pub inst: u8,
    pub cmd: u8,
    pub data: u8,
}

/// Compact GT2 instrument definition for chip-stateful playback (`16` bytes, align `2`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct NativeTrackerPreviewInst {
    pub ad: u8,
    pub sr: u8,
    pub gate_timer: u8,
    pub first_wave: u8,
    pub vib_delay: u8,
    pub is_per_note_filter: u8,
    pub _pad: u16,
    pub wt_ptr: u16,
    pub pt_ptr: u16,
    pub ft_ptr: u16,
    pub st_ptr: u16,
}

#[derive(Clone, Copy, Debug)]
pub struct RowSchedule {
    pub start_sample: usize,
    pub end_sample: usize,
    pub n_ticks: usize,
}

/// Safe 1-SID linear chip gain targeting <= -0.5 dBTP with zero clipping even on resonant 3-voice chords.
pub const BASE_1SID_SAFE_SCALE: f32 = 0.21;

/// Maximum summed stereo bus gain (L or R) across `n_sids` chips for the given `stereo_mode`.
#[inline]
pub fn max_bus_gain(n_sids: usize, stereo_mode: u8) -> f32 {
    let chips = n_sids.max(1);
    let (mut sum_l, mut sum_r) = (0.0_f32, 0.0_f32);
    for c in 0..chips {
        let (gl, gr) = vice_chip_gains(c * 3, stereo_mode);
        sum_l += gl;
        sum_r += gr;
    }
    sum_l.max(sum_r).max(1e-3)
}

/// Static, pumping-free per-chip scale giving identical peak headroom across 1/2/3-SID and stereo modes.
#[inline]
pub fn compute_chip_scale(n_sids: usize, stereo_mode: u8) -> f32 {
    BASE_1SID_SAFE_SCALE / max_bus_gain(n_sids, stereo_mode)
}

#[inline]
pub fn vice_chip_gains(voice_idx: usize, stereo_mode: u8) -> (f32, f32) {
    match stereo_mode {
        1 => match voice_idx / 3 {
            0 => (1.0, 0.0), // SID 1 ($D400): 100% Left, 0% Right (VICE c64sound.c)
            1 => (0.0, 1.0), // SID 2 ($D420): 0% Left, 100% Right (VICE c64sound.c)
            _ => (1.0, 1.0), // SID 3 ($D440): 100% Left, 100% Right (VICE c64sound.c)
        },
        2 => match voice_idx / 3 {
            0 => (0.85, 0.25), // SID 1: Headphone Left with gentle crossfeed
            1 => (0.25, 0.85), // SID 2: Headphone Right with gentle crossfeed
            _ => (0.80, 0.80), // SID 3: Headphone Center
        },
        _ => (1.0, 1.0),
    }
}

pub fn build_tracker_row_schedule(
    row_times: &[f64],
    total_rows: usize,
    sr: u32,
    multispeed: i32,
    is_ntsc: bool,
) -> (Vec<RowSchedule>, usize) {
    let ms = multispeed.clamp(0, 16);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let base_fps = if is_ntsc { NTSC_FPS } else { PAL_FPS };
    let eff_fps = base_fps * ms_scale;

    let mut row_schedule = Vec::with_capacity(total_rows);
    let mut prev_s = 0usize;
    for r in 0..total_rows {
        let t0 = if row_times[r].is_finite() {
            row_times[r].max(0.0)
        } else {
            0.0
        };
        let t1 = if row_times[r + 1].is_finite() {
            row_times[r + 1].max(t0)
        } else {
            t0
        };
        let s0 = if r == 0 {
            (t0 * sr as f64).round() as usize
        } else {
            prev_s
        };
        let s1 = ((t1 * sr as f64).round() as usize).max(s0);
        let n_ticks = ((t1 - t0) * eff_fps).round().max(1.0) as usize;
        prev_s = s1;
        row_schedule.push(RowSchedule {
            start_sample: s0,
            end_sample: s1,
            n_ticks,
        });
    }
    (row_schedule, prev_s.max(1))
}
