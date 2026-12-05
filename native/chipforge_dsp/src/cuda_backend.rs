//! Zero-dependency dynamic CUDA Driver API backend for cycle-exact reSID-fp synthesis.
//!
//! Dynamically loads `nvcuda.dll` at runtime on Windows (`LoadLibraryA` / `GetProcAddress`)
//! with zero external crate dependencies and clean CPU fallback (`try_init() -> None`) on
//! non-Windows targets, systems without an NVIDIA driver, or GPUs older than SM 7.0.

use crate::loss::AudioFeatures;
#[cfg(windows)]
use crate::resid_fp::chip_tables;
use crate::resid_fp::ChipTables;
use crate::sid_model::PAL_FPS;
#[cfg(windows)]
use crate::sid_model::{
    midi_pitch_to_hz, ERB_BAND_EDGES, RAW_ERB_EAR_WEIGHTS, RAW_SHORT_BAND_WEIGHTS,
    SHORT_BAND_EDGES,
};
use once_cell::sync::Lazy;

pub const RESID_FLAG_VOICE_FILTERED: u8 = 0x01;
pub const RESID_FLAG_IS_6581: u8 = 0x02;
pub const RESID_FLAG_TRIM_TEST_F0: u8 = 0x04;
pub const RESID_FLAG_PEAK_NORM: u8 = 0x08;

pub const RESID_FEAT_MAX_FRAMES: usize = 256;
pub const RESID_FEAT_MAX_WIN_LEN: usize = 2048;
pub const RESID_FEAT_MAX_BINS: usize = 1025;
pub const RESID_FEAT_MAX_M_MAIN: usize = 4096;
pub const RESID_FEAT_MAX_S_WIN: usize = 1536;
pub const RESID_FEAT_MAX_M_SHORT: usize = 4096;
pub const RESID_FEAT_MAX_V_WIN: usize = 3072;
pub const RESID_FEAT_MAX_EFRAMES: usize = 192;
pub const RESID_FEAT_MAX_SFRAMES: usize = 96;
pub const RESID_FEAT_MAX_ATT_SLICE: usize = 64;
pub const RESID_FEAT_SCRATCH_FLOATS: usize = 16384;

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Float2Gpu {
    pub x: f32,
    pub y: f32,
}

#[repr(C)]
#[derive(Clone)]
pub struct FeatureMasksGpu {
    pub sr: u32,
    pub hop: i32,
    pub win_len: i32,
    pub n_bins: i32,
    pub m_main: i32,
    pub s_win: i32,
    pub s_hop: i32,
    pub s_nbins: i32,
    pub m_short: i32,
    pub e_win: i32,
    pub e_hop: i32,
    pub v_win: i32,
    pub v_fft_len: i32,
    pub v_lo_b: [i32; 5],
    pub v_hi_b: [i32; 5],
    pub vib_valid: i32,
    pub has_sub: i32,
    pub has_inter: i32,
    pub flat_b0: i32,
    pub flat_b1: i32,
    pub f0: f32,
    pub dc_max_hz: f32,
    pub harm_b0: [i32; 16],
    pub harm_b1: [i32; 16],
    pub harm_weights: [f32; 16],
    pub erb_b0: [i32; 24],
    pub erb_b1: [i32; 24],
    pub s_band_b0: [i32; 9],
    pub s_band_b1: [i32; 9],
    pub erb_error_weights: [f32; 24],
    pub short_weights: [f32; 9],
    pub window: [f32; RESID_FEAT_MAX_WIN_LEN],
    pub s_window: [f32; RESID_FEAT_MAX_S_WIN],
    pub v_hann: [f32; RESID_FEAT_MAX_V_WIN],
    pub main_chirp_w: [Float2Gpu; RESID_FEAT_MAX_WIN_LEN],
    pub main_chirp_b_fft: [Float2Gpu; RESID_FEAT_MAX_M_MAIN],
    pub short_chirp_w: [Float2Gpu; RESID_FEAT_MAX_S_WIN],
    pub short_chirp_b_fft: [Float2Gpu; RESID_FEAT_MAX_M_SHORT],
    pub freqs: [f32; RESID_FEAT_MAX_BINS],
    pub sub_mask: [u8; RESID_FEAT_MAX_BINS],
    pub interharm_mask: [u8; RESID_FEAT_MAX_BINS],
    pub valid_f_mask: [u8; RESID_FEAT_MAX_BINS],
    pub _pad: [u8; 1],
}

const _: () = assert!(std::mem::size_of::<FeatureMasksGpu>() == 128_716);

#[repr(C)]
#[derive(Clone)]
pub struct GpuAudioFeatures {
    pub rms: [f32; RESID_FEAT_MAX_FRAMES],
    pub onset_rms_fine: [f32; RESID_FEAT_MAX_EFRAMES],
    pub onset_spec_fine: [f32; RESID_FEAT_MAX_SFRAMES * 9],
    pub onset_flux_seq: [f32; RESID_FEAT_MAX_SFRAMES],
    pub att_erb_seq: [f32; RESID_FEAT_MAX_ATT_SLICE * 24],
    pub att_harm: [f32; 16],
    pub early_harm: [f32; 16],
    pub sust_harm_early: [f32; 16],
    pub sust_harm_late: [f32; 16],
    pub sust_harm_flicker: [f32; 16],
    pub rel_harm: [f32; 16],
    pub att_erb: [f32; 24],
    pub sust_erb: [f32; 24],
    pub sust_erb_early: [f32; 24],
    pub sust_erb_late: [f32; 24],
    pub rel_erb: [f32; 24],
    pub early_decay_curve: [f32; 15],
    pub chroma_vec: [f32; 12],
    pub raw_rms: f32,
    pub raw_peak: f32,
    pub env_peak: f32,
    pub onset_rise_ms: f32,
    pub onset_post_flux_rms: f32,
    pub onset_post_flux_peak: f32,
    pub sust_early_rms: f32,
    pub sust_late_rms: f32,
    pub rel_rms: f32,
    pub rel_late_rms: f32,
    pub spec_roughness: f32,
    pub amp_roughness: f32,
    pub am_mod_fast: f32,
    pub tick_spec_flux: f32,
    pub sust_vib_cents: f32,
    pub max_win_vib_cents: f32,
    pub late_vib_cents: f32,
    pub fast_vib_cents: f32,
    pub vib_rate_hz: f32,
    pub p95_pitch_dev_cents: f32,
    pub sub_rumble: f32,
    pub interharm_ratio: f32,
    pub early_flatness: f32,
    pub sust_flatness: f32,
    pub early_crest: f32,
    pub sust_crest: f32,
    pub early_acf: f32,
    pub sust_acf: f32,
    pub att_centroid: f32,
    pub early_centroid: f32,
    pub sust_centroid: f32,
    pub centroid_drop: f32,
    pub max_interior_spike: f32,
    pub max_interior_step: f32,
    pub mean_interior_step: f32,
    pub max_interior_spec_jump: f32,
    pub max_interior_hf_erb_burst: f32,
    pub max_interior_full_erb_burst: f32,
    pub max_interior_up_erb_jump: f32,
    pub max_interior_hf_burst: f32,
    pub max_interior_sample_click: f32,
    pub max_interior_dc_thump: f32,
    pub max_interior_erb_notch: f32,
    pub tonal_pitch_st: f32,
    pub tonal_strength: f32,
    pub early_pitch_dev_st: f32,
    pub rise_frame: i32,
    pub n_sframes: i32,
    pub att_slice_len: i32,
    pub early_decay_len: i32,
    pub gate_frames: i32,
    pub n_frames: i32,
    pub n_eframes: i32,
    pub _pad: [i32; 1],
}

const _: () = assert!(std::mem::size_of::<GpuAudioFeatures>() == 12_964);

impl Default for GpuAudioFeatures {
    fn default() -> Self {
        unsafe { std::mem::zeroed() }
    }
}

impl GpuAudioFeatures {
    pub fn to_audio_features(&self) -> AudioFeatures {
        let nf = (self.n_frames as usize).clamp(1, RESID_FEAT_MAX_FRAMES);
        let rms = self.rms[..nf].to_vec();
        let rms_db = rms
            .iter()
            .map(|&r| (((20.0 * r.max(1e-4).log10()).clamp(-42.0, 3.0)) + 42.0) / 45.0)
            .collect();
        let ne = (self.n_eframes as usize).min(RESID_FEAT_MAX_EFRAMES);
        let ns = (self.n_sframes as usize).min(RESID_FEAT_MAX_SFRAMES);
        let att_sl = (self.att_slice_len as usize).min(RESID_FEAT_MAX_ATT_SLICE);
        let ed_len = (self.early_decay_len as usize).min(15);
        let mut early_decay_curve = [0.0f32; 15];
        early_decay_curve[..ed_len].copy_from_slice(&self.early_decay_curve[..ed_len]);

        AudioFeatures {
            rms,
            rms_db,
            raw_rms: self.raw_rms,
            raw_peak: self.raw_peak,
            env_peak: self.env_peak,
            rise_frame: self.rise_frame.max(0) as usize,
            onset_rms_fine: self.onset_rms_fine[..ne].to_vec(),
            onset_rise_ms: self.onset_rise_ms,
            onset_spec_fine: self.onset_spec_fine[..ns * 9].to_vec(),
            n_sframes: ns,
            onset_flux_seq: self.onset_flux_seq[..ns.saturating_sub(1)].to_vec(),
            onset_post_flux_rms: self.onset_post_flux_rms,
            onset_post_flux_peak: self.onset_post_flux_peak,
            sust_early_rms: self.sust_early_rms,
            sust_late_rms: self.sust_late_rms,
            rel_rms: self.rel_rms,
            rel_late_rms: self.rel_late_rms,
            att_erb_seq: self.att_erb_seq[..att_sl * 24].to_vec(),
            att_slice_len: att_sl,
            att_harm: self.att_harm,
            early_harm: self.early_harm,
            sust_harm_early: self.sust_harm_early,
            sust_harm_late: self.sust_harm_late,
            sust_harm_flicker: self.sust_harm_flicker,
            rel_harm: self.rel_harm,
            att_erb: self.att_erb,
            sust_erb: self.sust_erb,
            sust_erb_early: self.sust_erb_early,
            sust_erb_late: self.sust_erb_late,
            rel_erb: self.rel_erb,
            erb_grid_16x24: [0.0f32; 16 * 24],
            spec_roughness: self.spec_roughness,
            amp_roughness: self.amp_roughness,
            am_mod_fast: self.am_mod_fast,
            fine_am_ring: 0.0,
            tick_spec_flux: self.tick_spec_flux,
            sust_vib_cents: self.sust_vib_cents,
            max_win_vib_cents: self.max_win_vib_cents,
            late_vib_cents: self.late_vib_cents,
            fast_vib_cents: self.fast_vib_cents,
            vib_rate_hz: self.vib_rate_hz,
            p95_pitch_dev_cents: self.p95_pitch_dev_cents,
            sub_rumble: self.sub_rumble,
            interharm_ratio: self.interharm_ratio,
            early_flatness: self.early_flatness,
            sust_flatness: self.sust_flatness,
            early_crest: self.early_crest,
            sust_crest: self.sust_crest,
            early_acf: self.early_acf,
            sust_acf: self.sust_acf,
            att_centroid: self.att_centroid,
            early_centroid: self.early_centroid,
            sust_centroid: self.sust_centroid,
            centroid_drop: self.centroid_drop,
            early_decay_curve,
            early_decay_len: ed_len,
            max_interior_spike: self.max_interior_spike,
            max_interior_step: self.max_interior_step,
            mean_interior_step: self.mean_interior_step,
            max_interior_spec_jump: self.max_interior_spec_jump,
            max_interior_hf_erb_burst: self.max_interior_hf_erb_burst,
            max_interior_full_erb_burst: self.max_interior_full_erb_burst,
            max_interior_up_erb_jump: self.max_interior_up_erb_jump,
            max_interior_hf_burst: self.max_interior_hf_burst,
            max_interior_sample_click: self.max_interior_sample_click,
            max_interior_dc_thump: self.max_interior_dc_thump,
            max_interior_erb_notch: self.max_interior_erb_notch,
            chroma_vec: self.chroma_vec,
            sust_fine_spec: [0.0f32; 48],
            tonal_pitch_st: self.tonal_pitch_st,
            tonal_strength: self.tonal_strength,
            early_pitch_dev_st: self.early_pitch_dev_st,
            gate_frames: self.gate_frames.max(0) as usize,
            n_frames: nf,
        }
    }
}

#[cfg(windows)]
fn next_5_smooth_even_host(n: usize) -> usize {
    let mut val = n.max(2);
    if val % 2 == 1 {
        val += 1;
    }
    loop {
        let mut x = val;
        for &p in &[2usize, 3, 5] {
            while x % p == 0 {
                x /= p;
            }
        }
        if x == 1 {
            return val;
        }
        val += 2;
    }
}

#[cfg(windows)]
fn fill_hanning_window(dst: &mut [f32], n: usize) {
    if n <= 1 {
        if n == 1 {
            dst[0] = 1.0;
        }
        return;
    }
    let denom = (n - 1) as f32;
    for i in 0..n {
        dst[i] = 0.5 - 0.5 * (2.0 * std::f32::consts::PI * (i as f32) / denom).cos();
    }
}

#[cfg(windows)]
fn host_fft_radix2(buf: &mut [Float2Gpu]) {
    let m = buf.len();
    debug_assert!(m.is_power_of_two());
    let mut j = 0usize;
    for i in 1..m {
        let mut bit = m >> 1;
        while (j & bit) != 0 {
            j ^= bit;
            bit >>= 1;
        }
        j ^= bit;
        if i < j {
            buf.swap(i, j);
        }
    }
    let mut half = 1usize;
    while half < m {
        let step = half << 1;
        let angle_base = -2.0 * std::f64::consts::PI / (step as f64);
        for grp in (0..m).step_by(step) {
            for k in 0..half {
                let ang = angle_base * (k as f64);
                let wr = ang.cos() as f32;
                let wi = ang.sin() as f32;
                let u = buf[grp + k];
                let t = buf[grp + k + half];
                let vr = t.x * wr - t.y * wi;
                let vi = t.x * wi + t.y * wr;
                buf[grp + k] = Float2Gpu {
                    x: u.x + vr,
                    y: u.y + vi,
                };
                buf[grp + k + half] = Float2Gpu {
                    x: u.x - vr,
                    y: u.y - vi,
                };
            }
        }
        half = step;
    }
}

#[cfg(windows)]
fn build_bluestein_tables(n: usize, m: usize, chirp_w: &mut [Float2Gpu], b_fft: &mut [Float2Gpu]) {
    for k in 0..m {
        b_fft[k] = Float2Gpu { x: 0.0, y: 0.0 };
    }
    for i in 0..n {
        let ii = (i as f64) * (i as f64);
        let ang = -std::f64::consts::PI * ii / (n as f64);
        let cw = Float2Gpu {
            x: ang.cos() as f32,
            y: ang.sin() as f32,
        };
        chirp_w[i] = cw;
        let conj_cw = Float2Gpu {
            x: cw.x,
            y: -cw.y,
        };
        b_fft[i] = conj_cw;
        if i > 0 {
            b_fft[m - i] = conj_cw;
        }
    }
    host_fft_radix2(&mut b_fft[..m]);
}

#[cfg(windows)]
fn build_feature_masks_gpu(sr: u32, midi_pitch: i32) -> Result<Box<FeatureMasksGpu>, String> {
    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let win_len = hop * 2;
    let n_bins = win_len / 2 + 1;
    let m_main = (2 * win_len - 1).next_power_of_two();
    if win_len > RESID_FEAT_MAX_WIN_LEN || m_main > RESID_FEAT_MAX_M_MAIN || n_bins > RESID_FEAT_MAX_BINS {
        return Err(format!(
            "Sample rate {sr} exceeds CUDA feature extraction win_len={win_len} / m_main={m_main}"
        ));
    }

    let sr_scale = (sr as f64 / 22050.0).max(0.25);
    let s_min = (128.0 * sr_scale).round() as usize;
    let s_max = next_5_smooth_even_host((640.0 * sr_scale).round() as usize);
    let f0 = midi_pitch_to_hz(midi_pitch);
    let s_win_raw = ((2.5 * sr as f64 / f0.max(65.0)).round() as usize).max(s_min);
    let s_win = next_5_smooth_even_host(s_win_raw).min(s_max);
    let s_hop = ((64.0 * sr_scale).round() as usize).max(16);
    let s_nbins = s_win / 2 + 1;
    let m_short = (2 * s_win - 1).next_power_of_two();
    if s_win > RESID_FEAT_MAX_S_WIN || m_short > RESID_FEAT_MAX_M_SHORT {
        return Err(format!(
            "Short window s_win={s_win} / m_short={m_short} exceeds CUDA limits"
        ));
    }

    let e_min = (64.0 * sr_scale).round() as usize;
    let e_max = (320.0 * sr_scale).round() as usize;
    let e_win = ((1.2 * sr as f64 / f0.max(65.0)).round() as usize).clamp(e_min, e_max);
    let e_hop = ((32.0 * sr_scale).round() as usize).max(8);

    let v_win = ((3.2 * sr as f64 / f0.max(40.0)).round() as usize).clamp(hop * 2, hop * 3);
    if v_win > RESID_FEAT_MAX_V_WIN {
        return Err(format!("Vibrato window v_win={v_win} exceeds CUDA limit"));
    }
    let v_fft_len = next_5_smooth_even_host((v_win * 2).max(2048));
    let df_v = sr as f64 / v_fft_len as f64;
    let n_vbins = v_fft_len / 2 + 1;
    let mut v_lo_b_arr = [0i32; 5];
    let mut v_hi_b_arr = [0i32; 5];
    for h_i in 0..5usize {
        let v_center_hz = ((h_i + 1) as f64) * f0;
        v_lo_b_arr[h_i] = (((v_center_hz * 0.92) / df_v).floor() as usize).max(1) as i32;
        v_hi_b_arr[h_i] = (((v_center_hz * 1.08) / df_v).ceil() as usize).min(n_vbins.saturating_sub(2)) as i32;
    }

    let df = sr as f64 / win_len as f64;
    let mut masks: Box<FeatureMasksGpu> = unsafe { Box::new(std::mem::zeroed()) };
    masks.sr = sr;
    masks.hop = hop as i32;
    masks.win_len = win_len as i32;
    masks.n_bins = n_bins as i32;
    masks.m_main = m_main as i32;
    masks.s_win = s_win as i32;
    masks.s_hop = s_hop as i32;
    masks.s_nbins = s_nbins as i32;
    masks.m_short = m_short as i32;
    masks.e_win = e_win as i32;
    masks.e_hop = e_hop as i32;
    masks.v_win = v_win as i32;
    masks.v_fft_len = v_fft_len as i32;
    masks.v_lo_b = v_lo_b_arr;
    masks.v_hi_b = v_hi_b_arr;

    // vib_valid matches loss.rs:216-233 (masks.vib_hi_bin > masks.vib_lo_bin + 1)
    let vib_valid = if f0 >= 55.0 {
        let mut vib_h = 1usize;
        for &h_cand in &[3usize, 2, 4, 5, 6, 7, 8, 1] {
            let fh = (h_cand as f64) * f0;
            if (350.0..=4500.0).contains(&fh) {
                vib_h = h_cand;
                break;
            }
        }
        let vib_f_target = (vib_h as f64) * f0;
        let half_bw = (vib_f_target * 0.055).min(f0 * 0.42);
        let lo = (((vib_f_target - half_bw) * (win_len as f64) / (sr as f64)).floor() as usize).max(1);
        let hi = (((vib_f_target + half_bw) * (win_len as f64) / (sr as f64)).ceil() as usize)
            .min(n_bins.saturating_sub(2));
        hi > lo + 1
    } else {
        false
    };
    masks.vib_valid = if vib_valid { 1 } else { 0 };
    masks.f0 = f0 as f32;
    let df_hz_sp = sr as f32 / win_len as f32;
    masks.dc_max_hz = (0.65 * (f0 as f32)).min(160.0).max(df_hz_sp * 1.5);

    for b in 0..n_bins {
        masks.freqs[b] = (b as f64 * df) as f32;
    }

    let mut in_harmonic_bins = vec![false; n_bins];
    let max_h_nyq = ((sr as f64 * 0.46) / f0.max(20.0)).floor() as usize;
    let max_h = max_h_nyq.min(64);
    let bw_floor = (f0 * 0.42).min((1.5 * df).max(38.0));
    for i in 0..16 {
        masks.harm_b0[i] = -1;
        masks.harm_b1[i] = -1;
    }
    for h in 1..=max_h {
        let fh = (h as f64) * f0;
        let bw = bw_floor.max(fh * 0.045);
        let lo = fh - bw;
        let hi = fh + bw;
        let mut first = None;
        let mut last = 0usize;
        for b in 0..n_bins {
            let f64_fr = masks.freqs[b] as f64;
            if f64_fr >= lo && f64_fr <= hi {
                in_harmonic_bins[b] = true;
                if first.is_none() {
                    first = Some(b);
                }
                last = b;
            }
        }
        if h <= 16 {
            if let Some(fb) = first {
                masks.harm_b0[h - 1] = fb as i32;
                masks.harm_b1[h - 1] = last as i32;
            }
        }
    }

    let mut sum_hw = 0.0f32;
    for i in 0..16 {
        let w = 1.0 / ((i + 1) as f32).sqrt();
        masks.harm_weights[i] = w;
        sum_hw += w;
    }
    let mean_hw = sum_hw / 16.0;
    for i in 0..16 {
        masks.harm_weights[i] /= mean_hw;
    }

    for b_i in 0..24 {
        let f_lo = ERB_BAND_EDGES[b_i];
        let f_hi = ERB_BAND_EDGES[b_i + 1];
        let mut start = n_bins;
        let mut end = 0usize;
        for b in 0..n_bins {
            let fr = masks.freqs[b] as f64;
            if fr >= f_lo && fr < f_hi {
                if b < start {
                    start = b;
                }
                end = b + 1;
            }
        }
        if start < end {
            masks.erb_b0[b_i] = start as i32;
            masks.erb_b1[b_i] = end as i32;
        }
    }

    let s_df = sr as f64 / s_win as f64;
    for b_i in 0..9 {
        let f_lo = SHORT_BAND_EDGES[b_i];
        let f_hi = SHORT_BAND_EDGES[b_i + 1];
        let mut start = s_nbins;
        let mut end = 0usize;
        for b in 0..s_nbins {
            let fr = (b as f64) * s_df;
            if fr >= f_lo && fr < f_hi {
                if b < start {
                    start = b;
                }
                end = b + 1;
            }
        }
        if start < end {
            masks.s_band_b0[b_i] = start as i32;
            masks.s_band_b1[b_i] = end as i32;
        }
    }

    let sum_e: f32 = RAW_ERB_EAR_WEIGHTS.iter().sum();
    for i in 0..24 {
        masks.erb_error_weights[i] = RAW_ERB_EAR_WEIGHTS[i] / sum_e;
    }
    let sum_s: f32 = RAW_SHORT_BAND_WEIGHTS.iter().sum();
    for i in 0..9 {
        masks.short_weights[i] = RAW_SHORT_BAND_WEIGHTS[i] / sum_s;
    }

    let mut has_sub = false;
    let mut has_inter = false;
    let mut flat_b0 = n_bins;
    let mut flat_b1 = 0usize;
    let flat_hi_hz = 10500.0f64.min((sr as f64) * 0.48);
    let hi_f_cap = ((sr as f64) * 0.45).min(22050.0 * 0.45);
    let lo_inter = (f0 * 0.72).max(220.0);
    for b in 0..n_bins {
        let fr = masks.freqs[b] as f64;
        if fr >= 50.0 && fr <= flat_hi_hz {
            if b < flat_b0 {
                flat_b0 = b;
            }
            flat_b1 = b + 1;
        }
        if f0 >= 140.0 && fr >= 25.0 && fr < f0 * 0.65 {
            masks.sub_mask[b] = 1;
            has_sub = true;
        }
        if f0 >= 3.5 * df && fr >= lo_inter && fr <= hi_f_cap && !in_harmonic_bins[b] {
            masks.interharm_mask[b] = 1;
            has_inter = true;
        }
        if fr >= f0 * 0.75 && fr <= hi_f_cap {
            masks.valid_f_mask[b] = 1;
        }
    }
    masks.has_sub = if has_sub { 1 } else { 0 };
    masks.has_inter = if has_inter { 1 } else { 0 };
    if flat_b0 < flat_b1 {
        masks.flat_b0 = flat_b0 as i32;
        masks.flat_b1 = flat_b1 as i32;
    } else {
        masks.flat_b0 = 0;
        masks.flat_b1 = 0;
    }

    fill_hanning_window(&mut masks.window, win_len);
    fill_hanning_window(&mut masks.s_window, s_win);
    fill_hanning_window(&mut masks.v_hann, v_win);
    build_bluestein_tables(win_len, m_main, &mut masks.main_chirp_w, &mut masks.main_chirp_b_fft);
    build_bluestein_tables(s_win, m_short, &mut masks.short_chirp_w, &mut masks.short_chirp_b_fft);

    Ok(masks)
}

/// Byte-for-byte mirror of `struct ChipTablesGpu` in `cuda/resid_fp_types.h`.
#[repr(C)]
pub struct ChipTablesGpu {
    pub dac: [f32; 12],
    pub env_dac: [f32; 256],
    pub wftable: [f32; 11 * 4096],
    pub wave_zero: f32,
    pub voice_dc: f32,
    pub nonlinearity: f32,
    pub is_6581: i32,
}

const _: () = assert!(std::mem::size_of::<ChipTablesGpu>() == 181_312);

impl ChipTablesGpu {
    pub fn from_chip_tables(src: &ChipTables) -> Box<Self> {
        let mut gpu = Box::new(Self {
            dac: src.dac,
            env_dac: src.env_dac,
            wftable: [0.0f32; 11 * 4096],
            wave_zero: src.wave_zero,
            voice_dc: src.voice_dc,
            nonlinearity: src.nonlinearity,
            is_6581: if src.is_6581 { 1 } else { 0 },
        });
        for row in 0..11 {
            let off = row * 4096;
            gpu.wftable[off..off + 4096].copy_from_slice(&src.wftable[row]);
        }
        gpu
    }
}

/// Per-note input descriptor for `CudaResidEngine::render_fused_batch`.
#[derive(Clone, Debug)]
pub struct GpuNoteJob {
    pub frame_ctrl: Vec<u8>,
    pub frame_freq: Vec<u16>,
    pub frame_pw: Vec<u16>,
    pub frame_ad: Vec<u8>,
    pub frame_sr: Vec<u8>,
    pub frame_cut: Vec<u8>,
    pub frame_res: Vec<u8>,
    pub frame_fmode: Vec<u8>,
    pub voice_is_filtered: bool,
    pub trim_test_f0: bool,
    pub ring_mod_ratio: f32,
}

/// Batch size threshold above which autotuning/batch callers should offload directly to CUDA
/// without micro-batching. Defaults to `384`, overridable via `CHIPFORGE_CUDA_THRESHOLD`.
pub fn cuda_batch_threshold() -> usize {
    static THRESHOLD: Lazy<usize> = Lazy::new(|| {
        std::env::var("CHIPFORGE_CUDA_THRESHOLD")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
            .unwrap_or(384)
    });
    *THRESHOLD
}

/// Whether cross-worker GPU micro-batching is enabled (default `true`, disable via `CHIPFORGE_GPU_MICROBATCH=0`).
pub fn cuda_microbatch_enabled() -> bool {
    static ENABLED: Lazy<bool> = Lazy::new(|| {
        std::env::var("CHIPFORGE_GPU_MICROBATCH")
            .ok()
            .map(|v| {
                let t = v.trim().to_ascii_lowercase();
                !(t == "0" || t == "false" || t == "no")
            })
            .unwrap_or(true)
    });
    *ENABLED
}

/// Maximum time in milliseconds a micro-batch leader waits to accumulate jobs from peer workers
/// (`CHIPFORGE_GPU_BATCH_WAIT_MS`, default `8`).
pub fn gpu_batch_wait_ms() -> u64 {
    static WAIT_MS: Lazy<u64> = Lazy::new(|| {
        std::env::var("CHIPFORGE_GPU_BATCH_WAIT_MS")
            .ok()
            .and_then(|v| v.trim().parse::<u64>().ok())
            .unwrap_or(8)
    });
    *WAIT_MS
}

/// Target accumulated job count that immediately triggers a micro-batch GPU launch
/// (`CHIPFORGE_GPU_TARGET_BATCH`, default `4096`).
pub fn gpu_target_batch() -> usize {
    static TARGET: Lazy<usize> = Lazy::new(|| {
        std::env::var("CHIPFORGE_GPU_TARGET_BATCH")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
            .unwrap_or(4096)
    });
    *TARGET
}

/// Minimum deterministic batch size to route through the cross-worker micro-batcher
/// (`16` default, overridable via `CHIPFORGE_GPU_MIN_JOBS`).
pub fn cuda_microbatch_min_jobs() -> usize {
    static MIN_JOBS: Lazy<usize> = Lazy::new(|| {
        std::env::var("CHIPFORGE_GPU_MIN_JOBS")
            .ok()
            .and_then(|v| v.trim().parse::<usize>().ok())
            .filter(|&v| v >= 1)
            .unwrap_or(16)
    });
    *MIN_JOBS
}

/// Homogeneous launch metadata used to coalesce cross-worker micro-batches.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct MicroBatchMeta {
    pub sample_rate: u32,
    pub is_6581: bool,
    pub aa_decimation: bool,
    pub n_frames: usize,
    pub samples_per_frame: usize,
    pub n_out_samples: usize,
    pub peak_norm: bool,
}

/// Mix specification for GPU Cross-SID layer screening and joint SA:
/// mixes `fixed_wavs[fixed_idx]` + `(layer_vol/15.0) * d_layer_wavs[layer_job_idx]`.
#[derive(Clone, Copy, Debug)]
pub struct CrossSidMixSpec {
    pub layer_job_idx: usize,
    pub fixed_idx: usize,
    pub fixed_gain_sum: f32,
    pub layer_vol: u8,
    pub midi_pitch: i32,
    pub gate_sec: Option<f64>,
}

#[cfg(windows)]
#[repr(C)]
#[derive(Clone, Copy, Default)]
struct MixSpecGpu {
    layer_idx: u32,
    fixed_idx: u32,
    layer_gain: f32,
    inv_gain: f32,
    fixed_peak: f32,
}

#[inline]
pub fn default_samples_per_frame(sample_rate: u32) -> usize {
    let sr = sample_rate.max(8000);
    ((sr as f64 / PAL_FPS).round() as usize).max(16)
}

#[cfg(windows)]
#[inline]
fn warp_sort_key(job: &GpuNoteJob) -> u32 {
    let mut has_noise = false;
    let mut need_mod = false;
    for &c in &job.frame_ctrl {
        if (c & 0x80) != 0 {
            has_noise = true;
        }
        if (c & 0x06) != 0 {
            need_mod = true;
        }
    }
    let wf0 = job.frame_ctrl.first().copied().unwrap_or(0) >> 4;
    let ad0 = job.frame_ad.first().copied().unwrap_or(0) >> 4;
    ((has_noise as u32) << 25)
        | ((need_mod as u32) << 24)
        | ((job.voice_is_filtered as u32) << 23)
        | ((wf0 as u32) << 19)
        | ((ad0 as u32) << 15)
        | ((job.trim_test_f0 as u32) << 14)
        | ((job.frame_ctrl.len() as u32) & 0x3FFF)
}

#[cfg(windows)]
#[inline]
fn optimal_fused_block_dim(batch_size: usize) -> u32 {
    if batch_size >= 3072 {
        32
    } else if batch_size >= 1536 {
        16
    } else {
        1
    }
}

#[cfg(windows)]
#[inline]
fn optimal_filter_block_dim(batch_size: usize) -> u32 {
    if batch_size <= 256 {
        1
    } else if batch_size <= 512 {
        4
    } else if batch_size <= 1024 {
        8
    } else if batch_size < 2048 {
        16
    } else {
        32
    }
}

#[cfg(windows)]
#[inline]
fn pack_slice_padded<T: Copy>(dst: &mut [T], src: &[T], default_val: T) {
    let copy_len = src.len().min(dst.len());
    if copy_len > 0 {
        dst[..copy_len].copy_from_slice(&src[..copy_len]);
    }
    if copy_len < dst.len() {
        let fill = if copy_len > 0 {
            src[copy_len - 1]
        } else {
            default_val
        };
        dst[copy_len..].fill(fill);
    }
}

static GLOBAL_CUDA_ENGINE: Lazy<Option<CudaResidEngine>> = Lazy::new(CudaResidEngine::try_init);

/// Global singleton CUDA reSID-fp engine, initialized lazily on first access.
/// Returns `None` if CUDA is unavailable, disabled (`CHIPFORGE_DISABLE_CUDA=1`),
/// `resid_fp_batch.ptx` cannot be found, or no SM >= 7.0 GPU is present.
pub fn global_cuda_engine() -> Option<&'static CudaResidEngine> {
    GLOBAL_CUDA_ENGINE.as_ref()
}

// ============================================================================
// Windows Dynamic nvcuda.dll Driver API Implementation
// ============================================================================

#[cfg(windows)]
mod win_backend {
    use super::*;
    use std::ffi::{c_void, CStr, OsString};
    use std::os::windows::ffi::OsStringExt;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::sync::{Arc, Condvar, Mutex};
    use std::time::{Duration, Instant};

    pub type CUresult = i32;
    pub type CUdevice = i32;
    pub type CUcontext = *mut c_void;
    pub type CUmodule = *mut c_void;
    pub type CUfunction = *mut c_void;
    #[inline]
    fn cuda_trace_enabled() -> bool {
        static TRACE: Lazy<bool> = Lazy::new(|| {
            std::env::var("CHIPFORGE_CUDA_TRACE")
                .ok()
                .map(|v| {
                    let t = v.trim();
                    t == "1" || t.eq_ignore_ascii_case("true")
                })
                .unwrap_or(false)
        });
        *TRACE
    }

    pub type CUstream = *mut c_void;
    pub type CUdeviceptr = u64;

    const CUDA_SUCCESS: CUresult = 0;
    const CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT: i32 = 16;
    const CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR: i32 = 75;
    const CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR: i32 = 76;

    const GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT: u32 = 0x0000_0002;
    const GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS: u32 = 0x0000_0004;

    #[link(name = "kernel32")]
    extern "system" {
        fn LoadLibraryA(lp_lib_file_name: *const u8) -> *mut c_void;
        fn GetProcAddress(h_module: *mut c_void, lp_proc_name: *const u8) -> *mut c_void;
        fn FreeLibrary(h_lib_module: *mut c_void) -> i32;
        fn GetModuleHandleExW(
            dw_flags: u32,
            lp_module_name: *const c_void,
            ph_module: *mut *mut c_void,
        ) -> i32;
        fn GetModuleFileNameW(
            h_module: *mut c_void,
            lp_filename: *mut u16,
            n_size: u32,
        ) -> u32;
    }

    type FnCuInit = unsafe extern "system" fn(flags: u32) -> CUresult;
    type FnCuDeviceGetCount = unsafe extern "system" fn(count: *mut i32) -> CUresult;
    type FnCuDeviceGet = unsafe extern "system" fn(device: *mut CUdevice, ordinal: i32) -> CUresult;
    type FnCuDeviceGetName =
        unsafe extern "system" fn(name: *mut u8, len: i32, dev: CUdevice) -> CUresult;
    type FnCuDeviceGetAttribute =
        unsafe extern "system" fn(pi: *mut i32, attrib: i32, dev: CUdevice) -> CUresult;
    type FnCuCtxCreateV2 =
        unsafe extern "system" fn(pctx: *mut CUcontext, flags: u32, dev: CUdevice) -> CUresult;
    type FnCuCtxSetCurrent = unsafe extern "system" fn(ctx: CUcontext) -> CUresult;
    type FnCuCtxDestroyV2 = unsafe extern "system" fn(ctx: CUcontext) -> CUresult;
    type FnCuModuleLoadData =
        unsafe extern "system" fn(module: *mut CUmodule, image: *const c_void) -> CUresult;
    type FnCuModuleUnload = unsafe extern "system" fn(hmod: CUmodule) -> CUresult;
    type FnCuModuleGetFunction = unsafe extern "system" fn(
        hfunc: *mut CUfunction,
        hmod: CUmodule,
        name: *const u8,
    ) -> CUresult;
    type FnCuMemAllocV2 =
        unsafe extern "system" fn(dptr: *mut CUdeviceptr, bytesize: usize) -> CUresult;
    type FnCuMemFreeV2 = unsafe extern "system" fn(dptr: CUdeviceptr) -> CUresult;
    type FnCuMemHostAlloc =
        unsafe extern "system" fn(pp: *mut *mut c_void, bytesize: usize, flags: u32) -> CUresult;
    type FnCuMemFreeHost = unsafe extern "system" fn(p: *mut c_void) -> CUresult;
    type FnCuMemcpyHtoDV2 = unsafe extern "system" fn(
        dst_device: CUdeviceptr,
        src_host: *const c_void,
        byte_count: usize,
    ) -> CUresult;
    type FnCuMemcpyDtoHV2 = unsafe extern "system" fn(
        dst_host: *mut c_void,
        src_device: CUdeviceptr,
        byte_count: usize,
    ) -> CUresult;
    type FnCuLaunchKernel = unsafe extern "system" fn(
        f: CUfunction,
        grid_dim_x: u32,
        grid_dim_y: u32,
        grid_dim_z: u32,
        block_dim_x: u32,
        block_dim_y: u32,
        block_dim_z: u32,
        shared_mem_bytes: u32,
        h_stream: CUstream,
        kernel_params: *mut *mut c_void,
        extra: *mut *mut c_void,
    ) -> CUresult;
    type FnCuCtxSynchronize = unsafe extern "system" fn() -> CUresult;
    type FnCuFuncSetAttribute =
        unsafe extern "system" fn(hfunc: CUfunction, attrib: i32, value: i32) -> CUresult;
    type FnCuGetErrorName =
        unsafe extern "system" fn(error: CUresult, p_str: *mut *const i8) -> CUresult;

    const CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT: i32 = 9;

    struct CudaDriverApi {
        hmodule: *mut c_void,
        cu_init: FnCuInit,
        cu_device_get_count: FnCuDeviceGetCount,
        cu_device_get: FnCuDeviceGet,
        cu_device_get_name: FnCuDeviceGetName,
        cu_device_get_attribute: FnCuDeviceGetAttribute,
        cu_ctx_create: FnCuCtxCreateV2,
        cu_ctx_set_current: FnCuCtxSetCurrent,
        cu_ctx_destroy: FnCuCtxDestroyV2,
        cu_module_load_data: FnCuModuleLoadData,
        cu_module_unload: Option<FnCuModuleUnload>,
        cu_module_get_function: FnCuModuleGetFunction,
        cu_mem_alloc: FnCuMemAllocV2,
        cu_mem_free: FnCuMemFreeV2,
        cu_mem_host_alloc: Option<FnCuMemHostAlloc>,
        cu_mem_free_host: Option<FnCuMemFreeHost>,
        cu_memcpy_htod: FnCuMemcpyHtoDV2,
        cu_memcpy_dtoh: FnCuMemcpyDtoHV2,
        cu_launch_kernel: FnCuLaunchKernel,
        cu_ctx_synchronize: FnCuCtxSynchronize,
        cu_func_set_attribute: Option<FnCuFuncSetAttribute>,
        cu_get_error_name: Option<FnCuGetErrorName>,
    }

    impl CudaDriverApi {
        unsafe fn load() -> Option<Self> {
            let hmodule = LoadLibraryA(b"nvcuda.dll\0".as_ptr());
            if hmodule.is_null() {
                return None;
            }

            macro_rules! load_req {
                ($sym:literal, $ty:ty) => {{
                    let p = GetProcAddress(hmodule, concat!($sym, "\0").as_ptr());
                    if p.is_null() {
                        FreeLibrary(hmodule);
                        return None;
                    }
                    std::mem::transmute::<*mut c_void, $ty>(p)
                }};
            }

            macro_rules! load_opt {
                ($sym:literal, $ty:ty) => {{
                    let p = GetProcAddress(hmodule, concat!($sym, "\0").as_ptr());
                    if p.is_null() {
                        None
                    } else {
                        Some(std::mem::transmute::<*mut c_void, $ty>(p))
                    }
                }};
            }

            Some(Self {
                hmodule,
                cu_init: load_req!("cuInit", FnCuInit),
                cu_device_get_count: load_req!("cuDeviceGetCount", FnCuDeviceGetCount),
                cu_device_get: load_req!("cuDeviceGet", FnCuDeviceGet),
                cu_device_get_name: load_req!("cuDeviceGetName", FnCuDeviceGetName),
                cu_device_get_attribute: load_req!("cuDeviceGetAttribute", FnCuDeviceGetAttribute),
                cu_ctx_create: load_req!("cuCtxCreate_v2", FnCuCtxCreateV2),
                cu_ctx_set_current: load_req!("cuCtxSetCurrent", FnCuCtxSetCurrent),
                cu_ctx_destroy: load_req!("cuCtxDestroy_v2", FnCuCtxDestroyV2),
                cu_module_load_data: load_req!("cuModuleLoadData", FnCuModuleLoadData),
                cu_module_unload: load_opt!("cuModuleUnload", FnCuModuleUnload),
                cu_module_get_function: load_req!("cuModuleGetFunction", FnCuModuleGetFunction),
                cu_mem_alloc: load_req!("cuMemAlloc_v2", FnCuMemAllocV2),
                cu_mem_free: load_req!("cuMemFree_v2", FnCuMemFreeV2),
                cu_mem_host_alloc: load_opt!("cuMemHostAlloc", FnCuMemHostAlloc),
                cu_mem_free_host: load_opt!("cuMemFreeHost", FnCuMemFreeHost),
                cu_memcpy_htod: load_req!("cuMemcpyHtoD_v2", FnCuMemcpyHtoDV2),
                cu_memcpy_dtoh: load_req!("cuMemcpyDtoH_v2", FnCuMemcpyDtoHV2),
                cu_launch_kernel: load_req!("cuLaunchKernel", FnCuLaunchKernel),
                cu_ctx_synchronize: load_req!("cuCtxSynchronize", FnCuCtxSynchronize),
                cu_func_set_attribute: load_opt!("cuFuncSetAttribute", FnCuFuncSetAttribute),
                cu_get_error_name: load_opt!("cuGetErrorName", FnCuGetErrorName),
            })
        }

        fn format_err(&self, op: &str, code: CUresult) -> String {
            if let Some(get_name) = self.cu_get_error_name {
                let mut ptr: *const i8 = std::ptr::null();
                unsafe {
                    if get_name(code, &mut ptr) == CUDA_SUCCESS && !ptr.is_null() {
                        if let Ok(name) = CStr::from_ptr(ptr).to_str() {
                            return format!("{op} failed: {name} ({code})");
                        }
                    }
                }
            }
            format!("{op} failed with CUDA error {code}")
        }

        #[inline]
        fn check(&self, op: &str, code: CUresult) -> Result<(), String> {
            if code == CUDA_SUCCESS {
                Ok(())
            } else {
                Err(self.format_err(op, code))
            }
        }
    }

    struct GpuBuffer {
        ptr: CUdeviceptr,
        cap_bytes: usize,
    }

    impl GpuBuffer {
        fn empty() -> Self {
            Self {
                ptr: 0,
                cap_bytes: 0,
            }
        }

        fn ensure(&mut self, api: &CudaDriverApi, min_bytes: usize) -> Result<CUdeviceptr, String> {
            let need = min_bytes.max(1);
            if self.ptr != 0 && self.cap_bytes >= need {
                return Ok(self.ptr);
            }
            if self.ptr != 0 {
                unsafe {
                    let _ = (api.cu_mem_free)(self.ptr);
                }
                self.ptr = 0;
                self.cap_bytes = 0;
            }
            let mut new_ptr: CUdeviceptr = 0;
            let res = unsafe { (api.cu_mem_alloc)(&mut new_ptr, need) };
            api.check("cuMemAlloc_v2", res)?;
            self.ptr = new_ptr;
            self.cap_bytes = need;
            Ok(new_ptr)
        }

        unsafe fn free(&mut self, api: &CudaDriverApi) {
            if self.ptr != 0 {
                let _ = (api.cu_mem_free)(self.ptr);
                self.ptr = 0;
                self.cap_bytes = 0;
            }
        }
    }

    struct PinnedFeatureBuf {
        ptr: *mut GpuAudioFeatures,
        cap_elems: usize,
        is_pinned: bool,
        fallback: Vec<GpuAudioFeatures>,
    }

    impl Default for PinnedFeatureBuf {
        fn default() -> Self {
            Self {
                ptr: std::ptr::null_mut(),
                cap_elems: 0,
                is_pinned: false,
                fallback: Vec::new(),
            }
        }
    }

    impl PinnedFeatureBuf {
        fn ensure(&mut self, api: &CudaDriverApi, elems: usize) -> &mut [GpuAudioFeatures] {
            let need = elems.max(1);
            if self.is_pinned && self.cap_elems >= need {
                return unsafe { std::slice::from_raw_parts_mut(self.ptr, elems) };
            }
            if let (Some(alloc), Some(free)) = (api.cu_mem_host_alloc, api.cu_mem_free_host) {
                if self.is_pinned && !self.ptr.is_null() {
                    unsafe {
                        let _ = free(self.ptr as *mut c_void);
                    }
                    self.ptr = std::ptr::null_mut();
                    self.cap_elems = 0;
                    self.is_pinned = false;
                }
                let alloc_elems = need.next_power_of_two().max(64);
                let bytes = alloc_elems * std::mem::size_of::<GpuAudioFeatures>();
                let mut raw: *mut c_void = std::ptr::null_mut();
                if unsafe { alloc(&mut raw, bytes, 0) } == CUDA_SUCCESS && !raw.is_null() {
                    self.ptr = raw as *mut GpuAudioFeatures;
                    self.cap_elems = alloc_elems;
                    self.is_pinned = true;
                    return unsafe { std::slice::from_raw_parts_mut(self.ptr, elems) };
                }
            }
            if self.fallback.len() < elems {
                self.fallback.resize_with(elems, GpuAudioFeatures::default);
            }
            &mut self.fallback[..elems]
        }

        unsafe fn free(&mut self, api: &CudaDriverApi) {
            if self.is_pinned && !self.ptr.is_null() {
                if let Some(free) = api.cu_mem_free_host {
                    let _ = free(self.ptr as *mut c_void);
                }
                self.ptr = std::ptr::null_mut();
                self.cap_elems = 0;
                self.is_pinned = false;
            }
        }
    }

    #[derive(Default)]
    struct HostScratch {
        ctrl: Vec<u8>,
        freq: Vec<u16>,
        pw: Vec<u16>,
        ad: Vec<u8>,
        sr: Vec<u8>,
        cut: Vec<u8>,
        res: Vec<u8>,
        fmode: Vec<u8>,
        flags: Vec<u8>,
        rm: Vec<f32>,
        n_frames: Vec<i32>,
        dry_pad: Vec<f32>,
        out_flat: Vec<f32>,
        ep: Vec<f32>,
        mask_indices: Vec<i32>,
        gate_sec: Vec<f32>,
        out_feats: PinnedFeatureBuf,
    }

    struct DeviceScratch {
        ctrl: GpuBuffer,
        freq: GpuBuffer,
        pw: GpuBuffer,
        ad: GpuBuffer,
        sr: GpuBuffer,
        cut: GpuBuffer,
        res: GpuBuffer,
        fmode: GpuBuffer,
        flags: GpuBuffer,
        rm: GpuBuffer,
        n_frames: GpuBuffer,
        dry: GpuBuffer,
        out: GpuBuffer,
        ep: GpuBuffer,
        masks: GpuBuffer,
        mask_indices: GpuBuffer,
        dry_indices: GpuBuffer,
        gate_sec: GpuBuffer,
        feat_scratch: GpuBuffer,
        out_feats: GpuBuffer,
        mix_out: GpuBuffer,
        mix_ep: GpuBuffer,
        mix_specs: GpuBuffer,
    }

    impl DeviceScratch {
        fn new() -> Self {
            Self {
                ctrl: GpuBuffer::empty(),
                freq: GpuBuffer::empty(),
                pw: GpuBuffer::empty(),
                ad: GpuBuffer::empty(),
                sr: GpuBuffer::empty(),
                cut: GpuBuffer::empty(),
                res: GpuBuffer::empty(),
                fmode: GpuBuffer::empty(),
                flags: GpuBuffer::empty(),
                rm: GpuBuffer::empty(),
                n_frames: GpuBuffer::empty(),
                dry: GpuBuffer::empty(),
                out: GpuBuffer::empty(),
                ep: GpuBuffer::empty(),
                masks: GpuBuffer::empty(),
                mask_indices: GpuBuffer::empty(),
                dry_indices: GpuBuffer::empty(),
                gate_sec: GpuBuffer::empty(),
                feat_scratch: GpuBuffer::empty(),
                out_feats: GpuBuffer::empty(),
                mix_out: GpuBuffer::empty(),
                mix_ep: GpuBuffer::empty(),
                mix_specs: GpuBuffer::empty(),
            }
        }

        unsafe fn free_all(&mut self, api: &CudaDriverApi) {
            self.ctrl.free(api);
            self.freq.free(api);
            self.pw.free(api);
            self.ad.free(api);
            self.sr.free(api);
            self.cut.free(api);
            self.res.free(api);
            self.fmode.free(api);
            self.flags.free(api);
            self.rm.free(api);
            self.n_frames.free(api);
            self.dry.free(api);
            self.out.free(api);
            self.ep.free(api);
            self.masks.free(api);
            self.mask_indices.free(api);
            self.dry_indices.free(api);
            self.gate_sec.free(api);
            self.feat_scratch.free(api);
            self.out_feats.free(api);
            self.mix_out.free(api);
            self.mix_ep.free(api);
            self.mix_specs.free(api);
        }
    }

    struct CudaEngineInner {
        api: CudaDriverApi,
        ctx: CUcontext,
        module: CUmodule,
        fn_fused_batch: CUfunction,
        fn_fused_8580_aa: CUfunction,
        fn_fused_6581_aa: CUfunction,
        #[allow(dead_code)]
        fn_render_dry: CUfunction,
        fn_apply_filter_batch: CUfunction,
        fn_apply_filter_8580: CUfunction,
        fn_apply_filter_6581: Option<CUfunction>,
        #[allow(dead_code)]
        fn_transpose_f32: Option<CUfunction>,
        fn_extract_features: Option<CUfunction>,
        fn_mix_layers: Option<CUfunction>,
        d_tables_8580: CUdeviceptr,
        d_tables_6581: CUdeviceptr,
        mask_map: std::collections::HashMap<(u32, i32), usize>,
        h_masks: Vec<FeatureMasksGpu>,
        d_masks_uploaded_len: usize,
        dev_scratch: DeviceScratch,
        host_scratch: HostScratch,
    }

    // All CUDA operations on `ctx`, `module`, and reusable device buffers are serialized
    // by `Mutex<CudaEngineInner>` and bind `self.ctx` via `cuCtxSetCurrent` on every call.
    unsafe impl Send for CudaEngineInner {}

    impl Drop for CudaEngineInner {
        fn drop(&mut self) {
            unsafe {
                let _ = (self.api.cu_ctx_set_current)(self.ctx);
                self.host_scratch.out_feats.free(&self.api);
                self.dev_scratch.free_all(&self.api);
                if self.d_tables_8580 != 0 {
                    let _ = (self.api.cu_mem_free)(self.d_tables_8580);
                    self.d_tables_8580 = 0;
                }
                if self.d_tables_6581 != 0 {
                    let _ = (self.api.cu_mem_free)(self.d_tables_6581);
                    self.d_tables_6581 = 0;
                }
                if !self.module.is_null() {
                    if let Some(unload) = self.api.cu_module_unload {
                        let _ = unload(self.module);
                    }
                    self.module = std::ptr::null_mut();
                }
                if !self.ctx.is_null() {
                    let _ = (self.api.cu_ctx_destroy)(self.ctx);
                    self.ctx = std::ptr::null_mut();
                }
                if !self.api.hmodule.is_null() {
                    FreeLibrary(self.api.hmodule);
                    self.api.hmodule = std::ptr::null_mut();
                }
            }
        }
    }

    fn current_module_dir() -> Option<PathBuf> {
        let mut hmod: *mut c_void = std::ptr::null_mut();
        let fn_addr = current_module_dir as *const c_void;
        let ok = unsafe {
            GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS
                    | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                fn_addr,
                &mut hmod,
            )
        };
        if ok == 0 || hmod.is_null() {
            return None;
        }
        let mut buf = vec![0u16; 1024];
        let len = unsafe { GetModuleFileNameW(hmod, buf.as_mut_ptr(), buf.len() as u32) };
        if len == 0 || (len as usize) >= buf.len() {
            return None;
        }
        let os = OsString::from_wide(&buf[..len as usize]);
        PathBuf::from(os).parent().map(|p| p.to_path_buf())
    }

    fn try_read_ptx_file(path: &std::path::Path) -> Option<Vec<u8>> {
        let mut bytes = std::fs::read(path).ok()?;
        if bytes.is_empty() {
            return None;
        }
        if !bytes.ends_with(&[0]) {
            bytes.push(0);
        }
        Some(bytes)
    }

    fn load_ptx_image() -> Option<Vec<u8>> {
        if let Ok(env_path) = std::env::var("CHIPFORGE_CUDA_PTX") {
            let trimmed = env_path.trim();
            if !trimmed.is_empty() {
                if let Some(bytes) = try_read_ptx_file(std::path::Path::new(trimmed)) {
                    return Some(bytes);
                }
            }
        }

        let mut candidates: Vec<PathBuf> = Vec::new();
        if let Some(mod_dir) = current_module_dir() {
            candidates.push(mod_dir.join("resid_fp_batch.ptx"));
            candidates.push(mod_dir.join("cuda").join("build").join("resid_fp_batch.ptx"));
            let mut cur = Some(mod_dir.as_path());
            for _ in 0..5 {
                if let Some(dir) = cur {
                    candidates.push(dir.join("cuda").join("build").join("resid_fp_batch.ptx"));
                    candidates.push(
                        dir.join("native")
                            .join("chipforge_dsp")
                            .join("cuda")
                            .join("build")
                            .join("resid_fp_batch.ptx"),
                    );
                    cur = dir.parent();
                }
            }
        }

        if let Ok(exe_path) = std::env::current_exe() {
            if let Some(exe_dir) = exe_path.parent() {
                candidates.push(exe_dir.join("resid_fp_batch.ptx"));
                candidates.push(exe_dir.join("cuda").join("build").join("resid_fp_batch.ptx"));
                let mut cur = Some(exe_dir);
                for _ in 0..5 {
                    if let Some(dir) = cur {
                        candidates.push(dir.join("cuda").join("build").join("resid_fp_batch.ptx"));
                        candidates.push(
                            dir.join("native")
                                .join("chipforge_dsp")
                                .join("cuda")
                                .join("build")
                                .join("resid_fp_batch.ptx"),
                        );
                        cur = dir.parent();
                    }
                }
            }
        }

        if let Some(manifest_dir) = option_env!("CARGO_MANIFEST_DIR") {
            candidates.push(
                PathBuf::from(manifest_dir)
                    .join("cuda")
                    .join("build")
                    .join("resid_fp_batch.ptx"),
            );
        }

        candidates.push(PathBuf::from("resid_fp_batch.ptx"));
        candidates.push(PathBuf::from("cuda/build/resid_fp_batch.ptx"));
        candidates.push(PathBuf::from("native/chipforge_dsp/cuda/build/resid_fp_batch.ptx"));

        for path in candidates {
            if let Some(bytes) = try_read_ptx_file(&path) {
                return Some(bytes);
            }
        }

        #[allow(unknown_lints, unexpected_cfgs)]
        #[cfg(feature = "embed_cuda_ptx")]
        {
            let mut embedded = include_bytes!("../cuda/build/resid_fp_batch.ptx").to_vec();
            if !embedded.ends_with(&[0]) {
                embedded.push(0);
            }
            Some(embedded)
        }
        #[allow(unknown_lints, unexpected_cfgs)]
        #[cfg(not(feature = "embed_cuda_ptx"))]
        {
            None
        }
    }

    impl CudaEngineInner {
        fn ensure_mask_index(&mut self, sr: u32, midi_pitch: i32) -> Result<usize, String> {
            let key = (sr, midi_pitch);
            if let Some(&idx) = self.mask_map.get(&key) {
                return Ok(idx);
            }
            let boxed = build_feature_masks_gpu(sr, midi_pitch)?;
            let idx = self.h_masks.len();
            self.h_masks.push(*boxed);
            self.mask_map.insert(key, idx);
            Ok(idx)
        }

        fn upload_masks_if_needed(&mut self) -> Result<CUdeviceptr, String> {
            let bytes = self.h_masks.len() * std::mem::size_of::<FeatureMasksGpu>();
            let d_masks = self.dev_scratch.masks.ensure(&self.api, bytes)?;
            if self.d_masks_uploaded_len != self.h_masks.len() && !self.h_masks.is_empty() {
                unsafe {
                    self.api.check(
                        "cuMemcpyHtoD_v2(masks)",
                        (self.api.cu_memcpy_htod)(
                            d_masks,
                            self.h_masks.as_ptr() as *const c_void,
                            bytes,
                        ),
                    )?;
                }
                self.d_masks_uploaded_len = self.h_masks.len();
            }
            Ok(d_masks)
        }

        #[allow(clippy::too_many_arguments)]
        fn run_fused_to_device(
            &mut self,
            jobs: &[GpuNoteJob],
            order: Option<&[usize]>,
            n_frames: usize,
            samples_per_frame: usize,
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            peak_norm: bool,
        ) -> Result<(CUdeviceptr, CUdeviceptr), String> {
            let batch_size = jobs.len();
            let max_frames = n_frames.max(1);
            let spf = samples_per_frame.max(1);
            let sr = sample_rate.max(8000);

            unsafe {
                self.api
                    .check("cuCtxSetCurrent", (self.api.cu_ctx_set_current)(self.ctx))?;
            }

            let total_frames = batch_size
                .checked_mul(max_frames)
                .ok_or_else(|| "CUDA batch frame count overflow".to_string())?;
            let total_out = batch_size
                .checked_mul(n_out_samples)
                .ok_or_else(|| "CUDA batch output sample count overflow".to_string())?;

            {
                let hs = &mut self.host_scratch;
                hs.ctrl.resize(total_frames, 0);
                hs.freq.resize(total_frames, 0);
                hs.pw.resize(total_frames, 0x0800);
                hs.ad.resize(total_frames, 0);
                hs.sr.resize(total_frames, 0);
                hs.cut.resize(total_frames, 0xFF);
                hs.res.resize(total_frames, 0);
                hs.fmode.resize(total_frames, 0x90);
                hs.flags.resize(batch_size, 0);
                hs.rm.resize(batch_size, 1.0);
                hs.n_frames.resize(batch_size, max_frames as i32);

                for i in 0..batch_size {
                    let job = &jobs[order.map_or(i, |o| o[i])];
                    let base = i * max_frames;
                    let end = base + max_frames;
                    pack_slice_padded(&mut hs.ctrl[base..end], &job.frame_ctrl, 0);
                    pack_slice_padded(&mut hs.freq[base..end], &job.frame_freq, 0);
                    pack_slice_padded(&mut hs.pw[base..end], &job.frame_pw, 0x0800);
                    pack_slice_padded(&mut hs.ad[base..end], &job.frame_ad, 0);
                    pack_slice_padded(&mut hs.sr[base..end], &job.frame_sr, 0);
                    pack_slice_padded(&mut hs.cut[base..end], &job.frame_cut, 0xFF);
                    pack_slice_padded(&mut hs.res[base..end], &job.frame_res, 0);
                    pack_slice_padded(&mut hs.fmode[base..end], &job.frame_fmode, 0x90);

                    let mut fl = 0u8;
                    if job.voice_is_filtered {
                        fl |= RESID_FLAG_VOICE_FILTERED;
                    }
                    if is_6581 {
                        fl |= RESID_FLAG_IS_6581;
                    }
                    if job.trim_test_f0 {
                        fl |= RESID_FLAG_TRIM_TEST_F0;
                    }
                    if peak_norm {
                        fl |= RESID_FLAG_PEAK_NORM;
                    }
                    hs.flags[i] = fl;
                    hs.rm[i] = job.ring_mod_ratio;

                    let job_nf = job
                        .frame_ctrl
                        .len()
                        .min(job.frame_freq.len())
                        .min(job.frame_pw.len())
                        .min(job.frame_ad.len())
                        .min(job.frame_sr.len())
                        .clamp(1, max_frames);
                    hs.n_frames[i] = job_nf as i32;
                }
            }

            let d_ctrl = self.dev_scratch.ctrl.ensure(&self.api, total_frames)?;
            let d_freq = self
                .dev_scratch
                .freq
                .ensure(&self.api, total_frames * std::mem::size_of::<u16>())?;
            let d_pw = self
                .dev_scratch
                .pw
                .ensure(&self.api, total_frames * std::mem::size_of::<u16>())?;
            let d_ad = self.dev_scratch.ad.ensure(&self.api, total_frames)?;
            let d_sr = self.dev_scratch.sr.ensure(&self.api, total_frames)?;
            let d_cut = self.dev_scratch.cut.ensure(&self.api, total_frames)?;
            let d_res = self.dev_scratch.res.ensure(&self.api, total_frames)?;
            let d_fmode = self.dev_scratch.fmode.ensure(&self.api, total_frames)?;
            let d_flags = self.dev_scratch.flags.ensure(&self.api, batch_size)?;
            let d_rm = self
                .dev_scratch
                .rm
                .ensure(&self.api, batch_size * std::mem::size_of::<f32>())?;
            let d_n_frames = self
                .dev_scratch
                .n_frames
                .ensure(&self.api, batch_size * std::mem::size_of::<i32>())?;
            let d_out = self
                .dev_scratch
                .out
                .ensure(&self.api, total_out * std::mem::size_of::<f32>())?;
            let d_ep = self
                .dev_scratch
                .ep
                .ensure(&self.api, batch_size * std::mem::size_of::<f32>())?;

            unsafe {
                let api = &self.api;
                let hs = &self.host_scratch;
                api.check(
                    "cuMemcpyHtoD_v2(ctrl)",
                    (api.cu_memcpy_htod)(d_ctrl, hs.ctrl.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(freq)",
                    (api.cu_memcpy_htod)(
                        d_freq,
                        hs.freq.as_ptr() as *const c_void,
                        total_frames * std::mem::size_of::<u16>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(pw)",
                    (api.cu_memcpy_htod)(
                        d_pw,
                        hs.pw.as_ptr() as *const c_void,
                        total_frames * std::mem::size_of::<u16>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(ad)",
                    (api.cu_memcpy_htod)(d_ad, hs.ad.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(sr)",
                    (api.cu_memcpy_htod)(d_sr, hs.sr.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(cut)",
                    (api.cu_memcpy_htod)(d_cut, hs.cut.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(res)",
                    (api.cu_memcpy_htod)(d_res, hs.res.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(fmode)",
                    (api.cu_memcpy_htod)(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(flags)",
                    (api.cu_memcpy_htod)(d_flags, hs.flags.as_ptr() as *const c_void, batch_size),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(rm)",
                    (api.cu_memcpy_htod)(
                        d_rm,
                        hs.rm.as_ptr() as *const c_void,
                        batch_size * std::mem::size_of::<f32>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(n_frames)",
                    (api.cu_memcpy_htod)(
                        d_n_frames,
                        hs.n_frames.as_ptr() as *const c_void,
                        batch_size * std::mem::size_of::<i32>(),
                    ),
                )?;

                let kernel_fn = if aa_decimation {
                    if is_6581 {
                        self.fn_fused_6581_aa
                    } else {
                        self.fn_fused_8580_aa
                    }
                } else {
                    self.fn_fused_batch
                };

                let mut arg_t8580 = self.d_tables_8580;
                let mut arg_t6581 = self.d_tables_6581;
                let mut arg_ctrl = d_ctrl;
                let mut arg_freq = d_freq;
                let mut arg_pw = d_pw;
                let mut arg_ad = d_ad;
                let mut arg_sr = d_sr;
                let mut arg_cut = d_cut;
                let mut arg_res = d_res;
                let mut arg_fmode = d_fmode;
                let mut arg_flags = d_flags;
                let mut arg_rm = d_rm;
                let mut arg_n_frames = d_n_frames;
                let mut arg_out = d_out;
                let mut arg_ep = d_ep;
                let mut arg_batch = batch_size as i32;
                let mut arg_max_frames = max_frames as i32;
                let mut arg_spf = spf as i32;
                let mut arg_n_out = n_out_samples as i32;
                let mut arg_sr_hz = sr;
                let mut arg_aa = if aa_decimation { 1i32 } else { 0i32 };
                let mut arg_out_note_stride = n_out_samples as i32;
                let mut arg_out_sample_stride = 1i32;

                let mut params: [*mut c_void; 23] = [
                    (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_ctrl) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_freq) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_pw) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_ad) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_sr) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_flags) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_rm) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_n_frames) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_ep) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_batch) as *mut i32 as *mut c_void,
                    (&mut arg_max_frames) as *mut i32 as *mut c_void,
                    (&mut arg_spf) as *mut i32 as *mut c_void,
                    (&mut arg_n_out) as *mut i32 as *mut c_void,
                    (&mut arg_sr_hz) as *mut u32 as *mut c_void,
                    (&mut arg_aa) as *mut i32 as *mut c_void,
                    (&mut arg_out_note_stride) as *mut i32 as *mut c_void,
                    (&mut arg_out_sample_stride) as *mut i32 as *mut c_void,
                ];

                let block_dim = optimal_fused_block_dim(batch_size);
                let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;

                api.check(
                    "cuLaunchKernel(resid_fp_render_fused)",
                    (api.cu_launch_kernel)(
                        kernel_fn,
                        grid_dim,
                        1,
                        1,
                        block_dim,
                        1,
                        1,
                        0,
                        std::ptr::null_mut(),
                        params.as_mut_ptr(),
                        std::ptr::null_mut(),
                    ),
                )?;
            }
            Ok((d_out, d_ep))
        }

        #[allow(clippy::too_many_arguments)]
        fn run_filter_grid_to_device(
            &mut self,
            dry_wavs: &[&[f32]],
            dry_indices: Option<&[i32]>,
            trim_f0_per_job: Option<&[bool]>,
            n_frames: usize,
            samples_per_frame: usize,
            filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            trim_test_f0_default: bool,
            peak_norm: bool,
        ) -> Result<CUdeviceptr, String> {
            let batch_size = filter_frames.len();
            let n_dry_bufs = dry_wavs.len().max(1);
            let max_frames = n_frames.max(1);
            let spf = samples_per_frame.max(1);
            let sr = sample_rate.max(8000);
            let os = if aa_decimation { 4usize } else { 1usize };
            let expected_dry = n_out_samples
                .checked_mul(os)
                .ok_or_else(|| "CUDA dry sample count overflow".to_string())?;

            unsafe {
                self.api
                    .check("cuCtxSetCurrent", (self.api.cu_ctx_set_current)(self.ctx))?;
            }

            let total_frames = batch_size
                .checked_mul(max_frames)
                .ok_or_else(|| "CUDA filter grid frame count overflow".to_string())?;
            let total_out = batch_size
                .checked_mul(n_out_samples)
                .ok_or_else(|| "CUDA filter grid output count overflow".to_string())?;
            let total_dry = n_dry_bufs
                .checked_mul(expected_dry)
                .ok_or_else(|| "CUDA dry buffer total count overflow".to_string())?;

            {
                let hs = &mut self.host_scratch;
                hs.cut.resize(total_frames, 0xFF);
                hs.res.resize(total_frames, 0);
                hs.fmode.resize(total_frames, 0x90);
                hs.flags.resize(batch_size, 0);

                for (i, (cut, res, fmode, voice_filtered)) in filter_frames.iter().enumerate() {
                    let base = i * max_frames;
                    let end = base + max_frames;
                    pack_slice_padded(&mut hs.cut[base..end], cut, 0xFF);
                    pack_slice_padded(&mut hs.res[base..end], res, 0);
                    pack_slice_padded(&mut hs.fmode[base..end], fmode, 0x90);

                    let trim_f0 = trim_f0_per_job
                        .and_then(|s| s.get(i).copied())
                        .unwrap_or(trim_test_f0_default);
                    let mut fl = 0u8;
                    if *voice_filtered {
                        fl |= RESID_FLAG_VOICE_FILTERED;
                    }
                    if is_6581 {
                        fl |= RESID_FLAG_IS_6581;
                    }
                    if trim_f0 {
                        fl |= RESID_FLAG_TRIM_TEST_F0;
                    }
                    if peak_norm {
                        fl |= RESID_FLAG_PEAK_NORM;
                    }
                    hs.flags[i] = fl;
                }
            }

            let d_dry = self
                .dev_scratch
                .dry
                .ensure(&self.api, total_dry * std::mem::size_of::<f32>())?;
            let d_dry_indices = if dry_indices.is_some() {
                self.dev_scratch
                    .dry_indices
                    .ensure(&self.api, batch_size * std::mem::size_of::<i32>())?
            } else {
                0
            };
            let d_cut = self.dev_scratch.cut.ensure(&self.api, total_frames)?;
            let d_res = self.dev_scratch.res.ensure(&self.api, total_frames)?;
            let d_fmode = self.dev_scratch.fmode.ensure(&self.api, total_frames)?;
            let d_flags = self.dev_scratch.flags.ensure(&self.api, batch_size)?;
            let d_out = self
                .dev_scratch
                .out
                .ensure(&self.api, total_out * std::mem::size_of::<f32>())?;

            let dry_src_ptr = if dry_wavs.len() == 1 && dry_wavs[0].len() >= expected_dry {
                dry_wavs[0].as_ptr()
            } else {
                let dp = &mut self.host_scratch.dry_pad;
                dp.clear();
                dp.resize(total_dry, 0.0);
                for (bi, dw) in dry_wavs.iter().enumerate() {
                    let off = bi * expected_dry;
                    let copy_n = dw.len().min(expected_dry);
                    dp[off..off + copy_n].copy_from_slice(&dw[..copy_n]);
                }
                dp.as_ptr()
            };

            unsafe {
                let api = &self.api;
                let hs = &self.host_scratch;
                api.check(
                    "cuMemcpyHtoD_v2(dry)",
                    (api.cu_memcpy_htod)(
                        d_dry,
                        dry_src_ptr as *const c_void,
                        total_dry * std::mem::size_of::<f32>(),
                    ),
                )?;
                if let Some(d_idx) = dry_indices {
                    api.check(
                        "cuMemcpyHtoD_v2(dry_indices)",
                        (api.cu_memcpy_htod)(
                            d_dry_indices,
                            d_idx.as_ptr() as *const c_void,
                            batch_size * std::mem::size_of::<i32>(),
                        ),
                    )?;
                }
                api.check(
                    "cuMemcpyHtoD_v2(cut)",
                    (api.cu_memcpy_htod)(d_cut, hs.cut.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(res)",
                    (api.cu_memcpy_htod)(d_res, hs.res.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(fmode)",
                    (api.cu_memcpy_htod)(d_fmode, hs.fmode.as_ptr() as *const c_void, total_frames),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(flags)",
                    (api.cu_memcpy_htod)(d_flags, hs.flags.as_ptr() as *const c_void, batch_size),
                )?;

                let kernel_fn = if is_6581 {
                    self.fn_apply_filter_6581.unwrap_or(self.fn_apply_filter_batch)
                } else {
                    self.fn_apply_filter_8580
                };

                let mut arg_t8580 = self.d_tables_8580;
                let mut arg_t6581 = self.d_tables_6581;
                let mut arg_dry = d_dry;
                let mut arg_dry_indices: CUdeviceptr = d_dry_indices;
                let mut arg_cut = d_cut;
                let mut arg_res = d_res;
                let mut arg_fmode = d_fmode;
                let mut arg_flags = d_flags;
                let mut arg_note_n_frames: CUdeviceptr = 0;
                let mut arg_out = d_out;
                let mut arg_batch = batch_size as i32;
                let mut arg_max_frames = max_frames as i32;
                let mut arg_spf = spf as i32;
                let mut arg_n_out = n_out_samples as i32;
                let mut arg_sr_hz = sr;
                let mut arg_aa = if aa_decimation { 1i32 } else { 0i32 };
                let mut arg_dry_note_stride = if dry_indices.is_some() {
                    expected_dry as i32
                } else {
                    0i32
                };
                let mut arg_dry_sample_stride = 1i32;
                let mut arg_out_note_stride = n_out_samples as i32;
                let mut arg_out_sample_stride = 1i32;

                let mut params: [*mut c_void; 20] = [
                    (&mut arg_t8580) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_t6581) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_dry) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_dry_indices) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_cut) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_res) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_fmode) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_flags) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_note_n_frames) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_batch) as *mut i32 as *mut c_void,
                    (&mut arg_max_frames) as *mut i32 as *mut c_void,
                    (&mut arg_spf) as *mut i32 as *mut c_void,
                    (&mut arg_n_out) as *mut i32 as *mut c_void,
                    (&mut arg_sr_hz) as *mut u32 as *mut c_void,
                    (&mut arg_aa) as *mut i32 as *mut c_void,
                    (&mut arg_dry_note_stride) as *mut i32 as *mut c_void,
                    (&mut arg_dry_sample_stride) as *mut i32 as *mut c_void,
                    (&mut arg_out_note_stride) as *mut i32 as *mut c_void,
                    (&mut arg_out_sample_stride) as *mut i32 as *mut c_void,
                ];

                let block_dim = optimal_filter_block_dim(batch_size);
                let grid_dim = ((batch_size as u32) + block_dim - 1) / block_dim;

                api.check(
                    "cuLaunchKernel(resid_fp_apply_filter)",
                    (api.cu_launch_kernel)(
                        kernel_fn,
                        grid_dim,
                        1,
                        1,
                        block_dim,
                        1,
                        1,
                        0,
                        std::ptr::null_mut(),
                        params.as_mut_ptr(),
                        std::ptr::null_mut(),
                    ),
                )?;
            }
            Ok(d_out)
        }

        #[allow(clippy::too_many_arguments)]
        fn extract_features_from_device(
            &mut self,
            d_samples: CUdeviceptr,
            d_ep: CUdeviceptr,
            env_peak_scalar: f32,
            midi_pitches: &[i32],
            gate_secs: &[Option<f64>],
            batch_size: usize,
            n_out_samples: usize,
            sample_rate: u32,
        ) -> Result<Vec<AudioFeatures>, String> {
            let trace = cuda_trace_enabled();
            let t_start = if trace { Some(Instant::now()) } else { None };
            let fn_feat = self
                .fn_extract_features
                .ok_or_else(|| "CUDA PTX lacks resid_fp_extract_features_batch".to_string())?;
            let sr = sample_rate.max(8000);
            let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
            let win_len = hop * 2;
            let n_frames_est = if n_out_samples >= win_len {
                (n_out_samples - win_len) / hop + 1
            } else {
                1
            };
            if n_frames_est > RESID_FEAT_MAX_FRAMES {
                return Err(format!(
                    "n_frames {n_frames_est} exceeds CUDA feature limit {RESID_FEAT_MAX_FRAMES}"
                ));
            }

            {
                let mut m_indices = Vec::with_capacity(batch_size);
                for i in 0..batch_size {
                    let pitch = midi_pitches.get(i).copied().unwrap_or(midi_pitches[0]);
                    m_indices.push(self.ensure_mask_index(sr, pitch)? as i32);
                }
                let hs = &mut self.host_scratch;
                hs.mask_indices = m_indices;
                hs.gate_sec.resize(batch_size, -1.0f32);
                for i in 0..batch_size {
                    let gs = gate_secs.get(i).copied().unwrap_or(gate_secs[0]);
                    hs.gate_sec[i] = match gs {
                        Some(v) => v as f32,
                        None => -1.0f32,
                    };
                }
            }

            let d_masks = self.upload_masks_if_needed()?;
            let d_mask_indices = self
                .dev_scratch
                .mask_indices
                .ensure(&self.api, batch_size * std::mem::size_of::<i32>())?;
            let d_gate_sec = self
                .dev_scratch
                .gate_sec
                .ensure(&self.api, batch_size * std::mem::size_of::<f32>())?;
            let scratch_bytes = batch_size
                .checked_mul(RESID_FEAT_SCRATCH_FLOATS * std::mem::size_of::<f32>())
                .ok_or_else(|| "CUDA feature scratch overflow".to_string())?;
            let d_feat_scratch = self.dev_scratch.feat_scratch.ensure(&self.api, scratch_bytes)?;
            let feats_bytes = batch_size
                .checked_mul(std::mem::size_of::<GpuAudioFeatures>())
                .ok_or_else(|| "CUDA GpuAudioFeatures size overflow".to_string())?;
            let d_out_feats = self.dev_scratch.out_feats.ensure(&self.api, feats_bytes)?;

            unsafe {
                let api = &self.api;
                let hs = &mut self.host_scratch;
                api.check(
                    "cuMemcpyHtoD_v2(mask_indices)",
                    (api.cu_memcpy_htod)(
                        d_mask_indices,
                        hs.mask_indices.as_ptr() as *const c_void,
                        batch_size * std::mem::size_of::<i32>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyHtoD_v2(gate_sec)",
                    (api.cu_memcpy_htod)(
                        d_gate_sec,
                        hs.gate_sec.as_ptr() as *const c_void,
                        batch_size * std::mem::size_of::<f32>(),
                    ),
                )?;

                let mut arg_samples = d_samples;
                let mut arg_ep = d_ep;
                let mut arg_gate = d_gate_sec;
                let mut arg_masks = d_masks;
                let mut arg_mask_idx = d_mask_indices;
                let mut arg_scratch = d_feat_scratch;
                let mut arg_out_feats = d_out_feats;
                let mut arg_batch = batch_size as i32;
                let mut arg_n_out = n_out_samples as i32;
                let mut arg_stride = n_out_samples as i32;
                let mut arg_ep_scalar = env_peak_scalar;

                let mut params: [*mut c_void; 11] = [
                    (&mut arg_samples) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_ep) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_gate) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_masks) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_mask_idx) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_scratch) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_out_feats) as *mut CUdeviceptr as *mut c_void,
                    (&mut arg_batch) as *mut i32 as *mut c_void,
                    (&mut arg_n_out) as *mut i32 as *mut c_void,
                    (&mut arg_stride) as *mut i32 as *mut c_void,
                    (&mut arg_ep_scalar) as *mut f32 as *mut c_void,
                ];

                if trace {
                    let _ = (api.cu_ctx_synchronize)();
                }
                let t_before_feat = if trace { Some(Instant::now()) } else { None };
                api.check(
                    "cuLaunchKernel(resid_fp_extract_features_batch)",
                    (api.cu_launch_kernel)(
                        fn_feat,
                        batch_size as u32,
                        1,
                        1,
                        256,
                        1,
                        1,
                        0,
                        std::ptr::null_mut(),
                        params.as_mut_ptr(),
                        std::ptr::null_mut(),
                    ),
                )?;
                if trace {
                    let _ = (api.cu_ctx_synchronize)();
                }
                let t_after_feat = if trace { Some(Instant::now()) } else { None };
                let out_slice = hs.out_feats.ensure(api, batch_size);
                api.check(
                    "cuMemcpyDtoH_v2(out_feats)",
                    (api.cu_memcpy_dtoh)(
                        out_slice.as_mut_ptr() as *mut c_void,
                        d_out_feats,
                        feats_bytes,
                    ),
                )?;
                let t_after_d2h = if trace { Some(Instant::now()) } else { None };

                let res: Vec<AudioFeatures> = if batch_size >= 64 {
                    use rayon::prelude::*;
                    out_slice.par_iter().map(|gf| gf.to_audio_features()).collect()
                } else {
                    out_slice.iter().map(|gf| gf.to_audio_features()).collect()
                };
                if let (Some(t0), Some(t1), Some(t2), Some(t3)) =
                    (t_start, t_before_feat, t_after_feat, t_after_d2h)
                {
                    let t4 = Instant::now();
                    eprintln!(
                        "[CUDA_TRACE] N={} n_out={} | prev_kern+prep={:.2}ms | feat_kern={:.2}ms | d2h({:.1}MB)={:.2}ms | cpu_conv={:.2}ms",
                        batch_size,
                        n_out_samples,
                        t1.duration_since(t0).as_secs_f64() * 1e3,
                        t2.duration_since(t1).as_secs_f64() * 1e3,
                        feats_bytes as f64 / (1024.0 * 1024.0),
                        t3.duration_since(t2).as_secs_f64() * 1e3,
                        t4.duration_since(t3).as_secs_f64() * 1e3,
                    );
                }
                Ok(res)
            }
        }
    }

    const MAX_MICROBATCH_CHUNK: usize = 8192;

    struct MicroBatchSlot<T> {
        done: Mutex<Option<Result<T, String>>>,
        cv: Condvar,
    }

    impl<T> MicroBatchSlot<T> {
        fn new() -> Arc<Self> {
            Arc::new(Self {
                done: Mutex::new(None),
                cv: Condvar::new(),
            })
        }

        fn resolve(&self, res: Result<T, String>) {
            if let Ok(mut g) = self.done.lock() {
                if g.is_none() {
                    *g = Some(res);
                }
            }
            self.cv.notify_one();
        }
    }

    struct PendingFeatReq {
        jobs: Vec<GpuNoteJob>,
        midi_pitches: Vec<i32>,
        gate_secs: Vec<Option<f64>>,
        slot: Arc<MicroBatchSlot<Vec<AudioFeatures>>>,
    }

    struct PendingWavReq {
        jobs: Vec<GpuNoteJob>,
        slot: Arc<MicroBatchSlot<(Vec<Vec<f32>>, Vec<f32>)>>,
    }

    #[derive(Default)]
    struct MicroBatchState {
        leader_collecting: bool,
        feat_buckets: Vec<(MicroBatchMeta, Vec<PendingFeatReq>)>,
        wav_buckets: Vec<(MicroBatchMeta, Vec<PendingWavReq>)>,
        total_jobs: usize,
    }

    impl MicroBatchState {
        fn push_feat(&mut self, meta: MicroBatchMeta, req: PendingFeatReq) {
            self.total_jobs += req.jobs.len();
            if let Some((_, list)) = self.feat_buckets.iter_mut().find(|(k, _)| *k == meta) {
                list.push(req);
            } else {
                self.feat_buckets.push((meta, vec![req]));
            }
        }

        fn push_wav(&mut self, meta: MicroBatchMeta, req: PendingWavReq) {
            self.total_jobs += req.jobs.len();
            if let Some((_, list)) = self.wav_buckets.iter_mut().find(|(k, _)| *k == meta) {
                list.push(req);
            } else {
                self.wav_buckets.push((meta, vec![req]));
            }
        }

        fn max_bucket_jobs(&self) -> usize {
            let max_f = self
                .feat_buckets
                .iter()
                .map(|(_, v)| v.iter().map(|r| r.jobs.len()).sum::<usize>())
                .max()
                .unwrap_or(0);
            let max_w = self
                .wav_buckets
                .iter()
                .map(|(_, v)| v.iter().map(|r| r.jobs.len()).sum::<usize>())
                .max()
                .unwrap_or(0);
            max_f.max(max_w)
        }
    }

    struct DrainedMicroBatch {
        feat_buckets: Vec<(MicroBatchMeta, Vec<PendingFeatReq>)>,
        wav_buckets: Vec<(MicroBatchMeta, Vec<PendingWavReq>)>,
    }

    impl Drop for DrainedMicroBatch {
        fn drop(&mut self) {
            for (_, reqs) in self.feat_buckets.drain(..) {
                for req in reqs {
                    req.slot
                        .resolve(Err("CUDA micro-batch leader aborted unexpectedly".to_string()));
                }
            }
            for (_, reqs) in self.wav_buckets.drain(..) {
                for req in reqs {
                    req.slot
                        .resolve(Err("CUDA micro-batch leader aborted unexpectedly".to_string()));
                }
            }
        }
    }

    pub struct CudaResidEngine {
        device_name: String,
        sm_major: i32,
        sm_minor: i32,
        multiprocessor_count: i32,
        inner: Mutex<CudaEngineInner>,
        mb_state: Mutex<MicroBatchState>,
        mb_leader_cv: Condvar,
        epoch_start: Instant,
        last_concurrent_ms: AtomicU64,
        mb_launches: AtomicU64,
        mb_total_jobs: AtomicU64,
    }

    impl CudaResidEngine {
        pub fn try_init() -> Option<Self> {
            if let Ok(dis) = std::env::var("CHIPFORGE_DISABLE_CUDA") {
                let d = dis.trim().to_ascii_lowercase();
                if d == "1" || d == "true" || d == "yes" {
                    return None;
                }
            }

            let ptx_bytes = load_ptx_image()?;
            let api = unsafe { CudaDriverApi::load()? };

            unsafe {
                if (api.cu_init)(0) != CUDA_SUCCESS {
                    FreeLibrary(api.hmodule);
                    return None;
                }

                let mut dev_count: i32 = 0;
                if (api.cu_device_get_count)(&mut dev_count) != CUDA_SUCCESS || dev_count <= 0 {
                    FreeLibrary(api.hmodule);
                    return None;
                }

                let mut best_dev: Option<(CUdevice, i32, i32, i32, String)> = None;
                for ord in 0..dev_count {
                    let mut dev: CUdevice = 0;
                    if (api.cu_device_get)(&mut dev, ord) != CUDA_SUCCESS {
                        continue;
                    }
                    let mut major: i32 = 0;
                    let mut minor: i32 = 0;
                    let mut mps: i32 = 0;
                    if (api.cu_device_get_attribute)(
                        &mut major,
                        CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR,
                        dev,
                    ) != CUDA_SUCCESS
                    {
                        continue;
                    }
                    if (api.cu_device_get_attribute)(
                        &mut minor,
                        CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR,
                        dev,
                    ) != CUDA_SUCCESS
                    {
                        minor = 0;
                    }
                    if major < 7 {
                        continue;
                    }
                    let _ = (api.cu_device_get_attribute)(
                        &mut mps,
                        CU_DEVICE_ATTRIBUTE_MULTIPROCESSOR_COUNT,
                        dev,
                    );
                    let mut name_buf = [0u8; 256];
                    let name = if (api.cu_device_get_name)(
                        name_buf.as_mut_ptr(),
                        name_buf.len() as i32,
                        dev,
                    ) == CUDA_SUCCESS
                    {
                        let end = name_buf
                            .iter()
                            .position(|&b| b == 0)
                            .unwrap_or(name_buf.len());
                        String::from_utf8_lossy(&name_buf[..end]).trim().to_string()
                    } else {
                        format!("CUDA Device #{ord}")
                    };

                    let score = (major * 100 + minor, mps);
                    let take = match &best_dev {
                        None => true,
                        Some((_, bmaj, bmin, bmps, _)) => score > (*bmaj * 100 + *bmin, *bmps),
                    };
                    if take {
                        best_dev = Some((dev, major, minor, mps, name));
                    }
                }

                let Some((dev, sm_major, sm_minor, multiprocessor_count, device_name)) = best_dev
                else {
                    FreeLibrary(api.hmodule);
                    return None;
                };

                let mut ctx: CUcontext = std::ptr::null_mut();
                if (api.cu_ctx_create)(&mut ctx, 0, dev) != CUDA_SUCCESS || ctx.is_null() {
                    FreeLibrary(api.hmodule);
                    return None;
                }

                let mut module: CUmodule = std::ptr::null_mut();
                if (api.cu_module_load_data)(&mut module, ptx_bytes.as_ptr() as *const c_void)
                    != CUDA_SUCCESS
                    || module.is_null()
                {
                    let _ = (api.cu_ctx_destroy)(ctx);
                    FreeLibrary(api.hmodule);
                    return None;
                }

                let get_fn = |sym: &[u8]| -> Option<CUfunction> {
                    let mut func: CUfunction = std::ptr::null_mut();
                    if (api.cu_module_get_function)(&mut func, module, sym.as_ptr()) == CUDA_SUCCESS
                        && !func.is_null()
                    {
                        Some(func)
                    } else {
                        None
                    }
                };

                let fn_fused_batch = get_fn(b"resid_fp_render_fused_batch\0");
                let fn_fused_8580_aa = get_fn(b"resid_fp_render_fused_8580_aa\0");
                let fn_fused_6581_aa = get_fn(b"resid_fp_render_fused_6581_aa\0");
                let fn_render_dry = get_fn(b"resid_fp_render_dry_batch\0");
                let fn_apply_filter_batch = get_fn(b"resid_fp_apply_filter_batch\0");
                let fn_apply_filter_8580 = get_fn(b"resid_fp_apply_filter_8580\0");
                let fn_apply_filter_6581 = get_fn(b"resid_fp_apply_filter_6581\0");
                let fn_transpose_f32 = get_fn(b"resid_fp_transpose_f32\0");
                let fn_extract_features = get_fn(b"resid_fp_extract_features_batch\0");
                let fn_mix_layers = get_fn(b"resid_fp_mix_layers_batch\0");

                // Request 100% shared memory carveout (100 KB on SM 8.9) for resid_fp_extract_features_batch
                // so 2 blocks x 40 KB = 80 KB fit concurrently per SM (2x occupancy: 16.7% -> 33.3%).
                if let (Some(fn_feat), Some(set_attr)) = (fn_extract_features, api.cu_func_set_attribute) {
                    let _ = set_attr(fn_feat, CU_FUNC_ATTRIBUTE_PREFERRED_SHARED_MEMORY_CARVEOUT, 100);
                }

                let (
                    Some(fn_fused_batch),
                    Some(fn_fused_8580_aa),
                    Some(fn_fused_6581_aa),
                    Some(fn_render_dry),
                    Some(fn_apply_filter_batch),
                    Some(fn_apply_filter_8580),
                ) = (
                    fn_fused_batch,
                    fn_fused_8580_aa,
                    fn_fused_6581_aa,
                    fn_render_dry,
                    fn_apply_filter_batch,
                    fn_apply_filter_8580,
                )
                else {
                    if let Some(unload) = api.cu_module_unload {
                        let _ = unload(module);
                    }
                    let _ = (api.cu_ctx_destroy)(ctx);
                    FreeLibrary(api.hmodule);
                    return None;
                };

                // Upload both ChipTablesGpu structs (8580 & 6581) once to persistent VRAM.
                let h_t8580 = ChipTablesGpu::from_chip_tables(chip_tables(false));
                let h_t6581 = ChipTablesGpu::from_chip_tables(chip_tables(true));
                let tbl_bytes = std::mem::size_of::<ChipTablesGpu>();

                let mut d_tables_8580: CUdeviceptr = 0;
                let mut d_tables_6581: CUdeviceptr = 0;
                let alloc_ok = (api.cu_mem_alloc)(&mut d_tables_8580, tbl_bytes) == CUDA_SUCCESS
                    && (api.cu_mem_alloc)(&mut d_tables_6581, tbl_bytes) == CUDA_SUCCESS
                    && (api.cu_memcpy_htod)(
                        d_tables_8580,
                        (&*h_t8580) as *const ChipTablesGpu as *const c_void,
                        tbl_bytes,
                    ) == CUDA_SUCCESS
                    && (api.cu_memcpy_htod)(
                        d_tables_6581,
                        (&*h_t6581) as *const ChipTablesGpu as *const c_void,
                        tbl_bytes,
                    ) == CUDA_SUCCESS;

                if !alloc_ok {
                    if d_tables_8580 != 0 {
                        let _ = (api.cu_mem_free)(d_tables_8580);
                    }
                    if d_tables_6581 != 0 {
                        let _ = (api.cu_mem_free)(d_tables_6581);
                    }
                    if let Some(unload) = api.cu_module_unload {
                        let _ = unload(module);
                    }
                    let _ = (api.cu_ctx_destroy)(ctx);
                    FreeLibrary(api.hmodule);
                    return None;
                }

                Some(Self {
                    device_name,
                    sm_major,
                    sm_minor,
                    multiprocessor_count,
                    inner: Mutex::new(CudaEngineInner {
                        api,
                        ctx,
                        module,
                        fn_fused_batch,
                        fn_fused_8580_aa,
                        fn_fused_6581_aa,
                        fn_render_dry,
                        fn_apply_filter_batch,
                        fn_apply_filter_8580,
                        fn_apply_filter_6581,
                        fn_transpose_f32,
                        fn_extract_features,
                        fn_mix_layers,
                        d_tables_8580,
                        d_tables_6581,
                        mask_map: std::collections::HashMap::new(),
                        h_masks: Vec::new(),
                        d_masks_uploaded_len: 0,
                        dev_scratch: DeviceScratch::new(),
                        host_scratch: HostScratch::default(),
                    }),
                    mb_state: Mutex::new(MicroBatchState::default()),
                    mb_leader_cv: Condvar::new(),
                    epoch_start: Instant::now(),
                    last_concurrent_ms: AtomicU64::new(0),
                    mb_launches: AtomicU64::new(0),
                    mb_total_jobs: AtomicU64::new(0),
                })
            }
        }

        pub fn device_name(&self) -> &str {
            &self.device_name
        }

        pub fn sm_major(&self) -> i32 {
            self.sm_major
        }

        pub fn sm_minor(&self) -> i32 {
            self.sm_minor
        }

        pub fn multiprocessor_count(&self) -> i32 {
            self.multiprocessor_count
        }

        pub fn has_gpu_feature_extraction(&self) -> bool {
            self.inner
                .lock()
                .map(|g| g.fn_extract_features.is_some())
                .unwrap_or(false)
        }

        pub fn has_cross_sid_mix_gpu(&self) -> bool {
            self.inner
                .lock()
                .map(|g| g.fn_extract_features.is_some() && g.fn_mix_layers.is_some())
                .unwrap_or(false)
        }

        pub fn has_concurrent_callers(&self) -> bool {
            let last = self.last_concurrent_ms.load(Ordering::Relaxed);
            if last == 0 {
                return false;
            }
            let now = self.epoch_start.elapsed().as_millis().min(u64::MAX as u128) as u64;
            now.saturating_sub(last) < 2000
        }

        pub fn microbatch_stats(&self) -> (u64, u64) {
            (
                self.mb_launches.load(Ordering::Relaxed),
                self.mb_total_jobs.load(Ordering::Relaxed),
            )
        }

        fn flush_drained_microbatch(&self, mut drained: DrainedMicroBatch) {
            for (meta, mut reqs) in drained.feat_buckets.drain(..) {
                while !reqs.is_empty() {
                    let mut take_count = 0usize;
                    let mut chunk_jobs_len = 0usize;
                    while take_count < reqs.len() {
                        let next_len = reqs[take_count].jobs.len();
                        if take_count > 0 && chunk_jobs_len + next_len > MAX_MICROBATCH_CHUNK {
                            break;
                        }
                        chunk_jobs_len += next_len;
                        take_count += 1;
                    }
                    let chunk: Vec<PendingFeatReq> = reqs.drain(..take_count).collect();
                    let mut all_jobs = Vec::with_capacity(chunk_jobs_len);
                    let mut all_pitches = Vec::with_capacity(chunk_jobs_len);
                    let mut all_gates = Vec::with_capacity(chunk_jobs_len);
                    let mut slots = Vec::with_capacity(chunk.len());
                    for r in chunk {
                        let len = r.jobs.len();
                        all_jobs.extend(r.jobs);
                        all_pitches.extend(r.midi_pitches);
                        all_gates.extend(r.gate_secs);
                        slots.push((r.slot, len));
                    }

                    self.mb_launches.fetch_add(1, Ordering::Relaxed);
                    self.mb_total_jobs
                        .fetch_add(chunk_jobs_len as u64, Ordering::Relaxed);

                    match self.render_fused_features_batch_ex(
                        &all_jobs,
                        &all_pitches,
                        &all_gates,
                        meta.n_frames,
                        meta.samples_per_frame,
                        meta.n_out_samples,
                        meta.sample_rate,
                        meta.is_6581,
                        meta.aa_decimation,
                        meta.peak_norm,
                    ) {
                        Ok(all_feats) => {
                            let mut rest = all_feats.into_iter();
                            for (slot, len) in slots {
                                let part: Vec<AudioFeatures> = rest.by_ref().take(len).collect();
                                slot.resolve(Ok(part));
                            }
                        }
                        Err(e) => {
                            for (slot, _) in slots {
                                slot.resolve(Err(e.clone()));
                            }
                        }
                    }
                }
            }

            for (meta, mut reqs) in drained.wav_buckets.drain(..) {
                while !reqs.is_empty() {
                    let mut take_count = 0usize;
                    let mut chunk_jobs_len = 0usize;
                    while take_count < reqs.len() {
                        let next_len = reqs[take_count].jobs.len();
                        if take_count > 0 && chunk_jobs_len + next_len > MAX_MICROBATCH_CHUNK {
                            break;
                        }
                        chunk_jobs_len += next_len;
                        take_count += 1;
                    }
                    let chunk: Vec<PendingWavReq> = reqs.drain(..take_count).collect();
                    let mut all_jobs = Vec::with_capacity(chunk_jobs_len);
                    let mut slots = Vec::with_capacity(chunk.len());
                    for r in chunk {
                        let len = r.jobs.len();
                        all_jobs.extend(r.jobs);
                        slots.push((r.slot, len));
                    }

                    self.mb_launches.fetch_add(1, Ordering::Relaxed);
                    self.mb_total_jobs
                        .fetch_add(chunk_jobs_len as u64, Ordering::Relaxed);

                    match self.render_fused_batch_ex(
                        &all_jobs,
                        meta.n_frames,
                        meta.samples_per_frame,
                        meta.n_out_samples,
                        meta.sample_rate,
                        meta.is_6581,
                        meta.aa_decimation,
                        meta.peak_norm,
                    ) {
                        Ok((all_wavs, all_eps)) => {
                            let mut wav_it = all_wavs.into_iter();
                            let mut ep_it = all_eps.into_iter();
                            for (slot, len) in slots {
                                let wav_part: Vec<Vec<f32>> = wav_it.by_ref().take(len).collect();
                                let ep_part: Vec<f32> = ep_it.by_ref().take(len).collect();
                                slot.resolve(Ok((wav_part, ep_part)));
                            }
                        }
                        Err(e) => {
                            for (slot, _) in slots {
                                slot.resolve(Err(e.clone()));
                            }
                        }
                    }
                }
            }
        }

        fn wait_leader_and_drain(&self) -> Option<DrainedMicroBatch> {
            let wait_ms = gpu_batch_wait_ms();
            let target_batch = gpu_target_batch();
            let idle_gap = Duration::from_millis(wait_ms.min(2));
            let mut guard = self.mb_state.lock().ok()?;
            if wait_ms > 0 && guard.max_bucket_jobs() < target_batch {
                let deadline = Instant::now() + Duration::from_millis(wait_ms);
                let mut prev_total = guard.total_jobs;
                loop {
                    if guard.max_bucket_jobs() >= target_batch {
                        break;
                    }
                    let now = Instant::now();
                    if now >= deadline {
                        break;
                    }
                    let rem = deadline.saturating_duration_since(now).min(idle_gap);
                    let (new_guard, wait_res) = self
                        .mb_leader_cv
                        .wait_timeout(guard, rem)
                        .ok()?;
                    guard = new_guard;
                    if guard.total_jobs == prev_total && wait_res.timed_out() {
                        // No new worker submitted within idle_gap -> flush immediately instead of idling!
                        break;
                    }
                    prev_total = guard.total_jobs;
                }
            }
            let feat_buckets = std::mem::take(&mut guard.feat_buckets);
            let wav_buckets = std::mem::take(&mut guard.wav_buckets);
            guard.total_jobs = 0;
            guard.leader_collecting = false;
            drop(guard);
            Some(DrainedMicroBatch {
                feat_buckets,
                wav_buckets,
            })
        }

        pub fn submit_fused_features_microbatch(
            &self,
            jobs: Vec<GpuNoteJob>,
            midi_pitches: Vec<i32>,
            gate_secs: Vec<Option<f64>>,
            meta: MicroBatchMeta,
        ) -> Result<Vec<AudioFeatures>, String> {
            let n = jobs.len();
            if n == 0 {
                return Ok(Vec::new());
            }
            if meta.n_out_samples == 0
                || midi_pitches.len() != n
                || gate_secs.len() != n
            {
                return Err("Invalid metadata lengths for CUDA feature micro-batch".to_string());
            }

            let slot = MicroBatchSlot::new();
            let req = PendingFeatReq {
                jobs,
                midi_pitches,
                gate_secs,
                slot: Arc::clone(&slot),
            };

            let target_batch = gpu_target_batch();
            let is_leader = {
                let mut guard = self
                    .mb_state
                    .lock()
                    .map_err(|_| "CUDA micro-batch queue poisoned".to_string())?;
                guard.push_feat(meta, req);
                if guard.leader_collecting {
                    let now_ms = self.epoch_start.elapsed().as_millis().min(u64::MAX as u128) as u64;
                    self.last_concurrent_ms.store(now_ms.max(1), Ordering::Relaxed);
                    if guard.max_bucket_jobs() >= target_batch {
                        self.mb_leader_cv.notify_one();
                    }
                    false
                } else {
                    guard.leader_collecting = true;
                    true
                }
            };

            if is_leader {
                if let Some(drained) = self.wait_leader_and_drain() {
                    self.flush_drained_microbatch(drained);
                }
            }

            let mut done_guard = slot
                .done
                .lock()
                .map_err(|_| "CUDA micro-batch result slot poisoned".to_string())?;
            while done_guard.is_none() {
                done_guard = slot
                    .cv
                    .wait(done_guard)
                    .map_err(|_| "CUDA micro-batch result wait poisoned".to_string())?;
            }
            done_guard.take().unwrap()
        }

        pub fn submit_fused_waveforms_microbatch(
            &self,
            jobs: Vec<GpuNoteJob>,
            meta: MicroBatchMeta,
        ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
            let n = jobs.len();
            if n == 0 {
                return Ok((Vec::new(), Vec::new()));
            }
            if meta.n_out_samples == 0 {
                return Ok((vec![Vec::new(); n], vec![0.0f32; n]));
            }

            let slot = MicroBatchSlot::new();
            let req = PendingWavReq {
                jobs,
                slot: Arc::clone(&slot),
            };

            let target_batch = gpu_target_batch();
            let is_leader = {
                let mut guard = self
                    .mb_state
                    .lock()
                    .map_err(|_| "CUDA micro-batch queue poisoned".to_string())?;
                guard.push_wav(meta, req);
                if guard.leader_collecting {
                    let now_ms = self.epoch_start.elapsed().as_millis().min(u64::MAX as u128) as u64;
                    self.last_concurrent_ms.store(now_ms.max(1), Ordering::Relaxed);
                    if guard.max_bucket_jobs() >= target_batch {
                        self.mb_leader_cv.notify_one();
                    }
                    false
                } else {
                    guard.leader_collecting = true;
                    true
                }
            };

            if is_leader {
                if let Some(drained) = self.wait_leader_and_drain() {
                    self.flush_drained_microbatch(drained);
                }
            }

            let mut done_guard = slot
                .done
                .lock()
                .map_err(|_| "CUDA micro-batch result slot poisoned".to_string())?;
            while done_guard.is_none() {
                done_guard = slot
                    .cv
                    .wait(done_guard)
                    .map_err(|_| "CUDA micro-batch result wait poisoned".to_string())?;
            }
            done_guard.take().unwrap()
        }

        pub fn render_fused_batch(
            &self,
            jobs: &[GpuNoteJob],
            n_frames: usize,
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            let spf = default_samples_per_frame(sample_rate);
            let (wavs, _) = self.render_fused_batch_ex(
                jobs,
                n_frames,
                spf,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                true,
            )?;
            Ok(wavs)
        }

        #[allow(clippy::too_many_arguments)]
        pub fn render_fused_batch_ex(
            &self,
            jobs: &[GpuNoteJob],
            n_frames: usize,
            samples_per_frame: usize,
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            peak_norm: bool,
        ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
            let batch_size = jobs.len();
            if batch_size == 0 {
                return Ok((Vec::new(), Vec::new()));
            }
            if n_out_samples == 0 {
                return Ok((vec![Vec::new(); batch_size], vec![0.0f32; batch_size]));
            }
            let total_out = batch_size
                .checked_mul(n_out_samples)
                .ok_or_else(|| "CUDA batch output sample count overflow".to_string())?;

            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
            let inner = &mut *guard;
            let (d_out, d_ep) = inner.run_fused_to_device(
                jobs,
                None,
                n_frames,
                samples_per_frame,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                peak_norm,
            )?;

            inner.host_scratch.out_flat.resize(total_out, 0.0);
            inner.host_scratch.ep.resize(batch_size, 0.0);
            unsafe {
                let api = &inner.api;
                api.check("cuCtxSynchronize", (api.cu_ctx_synchronize)())?;
                api.check(
                    "cuMemcpyDtoH_v2(out)",
                    (api.cu_memcpy_dtoh)(
                        inner.host_scratch.out_flat.as_mut_ptr() as *mut c_void,
                        d_out,
                        total_out * std::mem::size_of::<f32>(),
                    ),
                )?;
                api.check(
                    "cuMemcpyDtoH_v2(ep)",
                    (api.cu_memcpy_dtoh)(
                        inner.host_scratch.ep.as_mut_ptr() as *mut c_void,
                        d_ep,
                        batch_size * std::mem::size_of::<f32>(),
                    ),
                )?;
            }

            let out_flat = &inner.host_scratch.out_flat;
            let mut wavs = Vec::with_capacity(batch_size);
            for i in 0..batch_size {
                let start = i * n_out_samples;
                wavs.push(out_flat[start..start + n_out_samples].to_vec());
            }
            let eps = inner.host_scratch.ep[..batch_size].to_vec();
            Ok((wavs, eps))
        }

        #[allow(clippy::too_many_arguments)]
        pub fn render_fused_features_batch_ex(
            &self,
            jobs: &[GpuNoteJob],
            midi_pitches: &[i32],
            gate_secs: &[Option<f64>],
            n_frames: usize,
            samples_per_frame: usize,
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            peak_norm: bool,
        ) -> Result<Vec<AudioFeatures>, String> {
            let batch_size = jobs.len();
            if batch_size == 0 {
                return Ok(Vec::new());
            }
            if n_out_samples == 0 || midi_pitches.is_empty() || gate_secs.is_empty() {
                return Err("Invalid empty sample metadata for GPU feature extraction".to_string());
            }

            // When launching with block_dim >= 2, group jobs into warp-homogeneous buckets
            // (noise, sync/ringmod, filter, trim_f0, n_frames) to eliminate intra-warp divergence.
            let perm: Option<Vec<usize>> = if optimal_fused_block_dim(batch_size) >= 2 {
                let mut keys: Vec<(u32, usize)> = Vec::with_capacity(batch_size);
                let mut sorted = true;
                let mut prev_k = 0u32;
                for (i, job) in jobs.iter().enumerate() {
                    let k = warp_sort_key(job);
                    if i > 0 && k < prev_k {
                        sorted = false;
                    }
                    prev_k = k;
                    keys.push((k, i));
                }
                if sorted {
                    None
                } else {
                    keys.sort_unstable_by_key(|&(k, _)| k);
                    Some(keys.into_iter().map(|(_, idx)| idx).collect())
                }
            } else {
                None
            };

            if let Some(order) = perm {
                let s_pitches: Vec<i32> = order
                    .iter()
                    .map(|&idx| midi_pitches.get(idx).copied().unwrap_or(midi_pitches[0]))
                    .collect();
                let s_gates: Vec<Option<f64>> = order
                    .iter()
                    .map(|&idx| gate_secs.get(idx).copied().unwrap_or(gate_secs[0]))
                    .collect();

                let mut guard = self
                    .inner
                    .lock()
                    .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
                let inner = &mut *guard;
                if inner.fn_extract_features.is_none() {
                    return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
                }
                let (d_out, d_ep) = inner.run_fused_to_device(
                    jobs,
                    Some(&order),
                    n_frames,
                    samples_per_frame,
                    n_out_samples,
                    sample_rate,
                    is_6581,
                    aa_decimation,
                    peak_norm,
                )?;
                let sorted_feats = inner.extract_features_from_device(
                    d_out,
                    d_ep,
                    0.0,
                    &s_pitches,
                    &s_gates,
                    batch_size,
                    n_out_samples,
                    sample_rate,
                )?;
                drop(guard);

                let mut out: Vec<Option<AudioFeatures>> = vec![None; batch_size];
                for (sorted_pos, feat) in sorted_feats.into_iter().enumerate() {
                    out[order[sorted_pos]] = Some(feat);
                }
                return Ok(out.into_iter().map(|o| o.unwrap()).collect());
            }

            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
            let inner = &mut *guard;
            if inner.fn_extract_features.is_none() {
                return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
            }
            let (d_out, d_ep) = inner.run_fused_to_device(
                jobs,
                None,
                n_frames,
                samples_per_frame,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                peak_norm,
            )?;
            inner.extract_features_from_device(
                d_out,
                d_ep,
                0.0,
                midi_pitches,
                gate_secs,
                batch_size,
                n_out_samples,
                sample_rate,
            )
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_batch(
            &self,
            dry_wav: &[f32],
            n_frames: usize,
            filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            let spf = default_samples_per_frame(sample_rate);
            self.apply_filter_grid_batch_ex(
                dry_wav,
                n_frames,
                spf,
                filter_frames,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                false,
                true,
            )
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_batch_ex(
            &self,
            dry_wav: &[f32],
            n_frames: usize,
            samples_per_frame: usize,
            filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            trim_test_f0: bool,
            peak_norm: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            let batch_size = filter_frames.len();
            if batch_size == 0 {
                return Ok(Vec::new());
            }
            if n_out_samples == 0 || dry_wav.is_empty() {
                return Ok(vec![vec![0.0f32; n_out_samples]; batch_size]);
            }
            let total_out = batch_size
                .checked_mul(n_out_samples)
                .ok_or_else(|| "CUDA filter grid output count overflow".to_string())?;

            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
            let inner = &mut *guard;
            let d_out = inner.run_filter_grid_to_device(
                &[dry_wav],
                None,
                None,
                n_frames,
                samples_per_frame,
                filter_frames,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                trim_test_f0,
                peak_norm,
            )?;

            inner.host_scratch.out_flat.resize(total_out, 0.0);
            unsafe {
                let api = &inner.api;
                api.check("cuCtxSynchronize", (api.cu_ctx_synchronize)())?;
                api.check(
                    "cuMemcpyDtoH_v2(out)",
                    (api.cu_memcpy_dtoh)(
                        inner.host_scratch.out_flat.as_mut_ptr() as *mut c_void,
                        d_out,
                        total_out * std::mem::size_of::<f32>(),
                    ),
                )?;
            }

            let out_flat = &inner.host_scratch.out_flat;
            let mut wavs = Vec::with_capacity(batch_size);
            for i in 0..batch_size {
                let start = i * n_out_samples;
                wavs.push(out_flat[start..start + n_out_samples].to_vec());
            }
            Ok(wavs)
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_features_batch_ex(
            &self,
            dry_wav: &[f32],
            n_frames: usize,
            samples_per_frame: usize,
            filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            n_out_samples: usize,
            sample_rate: u32,
            midi_pitch: i32,
            gate_sec: Option<f64>,
            env_peak: f32,
            is_6581: bool,
            aa_decimation: bool,
            trim_test_f0: bool,
            peak_norm: bool,
        ) -> Result<Vec<AudioFeatures>, String> {
            let batch_size = filter_frames.len();
            if batch_size == 0 {
                return Ok(Vec::new());
            }
            if n_out_samples == 0 || dry_wav.is_empty() {
                return Err("Invalid empty buffer for CUDA filter-grid features".to_string());
            }

            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
            let inner = &mut *guard;
            if inner.fn_extract_features.is_none() {
                return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
            }
            let d_out = inner.run_filter_grid_to_device(
                &[dry_wav],
                None,
                None,
                n_frames,
                samples_per_frame,
                filter_frames,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                trim_test_f0,
                peak_norm,
            )?;
            inner.extract_features_from_device(
                d_out,
                0,
                env_peak,
                &[midi_pitch],
                &[gate_sec],
                batch_size,
                n_out_samples,
                sample_rate,
            )
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_multi_dry_filter_grid_features_batch_ex(
            &self,
            dry_wavs: &[&[f32]],
            dry_indices: &[i32],
            env_peaks: &[f32],
            trim_f0_per_job: &[bool],
            midi_pitches: &[i32],
            gate_secs: &[Option<f64>],
            n_frames: usize,
            samples_per_frame: usize,
            filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            peak_norm: bool,
        ) -> Result<Vec<AudioFeatures>, String> {
            let batch_size = filter_frames.len();
            if batch_size == 0 {
                return Ok(Vec::new());
            }
            if dry_wavs.is_empty()
                || dry_indices.len() != batch_size
                || env_peaks.len() != batch_size
                || n_out_samples == 0
            {
                return Err("Invalid arguments for multi-dry CUDA filter-grid features".to_string());
            }

            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
            let inner = &mut *guard;
            if inner.fn_extract_features.is_none() {
                return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
            }

            let d_out = inner.run_filter_grid_to_device(
                dry_wavs,
                Some(dry_indices),
                Some(trim_f0_per_job),
                n_frames,
                samples_per_frame,
                filter_frames,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                false,
                peak_norm,
            )?;

            let d_ep = inner
                .dev_scratch
                .ep
                .ensure(&inner.api, batch_size * std::mem::size_of::<f32>())?;
            unsafe {
                inner.api.check(
                    "cuMemcpyHtoD_v2(ep)",
                    (inner.api.cu_memcpy_htod)(
                        d_ep,
                        env_peaks.as_ptr() as *const c_void,
                        batch_size * std::mem::size_of::<f32>(),
                    ),
                )?;
            }

            inner.extract_features_from_device(
                d_out,
                d_ep,
                0.0,
                midi_pitches,
                gate_secs,
                batch_size,
                n_out_samples,
                sample_rate,
            )
        }

        /// Renders `layer_jobs` in VRAM, mixes each requested `(layer_job_idx, fixed_idx, layer_vol)`
        /// using `resid_fp_mix_layers_batch` (`mix_fixed_and_layer_vol` math), and runs Stage-2b
        /// `resid_fp_extract_features_batch` in VRAM — 0 MB waveform D2H and 0 CPU FFTs.
        #[allow(clippy::too_many_arguments)]
        pub fn render_cross_sid_layer_mix_features_ex(
            &self,
            layer_jobs: &[GpuNoteJob],
            fixed_wavs: &[&[f32]],
            fixed_peaks: &[f32],
            mixes: &[CrossSidMixSpec],
            n_frames: usize,
            samples_per_frame: usize,
            n_out_samples: usize,
            sample_rate: u32,
            is_6581: bool,
            aa_decimation: bool,
            peak_norm: bool,
        ) -> Result<Vec<AudioFeatures>, String> {
            let n_layers = layer_jobs.len();
            let n_mixes = mixes.len();
            if n_mixes == 0 {
                return Ok(Vec::new());
            }
            if n_layers == 0 || fixed_wavs.is_empty() || fixed_peaks.len() < fixed_wavs.len() || n_out_samples == 0 {
                return Err("Invalid arguments for CUDA Cross-SID mix feature batch".to_string());
            }
            let fixed_len = fixed_wavs[0].len().min(n_out_samples);
            for fw in fixed_wavs {
                if fw.len().min(n_out_samples) != fixed_len {
                    return Err("Inconsistent fixed_wav lengths for CUDA Cross-SID mix batch".to_string());
                }
            }
            for sp in mixes {
                if sp.layer_job_idx >= n_layers || sp.fixed_idx >= fixed_wavs.len() {
                    return Err("CrossSidMixSpec index out of bounds".to_string());
                }
            }

            // Warp-homogeneous sorting on layer_jobs so blockDim>=16 runs without warp divergence.
            let (perm_opt, inv_perm): (Option<Vec<usize>>, Vec<usize>) =
                if optimal_fused_block_dim(n_layers) >= 2 {
                    let mut keys: Vec<(u32, usize)> = Vec::with_capacity(n_layers);
                    let mut prev = 0u32;
                    let mut sorted = true;
                    for (i, j) in layer_jobs.iter().enumerate() {
                        let k = warp_sort_key(j);
                        if i > 0 && k < prev {
                            sorted = false;
                        }
                        prev = k;
                        keys.push((k, i));
                    }
                if sorted {
                    (None, Vec::new())
                } else {
                    keys.sort_unstable_by_key(|&(k, _)| k);
                    let mut perm = Vec::with_capacity(n_layers);
                    let mut inv = vec![0usize; n_layers];
                    for (sorted_pos, &(_, orig_i)) in keys.iter().enumerate() {
                        perm.push(orig_i);
                        inv[orig_i] = sorted_pos;
                    }
                    (Some(perm), inv)
                }
            } else {
                (None, Vec::new())
            };

            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "CUDA engine mutex poisoned".to_string())?;
            let inner = &mut *guard;
            let fn_mix = inner
                .fn_mix_layers
                .ok_or_else(|| "CUDA PTX lacks resid_fp_mix_layers_batch".to_string())?;
            if inner.fn_extract_features.is_none() {
                return Err("CUDA PTX lacks resid_fp_extract_features_batch".to_string());
            }

            let (d_layer_wavs, d_layer_eps) = inner.run_fused_to_device(
                layer_jobs,
                perm_opt.as_deref(),
                n_frames,
                samples_per_frame,
                n_out_samples,
                sample_rate,
                is_6581,
                aa_decimation,
                peak_norm,
            )?;

            // Upload all fixed_sum slices (e.g. 3 x 69,934 floats = 840 KB) once into dev_scratch.dry.
            let n_fixed = fixed_wavs.len();
            let total_fixed = n_fixed
                .checked_mul(fixed_len.max(1))
                .ok_or_else(|| "CUDA Cross-SID fixed_wavs size overflow".to_string())?;
            let d_fixed = inner
                .dev_scratch
                .dry
                .ensure(&inner.api, total_fixed * std::mem::size_of::<f32>())?;
            if fixed_len > 0 {
                let dp = &mut inner.host_scratch.dry_pad;
                dp.resize(total_fixed, 0.0);
                for (fi, fw) in fixed_wavs.iter().enumerate() {
                    let off = fi * fixed_len;
                    dp[off..off + fixed_len].copy_from_slice(&fw[..fixed_len]);
                }
                unsafe {
                    inner.api.check(
                        "cuMemcpyHtoD_v2(fixed_wavs)",
                        (inner.api.cu_memcpy_htod)(
                            d_fixed,
                            dp.as_ptr() as *const c_void,
                            total_fixed * std::mem::size_of::<f32>(),
                        ),
                    )?;
                }
            }

            const MAX_MIX_CHUNK: usize = 2048;
            let max_chunk_len = n_mixes.min(MAX_MIX_CHUNK);
            let mix_samples_bytes = max_chunk_len
                .checked_mul(n_out_samples)
                .and_then(|v| v.checked_mul(std::mem::size_of::<f32>()))
                .ok_or_else(|| "CUDA Cross-SID mix_out size overflow".to_string())?;
            let d_mix_out = inner.dev_scratch.mix_out.ensure(&inner.api, mix_samples_bytes)?;
            let d_mix_ep = inner
                .dev_scratch
                .mix_ep
                .ensure(&inner.api, max_chunk_len * std::mem::size_of::<f32>())?;
            let d_mix_specs = inner
                .dev_scratch
                .mix_specs
                .ensure(&inner.api, max_chunk_len * std::mem::size_of::<MixSpecGpu>())?;

            let mut out_feats = Vec::with_capacity(n_mixes);
            let mut h_specs: Vec<MixSpecGpu> = Vec::with_capacity(max_chunk_len);
            let mut chunk_pitches: Vec<i32> = Vec::with_capacity(max_chunk_len);
            let mut chunk_gates: Vec<Option<f64>> = Vec::with_capacity(max_chunk_len);

            for chunk in mixes.chunks(MAX_MIX_CHUNK) {
                let c_len = chunk.len();
                h_specs.clear();
                chunk_pitches.clear();
                chunk_gates.clear();
                for sp in chunk {
                    let g_k = (sp.layer_vol.clamp(1, 15) as f32) / 15.0;
                    let inv_gain = 1.0f32 / (sp.fixed_gain_sum + g_k).max(1e-6);
                    let mapped_layer = if perm_opt.is_some() {
                        inv_perm[sp.layer_job_idx] as u32
                    } else {
                        sp.layer_job_idx as u32
                    };
                    h_specs.push(MixSpecGpu {
                        layer_idx: mapped_layer,
                        fixed_idx: sp.fixed_idx as u32,
                        layer_gain: g_k,
                        inv_gain,
                        fixed_peak: fixed_peaks[sp.fixed_idx],
                    });
                    chunk_pitches.push(sp.midi_pitch);
                    chunk_gates.push(sp.gate_sec);
                }

                unsafe {
                    let api = &inner.api;
                    api.check(
                        "cuMemcpyHtoD_v2(mix_specs)",
                        (api.cu_memcpy_htod)(
                            d_mix_specs,
                            h_specs.as_ptr() as *const c_void,
                            c_len * std::mem::size_of::<MixSpecGpu>(),
                        ),
                    )?;

                    let mut arg_layer = d_layer_wavs;
                    let mut arg_lep = d_layer_eps;
                    let mut arg_fixed = d_fixed;
                    let mut arg_specs = d_mix_specs;
                    let mut arg_out = d_mix_out;
                    let mut arg_oep = d_mix_ep;
                    let mut arg_nmix = c_len as i32;
                    let mut arg_nout = n_out_samples as i32;
                    let mut arg_nfix = fixed_len as i32;
                    let mut arg_fstride = fixed_len as i32;

                    let mut params: [*mut c_void; 10] = [
                        (&mut arg_layer) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_lep) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_fixed) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_specs) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_out) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_oep) as *mut CUdeviceptr as *mut c_void,
                        (&mut arg_nmix) as *mut i32 as *mut c_void,
                        (&mut arg_nout) as *mut i32 as *mut c_void,
                        (&mut arg_nfix) as *mut i32 as *mut c_void,
                        (&mut arg_fstride) as *mut i32 as *mut c_void,
                    ];

                    api.check(
                        "cuLaunchKernel(resid_fp_mix_layers_batch)",
                        (api.cu_launch_kernel)(
                            fn_mix,
                            c_len as u32,
                            1,
                            1,
                            256,
                            1,
                            1,
                            0,
                            std::ptr::null_mut(),
                            params.as_mut_ptr(),
                            std::ptr::null_mut(),
                        ),
                    )?;
                }

                let chunk_feats = inner.extract_features_from_device(
                    d_mix_out,
                    d_mix_ep,
                    0.0,
                    &chunk_pitches,
                    &chunk_gates,
                    c_len,
                    n_out_samples,
                    sample_rate,
                )?;
                out_feats.extend(chunk_feats);
            }

            Ok(out_feats)
        }
    }
}

#[cfg(windows)]
pub use win_backend::CudaResidEngine;

// ============================================================================
// Portable Non-Windows Stub (Seamless CPU Fallback)
// ============================================================================

#[cfg(not(windows))]
mod stub_backend {
    use super::*;

    pub struct CudaResidEngine;

    impl CudaResidEngine {
        pub fn try_init() -> Option<Self> {
            None
        }

        pub fn device_name(&self) -> &str {
            ""
        }

        pub fn sm_major(&self) -> i32 {
            0
        }

        pub fn sm_minor(&self) -> i32 {
            0
        }

        pub fn multiprocessor_count(&self) -> i32 {
            0
        }

        pub fn has_gpu_feature_extraction(&self) -> bool {
            false
        }

        pub fn render_fused_batch(
            &self,
            _jobs: &[GpuNoteJob],
            _n_frames: usize,
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn render_fused_batch_ex(
            &self,
            _jobs: &[GpuNoteJob],
            _n_frames: usize,
            _samples_per_frame: usize,
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
            _peak_norm: bool,
        ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_batch(
            &self,
            _dry_wav: &[f32],
            _n_frames: usize,
            _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_batch_ex(
            &self,
            _dry_wav: &[f32],
            _n_frames: usize,
            _samples_per_frame: usize,
            _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
            _trim_test_f0: bool,
            _peak_norm: bool,
        ) -> Result<Vec<Vec<f32>>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn render_fused_features_batch_ex(
            &self,
            _jobs: &[GpuNoteJob],
            _midi_pitches: &[i32],
            _gate_secs: &[Option<f64>],
            _n_frames: usize,
            _samples_per_frame: usize,
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
            _peak_norm: bool,
        ) -> Result<Vec<AudioFeatures>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_filter_grid_features_batch_ex(
            &self,
            _dry_wav: &[f32],
            _n_frames: usize,
            _samples_per_frame: usize,
            _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            _n_out_samples: usize,
            _sample_rate: u32,
            _midi_pitch: i32,
            _gate_sec: Option<f64>,
            _env_peak: f32,
            _is_6581: bool,
            _aa_decimation: bool,
            _trim_test_f0: bool,
            _peak_norm: bool,
        ) -> Result<Vec<AudioFeatures>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        #[allow(clippy::too_many_arguments)]
        pub fn apply_multi_dry_filter_grid_features_batch_ex(
            &self,
            _dry_wavs: &[&[f32]],
            _dry_indices: &[i32],
            _env_peaks: &[f32],
            _trim_f0_per_job: &[bool],
            _midi_pitches: &[i32],
            _gate_secs: &[Option<f64>],
            _n_frames: usize,
            _samples_per_frame: usize,
            _filter_frames: &[(Vec<u8>, Vec<u8>, Vec<u8>, bool)],
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
            _peak_norm: bool,
        ) -> Result<Vec<AudioFeatures>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        pub fn has_concurrent_callers(&self) -> bool {
            false
        }

        pub fn has_cross_sid_mix_gpu(&self) -> bool {
            false
        }

        #[allow(clippy::too_many_arguments)]
        pub fn render_cross_sid_layer_mix_features_ex(
            &self,
            _layer_jobs: &[GpuNoteJob],
            _fixed_wavs: &[&[f32]],
            _fixed_peaks: &[f32],
            _mixes: &[CrossSidMixSpec],
            _n_frames: usize,
            _samples_per_frame: usize,
            _n_out_samples: usize,
            _sample_rate: u32,
            _is_6581: bool,
            _aa_decimation: bool,
            _peak_norm: bool,
        ) -> Result<Vec<AudioFeatures>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        pub fn microbatch_stats(&self) -> (u64, u64) {
            (0, 0)
        }

        pub fn submit_fused_features_microbatch(
            &self,
            _jobs: Vec<GpuNoteJob>,
            _midi_pitches: Vec<i32>,
            _gate_secs: Vec<Option<f64>>,
            _meta: MicroBatchMeta,
        ) -> Result<Vec<AudioFeatures>, String> {
            Err("CUDA backend is only available on Windows".to_string())
        }

        pub fn submit_fused_waveforms_microbatch(
            &self,
            _jobs: Vec<GpuNoteJob>,
            _meta: MicroBatchMeta,
        ) -> Result<(Vec<Vec<f32>>, Vec<f32>), String> {
            Err("CUDA backend is only available on Windows".to_string())
        }
    }
}

#[cfg(not(windows))]
pub use stub_backend::CudaResidEngine;

// ============================================================================
// Tests (RTX 4090 Detection + CPU-Parity Verification)
// ============================================================================

#[cfg(test)]
mod tests {
    #[cfg(not(windows))]
    #[test]
    fn test_non_windows_cpu_fallback() {
        use super::*;
        assert!(global_cuda_engine().is_none());
        assert_eq!(cuda_batch_threshold(), 384);
    }

    #[cfg(windows)]
    mod win_tests {
        use super::super::*;
        use crate::sid_model::{
            gt2_note_to_freq_word, FastGt2SidRenderer, FilterSpec, SidGenome, PAL_FPS,
        };

    fn max_abs_diff(a: &[f32], b: &[f32]) -> f32 {
        assert_eq!(a.len(), b.len(), "length mismatch: {} vs {}", a.len(), b.len());
        a.iter()
            .zip(b.iter())
            .map(|(&x, &y)| (x - y).abs())
            .fold(0.0f32, f32::max)
    }

    fn build_static_filter_frames(
        fs: Option<&FilterSpec>,
        is_6581: bool,
        n_frames: usize,
    ) -> (Vec<u8>, Vec<u8>, Vec<u8>, bool) {
        let Some(f) = fs else {
            return (
                vec![0xFF; n_frames],
                vec![0; n_frames],
                vec![0x90; n_frames],
                false,
            );
        };
        if f.filt_enabled == 0 {
            return (
                vec![0xFF; n_frames],
                vec![0; n_frames],
                vec![0x90; n_frames],
                false,
            );
        }
        let voice_filtered = (f.filt_voice_mask & 0x01) != 0;
        if !voice_filtered {
            return (
                vec![0xFF; n_frames],
                vec![0; n_frames],
                vec![0x90; n_frames],
                false,
            );
        }
        let mut f_mode = f.filt_mode & 0xF0;
        if (f_mode & 0x70) == 0 {
            f_mode = 0x90;
        } else {
            f_mode |= 0x80;
        }
        let f_res = f.filt_res.min(15);
        let cut_floor = if is_6581 { 0x34 } else { 0x04 };
        let f_cut = f.filt_cutoff.clamp(cut_floor, 0xFF);
        (
            vec![f_cut; n_frames],
            vec![f_res; n_frames],
            vec![f_mode; n_frames],
            true,
        )
    }

    fn build_simple_genome_and_job(
        wave: u8,
        firstwave: u8,
        ad: u8,
        sr_adsr: u8,
        pw: u16,
        midi_pitch: i32,
        gate_sec: f64,
        ring_mod_ratio: f32,
        filter: Option<&FilterSpec>,
        is_6581: bool,
        trim_test_f0: bool,
    ) -> (SidGenome, GpuNoteJob, usize) {
        let mut g = SidGenome::default();
        g.ad = ad;
        g.sr = sr_adsr;
        g.gatetimer = 0x02;
        g.firstwave = firstwave;
        g.role_ch = 0;
        g.has_vib = 0;
        g.vibdelay = 0;
        g.wt_len = 1;
        g.wt_loop = -1;
        g.wt_wave[0] = wave;
        g.wt_note[0] = 0x00;
        g.pt_init = pw & 0x0FFF;
        g.pt_att_ticks = 0;
        g.pt_att_delta = 0;
        g.pt_lfo_ticks = 0;
        g.pt_lfo_speed = 0;
        g.ring_mod_ratio = ring_mod_ratio;

        let total_sec = gate_sec + 0.45;
        let n_frames = ((total_sec * PAL_FPS).round() as usize).max(6);
        let gt_val = (g.gatetimer & 0x3F) as usize;
        let has_test_f0 = firstwave < 0xFE && (firstwave & 0x08) != 0;
        let raw_gate_frames = ((gate_sec * PAL_FPS).round() as usize).max(3);
        let eff_gate_frames = raw_gate_frames.saturating_sub(gt_val).max(2);
        let gate_frames = eff_gate_frames + if trim_test_f0 && has_test_f0 { 1 } else { 0 };

        let c_note = (midi_pitch - 12).clamp(0, 95);
        let freq_word = gt2_note_to_freq_word(c_note);

        let mut frame_ctrl = vec![0u8; n_frames];
        let frame_freq = vec![freq_word; n_frames];
        let frame_pw = vec![g.pt_init; n_frames];
        let frame_ad = vec![ad; n_frames];
        let frame_sr = vec![sr_adsr; n_frames];

        for f in 0..n_frames {
            let gate_mask = if f >= gate_frames { 0xFEu8 } else { 0xFFu8 };
            if f == 0 && firstwave < 0xFE && firstwave > 0 {
                frame_ctrl[f] = firstwave & gate_mask;
            } else {
                frame_ctrl[f] = wave & gate_mask;
            }
        }

        let (frame_cut, frame_res, frame_fmode, voice_is_filtered) =
            build_static_filter_frames(filter, is_6581, n_frames);

        let job = GpuNoteJob {
            frame_ctrl,
            frame_freq,
            frame_pw,
            frame_ad,
            frame_sr,
            frame_cut,
            frame_res,
            frame_fmode,
            voice_is_filtered,
            trim_test_f0: trim_test_f0 && has_test_f0,
            ring_mod_ratio,
        };
        (g, job, n_frames)
    }

    #[test]
    fn test_global_cuda_engine_detects_gpu() {
        let Some(eng) = global_cuda_engine() else {
            eprintln!("skipping CUDA test: no CUDA GPU available");
            return;
        };
        assert!(eng.sm_major() >= 7, "SM major {} < 7", eng.sm_major());
        assert!(!eng.device_name().is_empty());
        assert_eq!(cuda_batch_threshold(), 384);
        eprintln!(
            "CUDA engine ready: {} (SM {}.{}, {} SMs)",
            eng.device_name(),
            eng.sm_major(),
            eng.sm_minor(),
            eng.multiprocessor_count()
        );
    }

    #[test]
    fn test_render_fused_batch_parity_8580_6581_sync_ringmod_aa() {
        let Some(eng) = global_cuda_engine() else {
            eprintln!("skipping CUDA test: no CUDA GPU available");
            return;
        };
        let gate_sec = 0.75;
        let sample_rate = 48_000u32;

        // 1. 8580 batch @ 48kHz 4x AA: Pulse unfiltered, Saw LP filtered, Sync+Ringmod BP+LP, Test-bit trim_f0
        let f_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x58,
            filt_res: 6,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let f_bp_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xB0,
            filt_cutoff: 0x70,
            filt_res: 10,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };

        let f_lp_low = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x04,
            filt_res: 12,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };

        let cases_8580 = [
            ("8580 Pulse unfiltered", 0x41u8, 0xFFu8, 0x09u8, 0x88u8, 0x0580u16, 60, 1.498f32, None, false),
            ("8580 Saw LP", 0x21, 0xFF, 0x18, 0xA6, 0x0800, 55, 1.498, Some(f_lp), false),
            ("8580 Sync+Ringmod BP+LP", 0x57, 0xFF, 0x0A, 0x48, 0x0480, 64, 1.498, Some(f_bp_lp), false),
            ("8580 Test-bit trim_f0", 0x61, 0x09, 0x18, 0xA6, 0x0600, 62, 1.498, Some(f_lp), true),
            ("8580 Pulse+Sync 0x43", 0x43, 0xFF, 0x08, 0x80, 0x0800, 58, 1.498, None, false),
            ("8580 Pulse+RM 0x45", 0x45, 0xFF, 0x08, 0x80, 0x0400, 60, 1.75, None, false),
            ("8580 Pulse+Sync+RM 0x47", 0x47, 0xFF, 0x08, 0x80, 0x0600, 62, 1.498, None, false),
            ("8580 Noise+Sync 0x83", 0x83, 0xFF, 0x20, 0x40, 0x0800, 60, 1.498, None, false),
            ("8580 Saw+Sync 0x23", 0x23, 0xFF, 0x08, 0x80, 0x0500, 56, 1.498, None, false),
            ("8580 Saw+Pulse+RM 0x65", 0x65, 0xFF, 0x08, 0x80, 0x0600, 60, 1.50, None, false),
            ("8580 Extreme PW low 0x0040", 0x41, 0xFF, 0x09, 0x88, 0x0040, 60, 1.498, None, false),
            ("8580 Extreme PW high 0x0FC0", 0x41, 0xFF, 0x09, 0x88, 0x0FC0, 60, 1.498, None, false),
            ("8580 Extreme Cutoff 0x04", 0x41, 0xFF, 0x09, 0x88, 0x0580, 60, 1.498, Some(f_lp_low), false),
        ];

        let cpu_8580 = FastGt2SidRenderer::new(sample_rate, false, 1);
        let spf = cpu_8580.samples_per_frame;
        let mut jobs_8580 = Vec::new();
        let mut cpu_wavs_8580 = Vec::new();
        let mut n_frames_common = 0usize;

        for &(_label, wave, fw, ad, sr_a, pw, pitch, rm, filt, trim_f0) in &cases_8580 {
            let (g, job, nf) = build_simple_genome_and_job(
                wave,
                fw,
                ad,
                sr_a,
                pw,
                pitch,
                gate_sec,
                rm,
                filt.as_ref(),
                false,
                trim_f0,
            );
            n_frames_common = nf;
            let (cpu_w, _) = cpu_8580.synthesize_genome_ex(
                &g,
                pitch,
                gate_sec,
                1.0,
                1,
                filt.as_ref(),
                trim_f0,
                true,
            );
            jobs_8580.push(job);
            cpu_wavs_8580.push(cpu_w);
        }

        let n_out = n_frames_common * spf;
        let gpu_wavs_8580 = eng
            .render_fused_batch(&jobs_8580, n_frames_common, n_out, sample_rate, false, true)
            .expect("CUDA 8580 fused batch failed");

        for (i, (label, ..)) in cases_8580.iter().enumerate() {
            let err = max_abs_diff(&gpu_wavs_8580[i], &cpu_wavs_8580[i]);
            assert!(
                err <= 2e-5,
                "8580 parity mismatch for {label}: max_abs_err = {err:.3e} (> 2e-5)"
            );
        }

        // 2. 6581 batch @ 48kHz 4x AA: High-Q LP + Sync+Ringmod HP + Unfiltered Saw
        let f_6581_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x78,
            filt_res: 12,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let f_6581_hp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x70,
            filt_res: 8,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let cases_6581 = [
            ("6581 Pulse High-Q LP", 0x41u8, 0xFFu8, 0x07u8, 0x96u8, 0x0400u16, 58, 1.498f32, Some(f_6581_lp), false),
            ("6581 Sync+Ringmod HP", 0x17, 0xFF, 0x09, 0x88, 0x0580, 65, 2.01, Some(f_6581_hp), false),
            ("6581 Saw unfiltered", 0x21, 0xFF, 0x09, 0x88, 0x0580, 60, 1.498, None, false),
        ];

        let cpu_6581 = FastGt2SidRenderer::new(sample_rate, true, 1);
        let mut jobs_6581 = Vec::new();
        let mut cpu_wavs_6581 = Vec::new();

        for &(_label, wave, fw, ad, sr_a, pw, pitch, rm, filt, trim_f0) in &cases_6581 {
            let (g, job, nf) = build_simple_genome_and_job(
                wave,
                fw,
                ad,
                sr_a,
                pw,
                pitch,
                gate_sec,
                rm,
                filt.as_ref(),
                true,
                trim_f0,
            );
            assert_eq!(nf, n_frames_common);
            let (cpu_w, _) = cpu_6581.synthesize_genome_ex(
                &g,
                pitch,
                gate_sec,
                1.0,
                1,
                filt.as_ref(),
                trim_f0,
                true,
            );
            jobs_6581.push(job);
            cpu_wavs_6581.push(cpu_w);
        }

        let gpu_wavs_6581 = eng
            .render_fused_batch(&jobs_6581, n_frames_common, n_out, sample_rate, true, true)
            .expect("CUDA 6581 fused batch failed");

        for (i, (label, ..)) in cases_6581.iter().enumerate() {
            let err = max_abs_diff(&gpu_wavs_6581[i], &cpu_wavs_6581[i]);
            assert!(
                err <= 2e-5,
                "6581 parity mismatch for {label}: max_abs_err = {err:.3e} (> 2e-5)"
            );
        }

        // 3. Non-AA mode (22050 Hz, aa_decimation = false)
        let cpu_22k = FastGt2SidRenderer::new(22_050, false, 1);
        let n_out_22k = n_frames_common * cpu_22k.samples_per_frame;
        let (g_22k, job_22k, _) = build_simple_genome_and_job(
            0x57,
            0xFF,
            0x0A,
            0x48,
            0x0480,
            60,
            gate_sec,
            1.498,
            Some(&f_bp_lp),
            false,
            false,
        );
        let (cpu_w_22k, _) = cpu_22k.synthesize_genome_ex(
            &g_22k,
            60,
            gate_sec,
            1.0,
            1,
            Some(&f_bp_lp),
            false,
            false,
        );
        let gpu_w_22k = eng
            .render_fused_batch(&[job_22k], n_frames_common, n_out_22k, 22_050, false, false)
            .expect("CUDA 22kHz no-AA batch failed");
        let err_22k = max_abs_diff(&gpu_w_22k[0], &cpu_w_22k);
        assert!(
            err_22k <= 2e-5,
            "22050Hz no-AA parity mismatch: max_abs_err = {err_22k:.3e}"
        );
    }

    #[test]
    fn test_render_multistage_pt_ft_parity_cpu_gpu() {
        let Some(eng) = global_cuda_engine() else {
            eprintln!("skipping CUDA test: no CUDA GPU available");
            return;
        };
        let sample_rate = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sample_rate, false, 1);

        let mut g = SidGenome::default();
        g.wt_len = 1;
        g.wt_wave[0] = 0x41;
        g.firstwave = 0xFF;
        g.pt_len = 4;
        g.pt_loop = -1;
        // [0x88, 0x00] -> hard jump after 4 ticks -> [0x82, 0x00] -> sweep
        g.pt_l[0] = 0x88; g.pt_r[0] = 0x00;
        g.pt_l[1] = 4;    g.pt_r[1] = 0x10;
        g.pt_l[2] = 0x82; g.pt_r[2] = 0x00;
        g.pt_l[3] = 6;    g.pt_r[3] = (-12i8) as u8;

        let mut fs = FilterSpec::default();
        fs.filt_enabled = 1;
        fs.ft_len = 5;
        fs.ft_loop = -1;
        // LP(res=4) cutoff 0x90 -> sweep down 5 ticks -> switch to BP(res=12) cutoff 0x30
        fs.ft_l[0] = 0x90; fs.ft_r[0] = 0x41;
        fs.ft_l[1] = 0x00; fs.ft_r[1] = 0x90;
        fs.ft_l[2] = 5;    fs.ft_r[2] = (-8i8) as u8;
        fs.ft_l[3] = 0xA0; fs.ft_r[3] = 0xC1;
        fs.ft_l[4] = 0x00; fs.ft_r[4] = 0x30;

        let gate_sec = 0.40;
        let vf = renderer.build_voice_frames(&g, 60, gate_sec, 1.0, 1, false, None, 0.0);
        let (f_cut, f_res, f_mode) = renderer.compute_filter_frames_raw(Some(&fs), vf.n_frames);
        let n_frames = vf.n_frames;
        let job = GpuNoteJob {
            frame_ctrl: vf.frame_ctrl,
            frame_freq: vf.frame_freq,
            frame_pw: vf.frame_pw,
            frame_ad: vf.frame_ad,
            frame_sr: vf.frame_sr,
            frame_cut: f_cut,
            frame_res: f_res,
            frame_fmode: f_mode,
            voice_is_filtered: true,
            trim_test_f0: false,
            ring_mod_ratio: g.ring_mod_ratio,
        };
        let (cpu_wav, _) = renderer.synthesize_genome_ex(&g, 60, gate_sec, 1.0, 1, Some(&fs), false, true);
        let n_out = n_frames * renderer.samples_per_frame;
        let gpu_wavs = eng.render_fused_batch(&[job], n_frames, n_out, sample_rate, false, true).unwrap();
        let diff = max_abs_diff(&cpu_wav, &gpu_wavs[0]);
        assert!(diff < 2e-4, "Multi-stage PT/FT GPU/CPU parity diff={diff}");
    }

    #[test]
    fn test_apply_filter_grid_batch_parity_64_specs() {
        let Some(eng) = global_cuda_engine() else {
            eprintln!("skipping CUDA test: no CUDA GPU available");
            return;
        };
        let sample_rate = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sample_rate, false, 1);

        let mut genome = SidGenome::default();
        genome.wt_len = 1;
        genome.wt_wave[0] = 0x57;
        genome.ring_mod_ratio = 1.498;
        genome.pt_init = 0x0480;
        genome.ad = 0x0A;
        genome.sr = 0x68;

        let (dry_wav, n_frames, _has_t0, _env_peak) =
            renderer.synthesize_prefilter_dry_ex(&genome, 60, 0.70, 1.0, 1, false, true);
        let n_out_samples = dry_wav.len() / 4;

        let mut specs: Vec<FilterSpec> = Vec::with_capacity(64);
        let modes = [0x90u8, 0xA0, 0xB0, 0xC0];
        for i in 0..64 {
            if i == 63 {
                specs.push(FilterSpec {
                    filt_enabled: 0,
                    ..FilterSpec::default()
                });
            } else {
                specs.push(FilterSpec {
                    filt_enabled: 1,
                    filt_mode: modes[i % modes.len()],
                    filt_cutoff: (0x18 + (i / 4) * 12).min(0xE8) as u8,
                    filt_res: ((i * 3) % 15) as u8,
                    filt_voice_mask: 0x01,
                    ..FilterSpec::default()
                });
            }
        }

        let filter_frames: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = specs
            .iter()
            .map(|fs| build_static_filter_frames(Some(fs), false, n_frames))
            .collect();

        let gpu_outs = eng
            .apply_filter_grid_batch(
                &dry_wav,
                n_frames,
                &filter_frames,
                n_out_samples,
                sample_rate,
                false,
                true,
            )
            .expect("CUDA apply_filter_grid_batch failed");
        assert_eq!(gpu_outs.len(), 64);

        let mut worst_err = 0.0f32;
        for (i, fs) in specs.iter().enumerate() {
            let cpu_out = renderer.apply_filter_to_dry_ex(
                &dry_wav,
                n_frames,
                false,
                Some(fs),
                0,
                false,
                true,
            );
            let err = max_abs_diff(&gpu_outs[i], &cpu_out);
            if err > worst_err {
                worst_err = err;
            }
            assert!(
                err <= 2e-5,
                "Filter grid spec #{i} parity mismatch: max_abs_err = {err:.3e} (> 2e-5)"
            );
        }
        eprintln!("64-spec 8580 filter grid parity PASS (worst max_abs_err = {worst_err:.2e})");

        // Also verify 6581 filter grid path (uses resid_fp_apply_filter_batch)
        let renderer_6581 = FastGt2SidRenderer::new(sample_rate, true, 1);
        let (dry_6581, nf_6581, _, _) =
            renderer_6581.synthesize_prefilter_dry_ex(&genome, 60, 0.55, 1.0, 1, false, true);
        let n_out_6581 = dry_6581.len() / 4;
        let specs_6581: Vec<FilterSpec> = (0..8)
            .map(|i| FilterSpec {
                filt_enabled: 1,
                filt_mode: modes[i % modes.len()],
                filt_cutoff: (0x38 + i * 0x16) as u8,
                filt_res: (i * 2).min(15) as u8,
                filt_voice_mask: 0x01,
                ..FilterSpec::default()
            })
            .collect();
        let ff_6581: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = specs_6581
            .iter()
            .map(|fs| build_static_filter_frames(Some(fs), true, nf_6581))
            .collect();
        let gpu_6581 = eng
            .apply_filter_grid_batch(
                &dry_6581,
                nf_6581,
                &ff_6581,
                n_out_6581,
                sample_rate,
                true,
                true,
            )
            .expect("CUDA 6581 apply_filter_grid_batch failed");
        for (i, fs) in specs_6581.iter().enumerate() {
            let cpu_out = renderer_6581.apply_filter_to_dry_ex(
                &dry_6581,
                nf_6581,
                false,
                Some(fs),
                0,
                false,
                true,
            );
            let err = max_abs_diff(&gpu_6581[i], &cpu_out);
            assert!(
                err <= 2e-5,
                "6581 filter grid spec #{i} parity mismatch: max_abs_err = {err:.3e}"
            );
        }
    }

    #[test]
    fn test_multithreaded_cuda_context_safety() {
        let Some(eng) = global_cuda_engine() else {
            eprintln!("skipping CUDA test: no CUDA GPU available");
            return;
        };
        let f_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x60,
            filt_res: 7,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let (g, job, nf) = build_simple_genome_and_job(
            0x21,
            0xFF,
            0x09,
            0x88,
            0x0580,
            60,
            0.40,
            1.498,
            Some(&f_lp),
            false,
            false,
        );
        let cpu = FastGt2SidRenderer::new(48_000, false, 1);
        let n_out = nf * cpu.samples_per_frame;
        let (cpu_ref, _) = cpu.synthesize_genome_ex(&g, 60, 0.40, 1.0, 1, Some(&f_lp), false, true);

        std::thread::scope(|s| {
            for _ in 0..4 {
                let job_c = job.clone();
                let cpu_c = &cpu_ref;
                s.spawn(move || {
                    let out = eng
                        .render_fused_batch(&[job_c], nf, n_out, 48_000, false, true)
                        .expect("Concurrent CUDA render failed");
                    assert!(max_abs_diff(&out[0], cpu_c) <= 2e-5);
                });
            }
        });
    }

    fn pearson_corr(a: &[f32], b: &[f32]) -> f64 {
        let n = a.len().min(b.len()) as f64;
        if n < 2.0 {
            return 1.0;
        }
        let ma = a.iter().map(|&x| x as f64).sum::<f64>() / n;
        let mb = b.iter().map(|&x| x as f64).sum::<f64>() / n;
        let mut num = 0.0;
        let mut da2 = 0.0;
        let mut db2 = 0.0;
        for (&x, &y) in a.iter().zip(b.iter()) {
            let dx = x as f64 - ma;
            let dy = y as f64 - mb;
            num += dx * dy;
            da2 += dx * dx;
            db2 += dy * dy;
        }
        if da2 <= 1e-18 || db2 <= 1e-18 {
            return 1.0;
        }
        num / (da2.sqrt() * db2.sqrt())
    }

    #[test]
    fn test_stage2b_gpu_features_and_loss_parity() {
        use crate::loss::{compute_audio_features, compute_patch_loss};
        let Some(eng) = global_cuda_engine() else {
            eprintln!("skipping CUDA test: no CUDA GPU available");
            return;
        };
        assert!(eng.has_gpu_feature_extraction(), "PTX must include resid_fp_extract_features_batch");

        let sr = 48_000u32;
        let gate_sec = 0.75;
        let f_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x58,
            filt_res: 7,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let f_bp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xB0,
            filt_cutoff: 0x70,
            filt_res: 11,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let cases_8580 = [
            ("8580 Pulse unfiltered", 0x41u8, 0xFFu8, 0x09u8, 0x88u8, 0x0580u16, 60, 1.498f32, None, false),
            ("8580 Saw LP", 0x21, 0xFF, 0x18, 0xA6, 0x0800, 55, 1.498, Some(f_lp), false),
            ("8580 Sync+Ringmod BP+LP", 0x57, 0xFF, 0x0A, 0x48, 0x0480, 64, 1.498, Some(f_bp), false),
            ("8580 Test-bit trim_f0", 0x61, 0x09, 0x18, 0xA6, 0x0600, 62, 1.498, Some(f_lp), true),
        ];

        let cpu_8580 = FastGt2SidRenderer::new(sr, false, 1);
        let spf = cpu_8580.samples_per_frame;
        let mut jobs = Vec::new();
        let mut genomes = Vec::new();
        let mut pitches = Vec::new();
        let mut gates = Vec::new();
        let mut cpu_feats = Vec::new();
        let mut nf_common = 0usize;

        for &(_lbl, wave, fw, ad, sr_a, pw, pitch, rm, filt, trim_f0) in &cases_8580 {
            let (g, job, nf) = build_simple_genome_and_job(
                wave, fw, ad, sr_a, pw, pitch, gate_sec, rm, filt.as_ref(), false, trim_f0,
            );
            nf_common = nf;
            let (cpu_w, cpu_ep) = cpu_8580.synthesize_genome_ex(
                &g, pitch, gate_sec, 1.0, 1, filt.as_ref(), trim_f0, true,
            );
            cpu_feats.push(compute_audio_features(&cpu_w, sr, pitch, Some(gate_sec), cpu_ep));
            jobs.push(job);
            genomes.push(g);
            pitches.push(pitch);
            gates.push(Some(gate_sec));
        }

        let n_out = nf_common * spf;
        let gpu_feats = eng
            .render_fused_features_batch_ex(
                &jobs, &pitches, &gates, nf_common, spf, n_out, sr, false, true, true,
            )
            .expect("render_fused_features_batch_ex failed");

        let ref_f = cpu_feats[1].clone();
        let mut cpu_losses = Vec::new();
        let mut gpu_losses = Vec::new();
        for i in 0..cases_8580.len() {
            let cf = &cpu_feats[i];
            let gf = &gpu_feats[i];
            for (fname, cv, gv, tol) in [
                ("early_flatness", cf.early_flatness, gf.early_flatness, 1e-3f32),
                ("sust_flatness", cf.sust_flatness, gf.sust_flatness, 1e-3),
                ("early_crest", cf.early_crest, gf.early_crest, 1e-3),
                ("sust_crest", cf.sust_crest, gf.sust_crest, 1e-3),
                ("early_acf", cf.early_acf, gf.early_acf, 1e-3),
                ("sust_acf", cf.sust_acf, gf.sust_acf, 1e-3),
                ("max_interior_up_erb_jump", cf.max_interior_up_erb_jump, gf.max_interior_up_erb_jump, 1e-3),
                ("sub_rumble", cf.sub_rumble, gf.sub_rumble, 1e-4),
                ("interharm_ratio", cf.interharm_ratio, gf.interharm_ratio, 5e-4),
                ("tick_spec_flux", cf.tick_spec_flux, gf.tick_spec_flux, 1e-3),
            ] {
                assert!(
                    (cv - gv).abs() <= tol,
                    "Feature {fname} parity mismatch for {}: cpu={cv:.6}, gpu={gv:.6}",
                    cases_8580[i].0
                );
            }
            let cl = compute_patch_loss(
                std::slice::from_ref(&ref_f),
                std::slice::from_ref(cf),
                &genomes[i],
                &[1.0],
                0.0,
            );
            let gl = compute_patch_loss(
                std::slice::from_ref(&ref_f),
                std::slice::from_ref(gf),
                &genomes[i],
                &[1.0],
                0.0,
            );
            let diff = (gl - cl).abs();
            eprintln!(
                "Stage2b parity {}: cpu_loss={:.6}, gpu_loss={:.6}, diff={:.2e}",
                cases_8580[i].0, cl, gl, diff
            );
            assert!(diff <= 0.005, "Loss parity mismatch for {}: |{gl} - {cl}| = {diff}", cases_8580[i].0);
            cpu_losses.push(cl);
            gpu_losses.push(gl);
        }

        // Short-note (0.18s) release-tail vibrato GPU parity check
        {
            let short_gate = 0.18f64;
            let mut g_vib = SidGenome::default();
            g_vib.ad = 0x08;
            g_vib.sr = 0x6A;
            g_vib.firstwave = 0xFF;
            g_vib.wt_len = 1;
            g_vib.wt_wave[0] = 0x21;
            g_vib.pt_init = 0x0800;
            g_vib.has_vib = 1;
            g_vib.vibdelay = 2;
            g_vib.vib_cmp = 6;
            g_vib.vib_shift = 2;
            let vf_v = cpu_8580.build_voice_frames(&g_vib, 64, short_gate, 1.0, 1, false, None, 0.0);
            let nf_v = vf_v.n_frames;
            let job_vib = GpuNoteJob {
                frame_ctrl: vf_v.frame_ctrl.clone(),
                frame_freq: vf_v.frame_freq.clone(),
                frame_pw: vf_v.frame_pw.clone(),
                frame_ad: vf_v.frame_ad.clone(),
                frame_sr: vf_v.frame_sr.clone(),
                frame_cut: vec![0xFF; nf_v],
                frame_res: vec![0; nf_v],
                frame_fmode: vec![0x90; nf_v],
                voice_is_filtered: false,
                trim_test_f0: false,
                ring_mod_ratio: g_vib.ring_mod_ratio,
            };
            let (cw_v, ep_v) = cpu_8580.synthesize_genome_ex(&g_vib, 64, short_gate, 1.0, 1, None, false, true);
            let cf_v = compute_audio_features(&cw_v, sr, 64, Some(short_gate), ep_v);
            let gf_v = eng
                .render_fused_features_batch_ex(
                    &[job_vib],
                    &[64],
                    &[Some(short_gate)],
                    nf_v,
                    spf,
                    nf_v * spf,
                    sr,
                    false,
                    true,
                    true,
                )
                .expect("Short-note release vibrato GPU features failed");
            assert!(cf_v.sust_vib_cents > 2.0, "Expected release vibrato signal on short note, got {}", cf_v.sust_vib_cents);
            for (fname, cv, gv, tol) in [
                ("sust_vib_cents", cf_v.sust_vib_cents, gf_v[0].sust_vib_cents, 0.35f32),
                ("max_win_vib_cents", cf_v.max_win_vib_cents, gf_v[0].max_win_vib_cents, 0.35),
                ("late_vib_cents", cf_v.late_vib_cents, gf_v[0].late_vib_cents, 0.35),
                ("p95_pitch_dev_cents", cf_v.p95_pitch_dev_cents, gf_v[0].p95_pitch_dev_cents, 0.45),
                ("fast_vib_cents", cf_v.fast_vib_cents, gf_v[0].fast_vib_cents, 0.35),
                ("sub_rumble", cf_v.sub_rumble, gf_v[0].sub_rumble, 1e-4),
                ("early_flatness", cf_v.early_flatness, gf_v[0].early_flatness, 1e-3),
                ("sust_flatness", cf_v.sust_flatness, gf_v[0].sust_flatness, 1e-3),
            ] {
                assert!(
                    (cv - gv).abs() <= tol,
                    "Short-note release-vibrato {fname} parity mismatch: cpu={cv:.4}, gpu={gv:.4}"
                );
            }
        }

        // Regression test for early_pitch_dev_st frames 7..9 GPU/CPU parity
        {
            let pitch_gate = 0.50f64;
            let mut g_ep = SidGenome::default();
            g_ep.ad = 0x08;
            g_ep.sr = 0xAA;
            g_ep.firstwave = 0xFF;
            g_ep.wt_len = 11;
            g_ep.wt_loop = 10;
            for t in 0..11 {
                g_ep.wt_wave[t] = 0x21;
                g_ep.wt_note[t] = if (7..10).contains(&t) { 5 } else { 0 };
            }
            let vf_ep = cpu_8580.build_voice_frames(&g_ep, 64, pitch_gate, 1.0, 1, false, None, 0.0);
            let nf_ep = vf_ep.n_frames;
            let job_ep = GpuNoteJob {
                frame_ctrl: vf_ep.frame_ctrl.clone(),
                frame_freq: vf_ep.frame_freq.clone(),
                frame_pw: vf_ep.frame_pw.clone(),
                frame_ad: vf_ep.frame_ad.clone(),
                frame_sr: vf_ep.frame_sr.clone(),
                frame_cut: vec![0xFF; nf_ep],
                frame_res: vec![0; nf_ep],
                frame_fmode: vec![0x90; nf_ep],
                voice_is_filtered: false,
                trim_test_f0: false,
                ring_mod_ratio: g_ep.ring_mod_ratio,
            };
            let (cw_ep, ep_ep) = cpu_8580.synthesize_genome_ex(&g_ep, 64, pitch_gate, 1.0, 1, None, false, true);
            let cf_ep = compute_audio_features(&cw_ep, sr, 64, Some(pitch_gate), ep_ep);
            let gf_ep = eng
                .render_fused_features_batch_ex(
                    &[job_ep],
                    &[64],
                    &[Some(pitch_gate)],
                    nf_ep,
                    spf,
                    nf_ep * spf,
                    sr,
                    false,
                    true,
                    true,
                )
                .expect("Early pitch deviation GPU features failed");
            assert!(
                cf_ep.early_pitch_dev_st >= 3.0,
                "Expected early_pitch_dev_st >= 3.0 on frames 7..9 pitch glitch, got {}",
                cf_ep.early_pitch_dev_st
            );
            assert!(
                (cf_ep.early_pitch_dev_st - gf_ep[0].early_pitch_dev_st).abs() <= 0.05,
                "early_pitch_dev_st frames 7..9 parity mismatch: cpu={:.4}, gpu={:.4}",
                cf_ep.early_pitch_dev_st,
                gf_ep[0].early_pitch_dev_st
            );
        }

        // Also verify 6581 & filter-grid 32-spec correlation + loss parity
        let (dry_w, nf_d, _, ep_d) = cpu_8580.synthesize_prefilter_dry_ex(&genomes[2], 64, gate_sec, 1.0, 1, false, true);
        let specs: Vec<FilterSpec> = (0..32)
            .map(|i| FilterSpec {
                filt_enabled: 1,
                filt_mode: [0x90u8, 0xA0, 0xB0, 0xC0][i % 4],
                filt_cutoff: (0x18 + (i / 2) * 12).min(0xE8) as u8,
                filt_res: (i % 15) as u8,
                filt_voice_mask: 0x01,
                ..FilterSpec::default()
            })
            .collect();
        let ff: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = specs
            .iter()
            .map(|fs| build_static_filter_frames(Some(fs), false, nf_d))
            .collect();
        let gpu_gf = eng
            .apply_filter_grid_features_batch_ex(
                &dry_w, nf_d, spf, &ff, dry_w.len() / 4, sr, 64, Some(gate_sec), ep_d, false, true, false, true,
            )
            .expect("apply_filter_grid_features_batch_ex failed");
        let mut grid_cpu = Vec::with_capacity(32);
        let mut grid_gpu = Vec::with_capacity(32);
        for (i, fs) in specs.iter().enumerate() {
            let cw = cpu_8580.apply_filter_to_dry_ex(&dry_w, nf_d, false, Some(fs), 0, false, true);
            let cf = compute_audio_features(&cw, sr, 64, Some(gate_sec), ep_d);
            let cl = compute_patch_loss(std::slice::from_ref(&cpu_feats[2]), &[cf], &genomes[2], &[1.0], 0.0);
            let gl = compute_patch_loss(std::slice::from_ref(&cpu_feats[2]), &[gpu_gf[i].clone()], &genomes[2], &[1.0], 0.0);
            assert!((gl - cl).abs() <= 0.005, "Filter grid loss diff at #{i}: gl={gl} vs cl={cl}");
            grid_cpu.push(cl);
            grid_gpu.push(gl);
        }
        let corr = pearson_corr(&grid_cpu, &grid_gpu);
        eprintln!("Stage2b 32-spec filter-grid loss corr={:.6}", corr);
        assert!(corr > 0.999, "Expected rank/pearson correlation > 0.999, got {corr}");

        // 6581 parity
        let cpu_6581 = FastGt2SidRenderer::new(sr, true, 1);
        let (g6, job6, nf6) = build_simple_genome_and_job(
            0x41, 0xFF, 0x07, 0x96, 0x0400, 58, gate_sec, 1.498, Some(&f_lp), true, false,
        );
        let (cw6, ep6) = cpu_6581.synthesize_genome_ex(&g6, 58, gate_sec, 1.0, 1, Some(&f_lp), false, true);
        let cf6 = compute_audio_features(&cw6, sr, 58, Some(gate_sec), ep6);
        let gf6 = eng
            .render_fused_features_batch_ex(
                &[job6], &[58], &[Some(gate_sec)], nf6, cpu_6581.samples_per_frame, nf6 * cpu_6581.samples_per_frame, sr, true, true, true,
            )
            .expect("6581 GPU features failed");
        let cl6 = compute_patch_loss(std::slice::from_ref(&ref_f), &[cf6], &g6, &[1.0], 0.0);
        let gl6 = compute_patch_loss(std::slice::from_ref(&ref_f), &[gf6[0].clone()], &g6, &[1.0], 0.0);
        assert!((gl6 - cl6).abs() <= 0.005, "6581 loss diff: gl={gl6} vs cl={cl6}");
    }

    #[test]
    fn test_stage2b_benchmark_1704_filter_grid_48khz_aa() {
        use crate::autotune::{build_preferred_filter_grid, NoteSample};
        use crate::loss::{compute_audio_features, compute_patch_loss};
        use rayon::prelude::*;
        use std::time::Instant;

        let Some(eng) = global_cuda_engine() else {
            eprintln!("skipping CUDA test: no CUDA GPU available");
            return;
        };
        let sr = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let grid = build_preferred_filter_grid(); // 142 filters
        let samples = [
            NoteSample { midi_pitch: 52, gate_sec: 0.70, velocity_dyn: 0.9 },
            NoteSample { midi_pitch: 60, gate_sec: 0.70, velocity_dyn: 1.0 },
            NoteSample { midi_pitch: 67, gate_sec: 0.70, velocity_dyn: 0.85 },
        ];
        let mut bases = Vec::with_capacity(4);
        for &w in &[0x11u8, 0x21, 0x41, 0x57] {
            let mut g = SidGenome::default();
            g.wt_len = 1;
            g.wt_wave[0] = w;
            g.ad = 0x09;
            g.sr = 0x88;
            bases.push(g);
        }

        let n_b = bases.len();
        let n_f = grid.len();
        let n_s = samples.len();
        let total_jobs = n_b * n_f * n_s; // 4 * 171 * 3 = 2052
        assert_eq!(total_jobs, 2052);

        let ref_feats: Vec<AudioFeatures> = samples
            .iter()
            .map(|s| {
                let (w, ep) = renderer.synthesize_genome_ex(
                    &bases[1], s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1, Some(&grid[10]), true, true,
                );
                compute_audio_features(&w, sr, s.midi_pitch, Some(s.gate_sec as f64), ep)
            })
            .collect();
        let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

        let mut jobs = Vec::with_capacity(total_jobs);
        let mut pitches = Vec::with_capacity(total_jobs);
        let mut gates = Vec::with_capacity(total_jobs);
        let mut nf_common = 0usize;
        for g in &bases {
            for fs in &grid {
                for s in &samples {
                    let vf = renderer.build_voice_frames(
                        g, s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1, true, None, 0.0,
                    );
                    nf_common = vf.n_frames;
                    let (cut, res, fmode) = if fs.filt_enabled != 0 {
                        renderer.compute_filter_frames_raw(Some(fs), vf.n_frames)
                    } else {
                        (vec![0xFF; vf.n_frames], vec![0; vf.n_frames], vec![0x90; vf.n_frames])
                    };
                    jobs.push(GpuNoteJob {
                        frame_ctrl: vf.frame_ctrl,
                        frame_freq: vf.frame_freq,
                        frame_pw: vf.frame_pw,
                        frame_ad: vf.frame_ad,
                        frame_sr: vf.frame_sr,
                        frame_cut: cut,
                        frame_res: res,
                        frame_fmode: fmode,
                        voice_is_filtered: fs.filt_enabled != 0 && (fs.filt_voice_mask & 1) != 0,
                        trim_test_f0: vf.has_test_f0,
                        ring_mod_ratio: g.ring_mod_ratio,
                    });
                    pitches.push(s.midi_pitch);
                    gates.push(Some(s.gate_sec as f64));
                }
            }
        }
        let n_out = nf_common * renderer.samples_per_frame;

        // Warmup GPU & mask cache
        let _ = eng.render_fused_features_batch_ex(
            &jobs[..16], &pitches[..16], &gates[..16], nf_common, renderer.samples_per_frame, n_out, sr, false, true, true,
        ).unwrap();

        // Stage 2b Fused benchmark (with sub-step breakdown)
        let t2b = Instant::now();
        let feats_2b = eng.render_fused_features_batch_ex(
            &jobs, &pitches, &gates, nf_common, renderer.samples_per_frame, n_out, sr, false, true, true,
        ).unwrap();
        let ms_2b_gpu = t2b.elapsed().as_secs_f64() * 1000.0;
        let t2b_loss = Instant::now();
        let losses_2b: Vec<f32> = (0..(n_b * n_f))
            .into_par_iter()
            .map(|p| {
                let b_idx = p / n_f;
                let base = p * n_s;
                compute_patch_loss(&ref_feats, &feats_2b[base..base + n_s], &bases[b_idx], &dyns, 0.0)
            })
            .collect();
        let ms_2b = t2b.elapsed().as_secs_f64() * 1000.0;
        let ms_2b_loss = t2b_loss.elapsed().as_secs_f64() * 1000.0;

        // Stage 2b Multi-Dry Batched Filter-Grid + GPU Features (12 drys -> 1,704 filter-grid fan-out in 1 batch)
        let t2b_fg = Instant::now();
        let dry_2b: Vec<(Vec<f32>, usize, bool, f32)> = (0..(n_b * n_s))
            .into_par_iter()
            .map(|idx| {
                let bi = idx / n_s;
                let si = idx % n_s;
                let s = &samples[si];
                renderer.synthesize_prefilter_dry_ex(
                    &bases[bi], s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1, true, true,
                )
            })
            .collect();
        let ms_2b_fg_dry = t2b_fg.elapsed().as_secs_f64() * 1000.0;
        let dry_refs: Vec<&[f32]> = dry_2b.iter().map(|d| d.0.as_slice()).collect();
        let mut fg_frames = Vec::with_capacity(total_jobs);
        let mut fg_dry_idx = Vec::with_capacity(total_jobs);
        let mut fg_ep = Vec::with_capacity(total_jobs);
        let mut fg_trim = Vec::with_capacity(total_jobs);
        let filter_frame_cache: Vec<(Vec<u8>, Vec<u8>, Vec<u8>, bool)> = grid
            .iter()
            .map(|fs| {
                let is_filt = fs.filt_enabled != 0 && (fs.filt_voice_mask & 1) != 0;
                if is_filt {
                    let (cut, res, fmode) = renderer.compute_filter_frames_raw(Some(fs), nf_common);
                    (cut, res, fmode, true)
                } else {
                    (vec![0xFF; nf_common], vec![0; nf_common], vec![0x90; nf_common], false)
                }
            })
            .collect();
        for bi in 0..n_b {
            for f_idx in 0..n_f {
                for si in 0..n_s {
                    let d_idx = bi * n_s + si;
                    fg_frames.push(filter_frame_cache[f_idx].clone());
                    fg_dry_idx.push(d_idx as i32);
                    fg_ep.push(dry_2b[d_idx].3);
                    fg_trim.push(dry_2b[d_idx].2);
                }
            }
        }
        let feats_fg = eng.apply_multi_dry_filter_grid_features_batch_ex(
            &dry_refs, &fg_dry_idx, &fg_ep, &fg_trim, &pitches, &gates,
            nf_common, renderer.samples_per_frame, &fg_frames, n_out, sr, false, true, true,
        ).unwrap();
        let losses_fg: Vec<f32> = (0..(n_b * n_f))
            .into_par_iter()
            .map(|p| {
                let b_idx = p / n_f;
                let base = p * n_s;
                compute_patch_loss(&ref_feats, &feats_fg[base..base + n_s], &bases[b_idx], &dyns, 0.0)
            })
            .collect();
        let ms_2b_fg = t2b_fg.elapsed().as_secs_f64() * 1000.0;

        // Stage 2a benchmark (breakdown: GPU render+D2H vs CPU features+loss)
        let t2a = Instant::now();
        let (wavs_2a, eps_2a) = eng.render_fused_batch_ex(
            &jobs, nf_common, renderer.samples_per_frame, n_out, sr, false, true, true,
        ).unwrap();
        let ms_2a_gpu = t2a.elapsed().as_secs_f64() * 1000.0;
        let losses_2a: Vec<f32> = (0..(n_b * n_f))
            .into_par_iter()
            .map(|p| {
                let b_idx = p / n_f;
                let base = p * n_s;
                let cf: Vec<AudioFeatures> = (0..n_s)
                    .map(|si| compute_audio_features(&wavs_2a[base + si], sr, samples[si].midi_pitch, Some(samples[si].gate_sec as f64), eps_2a[base + si]))
                    .collect();
                compute_patch_loss(&ref_feats, &cf, &bases[b_idx], &dyns, 0.0)
            })
            .collect();
        let ms_2a = t2a.elapsed().as_secs_f64() * 1000.0;

        // CPU 32-thread benchmark (dry-cached filter grid)
        let t_cpu = Instant::now();
        let dry_caches: Vec<Vec<(Vec<f32>, usize, bool, f32)>> = bases
            .par_iter()
            .map(|g| {
                samples.iter().map(|s| renderer.synthesize_prefilter_dry_ex(g, s.midi_pitch, s.gate_sec as f64, s.velocity_dyn as f64, 1, true, true)).collect()
            })
            .collect();
        let losses_cpu: Vec<f32> = (0..(n_b * n_f))
            .into_par_iter()
            .map(|p| {
                let b_idx = p / n_f;
                let f_idx = p % n_f;
                let cf: Vec<AudioFeatures> = (0..n_s)
                    .map(|si| {
                        let (ref dry, nf, ht0, ep) = dry_caches[b_idx][si];
                        let w = renderer.apply_filter_to_dry_ex(dry, nf, ht0, Some(&grid[f_idx]), 0, true, true);
                        compute_audio_features(&w, sr, samples[si].midi_pitch, Some(samples[si].gate_sec as f64), ep)
                    })
                    .collect();
                compute_patch_loss(&ref_feats, &cf, &bases[b_idx], &dyns, 0.0)
            })
            .collect();
        let ms_cpu = t_cpu.elapsed().as_secs_f64() * 1000.0;

        let max_loss_diff = losses_2b.iter().zip(losses_2a.iter()).map(|(&a, &b)| (a - b).abs()).fold(0.0f32, f32::max);
        let max_fg_diff = losses_fg.iter().zip(losses_cpu.iter()).map(|(&a, &b)| (a - b).abs()).fold(0.0f32, f32::max);
        let corr = pearson_corr(&losses_2a, &losses_2b);
        assert!(max_loss_diff <= 0.005, "1704-job Stage 2b vs 2a max diff {max_loss_diff} > 0.005");
        assert!(max_fg_diff <= 0.005, "1704-job Stage 2b Multi-Dry FG diff {max_fg_diff} > 0.005");
        assert!(corr > 0.9999, "1704-job corr {corr} <= 0.9999");

        eprintln!(
            "\n=== 1,704-Job Filter Grid (4x142x3 @ 48kHz 4xAA, {} samples/note) ===\n\
             Sub-timings: Stage2a_GPU={:.1}ms, Stage2a_CPU_feats={:.1}ms | Stage2b_Fused_GPU={:.1}ms, Stage2b_loss={:.1}ms | Stage2b_MultiDryFG_dry={:.1}ms\n\
             CPU 32-thread (dry-cached): {:.1} ms ({:.0} jobs/s)\n\
             CUDA Stage 2a (D2H wav + CPU feats): {:.1} ms ({:.0} jobs/s, {:.2}x vs CPU)\n\
             CUDA Stage 2b Fused (VRAM feats): {:.1} ms ({:.0} jobs/s, {:.2}x vs CPU, {:.2}x vs Stage 2a)\n\
             CUDA Stage 2b Multi-Dry Filter-Grid (VRAM feats): {:.1} ms ({:.0} jobs/s, {:.2}x vs CPU, {:.2}x vs Stage 2a)\n\
             Parity: max_loss_diff={:.2e}, max_fg_diff={:.2e}, pearson_r={:.6}, n_pairs={}",
            n_out,
            ms_2a_gpu, ms_2a - ms_2a_gpu, ms_2b_gpu, ms_2b_loss, ms_2b_fg_dry,
            ms_cpu, 1704.0 / (ms_cpu * 1e-3),
            ms_2a, 1704.0 / (ms_2a * 1e-3), ms_cpu / ms_2a,
            ms_2b, 1704.0 / (ms_2b * 1e-3), ms_cpu / ms_2b, ms_2a / ms_2b,
            ms_2b_fg, 1704.0 / (ms_2b_fg * 1e-3), ms_cpu / ms_2b_fg, ms_2a / ms_2b_fg,
            max_loss_diff, max_fg_diff, corr, losses_cpu.len()
        );
    }

    #[test]
    fn test_microbatcher_multi_worker_gpu_throughput() {
        use std::sync::Barrier;
        use std::time::Instant;

        let Some(eng) = global_cuda_engine() else {
            eprintln!("skipping CUDA test: no CUDA GPU available");
            return;
        };
        assert!(eng.has_gpu_feature_extraction());

        let sr = 48_000u32;
        let gate_sec = 0.70f64;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let spf = renderer.samples_per_frame;
        let pitches = [48i32, 55, 60, 67];

        let mut base_jobs = Vec::with_capacity(4);
        let mut nf_common = 0usize;
        for (idx, &p) in pitches.iter().enumerate() {
            let wave = [0x41u8, 0x21, 0x61, 0x51][idx];
            let (_, job, nf) = build_simple_genome_and_job(
                wave, 0xFF, 0x18, 0xA6, 0x0580, p, gate_sec, 1.498, None, false, false,
            );
            nf_common = nf;
            base_jobs.push(job);
        }
        let n_out = nf_common * spf;
        let meta = MicroBatchMeta {
            sample_rate: sr,
            is_6581: false,
            aa_decimation: true,
            n_frames: nf_common,
            samples_per_frame: spf,
            n_out_samples: n_out,
            peak_norm: true,
        };

        // Direct reference for the 4 templates
        let ref_feats = eng
            .render_fused_features_batch_ex(
                &base_jobs,
                &pitches,
                &[Some(gate_sec); 4],
                nf_common,
                spf,
                n_out,
                sr,
                false,
                true,
                true,
            )
            .unwrap();

        let ref_rms: [f32; 4] = std::array::from_fn(|i| ref_feats[i].raw_rms);
        let (launches_before, jobs_before) = eng.microbatch_stats();
        let n_workers = 16usize;
        let iters_per_worker = 10usize;
        let jobs_per_iter = 32usize;
        let total_submitted = n_workers * iters_per_worker * jobs_per_iter;
        let barrier = std::sync::Arc::new(Barrier::new(n_workers));

        let t0 = Instant::now();
        let handles: Vec<_> = (0..n_workers)
            .map(|w_id| {
                let b = std::sync::Arc::clone(&barrier);
                let tmpls = base_jobs.clone();
                std::thread::spawn(move || {
                    b.wait();
                    let mut checked = 0usize;
                    for iter_i in 0..iters_per_worker {
                        let mut batch_jobs = Vec::with_capacity(jobs_per_iter);
                        let mut batch_pitches = Vec::with_capacity(jobs_per_iter);
                        let mut batch_gates = Vec::with_capacity(jobs_per_iter);
                        for j in 0..jobs_per_iter {
                            let tpl_idx = (w_id + iter_i + j) & 3;
                            batch_jobs.push(tmpls[tpl_idx].clone());
                            batch_pitches.push(pitches[tpl_idx]);
                            batch_gates.push(Some(gate_sec));
                        }
                        let out = eng
                            .submit_fused_features_microbatch(
                                batch_jobs,
                                batch_pitches,
                                batch_gates,
                                meta,
                            )
                            .unwrap();
                        assert_eq!(out.len(), jobs_per_iter);
                        if iter_i == 0 {
                            for j in 0..jobs_per_iter {
                                let tpl_idx = (w_id + iter_i + j) & 3;
                                let diff = (out[j].raw_rms - ref_rms[tpl_idx]).abs();
                                assert!(
                                    diff < 1e-6,
                                    "worker {w_id} slot {j} raw_rms diff {diff} >= 1e-6"
                                );
                            }
                        }
                        checked += out.len();
                    }
                    checked
                })
            })
            .collect();

        let mut total_checked = 0usize;
        for h in handles {
            total_checked += h.join().unwrap();
        }
        let elapsed_ms = t0.elapsed().as_secs_f64() * 1000.0;
        let (launches_after, jobs_after) = eng.microbatch_stats();
        let launches = launches_after.saturating_sub(launches_before).max(1);
        let coalesced_jobs = jobs_after.saturating_sub(jobs_before);
        let avg_batch = coalesced_jobs as f64 / launches as f64;
        let notes_per_sec = total_submitted as f64 / (elapsed_ms * 1e-3);

        assert_eq!(total_checked, total_submitted);
        assert!(eng.has_concurrent_callers(), "16 workers must trigger concurrency detection");
        assert!(
            avg_batch > 64.0,
            "Expected 16 workers x 32 jobs to coalesce (avg_batch={avg_batch:.1} <= 64.0)"
        );

        eprintln!(
            "\n=== Stage 2c Micro-Batcher (16 workers x 10 x 32 = {} notes @ 48kHz 4xAA) ===\n\
             Wall time: {:.1} ms ({:.0} notes/sec) | GPU launches: {} | Avg batch size: {:.1} notes",
            total_submitted, elapsed_ms, notes_per_sec, launches, avg_batch
        );
    }
    }
}
