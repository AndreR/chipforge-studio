use crate::resid_fp::{
    chip_tables, ButterworthLp4, EnvelopeGeneratorFp, ExternalFilterFp, FilterFp,
    SidFpSingleVoice, WaveformGeneratorFp, PAL_CLOCK_HZ,
};
use crate::shared_opt::layer_vol_to_gain;

pub static RESID_WAVETABLES: &[u8] = include_bytes!("../assets/resid_wavetables.bin");

pub const PAL_SID_FREQ_SCALE: f64 = 985248.4 / 16777216.0;
pub const PAL_FPS: f64 = 985248.0 / 19656.0;

#[rustfmt::skip]
pub const GT2_FREQTBLLO: [u8; 128] = [
    0x17,0x27,0x39,0x4b,0x5f,0x74,0x8a,0xa1,0xba,0xd4,0xf0,0x0e,
    0x2d,0x4e,0x71,0x96,0xbe,0xe8,0x14,0x43,0x74,0xa9,0xe1,0x1c,
    0x5a,0x9c,0xe2,0x2d,0x7c,0xcf,0x28,0x85,0xe8,0x52,0xc1,0x37,
    0xb4,0x39,0xc5,0x5a,0xf7,0x9e,0x4f,0x0a,0xd1,0xa3,0x82,0x6e,
    0x68,0x71,0x8a,0xb3,0xee,0x3c,0x9e,0x15,0xa2,0x46,0x04,0xdc,
    0xd0,0xe2,0x14,0x67,0xdd,0x79,0x3c,0x29,0x44,0x8d,0x08,0xb8,
    0xa1,0xc5,0x28,0xcd,0xba,0xf1,0x78,0x53,0x87,0x1a,0x10,0x71,
    0x42,0x89,0x4f,0x9b,0x74,0xe2,0xf0,0xa6,0x0e,0x33,0x20,0xff,
    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
];

#[rustfmt::skip]
pub const GT2_FREQTBLHI: [u8; 128] = [
    0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x02,
    0x02,0x02,0x02,0x02,0x02,0x02,0x03,0x03,0x03,0x03,0x03,0x04,
    0x04,0x04,0x04,0x05,0x05,0x05,0x06,0x06,0x06,0x07,0x07,0x08,
    0x08,0x09,0x09,0x0a,0x0a,0x0b,0x0c,0x0d,0x0d,0x0e,0x0f,0x10,
    0x11,0x12,0x13,0x14,0x15,0x17,0x18,0x1a,0x1b,0x1d,0x1f,0x20,
    0x22,0x24,0x27,0x29,0x2b,0x2e,0x31,0x34,0x37,0x3a,0x3e,0x41,
    0x45,0x49,0x4e,0x52,0x57,0x5c,0x62,0x68,0x6e,0x75,0x7c,0x83,
    0x8b,0x93,0x9c,0xa5,0xaf,0xb9,0xc4,0xd0,0xdd,0xea,0xf8,0xff,
    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
];

pub const SID_RATE_PERIODS: [f64; 16] = [
    9.0, 32.0, 63.0, 95.0, 149.0, 220.0, 267.0, 313.0,
    392.0, 977.0, 1954.0, 3126.0, 3907.0, 11720.0, 19532.0, 31251.0,
];

pub const SID_ATT_MS_TBL: [f64; 16] = [
    2.0, 8.0, 16.0, 24.0, 38.0, 56.0, 68.0, 80.0,
    100.0, 250.0, 500.0, 800.0, 1000.0, 3000.0, 5000.0, 8000.0,
];

pub const ERB_BAND_EDGES: [f64; 25] = [
    30.0, 95.0, 150.0, 215.0, 290.0, 380.0,
    485.0, 610.0, 755.0, 925.0, 1125.0, 1360.0,
    1635.0, 1955.0, 2325.0, 2755.0, 3255.0, 3835.0,
    4510.0, 5295.0, 6205.0, 7260.0, 8490.0, 9920.0, 10800.0,
];

pub const RAW_ERB_EAR_WEIGHTS: [f32; 24] = [
    0.55, 0.65, 0.75, 0.85, 0.92, 0.98,
    1.04, 1.10, 1.18, 1.26, 1.34, 1.42,
    1.50, 1.56, 1.60, 1.62, 1.58, 1.48,
    1.34, 1.16, 0.98, 0.82, 0.68, 0.56,
];

pub const SHORT_BAND_EDGES: [f64; 10] = [
    80.0, 260.0, 520.0, 900.0, 1450.0, 2200.0, 3200.0, 4600.0, 6500.0, 9500.0,
];

pub const RAW_SHORT_BAND_WEIGHTS: [f32; 9] = [
    0.70, 0.85, 1.00, 1.15, 1.30, 1.45, 1.50, 1.35, 1.10,
];

pub const RESID_6581_FC: [f32; 27] = [
    0.0, 128.0, 256.0, 384.0, 512.0, 640.0, 768.0, 832.0, 896.0, 960.0, 992.0, 1008.0, 1016.0, 1023.0,
    1024.0, 1032.0, 1056.0, 1088.0, 1120.0, 1152.0, 1280.0, 1408.0, 1536.0, 1664.0, 1792.0, 1920.0, 2047.0,
];

pub const RESID_6581_HZ: [f32; 27] = [
    220.0, 230.0, 250.0, 300.0, 420.0, 780.0, 1600.0, 2300.0, 3200.0, 4300.0, 5000.0, 5400.0, 5700.0, 6000.0,
    4600.0, 4800.0, 5300.0, 6000.0, 6600.0, 7200.0, 9500.0, 12000.0, 14500.0, 16000.0, 17100.0, 17700.0, 18000.0,
];

pub const RESID_8580_FC: [f32; 25] = [
    0.0, 32.0, 64.0, 96.0, 128.0, 160.0, 192.0, 256.0, 320.0, 384.0, 512.0, 640.0, 768.0, 896.0,
    1024.0, 1152.0, 1280.0, 1408.0, 1536.0, 1664.0, 1792.0, 1920.0, 1984.0, 2040.0, 2047.0,
];

pub const RESID_8580_HZ: [f32; 25] = [
    30.0, 330.0, 672.0, 920.0, 1218.0, 1486.0, 1753.0, 2246.0, 2694.0, 3178.0, 4141.0, 5220.0, 6261.0, 7266.0,
    8157.0, 9158.0, 9948.0, 10805.0, 11544.0, 12131.0, 12748.0, 13396.0, 13480.0, 13620.0, 13650.0,
];

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct SidGenome {
    pub ad: u8,
    pub sr: u8,
    pub gatetimer: u8,
    pub firstwave: u8,
    pub role_ch: u8,
    pub has_vib: u8,
    pub vibdelay: u8,
    pub vib_cmp: u8,
    pub vib_shift: u8,
    pub wt_len: u8,
    pub wt_loop: i8,
    pub _pad0: u8,
    pub wt_wave: [u8; 16],
    pub wt_note: [u8; 16],
    pub pt_init: u16,
    pub pt_att_ticks: u8,
    pub pt_att_delta: i8,
    pub pt_lfo_ticks: u8,
    pub pt_lfo_speed: u8,
    pub _pad1: u16,
    pub ring_mod_ratio: f32,
    pub max_gate_sec: f32,
    pub dur_rows: i32,
    pub pt_len: u8,
    pub pt_loop: i8,
    pub _pad2: u16,
    pub pt_l: [u8; 16],
    pub pt_r: [u8; 16],
    pub mod_ratio_end: f32,
    pub mod_sweep_ticks: u8,
    pub _pad3: [u8; 3],
}

impl Default for SidGenome {
    fn default() -> Self {
        let mut wt_wave = [0u8; 16];
        let wt_note = [0u8; 16];
        wt_wave[0] = 0x41;

        Self {
            ad: 0x09,
            sr: 0x88,
            gatetimer: 0x02,
            firstwave: 0x09,
            role_ch: 0,
            has_vib: 0,
            vibdelay: 0,
            vib_cmp: 4,
            vib_shift: 4,
            wt_len: 1,
            wt_loop: -1,
            _pad0: 0,
            wt_wave,
            wt_note,
            pt_init: 0x0580,
            pt_att_ticks: 0,
            pt_att_delta: 0,
            pt_lfo_ticks: 32,
            pt_lfo_speed: 0,
            _pad1: 0,
            ring_mod_ratio: 1.498,
            max_gate_sec: -1.0,
            dur_rows: -1,
            pt_len: 0,
            pt_loop: -1,
            _pad2: 0,
            pt_l: [0u8; 16],
            pt_r: [0u8; 16],
            mod_ratio_end: 0.0,
            mod_sweep_ticks: 0,
            _pad3: [0u8; 3],
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct FilterSpec {
    pub filt_enabled: u8,
    pub filt_mode: u8,
    pub filt_cutoff: u8,
    pub filt_res: u8,
    pub filt_voice_mask: u8,
    pub filt_env_start: u8,
    pub filt_env_ticks: u8,
    pub filt_env_step: i8,
    pub filt_env_delta: i8,
    pub filt_lfo_ticks: u8,
    pub filt_lfo_speed: u8,
    pub filt_stage2_delay: u8,
    pub filt_stage2_mode: u8,
    pub filt_stage2_cutoff: u8,
    pub filt_stage2_res_mask: u8,
    pub ft_len: u8,
    pub ft_loop: i8,
    pub ft_l: [u8; 16],
    pub ft_r: [u8; 16],
}

impl Default for FilterSpec {
    fn default() -> Self {
        Self {
            filt_enabled: 0,
            filt_mode: 0x90,
            filt_cutoff: 0x48,
            filt_res: 2,
            filt_voice_mask: 0x03,
            filt_env_start: 0,
            filt_env_ticks: 0,
            filt_env_step: 0,
            filt_env_delta: 0,
            filt_lfo_ticks: 0,
            filt_lfo_speed: 0,
            filt_stage2_delay: 0,
            filt_stage2_mode: 0,
            filt_stage2_cutoff: 0,
            filt_stage2_res_mask: 0,
            ft_len: 0,
            ft_loop: -1,
            ft_l: [0u8; 16],
            ft_r: [0u8; 16],
        }
    }
}

#[inline]
pub fn gt2_note_to_freq_word(note_idx: i32) -> u16 {
    let idx = note_idx.clamp(0, 127) as usize;
    (GT2_FREQTBLLO[idx] as u16) | ((GT2_FREQTBLHI[idx] as u16) << 8)
}

#[inline]
pub fn midi_pitch_to_hz(midi_pitch: i32) -> f64 {
    let note_idx = (midi_pitch - 12).clamp(0, 95);
    (gt2_note_to_freq_word(note_idx) as f64 * PAL_SID_FREQ_SCALE).max(20.0)
}

#[inline]
pub fn is_nohr_lfsr_safe(ad: u8, sr: u8) -> bool {
    let a = (ad >> 4) & 0x0F;
    let d = ad & 0x0F;
    let r = sr & 0x0F;
    d <= r && r <= a
}

#[inline]
pub fn compute_physical_gatetimers(multispeed: i32) -> (u8, u8) {
    let ms = multispeed.max(0);
    let fps = PAL_FPS * if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let gt_hr = ((0.034 * fps).ceil() as i32).clamp(2, 0x3F) as u8;
    let gt_nohr = 0x80 | gt_hr.min(0x0F);
    (gt_hr, gt_nohr)
}

#[inline]
fn cutoff_hz_lut(is_6581: bool) -> &'static [f32; 256] {
    static LUT_8580: std::sync::OnceLock<[f32; 256]> = std::sync::OnceLock::new();
    static LUT_6581: std::sync::OnceLock<[f32; 256]> = std::sync::OnceLock::new();
    let lock = if is_6581 { &LUT_6581 } else { &LUT_8580 };
    lock.get_or_init(|| {
        std::array::from_fn(|i| {
            let fc11 = ((i as u16) * 8).min(2047);
            FilterFp::cutoff_hz_for_fc(fc11, is_6581) as f32
        })
    })
}

pub fn gt2_cutoff_byte_to_hz(cutoff_byte: f64, is_6581: bool) -> f64 {
    let c = cutoff_byte.clamp(0.0, 255.0);
    if (c - c.round()).abs() < 1e-9 {
        return cutoff_hz_lut(is_6581)[c.round() as usize] as f64;
    }
    let fc11 = (c * 8.0).round().clamp(0.0, 2047.0) as u16;
    FilterFp::cutoff_hz_for_fc(fc11, is_6581)
}

#[inline]
pub fn filter_keytrack_factor(filt_res: u8) -> f32 {
    match (filt_res >> 4) & 0x07 {
        1 => 0.25,
        2 => 0.50,
        3 => 0.75,
        4 => 1.00,
        _ => 0.0,
    }
}

#[inline]
pub fn apply_filter_keytrack(cutoff: u8, midi_pitch: i32, filt_res: u8, is_6581: bool) -> u8 {
    let kt = filter_keytrack_factor(filt_res);
    if kt == 0.0 || midi_pitch == 60 {
        return cutoff;
    }
    let lut = cutoff_hz_lut(is_6581);
    let base_hz = lut[cutoff as usize] as f64;
    let target_hz = base_hz * 2.0f64.powf(((midi_pitch - 60) as f64) * (kt as f64) / 12.0);
    let cut_floor: usize = if is_6581 { 0x34 } else { 0x04 };
    let mut best_c = cut_floor;
    let mut best_diff = f64::INFINITY;
    for c in cut_floor..=0xFF {
        let diff = ((lut[c] as f64) - target_hz).abs();
        if diff < best_diff {
            best_diff = diff;
            best_c = c;
        }
    }
    best_c as u8
}

pub fn genome_uses_pulse(g: &SidGenome) -> bool {
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let w = g.wt_wave[i];
        if (0x40..0xE0).contains(&w) && (w & 0x40) != 0 {
            return true;
        }
    }
    let fw = g.firstwave;
    (0x40..0xE0).contains(&fw) && (fw & 0x40) != 0
}

#[inline]
pub(crate) fn initial_pulse_width(genome: &SidGenome) -> i32 {
    let init_pw = if genome.pt_len > 0 && genome.pt_l[0] >= 0x80 && genome.pt_l[0] != 0xFF {
        (((genome.pt_l[0] & 0x0F) as i32) << 8) | (genome.pt_r[0] as i32)
    } else {
        (genome.pt_init & 0x0FFF) as i32
    };
    if init_pw == 0 { 0x0800 } else { init_pw }
}

#[inline]
pub(crate) fn genome_has_stbl(genome: &SidGenome, cur_vibdelay: u8) -> bool {
    let vib_cmp = genome.vib_cmp & 0x7F;
    genome.has_vib != 0 || (cur_vibdelay > 0 && vib_cmp > 0 && genome.vib_shift > 0)
}

#[inline]
pub(crate) fn genome_runs_pulse_exec(genome: &SidGenome, init_wt_wave: u8) -> bool {
    let wt_len = (genome.wt_len as usize).min(16);
    let wt_cmd_uses_pulse = (0..wt_len).any(|i| {
        let w = genome.wt_wave[i];
        let n = genome.wt_note[i];
        (w == 0xF7 && (0x40..0xE0).contains(&n) && (n & 0x40) != 0) || (w == 0xF9 && n > 0)
    });
    genome_uses_pulse(genome)
        || genome.pt_len > 0
        || ((0x40..0xE0).contains(&init_wt_wave) && (init_wt_wave & 0x40) != 0)
        || wt_cmd_uses_pulse
}

#[inline]
pub(crate) fn filter_is_active_for_voice_bit(sf: &FilterSpec, voice_bit: u8) -> bool {
    sf.filt_enabled != 0
        && ((sf.filt_voice_mask & voice_bit) != 0
            || (sf.ft_len > 0
                && (0..(sf.ft_len as usize).min(16)).any(|i| {
                    sf.ft_l[i] >= 0x80 && sf.ft_l[i] != 0xFF && (sf.ft_r[i] & voice_bit) != 0
                })))
}

#[inline]
pub(crate) fn normalize_fmode_for_single_voice(frame_fmode: &mut [u8], voice_bit: u8) {
    if voice_bit != 0x01 {
        for m in frame_fmode.iter_mut() {
            *m = (*m & 0xF0) | u8::from((*m & voice_bit) != 0);
        }
    }
}

pub(crate) fn genome_patch_flags(g: &SidGenome, f: Option<&FilterSpec>) -> u32 {
    let wt_len = (g.wt_len as usize).min(16);
    let mut has_porta = false;
    let mut has_pitch_wt = false;
    let mut has_ring_sync = g.firstwave < 0xFE && (g.firstwave & 0x06) != 0;
    let mut has_noise = g.firstwave < 0xFE && (g.firstwave & 0x80) != 0;

    for i in 0..wt_len {
        let w = g.wt_wave[i];
        let n = g.wt_note[i];
        if w >= 0xF0 {
            let cmd = w & 0x0F;
            if cmd == 0x01 || cmd == 0x02 {
                has_porta = true;
            } else if cmd == 0x07 && (n & 0x06) != 0 {
                has_ring_sync = true;
            }
        } else {
            if w > 0x0F && (w & 0x06) != 0 {
                has_ring_sync = true;
            }
            if w > 0x0F && (w & 0x80) != 0 {
                has_noise = true;
            }
            if n != 0x80 && n != 0 {
                has_pitch_wt = true;
            }
        }
    }

    let has_self_osc = f.map_or(false, |fl| {
        fl.filt_enabled != 0
            && ((fl.filt_res & 0x0F) >= 12
                || fl.ft_len > 0
                || (fl.filt_stage2_delay > 0 && ((fl.filt_stage2_res_mask >> 4) & 0x0F) >= 12))
    });

    let pitch_static = g.has_vib == 0
        && g.vibdelay == 0
        && !has_porta
        && !has_pitch_wt
        && !has_ring_sync
        && !has_noise
        && !has_self_osc;

    let tick_static = pitch_static
        && g.wt_len <= 1
        && g.pt_lfo_speed == 0
        && g.pt_len == 0
        && (g.pt_att_ticks == 0 || g.pt_att_delta == 0)
        && f.map_or(true, |fl| {
            fl.filt_enabled == 0
                || (fl.filt_lfo_speed == 0
                    && fl.ft_len == 0
                    && (fl.filt_env_ticks == 0
                        || (fl.filt_env_step == 0 && fl.filt_env_delta == 0))
                    && fl.filt_stage2_delay == 0)
        });

    let mut flags = 0u32;
    if pitch_static {
        flags |= 1;
    }
    if tick_static {
        flags |= 2;
    }
    flags
}

pub fn sanitize_pulsetable(g: &mut SidGenome) {
    let n = (g.wt_len as usize).min(16);
    let mut has_comb_pulse = false;
    for i in 0..n {
        let hi = g.wt_wave[i] & 0xF0;
        if hi == 0x50 || hi == 0x60 || hi == 0x70 {
            has_comb_pulse = true;
            break;
        }
    }
    let pw_init_lo: i32 = if has_comb_pulse { 0x0200 } else { 0x0018 };
    let pw_init_hi: i32 = if has_comb_pulse { 0x0760 } else { 0x08C0 };
    let att_pw_lo: i32 = if has_comb_pulse { 0x01C0 } else { 0x0018 };
    let att_pw_hi: i32 = if has_comb_pulse { 0x07A0 } else { 0x0A00 };
    let lfo_pw_hi: i32 = if has_comb_pulse { 0x07E0 } else { 0x0E40 };

    let pw = (g.pt_init as i32).clamp(pw_init_lo, pw_init_hi);
    let mut att_t = (g.pt_att_ticks as i32).clamp(0, 127);
    let mut att_d = (g.pt_att_delta as i32).clamp(-32, 32);
    let base_lfo_pw = if att_t > 0 && att_d != 0 {
        let end_pw = pw + att_t * att_d;
        if end_pw < att_pw_lo {
            att_d = ((att_pw_lo - pw) / att_t.max(1)).max(-32);
        } else if end_pw > att_pw_hi {
            att_d = ((att_pw_hi - pw) / att_t.max(1)).min(32);
        }
        pw + att_t * att_d
    } else {
        att_t = 0;
        att_d = 0;
        pw
    };

    let raw_lfo_s = g.pt_lfo_speed as i32;
    let (lfo_t, lfo_s) = if raw_lfo_s <= 0 {
        (0, 0)
    } else {
        let mut lt = (g.pt_lfo_ticks as i32).clamp(2, 127);
        let mut ls = raw_lfo_s.clamp(1, 28);
        while base_lfo_pw + lt * ls > lfo_pw_hi && ls > 1 {
            ls -= 1;
        }
        if base_lfo_pw + lt * ls > lfo_pw_hi {
            let max_t = (lfo_pw_hi - base_lfo_pw) / ls.max(1);
            if max_t >= 2 {
                lt = max_t;
            } else {
                lt = 0;
                ls = 0;
            }
        }
        (lt, ls)
    };
    g.pt_init = pw as u16;
    g.pt_att_ticks = att_t as u8;
    g.pt_att_delta = att_d as i8;
    g.pt_lfo_ticks = lfo_t as u8;
    g.pt_lfo_speed = lfo_s as u8;
}

/// Returns `true` iff `g` produces at least one explicit SID oscillator waveform
/// via `firstwave` (`0x10..0xDF`), a WT waveform row (`0x10..0xDF`), or WT command `0xF7` (`0x10..0xDF`).
#[inline]
pub fn genome_has_explicit_waveform(g: &SidGenome) -> bool {
    if (0x10..0xE0).contains(&g.firstwave) {
        return true;
    }
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let w = g.wt_wave[i];
        if (0x10..0xE0).contains(&w) {
            return true;
        }
        if w == 0xF7 && (0x10..0xE0).contains(&g.wt_note[i]) {
            return true;
        }
    }
    false
}

/// Ensures `g` contains at least one explicit waveform row (`0x10..0xDF`) so `NO_WF` genomes
/// (e.g. `[0xF5:5C]` without a waveform byte) can never survive search, mutation, or compact truncation.
pub fn enforce_explicit_waveform_invariant(g: &mut SidGenome, fallback_wave: u8) {
    if genome_has_explicit_waveform(g) {
        return;
    }
    let wf = if (0x10..0xE0).contains(&fallback_wave) {
        fallback_wave
    } else {
        0x41
    };
    let n = (g.wt_len as usize).min(16);
    if n == 0 {
        g.wt_wave[0] = wf;
        g.wt_note[0] = 0x00;
        g.wt_len = 1;
        g.wt_loop = -1;
    } else if n < 16 {
        g.wt_wave[n] = wf;
        g.wt_note[n] = 0x00;
        g.wt_len = (n + 1) as u8;
    } else {
        g.wt_wave[n - 1] = wf;
        g.wt_note[n - 1] = 0x00;
    }
}

pub fn enforce_nohr_noise_invariant(g: &mut SidGenome, multispeed: i32) {
    let gt = g.gatetimer;
    let n = (g.wt_len as usize).min(16);
    let a_nib = (g.ad >> 4) & 0x0F;
    let has_leading_noise = n > 0 && g.wt_wave[0] == 0x81;
    if (gt & 0x80) == 0 && a_nib >= 4 && !has_leading_noise {
        let (_, gt_nohr) = compute_physical_gatetimers(multispeed);
        g.gatetimer = gt_nohr;
        g.firstwave = 0xFF;
        return;
    }
    if (gt & 0x80) == 0 || !has_leading_noise {
        return;
    }
    if a_nib >= 3 && n >= 2 {
        let mut start = 1usize;
        while n - start >= 2 && (0x01..=0x0F).contains(&g.wt_wave[start]) {
            start += 1;
        }
        // Only strip leading 0x81 if an actual concrete oscillator waveform (0x10..0xDF) follows,
        // never when only silent (0xE0..0xEF) or WT command (0xF0..0xFF, e.g. 0xF5/0xF6) rows follow.
        let remaining_has_wf = (start..n).any(|idx| {
            let w = g.wt_wave[idx];
            (0x10..0xE0).contains(&w) || (w == 0xF7 && (0x10..0xE0).contains(&g.wt_note[idx]))
        });
        if start < n && (0x10..0xE0).contains(&g.wt_wave[start]) && remaining_has_wf {
            let new_len = n - start;
            for i in 0..new_len {
                g.wt_wave[i] = g.wt_wave[start + i];
                g.wt_note[i] = g.wt_note[start + i];
            }
            for i in new_len..16 {
                g.wt_wave[i] = 0;
                g.wt_note[i] = 0;
            }
            g.wt_len = new_len as u8;
            g.wt_loop = -1;
            return;
        }
    }
    let (gt_hr, _) = compute_physical_gatetimers(multispeed);
    g.gatetimer = gt_hr;
    g.firstwave = 0xFF;
}

/// Encodes `delay_frames` (`0..=49`) as a leading silent delay step (`0xE0`, plus up to 3 wait rows `0x00..=0x0F`)
/// at the start of `g`'s GT2 wavetable so the GT2/SidFont format remains 100% compatible.
pub fn with_silent_delay(g: &SidGenome, delay_frames: u8) -> SidGenome {
    let d = delay_frames.min(49);
    if d == 0 {
        return *g;
    }
    let mut out = *g;
    let orig_len = (out.wt_len as usize).min(16);
    // Avoid stacking duplicate leading silent delays if already present
    if orig_len > 0 && out.wt_wave[0] == 0xE0 {
        return out;
    }
    let mut delay_rows: Vec<u8> = Vec::with_capacity(4);
    delay_rows.push(0xE0); // 1 frame silent gate-off
    let mut rem = d - 1;
    while rem > 0 && delay_rows.len() < 4 {
        let chunk = rem.min(16);
        delay_rows.push(chunk - 1); // 0x00 waits 1 frame, 0x0F waits 16 frames
        rem -= chunk;
    }
    let prepend_len = delay_rows.len();
    let max_orig = 16usize - prepend_len;
    let keep_len = if orig_len == 0 { 1 } else { orig_len.min(max_orig) };
    let mut new_wave = [0u8; 16];
    let mut new_note = [0u8; 16];
    for (i, &w) in delay_rows.iter().enumerate() {
        new_wave[i] = w;
        new_note[i] = 0x80;
    }
    if orig_len == 0 {
        new_wave[prepend_len] = 0x41;
        new_note[prepend_len] = 0x00;
    } else {
        for i in 0..keep_len {
            new_wave[prepend_len + i] = out.wt_wave[i];
            new_note[prepend_len + i] = out.wt_note[i];
        }
    }
    out.wt_wave = new_wave;
    out.wt_note = new_note;
    out.wt_len = (prepend_len + keep_len) as u8;
    if out.wt_loop >= 0 {
        let shifted_loop = (out.wt_loop as usize) + prepend_len;
        out.wt_loop = if shifted_loop < (out.wt_len as usize) {
            shifted_loop as i8
        } else {
            -1
        };
    }
    out.firstwave = 0xFF;
    out
}

#[derive(Clone, Debug)]
pub struct VoiceFrameSequence {
    pub frame_ctrl: Vec<u8>,
    pub frame_freq: Vec<u16>,
    pub frame_pw: Vec<u16>,
    pub frame_ad: Vec<u8>,
    pub frame_sr: Vec<u8>,
    pub n_frames: usize,
    pub has_test_f0: bool,
}

#[inline]
fn apply_detune_freq(raw_freq: u16, detune_ratio: Option<f64>) -> u16 {
    match detune_ratio {
        Some(ratio) if raw_freq > 0 => {
            ((raw_freq as f64) * ratio).round().clamp(1.0, 65535.0) as u16
        }
        _ => raw_freq,
    }
}

pub struct FastGt2SidRenderer {
    pub sr: u32,
    pub is_6581: bool,
    pub multispeed: i32,
    pub ms_scale: f64,
    pub eff_fps: f64,
    pub samples_per_frame: usize,
}

impl FastGt2SidRenderer {
    pub fn new(sample_rate: u32, is_6581: bool, multispeed: i32) -> Self {
        let sr = sample_rate.max(8000);
        let ms = multispeed.clamp(0, 16);
        let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
        let eff_fps = PAL_FPS * ms_scale;
        let samples_per_frame = ((sr as f64 / eff_fps).round() as usize).max(16);

        // Warm up the static reSID-fp chip tables once
        let _ = chip_tables(is_6581);

        Self {
            sr,
            is_6581,
            multispeed: ms,
            ms_scale,
            eff_fps,
            samples_per_frame,
        }
    }

    pub fn build_temp_ptbl_static(genome: &SidGenome) -> (Vec<u8>, Vec<u8>) {
        if genome.pt_len > 0 {
            let len = (genome.pt_len as usize).min(16);
            let mut pt_l = genome.pt_l[..len].to_vec();
            let mut pt_r = genome.pt_r[..len].to_vec();
            let loop_target = if genome.pt_loop >= 0 && (genome.pt_loop as usize) < len {
                (genome.pt_loop as u8) + 1
            } else {
                0
            };
            pt_l.push(0xFF);
            pt_r.push(loop_target);
            return (pt_l, pt_r);
        }
        let mut pt_l = Vec::with_capacity(8);
        let mut pt_r = Vec::with_capacity(8);
        let pw_init = genome.pt_init & 0x0FFF;
        pt_l.push(0x80 | (((pw_init >> 8) & 0x0F) as u8));
        pt_r.push((pw_init & 0xFF) as u8);
        let mut loop_target: u8 = 2;
        if genome.pt_att_ticks > 0 && genome.pt_att_delta != 0 {
            pt_l.push(genome.pt_att_ticks.clamp(1, 127));
            pt_r.push((genome.pt_att_delta as i32 & 0xFF) as u8);
            loop_target = 3;
        }
        let lfo_s = genome.pt_lfo_speed.min(127);
        let lfo_t = genome.pt_lfo_ticks.min(127);
        if lfo_s > 0 && lfo_t >= 2 {
            pt_l.push(lfo_t);
            pt_r.push(lfo_s);
            pt_l.push(lfo_t);
            pt_r.push(((256 - lfo_s as i32) & 0xFF) as u8);
            pt_l.push(0xFF);
            pt_r.push(loop_target);
        } else {
            pt_l.push(0xFF);
            pt_r.push(0x00);
        }
        (pt_l, pt_r)
    }

    fn build_temp_ptbl(&self, genome: &SidGenome) -> (Vec<u8>, Vec<u8>) {
        Self::build_temp_ptbl_static(genome)
    }

    pub fn build_temp_ftbl_static(fs: &FilterSpec, is_6581: bool, midi_pitch: i32) -> (Vec<u8>, Vec<u8>) {
        if fs.filt_enabled == 0 {
            return (Vec::new(), Vec::new());
        }
        if fs.ft_len > 0 {
            let len = (fs.ft_len as usize).min(16);
            let mut ft_l = fs.ft_l[..len].to_vec();
            let mut ft_r = fs.ft_r[..len].to_vec();
            if filter_keytrack_factor(fs.filt_res) != 0.0 && midi_pitch != 60 {
                let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };
                for i in 0..len {
                    if ft_l[i] == 0x00 {
                        ft_r[i] = apply_filter_keytrack(
                            ft_r[i].clamp(cut_floor, 0xFF),
                            midi_pitch,
                            fs.filt_res,
                            is_6581,
                        )
                        .clamp(cut_floor, 0xFF);
                    }
                }
            }
            let loop_target = if fs.ft_loop >= 0 && (fs.ft_loop as usize) < len {
                (fs.ft_loop as u8) + 1
            } else {
                0
            };
            ft_l.push(0xFF);
            ft_r.push(loop_target);
            return (ft_l, ft_r);
        }
        let mut ft_l = Vec::with_capacity(8);
        let mut ft_r = Vec::with_capacity(8);
        let mut f_mode = fs.filt_mode & 0xF0;
        if (f_mode & 0x70) == 0 {
            f_mode = 0x90;
        } else {
            f_mode |= 0x80;
        }
        let f_res = fs.filt_res & 0x0F;
        let f_mask = fs.filt_voice_mask & 0x0F;
        let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };
        let f_cut = apply_filter_keytrack(
            fs.filt_cutoff.clamp(cut_floor, 0xFF),
            midi_pitch,
            fs.filt_res,
            is_6581,
        )
        .clamp(cut_floor, 0xFF);

        ft_l.push(f_mode);
        ft_r.push((f_res << 4) | f_mask);
        ft_l.push(0x00);
        ft_r.push(f_cut);

        if fs.filt_stage2_delay > 0 {
            let s1_bypass = (fs.filt_mode & 0x70) == 0;
            let s1_mode = if s1_bypass { 0x90 } else { f_mode };
            let s1_mask = if s1_bypass { 0x00 } else { f_mask };
            let s2_delay = fs.filt_stage2_delay.clamp(1, 32);
            let s2_bypass = (fs.filt_stage2_mode & 0x70) == 0;
            let s2_mode = if s2_bypass { 0x90 } else { 0x80 | (fs.filt_stage2_mode & 0x70) };
            let s2_res = (fs.filt_stage2_res_mask >> 4) & 0x0F;
            let s2_mask = if s2_bypass { 0x00 } else { f_mask };
            let s2_cut = apply_filter_keytrack(
                fs.filt_stage2_cutoff.clamp(cut_floor, 0xFF),
                midi_pitch,
                fs.filt_res,
                is_6581,
            )
            .clamp(cut_floor, 0xFF);
            return (
                vec![s1_mode, 0x00, s2_delay, s2_mode, 0x00, 0xFF],
                vec![(f_res << 4) | s1_mask, f_cut, 0x00, (s2_res << 4) | s2_mask, s2_cut, 0x00],
            );
        }

        if fs.ft_len == 0 && fs.filt_env_ticks > 0 && fs.filt_env_step != 0 {
            let env_start = apply_filter_keytrack(
                fs.filt_env_start.clamp(cut_floor, 0xFF),
                midi_pitch,
                fs.filt_res,
                is_6581,
            )
            .clamp(cut_floor, 0xFF);
            return (
                vec![
                    0x80 | (f_mode & 0x70),
                    0x00,
                    fs.filt_env_ticks.clamp(1, 127) & 0x7F,
                    0x00,
                    0xFF,
                ],
                vec![
                    ((f_res & 0x0F) << 4) | f_mask,
                    env_start,
                    fs.filt_env_step as u8,
                    f_cut,
                    0x00,
                ],
            );
        }
        if fs.filt_env_ticks > 0 && fs.filt_env_delta != 0 {
            ft_l.push(fs.filt_env_ticks.clamp(1, 127));
            ft_r.push(fs.filt_env_delta as u8);
        }
        if fs.filt_lfo_ticks > 0 && fs.filt_lfo_speed > 0 {
            let loop_target = (ft_l.len() + 1) as u8;
            let t_clamped = fs.filt_lfo_ticks.clamp(4, 127);
            let s_clamped = fs.filt_lfo_speed.clamp(1, 8);
            ft_l.push(t_clamped);
            ft_r.push(s_clamped);
            ft_l.push(t_clamped);
            ft_r.push(((256 - s_clamped as i32) & 0xFF) as u8);
            ft_l.push(0xFF);
            ft_r.push(loop_target);
        } else {
            ft_l.push(0xFF);
            ft_r.push(0x00);
        }
        (ft_l, ft_r)
    }

    fn build_temp_ftbl(&self, fs: &FilterSpec, midi_pitch: i32) -> (Vec<u8>, Vec<u8>) {
        Self::build_temp_ftbl_static(fs, self.is_6581, midi_pitch)
    }

    pub(crate) fn compute_filter_frames_raw(
        &self,
        fs: Option<&FilterSpec>,
        n_frames: usize,
        midi_pitch: i32,
    ) -> (Vec<u8>, Vec<u8>, Vec<u8>) {
        let fs = match fs {
            Some(f) if f.filt_enabled != 0 => f,
            _ => {
                return (
                    vec![0xFF; n_frames],
                    vec![0; n_frames],
                    vec![0x90; n_frames],
                );
            }
        };

        let f_res = fs.filt_res & 0x0F;
        let f_mask = fs.filt_voice_mask & 0x0F;
        let mut f_mode = fs.filt_mode & 0xF0;
        if (f_mode & 0x70) == 0 {
            f_mode = 0x90;
        } else {
            f_mode |= 0x80;
        }
        f_mode |= f_mask;
        let cut_floor: u8 = if self.is_6581 { 0x34 } else { 0x04 };
        let f_cut = apply_filter_keytrack(
            fs.filt_cutoff.clamp(cut_floor, 0xFF),
            midi_pitch,
            fs.filt_res,
            self.is_6581,
        )
        .clamp(cut_floor, 0xFF);

        if fs.ft_len == 0 && fs.filt_stage2_delay > 0 {
            let s1_bypass = (fs.filt_mode & 0x70) == 0;
            let s1_fmode = if s1_bypass { 0x00 } else { f_mode };
            let s2_bypass = (fs.filt_stage2_mode & 0x70) == 0;
            let s2_fmode = if s2_bypass { 0x00 } else { 0x80 | (fs.filt_stage2_mode & 0x70) | f_mask };
            let s2_res = (fs.filt_stage2_res_mask >> 4) & 0x0F;
            let s2_cut = apply_filter_keytrack(
                fs.filt_stage2_cutoff.clamp(cut_floor, 0xFF),
                midi_pitch,
                fs.filt_res,
                self.is_6581,
            )
            .clamp(cut_floor, 0xFF);
            let delay_f = (fs.filt_stage2_delay as usize).clamp(1, 32).min(n_frames);
            let mut frame_cut = vec![f_cut; n_frames];
            let mut frame_res = vec![f_res; n_frames];
            let mut frame_fmode = vec![s1_fmode; n_frames];
            for f in delay_f..n_frames {
                frame_cut[f] = s2_cut;
                frame_res[f] = s2_res;
                frame_fmode[f] = s2_fmode;
            }
            return (frame_cut, frame_res, frame_fmode);
        }

        if fs.ft_len == 0 && fs.filt_env_ticks > 0 && fs.filt_env_step != 0 {
            let env_start = apply_filter_keytrack(
                fs.filt_env_start.clamp(cut_floor, 0xFF),
                midi_pitch,
                fs.filt_res,
                self.is_6581,
            )
            .clamp(cut_floor, 0xFF) as i32;
            let env_step = fs.filt_env_step as i32;
            let sweep_n = (fs.filt_env_ticks as usize).clamp(1, 127).min(n_frames);
            let mut frame_cut = vec![f_cut; n_frames];
            for f in 0..sweep_n {
                frame_cut[f] = (env_start + (f as i32) * env_step).clamp(0, 255) as u8;
            }
            return (frame_cut, vec![f_res; n_frames], vec![f_mode; n_frames]);
        }

        if fs.ft_len == 0
            && (fs.filt_env_ticks == 0 || fs.filt_env_delta == 0)
            && (fs.filt_lfo_ticks == 0 || fs.filt_lfo_speed == 0)
        {
            return (vec![f_cut; n_frames], vec![f_res; n_frames], vec![f_mode; n_frames]);
        }

        let (ft_l, ft_r) = self.build_temp_ftbl(fs, midi_pitch);
        let mut c_ft_ptr: usize = if !ft_l.is_empty() { 1 } else { 0 };
        let mut c_filttime: u8 = 0;
        let mut c_filt_cutoff: u8 = f_cut;
        let mut c_filt_res: u8 = f_res;
        let mut c_filt_mode: u8 = f_mode;

        let mut frame_cut = Vec::with_capacity(n_frames);
        let mut frame_res = Vec::with_capacity(n_frames);
        let mut frame_fmode = Vec::with_capacity(n_frames);

        for _ in 0..n_frames {
            if c_ft_ptr >= 1 && c_ft_ptr <= ft_l.len() {
                if ft_l[c_ft_ptr - 1] == 0xFF {
                    c_ft_ptr = ft_r[c_ft_ptr - 1] as usize;
                }
                if c_ft_ptr >= 1 && c_ft_ptr <= ft_l.len() {
                    if c_filttime == 0 {
                        let b_l = ft_l[c_ft_ptr - 1];
                        if b_l >= 0x80 && b_l != 0xFF {
                            c_filt_mode = (b_l & 0xF0) | (ft_r[c_ft_ptr - 1] & 0x0F);
                            c_filt_res = (ft_r[c_ft_ptr - 1] >> 4) & 0x0F;
                            c_ft_ptr += 1;
                            if c_ft_ptr <= ft_l.len() && ft_l[c_ft_ptr - 1] == 0x00 {
                                c_filt_cutoff = ft_r[c_ft_ptr - 1];
                                c_ft_ptr += 1;
                            }
                        } else if b_l == 0x00 {
                            c_filt_cutoff = ft_r[c_ft_ptr - 1];
                            c_ft_ptr += 1;
                        } else if b_l < 0x80 {
                            c_filttime = b_l;
                        }
                    }
                    if c_filttime > 0 && c_ft_ptr >= 1 && c_ft_ptr <= ft_l.len() {
                        c_filt_cutoff = c_filt_cutoff.wrapping_add(ft_r[c_ft_ptr - 1]);
                        c_filttime -= 1;
                        if c_filttime == 0 {
                            c_ft_ptr += 1;
                        }
                    }
                }
            }
            frame_cut.push(c_filt_cutoff);
            frame_res.push(c_filt_res);
            frame_fmode.push(c_filt_mode);
        }
        (frame_cut, frame_res, frame_fmode)
    }

    /// Apply exact reSID-fp `FilterFp` + `ExternalFilterFp` at half SID clock rate (492.6 kHz)
    /// to a normalized single-voice dry buffer. When `aa_decimation` is true, `dry_out` is
    /// expected at `4 * self.sr` and Stage 2 applies a 4th-order Butterworth LP before 4x decimation.
    fn apply_resid_fp_filter(
        &self,
        dry_out: &[f32],
        voice_is_filtered: bool,
        voice_bit: u8,
        frame_cut: &[u8],
        frame_res: &[u8],
        frame_fmode: &[u8],
        aa_decimation: bool,
    ) -> Vec<f32> {
        let n = dry_out.len();
        if n == 0 {
            return Vec::new();
        }
        let os = if aa_decimation { 4usize } else { 1usize };
        let n_out = if aa_decimation { n / 4 } else { n };
        let mut out = vec![0.0f32; n_out];
        let mut aa_lp = if aa_decimation {
            Some(ButterworthLp4::for_decimation_4x(self.sr))
        } else {
            None
        };

        // Fast-path for MOS 8580 unfiltered voices: FilterFp is exact unity gain (1.0) with
        // voice_dc = 0.0, so bypass FilterFp::clock entirely and run only the 4-FLOP
        // ExternalFilterFp 1-pole LP/HP directly in normalized float scale (bit-exact to GPU).
        if !voice_is_filtered && !self.is_6581 {
            let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
            let mut extfilt = ExternalFilterFp::new(fclk);
            let filter_cycles_per_sample = (PAL_CLOCK_HZ * 0.5) / (self.sr as f64 * os as f64);
            let mut cyc_acc = 0.0f64;
            for i in 0..n {
                cyc_acc += filter_cycles_per_sample;
                let n_cyc = (cyc_acc as u32).max(1);
                cyc_acc -= n_cyc as f64;
                let x0 = dry_out[i];
                let x1 = if i + 1 < n { dry_out[i + 1] } else { x0 };
                let inv_nc = 1.0f32 / (n_cyc as f32);
                let mut sum = 0.0f32;
                let step = (x1 - x0) * inv_nc;
                let mut v = x0;
                for _ in 0..n_cyc {
                    extfilt.clock(v);
                    sum += extfilt.output();
                    v += step;
                }
                let sample = sum * inv_nc;
                if let Some(ref mut lp) = aa_lp {
                    let y = lp.process(sample);
                    if (i & 3) == 3 {
                        let out_idx = i >> 2;
                        if out_idx < out.len() {
                            out[out_idx] = y;
                        }
                    }
                } else {
                    out[i] = sample;
                }
            }
            return out;
        }

        let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
        let mut filter = FilterFp::new(self.is_6581, fclk);
        let mut extfilt = ExternalFilterFp::new(fclk);
        let voice_dc = chip_tables(self.is_6581).voice_dc;
        const FULL_SCALE: f32 = 2047.0 * 255.0;
        const INV_SCALE: f32 = 1.0 / FULL_SCALE;

        let spf = self.samples_per_frame.max(1) * os;
        let filter_cycles_per_sample = (PAL_CLOCK_HZ * 0.5) / (self.sr as f64 * os as f64);
        let mut cyc_acc = 0.0f64;

        let mut prev_f = usize::MAX;
        let n_frames = frame_cut.len().max(1);

        if !voice_is_filtered {
            filter.write_res_filt(0x00);
            filter.write_mode_vol(0x0F);
            let dc_out = filter.settle_dc(voice_dc);
            extfilt.reset_with_dc(dc_out);
        } else {
            let vmask0 = if (frame_fmode[0] & 0x80) != 0 && (frame_fmode[0] & voice_bit) != 0 {
                0x01
            } else {
                0x00
            };
            filter.write_fc_lo(0x00);
            filter.write_fc_hi(frame_cut[0]);
            filter.write_res_filt((frame_res[0] << 4) | vmask0);
            filter.write_mode_vol((frame_fmode[0] & 0x70) | 0x0F);
            let dc_out = filter.settle_dc(voice_dc);
            extfilt.reset_with_dc(dc_out);
            prev_f = 0;
        }

        for i in 0..n {
            if voice_is_filtered {
                let f = (i / spf).min(n_frames - 1);
                if f != prev_f {
                    prev_f = f;
                    let vmask = if (frame_fmode[f] & 0x80) != 0 && (frame_fmode[f] & voice_bit) != 0 {
                        0x01
                    } else {
                        0x00
                    };
                    filter.write_fc_lo(0x00);
                    filter.write_fc_hi(frame_cut[f]);
                    filter.write_res_filt((frame_res[f] << 4) | vmask);
                    filter.write_mode_vol((frame_fmode[f] & 0x70) | 0x0F);
                }
            }

            cyc_acc += filter_cycles_per_sample;
            let n_cyc = (cyc_acc as u32).max(1);
            cyc_acc -= n_cyc as f64;

            let x0 = dry_out[i] * FULL_SCALE + voice_dc;
            let x1 = if i + 1 < n {
                dry_out[i + 1] * FULL_SCALE + voice_dc
            } else {
                x0
            };
            let inv_nc = 1.0 / (n_cyc as f32);
            let mut sum = 0.0f32;
            for c in 0..n_cyc {
                let t = (c as f32) * inv_nc;
                let v = x0 + (x1 - x0) * t;
                let fout = filter.clock(v, 0.0, 0.0, 0.0);
                extfilt.clock(fout);
                sum += extfilt.output();
            }
            let sample = (sum * inv_nc) * INV_SCALE;
            if let Some(ref mut lp) = aa_lp {
                let y = lp.process(sample);
                if (i & 3) == 3 {
                    let out_idx = i >> 2;
                    if out_idx < out.len() {
                        out[out_idx] = y;
                    }
                }
            } else {
                out[i] = sample;
            }
        }
        out
    }

    /// True MOS 8580 / 6581 single-SID 2/3-voice shared-filter mix:
    /// Sums all voices whose `$D417` bit (`voice_filt_mask` bits 0..2) is set BEFORE the single
    /// nonlinear `FilterFp` stage, while DRY voices (bit = 0) bypass directly into the SID mixer.
    pub fn apply_shared_single_sid_filter_ex(
        &self,
        dry_voices: &[(&[f32], f32)],
        n_frames: usize,
        shared_filter: Option<&FilterSpec>,
        voice_filt_mask: u8,
        aa_decimation: bool,
        midi_pitch: i32,
    ) -> Vec<f32> {
        let k = dry_voices.len().min(3);
        if k == 0 {
            return Vec::new();
        }
        let n = dry_voices[..k].iter().map(|(b, _)| b.len()).min().unwrap_or(0);
        if n == 0 {
            return Vec::new();
        }
        let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
        let mut filter = FilterFp::new(self.is_6581, fclk);
        let mut extfilt = ExternalFilterFp::new(fclk);
        let voice_dc = chip_tables(self.is_6581).voice_dc;
        const FULL_SCALE: f32 = 2047.0 * 255.0;
        const INV_SCALE: f32 = 1.0 / FULL_SCALE;

        let gain_sum: f32 = dry_voices[..k].iter().map(|(_, g)| *g).sum::<f32>().max(1e-6);
        let inv_gain_sum = 1.0 / gain_sum;
        let gains: [f32; 3] = [
            if k > 0 { dry_voices[0].1 * inv_gain_sum * FULL_SCALE } else { 0.0 },
            if k > 1 { dry_voices[1].1 * inv_gain_sum * FULL_SCALE } else { 0.0 },
            if k > 2 { dry_voices[2].1 * inv_gain_sum * FULL_SCALE } else { 0.0 },
        ];
        let v_mask_active = voice_filt_mask & ((1u8 << k) - 1);
        let has_filter = shared_filter.map_or(false, |f| f.filt_enabled != 0) && v_mask_active != 0;

        let (frame_cut, frame_res, frame_fmode) = if has_filter {
            self.compute_filter_frames_raw(shared_filter, n_frames.max(1), midi_pitch)
        } else {
            (vec![0u8; 1], vec![0u8; 1], vec![0x00u8; 1])
        };

        let os = if aa_decimation { 4usize } else { 1usize };
        let spf = self.samples_per_frame.max(1) * os;
        let filter_cycles_per_sample = (PAL_CLOCK_HZ * 0.5) / (self.sr as f64 * os as f64);
        let mut cyc_acc = 0.0f64;
        let n_out = if aa_decimation { n / 4 } else { n };
        let mut out = vec![0.0f32; n_out];
        let mut aa_lp = if aa_decimation {
            Some(ButterworthLp4::for_decimation_4x(self.sr))
        } else {
            None
        };

        let mut prev_f = usize::MAX;
        let n_fr = frame_cut.len().max(1);

        if !has_filter {
            filter.write_res_filt(0x00);
            filter.write_mode_vol(0x0F);
            let dc_out = filter.settle_dc(voice_dc);
            extfilt.reset_with_dc(dc_out);
        } else {
            let vmask0 = if (frame_fmode[0] & 0x80) != 0 { v_mask_active } else { 0x00 };
            filter.write_fc_lo(0x00);
            filter.write_fc_hi(frame_cut[0]);
            filter.write_res_filt((frame_res[0] << 4) | vmask0);
            filter.write_mode_vol((frame_fmode[0] & 0x70) | 0x0F);
            let dc_out = filter.settle_dc(voice_dc);
            extfilt.reset_with_dc(dc_out);
            prev_f = 0;
        }

        let b0 = dry_voices[0].0;
        let b1 = if k > 1 { dry_voices[1].0 } else { b0 };
        let b2 = if k > 2 { dry_voices[2].0 } else { b0 };

        for i in 0..n {
            if has_filter {
                let f = (i / spf).min(n_fr - 1);
                if f != prev_f {
                    prev_f = f;
                    let vmask = if (frame_fmode[f] & 0x80) != 0 { v_mask_active } else { 0x00 };
                    filter.write_fc_lo(0x00);
                    filter.write_fc_hi(frame_cut[f]);
                    filter.write_res_filt((frame_res[f] << 4) | vmask);
                    filter.write_mode_vol((frame_fmode[f] & 0x70) | 0x0F);
                }
            }

            cyc_acc += filter_cycles_per_sample;
            let n_cyc = (cyc_acc as u32).max(1);
            cyc_acc -= n_cyc as f64;

            let i1 = if i + 1 < n { i + 1 } else { i };
            let x0_0 = b0[i] * gains[0] + voice_dc;
            let x1_0 = b0[i1] * gains[0] + voice_dc;
            let x0_1 = if k > 1 { b1[i] * gains[1] } else { 0.0 };
            let x1_1 = if k > 1 { b1[i1] * gains[1] } else { 0.0 };
            let x0_2 = if k > 2 { b2[i] * gains[2] } else { 0.0 };
            let x1_2 = if k > 2 { b2[i1] * gains[2] } else { 0.0 };

            let inv_nc = 1.0 / (n_cyc as f32);
            let mut sum = 0.0f32;
            for c in 0..n_cyc {
                let t = (c as f32) * inv_nc;
                let v1 = x0_0 + (x1_0 - x0_0) * t;
                let v2 = x0_1 + (x1_1 - x0_1) * t;
                let v3 = x0_2 + (x1_2 - x0_2) * t;
                let fout = filter.clock(v1, v2, v3, 0.0);
                extfilt.clock(fout);
                sum += extfilt.output();
            }
            let sample = (sum * inv_nc) * INV_SCALE;
            if let Some(ref mut lp) = aa_lp {
                let y = lp.process(sample);
                if (i & 3) == 3 {
                    let out_idx = i >> 2;
                    if out_idx < out.len() {
                        out[out_idx] = y;
                    }
                }
            } else {
                out[i] = sample;
            }
        }
        out
    }

    /// Cycle-accurate reSID-fp dry synthesis from per-frame GT2 SID registers.
    fn synthesize_resid_fp_dry_from_frames(
        &self,
        frame_ctrl: &[u8],
        frame_freq: &[u16],
        frame_pw: &[u16],
        frame_ad: &[u8],
        frame_sr: &[u8],
        n_samples: usize,
        spf: usize,
        voices_mode: i32,
        ring_mod_ratio: f64,
        aa_decimation: bool,
    ) -> (Vec<f32>, f32) {
        let rm_ratio_start = if ring_mod_ratio > 0.01 { ring_mod_ratio } else { 1.0 };
        Self::synthesize_resid_fp_dry_from_frames_ex_inner(
            self.is_6581,
            self.sr,
            frame_ctrl,
            frame_freq,
            frame_pw,
            frame_ad,
            frame_sr,
            n_samples,
            spf,
            voices_mode,
            rm_ratio_start,
            0.0,
            0,
            aa_decimation,
        )
    }

    #[allow(clippy::too_many_arguments)]
    fn synthesize_resid_fp_dry_from_frames_ex_inner(
        is_6581: bool,
        sr_hz: u32,
        frame_ctrl: &[u8],
        frame_freq: &[u16],
        frame_pw: &[u16],
        frame_ad: &[u8],
        frame_sr: &[u8],
        n_samples: usize,
        spf: usize,
        voices_mode: i32,
        rm_ratio_start: f64,
        mod_ratio_end: f64,
        mod_sweep_ticks: u8,
        aa_decimation: bool,
    ) -> (Vec<f32>, f32) {
        let synth_sr = if aa_decimation { sr_hz * 4 } else { sr_hz };
        let mut sid = SidFpSingleVoice::new(is_6581, synth_sr);
        let need_mod = frame_ctrl.iter().any(|&c| (c & 0x06) != 0);
        let has_mod_sweep = mod_sweep_ticks > 0 && mod_ratio_end > 0.01;

        let mut sid2 = if voices_mode >= 2 {
            Some(SidFpSingleVoice::new(is_6581, synth_sr))
        } else {
            None
        };
        let mut sid3 = if voices_mode >= 3 {
            Some(SidFpSingleVoice::new(is_6581, synth_sr))
        } else {
            None
        };

        let mut dry_out = vec![0.0f32; n_samples];
        let mut env_peak = 0.0f32;
        let mut idx = 0usize;

        for (f, &ctrl) in frame_ctrl.iter().enumerate() {
            let freq = frame_freq[f];
            let pw = frame_pw[f] & 0x0FFE; // GT2 masks PW_LO bit 0 (gplay.c:945)
            let ad = frame_ad[f];
            let sr = frame_sr[f];
            let rm_ratio = if has_mod_sweep {
                let t = ((f as f64) / (mod_sweep_ticks as f64)).clamp(0.0, 1.0);
                rm_ratio_start + (mod_ratio_end - rm_ratio_start) * t
            } else {
                rm_ratio_start
            };

            sid.env.write_attack_decay(ad);
            sid.env.write_sustain_release(sr);
            sid.wave.write_pw(pw);
            let has_sync = (ctrl & 0x02) != 0;
            if has_sync {
                // Hard-Sync (0x13/0x53 and combined Sync+Ringmod 0x17/0x57) resets Voice 1's phase
                // at mod_wave's overflow rate: mod_wave sets the audible fundamental pitch while
                // carrier wave shapes upper bell/metallic formants.
                let carrier_freq = ((freq as f64) * rm_ratio).round().clamp(1.0, 65535.0) as u16;
                sid.wave.write_freq(carrier_freq);
                sid.mod_wave.write_freq(freq);
            } else {
                sid.wave.write_freq(freq);
                if need_mod {
                    let mod_freq = ((freq as f64) * rm_ratio).round().clamp(1.0, 65535.0) as u16;
                    sid.mod_wave.write_freq(mod_freq);
                }
            }
            sid.write_control(ctrl);

            if let Some(ref mut s2) = sid2 {
                s2.env.write_attack_decay(ad);
                s2.env.write_sustain_release(sr);
                s2.wave.write_freq(((freq as f64) * 1.0028).round().clamp(1.0, 65535.0) as u16);
                s2.wave.write_pw((4096u16.saturating_sub(pw)).clamp(0x180, 0xE80));
                s2.write_control((ctrl & 0x0F) | 0x40);
            }
            if let Some(ref mut s3) = sid3 {
                s3.env.write_attack_decay(ad);
                s3.env.write_sustain_release(sr);
                s3.wave.write_freq(((freq as f64) * 0.9975).round().clamp(1.0, 65535.0) as u16);
                s3.wave.write_pw(pw);
                s3.write_control((ctrl & 0x0F) | 0x10);
            }

            let n_end = (idx + spf).min(n_samples);
            for sample_idx in idx..n_end {
                let (mut s, ep) = sid.render_sample_dry(need_mod);
                if ep > env_peak {
                    env_peak = ep;
                }
                if let Some(ref mut s2) = sid2 {
                    let (v2, _) = s2.render_sample_dry(false);
                    if let Some(ref mut s3) = sid3 {
                        let (v3, _) = s3.render_sample_dry(false);
                        s = 0.60 * s + 0.25 * v2 + 0.15 * v3;
                    } else {
                        s = 0.70 * s + 0.30 * v2;
                    }
                }
                dry_out[sample_idx] = s;
            }
            idx = n_end;
        }
        (dry_out, env_peak)
    }

    pub fn synthesize_prefilter_dry(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            false,
        )
    }

    pub fn synthesize_prefilter_dry_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        aa_decimation: bool,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_detuned_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            0.0,
            aa_decimation,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_prefilter_dry_detuned_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        detune_cents: f32,
        aa_decimation: bool,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_with_len_detuned_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            detune_cents,
            aa_decimation,
            None,
        )
    }

    pub fn synthesize_prefilter_dry_with_len_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_with_len_detuned_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            0.0,
            aa_decimation,
            min_total_sec,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn build_voice_frames(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        min_total_sec: Option<f64>,
        detune_cents: f32,
    ) -> VoiceFrameSequence {
        self.build_voice_frames_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            min_total_sec,
            None,
            detune_cents,
        )
    }

    #[inline]
    fn scale_sustain_nibble(base_s_idx: i32, velocity_dyn: f64) -> i32 {
        let min_s_floor = if base_s_idx >= 2 { 1 } else { 0 };
        ((base_s_idx as f64 * velocity_dyn + 0.5).floor() as i32)
            .min(base_s_idx)
            .max(min_s_floor)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn build_voice_frames_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        min_total_sec: Option<f64>,
        exact_total_sec: Option<f64>,
        detune_cents: f32,
    ) -> VoiceFrameSequence {
        let mut total_sec = if let Some(exact) = exact_total_sec {
            exact.clamp(gate_sec + 0.12, gate_sec + 0.45)
        } else {
            gate_sec + 0.45
        };
        if let Some(m) = min_total_sec {
            if m > total_sec {
                total_sec = m;
            }
        }
        let n_frames = ((total_sec * self.eff_fps).round() as usize).max(6);
        let raw_gt = genome.gatetimer;
        let no_gateoff = (raw_gt & 0x40) != 0;
        let gt_val = (raw_gt & 0x3F) as usize;
        let firstwave = genome.firstwave;
        let has_test_f0 = firstwave < 0xFE && (firstwave & 0x08) != 0;
        let raw_gate_frames = ((gate_sec * self.eff_fps).round() as usize).max(3);
        let eff_gate_frames = if no_gateoff {
            raw_gate_frames
        } else {
            raw_gate_frames.saturating_sub(gt_val).max(2)
        };
        let gate_frames = eff_gate_frames + if trim_test_f0 && has_test_f0 { 1 } else { 0 };

        let detune_ratio = if detune_cents.is_finite() && detune_cents.abs() > 1e-6 {
            Some(2.0f64.powf(detune_cents as f64 / 1200.0))
        } else {
            None
        };

        let wt_len = (genome.wt_len as usize).min(16);
        let wt_loop: Option<usize> = if genome.wt_loop >= 0 && (genome.wt_loop as usize) < wt_len {
            Some(genome.wt_loop as usize)
        } else {
            None
        };

        let c_note = (midi_pitch - 12).clamp(0, 95);
        let mut c_lastnote = c_note;
        let mut c_freq: i32 = gt2_note_to_freq_word(c_note) as i32;
        let mut c_pulse: i32 = initial_pulse_width(genome);
        let mut c_pulsetime: u8 = 0;
        let mut c_pt_ptr: usize = 1;
        let mut c_wt_ptr: usize = 1;
        let mut c_wavetime: u8 = 0;

        let mut c_vibdelay = genome.vibdelay;
        // GT2 StL sets bit 7 ($80) as calculated-vibrato flag; hardware strips it via & 0x7F (gplay.c:788).
        let vib_cmp = genome.vib_cmp & 0x7F;
        let vib_shift = genome.vib_shift.clamp(2, 7);
        let c_has_stbl = genome_has_stbl(genome, c_vibdelay);
        let mut c_vibtime: u8 = 0;
        let mut c_porta_speed: i32 = 0;

        // GT2 hardware cold-start parity (gplay.c:195: cptr->wave = 0): never invent a 0x41 pulse
        // when the wavetable lacks a concrete leading waveform (e.g. 0xF5/0xF6 ADSR-only rows).
        let init_wt_wave = if wt_len > 0 && (0x10..0xE0).contains(&genome.wt_wave[0]) {
            genome.wt_wave[0]
        } else {
            0x00
        };
        let mut c_wave = if firstwave >= 0xFE || firstwave == 0 {
            init_wt_wave
        } else {
            firstwave
        };
        let mut c_gate: u8 = 0xFF;
        let run_pulse_exec = genome_runs_pulse_exec(genome, init_wt_wave) || voices_mode >= 2;
        let (pt_l, pt_r) = if run_pulse_exec {
            self.build_temp_ptbl(genome)
        } else {
            (Vec::new(), Vec::new())
        };

        let base_s_idx = ((genome.sr >> 4) & 0x0F) as i32;
        let base_r_idx = genome.sr & 0x0F;
        let scaled_s_idx = Self::scale_sustain_nibble(base_s_idx, velocity_dyn);
        let mut c_sr: u8 = ((scaled_s_idx as u8) << 4) | base_r_idx;
        let mut c_ad: u8 = genome.ad;

        let mut frame_ctrl = vec![0u8; n_frames];
        let mut frame_freq = vec![0u16; n_frames];
        let mut frame_pw = vec![0x0800u16; n_frames];
        let mut frame_ad = vec![c_ad; n_frames];
        let mut frame_sr = vec![0u8; n_frames];

        for f in 0..n_frames {
            if f >= gate_frames {
                c_gate = 0xFE;
            }
            if f == 0 {
                if firstwave >= 0xFE {
                    c_gate = firstwave;
                } else {
                    if firstwave > 0 {
                        c_wave = firstwave;
                        c_gate = 0xFF;
                    }
                    frame_ctrl[f] = c_wave & c_gate;
                    frame_freq[f] = apply_detune_freq((c_freq & 0xFFFF) as u16, detune_ratio);
                    frame_pw[f] = (c_pulse & 0x0FFF) as u16;
                    frame_ad[f] = c_ad;
                    frame_sr[f] = c_sr;
                    continue;
                }
            }

            // --- WAVEEXEC ---
            let mut skip_tickn_effects = false;
            if c_wt_ptr >= 1 && c_wt_ptr <= wt_len {
                let mut wave_b = genome.wt_wave[c_wt_ptr - 1];
                let note_b = genome.wt_note[c_wt_ptr - 1];
                if wave_b >= 0xF0 {
                    let cmd_num = wave_b & 0x0F;
                    if cmd_num == 0x01 {
                        c_porta_speed = note_b as i32;
                    } else if cmd_num == 0x02 {
                        c_porta_speed = -(note_b as i32);
                    } else if cmd_num == 0x05 {
                        c_ad = note_b;
                    } else if cmd_num == 0x06 {
                        c_sr = note_b;
                    } else if cmd_num == 0x07 {
                        c_wave = note_b;
                    }
                    c_wt_ptr += 1;
                    if c_wt_ptr > wt_len {
                        c_wt_ptr = wt_loop.map_or(0, |l| l + 1);
                    }
                } else {
                    if wave_b > 0x0F {
                        if wave_b < 0xE0 {
                            c_wave = wave_b;
                        } else {
                            c_wave = wave_b & 0x0F;
                        }
                    } else if c_wavetime != wave_b {
                        c_wavetime = c_wavetime.wrapping_add(1);
                        wave_b = 0xFF;
                    }

                    if wave_b != 0xFF {
                        c_wavetime = 0;
                        c_wt_ptr += 1;
                        if c_wt_ptr > wt_len {
                            c_wt_ptr = wt_loop.map_or(0, |l| l + 1);
                        }
                        if note_b != 0x80 {
                            let eff_n = if note_b < 0x80 {
                                ((c_note + note_b as i32) & 0x7F).min(95)
                            } else {
                                ((note_b as i32) & 0x7F).min(95)
                            };
                            c_freq = gt2_note_to_freq_word(eff_n) as i32;
                            c_vibtime = 0;
                            c_lastnote = eff_n;
                            skip_tickn_effects = true;
                        }
                    }
                }
            }

            // --- TICKNEFFECTS (exact gplay.c:768-802) ---
            if !skip_tickn_effects {
                if c_porta_speed != 0 {
                    c_freq = (c_freq + c_porta_speed).clamp(0, 0xFFFF);
                } else if c_has_stbl {
                    if c_vibdelay > 1 {
                        c_vibdelay -= 1;
                    } else {
                        let next_ln = (c_lastnote + 1).min(95);
                        let speed = (gt2_note_to_freq_word(next_ln) as i32
                            - gt2_note_to_freq_word(c_lastnote) as i32)
                            >> vib_shift;
                        if c_vibtime < 0x80 && c_vibtime > vib_cmp {
                            c_vibtime ^= 0xFF;
                        }
                        c_vibtime = c_vibtime.wrapping_add(0x02);
                        if (c_vibtime & 0x01) != 0 {
                            c_freq = (c_freq - speed).max(0);
                        } else {
                            c_freq = (c_freq + speed).min(0xFFFF);
                        }
                    }
                }
            }

            // --- PULSEEXEC ---
            if run_pulse_exec && c_pt_ptr >= 1 && c_pt_ptr <= pt_l.len() {
                if pt_l[c_pt_ptr - 1] == 0xFF {
                    c_pt_ptr = pt_r[c_pt_ptr - 1] as usize;
                }
                if c_pt_ptr >= 1 && c_pt_ptr <= pt_l.len() {
                    if c_pulsetime == 0 {
                        if pt_l[c_pt_ptr - 1] >= 0x80 {
                            c_pulse = (((pt_l[c_pt_ptr - 1] & 0x0F) as i32) << 8)
                                | (pt_r[c_pt_ptr - 1] as i32);
                            c_pt_ptr += 1;
                        } else {
                            c_pulsetime = pt_l[c_pt_ptr - 1];
                        }
                    }
                    if c_pulsetime > 0 && c_pt_ptr >= 1 && c_pt_ptr <= pt_l.len() {
                        let spd = pt_r[c_pt_ptr - 1] as i32;
                        let delta = if spd < 0x80 { spd } else { spd - 0x100 };
                        c_pulse = (c_pulse + delta) & 0xFFF;
                        c_pulsetime -= 1;
                        if c_pulsetime == 0 {
                            c_pt_ptr += 1;
                        }
                    }
                }
            }

            frame_ctrl[f] = c_wave & c_gate;
            frame_freq[f] = apply_detune_freq((c_freq & 0xFFFF) as u16, detune_ratio);
            frame_pw[f] = (c_pulse & 0x0FFF) as u16;
            frame_ad[f] = c_ad;
            frame_sr[f] = c_sr;
        }

        VoiceFrameSequence {
            frame_ctrl,
            frame_freq,
            frame_pw,
            frame_ad,
            frame_sr,
            n_frames,
            has_test_f0,
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_prefilter_dry_with_len_detuned_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        detune_cents: f32,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
    ) -> (Vec<f32>, usize, bool, f32) {
        self.synthesize_prefilter_dry_with_len_detuned_exact_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            detune_cents,
            aa_decimation,
            min_total_sec,
            None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_prefilter_dry_with_len_detuned_exact_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        trim_test_f0: bool,
        detune_cents: f32,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
        exact_total_sec: Option<f64>,
    ) -> (Vec<f32>, usize, bool, f32) {
        let vf = self.build_voice_frames_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            min_total_sec,
            exact_total_sec,
            detune_cents,
        );
        let spf = self.samples_per_frame;
        let os = if aa_decimation { 4usize } else { 1usize };
        let spf_dry = spf * os;
        let n_samples = vf.n_frames * spf_dry;

        let rm_ratio_start = if genome.ring_mod_ratio > 0.01 { genome.ring_mod_ratio as f64 } else { 1.0 };
        let (dry_out, env_peak) = Self::synthesize_resid_fp_dry_from_frames_ex_inner(
            self.is_6581,
            self.sr,
            &vf.frame_ctrl,
            &vf.frame_freq,
            &vf.frame_pw,
            &vf.frame_ad,
            &vf.frame_sr,
            n_samples,
            spf_dry,
            voices_mode,
            rm_ratio_start,
            genome.mod_ratio_end as f64,
            genome.mod_sweep_ticks,
            aa_decimation,
        );
        (dry_out, vf.n_frames, vf.has_test_f0, env_peak)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_to_dry_ex(
        &self,
        dry_out: &[f32],
        n_frames: usize,
        has_test_f0: bool,
        section_filter: Option<&FilterSpec>,
        role_ch: u8,
        trim_test_f0: bool,
        aa_decimation: bool,
        midi_pitch: i32,
    ) -> Vec<f32> {
        self.apply_filter_to_dry_ex_opt(
            dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            role_ch,
            trim_test_f0,
            aa_decimation,
            midi_pitch,
            true,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_to_dry_ex_opt(
        &self,
        dry_out: &[f32],
        n_frames: usize,
        has_test_f0: bool,
        section_filter: Option<&FilterSpec>,
        role_ch: u8,
        trim_test_f0: bool,
        aa_decimation: bool,
        midi_pitch: i32,
        peak_norm: bool,
    ) -> Vec<f32> {
        self.apply_filter_to_dry_ex_with_peak(
            dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            role_ch,
            trim_test_f0,
            aa_decimation,
            midi_pitch,
            peak_norm,
        )
        .0
    }

    #[allow(clippy::too_many_arguments)]
    pub fn apply_filter_to_dry_ex_with_peak(
        &self,
        dry_out: &[f32],
        n_frames: usize,
        has_test_f0: bool,
        section_filter: Option<&FilterSpec>,
        role_ch: u8,
        trim_test_f0: bool,
        aa_decimation: bool,
        midi_pitch: i32,
        peak_norm: bool,
    ) -> (Vec<f32>, f32) {
        let voice_bit = 1u8 << (role_ch & 0x07);
        let voice_is_filtered = section_filter.is_some_and(|sf| filter_is_active_for_voice_bit(sf, voice_bit));

        let (frame_cut, frame_res, frame_fmode) = if voice_is_filtered {
            self.compute_filter_frames_raw(section_filter, n_frames, midi_pitch)
        } else {
            (vec![0xFF; 1], vec![0; 1], vec![0x90; 1])
        };
        let mut out = self.apply_resid_fp_filter(
            dry_out,
            voice_is_filtered,
            voice_bit,
            &frame_cut,
            &frame_res,
            &frame_fmode,
            aa_decimation,
        );

        let n = out.len();
        let spf = self.samples_per_frame;
        if trim_test_f0 && has_test_f0 && n > spf {
            out.copy_within(spf..n, 0);
            for v in &mut out[n - spf..n] {
                *v = 0.0;
            }
        }

        let mut peak = 0.0f32;
        for &v in &out {
            let av = v.abs();
            if av > peak {
                peak = av;
            }
        }
        if peak_norm && peak > 1.0 {
            let inv = 1.0 / peak;
            for v in &mut out {
                *v *= inv;
            }
        }
        (out, peak)
    }

    /// Stateful single-voice channel synthesis across a sequence of
    /// `(t_start, gate_sec, genome, midi_pitch, velocity_dyn)` events:
    /// preserves continuous SID ADSR capacitor state across notes and applies
    /// exact GT2 Hard-Restart vs No-HR transitions.
    pub fn synthesize_channel_sequence_dry(
        &self,
        notes_seq: &[(f64, f64, &SidGenome, i32, f64)],
        total_sec: f64,
    ) -> Vec<f32> {
        let n_samp_req = ((total_sec * (self.sr as f64)).round() as usize).max(1);
        if notes_seq.is_empty() {
            return vec![0.0f32; n_samp_req];
        }

        let spf = self.samples_per_frame;
        let n_frames = ((n_samp_req as f64 / spf as f64).ceil() as usize).max(6);
        let n_samples = n_frames * spf;

        let mut sorted_notes = notes_seq.to_vec();
        sorted_notes.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));

        struct NoteWindow<'a> {
            start_f: usize,
            gate_off_f: usize,
            hr_start_f: usize,
            next_start_f: usize,
            genome: &'a SidGenome,
            midi_pitch: i32,
            dyn_val: f64,
        }

        let hr_cap = ((0.034 * PAL_FPS * self.ms_scale).ceil() as usize).max(1);
        let mut note_windows: Vec<NoteWindow<'_>> = Vec::with_capacity(sorted_notes.len());
        for (idx, &(t_start, gate_sec, genome, midi_pitch, dyn_val)) in sorted_notes.iter().enumerate() {
            let start_f = ((t_start * self.eff_fps).round() as isize).clamp(0, (n_frames - 1) as isize) as usize;
            let raw_gt = genome.gatetimer;
            let no_gateoff = (raw_gt & 0x40) != 0;
            let raw_gate_f = ((gate_sec * self.eff_fps).round() as usize).max(2);
            let (next_start_f, hr_start_f) = if idx + 1 < sorted_notes.len() {
                let nsf = ((sorted_notes[idx + 1].0 * self.eff_fps).round() as isize)
                    .clamp((start_f + 1) as isize, n_frames as isize) as usize;
                let next_gt = sorted_notes[idx + 1].2.gatetimer;
                let next_hr_len = if (next_gt & 0x40) != 0 {
                    0usize
                } else {
                    hr_cap
                };
                let hrsf = nsf.saturating_sub(next_hr_len.max(1)).max(start_f + 1);
                (nsf, hrsf)
            } else {
                (n_frames, n_frames)
            };
            let gate_off_f = if no_gateoff {
                next_start_f.min(start_f + raw_gate_f)
            } else {
                hr_start_f.min((start_f + raw_gate_f).saturating_sub(hr_cap).max(start_f + 1))
            };
            note_windows.push(NoteWindow {
                start_f,
                gate_off_f,
                hr_start_f,
                next_start_f,
                genome,
                midi_pitch,
                dyn_val,
            });
        }

        let mut frame_ctrl = vec![0u8; n_frames];
        let mut frame_freq = vec![gt2_note_to_freq_word(48); n_frames];
        let mut frame_pw = vec![0x0800u16; n_frames];
        let mut frame_ad = vec![0u8; n_frames];
        let mut frame_sr = vec![0u8; n_frames];

        let mut win_idx = 0usize;
        let mut cur_win: Option<&NoteWindow<'_>> = None;
        let mut c_rm_ratio = 1.498f64;
        let mut c_wave: u8 = 0x00;
        let mut c_gate: u8 = 0xFE;
        let mut c_freq: i32 = gt2_note_to_freq_word(48) as i32;
        let mut c_pulse: i32 = 0x0800;
        let mut c_ad: u8 = 0x00;
        let mut c_sr: u8 = 0x00;
        let mut c_note: i32 = 48;
        let mut c_lastnote: i32 = 48;
        let mut c_pulsetime: u8 = 0;
        let mut c_pt_ptr: usize = 0;
        let mut c_wt_ptr: usize = 0;
        let mut c_wavetime: u8 = 0;
        let mut c_vibdelay: u8 = 0;
        let mut vib_cmp: u8 = 4;
        let mut vib_shift: u8 = 4;
        let mut c_has_stbl = false;
        let mut c_vibtime: u8 = 0;
        let mut c_porta_speed: i32 = 0;
        let mut wt_len: usize = 0;
        let mut wt_wave = [0u8; 16];
        let mut wt_note = [0u8; 16];
        let mut wt_loop: Option<usize> = None;
        let mut pt_l: Vec<u8> = Vec::new();
        let mut pt_r: Vec<u8> = Vec::new();
        let mut run_pulse_exec = false;

        for f in 0..n_frames {
            while win_idx < note_windows.len() && f >= note_windows[win_idx].next_start_f {
                win_idx += 1;
            }
            if win_idx < note_windows.len() && f >= note_windows[win_idx].start_f {
                let nw = &note_windows[win_idx];
                if f == nw.start_f {
                    cur_win = Some(nw);
                    let genome = nw.genome;
                    wt_len = (genome.wt_len as usize).min(16);
                    wt_wave = genome.wt_wave;
                    wt_note = genome.wt_note;
                    wt_loop = if genome.wt_loop >= 0 && (genome.wt_loop as usize) < wt_len {
                        Some(genome.wt_loop as usize)
                    } else {
                        None
                    };
                    c_note = (nw.midi_pitch - 12).clamp(0, 95);
                    c_lastnote = c_note;
                    c_freq = gt2_note_to_freq_word(c_note) as i32;
                    c_pulse = initial_pulse_width(genome);
                    c_pulsetime = 0;
                    c_pt_ptr = 1;
                    c_wt_ptr = 1;
                    c_wavetime = 0;
                    c_vibdelay = genome.vibdelay;
                    vib_cmp = genome.vib_cmp & 0x7F;
                    vib_shift = genome.vib_shift.clamp(2, 7);
                    c_has_stbl = genome_has_stbl(genome, c_vibdelay);
                    c_vibtime = 0;
                    c_porta_speed = 0;
                    let firstwave = genome.firstwave;
                    let init_wt_wave = if wt_len > 0 && (0x10..0xE0).contains(&wt_wave[0]) {
                        wt_wave[0]
                    } else {
                        0x00
                    };
                    c_wave = if firstwave >= 0xFE || firstwave == 0 {
                        init_wt_wave
                    } else {
                        firstwave
                    };
                    c_gate = 0xFF;
                    run_pulse_exec = genome_runs_pulse_exec(genome, init_wt_wave);
                    if run_pulse_exec {
                        let (pl, pr) = self.build_temp_ptbl(genome);
                        pt_l = pl;
                        pt_r = pr;
                    } else {
                        pt_l.clear();
                        pt_r.clear();
                    }
                    c_ad = genome.ad;
                    c_rm_ratio = genome.ring_mod_ratio as f64;
                    let base_s_idx = ((genome.sr >> 4) & 0x0F) as i32;
                    let base_r_idx = genome.sr & 0x0F;
                    let scaled_s_idx = Self::scale_sustain_nibble(base_s_idx, nw.dyn_val);
                    c_sr = ((scaled_s_idx as u8) << 4) | base_r_idx;

                    if firstwave >= 0xFE {
                        c_gate = firstwave;
                    } else {
                        if firstwave > 0 {
                            c_wave = firstwave;
                        }
                        frame_ctrl[f] = c_wave & c_gate;
                        frame_freq[f] = (c_freq & 0xFFFF) as u16;
                        frame_pw[f] = (c_pulse & 0x0FFF) as u16;
                        frame_ad[f] = c_ad;
                        frame_sr[f] = c_sr;
                        continue;
                    }
                }

                if let Some(cw) = cur_win {
                    if win_idx + 1 < note_windows.len() && f >= cw.hr_start_f && f < cw.next_start_f {
                        let next_gt = note_windows[win_idx + 1].genome.gatetimer;
                        c_gate = 0xFE;
                        if (next_gt & 0xC0) == 0 {
                            c_ad = 0x00;
                            c_sr = 0x00;
                        }
                        frame_ctrl[f] = c_wave & c_gate;
                        frame_freq[f] = (c_freq & 0xFFFF) as u16;
                        frame_pw[f] = (c_pulse & 0x0FFF) as u16;
                        frame_ad[f] = c_ad;
                        frame_sr[f] = c_sr;
                        continue;
                    }
                    if f >= cw.gate_off_f {
                        c_gate = 0xFE;
                    }
                }

                let mut skip_tickn_effects = false;
                if c_wt_ptr >= 1 && c_wt_ptr <= wt_len {
                    let mut wave_b = wt_wave[c_wt_ptr - 1];
                    let note_b = wt_note[c_wt_ptr - 1];
                    if wave_b >= 0xF0 {
                        let cmd_num = wave_b & 0x0F;
                        if cmd_num == 0x01 {
                            c_porta_speed = note_b as i32;
                        } else if cmd_num == 0x02 {
                            c_porta_speed = -(note_b as i32);
                        } else if cmd_num == 0x05 {
                            c_ad = note_b;
                        } else if cmd_num == 0x06 {
                            c_sr = note_b;
                        } else if cmd_num == 0x07 {
                            c_wave = note_b;
                        }
                        c_wt_ptr += 1;
                        if c_wt_ptr > wt_len {
                            c_wt_ptr = wt_loop.map_or(0, |l| l + 1);
                        }
                    } else {
                        if wave_b > 0x0F {
                            c_wave = if wave_b < 0xE0 { wave_b } else { wave_b & 0x0F };
                        } else if c_wavetime != wave_b {
                            c_wavetime = c_wavetime.wrapping_add(1);
                            wave_b = 0xFF;
                        }
                        if wave_b != 0xFF {
                            c_wavetime = 0;
                            c_wt_ptr += 1;
                            if c_wt_ptr > wt_len {
                                c_wt_ptr = wt_loop.map_or(0, |l| l + 1);
                            }
                            if note_b != 0x80 {
                                let eff_n = if note_b < 0x80 {
                                    ((c_note + note_b as i32) & 0x7F).min(95)
                                } else {
                                    ((note_b as i32) & 0x7F).min(95)
                                };
                                c_freq = gt2_note_to_freq_word(eff_n) as i32;
                                c_vibtime = 0;
                                c_lastnote = eff_n;
                                skip_tickn_effects = true;
                            }
                        }
                    }
                }

                if !skip_tickn_effects {
                    if c_porta_speed != 0 {
                        c_freq = (c_freq + c_porta_speed).clamp(0, 0xFFFF);
                    } else if c_has_stbl {
                        if c_vibdelay > 1 {
                            c_vibdelay -= 1;
                        } else {
                            let next_ln = (c_lastnote + 1).min(95);
                            let speed = (gt2_note_to_freq_word(next_ln) as i32
                                - gt2_note_to_freq_word(c_lastnote) as i32)
                                >> vib_shift;
                            if c_vibtime < 0x80 && c_vibtime > vib_cmp {
                                c_vibtime ^= 0xFF;
                            }
                            c_vibtime = c_vibtime.wrapping_add(0x02);
                            if (c_vibtime & 0x01) != 0 {
                                c_freq = (c_freq - speed).max(0);
                            } else {
                                c_freq = (c_freq + speed).min(0xFFFF);
                            }
                        }
                    }
                }

                if run_pulse_exec && c_pt_ptr >= 1 && c_pt_ptr <= pt_l.len() {
                    if pt_l[c_pt_ptr - 1] == 0xFF {
                        c_pt_ptr = pt_r[c_pt_ptr - 1] as usize;
                    }
                    if c_pt_ptr >= 1 && c_pt_ptr <= pt_l.len() {
                        if c_pulsetime == 0 {
                            if pt_l[c_pt_ptr - 1] >= 0x80 {
                                c_pulse = (((pt_l[c_pt_ptr - 1] & 0x0F) as i32) << 8)
                                    | (pt_r[c_pt_ptr - 1] as i32);
                                c_pt_ptr += 1;
                            } else {
                                c_pulsetime = pt_l[c_pt_ptr - 1];
                            }
                        }
                        if c_pulsetime > 0 && c_pt_ptr >= 1 && c_pt_ptr <= pt_l.len() {
                            let spd = pt_r[c_pt_ptr - 1] as i32;
                            let delta = if spd < 0x80 { spd } else { spd - 0x100 };
                            c_pulse = (c_pulse + delta) & 0xFFF;
                            c_pulsetime -= 1;
                            if c_pulsetime == 0 {
                                c_pt_ptr += 1;
                            }
                        }
                    }
                }
            }

            frame_ctrl[f] = c_wave & c_gate;
            frame_freq[f] = (c_freq & 0xFFFF) as u16;
            frame_pw[f] = (c_pulse & 0x0FFF) as u16;
            frame_ad[f] = c_ad;
            frame_sr[f] = c_sr;
        }

        let (mut dry_full, _) = self.synthesize_resid_fp_dry_from_frames(
            &frame_ctrl,
            &frame_freq,
            &frame_pw,
            &frame_ad,
            &frame_sr,
            n_samples,
            spf,
            1,
            c_rm_ratio,
            false,
        );
        dry_full.resize(n_samp_req, 0.0);
        dry_full
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_genome_raw(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
    ) -> (Vec<f32>, f32) {
        let (dry_out, n_frames, has_test_f0, env_peak) = self.synthesize_prefilter_dry_with_len_detuned_exact_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            0.0,
            false,
            None,
            None,
        );
        let out = self.apply_filter_to_dry_ex_opt(
            &dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            genome.role_ch,
            trim_test_f0,
            false,
            midi_pitch,
            false,
        );
        (out, env_peak)
    }

    pub fn synthesize_genome(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
    ) -> (Vec<f32>, f32) {
        self.synthesize_genome_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            section_filter,
            trim_test_f0,
            false,
        )
    }

    pub fn synthesize_genome_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
        aa_decimation: bool,
    ) -> (Vec<f32>, f32) {
        self.synthesize_genome_with_len_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            section_filter,
            trim_test_f0,
            aa_decimation,
            None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_genome_with_len_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
    ) -> (Vec<f32>, f32) {
        self.synthesize_genome_with_len_exact_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            section_filter,
            trim_test_f0,
            aa_decimation,
            min_total_sec,
            None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_genome_with_len_exact_ex(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
        exact_total_sec: Option<f64>,
    ) -> (Vec<f32>, f32) {
        let (out, env_peak, _) = self.synthesize_genome_with_len_exact_ex_with_peak(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            section_filter,
            trim_test_f0,
            aa_decimation,
            min_total_sec,
            exact_total_sec,
        );
        (out, env_peak)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn synthesize_genome_with_len_exact_ex_with_peak(
        &self,
        genome: &SidGenome,
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
        voices_mode: i32,
        section_filter: Option<&FilterSpec>,
        trim_test_f0: bool,
        aa_decimation: bool,
        min_total_sec: Option<f64>,
        exact_total_sec: Option<f64>,
    ) -> (Vec<f32>, f32, f32) {
        let (dry_out, n_frames, has_test_f0, env_peak) = self.synthesize_prefilter_dry_with_len_detuned_exact_ex(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
            0.0,
            aa_decimation,
            min_total_sec,
            exact_total_sec,
        );
        let (out, raw_peak) = self.apply_filter_to_dry_ex_with_peak(
            &dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            genome.role_ch,
            trim_test_f0,
            aa_decimation,
            midi_pitch,
            true,
        );
        (out, env_peak, raw_peak)
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct SidSequenceNote {
    pub start_sec: f32,
    pub gate_sec: f32,
    pub midi_pitch: i32,
    pub velocity_dyn: f32,
    pub channel: i32,
    pub tier_index: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct SidSequenceTier {
    pub layer_offset: u32,
    pub layer_count: u32,
    pub voices_per_chip: u8,
    pub target_chip: u8,
    pub is_same_chip: u8,
    pub _pad: u8,
}

#[derive(Clone, Copy, Debug)]
pub struct SequenceLayerSpec {
    pub genome: SidGenome,
    pub filter: FilterSpec,
    pub detune_cents: f32,
    pub vol: u8,
}

struct StatefulVoiceSlot {
    wave: WaveformGeneratorFp,
    env: EnvelopeGeneratorFp,
    mod_wave: WaveformGeneratorFp,
    use_mod: bool,
    mix_gain: f32,
}

impl StatefulVoiceSlot {
    fn new(is_6581: bool) -> Self {
        Self {
            wave: WaveformGeneratorFp::new(is_6581),
            env: EnvelopeGeneratorFp::new(is_6581),
            mod_wave: WaveformGeneratorFp::new(is_6581),
            use_mod: false,
            mix_gain: 1.0,
        }
    }
}

pub struct StatefulSidChip {
    is_6581: bool,
    voice_dc: f32,
    voices: [StatefulVoiceSlot; 3],
    filter: FilterFp,
    extfilt: ExternalFilterFp,
    voice_filters: [FilterFp; 3],
    voice_extfilts: [ExternalFilterFp; 3],
    voice_aa_filters: [ButterworthLp4; 3],
    quiescent_filter: FilterFp,
    quiescent_extfilt: ExternalFilterFp,
    quiescent_aa_filter: ButterworthLp4,
    last_voice: [f32; 3],
    last_raw_osc: [f32; 3],
    regs: [u8; 25],
    filter_cycle_gate: u8,
    cycle_accum: f64,
    cycles_per_sample: f64,
    cycles_per_sample_4x: f64,
    aa_decimation: bool,
    aa_filter: ButterworthLp4,
}

impl StatefulSidChip {
    pub fn new(is_6581: bool, sample_rate: u32, aa_decimation: bool) -> Self {
        let sr_u32 = sample_rate.max(8000);
        let sr = sr_u32 as f64;
        let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
        let voice_dc = chip_tables(is_6581).voice_dc;
        let mut filter = FilterFp::new(is_6581, fclk);
        filter.write_res_filt(0x00);
        filter.write_mode_vol(0x0F);
        let dc_out = filter.settle_dc(3.0 * voice_dc);
        let mut extfilt = ExternalFilterFp::new(fclk);
        extfilt.reset_with_dc(dc_out);

        let mut voice_filters = [
            FilterFp::new(is_6581, fclk),
            FilterFp::new(is_6581, fclk),
            FilterFp::new(is_6581, fclk),
        ];
        let mut voice_extfilts = [
            ExternalFilterFp::new(fclk),
            ExternalFilterFp::new(fclk),
            ExternalFilterFp::new(fclk),
        ];
        for vi in 0..3 {
            voice_filters[vi].write_res_filt(0x00);
            voice_filters[vi].write_mode_vol(0x0F);
            let v_dc_out = voice_filters[vi].settle_dc(3.0 * voice_dc);
            voice_extfilts[vi].reset_with_dc(v_dc_out);
        }

        let mut quiescent_filter = FilterFp::new(is_6581, fclk);
        quiescent_filter.write_res_filt(0x00);
        quiescent_filter.write_mode_vol(0x0F);
        let q_dc_out = quiescent_filter.settle_dc(3.0 * voice_dc);
        let mut quiescent_extfilt = ExternalFilterFp::new(fclk);
        quiescent_extfilt.reset_with_dc(q_dc_out);

        let mut regs = [0u8; 25];
        regs[24] = 0x0F;

        Self {
            is_6581,
            voice_dc,
            voices: [
                StatefulVoiceSlot::new(is_6581),
                StatefulVoiceSlot::new(is_6581),
                StatefulVoiceSlot::new(is_6581),
            ],
            filter,
            extfilt,
            voice_filters,
            voice_extfilts,
            voice_aa_filters: [
                ButterworthLp4::for_decimation_4x(sr_u32),
                ButterworthLp4::for_decimation_4x(sr_u32),
                ButterworthLp4::for_decimation_4x(sr_u32),
            ],
            quiescent_filter,
            quiescent_extfilt,
            quiescent_aa_filter: ButterworthLp4::for_decimation_4x(sr_u32),
            last_voice: [voice_dc; 3],
            last_raw_osc: [0.0; 3],
            regs,
            filter_cycle_gate: 0,
            cycle_accum: 0.0,
            cycles_per_sample: PAL_CLOCK_HZ / sr,
            cycles_per_sample_4x: PAL_CLOCK_HZ / (4.0 * sr),
            aa_decimation,
            aa_filter: ButterworthLp4::for_decimation_4x(sr_u32),
        }
    }

    /// Writes hardware SID voice registers ($D400-$D406) using cross-voice modulation `(v_idx + 2) % 3`.
    #[inline]
    pub fn write_hw_voice(
        &mut self,
        v_idx: usize,
        ctrl: u8,
        freq: u16,
        pw: u16,
        ad: u8,
        sr: u8,
        mix_gain: f32,
    ) {
        let mod_acc = self.voices[(v_idx + 2) % 3].wave.accumulator;
        let pw_masked = pw & 0x0FFE;
        let v = &mut self.voices[v_idx];
        v.env.write_attack_decay(ad);
        v.env.write_sustain_release(sr);
        v.wave.write_pw(pw_masked);
        v.wave.write_freq(freq);
        v.use_mod = false;
        v.mix_gain = mix_gain;
        v.wave.write_control_reg(mod_acc, ctrl);
        v.env.write_control_reg(ctrl);
        let base = v_idx * 7;
        let freq_bytes = freq.to_le_bytes();
        let pw_bytes = pw_masked.to_le_bytes();
        self.regs[base] = freq_bytes[0];
        self.regs[base + 1] = freq_bytes[1];
        self.regs[base + 2] = pw_bytes[0];
        self.regs[base + 3] = pw_bytes[1];
        self.regs[base + 4] = ctrl;
        self.regs[base + 5] = ad;
        self.regs[base + 6] = sr;
    }

    /// Returns a snapshot of the 25 SID hardware registers (`$D400`–`$D418`).
    #[inline]
    pub fn regs_snapshot(&self) -> [u8; 25] {
        self.regs
    }

    /// Returns the last control register byte written to hardware voice `v_idx`.
    #[inline]
    pub fn voice_ctrl(&self, v_idx: usize) -> u8 {
        if v_idx < 3 {
            self.regs[v_idx * 7 + 4]
        } else {
            0
        }
    }

    /// Writes shared chip filter & raw `$D418` register (`0x80` = `3 OFF`, `0x70` = HP/BP/LP, `0x0F` = master volume).
    /// Configures `filter`, all three positional `voice_filters`, and `quiescent_filter` identically so
    /// linear MOS 8580 satisfies `y_chip(t) = y_q(t) + sum_i y_i(t)` across live sweeps and `3 OFF` toggles.
    #[inline]
    pub fn write_hw_filter_d418(
        &mut self,
        filt_mask: u8,
        cut_lo: u8,
        cut_hi: u8,
        res: u8,
        d418: u8,
    ) {
        let mask3 = filt_mask & 0x07;
        let res4 = (res & 0x0F) << 4;
        let fc_lo3 = cut_lo & 0x07;
        let res_filt = res4 | mask3;
        self.regs[21] = fc_lo3;
        self.regs[22] = cut_hi;
        self.regs[23] = res_filt;
        self.regs[24] = d418;
        self.filter.write_fc_lo(fc_lo3);
        self.filter.write_fc_hi(cut_hi);
        self.filter.write_res_filt(res_filt);
        self.filter.write_mode_vol(d418);
        self.quiescent_filter.write_fc_lo(fc_lo3);
        self.quiescent_filter.write_fc_hi(cut_hi);
        self.quiescent_filter.write_res_filt(res_filt);
        self.quiescent_filter.write_mode_vol(d418);
        for vi in 0..3 {
            let vf = &mut self.voice_filters[vi];
            vf.write_fc_lo(fc_lo3);
            vf.write_fc_hi(cut_hi);
            vf.write_res_filt(res_filt);
            vf.write_mode_vol(d418);
        }
    }

    /// Writes shared chip filter & master volume registers ($D415-$D418).
    /// Masks `fmode & 0x70` because GT2 FTBL encodes its command marker in bit `0x80` rather than `$D418` `3 OFF`.
    #[inline]
    pub fn write_hw_filter(
        &mut self,
        filt_mask: u8,
        cut_lo: u8,
        cut_hi: u8,
        res: u8,
        fmode: u8,
        master_vol: u8,
    ) {
        let d418 = (fmode & 0x70) | (master_vol & 0x0F);
        self.write_hw_filter_d418(filt_mask, cut_lo, cut_hi, res, d418);
    }

    /// Sets each voice's 23-bit noise LFSR shift register to a deterministic non-zero seed
    /// derived from `seed` and voice index.
    pub fn set_noise_lfsr_seed(&mut self, seed: u32) {
        let base = if seed == 0 { 0x7F_FFFF } else { seed };
        for vi in 0..3 {
            let mut s = base.wrapping_add((vi as u32).wrapping_mul(0x27_D4EB)) & 0x7F_FFFF;
            if s == 0 {
                s = 0x5A_5A5A;
            }
            self.voices[vi].wave.shift_register = s;
            let mut ms = s ^ 0x3C_3C3C;
            if ms == 0 {
                ms = 0x3F_FFFF;
            }
            self.voices[vi].mod_wave.shift_register = ms;
        }
    }

    /// Clocks the chip silently for `n_samples` (with gates off) to settle 6581 `ExternalFilterFp`
    /// coupling capacitors across all filter taps before Tick 0.
    pub fn preroll_silent_samples(&mut self, n_samples: usize) {
        for _ in 0..n_samples {
            let _ = self.render_sample_with_voices_inner::<true, true>();
        }
    }

    #[inline]
    fn write_voice_frame(
        &mut self,
        v_idx: usize,
        ctrl: u8,
        freq: u16,
        mod_freq: u16,
        pw: u16,
        ad: u8,
        sr: u8,
        use_mod: bool,
        mix_gain: f32,
    ) {
        let pw_masked = pw & 0x0FFE;
        let v = &mut self.voices[v_idx];
        v.env.write_attack_decay(ad);
        v.env.write_sustain_release(sr);
        v.wave.write_pw(pw_masked);
        v.wave.write_freq(freq);
        if use_mod {
            v.mod_wave.write_freq(mod_freq);
        }
        v.use_mod = use_mod;
        v.mix_gain = mix_gain;
        v.wave.write_control_reg(v.mod_wave.accumulator, ctrl);
        v.env.write_control_reg(ctrl);
        let base = v_idx * 7;
        let freq_bytes = freq.to_le_bytes();
        let pw_bytes = pw_masked.to_le_bytes();
        self.regs[base] = freq_bytes[0];
        self.regs[base + 1] = freq_bytes[1];
        self.regs[base + 2] = pw_bytes[0];
        self.regs[base + 3] = pw_bytes[1];
        self.regs[base + 4] = ctrl;
        self.regs[base + 5] = ad;
        self.regs[base + 6] = sr;
    }

    #[inline]
    fn write_filter(&mut self, filt_mask: u8, cut: u8, res: u8, fmode: u8) {
        if filt_mask == 0 {
            self.write_hw_filter(0, 0, cut, res, fmode, 0x0F);
        } else {
            self.write_hw_filter(filt_mask, 0, cut, res, fmode, 0x0F);
        }
    }

    #[inline]
    fn clock_boxcar_step_inner<const HW_MOD: bool, const TRACK_VOICE_FILT: bool>(
        &mut self,
        cycles_step: f64,
    ) -> (f32, [f32; 3], f32) {
        self.cycle_accum += cycles_step;
        let n_cycles = self.cycle_accum as u32;
        self.cycle_accum -= n_cycles as f64;

        let mut acc_out = 0.0f32;
        let mut acc_v_out = [0.0f32; 3];
        let mut acc_q_out = 0.0f32;
        let mut out_count = 0u32;
        let vdc = self.voice_dc;

        for _ in 0..n_cycles {
            let mut cur_v = [vdc; 3];
            if HW_MOD {
                let mut msb_risings = [false; 3];
                for vi in 0..3 {
                    let v = &mut self.voices[vi];
                    v.env.clock();
                    v.wave.clock();
                    msb_risings[vi] = v.wave.msb_rising;
                }
                for vi in 0..3 {
                    let mod_vi = (vi + 2) % 3;
                    if self.voices[vi].wave.sync && msb_risings[mod_vi] {
                        self.voices[vi].wave.accumulator = 0;
                    }
                }
                for vi in 0..3 {
                    let mod_acc = self.voices[(vi + 2) % 3].wave.accumulator;
                    let v = &mut self.voices[vi];
                    let wave_out = v.wave.output(mod_acc);
                    let raw = wave_out * v.env.output() * v.mix_gain;
                    cur_v[vi] = raw + vdc;
                    self.last_raw_osc[vi] = if v.wave.waveform != 0 {
                        (wave_out / 2048.0).clamp(-1.0, 1.0)
                    } else if !v.wave.test {
                        (((v.wave.accumulator >> 12) as f32) / 2048.0) - 1.0
                    } else {
                        0.0
                    };
                }
            } else {
                for vi in 0..3 {
                    let v = &mut self.voices[vi];
                    v.env.clock();
                    v.wave.clock();
                    if v.use_mod {
                        v.mod_wave.clock();
                        if v.mod_wave.msb_rising && v.wave.sync {
                            v.wave.accumulator = 0;
                        }
                    }
                    let wave_out = v.wave.output(v.mod_wave.accumulator);
                    let raw = wave_out * v.env.output() * v.mix_gain;
                    cur_v[vi] = raw + vdc;
                    self.last_raw_osc[vi] = if v.wave.waveform != 0 {
                        (wave_out / 2048.0).clamp(-1.0, 1.0)
                    } else if !v.wave.test {
                        (((v.wave.accumulator >> 12) as f32) / 2048.0) - 1.0
                    } else {
                        0.0
                    };
                }
            }

            let gate = self.filter_cycle_gate;
            self.filter_cycle_gate = gate.wrapping_add(1);
            if (gate & 1) != 0 {
                let avg0 = (self.last_voice[0] + cur_v[0]) * 0.5;
                let avg1 = (self.last_voice[1] + cur_v[1]) * 0.5;
                let avg2 = (self.last_voice[2] + cur_v[2]) * 0.5;
                let f_out = self.filter.clock(avg0, avg1, avg2, 0.0);
                self.extfilt.clock(f_out);
                acc_out += self.extfilt.output();
                out_count += 1;
                if TRACK_VOICE_FILT {
                    let qf_out = self.quiescent_filter.clock(vdc, vdc, vdc, 0.0);
                    self.quiescent_extfilt.clock(qf_out);
                    acc_q_out += self.quiescent_extfilt.output();

                    let vf0 = self.voice_filters[0].clock(avg0, vdc, vdc, 0.0);
                    self.voice_extfilts[0].clock(vf0);
                    acc_v_out[0] += self.voice_extfilts[0].output();

                    let vf1 = self.voice_filters[1].clock(vdc, avg1, vdc, 0.0);
                    self.voice_extfilts[1].clock(vf1);
                    acc_v_out[1] += self.voice_extfilts[1].output();

                    let vf2 = self.voice_filters[2].clock(vdc, vdc, avg2, 0.0);
                    self.voice_extfilts[2].clock(vf2);
                    acc_v_out[2] += self.voice_extfilts[2].output();
                }
            }
            self.last_voice = cur_v;
        }

        const NORM: f32 = 1.0 / (2047.0 * 255.0);
        if out_count > 0 {
            let inv = NORM / (out_count as f32);
            if TRACK_VOICE_FILT {
                let q = acc_q_out * inv;
                let v_filt = [
                    acc_v_out[0] * inv,
                    acc_v_out[1] * inv,
                    acc_v_out[2] * inv,
                ];
                (acc_out * inv, v_filt, q)
            } else {
                (acc_out * inv, [0.0; 3], 0.0)
            }
        } else if TRACK_VOICE_FILT {
            let q = self.quiescent_extfilt.output() * NORM;
            let v_filt = std::array::from_fn(|vi| self.voice_extfilts[vi].output() * NORM);
            (self.extfilt.output() * NORM, v_filt, q)
        } else {
            (self.extfilt.output() * NORM, [0.0; 3], 0.0)
        }
    }

    #[inline]
    fn render_sample_with_voices_inner<const HW_MOD: bool, const TRACK_VOICE_FILT: bool>(
        &mut self,
    ) -> (f32, [f32; 3], [f32; 3], f32) {
        let _ = self.is_6581;
        let (out, v_filt, q_out) = if !self.aa_decimation {
            self.clock_boxcar_step_inner::<HW_MOD, TRACK_VOICE_FILT>(self.cycles_per_sample)
        } else {
            let mut acc = 0.0f32;
            let mut acc_vf = [0.0f32; 3];
            let mut acc_q = 0.0f32;
            for _ in 0..4 {
                let (s, vf, q) =
                    self.clock_boxcar_step_inner::<HW_MOD, TRACK_VOICE_FILT>(self.cycles_per_sample_4x);
                acc = self.aa_filter.process(s);
                if TRACK_VOICE_FILT {
                    acc_q = self.quiescent_aa_filter.process(q);
                    for vi in 0..3 {
                        acc_vf[vi] = self.voice_aa_filters[vi].process(vf[vi]);
                    }
                }
            }
            (acc, acc_vf, acc_q)
        };
        let norm = 1.0f32 / (2047.0 * 255.0);
        let vdc = self.voice_dc;
        let voices = [
            ((self.last_voice[0] - vdc) * norm).clamp(-1.0, 1.0),
            ((self.last_voice[1] - vdc) * norm).clamp(-1.0, 1.0),
            ((self.last_voice[2] - vdc) * norm).clamp(-1.0, 1.0),
        ];
        (out, voices, v_filt, q_out)
    }

    #[inline]
    fn render_sample_with_voices(&mut self) -> (f32, [f32; 3]) {
        let (out, voices, _, _) = self.render_sample_with_voices_inner::<false, false>();
        (out, voices)
    }

    #[inline]
    fn apply_modulator_scope_taps(&self, voices: &mut [f32; 3]) {
        for vi in 0..3 {
            let next_vi = (vi + 1) % 3;
            let next_ctrl = self.regs[next_vi * 7 + 4];
            let next_needs_mod = (next_ctrl & 0x02) != 0 || (next_ctrl & 0x14) == 0x14;
            if next_needs_mod
                && self.voices[next_vi].env.output() > 0.0
                && (self.voices[vi].env.output() <= 0.0 || self.voices[vi].mix_gain <= 0.0)
            {
                voices[vi] = (self.last_raw_osc[vi] * 0.5).clamp(-1.0, 1.0);
            }
        }
    }

    /// Renders one output sample plus 3 pre-filter per-voice taps using true hardware cross-voice sync/ringmod.
    /// Silent or muted voices actively modulating their neighbor `(vi + 1) % 3` expose their live raw oscillator tap.
    #[inline]
    pub fn render_hw_sample_with_voices(&mut self) -> (f32, [f32; 3]) {
        let (out, mut voices, _, _) = self.render_sample_with_voices_inner::<true, false>();
        self.apply_modulator_scope_taps(&mut voices);
        (out, voices)
    }

    /// Renders one output sample, 3 pre-filter per-voice scope taps, and 3 post-filter/post-MV per-voice mix taps.
    #[inline]
    pub fn render_hw_sample_with_voices_and_filtered(&mut self) -> (f32, [f32; 3], [f32; 3]) {
        let (out, mut pre_voices, post_voices, _) =
            self.render_sample_with_voices_inner::<true, true>();
        self.apply_modulator_scope_taps(&mut pre_voices);
        (out, pre_voices, post_voices)
    }

    /// Renders one diagnostic sample with raw physical taps:
    /// `(chip_out, raw_pre_voices, post_solo_voices, quiescent_out)`.
    /// Unlike `render_hw_sample_with_voices*`, this does NOT inject synthetic modulator scope taps,
    /// so silent modulators (`env == 0` or `mix_gain == 0`) report `raw_pre_voices[vi] == 0.0`,
    /// and subtracts live `quiescent_out` from each positional voice filter output.
    #[inline]
    pub fn render_hw_sample_diagnostic(&mut self) -> (f32, [f32; 3], [f32; 3], f32) {
        let (out, pre_voices, raw_post_voices, q) =
            self.render_sample_with_voices_inner::<true, true>();
        let post_solo = [
            raw_post_voices[0] - q,
            raw_post_voices[1] - q,
            raw_post_voices[2] - q,
        ];
        (out, pre_voices, post_solo, q)
    }
}

#[inline]
pub(crate) fn genome_uses_mod_flag(g: &SidGenome) -> bool {
    if g.firstwave < 0xFE && (g.firstwave & 0x06) != 0 {
        return true;
    }
    let wl = (g.wt_len as usize).min(16);
    for i in 0..wl {
        let w = g.wt_wave[i];
        if (0x10..0xE0).contains(&w) && (w & 0x06) != 0 {
            return true;
        }
    }
    false
}

/// Renders a polyphonic/multi-channel SID note sequence across up to 3 stateful persistent
/// reSID-fp SID chips into interleaved stereo `f32` (`L0, R0, L1, R1, ...`).
pub fn render_sidfont_sequence_stereo(
    tiers: &[SidSequenceTier],
    layers: &[SequenceLayerSpec],
    notes: &[SidSequenceNote],
    total_sec: f32,
    is_6581: bool,
    multispeed: i32,
    aa_decimation: bool,
    sample_rate: u32,
) -> Vec<f32> {
    render_sidfont_sequence_stereo_with_voices(
        tiers,
        layers,
        notes,
        total_sec,
        is_6581,
        multispeed,
        aa_decimation,
        sample_rate,
    )
    .0
}

pub fn render_sidfont_sequence_stereo_with_voices(
    tiers: &[SidSequenceTier],
    layers: &[SequenceLayerSpec],
    notes: &[SidSequenceNote],
    total_sec: f32,
    is_6581: bool,
    multispeed: i32,
    aa_decimation: bool,
    sample_rate: u32,
) -> (Vec<f32>, Vec<Vec<i16>>) {
    let sr = sample_rate.max(8000);
    let out_frames = ((total_sec.max(0.05) as f64) * (sr as f64)).round().max(1.0) as usize;
    if tiers.is_empty() || layers.is_empty() || notes.is_empty() {
        return (vec![0.0f32; out_frames * 2], Vec::new());
    }

    let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
    let spf = renderer.samples_per_frame;
    let n_ticks = ((out_frames as f64) / (spf as f64)).ceil().max(1.0) as usize;
    let eff_fps = renderer.eff_fps;

    // Determine chip count across all referenced tiers (1..=3)
    let mut num_chips = 1usize;
    let mut valid_notes: Vec<(usize, usize, usize, &SidSequenceNote)> = Vec::new();
    for (orig_idx, n) in notes.iter().enumerate() {
        if n.tier_index < 0 || !n.start_sec.is_finite() || !n.gate_sec.is_finite() || n.gate_sec <= 0.0 {
            continue;
        }
        let t_idx = n.tier_index as usize;
        if t_idx >= tiers.len() {
            continue;
        }
        let tier = &tiers[t_idx];
        let lo = tier.layer_offset as usize;
        let lc = (tier.layer_count as usize).clamp(1, 3);
        if lo + lc > layers.len() {
            continue;
        }
        let same_chip = tier.is_same_chip != 0 || lc == 1;
        let tc = (tier.target_chip as usize).min(2);
        let needed_chips = if same_chip { tc + 1 } else { lc };
        if needed_chips > num_chips {
            num_chips = needed_chips;
        }
        let start_f = ((n.start_sec.max(0.0) as f64) * eff_fps).round() as isize;
        if start_f < 0 || (start_f as usize) >= n_ticks {
            continue;
        }
        valid_notes.push((start_f as usize, orig_idx, t_idx, n));
    }

    if valid_notes.is_empty() {
        return (vec![0.0f32; out_frames * 2], Vec::new());
    }
    valid_notes.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));

    // Voice slot allocation with channel affinity & LRU stealing
    struct AssignedNote {
        start_f: usize,
        seq_id: usize,
        tier_idx: usize,
        layer_count: usize,
        voices_per_chip: usize,
        target_chip: usize,
        same_chip: bool,
        primary_voice: usize,
        steal_end_f: [usize; 3], // per logical voice slot end (normally next note's start_f)
        next_hr_len: [usize; 3], // HR frames needed before next note on that slot
        next_hr_wipe: [bool; 3],
        midi_pitch: i32,
        gate_sec: f64,
        velocity_dyn: f64,
    }

    let hr_cap = ((0.034 * PAL_FPS * renderer.ms_scale).ceil() as usize).max(1);
    let mut slot_last_note: [Option<usize>; 3] = [None, None, None];
    let mut slot_gate_off_f: [usize; 3] = [0, 0, 0];
    let mut slot_last_seq: [usize; 3] = [0, 0, 0];
    let mut seq_counter = 1usize;

    let mut assigned: Vec<AssignedNote> = Vec::with_capacity(valid_notes.len());
    for &(start_f, _, t_idx, n) in &valid_notes {
        let tier = &tiers[t_idx];
        let lc = (tier.layer_count as usize).clamp(1, 3);
        let vp = (tier.voices_per_chip as usize).clamp(1, 3);
        let same_chip = tier.is_same_chip != 0 || lc == 1;
        let tc = if same_chip {
            (tier.target_chip as usize).min(2)
        } else {
            0
        };

        let primary_v = if vp >= 2 {
            0
        } else if (0..=2).contains(&n.channel) {
            n.channel as usize
        } else {
            // LRU voice selection: prefer released/idle slots first, else oldest active slot
            let mut best_v = 0usize;
            let mut best_released = false;
            let mut best_go = usize::MAX;
            let mut best_seq = usize::MAX;
            for v in 0..3 {
                let is_rel = slot_gate_off_f[v] <= start_f;
                let cmp_better = if slot_last_note[v].is_none() {
                    !best_released || best_go > 0 || v < best_v
                } else if is_rel != best_released {
                    is_rel
                } else {
                    (slot_last_seq[v], slot_gate_off_f[v]) < (best_seq, best_go)
                };
                if v == 0 || cmp_better {
                    best_v = v;
                    best_released = is_rel;
                    best_go = slot_gate_off_f[v];
                    best_seq = slot_last_seq[v];
                }
            }
            best_v
        };

        let first_layer = &layers[tier.layer_offset as usize];
        let next_gt = first_layer.genome.gatetimer;
        let need_hr = (next_gt & 0xC0) == 0;
        let hr_len = if need_hr { hr_cap } else { 0 };

        let cur_idx = assigned.len();
        let alloc_slots: Vec<usize> = if vp >= 2 {
            (0..vp).collect()
        } else {
            vec![primary_v]
        };

        let raw_gt = first_layer.genome.gatetimer;
        let raw_gate_f = (((n.gate_sec as f64) * eff_fps).round() as usize).max(3);
        let eff_gate_f = if (raw_gt & 0x40) != 0 {
            raw_gate_f
        } else {
            raw_gate_f.saturating_sub((raw_gt & 0x3F) as usize).max(2)
        };
        let gate_off_est = start_f + eff_gate_f;

        for &sv in &alloc_slots {
            if let Some(prev_idx) = slot_last_note[sv] {
                let prev = &mut assigned[prev_idx];
                if start_f < prev.steal_end_f[sv] {
                    prev.steal_end_f[sv] = start_f;
                    prev.next_hr_len[sv] = hr_len;
                    prev.next_hr_wipe[sv] = need_hr;
                }
            }
            slot_last_note[sv] = Some(cur_idx);
            slot_gate_off_f[sv] = gate_off_est;
            slot_last_seq[sv] = seq_counter;
        }
        seq_counter += 1;

        assigned.push(AssignedNote {
            start_f,
            seq_id: seq_counter - 1,
            tier_idx: t_idx,
            layer_count: lc,
            voices_per_chip: vp,
            target_chip: tc,
            same_chip,
            primary_voice: primary_v,
            steal_end_f: [n_ticks, n_ticks, n_ticks],
            next_hr_len: [0, 0, 0],
            next_hr_wipe: [false, false, false],
            midi_pitch: n.midi_pitch,
            gate_sec: n.gate_sec as f64,
            velocity_dyn: (n.velocity_dyn as f64).clamp(0.05, 1.5),
        });
    }

    // Build precomputed VoiceFrameSequence + FilterFrame per (assigned note, layer k)
    struct NoteLayerFrames {
        vf: VoiceFrameSequence,
        has_filter: bool,
        voice_bit: u8,
        f_cut: Vec<u8>,
        f_res: Vec<u8>,
        f_mode: Vec<u8>,
        uses_mod: bool,
        rm_ratio: f64,
        vol: u8,
    }

    let mut note_layers: Vec<Vec<NoteLayerFrames>> = Vec::with_capacity(assigned.len());
    for an in &assigned {
        let tier = &tiers[an.tier_idx];
        let lo = tier.layer_offset as usize;
        let max_end_f = if an.voices_per_chip >= 2 {
            an.steal_end_f[0..an.voices_per_chip].iter().copied().max().unwrap_or(n_ticks)
        } else {
            an.steal_end_f[an.primary_voice]
        };
        let span_f = max_end_f.saturating_sub(an.start_f).max(1);
        let min_sec = (span_f as f64) / eff_fps + 0.05;

        let mut per_chip = Vec::with_capacity(an.layer_count);
        for k in 0..an.layer_count {
            let lspec = &layers[lo + k];
            let vf = renderer.build_voice_frames(
                &lspec.genome,
                an.midi_pitch,
                an.gate_sec,
                an.velocity_dyn,
                an.voices_per_chip as i32,
                false,
                Some(min_sec),
                lspec.detune_cents,
            );
            let voice_bit = 1u8 << (lspec.genome.role_ch & 0x07);
            let has_filter = filter_is_active_for_voice_bit(&lspec.filter, voice_bit);
            let (f_cut, f_res, f_mode) = if has_filter {
                renderer.compute_filter_frames_raw(Some(&lspec.filter), span_f.max(vf.n_frames), an.midi_pitch)
            } else {
                (Vec::new(), Vec::new(), Vec::new())
            };
            let rm_ratio = if lspec.genome.ring_mod_ratio > 0.01 {
                lspec.genome.ring_mod_ratio as f64
            } else {
                1.0
            };
            per_chip.push(NoteLayerFrames {
                vf,
                has_filter,
                voice_bit,
                f_cut,
                f_res,
                f_mode,
                uses_mod: genome_uses_mod_flag(&lspec.genome),
                rm_ratio,
                vol: lspec.vol.clamp(1, 15),
            });
        }
        note_layers.push(per_chip);
    }

    // Active pointer tracking per tick across chips
    let mut chips: Vec<StatefulSidChip> = (0..num_chips)
        .map(|_| StatefulSidChip::new(is_6581, sr, aa_decimation))
        .collect();
    let mut chip_bufs: Vec<Vec<f32>> = vec![vec![0.0f32; out_frames]; num_chips];
    let mut voice_bufs: Vec<Vec<i16>> = vec![vec![0i16; out_frames]; num_chips * 3];
    let mut chip_vols: Vec<u8> = vec![15; num_chips];
    let mut chip_active: Vec<bool> = vec![false; num_chips];
    // Initialize chip_vols from the first note's layers so idle levels match
    if let Some(first_an) = assigned.first() {
        let lo = tiers[first_an.tier_idx].layer_offset as usize;
        if first_an.same_chip {
            let c = first_an.target_chip.min(num_chips - 1);
            chip_vols[c] = layers[lo].vol.clamp(1, 15);
        } else {
            for k in 0..first_an.layer_count.min(num_chips) {
                chip_vols[k] = layers[lo + k].vol.clamp(1, 15);
            }
        }
    }

    // Per-chip active note indices on each physical voice slot (0..3)
    #[derive(Clone, Copy)]
    struct ActiveSlotRef {
        note_idx: usize,
        layer_idx: usize,
        unison_role: u8, // 0 = main/1V, 1 = 2V/3V subvoice 1, 2 = 3V subvoice 2, 3 = silenced spare
    }
    let mut chip_slots: Vec<[Option<ActiveSlotRef>; 3]> = vec![[None, None, None]; num_chips];
    let mut next_note_cursor = 0usize;
    let mut out_sample_idx = 0usize;

    for tick in 0..n_ticks {
        while next_note_cursor < assigned.len() && assigned[next_note_cursor].start_f <= tick {
            let n_idx = next_note_cursor;
            next_note_cursor += 1;
            let an = &assigned[n_idx];
            if an.start_f != tick {
                continue;
            }
            for k in 0..an.layer_count {
                let uses_mod = note_layers[n_idx][k].uses_mod;
                let tc = an.target_chip.min(num_chips - 1);
                if an.same_chip && an.voices_per_chip >= 2 && an.layer_count >= 2 {
                    let slot_v = k.min(2);
                    chip_active[tc] = true;
                    chip_slots[tc][slot_v] = Some(ActiveSlotRef {
                        note_idx: n_idx,
                        layer_idx: k,
                        unison_role: 0,
                    });
                    if k == 0 {
                        chip_vols[tc] = note_layers[n_idx][0].vol;
                    }
                } else if an.same_chip && an.voices_per_chip >= 2 && k == 0 {
                    chip_active[tc] = true;
                    chip_vols[tc] = note_layers[n_idx][k].vol;
                    if uses_mod {
                        chip_slots[tc][0] = Some(ActiveSlotRef { note_idx: n_idx, layer_idx: 0, unison_role: 0 });
                        for sv in 1..an.voices_per_chip.min(3) {
                            chip_slots[tc][sv] = Some(ActiveSlotRef { note_idx: n_idx, layer_idx: 0, unison_role: 3 });
                        }
                    } else {
                        for sv in 0..an.voices_per_chip.min(3) {
                            chip_slots[tc][sv] = Some(ActiveSlotRef { note_idx: n_idx, layer_idx: 0, unison_role: sv as u8 });
                        }
                    }
                } else {
                    let c = if an.same_chip { tc } else { k.min(num_chips - 1) };
                    chip_active[c] = true;
                    chip_vols[c] = note_layers[n_idx][k].vol;
                    chip_slots[c][an.primary_voice] = Some(ActiveSlotRef {
                        note_idx: n_idx,
                        layer_idx: k,
                        unison_role: 0,
                    });
                    if !an.same_chip && an.voices_per_chip >= 2 && uses_mod {
                        let mod_sv = (an.primary_voice + 2) % 3;
                        chip_slots[c][mod_sv] = Some(ActiveSlotRef {
                            note_idx: n_idx,
                            layer_idx: k,
                            unison_role: 3,
                        });
                    }
                }
            }
        }

        // Update all chips' voices and shared filter for this tick
        for c_idx in 0..num_chips {
            let mut filt_mask = 0u8;
            let mut best_filt: Option<(usize, u8, u8, u8)> = None; // (seq_id, cut, res, mode)

            for sv in 0..3usize {
                if let Some(aref) = chip_slots[c_idx][sv] {
                    let an = &assigned[aref.note_idx];
                    let end_sv = an.steal_end_f[sv];
                    if tick >= end_sv {
                        chip_slots[c_idx][sv] = None;
                        chips[c_idx].write_voice_frame(sv, 0x00, 0, 0, 0x0800, 0x00, 0x00, false, 0.0);
                        continue;
                    }
                    if aref.unison_role == 3 {
                        chips[c_idx].write_voice_frame(sv, 0x00, 0, 0, 0x0800, 0x00, 0x00, false, 0.0);
                        continue;
                    }
                    let nl = &note_layers[aref.note_idx][aref.layer_idx];
                    let rel_f = tick - an.start_f;
                    let f_clamped = rel_f.min(nl.vf.n_frames.saturating_sub(1));

                    let mut ctrl = nl.vf.frame_ctrl[f_clamped];
                    let base_freq = nl.vf.frame_freq[f_clamped];
                    let base_pw = nl.vf.frame_pw[f_clamped];
                    let mut ad = nl.vf.frame_ad[f_clamped];
                    let mut sr_v = nl.vf.frame_sr[f_clamped];

                    // Apply Hard-Restart window if stolen on this slot soon
                    let hr_start = end_sv.saturating_sub(an.next_hr_len[sv]);
                    if an.next_hr_len[sv] > 0 && tick >= hr_start && tick < end_sv {
                        ctrl &= 0xFE;
                        if an.next_hr_wipe[sv] {
                            ad = 0x00;
                            sr_v = 0x00;
                        }
                    }

                    let (v_ctrl, v_freq, v_mod_freq, v_pw, v_use_mod, v_gain) = if aref.unison_role == 1 {
                        let f1 = ((base_freq as f64) * 1.0028).round().clamp(1.0, 65535.0) as u16;
                        let pw1 = (4096u16.saturating_sub(base_pw)).clamp(0x180, 0xE80);
                        let g1 = if an.voices_per_chip == 2 { 0.30 } else { 0.25 };
                        ((ctrl & 0x0F) | 0x40, f1, 0, pw1, false, g1)
                    } else if aref.unison_role == 2 {
                        let f2 = ((base_freq as f64) * 0.9975).round().clamp(1.0, 65535.0) as u16;
                        ((ctrl & 0x0F) | 0x10, f2, 0, base_pw, false, 0.15)
                    } else {
                        let g0 = if an.voices_per_chip >= 2 && !nl.uses_mod {
                            if an.voices_per_chip == 2 { 0.70 } else { 0.60 }
                        } else {
                            1.0
                        };
                        let need_m = nl.uses_mod && (ctrl & 0x06) != 0;
                        let has_sync = (ctrl & 0x02) != 0;
                        if has_sync {
                            let c_f = ((base_freq as f64) * nl.rm_ratio).round().clamp(1.0, 65535.0) as u16;
                            (ctrl, c_f, base_freq, base_pw, need_m, g0)
                        } else if need_m {
                            let m_f = ((base_freq as f64) * nl.rm_ratio).round().clamp(1.0, 65535.0) as u16;
                            (ctrl, base_freq, m_f, base_pw, true, g0)
                        } else {
                            (ctrl, base_freq, 0, base_pw, false, g0)
                        }
                    };

                    chips[c_idx].write_voice_frame(sv, v_ctrl, v_freq, v_mod_freq, v_pw, ad, sr_v, v_use_mod, v_gain);

                    if nl.has_filter {
                        let ff_idx = rel_f.min(nl.f_cut.len().saturating_sub(1));
                        if (nl.f_mode[ff_idx] & 0x80) != 0 && (nl.f_mode[ff_idx] & nl.voice_bit) != 0 {
                            filt_mask |= 1u8 << sv;
                            let replace = best_filt.map_or(true, |bf| an.seq_id >= bf.0);
                            if replace {
                                best_filt = Some((
                                    an.seq_id,
                                    nl.f_cut[ff_idx],
                                    nl.f_res[ff_idx],
                                    nl.f_mode[ff_idx],
                                ));
                            }
                        }
                    }
                }
            }

            if let Some((_, cut, res, fmode)) = best_filt {
                chips[c_idx].write_filter(filt_mask, cut, res, fmode);
            } else {
                chips[c_idx].write_filter(0, 0xFF, 0, 0x90);
            }

            let samp_end = (out_sample_idx + spf).min(out_frames);
            for si in out_sample_idx..samp_end {
                let (s, vs) = chips[c_idx].render_sample_with_voices();
                chip_bufs[c_idx][si] = s;
                let v_base = c_idx * 3;
                voice_bufs[v_base][si] = (vs[0] * 32767.0) as i16;
                voice_bufs[v_base + 1][si] = (vs[1] * 32767.0) as i16;
                voice_bufs[v_base + 2][si] = (vs[2] * 32767.0) as i16;
                for sv in 0..3 {
                    if chips[c_idx].voices[sv].use_mod {
                        let mod_sv = (sv + 2) % 3;
                        let is_silent_mod = chip_slots[c_idx][mod_sv].is_none()
                            || chip_slots[c_idx][mod_sv].is_some_and(|sr| sr.unison_role == 3);
                        if is_silent_mod {
                            let mw = chips[c_idx].voices[sv].mod_wave.output(0);
                            let norm_mw = ((mw - 2047.5) / 2047.5).clamp(-1.0, 1.0);
                            voice_bufs[v_base + mod_sv][si] = (norm_mw * 16383.0) as i16;
                        }
                    }
                }
            }
        }
        out_sample_idx = (out_sample_idx + spf).min(out_frames);
        if out_sample_idx >= out_frames {
            break;
        }
    }

    // Sustain-aware stereo panning matching render_cross_sid_mix_stereo
    let sust_start = ((0.15f64 * sr as f64).round() as usize).min(out_frames.saturating_mul(3) / 4);
    let mut sust_ratios = vec![0.0f32; num_chips];
    for k in 0..num_chips {
        let y = &chip_bufs[k];
        let tot_rms = (y.iter().map(|&v| v * v).sum::<f32>() / (y.len().max(1) as f32)).sqrt();
        let sust_rms = if y.len() > sust_start {
            (y[sust_start..].iter().map(|&v| v * v).sum::<f32>() / ((y.len() - sust_start) as f32)).sqrt()
        } else {
            0.0
        };
        sust_ratios[k] = if tot_rms > 1e-6 { sust_rms / tot_rms } else { 0.0 };
    }
    let is_accent = |idx: usize| -> bool { chip_vols[idx] <= 5 || sust_ratios[idx] < 0.25 };
    let mut pans = vec![0.0f32; num_chips];
    match num_chips {
        1 => pans[0] = 0.0,
        2 => {
            let (a0, a1) = (is_accent(0), is_accent(1));
            if !a0 && a1 {
                pans[0] = -0.15;
                pans[1] = 0.35;
            } else if a0 && !a1 {
                pans[0] = 0.35;
                pans[1] = -0.15;
            } else if a0 && a1 {
                pans[0] = -0.25;
                pans[1] = 0.25;
            } else {
                pans[0] = -0.65;
                pans[1] = 0.65;
            }
        }
        3 => {
            let active_count = chip_active.iter().filter(|&&a| a).count();
            if active_count <= 1 {
                // Single active SID in a 3-SID layout (e.g. SID 3 Center): keep exact mono center
                for p in pans.iter_mut() {
                    *p = 0.0;
                }
            } else if chip_active[0] && chip_active[1] && !chip_active[2] {
                pans[0] = -0.65;
                pans[1] = 0.65;
                pans[2] = 0.0;
            } else {
                let acc = [is_accent(0), is_accent(1), is_accent(2)];
                let n_acc = acc.iter().filter(|&&x| x).count();
                if n_acc == 1 {
                    let c_idx = acc.iter().position(|&x| x).unwrap_or(2);
                    pans[c_idx] = 0.0;
                    let mut side = -0.70f32;
                    for (i, p) in pans.iter_mut().enumerate() {
                        if i != c_idx {
                            *p = side;
                            side = 0.70;
                        }
                    }
                } else if n_acc == 2 {
                    let m_idx = acc.iter().position(|&x| !x).unwrap_or(2);
                    pans[m_idx] = 0.0;
                    let mut side = -0.45f32;
                    for (i, p) in pans.iter_mut().enumerate() {
                        if i != m_idx {
                            *p = side;
                            side = 0.45;
                        }
                    }
                } else {
                    // Matches VoiceScopeStrip 3-SID layout: SID 1 = Left, SID 2 = Right, SID 3 = Center
                    pans[0] = -0.70;
                    pans[1] = 0.70;
                    pans[2] = 0.0;
                }
            }
        }
        _ => {}
    }

    let total_gain: f32 = chip_vols
        .iter()
        .enumerate()
        .filter(|&(k, _)| chip_active[k])
        .map(|(_, &v)| layer_vol_to_gain(v))
        .sum::<f32>()
        .max(1e-6);
    let inv_gain = 1.0f32 / total_gain;
    let mut stereo = vec![0.0f32; out_frames * 2];
    for (k, y) in chip_bufs.into_iter().enumerate() {
        let pan = pans[k].clamp(-1.0, 1.0);
        let theta = (pan + 1.0) * (std::f32::consts::PI * 0.25);
        let layer_scale = layer_vol_to_gain(chip_vols[k]) * inv_gain;
        let gain_l = theta.cos() * layer_scale;
        let gain_r = theta.sin() * layer_scale;
        for i in 0..out_frames {
            let s = y[i];
            stereo[i * 2] += s * gain_l;
            stereo[i * 2 + 1] += s * gain_r;
        }
    }

    let mut peak = 0.0f32;
    for &v in &stereo {
        let av = v.abs();
        if av > peak {
            peak = av;
        }
    }
    if peak > 1.0 {
        let inv_p = 1.0 / peak;
        for v in &mut stereo {
            *v *= inv_p;
        }
    }
    (stereo, voice_bufs)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn filter_mask_zero_preserved_in_compute_and_apply_resid_fp() {
        for is_6581 in [false, true] {
            let renderer = FastGt2SidRenderer::new(44100, is_6581, 1);
            let mut g = SidGenome::default();
            g.firstwave = 0x21;
            g.wt_len = 1;
            g.wt_wave[0] = 0x21;
            g.wt_note[0] = 0x00;

            let (dry, n_frames, has_t0, _) =
                renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                    &g, 60, 0.25, 1.0, 1, false, 0.0, false, None, None,
                );
            let unfiltered = renderer.apply_filter_to_dry_ex(
                &dry, n_frames, has_t0, None, 0, false, false, 60,
            );

            // 1. FTBL with explicit 0x0 voice mask even when filt_voice_mask is non-zero (0x01)
            // Use HP mode (0xC0) at high cutoff (0xF0) so filtering strongly attenuates the 261 Hz sawtooth.
            let mut fs_ftbl_zero = FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: 0xF0,
                filt_res: 0x08,
                filt_voice_mask: 0x01,
                ft_len: 2,
                ft_loop: -1,
                ..Default::default()
            };
            fs_ftbl_zero.ft_l[0] = 0xC0;
            fs_ftbl_zero.ft_r[0] = 0x80; // res=8, mask=0x00
            fs_ftbl_zero.ft_l[1] = 0x00;
            fs_ftbl_zero.ft_r[1] = 0xF0;

            let (_, _, fmodes) = renderer.compute_filter_frames_raw(Some(&fs_ftbl_zero), 4, 60);
            assert!(
                fmodes.iter().all(|&m| (m & 0x0F) == 0x00),
                "compute_filter_frames_raw must preserve ft_r & 0x0F == 0, got {fmodes:?}"
            );

            let masked_zero = renderer.apply_filter_to_dry_ex(
                &dry, n_frames, has_t0, Some(&fs_ftbl_zero), 0, false, false, 60,
            );
            if !is_6581 {
                let max_diff_ftbl: f32 = unfiltered
                    .iter()
                    .zip(masked_zero.iter())
                    .map(|(a, b)| (a - b).abs())
                    .fold(0.0f32, f32::max);
                assert!(
                    max_diff_ftbl < 1e-4,
                    "8580 FTBL mask 0x00 must match unfiltered (max_diff={max_diff_ftbl})"
                );
            } else {
                // On 6581, mode=HP with mask=0x00 still models intermixing_leaks from vf,
                // but does NOT high-pass attenuate the voice (unlike mask=0x01 at cutoff 0xF0).
                let mut fs_ftbl_one = fs_ftbl_zero;
                fs_ftbl_one.ft_r[0] = 0x81; // res=8, mask=0x01
                let masked_one = renderer.apply_filter_to_dry_ex(
                    &dry, n_frames, has_t0, Some(&fs_ftbl_one), 0, false, false, 60,
                );
                let rms = |buf: &[f32]| -> f32 {
                    (buf.iter().map(|&x| x * x).sum::<f32>() / buf.len().max(1) as f32).sqrt()
                };
                let rms_unfilt = rms(&unfiltered);
                let rms_zero = rms(&masked_zero);
                let rms_one = rms(&masked_one);
                assert!(
                    (rms_zero - rms_unfilt).abs() < 0.05 && rms_zero > rms_one * 1.5,
                    "6581 FTBL mask 0x00 must bypass HP cutoff (unfilt={rms_unfilt:.4}, zero={rms_zero:.4}, filtered={rms_one:.4})"
                );
            }

            // 2. Static filt_voice_mask == 0x00 must also preserve 0x00 in compute_filter_frames_raw
            let fs_static_zero = FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: 0x10,
                filt_res: 0x08,
                filt_voice_mask: 0x00,
                ..Default::default()
            };
            let (_, _, static_fmodes) = renderer.compute_filter_frames_raw(Some(&fs_static_zero), 4, 60);
            assert!(
                static_fmodes.iter().all(|&m| (m & 0x0F) == 0x00),
                "compute_filter_frames_raw must preserve filt_voice_mask == 0, got {static_fmodes:?}"
            );
        }
    }

    #[test]
    fn pt_len_nonzero_runs_pulse_exec_and_init_pw_in_frames_and_sequence() {
        let renderer = FastGt2SidRenderer::new(44100, false, 1);
        let mut g = SidGenome {
            ad: 0x00,
            sr: 0xF0,
            firstwave: 0x09,
            pt_init: 0x0700,
            wt_len: 2,
            wt_loop: -1,
            pt_len: 3,
            pt_loop: 1,
            ..Default::default()
        };
        // WTBL starts on triangle, then switches to pulse via $F7 0x41
        g.wt_wave[0] = 0x11;
        g.wt_note[0] = 0x00;
        g.wt_wave[1] = 0xF7;
        g.wt_note[1] = 0x41;
        // PTBL: row 0 sets 0x0240 (1 frame), row 1 ramps +0x20 for 2 ticks
        g.pt_l[0] = 0x82;
        g.pt_r[0] = 0x40;
        g.pt_l[1] = 0x02;
        g.pt_r[1] = 0x20;
        g.pt_l[2] = 0x02;
        g.pt_r[2] = 0xE0;

        let vf = renderer.build_voice_frames_ex(&g, 60, 0.30, 1.0, 1, false, None, None, 0.0);
        assert_eq!(vf.frame_pw[0], 0x0240, "build_voice_frames_ex must initialize PW from pt_l[0]/pt_r[0]");
        assert_eq!(vf.frame_pw[1], 0x0240, "frame 1 executes PTBL row 0 (0x82 0x40)");
        assert_eq!(vf.frame_pw[2], 0x0260, "frame 2 must step PTBL row 1 (+0x20) when pt_len > 0");
        assert_eq!(vf.frame_pw[3], 0x0280);

        // synthesize_channel_sequence_dry must also initialize from pt_l[0]/pt_r[0] and step PTBL
        // (verified by comparing against identical genome with static pt_init=0x0700 & pt_len=0)
        let mut g_static = g;
        g_static.pt_len = 0;
        let seq_pt = renderer.synthesize_channel_sequence_dry(&[(0.0, 0.25, &g, 60, 1.0)], 0.30);
        let seq_static = renderer.synthesize_channel_sequence_dry(&[(0.0, 0.25, &g_static, 60, 1.0)], 0.30);
        let diff_rms = (seq_pt
            .iter()
            .zip(seq_static.iter())
            .map(|(a, b)| (a - b) * (a - b))
            .sum::<f32>()
            / seq_pt.len() as f32)
            .sqrt();
        assert!(
            diff_rms > 0.01,
            "sequence dry render with pt_len > 0 must use PTBL PW instead of static pt_init (diff_rms={diff_rms})"
        );
    }

    #[test]
    fn vibrato_check_requires_valid_cmp_and_shift_when_has_vib_zero() {
        let renderer = FastGt2SidRenderer::new(44100, false, 1);
        let mut g = SidGenome {
            firstwave: 0x41,
            has_vib: 0,
            vibdelay: 2,
            vib_cmp: 0,
            vib_shift: 0,
            wt_len: 1,
            ..Default::default()
        };
        g.wt_wave[0] = 0x41;
        g.wt_note[0] = 0x00;

        let vf = renderer.build_voice_frames_ex(&g, 60, 0.30, 1.0, 1, false, None, None, 0.0);
        let f0 = vf.frame_freq[0];
        assert!(
            vf.frame_freq.iter().all(|&f| f == f0),
            "leftover vibdelay with has_vib=0 and zero vib_cmp/vib_shift must not modulate pitch"
        );
    }

    #[test]
    fn sequence_render_respects_per_voice_ftbl_mask() {
        let mut g = SidGenome::default();
        g.role_ch = 0; // voice_bit = 0x01
        g.firstwave = 0x21;
        g.wt_len = 1;
        g.wt_wave[0] = 0x21;
        g.wt_note[0] = 0x00;

        let mut fs_other_voice = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0xF0,
            filt_res: 0x08,
            filt_voice_mask: 0x01,
            ft_len: 2,
            ft_loop: -1,
            ..Default::default()
        };
        fs_other_voice.ft_l[0] = 0xC0;
        fs_other_voice.ft_r[0] = 0x82; // res=8, mask=0x02 (voice 2 only, NOT role_ch 0)
        fs_other_voice.ft_l[1] = 0x00;
        fs_other_voice.ft_r[1] = 0xF0;

        let mut fs_this_voice = fs_other_voice;
        fs_this_voice.ft_r[0] = 0x81; // res=8, mask=0x01 (voice 1)

        let tier = SidSequenceTier {
            layer_offset: 0,
            layer_count: 1,
            voices_per_chip: 1,
            target_chip: 0,
            is_same_chip: 1,
            _pad: 0,
        };
        let note = SidSequenceNote {
            start_sec: 0.0,
            gate_sec: 0.25,
            midi_pitch: 60,
            velocity_dyn: 1.0,
            channel: 0,
            tier_index: 0,
        };
        let render = |f: FilterSpec| {
            let layer = SequenceLayerSpec {
                genome: g,
                filter: f,
                detune_cents: 0.0,
                vol: 15,
            };
            render_sidfont_sequence_stereo_with_voices(
                &[tier], &[layer], &[note], 0.30, false, 1, false, 44100,
            )
            .0
        };

        let wav_unfilt = render(FilterSpec::default());
        let wav_other = render(fs_other_voice);
        let wav_this = render(fs_this_voice);

        let max_diff_unfilt = wav_unfilt
            .iter()
            .zip(wav_other.iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0.0f32, f32::max);
        let max_diff_filt = wav_this
            .iter()
            .zip(wav_other.iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0.0f32, f32::max);

        assert!(
            max_diff_unfilt < 1e-4,
            "sequence render with FTBL mask 0x02 for role_ch 0 must bypass filter (diff={max_diff_unfilt})"
        );
        assert!(
            max_diff_filt > 0.05,
            "sequence render with FTBL mask 0x02 must differ from active HP mask 0x01 (diff={max_diff_filt})"
        );
    }
}
