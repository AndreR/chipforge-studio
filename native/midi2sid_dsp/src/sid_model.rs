use rand::rngs::SmallRng;
use rand::{Rng, SeedableRng};
use std::f64::consts::PI;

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
    pub _pad: u8,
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
            _pad: 0,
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

pub fn gt2_cutoff_byte_to_hz(cutoff_byte: f64, is_6581: bool) -> f64 {
    let c = cutoff_byte.clamp(0.0, 255.0);
    let fc11 = (c * 8.0).min(2047.0) as f32;
    let (xs, ys): (&[f32], &[f32]) = if is_6581 {
        (&RESID_6581_FC, &RESID_6581_HZ)
    } else {
        (&RESID_8580_FC, &RESID_8580_HZ)
    };
    if fc11 <= xs[0] {
        return ys[0] as f64;
    }
    let last = xs.len() - 1;
    if fc11 >= xs[last] {
        return ys[last] as f64;
    }
    for i in 0..last {
        if fc11 >= xs[i] && fc11 <= xs[i + 1] {
            let denom = xs[i + 1] - xs[i];
            if denom <= 0.0 {
                return ys[i] as f64;
            }
            let t = (fc11 - xs[i]) / denom;
            return (ys[i] + t * (ys[i + 1] - ys[i])) as f64;
        }
    }
    ys[last] as f64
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
    let pw_init_hi: i32 = if has_comb_pulse { 0x0760 } else { 0x08C0 };
    let att_pw_hi: i32 = if has_comb_pulse { 0x07A0 } else { 0x0A00 };
    let lfo_pw_hi: i32 = if has_comb_pulse { 0x07E0 } else { 0x0E40 };

    let pw = (g.pt_init as i32).clamp(0x0200, pw_init_hi);
    let mut att_t = (g.pt_att_ticks as i32).clamp(0, 127);
    let mut att_d = (g.pt_att_delta as i32).clamp(-32, 32);
    let base_lfo_pw = if att_t > 0 && att_d != 0 {
        let end_pw = pw + att_t * att_d;
        if end_pw < 0x01C0 {
            att_d = ((0x01C0 - pw) / att_t.max(1)).max(-32);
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
        if start < n && g.wt_wave[start] > 0x0F {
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

pub struct FastGt2SidRenderer {
    pub sr: u32,
    pub is_6581: bool,
    pub multispeed: i32,
    pub ms_scale: f64,
    pub eff_fps: f64,
    pub samples_per_frame: usize,
    noise_lut: Vec<f32>,
    dc_b: [f64; 2],
    dc_a: [f64; 2],
    resid_p_t: &'static [u8],
    resid_ps: &'static [u8],
    resid_st: &'static [u8],
    resid_pst: &'static [u8],
}

impl FastGt2SidRenderer {
    pub fn new(sample_rate: u32, is_6581: bool, multispeed: i32) -> Self {
        let sr = sample_rate.max(8000);
        let ms = multispeed.clamp(0, 16);
        let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
        let eff_fps = PAL_FPS * ms_scale;
        let samples_per_frame = ((sr as f64 / eff_fps).round() as usize).max(16);

        let mut rng = SmallRng::seed_from_u64(6581);
        let mut noise_lut = Vec::with_capacity(65536);
        for _ in 0..65536 {
            noise_lut.push(rng.gen_range(0.0f32..4095.0f32));
        }

        let w_dc = 2.0 * PI * 16.0 / (sr as f64);
        let r_dc = 1.0 - w_dc;
        let dc_b = [1.0, -1.0];
        let dc_a = [1.0, -r_dc];

        let base_off = if is_6581 { 4 * 4096 } else { 0 };
        let (resid_p_t, resid_ps, resid_st, resid_pst) = if RESID_WAVETABLES.len() >= 8 * 4096 {
            (
                &RESID_WAVETABLES[base_off..base_off + 4096],
                &RESID_WAVETABLES[base_off + 4096..base_off + 2 * 4096],
                &RESID_WAVETABLES[base_off + 2 * 4096..base_off + 3 * 4096],
                &RESID_WAVETABLES[base_off + 3 * 4096..base_off + 4 * 4096],
            )
        } else {
            (&[] as &[u8], &[] as &[u8], &[] as &[u8], &[] as &[u8])
        };

        Self {
            sr,
            is_6581,
            multispeed: ms,
            ms_scale,
            eff_fps,
            samples_per_frame,
            noise_lut,
            dc_b,
            dc_a,
            resid_p_t,
            resid_ps,
            resid_st,
            resid_pst,
        }
    }

    fn build_temp_ptbl(&self, genome: &SidGenome) -> (Vec<u8>, Vec<u8>) {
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

    fn build_temp_ftbl(&self, fs: &FilterSpec) -> (Vec<u8>, Vec<u8>) {
        if fs.filt_enabled == 0 {
            return (Vec::new(), Vec::new());
        }
        let mut ft_l = Vec::with_capacity(8);
        let mut ft_r = Vec::with_capacity(8);
        let mut f_mode = fs.filt_mode & 0xF0;
        if !matches!(f_mode, 0x90 | 0xA0 | 0xB0 | 0xC0) {
            f_mode = 0x90;
        }
        let f_res = fs.filt_res.min(15);
        let mut f_mask = fs.filt_voice_mask & 0x07;
        if f_mask == 0 {
            f_mask = 0x03;
        }
        let cut_floor: u8 = if self.is_6581 { 0x34 } else { 0x0C };
        let f_cut = fs.filt_cutoff.clamp(cut_floor, 0xF4);

        ft_l.push(f_mode);
        ft_r.push((f_res << 4) | f_mask);
        ft_l.push(0x00);
        ft_r.push(f_cut);

        if fs.filt_env_ticks > 0 && fs.filt_env_step != 0 {
            return (
                vec![
                    0x80 | (f_mode & 0x70),
                    0x00,
                    fs.filt_env_ticks.clamp(1, 127) & 0x7F,
                    0x00,
                    0xFF,
                ],
                vec![
                    ((f_res & 0x0F) << 4) | (f_mask & 0x07),
                    fs.filt_env_start,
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

    #[inline]
    fn svf_params_sid(&self, fc_hz: f64, res_val: f64, sr_eff: f64) -> (f64, f64, f64, f64, f64) {
        let fc = fc_hz.clamp(35.0, sr_eff * 0.44);
        let r_norm = res_val.clamp(0.0, 15.0) / 15.0;
        let q = if self.is_6581 {
            0.707 + 2.5 * r_norm.powf(1.3)
        } else {
            0.707 / (1.0 - 0.905 * r_norm.powf(0.85)).max(0.095)
        };
        let g = (PI * fc / sr_eff).tan();
        let k = 1.0 / q;
        let a1 = 1.0 / (1.0 + g * (g + k));
        let a2 = g * a1;
        let a3 = g * a2;
        (g, k, a1, a2, a3)
    }

    fn biquad_coeffs_sid(&self, fc_hz: f64, res_val: f64, fmode: u8, sr_eff: f64) -> ([f64; 3], [f64; 3]) {
        let (g, k, a1_svf, a2_svf, a3_svf) = self.svf_params_sid(fc_hz, res_val, sr_eff);
        let a1 = 2.0 * (g * g - 1.0) * a1_svf;
        let a2 = (1.0 - g * k + g * g) * a1_svf;
        let b = match fmode {
            0xA0 => [a2_svf, 0.0, -a2_svf],
            0xC0 => [a1_svf, -2.0 * a1_svf, a1_svf],
            0xB0 => [a3_svf - a2_svf, 2.0 * a3_svf, a3_svf + a2_svf],
            _ => [a3_svf, 2.0 * a3_svf, a3_svf],
        };
        (b, [1.0, a1, a2])
    }

    fn compute_filter_frames(&self, fs: Option<&FilterSpec>, n_frames: usize) -> (Vec<f32>, Vec<f32>, Vec<u8>) {
        let fs = match fs {
            Some(f) if f.filt_enabled != 0 => f,
            _ => {
                return (
                    vec![12500.0; n_frames],
                    vec![0.0; n_frames],
                    vec![0x90; n_frames],
                );
            }
        };

        let mut f_mode = fs.filt_mode & 0xF0;
        if !matches!(f_mode, 0x90 | 0xA0 | 0xB0 | 0xC0) {
            f_mode = 0x90;
        }
        let f_res = fs.filt_res.min(15);
        let cut_floor: u8 = if self.is_6581 { 0x34 } else { 0x0C };
        let f_cut = fs.filt_cutoff.clamp(cut_floor, 0xF4);

        if fs.filt_env_ticks > 0 && fs.filt_env_step != 0 {
            let env_start = fs.filt_env_start as i32;
            let env_step = fs.filt_env_step as i32;
            let sweep_n = (fs.filt_env_ticks as usize).clamp(1, 127).min(n_frames);
            let mut frame_fc_hz = vec![gt2_cutoff_byte_to_hz(f_cut as f64, self.is_6581) as f32; n_frames];
            for f in 0..sweep_n {
                let cb = (env_start + (f as i32) * env_step).clamp(0, 255);
                frame_fc_hz[f] = gt2_cutoff_byte_to_hz(cb as f64, self.is_6581) as f32;
            }
            return (
                frame_fc_hz,
                vec![f_res as f32; n_frames],
                vec![f_mode; n_frames],
            );
        }

        if (fs.filt_env_ticks == 0 || fs.filt_env_delta == 0)
            && (fs.filt_lfo_ticks == 0 || fs.filt_lfo_speed == 0)
        {
            let fc_hz = gt2_cutoff_byte_to_hz(f_cut as f64, self.is_6581) as f32;
            return (
                vec![fc_hz; n_frames],
                vec![f_res as f32; n_frames],
                vec![f_mode; n_frames],
            );
        }

        let (ft_l, ft_r) = self.build_temp_ftbl(fs);
        let mut c_ft_ptr: usize = if !ft_l.is_empty() { 1 } else { 0 };
        let mut c_filttime: u8 = 0;
        let mut c_filt_cutoff: u8 = f_cut;
        let mut c_filt_res: u8 = f_res;
        let mut c_filt_mode: u8 = f_mode;

        let mut frame_fc_hz = Vec::with_capacity(n_frames);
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
                            c_filt_mode = b_l & 0xF0;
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
            frame_fc_hz.push(gt2_cutoff_byte_to_hz(c_filt_cutoff as f64, self.is_6581) as f32);
            frame_res.push(c_filt_res as f32);
            frame_fmode.push(c_filt_mode);
        }
        (frame_fc_hz, frame_res, frame_fmode)
    }

    fn apply_time_varying_sid_filter(
        &self,
        input: &[f32],
        frame_fc_hz: &[f32],
        frame_res: &[f32],
        frame_fmode: &[u8],
    ) -> Vec<f32> {
        let n = input.len();
        if n == 0 {
            return Vec::new();
        }
        let fc0 = frame_fc_hz[0];
        let res0 = frame_res[0];
        let fm0 = frame_fmode[0];
        let is_static = frame_fc_hz.iter().all(|&v| v == fc0)
            && frame_res.iter().all(|&v| v == res0)
            && frame_fmode.iter().all(|&v| v == fm0);

        let mut y = vec![0.0f64; n];

        if is_static {
            if n >= 2 {
                // 2x oversampled static path
                let (b, a) = self.biquad_coeffs_sid(fc0 as f64, res0 as f64, fm0, (self.sr * 2) as f64);
                let b0 = b[0];
                let b1 = b[1];
                let b2 = b[2];
                let a1 = a[1];
                let a2 = a[2];
                let mut z0 = 0.0f64;
                let mut z1 = 0.0f64;
                for i in 0..n {
                    let x0 = input[i] as f64;
                    let y0 = b0 * x0 + z0;
                    z0 = b1 * x0 - a1 * y0 + z1;
                    z1 = b2 * x0 - a2 * y0;
                    y[i] = y0;

                    let x1 = if i + 1 < n {
                        0.5 * (x0 + input[i + 1] as f64)
                    } else {
                        x0
                    };
                    let y1 = b0 * x1 + z0;
                    z0 = b1 * x1 - a1 * y1 + z1;
                    z1 = b2 * x1 - a2 * y1;
                }
            } else {
                let (b, a) = self.biquad_coeffs_sid(fc0 as f64, res0 as f64, fm0, self.sr as f64);
                y[0] = b[0] * (input[0] as f64);
                let _ = a;
            }
        } else {
            let spf = self.samples_per_frame;
            let n_frames = frame_fc_hz.len();
            let mut ic1eq = 0.0f64;
            let mut ic2eq = 0.0f64;
            for f in 0..n_frames {
                let s0 = f * spf;
                if s0 >= n {
                    break;
                }
                let s1 = if f == n_frames - 1 { n } else { (s0 + spf).min(n) };
                let (_, k, a1_svf, a2_svf, a3_svf) =
                    self.svf_params_sid(frame_fc_hz[f] as f64, frame_res[f] as f64, self.sr as f64);
                let fm = frame_fmode[f];
                for i in s0..s1 {
                    let v0 = input[i] as f64;
                    let v3 = v0 - ic2eq;
                    let v1_s = a1_svf * ic1eq + a2_svf * v3;
                    let v2_s = ic2eq + a2_svf * ic1eq + a3_svf * v3;
                    ic1eq = 2.0 * v1_s - ic1eq;
                    ic2eq = 2.0 * v2_s - ic2eq;
                    y[i] = match fm {
                        0xA0 => v1_s,
                        0xC0 => v0 - k * v1_s - v2_s,
                        0xB0 => v2_s - v1_s,
                        _ => v2_s,
                    };
                }
            }
        }

        let mean_res: f64 = frame_res.iter().map(|&v| v as f64).sum::<f64>() / (frame_res.len().max(1) as f64);
        let drive = if self.is_6581 {
            0.45 + 0.08 * mean_res
        } else {
            0.14 + 0.08 * mean_res
        };
        let mut out = vec![0.0f32; n];
        if drive >= 1e-3 {
            let inv_drive = 1.0 / drive;
            for i in 0..n {
                out[i] = ((y[i] * drive).tanh() * inv_drive) as f32;
            }
        } else {
            for i in 0..n {
                out[i] = y[i] as f32;
            }
        }
        out
    }

    #[inline]
    fn polyblep(phase: f64, dt: f64) -> f64 {
        if dt <= 1e-9 {
            return 0.0;
        }
        if phase < dt {
            let t = phase / dt;
            t + t - t * t - 1.0
        } else if phase > 1.0 - dt {
            let t = (phase - 1.0) / dt;
            t * t + t + t + 1.0
        } else {
            0.0
        }
    }

    fn simulate_sid_adsr(
        &self,
        frame_ctrl: &[u8],
        frame_sr: &[u8],
        ad_byte: u8,
        n_samples: usize,
    ) -> Vec<f32> {
        let frame_ad = vec![ad_byte; frame_ctrl.len()];
        self.simulate_sid_adsr_frames(frame_ctrl, frame_sr, &frame_ad, n_samples)
    }

    fn simulate_sid_adsr_frames(
        &self,
        frame_ctrl: &[u8],
        frame_sr: &[u8],
        frame_ad: &[u8],
        n_samples: usize,
    ) -> Vec<f32> {
        let n_frames = frame_ctrl.len();
        let sub_per_frame = ((20.0 * PAL_FPS / self.eff_fps.max(1.0)).round() as usize).max(4);
        let n_steps = n_frames * sub_per_frame;
        let cycles_per_step = 985248.4 / (self.eff_fps * (sub_per_frame as f64));

        let mut env_coarse = vec![0.0f32; n_steps];
        let mut state = 2u8; // 0=Attack, 1=Decay/Sustain, 2=Release
        let mut counter = 0.0f64;
        let mut prev_gate = false;
        let mut accum = 0.0f64;

        for f in 0..n_frames {
            let gate = (frame_ctrl[f] & 0x01) != 0;
            let ad_b = frame_ad[f];
            let att_period = SID_RATE_PERIODS[((ad_b >> 4) & 0x0F) as usize];
            let dec_period = SID_RATE_PERIODS[(ad_b & 0x0F) as usize];
            let sr_b = frame_sr[f];
            let sus_level = (((sr_b >> 4) & 0x0F) as f64) * 17.0;
            let rel_period = SID_RATE_PERIODS[(sr_b & 0x0F) as usize];
            if gate && !prev_gate {
                state = 0;
                accum = 0.0;
            } else if !gate && prev_gate {
                state = 2;
            }
            prev_gate = gate;

            let base_idx = f * sub_per_frame;
            for s in 0..sub_per_frame {
                if state == 0 {
                    let steps_adv = (accum + cycles_per_step) / att_period;
                    let inc = steps_adv.floor();
                    accum = (steps_adv - inc) * att_period;
                    counter += inc;
                    if counter >= 255.0 {
                        counter = 255.0;
                        state = 1;
                        accum = 0.0;
                    }
                } else if state == 1 {
                    if counter > sus_level {
                        let exp_mul = if counter > 93.0 {
                            1.0
                        } else if counter > 54.0 {
                            2.0
                        } else if counter > 26.0 {
                            4.0
                        } else if counter > 14.0 {
                            8.0
                        } else if counter > 6.0 {
                            16.0
                        } else {
                            30.0
                        };
                        let eff_p = dec_period * exp_mul;
                        let steps_adv = (accum + cycles_per_step) / eff_p;
                        let dec = steps_adv.floor();
                        accum = (steps_adv - dec) * eff_p;
                        counter = (counter - dec).max(sus_level);
                    }
                } else if counter > 0.0 {
                    let exp_mul = if counter > 93.0 {
                        1.0
                    } else if counter > 54.0 {
                        2.0
                    } else if counter > 26.0 {
                        4.0
                    } else if counter > 14.0 {
                        8.0
                    } else if counter > 6.0 {
                        16.0
                    } else {
                        30.0
                    };
                    let eff_p = rel_period * exp_mul;
                    let steps_adv = (accum + cycles_per_step) / eff_p;
                    let dec = steps_adv.floor();
                    accum = (steps_adv - dec) * eff_p;
                    counter = (counter - dec).max(0.0);
                }
                env_coarse[base_idx + s] = (counter / 255.0) as f32;
            }
        }

        // Upsample 1 kHz envelope smoothly to audio sample rate
        let mut env = vec![0.0f32; n_samples];
        if n_steps <= 1 || n_samples <= 1 {
            if !env_coarse.is_empty() && !env.is_empty() {
                env.fill(env_coarse[0]);
            }
            return env;
        }
        let scale = (n_steps - 1) as f64 / (n_samples - 1) as f64;
        for i in 0..n_samples {
            let pos = (i as f64) * scale;
            let idx = (pos.floor() as usize).min(n_steps - 2);
            let frac = (pos - idx as f64) as f32;
            env[i] = env_coarse[idx] + frac * (env_coarse[idx + 1] - env_coarse[idx]);
        }
        env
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
        let total_sec = gate_sec + 0.45;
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
        let spf = self.samples_per_frame;
        let n_samples = n_frames * spf;

        let wt_len = (genome.wt_len as usize).min(16);
        let wt_loop: Option<usize> = if genome.wt_loop >= 0 && (genome.wt_loop as usize) < wt_len {
            Some(genome.wt_loop as usize)
        } else {
            None
        };

        let c_note = (midi_pitch - 12).clamp(0, 95);
        let mut c_lastnote = c_note;
        let mut c_freq: i32 = gt2_note_to_freq_word(c_note) as i32;
        let mut c_pulse: i32 = (genome.pt_init & 0x0FFF) as i32;
        let mut c_pulsetime: u8 = 0;
        let mut c_pt_ptr: usize = 1;
        let mut c_wt_ptr: usize = 1;
        let mut c_wavetime: u8 = 0;

        let mut c_vibdelay = genome.vibdelay;
        let vib_cmp = (genome.vib_cmp & 0xFE).max(2);
        let vib_shift = genome.vib_shift.clamp(2, 7);
        let c_has_stbl = c_vibdelay > 0 || genome.has_vib != 0;
        let mut c_vibtime: u8 = 0;
        let mut c_porta_speed: i32 = 0;

        let init_wt_wave = if wt_len > 0 && (0x10..0xF0).contains(&genome.wt_wave[0]) {
            genome.wt_wave[0]
        } else {
            0x41
        };
        let mut c_wave = if firstwave >= 0xFE || firstwave == 0 {
            init_wt_wave
        } else {
            firstwave
        };
        let mut c_gate: u8 = 0xFF;
        let run_pulse_exec = genome_uses_pulse(genome)
            || ((0x40..0xE0).contains(&init_wt_wave) && (init_wt_wave & 0x40) != 0)
            || voices_mode >= 2;
        let (pt_l, pt_r) = if run_pulse_exec {
            self.build_temp_ptbl(genome)
        } else {
            (Vec::new(), Vec::new())
        };

        let base_s_idx = ((genome.sr >> 4) & 0x0F) as i32;
        let base_r_idx = genome.sr & 0x0F;
        let min_s_floor = if base_s_idx >= 2 { (base_s_idx / 2).clamp(1, 4) } else { 0 };
        let scaled_s_idx = ((base_s_idx as f64 * velocity_dyn + 0.5).floor() as i32)
            .min(base_s_idx)
            .max(min_s_floor);
        let mut c_sr: u8 = ((scaled_s_idx as u8) << 4) | base_r_idx;

        let mut frame_ctrl = vec![0u8; n_frames];
        let mut frame_hz = vec![0.0f32; n_frames];
        let mut frame_pw = if run_pulse_exec { Some(vec![0.0f32; n_frames]) } else { None };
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
                    frame_hz[f] = ((c_freq as f64) * PAL_SID_FREQ_SCALE)
                        .clamp(20.0, self.sr as f64 * 0.45) as f32;
                    if let Some(ref mut fpw) = frame_pw {
                        fpw[f] = (c_pulse & 0x0FFF) as f32 / 4096.0;
                    }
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
                    } else if cmd_num == 0x06 {
                        c_sr = note_b;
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

            // --- TICKNEFFECTS ---
            if !skip_tickn_effects {
                if c_porta_speed != 0 {
                    c_freq = (c_freq + c_porta_speed).clamp(0, 0xFFFF);
                } else if c_has_stbl {
                    if c_vibdelay > 0 {
                        c_vibdelay -= 1;
                    } else {
                        let next_ln = (c_lastnote + 1).min(95);
                        let speed = ((gt2_note_to_freq_word(next_ln) as i32
                            - gt2_note_to_freq_word(c_lastnote) as i32)
                            >> vib_shift) as i32;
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
            frame_hz[f] = ((c_freq as f64) * PAL_SID_FREQ_SCALE)
                .clamp(20.0, self.sr as f64 * 0.45) as f32;
            if let Some(ref mut fpw) = frame_pw {
                fpw[f] = (c_pulse & 0x0FFF) as f32 / 4096.0;
            }
            frame_sr[f] = c_sr;
        }

        let osc_out = self.synthesize_oscillator_from_frames(
            &frame_ctrl,
            &frame_hz,
            frame_pw.as_deref(),
            n_samples,
            spf,
            voices_mode,
            genome.ring_mod_ratio as f64,
        );
        let env = self.simulate_sid_adsr(&frame_ctrl, &frame_sr, genome.ad, n_samples);
        let mut env_peak = 0.0f32;
        let mut dry_out = vec![0.0f32; n_samples];
        for i in 0..n_samples {
            let e = env[i];
            if e > env_peak {
                env_peak = e;
            }
            dry_out[i] = osc_out[i] * e;
        }
        (dry_out, n_frames, has_test_f0, env_peak)
    }

    fn synthesize_oscillator_from_frames(
        &self,
        frame_ctrl: &[u8],
        frame_hz: &[f32],
        frame_pw: Option<&[f32]>,
        n_samples: usize,
        spf: usize,
        voices_mode: i32,
        ring_mod_ratio: f64,
    ) -> Vec<f32> {
        let sr_f = self.sr as f64;
        let has_any_sync = frame_ctrl.iter().any(|&c| (c & 0x02) != 0);
        let has_any_ring = frame_ctrl.iter().any(|&c| (c & 0x04) != 0);
        let has_any_noise = frame_ctrl.iter().any(|&c| (c & 0x80) != 0);
        let need_mod = has_any_sync || has_any_ring;

        let mut phase = 0.0f64;
        let mut mod_phase = 0.0f64;
        let mut noise_acc = 0.0f64;
        let mut ph2 = 0.25f64;
        let mut ph3 = 0.60f64;
        let mut out = vec![0.0f32; n_samples];

        let mut idx = 0usize;
        for (f, &ctrl) in frame_ctrl.iter().enumerate() {
            let hz = frame_hz[f] as f64;
            let pw = frame_pw.map_or(0.5, |p| p[f] as f64);
            let test = (ctrl & 0x08) != 0;
            let eff_hz = if test { 0.0 } else { hz };
            let dt = eff_hz / sr_f;
            let mod_dt = (eff_hz * ring_mod_ratio) / sr_f;
            let noise_dt = (16.0 * hz) / sr_f;

            let m_tri = (ctrl & 0x10) != 0;
            let m_saw = (ctrl & 0x20) != 0;
            let m_pulse = (ctrl & 0x40) != 0;
            let m_noise = (ctrl & 0x80) != 0;
            let m_ring = (ctrl & 0x04) != 0;
            let m_sync = (ctrl & 0x02) != 0;

            let n_end = (idx + spf).min(n_samples);
            for sample_idx in idx..n_end {
                if test {
                    phase = 0.0;
                } else {
                    phase = (phase + dt) % 1.0;
                }

                if need_mod {
                    let prev_mod = mod_phase;
                    mod_phase = (mod_phase + mod_dt) % 1.0;
                    if m_sync && mod_phase < prev_mod {
                        phase = 0.0;
                    }
                }

                if has_any_noise {
                    noise_acc += noise_dt;
                }

                let mut dac_12 = 2047.5f32;

                if m_tri && !m_saw && !m_pulse && !m_noise {
                    let tri = ((1.0 - 2.0 * (phase - 0.5).abs()) * 4095.0).clamp(0.0, 4095.0) as f32;
                    dac_12 = if m_ring && mod_phase >= 0.5 { 4095.0 - tri } else { tri };
                } else if m_saw && !m_tri && !m_pulse && !m_noise {
                    let saw_aa = (2.0 * phase - 1.0) - Self::polyblep(phase, dt);
                    dac_12 = (((saw_aa + 1.0) * 2047.5).clamp(0.0, 4095.0)) as f32;
                } else if m_pulse && !m_tri && !m_saw && !m_noise {
                    let mut pls_aa = if phase >= pw { 1.0 } else { -1.0 };
                    let mut p_shift = (phase - pw) % 1.0;
                    if p_shift < 0.0 {
                        p_shift += 1.0;
                    }
                    pls_aa += Self::polyblep(p_shift, dt);
                    pls_aa -= Self::polyblep(phase, dt);
                    dac_12 = (((pls_aa + 1.0) * 2047.5).clamp(0.0, 4095.0)) as f32;
                } else if (m_tri && m_pulse && !m_saw)
                    || (m_saw && m_pulse && !m_tri)
                    || (m_tri && m_saw && !m_pulse)
                    || (m_tri && m_saw && m_pulse)
                {
                    let idx_cur = ((phase * 4095.0).clamp(0.0, 4095.0) as usize) & 0x0FFF;
                    let mut phase_mid = (phase - 0.5 * dt) % 1.0;
                    if phase_mid < 0.0 {
                        phase_mid += 1.0;
                    }
                    let idx_mid = ((phase_mid * 4095.0).clamp(0.0, 4095.0) as usize) & 0x0FFF;
                    let (lut, needs_pg, allow_rm): (&[u8], bool, bool) = if m_tri && m_pulse && !m_saw {
                        (self.resid_p_t, true, true)
                    } else if m_saw && m_pulse && !m_tri {
                        (self.resid_ps, true, false)
                    } else if m_tri && m_saw && !m_pulse {
                        (self.resid_st, false, false)
                    } else {
                        (self.resid_pst, true, false)
                    };
                    let rm_flip = allow_rm && m_ring && mod_phase >= 0.5;
                    let lut_cur = if rm_flip { idx_cur ^ 0x800 } else { idx_cur };
                    let lut_mid = if rm_flip { idx_mid ^ 0x800 } else { idx_mid };
                    let mut val_cur = if lut_cur < lut.len() { ((lut[lut_cur] as i32) << 4) as f32 } else { 0.0 };
                    let mut val_mid = if lut_mid < lut.len() { ((lut[lut_mid] as i32) << 4) as f32 } else { 0.0 };
                    if needs_pg {
                        let pw_12 = pw * 4096.0;
                        if (idx_cur as f64) < pw_12 {
                            val_cur = 0.0;
                        }
                        if (idx_mid as f64) < pw_12 {
                            val_mid = 0.0;
                        }
                    }
                    dac_12 = 0.5 * (val_mid + val_cur);
                }

                if m_noise {
                    let n_idx = (noise_acc as usize) & 0xFFFF;
                    dac_12 = self.noise_lut[n_idx];
                }

                let mut val = if test {
                    0.0f32
                } else {
                    (dac_12 - 2047.5) / 2047.5
                };

                if voices_mode >= 2 && frame_pw.is_some() {
                    ph2 = (ph2 + (eff_hz * 1.0028) / sr_f) % 1.0;
                    let pw2 = (1.0 - pw).clamp(0.10, 0.90);
                    let v2 = if ph2 >= pw2 { 0.55f32 } else { -0.55f32 };
                    if voices_mode >= 3 {
                        ph3 = (ph3 + (eff_hz * 0.9975) / sr_f) % 1.0;
                        let v3 = (((1.0 - 2.0 * (ph3 - 0.5).abs()) * 2.0 - 1.0) as f32) * 0.45;
                        val = 0.60 * val + 0.25 * v2 + 0.15 * v3;
                    } else {
                        val = 0.70 * val + 0.30 * v2;
                    }
                }
                out[sample_idx] = val;
            }
            idx = n_end;
        }
        out
    }

    pub fn apply_filter_to_dry(
        &self,
        dry_out: &[f32],
        n_frames: usize,
        has_test_f0: bool,
        section_filter: Option<&FilterSpec>,
        role_ch: u8,
        trim_test_f0: bool,
    ) -> Vec<f32> {
        let voice_bit = 1u8 << (role_ch & 0x07);
        let voice_is_filtered = match section_filter {
            Some(sf) if sf.filt_enabled != 0 => (sf.filt_voice_mask & voice_bit) != 0,
            _ => false,
        };

        let filtered = if voice_is_filtered {
            let (frame_fc_hz, frame_res, frame_fmode) = self.compute_filter_frames(section_filter, n_frames);
            self.apply_time_varying_sid_filter(dry_out, &frame_fc_hz, &frame_res, &frame_fmode)
        } else {
            dry_out.to_vec()
        };

        // Always-on 16 Hz output coupling-capacitor DC blocker
        let n = filtered.len();
        let mut out = vec![0.0f32; n];
        let b0 = self.dc_b[0];
        let b1 = self.dc_b[1];
        let a1 = self.dc_a[1];
        let mut z = 0.0f64;
        for i in 0..n {
            let x = filtered[i] as f64;
            let y = b0 * x + z;
            z = b1 * x - a1 * y;
            out[i] = y as f32;
        }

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
        if peak > 1.0 {
            let inv = 1.0 / peak;
            for v in &mut out {
                *v *= inv;
            }
        }
        out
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
        let mut frame_hz = vec![220.0f32; n_frames];
        let mut frame_pw = vec![0.5f32; n_frames];
        let mut frame_ad = vec![0u8; n_frames];
        let mut frame_sr = vec![0u8; n_frames];

        let mut win_idx = 0usize;
        let mut cur_win: Option<&NoteWindow<'_>> = None;
        let mut c_rm_ratio = 1.498f64;
        let mut c_wave: u8 = 0x11;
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
                    c_pulse = (genome.pt_init & 0x0FFF) as i32;
                    c_pulsetime = 0;
                    c_pt_ptr = 1;
                    c_wt_ptr = 1;
                    c_wavetime = 0;
                    c_vibdelay = genome.vibdelay;
                    vib_cmp = (genome.vib_cmp & 0xFE).max(2);
                    vib_shift = genome.vib_shift.clamp(2, 7);
                    c_has_stbl = c_vibdelay > 0 || genome.has_vib != 0;
                    c_vibtime = 0;
                    c_porta_speed = 0;
                    let firstwave = genome.firstwave;
                    let init_wt_wave = if wt_len > 0 && (0x10..0xF0).contains(&wt_wave[0]) {
                        wt_wave[0]
                    } else {
                        0x41
                    };
                    c_wave = if firstwave >= 0xFE || firstwave == 0 {
                        init_wt_wave
                    } else {
                        firstwave
                    };
                    c_gate = 0xFF;
                    run_pulse_exec = genome_uses_pulse(genome)
                        || ((0x40..0xE0).contains(&init_wt_wave) && (init_wt_wave & 0x40) != 0);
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
                    let min_s_floor = if base_s_idx >= 2 { (base_s_idx / 2).clamp(1, 4) } else { 0 };
                    let scaled_s_idx = ((base_s_idx as f64 * nw.dyn_val + 0.5).floor() as i32)
                        .min(base_s_idx)
                        .max(min_s_floor);
                    c_sr = ((scaled_s_idx as u8) << 4) | base_r_idx;

                    if firstwave >= 0xFE {
                        c_gate = firstwave;
                    } else {
                        if firstwave > 0 {
                            c_wave = firstwave;
                        }
                        frame_ctrl[f] = c_wave & c_gate;
                        frame_hz[f] = ((c_freq as f64) * PAL_SID_FREQ_SCALE)
                            .clamp(20.0, self.sr as f64 * 0.45) as f32;
                        frame_pw[f] = (c_pulse & 0x0FFF) as f32 / 4096.0;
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
                        frame_hz[f] = ((c_freq as f64) * PAL_SID_FREQ_SCALE)
                            .clamp(20.0, self.sr as f64 * 0.45) as f32;
                        frame_pw[f] = (c_pulse & 0x0FFF) as f32 / 4096.0;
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
                        } else if cmd_num == 0x06 {
                            c_sr = note_b;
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
                        if c_vibdelay > 0 {
                            c_vibdelay -= 1;
                        } else {
                            let next_ln = (c_lastnote + 1).min(95);
                            let speed = ((gt2_note_to_freq_word(next_ln) as i32
                                - gt2_note_to_freq_word(c_lastnote) as i32)
                                >> vib_shift) as i32;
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
            frame_hz[f] = ((c_freq as f64) * PAL_SID_FREQ_SCALE)
                .clamp(20.0, self.sr as f64 * 0.45) as f32;
            frame_pw[f] = (c_pulse & 0x0FFF) as f32 / 4096.0;
            frame_ad[f] = c_ad;
            frame_sr[f] = c_sr;
        }

        let osc_out = self.synthesize_oscillator_from_frames(
            &frame_ctrl,
            &frame_hz,
            Some(&frame_pw),
            n_samples,
            spf,
            1,
            c_rm_ratio,
        );
        let env = self.simulate_sid_adsr_frames(&frame_ctrl, &frame_sr, &frame_ad, n_samples);
        let mut dry_out = vec![0.0f32; n_samp_req];
        let copy_n = n_samples.min(n_samp_req);
        for i in 0..copy_n {
            dry_out[i] = osc_out[i] * env[i];
        }
        dry_out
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
        let (dry_out, n_frames, has_test_f0, env_peak) = self.synthesize_prefilter_dry(
            genome,
            midi_pitch,
            gate_sec,
            velocity_dyn,
            voices_mode,
            trim_test_f0,
        );
        let out = self.apply_filter_to_dry(
            &dry_out,
            n_frames,
            has_test_f0,
            section_filter,
            genome.role_ch,
            trim_test_f0,
        );
        (out, env_peak)
    }
}
