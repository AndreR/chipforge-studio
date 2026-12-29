use crate::audio_player::{MidiPreviewCtrl, MidiPreviewNote, TrackerSongSlices};
use crate::diagnostics::ab_compare::{chroma_cosine, compute_chroma_75ms_at, Chroma75msScratch};
use crate::diagnostics::capture::{
    capture_ab_bundle, capture_sng_bundle, DiagCaptureConfig, DiagRefBundle, DiagSidBundle,
};
use crate::diagnostics::detectors::{find_tick_snapshot, voice_regs};
use crate::diagnostics::ffi::NativeTickAttribution;
use crate::diagnostics::lufs::normalize_bundle_to_lufs;
use crate::diagnostics::masking::compute_smr_db;
use crate::diagnostics::psycho::{analyze_psycho, build_erb_bands, NUM_ERB_BANDS};
use crate::sid_model::StatefulSidChip;
use realfft::RealFftPlanner;
use std::f32::consts::TAU;
use std::f64::consts::PI;

pub const KAISER127_TAPS: usize = 127;
pub const KAISER127_HALF: usize = KAISER127_TAPS / 2;
pub const KAISER127_CUTOFF_HZ: f64 = 10_500.0;
pub const KAISER127_BETA: f64 = 7.85;
pub const PROBE_TARGET_SR: u32 = 24_000;
pub const LINEAR_HARMONIC_BINS: usize = 96;

/// Flat blittable Zoom-2 time-slice frame (`256` bytes, align `4`, zero strings/pointers).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeTimeSliceFrame {
    pub time_sec: f32,
    pub row_idx: i32,
    pub tick_in_row: u16,
    pub active_voice_mask: u16,
    pub sharpness_acum: f32,
    pub roughness_asper: f32,
    pub smr_sf2_db: f32,
    pub smr_sid_db: f32,
    pub chroma_cos: f32,
    pub dominant_masker_voice: i8,
    pub has_ab: u8,
    pub _pad0: u16,
    pub voice_f0_hz: [f32; 9],
    pub voice_detune_cents: [f32; 9],
    pub voice_pre_db: [f32; 9],
    pub voice_post_db: [f32; 9],
    pub voice_regs: [[u8; 7]; 9],
    pub filter_regs: [[u8; 4]; 3],
    pub _pad1: u8,
}

impl Default for NativeTimeSliceFrame {
    fn default() -> Self {
        Self {
            time_sec: 0.0,
            row_idx: -1,
            tick_in_row: 0,
            active_voice_mask: 0,
            sharpness_acum: 0.0,
            roughness_asper: 0.0,
            smr_sf2_db: 0.0,
            smr_sid_db: 0.0,
            chroma_cos: 1.0,
            dominant_masker_voice: -1,
            has_ab: 0,
            _pad0: 0,
            voice_f0_hz: [0.0; 9],
            voice_detune_cents: [0.0; 9],
            voice_pre_db: [-120.0; 9],
            voice_post_db: [-120.0; 9],
            voice_regs: [[0; 7]; 9],
            filter_regs: [[0; 4]; 3],
            _pad1: 0,
        }
    }
}

fn bessel_i0(x: f64) -> f64 {
    let half_x = x * 0.5;
    let mut sum = 1.0;
    let mut term = 1.0;
    for k in 1..30 {
        let ratio = half_x / (k as f64);
        term *= ratio * ratio;
        sum += term;
        if term < 1e-15 * sum {
            break;
        }
    }
    sum
}

/// Designs a DC-normalized symmetric linear-phase 127-tap Kaiser-windowed sinc lowpass FIR.
/// At `fc = 10_500 Hz`, `fs = 48_000 Hz`, `beta = 7.85`, stopband attenuation exceeds `75 dB`
/// at `>= 12_000 Hz` with flat passband (`< ±0.05 dB` at `1_000 Hz`).
pub fn build_kaiser127_lowpass(fc_hz: f64, fs_hz: f64, beta: f64) -> [f64; KAISER127_TAPS] {
    let norm_fc = (fc_hz / fs_hz).clamp(0.01, 0.48);
    let denom = bessel_i0(beta);
    let center = KAISER127_HALF as f64;
    let mut h = [0.0_f64; KAISER127_TAPS];
    let mut sum = 0.0_f64;
    for (n, dst) in h.iter_mut().enumerate() {
        let m = (n as f64) - center;
        let sinc = if m.abs() < 1e-12 {
            2.0 * norm_fc
        } else {
            (2.0 * PI * norm_fc * m).sin() / (PI * m)
        };
        let pos = m / center;
        let arg = (1.0 - pos * pos).max(0.0).sqrt();
        let win = bessel_i0(beta * arg) / denom;
        let v = sinc * win;
        *dst = v;
        sum += v;
    }
    if sum.abs() > 1e-12 {
        let inv = 1.0 / sum;
        for v in &mut h {
            *v *= inv;
        }
    }
    h
}

/// Zero-phase-centered 127-tap Kaiser-Sinc anti-aliasing decimation from `48 kHz` to `24 kHz`.
pub fn downsample_48k_to_24k_kaiser127(samples: &[f32]) -> Vec<f32> {
    if samples.is_empty() {
        return Vec::new();
    }
    let h = build_kaiser127_lowpass(KAISER127_CUTOFF_HZ, 48_000.0, KAISER127_BETA);
    let out_len = samples.len().div_ceil(2);
    let mut out = Vec::with_capacity(out_len);
    let n = samples.len() as isize;

    for k in 0..out_len {
        let center = (k * 2) as isize;
        let mut acc = 0.0_f64;
        for (t, &coeff) in h.iter().enumerate() {
            let idx = center + (t as isize) - (KAISER127_HALF as isize);
            if idx >= 0 && idx < n {
                acc += (samples[idx as usize] as f64) * coeff;
            }
        }
        out.push(acc as f32);
    }
    out
}

/// Anti-aliased conversion from arbitrary `src_sr` to `24_000 Hz` mono using the 127-tap Kaiser-Sinc FIR.
pub fn resample_to_24k_anti_aliased(samples: &[f32], src_sr: u32) -> Vec<f32> {
    if samples.is_empty() {
        return Vec::new();
    }
    if src_sr == 48_000 {
        return downsample_48k_to_24k_kaiser127(samples);
    }
    if src_sr == PROBE_TARGET_SR {
        return samples.to_vec();
    }
    let sr_f = src_sr.max(8000) as f64;
    let filtered: Vec<f32> = if src_sr > PROBE_TARGET_SR {
        let h = build_kaiser127_lowpass(10_500.0_f64.min(0.44 * sr_f), sr_f, KAISER127_BETA);
        let n = samples.len() as isize;
        (0..samples.len())
            .map(|c| {
                let center = c as isize;
                let mut acc = 0.0_f64;
                for (t, &coeff) in h.iter().enumerate() {
                    let idx = center + (t as isize) - (KAISER127_HALF as isize);
                    if idx >= 0 && idx < n {
                        acc += (samples[idx as usize] as f64) * coeff;
                    }
                }
                acc as f32
            })
            .collect()
    } else {
        samples.to_vec()
    };

    let ratio = sr_f / (PROBE_TARGET_SR as f64);
    let out_len = ((filtered.len() as f64) / ratio).round().max(1.0) as usize;
    let mut out = Vec::with_capacity(out_len);
    for k in 0..out_len {
        let pos = (k as f64) * ratio;
        let i0 = (pos.floor() as usize).min(filtered.len() - 1);
        let i1 = (i0 + 1).min(filtered.len() - 1);
        let frac = (pos - (i0 as f64)) as f32;
        out.push(filtered[i0] * (1.0 - frac) + filtered[i1] * frac);
    }
    out
}

fn apply_edge_fade_5ms(samples: &mut [f32], sr: u32) {
    let fade = ((0.005 * sr as f64).round() as usize).min(samples.len() / 2);
    if fade < 2 {
        return;
    }
    for i in 0..fade {
        let w = 0.5 - 0.5 * (std::f32::consts::PI * (i as f32) / (fade as f32)).cos();
        samples[i] *= w;
        let j = samples.len() - 1 - i;
        samples[j] *= w;
    }
}

fn compute_linear_96_bins(
    mono: &[f32],
    sr: u32,
    t0_idx: usize,
    t1_idx: usize,
    num_cols: usize,
) -> Vec<f32> {
    let mut out = vec![0.0_f32; num_cols * LINEAR_HARMONIC_BINS];
    if mono.is_empty() || num_cols == 0 || t1_idx <= t0_idx {
        return out;
    }
    let fft_n = 2048usize;
    let mut planner = RealFftPlanner::<f32>::new();
    let r2c = planner.plan_fft_forward(fft_n);
    let mut in_buf = vec![0.0_f32; fft_n];
    let mut spec = r2c.make_output_vec();
    let hann: Vec<f32> = (0..fft_n)
        .map(|i| 0.5 * (1.0 - (TAU * (i as f32) / ((fft_n - 1) as f32)).cos()))
        .collect();
    let bin_hz = (sr as f64) / (fft_n as f64);
    let f_max = 6000.0_f64;
    let norm = 1.0 / (fft_n as f32 * 0.25);

    for col in 0..num_cols {
        let center = t0_idx + ((col * (t1_idx - t0_idx)) / num_cols.max(1));
        let half = fft_n / 2;
        for i in 0..fft_n {
            let idx = (center as isize) + (i as isize) - (half as isize);
            in_buf[i] = if idx >= 0 && (idx as usize) < mono.len() {
                mono[idx as usize] * hann[i]
            } else {
                0.0
            };
        }
        if r2c.process(&mut in_buf, &mut spec).is_ok() {
            for b in 0..LINEAR_HARMONIC_BINS {
                let hz0 = (b as f64 / LINEAR_HARMONIC_BINS as f64) * f_max;
                let hz1 = ((b + 1) as f64 / LINEAR_HARMONIC_BINS as f64) * f_max;
                let k0 = ((hz0 / bin_hz).floor() as usize).clamp(1, spec.len().saturating_sub(1));
                let k1 = ((hz1 / bin_hz).ceil() as usize).clamp(k0 + 1, spec.len());
                let mut peak = 0.0_f32;
                for c in spec.iter().take(k1).skip(k0) {
                    let m = c.norm() * norm;
                    if m > peak {
                        peak = m;
                    }
                }
                let db = 20.0 * (peak + 1e-6).log10();
                out[col * LINEAR_HARMONIC_BINS + b] = ((db + 60.0) / 54.0).clamp(0.0, 1.0);
            }
        }
    }
    out
}

fn resample_erb_matrix(
    specific_loudness: &[[f32; NUM_ERB_BANDS]],
    hop_frames: usize,
    s0: usize,
    s1: usize,
    num_cols: usize,
) -> Vec<f32> {
    let mut out = vec![0.0_f32; num_cols * NUM_ERB_BANDS];
    if specific_loudness.is_empty() || num_cols == 0 || s1 <= s0 {
        return out;
    }
    let max_t = specific_loudness.len() - 1;
    let mut max_v = 0.5_f32;
    for row in specific_loudness {
        for &v in row {
            if v > max_v {
                max_v = v;
            }
        }
    }
    let inv_max = 1.0 / max_v;
    for col in 0..num_cols {
        let f = s0 + ((col * (s1 - s0)) / num_cols.max(1));
        let t = (f / hop_frames).min(max_t);
        for b in 0..NUM_ERB_BANDS {
            out[col * NUM_ERB_BANDS + b] = (specific_loudness[t][b] * inv_max).clamp(0.0, 1.0);
        }
    }
    out
}

pub struct SliceProbeResult {
    pub frames: Vec<NativeTimeSliceFrame>,
    pub top_erb32: Vec<f32>,
    pub mid_erb32: Vec<f32>,
    pub mid_lin96: Vec<f32>,
    pub probe_wav_24k: Vec<f32>,
}

pub fn build_wav_slice_probe(
    left: &[f32],
    right: &[f32],
    sample_rate: u32,
    start_sec: f32,
    end_sec: f32,
    num_cols: usize,
) -> SliceProbeResult {
    let sr = sample_rate.clamp(8000, 192_000);
    let n = left.len().min(right.len());
    let mono: Vec<f32> = (0..n).map(|i| 0.5 * (left[i] + right[i])).collect();
    let s0 = ((start_sec.max(0.0) as f64) * sr as f64).round() as usize;
    let s1 = (((end_sec.max(start_sec + 0.05) as f64) * sr as f64).round() as usize).min(n);
    let s0 = s0.min(n.saturating_sub(1));
    let s1 = s1.max((s0 + 1).min(n));

    let psy = analyze_psycho(&mono, sr);
    let step_hops = 2usize; // 20 ms
    let h0 = s0 / psy.hop_frames;
    let h1 = (s1 / psy.hop_frames).min(psy.num_frames.saturating_sub(1));
    let mut frames = Vec::new();
    for t in (h0..=h1).step_by(step_hops) {
        let p = psy.pitch.get(t).copied().unwrap_or_default();
        let det_ct = if p.confidence > 0.6 && p.f0_hz > 50.0 {
            let mf = 69.0 + 12.0 * (p.f0_hz / 440.0).log2();
            (mf - mf.round()) * 100.0
        } else {
            0.0
        };
        let mut fr = NativeTimeSliceFrame {
            time_sec: (t * psy.hop_frames) as f32 / (sr as f32),
            sharpness_acum: psy.sharpness_acum.get(t).copied().unwrap_or(0.0),
            roughness_asper: psy.roughness_asper.get(t).copied().unwrap_or(0.0),
            ..Default::default()
        };
        fr.voice_f0_hz[0] = p.f0_hz;
        fr.voice_detune_cents[0] = det_ct;
        fr.voice_post_db[0] = 20.0 * psy.frame_rms.get(t).copied().unwrap_or(0.0).max(1e-6).log10();
        frames.push(fr);
    }

    let top_erb32 = resample_erb_matrix(&psy.specific_loudness, psy.hop_frames, s0, s1, num_cols);
    let mid_erb32 = top_erb32.clone();
    let mid_lin96 = compute_linear_96_bins(&mono, sr, s0, s1, num_cols);

    // Clamp micro-WAV clip to <= 2.0 s centered on [s0..s1].
    let max_clip = (sr as usize) * 2;
    let (w0, w1) = if s1 - s0 > max_clip {
        let mid = (s0 + s1) / 2;
        (mid - max_clip / 2, mid + max_clip / 2)
    } else {
        (s0, s1)
    };
    let mut seg = mono[w0..w1].to_vec();
    apply_edge_fade_5ms(&mut seg, sr);
    let probe_wav_24k = resample_to_24k_anti_aliased(&seg, sr);

    SliceProbeResult {
        frames,
        top_erb32,
        mid_erb32,
        mid_lin96,
        probe_wav_24k,
    }
}

pub fn build_sid_or_ab_slice_probe(
    sid: &DiagSidBundle,
    reference: Option<&DiagRefBundle>,
    attrs: &[NativeTickAttribution],
    total_rows: usize,
    window: SliceProbeWindow,
) -> SliceProbeResult {
    let SliceProbeWindow {
        start_sec,
        end_sec,
        num_cols,
        target_voice,
        target_channel,
    } = window;
    let sr = sid.sample_rate;
    let n = sid.total_frames;
    let n_ch = sid.num_sids * 3;
    let s0 = ((start_sec.max(0.0) as f64) * sr as f64).round() as usize;
    let s1 = (((end_sec.max(start_sec + 0.05) as f64) * sr as f64).round() as usize).min(n);
    let s0 = s0.min(n.saturating_sub(1));
    let s1 = s1.max((s0 + 1).min(n));

    let sid_psy = analyze_psycho(&sid.sid_master_mono, sr);
    let voice_psy: Vec<_> = (0..n_ch)
        .map(|v| analyze_psycho(&sid.sid_post_solo[v], sr))
        .collect();
    let ref_psy = reference.map(|r| analyze_psycho(&r.ref_master_mono, sr));
    let ref_ch_psy: Vec<Option<_>> = if let Some(r) = reference {
        (0..16)
            .map(|ch| {
                if (r.active_channel_mask & (1u16 << ch)) != 0 && !r.ref_ch[ch].is_empty() {
                    Some(analyze_psycho(&r.ref_ch[ch], sr))
                } else {
                    None
                }
            })
            .collect()
    } else {
        Vec::new()
    };
    let sng_pre_psy = if reference.is_none() && n_ch > 0 {
        let mut pre_mix = vec![0.0_f32; n];
        if target_voice >= 0 && (target_voice as usize) < n_ch {
            pre_mix.copy_from_slice(&sid.sid_pre[target_voice as usize][..n]);
        } else {
            let inv = 1.0 / (n_ch as f32);
            for pre_ch in sid.sid_pre.iter().take(n_ch) {
                for (dst, &src) in pre_mix.iter_mut().zip(pre_ch[..n].iter()) {
                    *dst += src * inv;
                }
            }
        }
        Some(analyze_psycho(&pre_mix, sr))
    } else {
        None
    };
    let (band_centers, band_bark, _dz, _edges) = build_erb_bands();

    // Chroma setup (75 ms) for A/B slice readout
    let win75_len = ((0.075 * sr as f64).round() as usize).clamp(512, 4096);
    let chroma_fft_n = win75_len.next_power_of_two().max(4096);
    let mut c_planner = RealFftPlanner::<f32>::new();
    let c_r2c = c_planner.plan_fft_forward(chroma_fft_n);
    let tukey_75: Vec<f32> = (0..win75_len)
        .map(|i| {
            let x = (i as f32) / ((win75_len - 1).max(1) as f32);
            let a = 0.25_f32;
            if x < a * 0.5 {
                0.5 * (1.0 + (std::f32::consts::PI * (2.0 * x / a - 1.0)).cos())
            } else if x > 1.0 - a * 0.5 {
                0.5 * (1.0 + (std::f32::consts::PI * (2.0 * x / a - 2.0 / a + 1.0)).cos())
            } else {
                1.0
            }
        })
        .collect();
    let mut c_in = vec![0.0_f32; chroma_fft_n];
    let mut c_spec = c_r2c.make_output_vec();

    let h0 = s0 / sid_psy.hop_frames;
    let h1 = (s1 / sid_psy.hop_frames).min(sid_psy.num_frames.saturating_sub(1));
    let mut frames = Vec::new();
    let ch_eval = if target_channel >= 0 {
        target_channel as usize
    } else {
        0
    };

    for t in (h0..=h1).step_by(2) {
        let f_center = (t * sid_psy.hop_frames + sid_psy.hop_frames / 2).min(n.saturating_sub(1));
        let snap = find_tick_snapshot(&sid.tick_snapshots, f_center);
        let row_idx = snap.map(|s| s.row_idx as i32).unwrap_or(-1);
        let tick_in_row = snap.map(|s| s.tick_in_row as u16).unwrap_or(0);

        let mut fr = NativeTimeSliceFrame {
            time_sec: f_center as f32 / (sr as f32),
            row_idx,
            tick_in_row,
            sharpness_acum: sid_psy.sharpness_acum.get(t).copied().unwrap_or(0.0),
            roughness_asper: sid_psy.roughness_asper.get(t).copied().unwrap_or(0.0),
            has_ab: if reference.is_some() { 1 } else { 0 },
            ..Default::default()
        };

        if let Some(s) = snap {
            for c in 0..sid.num_sids.min(3) {
                fr.filter_regs[c].copy_from_slice(&s.chip_regs[c][21..25]);
            }
        }

        let mut mask = 0u16;
        for v in 0..n_ch.min(9) {
            let (vr, _, _) = voice_regs(snap, v);
            fr.voice_regs[v] = vr;
            if (vr[4] & 0x01) != 0 {
                mask |= 1u16 << v;
            }
            let f_s = t * sid_psy.hop_frames;
            let f_e = (f_s + sid_psy.hop_frames).min(n);
            if f_e > f_s {
                let pre_rms = (sid.sid_pre[v][f_s..f_e].iter().map(|&x| x * x).sum::<f32>()
                    / ((f_e - f_s) as f32))
                    .sqrt();
                let post_rms = (sid.sid_post_solo[v][f_s..f_e].iter().map(|&x| x * x).sum::<f32>()
                    / ((f_e - f_s) as f32))
                    .sqrt();
                fr.voice_pre_db[v] = 20.0 * pre_rms.max(1e-6).log10();
                fr.voice_post_db[v] = 20.0 * post_rms.max(1e-6).log10();
            }
            let vp = voice_psy[v].pitch.get(t).copied().unwrap_or_default();
            fr.voice_f0_hz[v] = vp.f0_hz;
            if vp.confidence > 0.6 && vp.f0_hz > 50.0 {
                let ref_note = if row_idx >= 0 && (row_idx as usize) < total_rows {
                    attrs
                        .get(v * total_rows + (row_idx as usize))
                        .map(|a| a.midi_note)
                        .unwrap_or(-1)
                } else {
                    -1
                };
                if ref_note >= 0 {
                    let ref_hz = 440.0 * 2.0_f32.powf((ref_note as f32 - 69.0) / 12.0);
                    fr.voice_detune_cents[v] = 1200.0 * (vp.f0_hz / ref_hz).log2();
                } else {
                    let mf = 69.0 + 12.0 * (vp.f0_hz / 440.0).log2();
                    fr.voice_detune_cents[v] = (mf - mf.round()) * 100.0;
                }
            }
        }
        fr.active_voice_mask = mask;

        if let Some(r) = reference {
            let c_ref = compute_chroma_75ms_at(
                &r.ref_master_mono,
                f_center,
                &mut Chroma75msScratch {
                    sr,
                    fft_n: chroma_fft_n,
                    r2c: c_r2c.as_ref(),
                    hann_75ms: &tukey_75,
                    in_buf: &mut c_in,
                    spec: &mut c_spec,
                },
            );
            let c_sid = compute_chroma_75ms_at(
                &sid.sid_master_mono,
                f_center,
                &mut Chroma75msScratch {
                    sr,
                    fft_n: chroma_fft_n,
                    r2c: c_r2c.as_ref(),
                    hann_75ms: &tukey_75,
                    in_buf: &mut c_in,
                    spec: &mut c_spec,
                },
            );
            fr.chroma_cos = chroma_cosine(&c_ref, &c_sid);

            // Compute frame SMR for requested voice / channel
            let tv = if target_voice >= 0 && (target_voice as usize) < n_ch {
                target_voice as usize
            } else {
                0
            };
            let mapped_ch = if target_channel >= 0 && (target_channel as usize) < 16 {
                Some(target_channel as usize)
            } else if row_idx >= 0 && (row_idx as usize) < total_rows {
                attrs
                    .get(tv * total_rows + (row_idx as usize))
                    .and_then(|a| if (0..16).contains(&a.midi_channel) { Some(a.midi_channel as usize) } else { None })
            } else {
                None
            };
            let eff_ch = mapped_ch
                .filter(|&c| ref_ch_psy.get(c).and_then(|o| o.as_ref()).is_some())
                .or_else(|| (0..16).find(|&c| ref_ch_psy.get(c).and_then(|o| o.as_ref()).is_some()))
                .unwrap_or(ch_eval.min(15));

            let mut ref_tgt = [0.0_f32; NUM_ERB_BANDS];
            let mut ref_msk = [0.0_f32; NUM_ERB_BANDS];
            if !ref_ch_psy.is_empty() {
                for (c, opt_cp) in ref_ch_psy.iter().enumerate() {
                    if let Some(cp) = opt_cp {
                        if let Some(row) = cp.specific_loudness.get(t) {
                            if c == eff_ch {
                                for b in 0..NUM_ERB_BANDS {
                                    ref_tgt[b] = row[b] * row[b];
                                }
                            } else {
                                for b in 0..NUM_ERB_BANDS {
                                    ref_msk[b] += row[b] * row[b];
                                }
                            }
                        }
                    }
                }
            } else if let Some(ref rp) = ref_psy {
                if let Some(row) = rp.specific_loudness.get(t) {
                    for b in 0..NUM_ERB_BANDS {
                        ref_tgt[b] = row[b] * row[b];
                    }
                }
            }
            let (smr_sf2, _, _) = compute_smr_db(&ref_tgt, &ref_msk, &band_bark, &band_centers);
            let mut sid_tgt = [0.0_f32; NUM_ERB_BANDS];
            let mut sid_msk = [0.0_f32; NUM_ERB_BANDS];
            let mut dom_v = -1_i8;
            let mut dom_e = 0.0_f32;
            for (v, vp) in voice_psy.iter().enumerate().take(n_ch) {
                if let Some(row) = vp.specific_loudness.get(t) {
                    let v_pow_sum: f32 = row.iter().map(|&x| x * x).sum();
                    if v == tv {
                        for b in 0..NUM_ERB_BANDS {
                            sid_tgt[b] = row[b] * row[b];
                        }
                    } else {
                        for b in 0..NUM_ERB_BANDS {
                            sid_msk[b] += row[b] * row[b];
                        }
                        if v_pow_sum > dom_e {
                            dom_e = v_pow_sum;
                            dom_v = v as i8;
                        }
                    }
                }
            }
            let (smr_sid, _, _) = compute_smr_db(&sid_tgt, &sid_msk, &band_bark, &band_centers);
            fr.smr_sf2_db = smr_sf2;
            fr.smr_sid_db = smr_sid;
            fr.dominant_masker_voice = dom_v;
        }

        frames.push(fr);
    }

    let top_erb32 = if let Some(ref rp) = ref_psy {
        resample_erb_matrix(&rp.specific_loudness, rp.hop_frames, s0, s1, num_cols)
    } else if let Some(ref pp) = sng_pre_psy {
        resample_erb_matrix(&pp.specific_loudness, pp.hop_frames, s0, s1, num_cols)
    } else {
        vec![0.0_f32; num_cols * NUM_ERB_BANDS]
    };
    let mid_erb32 = resample_erb_matrix(&sid_psy.specific_loudness, sid_psy.hop_frames, s0, s1, num_cols);
    let mid_lin96 = compute_linear_96_bins(&sid.sid_master_mono, sr, s0, s1, num_cols);

    // Build anti-aliased 24 kHz micro-WAV:
    //   AB mode: [<= 1.5s SF2 (-16 LUFS)] + [0.20s silence] + [<= 1.5s SID (-16 LUFS)] (~3.2s)
    //   SNG mode: [<= 2.0s SID]
    let probe_wav_24k = if let Some(r) = reference {
        let max_seg = ((1.5 * sr as f64).round() as usize).min(n);
        let (w0, w1) = if s1 - s0 > max_seg {
            let mid = (s0 + s1) / 2;
            (mid.saturating_sub(max_seg / 2), (mid + max_seg / 2).min(n))
        } else {
            (s0, s1.min(r.ref_master_mono.len()))
        };
        let mut ref_seg = r.ref_master_mono[w0..w1].to_vec();
        let mut sid_seg = sid.sid_master_mono[w0..w1].to_vec();
        normalize_bundle_to_lufs(r.raw_hygiene.integrated_lufs, -16.0, &mut [&mut ref_seg]);
        normalize_bundle_to_lufs(sid.raw_hygiene.integrated_lufs, -16.0, &mut [&mut sid_seg]);
        apply_edge_fade_5ms(&mut ref_seg, sr);
        apply_edge_fade_5ms(&mut sid_seg, sr);
        let ref_24 = resample_to_24k_anti_aliased(&ref_seg, sr);
        let sid_24 = resample_to_24k_anti_aliased(&sid_seg, sr);
        let gap_24 = vec![0.0_f32; (0.20 * PROBE_TARGET_SR as f64).round() as usize];
        let mut combined = Vec::with_capacity(ref_24.len() + gap_24.len() + sid_24.len());
        combined.extend_from_slice(&ref_24);
        combined.extend_from_slice(&gap_24);
        combined.extend_from_slice(&sid_24);
        combined
    } else {
        let max_seg = (sr as usize) * 2;
        let (w0, w1) = if s1 - s0 > max_seg {
            let mid = (s0 + s1) / 2;
            (mid.saturating_sub(max_seg / 2), (mid + max_seg / 2).min(n))
        } else {
            (s0, s1)
        };
        let mut sid_seg = sid.sid_master_mono[w0..w1].to_vec();
        apply_edge_fade_5ms(&mut sid_seg, sr);
        resample_to_24k_anti_aliased(&sid_seg, sr)
    };

    SliceProbeResult {
        frames,
        top_erb32,
        mid_erb32,
        mid_lin96,
        probe_wav_24k,
    }
}

pub type CalibrationStatTriplet = ([f32; 4], [f32; 4], [f32; 4]);

/// Renders a traced 25-byte `$D400..$D418` register stream (e.g. from `PsidRegisterTracer` on HVSC `.sid`
/// files) through `StatefulSidChip` @ `48 kHz` and returns P50/P95 distributions of
/// `Sharpness (acum)`, `Prominence (dB)`, and `Non-Arp Roughness (asper)` for HVSC calibration.
pub fn compute_reg_frames_calibration_stats(
    reg_frames: &[u8],
    num_frames: usize,
    frame_hz: f64,
    is_6581: bool,
) -> Result<CalibrationStatTriplet, String> {
    if num_frames == 0 || reg_frames.len() < num_frames * 25 {
        return Err("Invalid reg_frames buffer".to_string());
    }
    let sr = 48_000_u32;
    let hz = frame_hz.clamp(25.0, 240.0);
    let samples_per_frame = ((sr as f64) / hz).round().max(16.0) as usize;
    let mut sid = StatefulSidChip::new(is_6581, sr, true);
    sid.set_noise_lfsr_seed(0x5A7E_3C19);
    sid.preroll_silent_samples(sr as usize / 4);

    let mut mono = Vec::with_capacity(num_frames * samples_per_frame);
    for fi in 0..num_frames {
        let r = &reg_frames[fi * 25..(fi + 1) * 25];
        for v in 0..3 {
            let b = v * 7;
            let freq = u16::from_le_bytes([r[b], r[b + 1]]);
            let pw = u16::from_le_bytes([r[b + 2], r[b + 3]]);
            sid.write_hw_voice(
                v,
                crate::sid_model::SidVoiceRegs {
                    ctrl: r[b + 4],
                    freq,
                    pw,
                    ad: r[b + 5],
                    sr: r[b + 6],
                },
                1.0,
            );
        }
        sid.write_hw_filter_d418(r[23] & 0x07, r[21], r[22], (r[23] >> 4) & 0x0F, r[24]);
        for _ in 0..samples_per_frame {
            let (y, _, _, _) = sid.render_hw_sample_diagnostic();
            mono.push(y * 0.32);
        }
    }

    let psy = analyze_psycho(&mono, sr);
    let peak_rms = psy.frame_rms.iter().copied().fold(0.0_f32, f32::max);
    let mut sharp = Vec::new();
    let mut prom = Vec::new();
    let mut rough = Vec::new();
    for t in 0..psy.num_frames {
        if peak_rms > 1e-4 && psy.frame_rms[t] >= peak_rms * 0.08 {
            sharp.push(psy.sharpness_acum[t]);
            prom.push(psy.max_prominence_db[t]);
            if !psy.is_valid_arpeggio[t] {
                rough.push(psy.roughness_asper[t]);
            }
        }
    }
    let pcts = |v: &mut Vec<f32>| -> [f32; 4] {
        if v.is_empty() {
            return [0.0; 4];
        }
        v.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let at = |q: f32| v[((v.len() as f32 * q) as usize).min(v.len() - 1)];
        [at(0.50), at(0.90), at(0.95), at(0.98)]
    };
    Ok((pcts(&mut sharp), pcts(&mut prom), pcts(&mut rough)))
}

#[derive(Clone, Copy, Debug)]
pub struct SliceProbeWindow {
    pub start_sec: f32,
    pub end_sec: f32,
    pub num_cols: usize,
    pub target_voice: i8,
    pub target_channel: i8,
}

pub(crate) fn run_sng_or_ab_slice_probe(
    song: &TrackerSongSlices<'_>,
    cfg: &DiagCaptureConfig,
    attrs: &[NativeTickAttribution],
    sf2_path: &str,
    notes: &[MidiPreviewNote],
    ctrls: &[MidiPreviewCtrl],
    window: SliceProbeWindow,
) -> Result<SliceProbeResult, String> {
    if !sf2_path.trim().is_empty() && !notes.is_empty() {
        let bundle = capture_ab_bundle(song, cfg, sf2_path, notes, ctrls)?;
        Ok(build_sid_or_ab_slice_probe(
            &bundle.sid,
            bundle.reference.as_ref(),
            attrs,
            song.total_rows,
            window,
        ))
    } else {
        let sid = capture_sng_bundle(song, cfg)?;
        Ok(build_sid_or_ab_slice_probe(
            &sid,
            None,
            attrs,
            song.total_rows,
            window,
        ))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn kaiser127_fir_attenuates_15khz_over_70db_and_preserves_1khz_passband() {
        let sr = 48_000_usize;
        let len = sr; // 1.0 s

        let measure_rms = |freq_hz: f64| -> (f64, f64) {
            let src: Vec<f32> = (0..len)
                .map(|i| 0.5 * (std::f64::consts::TAU * freq_hz * (i as f64) / (sr as f64)).sin() as f32)
                .collect();
            let dst = downsample_48k_to_24k_kaiser127(&src);
            // Skip edge filter transients (first/last 200 samples)
            let in_s = &src[400..src.len() - 400];
            let out_s = &dst[200..dst.len() - 200];
            let in_rms = (in_s.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>() / in_s.len() as f64).sqrt();
            let out_rms = (out_s.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>() / out_s.len() as f64).sqrt();
            (in_rms, out_rms)
        };

        let (in_1k, out_1k) = measure_rms(1000.0);
        let gain_1k_db = 20.0 * (out_1k / in_1k).log10();
        assert!(
            gain_1k_db.abs() < 0.05,
            "1 kHz passband must stay within ±0.05 dB, got {gain_1k_db:.4} dB"
        );

        let (in_15k, out_15k) = measure_rms(15_000.0);
        let atten_15k_db = 20.0 * (out_15k.max(1e-12) / in_15k).log10();
        assert!(
            atten_15k_db < -70.0,
            "15 kHz stopband must be attenuated > 70 dB, got {atten_15k_db:.2} dB"
        );
    }

    #[test]
    fn slice_frame_layout_matches_spec() {
        assert_eq!(std::mem::size_of::<NativeTimeSliceFrame>(), 256);
        assert_eq!(std::mem::align_of::<NativeTimeSliceFrame>(), 4);
    }

    #[test]
    fn wav_slice_probe_clamps_buffer_edges_and_bounds_micro_wav() {
        let sr = 48_000_u32;
        let len = sr as usize; // 1.0 s
        let mono: Vec<f32> = (0..len)
            .map(|i| 0.4 * (std::f32::consts::TAU * 440.0 * (i as f32) / (sr as f32)).sin())
            .collect();

        // Request an out-of-bounds window [-0.2 .. 3.0] -> must clamp cleanly to [0 .. len]
        let res = build_wav_slice_probe(&mono, &mono, sr, -0.2, 3.0, 24);
        assert!(!res.frames.is_empty());
        assert_eq!(res.top_erb32.len(), 24 * NUM_ERB_BANDS);
        assert_eq!(res.mid_erb32.len(), 24 * NUM_ERB_BANDS);
        assert_eq!(res.mid_lin96.len(), 24 * 96);
        // 1.0 s @ 48k -> ~24_000 samples @ 24k
        assert!(res.probe_wav_24k.len() > 20_000 && res.probe_wav_24k.len() <= 24_500);
        // Verify pitch detection around 440 Hz on a mid-window frame
        let mid_f0 = res.frames[res.frames.len() / 2].voice_f0_hz[0];
        assert!((mid_f0 - 440.0).abs() < 15.0, "expected ~440 Hz, got {mid_f0}");

        // Verify > 2.0 s signal clamps micro-WAV to <= 2.0 s (<= 48_000 samples @ 24k)
        let long_sig = vec![0.25_f32; sr as usize * 3];
        let res_long = build_wav_slice_probe(&long_sig, &long_sig, sr, 0.0, 3.0, 8);
        assert!(res_long.probe_wav_24k.len() <= 48_500);
    }

    #[test]
    fn sid_and_ab_slice_probe_and_run_sng_probe_produce_aligned_outputs() {
        use crate::audio_player::{NativeTrackerPreviewInst, NativeTrackerPreviewRow};

        let total_rows = 4usize;
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let wt_l = [0x21_u8, 0xFF];
        let wt_r = [0x00_u8, 0x00];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x08,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x09,
            wt_ptr: 1,
            ..Default::default()
        }];
        let mut rows = vec![
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            };
            3 * total_rows
        ];
        rows[0] = NativeTrackerPreviewRow {
            note: 0x60 + 48,
            inst: 1,
            cmd: 0,
            data: 0,
        };
        let song = TrackerSongSlices {
            total_rows,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            wt_l: &wt_l,
            wt_r: &wt_r,
            ..Default::default()
        };
        let cfg = DiagCaptureConfig {
            sample_rate: 48_000,
            normalize_lufs: false,
            preroll_ms: 100,
            ..Default::default()
        };

        // 1. SNG slice probe runner
        let sng_res = run_sng_or_ab_slice_probe(
            &song,
            &cfg,
            &[],
            "",
            &[],
            &[],
            SliceProbeWindow {
                start_sec: 0.0,
                end_sec: 0.4,
                num_cols: 16,
                target_voice: 0,
                target_channel: -1,
            },
        )
        .expect("run_sng_or_ab_slice_probe should succeed");
        assert!(!sng_res.frames.is_empty());
        assert_eq!(sng_res.top_erb32.len(), 16 * NUM_ERB_BANDS);
        assert!(!sng_res.probe_wav_24k.is_empty());

        // 2. Direct A/B slice probe with synthetic DiagRefBundle
        let sid_bundle = capture_sng_bundle(&song, &cfg).expect("capture_sng_bundle");
        let n = sid_bundle.total_frames;
        let mut ref_ch: [Vec<f32>; 16] = std::array::from_fn(|_| Vec::new());
        ref_ch[0] = vec![0.2_f32; n];
        let ref_bundle = DiagRefBundle {
            sample_rate: sid_bundle.sample_rate,
            total_frames: n,
            active_channel_mask: 1,
            ref_ch,
            ref_master_l: vec![0.2_f32; n],
            ref_master_r: vec![0.2_f32; n],
            ref_master_mono: vec![0.2_f32; n],
            raw_hygiene: Default::default(),
            norm_gain: 1.0,
        };
        let ab_res = build_sid_or_ab_slice_probe(
            &sid_bundle,
            Some(&ref_bundle),
            &[],
            total_rows,
            SliceProbeWindow {
                start_sec: 0.05,
                end_sec: 0.40,
                num_cols: 12,
                target_voice: 0,
                target_channel: 0,
            },
        );
        assert!(!ab_res.frames.is_empty());
        assert_eq!(ab_res.mid_erb32.len(), 12 * NUM_ERB_BANDS);
        assert_eq!(ab_res.mid_lin96.len(), 12 * 96);
    }

    #[test]
    fn compute_reg_frames_calibration_stats_rejects_invalid_and_aggregates_valid_stream() {
        assert!(compute_reg_frames_calibration_stats(&[], 0, 50.0, false).is_err());
        assert!(compute_reg_frames_calibration_stats(&[0u8; 10], 1, 50.0, false).is_err());

        // 15 frames @ 50 Hz PAL (0.3 s) of sawtooth on Voice 0, C-4 (~261.6 Hz -> freq word ~0x1125)
        let num_frames = 15usize;
        let mut regs = vec![0u8; num_frames * 25];
        for fi in 0..num_frames {
            let base = fi * 25;
            regs[base] = 0x25; // freq lo
            regs[base + 1] = 0x11; // freq hi
            regs[base + 2] = 0x00;
            regs[base + 3] = 0x08; // pw
            regs[base + 4] = 0x21; // saw + gate
            regs[base + 5] = 0x08; // AD
            regs[base + 6] = 0xF0; // SR
            regs[base + 22] = 0xFF; // cutoff hi
            regs[base + 24] = 0x0F; // master vol 15
        }
        let (sharp, prom, rough) =
            compute_reg_frames_calibration_stats(&regs, num_frames, 50.0, false)
                .expect("valid reg stream");
        // Percentiles [P50, P90, P95, P98] must be monotonically non-decreasing and finite
        for arr in [&sharp, &prom, &rough] {
            assert!(arr.iter().all(|v| v.is_finite()));
            assert!(arr[0] <= arr[1] && arr[1] <= arr[2] && arr[2] <= arr[3]);
        }
        assert!(sharp[0] > 0.1, "sawtooth should have non-zero sharpness, got {:?}", sharp);
    }
}
