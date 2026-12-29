use crate::audio_player::MidiPreviewNote;
use crate::diagnostics::capture::{DiagRefBundle, DiagSidBundle};
use crate::diagnostics::detectors::{
    analyze_sng_diagnostics, find_tick_snapshot, min_dur_ms_for, voice_regs, HYSTERESIS_GAP_MS,
};
use crate::diagnostics::events::{
    merge_defect_events, FactorCode, FaultDomain, NativeAbMetrics, NativeDefectSpan, RawDefectHit,
    Severity, VITALITY_FLAG_BRIGHTNESS_COLLAPSED, VITALITY_FLAG_DUTY_THINNED,
    VITALITY_FLAG_TRANSIENT_CREST_CHOPPED, VITALITY_FLAG_TRANSIENT_CREST_LOST,
};
use crate::diagnostics::ffi::NativeTickAttribution;
use crate::diagnostics::masking::{compute_smr_db, masker_overlap_energy};
use crate::diagnostics::psycho::{
    analyze_psycho, build_erb_bands, terhardt_ear_gain_linear, PsychoGrid, ERB_F_MAX_HZ,
    ERB_F_MIN_HZ, NUM_ERB_BANDS,
};
use rayon::prelude::*;
use realfft::RealFftPlanner;
use std::f32::consts::TAU;

/// Computes raw 32-band ear-weighted ERB power per 10 ms hop for a mono buffer.
fn compute_erb_power_grid(mono: &[f32], sr: u32, hop_frames: usize) -> Vec<[f32; NUM_ERB_BANDS]> {
    let n = mono.len();
    if n == 0 {
        return Vec::new();
    }
    let num_hops = n.div_ceil(hop_frames);
    let (_centers, _barks, _dz, edges) = build_erb_bands();
    let fft_n = 1024usize;
    let sr_f = sr as f64;
    let bin_hz = sr_f / (fft_n as f64);
    let mut planner = RealFftPlanner::<f32>::new();
    let r2c = planner.plan_fft_forward(fft_n);
    let mut in_buf = vec![0.0_f32; fft_n];
    let mut spec = r2c.make_output_vec();
    let hann: Vec<f32> = (0..fft_n)
        .map(|i| 0.5 * (1.0 - (TAU * (i as f32) / ((fft_n - 1) as f32)).cos()))
        .collect();
    let ear: Vec<f32> = (0..spec.len())
        .map(|k| terhardt_ear_gain_linear((k as f64) * bin_hz))
        .collect();
    let band_map: Vec<Option<usize>> = (0..spec.len())
        .map(|k| {
            let f = (k as f64) * bin_hz;
            if !(ERB_F_MIN_HZ..=ERB_F_MAX_HZ).contains(&f) {
                return None;
            }
            let mut idx = 0usize;
            while idx + 1 < NUM_ERB_BANDS && (f as f32) > edges[idx + 1] {
                idx += 1;
            }
            Some(idx)
        })
        .collect();

    let norm = 1.0 / (fft_n as f32 * 0.25);
    let mut out = vec![[0.0_f32; NUM_ERB_BANDS]; num_hops];
    let half = fft_n / 2;
    for (t, dst) in out.iter_mut().enumerate() {
        let center = (t * hop_frames + hop_frames / 2).min(n.saturating_sub(1));
        for i in 0..fft_n {
            let idx = (center as isize) + (i as isize) - (half as isize);
            in_buf[i] = if idx >= 0 && (idx as usize) < n {
                mono[idx as usize] * hann[i]
            } else {
                0.0
            };
        }
        if r2c.process(&mut in_buf, &mut spec).is_ok() {
            for (k, c) in spec.iter().enumerate() {
                if let Some(b) = band_map[k] {
                    let m = c.norm() * norm * ear[k];
                    dst[b] += m * m;
                }
            }
        }
    }
    out
}

pub struct Chroma75msScratch<'a> {
    pub sr: u32,
    pub fft_n: usize,
    pub r2c: &'a dyn realfft::RealToComplex<f32>,
    pub hann_75ms: &'a [f32],
    pub in_buf: &'a mut [f32],
    pub spec: &'a mut [realfft::num_complex::Complex<f32>],
}

/// Computes 75 ms sliding-window 12-bin chroma vector at a given sample center.
pub fn compute_chroma_75ms_at(
    mono: &[f32],
    center: usize,
    scratch: &mut Chroma75msScratch<'_>,
) -> [f32; 12] {
    let Chroma75msScratch {
        sr,
        fft_n,
        r2c,
        hann_75ms,
        in_buf,
        spec,
    } = scratch;
    let sr = *sr;
    let fft_n = *fft_n;
    let win_len = hann_75ms.len();
    let half = win_len / 2;
    in_buf.fill(0.0);
    for i in 0..win_len {
        let idx = (center as isize) + (i as isize) - (half as isize);
        if idx >= 0 && (idx as usize) < mono.len() {
            in_buf[i] = mono[idx as usize] * hann_75ms[i];
        }
    }
    let mut chroma = [0.0_f32; 12];
    if r2c.process(in_buf, spec).is_err() {
        return chroma;
    }
    let bin_hz = (sr as f64) / (fft_n as f64);
    let min_k = ((65.0 / bin_hz).ceil() as usize).max(1);
    let max_k = ((4200.0 / bin_hz).floor() as usize).min(spec.len().saturating_sub(2));
    // Spectral-peak HPCP chroma with Hann window (zero leakage on steady chords).
    let mut prev_p = spec[min_k - 1].norm_sqr();
    let mut cur_p = spec[min_k].norm_sqr();
    for k in min_k..=max_k {
        let next_p = spec[k + 1].norm_sqr();
        if cur_p > prev_p && cur_p >= next_p && cur_p > 1e-8 {
            let denom = prev_p - 2.0 * cur_p + next_p;
            let delta = if denom.abs() > 1e-12 {
                (0.5 * (prev_p - next_p) / denom).clamp(-0.5, 0.5) as f64
            } else {
                0.0
            };
            let f = ((k as f64) + delta) * bin_hz;
            let midi = 69.0 + 12.0 * (f / 440.0).log2();
            let pc = (midi.round() as i32).rem_euclid(12) as usize;
            let harm_w = 1.0 / (1.0 + f / 1000.0).powi(2);
            chroma[pc] += cur_p * (harm_w as f32);
        }
        prev_p = cur_p;
        cur_p = next_p;
    }
    for v in &mut chroma {
        *v = v.sqrt();
    }
    chroma
}

/// Builds a 75 ms 12-bin chroma histogram from YIN `f0(t)` estimates on valid chip arpeggios,
/// completely eliminating the ±50 Hz AM-switching sidebands of 20 ms square-wave frequency jumps.
fn compute_arp_chroma_75ms(
    pitch: &[crate::diagnostics::psycho::PitchEstimate],
    center_hop: usize,
) -> [f32; 12] {
    let mut chroma = [0.0_f32; 12];
    let s = center_hop.saturating_sub(4);
    let e = (center_hop + 4).min(pitch.len());
    for p in &pitch[s..e] {
        if p.confidence > 0.55 && p.f0_hz >= 55.0 && p.f0_hz <= 4000.0 {
            let midi = 69.0 + 12.0 * (p.f0_hz as f64 / 440.0).log2();
            let pc = (midi.round() as i32).rem_euclid(12) as usize;
            chroma[pc] += 1.0;
        }
    }
    chroma
}

#[inline]
pub fn chroma_cosine(a: &[f32; 12], b: &[f32; 12]) -> f32 {
    let mut dot = 0.0_f64;
    let mut na = 0.0_f64;
    let mut nb = 0.0_f64;
    for i in 0..12 {
        let x = a[i] as f64;
        let y = b[i] as f64;
        dot += x * y;
        na += x * x;
        nb += y * y;
    }
    let denom = (na * nb).sqrt();
    if denom <= 1e-12 {
        0.0
    } else {
        (dot / denom).clamp(0.0, 1.0) as f32
    }
}

/// Computes spectral centroid in Hz and harmonic-to-noise ratio estimate for a signal slice.
fn compute_spectral_centroid_hz(mono: &[f32], sr: u32) -> f32 {
    let n = mono.len().min(2048);
    if n < 64 {
        return 0.0;
    }
    let fft_n = n.next_power_of_two();
    let mut planner = RealFftPlanner::<f32>::new();
    let r2c = planner.plan_fft_forward(fft_n);
    let mut buf = vec![0.0_f32; fft_n];
    for i in 0..n {
        let w = 0.5 * (1.0 - (TAU * (i as f32) / ((n - 1).max(1) as f32)).cos());
        buf[i] = mono[i] * w;
    }
    let mut spec = r2c.make_output_vec();
    if r2c.process(&mut buf, &mut spec).is_err() {
        return 0.0;
    }
    let bin_hz = (sr as f64) / (fft_n as f64);
    let mut num = 0.0_f64;
    let mut den = 0.0_f64;
    for (k, c) in spec.iter().enumerate().skip(1) {
        let f = (k as f64) * bin_hz;
        if f > 12_000.0 {
            break;
        }
        let m = c.norm() as f64;
        num += f * m;
        den += m;
    }
    if den <= 1e-12 { 0.0 } else { (num / den) as f32 }
}

/// Demultiplexes logical SID MIDI-channel stems (`0..16`) using `3 ms` raised-cosine crossfades
/// whenever a logical channel switches between physical SID voices.
fn demux_logical_sid_stems(
    sid: &DiagSidBundle,
    attrs: &[NativeTickAttribution],
    total_rows: usize,
) -> ([Vec<f32>; 16], Vec<i8>) {
    let sr = sid.sample_rate;
    let n_ch = sid.num_sids * 3;
    let n_frames = sid.total_frames;
    let xfade_len = ((0.003 * sr as f64).round() as usize).clamp(8, 256);

    let mut stems: [Vec<f32>; 16] = std::array::from_fn(|_| Vec::new());
    let mut has_ch = [false; 16];
    for a in attrs {
        if a.midi_channel >= 0 && (a.midi_channel as usize) < 16 {
            has_ch[a.midi_channel as usize] = true;
        }
    }
    for ch in 0..16 {
        if has_ch[ch] {
            stems[ch] = vec![0.0_f32; n_frames];
        }
    }

    // Track per-frame primary voice for each logical channel (needed for 3 ms cosine crossfade & reporting).
    let mut primary_voice_per_hop = vec![-1_i8; n_frames.div_ceil(((0.010 * sr as f64).round() as usize).max(16)) * 16];
    let hop_frames = ((0.010 * sr as f64).round() as usize).max(16);
    let num_hops = n_frames.div_ceil(hop_frames);
    let mut prev_voice_mask_for_ch = [0u16; 16];

    for snap in &sid.tick_snapshots {
        let r = snap.row_idx;
        if r >= total_rows || attrs.is_empty() {
            continue;
        }
        let f0 = snap.start_frame.min(n_frames);
        let f1 = snap.end_frame.min(n_frames);
        if f1 <= f0 {
            continue;
        }

        let mut active_v_for_ch = [-1_i8; 16];
        let mut active_mask_for_ch = [0u16; 16];
        for v in 0..n_ch {
            let Some(a) = attrs.get(v * total_rows + r) else {
                continue;
            };
            let mc = a.midi_channel;
            if mc < 0 || (mc as usize) >= 16 {
                continue;
            }
            let c_idx = mc as usize;
            if active_v_for_ch[c_idx] < 0 {
                active_v_for_ch[c_idx] = v as i8;
            }
            if v < 16 {
                active_mask_for_ch[c_idx] |= 1u16 << v;
            }
        }

        for v in 0..n_ch {
            let Some(a) = attrs.get(v * total_rows + r) else {
                continue;
            };
            let mc = a.midi_channel;
            if mc < 0 || (mc as usize) >= 16 {
                continue;
            }
            let c_idx = mc as usize;
            let dst = &mut stems[c_idx];
            if dst.is_empty() {
                continue;
            }
            let src = &sid.sid_post_solo[v];
            let prev_mask = prev_voice_mask_for_ch[c_idx];
            let cur_mask = active_mask_for_ch[c_idx];
            // Only apply the 3 ms cosine crossfade on clean single-voice handoffs;
            // polyphonic/layered concurrent voices on the same MIDI channel must sum directly.
            let is_clean_handoff = prev_mask.count_ones() == 1
                && cur_mask.count_ones() == 1
                && prev_mask != cur_mask;
            let prev_v = prev_mask.trailing_zeros() as usize;
            let xf = if is_clean_handoff && prev_v < n_ch {
                xfade_len.min(f1 - f0)
            } else {
                0
            };
            for i in 0..(f1 - f0) {
                let f = f0 + i;
                if i < xf {
                    let w = 0.5 - 0.5 * (std::f32::consts::PI * (i as f32) / (xf as f32)).cos();
                    let old_s = sid.sid_post_solo[prev_v][f];
                    dst[f] += src[f] * w + old_s * (1.0 - w);
                } else {
                    dst[f] += src[f];
                }
            }
        }

        let h0 = f0 / hop_frames;
        let h1 = (f1.saturating_sub(1) / hop_frames).min(num_hops.saturating_sub(1));
        for c_idx in 0..16 {
            if active_v_for_ch[c_idx] >= 0 {
                prev_voice_mask_for_ch[c_idx] = active_mask_for_ch[c_idx];
                for h in h0..=h1 {
                    primary_voice_per_hop[h * 16 + c_idx] = active_v_for_ch[c_idx];
                }
            }
        }
    }

    (stems, primary_voice_per_hop)
}

fn pearson_corr(a: &[f32], b: &[f32]) -> f32 {
    let n = a.len().min(b.len());
    if n < 2 {
        return 1.0;
    }
    let ma = a[..n].iter().sum::<f32>() as f64 / (n as f64);
    let mb = b[..n].iter().sum::<f32>() as f64 / (n as f64);
    let mut num = 0.0_f64;
    let mut da = 0.0_f64;
    let mut db = 0.0_f64;
    for i in 0..n {
        let xa = a[i] as f64 - ma;
        let xb = b[i] as f64 - mb;
        num += xa * xb;
        da += xa * xa;
        db += xb * xb;
    }
    if da <= 1e-12 && db <= 1e-12 {
        1.0
    } else if da <= 1e-12 || db <= 1e-12 {
        0.0
    } else {
        (num / (da * db).sqrt()).clamp(-1.0, 1.0) as f32
    }
}

struct AbSharedContext<'a> {
    sid: &'a DiagSidBundle,
    reference: &'a DiagRefBundle,
    attrs: &'a [NativeTickAttribution],
    total_rows: usize,
    midi_notes: &'a [MidiPreviewNote],
    sr: u32,
    n_ch: usize,
    n_frames: usize,
    hop_frames: usize,
    num_hops: usize,
    band_centers: &'a [f32; NUM_ERB_BANDS],
    band_bark: &'a [f32; NUM_ERB_BANDS],
    voice_erb: &'a [Vec<[f32; NUM_ERB_BANDS]>],
    ref_erb: &'a [Option<Vec<[f32; NUM_ERB_BANDS]>>],
    row_per_hop: &'a [i32],
    primary_voice_per_hop: &'a [i8],
    sid_logical: &'a [Vec<f32>; 16],
    notes_by_ch: &'a [Vec<(f64, f64, i32, i32)>; 16],
}

struct ChromaWorkspace<'a> {
    win75_len: usize,
    chroma_fft_n: usize,
    r2c: &'a dyn realfft::RealToComplex<f32>,
    tukey_75: &'a [f32],
    in_buf: Vec<f32>,
    spec: Vec<realfft::num_complex::Complex<f32>>,
}

/// Evaluates binaural simultaneous masking (`MaskedInMix` / `OverpoweringInMix`) for channel `ch`.
fn analyze_channel_masking(
    ctx: &AbSharedContext<'_>,
    ch: usize,
    r_grid: &[[f32; NUM_ERB_BANDS]],
    ref_psy: &PsychoGrid,
    ref_active_thresh: f32,
    ab_hits: &mut Vec<RawDefectHit>,
) {
    for t in 0..ctx.num_hops {
        let ref_pow = r_grid[t];
        let ref_tot: f32 = ref_pow.iter().sum();
        let ref_rms = ref_psy.frame_rms.get(t).copied().unwrap_or(0.0);
        if ref_tot < 1e-7 || ref_rms < ref_active_thresh {
            continue;
        }

        let row = ctx.row_per_hop[t];
        let f0 = (t * ctx.hop_frames) as u64;
        let f1 = ((t + 1) * ctx.hop_frames).min(ctx.n_frames) as u64;
        let target_v = ctx
            .primary_voice_per_hop
            .get(t * 16 + ch)
            .copied()
            .unwrap_or(-1);

        let mut ref_masker = [0.0_f32; NUM_ERB_BANDS];
        for (m, mg_opt) in ctx.ref_erb.iter().enumerate() {
            if m == ch {
                continue;
            }
            if let Some(ref mg) = mg_opt {
                for (dst, &val) in ref_masker.iter_mut().zip(&mg[t]) {
                    *dst += val;
                }
            }
        }
        let (smr_sf2, _, _) =
            compute_smr_db(&ref_pow, &ref_masker, ctx.band_bark, ctx.band_centers);

        // Pass 1: accumulate complete L/R ear target and masker spectra on SID side
        // so maskers with lower voice indices see the full target spectrum.
        let mut sid_tgt_l = [0.0_f32; NUM_ERB_BANDS];
        let mut sid_tgt_r = [0.0_f32; NUM_ERB_BANDS];
        let mut sid_msk_l = [0.0_f32; NUM_ERB_BANDS];
        let mut sid_msk_r = [0.0_f32; NUM_ERB_BANDS];
        let mut sid_tgt_present = false;
        let mut voice_chs = Vec::with_capacity(ctx.n_ch);
        for v in 0..ctx.n_ch {
            let chip = v / 3;
            let (gl, gr) = ctx.sid.chip_pan[chip.min(2)];
            let v_pow = ctx.voice_erb[v][t];
            let v_ch = if row >= 0 && (row as usize) < ctx.total_rows {
                ctx.attrs
                    .get(v * ctx.total_rows + (row as usize))
                    .map(|a| a.midi_channel)
                    .unwrap_or(-1)
            } else {
                -1
            };
            voice_chs.push(v_ch);
            if v_ch == ch as i8 {
                sid_tgt_present = true;
                for b in 0..NUM_ERB_BANDS {
                    sid_tgt_l[b] += v_pow[b] * gl * gl;
                    sid_tgt_r[b] += v_pow[b] * gr * gr;
                }
            } else {
                for b in 0..NUM_ERB_BANDS {
                    sid_msk_l[b] += v_pow[b] * gl * gl;
                    sid_msk_r[b] += v_pow[b] * gr * gr;
                }
            }
        }

        if !sid_tgt_present {
            continue;
        }

        // Pass 2: attribute dominant masker against the completed target spectrum.
        let mut dom_masker_v = -1_i8;
        let mut dom_masker_e = 0.0_f32;
        for v in 0..ctx.n_ch {
            if voice_chs[v] == ch as i8 {
                continue;
            }
            let chip = v / 3;
            let (gl, gr) = ctx.sid.chip_pan[chip.min(2)];
            let v_pow = ctx.voice_erb[v][t];
            let ov_l = masker_overlap_energy(&sid_tgt_l, &v_pow, ctx.band_bark) * gl * gl;
            let ov_r = masker_overlap_energy(&sid_tgt_r, &v_pow, ctx.band_bark) * gr * gr;
            let ov = ov_l + ov_r;
            if ov > dom_masker_e {
                dom_masker_e = ov;
                dom_masker_v = v as i8;
            }
        }

        let (smr_l, lo_l, hi_l) =
            compute_smr_db(&sid_tgt_l, &sid_msk_l, ctx.band_bark, ctx.band_centers);
        let (smr_r, lo_r, hi_r) =
            compute_smr_db(&sid_tgt_r, &sid_msk_r, ctx.band_bark, ctx.band_centers);
        let tgt_l_tot: f32 = sid_tgt_l.iter().sum();
        let tgt_r_tot: f32 = sid_tgt_r.iter().sum();
        let (smr_sid_eff, m_lo, m_hi) = if tgt_l_tot > 1e-10 && tgt_r_tot <= 1e-10 {
            (smr_l, lo_l, hi_l)
        } else if tgt_r_tot > 1e-10 && tgt_l_tot <= 1e-10 {
            (smr_r, lo_r, hi_r)
        } else if smr_l >= smr_r {
            (smr_l, lo_l, hi_l)
        } else {
            (smr_r, lo_r, hi_r)
        };
        let delta_smr = smr_sid_eff - smr_sf2;

        if smr_sf2 > 4.0 && smr_sid_eff < 0.0 && delta_smr < -6.0 && dom_masker_v >= 0 {
            let is_accomp_masker = if row >= 0 && (row as usize) < ctx.total_rows {
                ctx.attrs
                    .get((dom_masker_v as usize) * ctx.total_rows + (row as usize))
                    .map(|a| a.accompaniment_style_id > 0)
                    .unwrap_or(false)
            } else {
                false
            };
            let domain = if is_accomp_masker {
                FaultDomain::AccompanimentVoiceLeading
            } else {
                FaultDomain::SidFontPatchDesign
            };
            let snap = find_tick_snapshot(&ctx.sid.tick_snapshots, f0 as usize);
            let (vr, fr, r_idx) = voice_regs(snap, dom_masker_v as usize);
            ab_hits.push(RawDefectHit {
                factor_code: FactorCode::MaskedInMix,
                severity: if delta_smr < -10.0 {
                    Severity::High
                } else {
                    Severity::Med
                },
                fault_domain: domain,
                target_voice: target_v,
                antagonist_voice: dom_masker_v,
                chip_idx: (dom_masker_v / 3).max(0),
                start_frame: f0,
                end_frame: f1,
                row_idx: r_idx,
                value: delta_smr,
                threshold: -6.0,
                freq_lo_hz: m_lo,
                freq_hi_hz: m_hi,
                target_regs: vr,
                chip_filter_regs: fr,
            });
        } else if delta_smr > 8.0 && smr_sid_eff > 6.0 && ref_masker.iter().sum::<f32>() > 1e-7 {
            let snap = find_tick_snapshot(&ctx.sid.tick_snapshots, f0 as usize);
            let (vr, fr, r_idx) = if target_v >= 0 {
                voice_regs(snap, target_v as usize)
            } else {
                ([0; 7], [0; 4], row)
            };
            ab_hits.push(RawDefectHit {
                factor_code: FactorCode::OverpoweringInMix,
                severity: Severity::Med,
                fault_domain: FaultDomain::VoiceAllocatorPriority,
                target_voice: target_v,
                antagonist_voice: -1,
                chip_idx: if target_v >= 0 { target_v / 3 } else { -1 },
                start_frame: f0,
                end_frame: f1,
                row_idx: r_idx,
                value: delta_smr,
                threshold: 8.0,
                freq_lo_hz: 0.0,
                freq_hi_hz: 0.0,
                target_regs: vr,
                chip_filter_regs: fr,
            });
        }
    }
}

/// Evaluates pitched-channel chroma cosine, octave/semitone pitch error, sone envelope mismatch,
/// and timbre role inversion for a single non-drum channel `ch` when a logical SID stem exists.
fn analyze_pitched_channel_ab(
    ctx: &AbSharedContext<'_>,
    ch: usize,
    ref_psy: &PsychoGrid,
    s_psy: &PsychoGrid,
    ref_active_thresh: f32,
    chroma_ws: &mut ChromaWorkspace<'_>,
    ab_hits: &mut Vec<RawDefectHit>,
) -> (f64, usize) {
    let Some(ref r_grid) = ctx.ref_erb[ch] else {
        return (0.0, 0);
    };
    let ref_mono = &ctx.reference.ref_ch[ch][..ctx.n_frames];
    let sid_mono = &ctx.sid_logical[ch];
    let ref_max_s = ref_psy.total_loudness.iter().copied().fold(0.0_f32, f32::max).max(1e-4);
    let sid_max_s = s_psy.total_loudness.iter().copied().fold(0.0_f32, f32::max).max(1e-4);

    let mut chroma_cos_sum = 0.0_f64;
    let mut chroma_cos_cnt = 0usize;
    let mut env_mismatch_streak = 0usize;
    let mut ref_sustain_streak = 0usize;

    for t in 0..ctx.num_hops {
        let ref_tot: f32 = r_grid[t].iter().sum();
        let ref_rms = ref_psy.frame_rms.get(t).copied().unwrap_or(0.0);
        if ref_tot < 1e-7 || ref_rms < ref_active_thresh {
            env_mismatch_streak = 0;
            ref_sustain_streak = 0;
            continue;
        }

        let row = ctx.row_per_hop[t];
        let f0 = (t * ctx.hop_frames) as u64;
        let f1 = ((t + 1) * ctx.hop_frames).min(ctx.n_frames) as u64;
        let center = (t * ctx.hop_frames + ctx.hop_frames / 2).min(ctx.n_frames.saturating_sub(1));
        let target_v = ctx
            .primary_voice_per_hop
            .get(t * 16 + ch)
            .copied()
            .unwrap_or(-1);
        let s_rms = s_psy.frame_rms.get(t).copied().unwrap_or(0.0);

        let voice_ctx_regs = || {
            let snap = find_tick_snapshot(&ctx.sid.tick_snapshots, f0 as usize);
            if target_v >= 0 {
                voice_regs(snap, target_v as usize)
            } else {
                ([0; 7], [0; 4], row)
            }
        };

        // 75 ms Chroma cosine similarity (every 20 ms hop).
        if t % 2 == 0 && s_rms > 1e-3 {
            let c_ref = compute_chroma_75ms_at(
                ref_mono,
                center,
                &mut Chroma75msScratch {
                    sr: ctx.sr,
                    fft_n: chroma_ws.chroma_fft_n,
                    r2c: chroma_ws.r2c,
                    hann_75ms: chroma_ws.tukey_75,
                    in_buf: &mut chroma_ws.in_buf,
                    spec: &mut chroma_ws.spec,
                },
            );
            let is_arp = s_psy.is_valid_arpeggio.get(t).copied().unwrap_or(false);
            let c_sid = if is_arp {
                let arp_c = compute_arp_chroma_75ms(&s_psy.pitch, t);
                if arp_c.iter().sum::<f32>() > 0.0 {
                    arp_c
                } else {
                    compute_chroma_75ms_at(
                        &sid_mono[..ctx.n_frames],
                        center,
                        &mut Chroma75msScratch {
                            sr: ctx.sr,
                            fft_n: chroma_ws.chroma_fft_n,
                            r2c: chroma_ws.r2c,
                            hann_75ms: chroma_ws.tukey_75,
                            in_buf: &mut chroma_ws.in_buf,
                            spec: &mut chroma_ws.spec,
                        },
                    )
                }
            } else {
                compute_chroma_75ms_at(
                    &sid_mono[..ctx.n_frames],
                    center,
                    &mut Chroma75msScratch {
                        sr: ctx.sr,
                        fft_n: chroma_ws.chroma_fft_n,
                        r2c: chroma_ws.r2c,
                        hann_75ms: chroma_ws.tukey_75,
                        in_buf: &mut chroma_ws.in_buf,
                        spec: &mut chroma_ws.spec,
                    },
                )
            };
            let cos = chroma_cosine(&c_ref, &c_sid);
            chroma_cos_sum += cos as f64;
            chroma_cos_cnt += 1;

            if cos < 0.78 && !is_arp {
                let (vr, fr, r_idx) = voice_ctx_regs();
                ab_hits.push(RawDefectHit {
                    factor_code: FactorCode::OctaveOrArpError,
                    severity: Severity::High,
                    fault_domain: FaultDomain::SidFontPatchDesign,
                    target_voice: target_v,
                    antagonist_voice: -1,
                    chip_idx: if target_v >= 0 { target_v / 3 } else { -1 },
                    start_frame: f0,
                    end_frame: ((t + 2) * ctx.hop_frames).min(ctx.n_frames) as u64,
                    row_idx: r_idx,
                    value: cos,
                    threshold: 0.78,
                    freq_lo_hz: 0.0,
                    freq_hi_hz: 0.0,
                    target_regs: vr,
                    chip_filter_regs: fr,
                });
            }
        }

        // Octave/semitone pitch error (explicitly catches ±12 octave errors where chroma = 1.0!).
        let t_sec_ch = (center as f64) / (ctx.sr as f64);
        let rp = ref_psy.pitch.get(t).copied().unwrap_or_default();
        let sp = s_psy.pitch.get(t).copied().unwrap_or_default();
        let is_arp = s_psy.is_valid_arpeggio.get(t).copied().unwrap_or(false);
        if !is_arp && sp.confidence > 0.70 && sp.f0_hz > 50.0 {
            let mut active_cnt = 0usize;
            let mut min_note_delta_st = f32::INFINITY;
            let sp_midi = 69.0 + 12.0 * (sp.f0_hz / 440.0).log2();
            for &(s0, s1, pitch, _vel) in &ctx.notes_by_ch[ch] {
                if s0 > t_sec_ch {
                    break;
                }
                if t_sec_ch <= s1 {
                    active_cnt += 1;
                    let d = (sp_midi - pitch as f32).abs();
                    if d < min_note_delta_st {
                        min_note_delta_st = d;
                    }
                }
            }
            let pitch_err_st = if active_cnt <= 1 {
                if rp.confidence > 0.70 && rp.f0_hz > 50.0 {
                    Some(12.0 * (sp.f0_hz / rp.f0_hz).log2())
                } else {
                    None
                }
            } else if min_note_delta_st.is_finite() {
                Some(min_note_delta_st)
            } else {
                None
            };
            if let Some(delta_st) = pitch_err_st {
                if delta_st.abs() >= 0.8 {
                    let (vr, fr, r_idx) = voice_ctx_regs();
                    ab_hits.push(RawDefectHit {
                        factor_code: FactorCode::OctaveOrArpError,
                        severity: if delta_st.abs() >= 10.0 {
                            Severity::High
                        } else {
                            Severity::Med
                        },
                        fault_domain: FaultDomain::SidFontPatchDesign,
                        target_voice: target_v,
                        antagonist_voice: -1,
                        chip_idx: if target_v >= 0 { target_v / 3 } else { -1 },
                        start_frame: f0,
                        end_frame: f1,
                        row_idx: r_idx,
                        value: delta_st,
                        threshold: 0.8,
                        freq_lo_hz: if active_cnt <= 1 {
                            rp.f0_hz.min(sp.f0_hz)
                        } else {
                            sp.f0_hz
                        },
                        freq_hi_hz: if active_cnt <= 1 {
                            rp.f0_hz.max(sp.f0_hz)
                        } else {
                            sp.f0_hz
                        },
                        target_regs: vr,
                        chip_filter_regs: fr,
                    });
                }
            }
        }

        // Normalized sone envelope mismatch (premature decay / over-choked sustaining notes).
        let rn = ref_psy.total_loudness.get(t).copied().unwrap_or(0.0) / ref_max_s;
        let sn = s_psy.total_loudness.get(t).copied().unwrap_or(0.0) / sid_max_s;
        if rn > 0.35 {
            ref_sustain_streak += 1;
        } else {
            ref_sustain_streak = 0;
        }
        let is_med_drop = rn > 0.35 && (rn - sn) > 0.50;
        let is_severe_drop = rn > 0.35 && sn < rn * 0.25;
        if is_med_drop || is_severe_drop {
            env_mismatch_streak += 1;
            let severe_choke =
                is_severe_drop && env_mismatch_streak >= 10 && ref_sustain_streak >= 12;
            let med_mismatch = is_med_drop && env_mismatch_streak >= 22;
            if severe_choke || med_mismatch {
                let streak_start_f0 =
                    f0.saturating_sub(((env_mismatch_streak - 1) * ctx.hop_frames) as u64);
                let (vr, fr, r_idx) = voice_ctx_regs();
                ab_hits.push(RawDefectHit {
                    factor_code: FactorCode::EnvelopeMismatch,
                    severity: if severe_choke {
                        Severity::High
                    } else {
                        Severity::Med
                    },
                    fault_domain: FaultDomain::SidFontPatchDesign,
                    target_voice: target_v,
                    antagonist_voice: -1,
                    chip_idx: if target_v >= 0 { target_v / 3 } else { -1 },
                    start_frame: streak_start_f0,
                    end_frame: f1,
                    row_idx: r_idx,
                    value: rn - sn,
                    threshold: 0.50,
                    freq_lo_hz: 0.0,
                    freq_hi_hz: 0.0,
                    target_regs: vr,
                    chip_filter_regs: fr,
                });
            }
        } else {
            env_mismatch_streak = 0;
        }

        // Timbre role inversion (gross centroid/f0 ratio mismatch on tonal sustain).
        if rp.confidence > 0.72 && sp.confidence > 0.72 && s_rms > 1e-3 && t % 4 == 0 {
            let s0 = (t * ctx.hop_frames).min(ctx.n_frames);
            let s1 = (s0 + 2048).min(ctx.n_frames);
            if s1 - s0 >= 512 {
                let rc =
                    compute_spectral_centroid_hz(&ref_mono[s0..s1], ctx.sr) / rp.f0_hz.max(40.0);
                let sc =
                    compute_spectral_centroid_hz(&sid_mono[s0..s1], ctx.sr) / sp.f0_hz.max(40.0);
                if rc < 2.2 && sc > 6.5 {
                    let (vr, fr, r_idx) = voice_ctx_regs();
                    ab_hits.push(RawDefectHit {
                        factor_code: FactorCode::TimbreClash,
                        severity: Severity::Med,
                        fault_domain: FaultDomain::SidFontPatchDesign,
                        target_voice: target_v,
                        antagonist_voice: -1,
                        chip_idx: if target_v >= 0 { target_v / 3 } else { -1 },
                        start_frame: f0,
                        end_frame: ((t + 4) * ctx.hop_frames).min(ctx.n_frames) as u64,
                        row_idx: r_idx,
                        value: sc,
                        threshold: 6.5,
                        freq_lo_hz: rp.f0_hz,
                        freq_hi_hz: sc * sp.f0_hz,
                        target_regs: vr,
                        chip_filter_regs: fr,
                    });
                }
            }
        }
    }

    (chroma_cos_sum, chroma_cos_cnt)
}

/// Evaluates salience-weighted MIDI note recall vs. `HARDWARE_POLYPHONY_CEILING` every 20 ms hop.
fn analyze_salience_recall(
    ctx: &AbSharedContext<'_>,
    chroma_ws: &mut ChromaWorkspace<'_>,
    ab_hits: &mut Vec<RawDefectHit>,
) -> (f64, f64, u32, u32) {
    let mut ceiling_frames = 0u32;
    let mut eval_frames = 0u32;
    let mut salience_total = 0.0_f64;
    let mut salience_recalled = 0.0_f64;
    let max_voices = ctx.n_ch;
    let hann_75: Vec<f32> = (0..chroma_ws.win75_len)
        .map(|i| {
            let phase = (i as f32) / ((chroma_ws.win75_len - 1).max(1) as f32);
            0.5 * (1.0 - (2.0 * std::f32::consts::PI * phase).cos())
        })
        .collect();

    let spec_has_fundamental_peak =
        |spec: &[realfft::num_complex::Complex<f32>], f0_hz: f32, max_bin_pow: f32| -> bool {
            if f0_hz < 55.0 || f0_hz > 4200.0 || max_bin_pow <= 1e-8 {
                return false;
            }
            let bin_hz = (ctx.sr as f32) / (chroma_ws.chroma_fft_n as f32);
            let thr = max_bin_pow * 0.01;
            let lo_hz = f0_hz * 2.0_f32.powf(-0.45 / 12.0);
            let hi_hz = f0_hz * 2.0_f32.powf(0.45 / 12.0);
            let lo_k = ((lo_hz / bin_hz).floor() as usize).max(1);
            let hi_k = ((hi_hz / bin_hz).ceil() as usize).min(spec.len().saturating_sub(2));
            for k in lo_k..=hi_k {
                let p = spec[k].norm_sqr();
                if p >= thr && p > spec[k - 1].norm_sqr() && p >= spec[k + 1].norm_sqr() {
                    return true;
                }
            }
            false
        };

    for t in (0..ctx.num_hops).step_by(2) {
        let t_sec = ((t * ctx.hop_frames + ctx.hop_frames / 2) as f64) / (ctx.sr as f64);
        let active_notes: Vec<(i32, i32, f32)> = ctx
            .midi_notes
            .iter()
            .filter(|n| {
                n.channel != 9
                    && n.vel > 5
                    && t_sec >= n.start_sec as f64
                    && t_sec <= (n.start_sec + n.dur_sec) as f64
            })
            .map(|n| (n.pitch, n.channel, (n.vel as f32 / 127.0).max(0.1)))
            .collect();
        if active_notes.is_empty() {
            continue;
        }
        eval_frames += 1;

        let min_p = active_notes.iter().map(|n| n.0).min().unwrap_or(60);
        let max_p = active_notes.iter().map(|n| n.0).max().unwrap_or(60);
        let mut by_pitch: std::collections::BTreeMap<i32, (i32, f32)> =
            std::collections::BTreeMap::new();
        for &(p, ch, v) in &active_notes {
            let role_w = if p == max_p {
                1.60
            } else if p == min_p {
                1.45
            } else {
                1.00
            };
            let sal = role_w * v;
            by_pitch
                .entry(p)
                .and_modify(|e| {
                    if sal > e.1 {
                        *e = (ch, sal);
                    }
                })
                .or_insert((ch, sal));
        }
        let mut scored: Vec<(i32, i32, f32)> =
            by_pitch.into_iter().map(|(p, (ch, sal))| (p, ch, sal)).collect();
        scored.sort_by(|a, b| b.2.partial_cmp(&a.2).unwrap_or(std::cmp::Ordering::Equal));

        let center = (t * ctx.hop_frames + ctx.hop_frames / 2).min(ctx.n_frames.saturating_sub(1));
        let sid_chroma = compute_chroma_75ms_at(
            &ctx.sid.sid_master_mono[..ctx.n_frames],
            center,
            &mut Chroma75msScratch {
                sr: ctx.sr,
                fft_n: chroma_ws.chroma_fft_n,
                r2c: chroma_ws.r2c,
                hann_75ms: chroma_ws.tukey_75,
                in_buf: &mut chroma_ws.in_buf,
                spec: &mut chroma_ws.spec,
            },
        );
        let max_c = sid_chroma.iter().copied().fold(0.0_f32, f32::max);
        let chroma_audible = max_c > 0.05;
        let _ = compute_chroma_75ms_at(
            &ctx.sid.sid_master_mono[..ctx.n_frames],
            center,
            &mut Chroma75msScratch {
                sr: ctx.sr,
                fft_n: chroma_ws.chroma_fft_n,
                r2c: chroma_ws.r2c,
                hann_75ms: &hann_75,
                in_buf: &mut chroma_ws.in_buf,
                spec: &mut chroma_ws.spec,
            },
        );
        let bin_hz = (ctx.sr as f32) / (chroma_ws.chroma_fft_n as f32);
        let min_spec_k = ((65.0 / bin_hz).ceil() as usize).max(1);
        let max_spec_k =
            ((4200.0 / bin_hz).floor() as usize).min(chroma_ws.spec.len().saturating_sub(1));
        let max_bin_pow = if max_spec_k >= min_spec_k {
            chroma_ws.spec[min_spec_k..=max_spec_k]
                .iter()
                .fold(0.0_f32, |m, c| m.max(c.norm_sqr()))
        } else {
            0.0
        };

        let row = ctx.row_per_hop[t];
        let mut active_sid_voices = 0usize;
        let mut attr_pitches_cur = Vec::with_capacity(ctx.n_ch);
        let mut attr_pitches_near = Vec::with_capacity(ctx.n_ch * 4);
        let mut has_inline_arp = false;
        if row >= 0 && (row as usize) < ctx.total_rows {
            let t_lo = t.saturating_sub(10);
            let t_hi = (t + 10).min(ctx.num_hops.saturating_sub(1));
            let mut near_rows: Vec<usize> = Vec::with_capacity(8);
            for tn in t_lo..=t_hi {
                let rn = ctx.row_per_hop[tn];
                if rn >= 0 && (rn as usize) < ctx.total_rows {
                    let rnu = rn as usize;
                    if !near_rows.contains(&rnu) {
                        near_rows.push(rnu);
                    }
                }
            }
            for v in 0..ctx.n_ch {
                if let Some(a) = ctx.attrs.get(v * ctx.total_rows + (row as usize)) {
                    if a.midi_note >= 0 {
                        active_sid_voices += 1;
                        attr_pitches_cur.push(a.midi_note as i32);
                        if (a.flags & crate::diagnostics::ffi::DIAG_ATTR_FLAG_INLINE_ARP) != 0 {
                            has_inline_arp = true;
                        }
                    }
                }
                for &rn in &near_rows {
                    if let Some(an) = ctx.attrs.get(v * ctx.total_rows + rn) {
                        if an.midi_note >= 0 && !attr_pitches_near.contains(&(an.midi_note as i32)) {
                            attr_pitches_near.push(an.midi_note as i32);
                        }
                    }
                }
            }
        }
        if scored.len() > max_voices {
            ceiling_frames += 1;
        }

        for (rank, &(pitch, _ch, sal)) in scored.iter().enumerate() {
            let pc = (pitch.rem_euclid(12)) as usize;
            let f0_hz = 440.0 * 2.0_f32.powf((pitch as f32 - 69.0) / 12.0);
            let exact_present = attr_pitches_near.contains(&pitch)
                || (has_inline_arp
                    && spec_has_fundamental_peak(&chroma_ws.spec, f0_hz, max_bin_pow));
            let sub_c2_present = pitch < 36
                && (attr_pitches_near.contains(&(pitch + 12))
                    || (has_inline_arp
                        && spec_has_fundamental_peak(&chroma_ws.spec, f0_hz * 2.0, max_bin_pow)));
            let chroma_present = chroma_audible && sid_chroma[pc] >= max_c * 0.08;
            let present = exact_present
                || sub_c2_present
                || ((attr_pitches_cur.is_empty() || has_inline_arp) && chroma_present);
            if rank < max_voices {
                salience_total += sal as f64;
                if present {
                    salience_recalled += sal as f64;
                } else {
                    let polyphony_saturated =
                        active_sid_voices >= max_voices && scored.len() > max_voices;
                    if !polyphony_saturated {
                        let f0 = (t * ctx.hop_frames) as u64;
                        let f1 = ((t + 2) * ctx.hop_frames).min(ctx.n_frames) as u64;
                        ab_hits.push(RawDefectHit {
                            factor_code: FactorCode::SalienceNoteDrop,
                            severity: Severity::High,
                            fault_domain: FaultDomain::VoiceAllocatorPriority,
                            target_voice: -1,
                            antagonist_voice: -1,
                            chip_idx: -1,
                            start_frame: f0,
                            end_frame: f1,
                            row_idx: row,
                            value: sal,
                            threshold: 0.5,
                            freq_lo_hz: f0_hz,
                            freq_hi_hz: f0_hz,
                            target_regs: [0; 7],
                            chip_filter_regs: [0; 4],
                        });
                    }
                }
            }
        }
    }

    (salience_total, salience_recalled, ceiling_frames, eval_frames)
}

/// Scans multi-SID stereo mixes for > 6 dB L+R phase cancellation.
fn analyze_stereo_phase_cancel(ctx: &AbSharedContext<'_>, ab_hits: &mut Vec<RawDefectHit>) {
    if ctx.sid.num_sids < 2 || ctx.sid.stereo_mode == 0 {
        return;
    }
    let mut l_win = vec![0.0_f32; ctx.hop_frames * 2];
    let mut r_win = vec![0.0_f32; ctx.hop_frames * 2];
    for t in 0..ctx.num_hops {
        let f0 = t * ctx.hop_frames;
        let f1 = (f0 + ctx.hop_frames * 2).min(ctx.n_frames);
        if f1 <= f0 + 32 {
            continue;
        }
        let len = f1 - f0;
        l_win[..len].copy_from_slice(&ctx.sid.sid_master_l[f0..f1]);
        r_win[..len].copy_from_slice(&ctx.sid.sid_master_r[f0..f1]);
        let mut e_l = 0.0_f64;
        let mut e_r = 0.0_f64;
        let mut e_m = 0.0_f64;
        for i in 0..len {
            let l = l_win[i] as f64;
            let r = r_win[i] as f64;
            let m = 0.5 * (l + r);
            e_l += l * l;
            e_r += r * r;
            e_m += m * m;
        }
        let avg_lr = 0.25 * (e_l + e_r);
        if avg_lr > 1e-5 {
            let drop_db = (10.0 * ((e_m / avg_lr).max(1e-6)).log10()) as f32;
            if drop_db < -6.0 {
                ab_hits.push(RawDefectHit {
                    factor_code: FactorCode::StereoPhaseCancel,
                    severity: Severity::High,
                    fault_domain: FaultDomain::VoiceAllocatorPriority,
                    target_voice: -1,
                    antagonist_voice: -1,
                    chip_idx: -1,
                    start_frame: f0 as u64,
                    end_frame: f1 as u64,
                    row_idx: ctx.row_per_hop[t],
                    value: drop_db,
                    threshold: -6.0,
                    freq_lo_hz: 120.0,
                    freq_hi_hz: 4000.0,
                    target_regs: [0; 7],
                    chip_filter_regs: [0; 4],
                });
            }
        }
    }
}

/// Computes anti-reward-hacking `VitalityGuardrails` metrics and flags.
fn compute_vitality_guardrails(
    ctx: &AbSharedContext<'_>,
    chroma_cos_sum: f64,
    chroma_cos_cnt: usize,
    salience_total: f64,
    salience_recalled: f64,
    ceiling_frames: u32,
    eval_frames: u32,
) -> NativeAbMetrics {
    let max_voices = ctx.n_ch;
    let sid_master_psy = analyze_psycho(&ctx.sid.sid_master_mono[..ctx.n_frames], ctx.sr);
    let ref_master_psy = analyze_psycho(&ctx.reference.ref_master_mono[..ctx.n_frames], ctx.sr);
    let high_band_start = ctx.band_centers.iter().position(|&f| f >= 1500.0).unwrap_or(18);

    let compute_high_share = |psy: &PsychoGrid| -> f32 {
        let mut hi = 0.0_f64;
        let mut tot = 0.0_f64;
        for t in 0..psy.num_frames {
            if psy.total_loudness[t] < 0.2 {
                continue;
            }
            for (b, &sl) in psy.specific_loudness[t].iter().enumerate() {
                let v = sl as f64;
                tot += v;
                if b >= high_band_start {
                    hi += v;
                }
            }
        }
        if tot <= 1e-6 { 0.0 } else { (hi / tot) as f32 }
    };
    let sid_high_share = compute_high_share(&sid_master_psy);
    let ref_high_share = compute_high_share(&ref_master_psy);
    let brightness_retention = if ref_high_share > 0.01 {
        (sid_high_share / ref_high_share).clamp(0.0, 2.0)
    } else {
        1.0
    };

    const DUTY_ERB_FLOOR: f32 = 1e-6;
    let mut sid_active_hops = 0usize;
    let mut seen_sid_pitches = Vec::with_capacity(ctx.n_ch);
    for t in 0..ctx.num_hops {
        let row = ctx.row_per_hop[t];
        seen_sid_pitches.clear();
        let mut cnt = 0usize;
        for v in 0..ctx.n_ch {
            let p_sum: f32 = ctx.voice_erb[v][t].iter().sum();
            if p_sum <= DUTY_ERB_FLOOR {
                continue;
            }
            if row >= 0 && (row as usize) < ctx.total_rows {
                if let Some(a) = ctx.attrs.get(v * ctx.total_rows + (row as usize)) {
                    if a.midi_note >= 0 {
                        let p = a.midi_note as i32;
                        if seen_sid_pitches.contains(&p) {
                            continue;
                        }
                        seen_sid_pitches.push(p);
                    }
                }
            }
            cnt += 1;
        }
        sid_active_hops += cnt.min(max_voices);
    }
    let sid_active_voice_sec = (sid_active_hops as f32) * 0.010;

    let mut ref_active_hops = 0usize;
    let mut seen_ref_pitches: Vec<i32> = Vec::with_capacity(16);
    let mut active_notes_tmp: Vec<(i32, f32)> = Vec::with_capacity(16);
    for t in 0..ctx.num_hops {
        let mut cnt = 0usize;
        if ctx.midi_notes.is_empty() {
            for g in ctx.ref_erb.iter().flatten() {
                if g[t].iter().sum::<f32>() > DUTY_ERB_FLOOR {
                    cnt += 1;
                }
            }
        } else {
            let t_sec = ((t * ctx.hop_frames + ctx.hop_frames / 2) as f64) / (ctx.sr as f64);
            seen_ref_pitches.clear();
            for ch in 0..16 {
                if cnt >= max_voices {
                    break;
                }
                let Some(ref g) = ctx.ref_erb[ch] else {
                    continue;
                };
                let ch_erb_sum: f32 = g[t].iter().sum();
                if ch_erb_sum <= DUTY_ERB_FLOOR {
                    continue;
                }
                active_notes_tmp.clear();
                let mut sum_vel_sq = 0.0_f32;
                for &(s0, s1, pitch, vel) in &ctx.notes_by_ch[ch] {
                    if s0 > t_sec {
                        break;
                    }
                    if t_sec <= s1 {
                        let v_sq = (vel as f32) * (vel as f32);
                        sum_vel_sq += v_sq;
                        if let Some(entry) =
                            active_notes_tmp.iter_mut().find(|(p, _)| *p == pitch)
                        {
                            entry.1 += v_sq;
                        } else {
                            active_notes_tmp.push((pitch, v_sq));
                        }
                    }
                }
                if active_notes_tmp.is_empty() || ch == 9 {
                    cnt += 1;
                    continue;
                }
                for &(pitch, v_sq) in &active_notes_tmp {
                    let note_erb = ch_erb_sum * (v_sq / sum_vel_sq.max(1.0));
                    if note_erb <= DUTY_ERB_FLOOR {
                        continue;
                    }
                    if !seen_ref_pitches.contains(&pitch) {
                        seen_ref_pitches.push(pitch);
                        cnt += 1;
                        if cnt >= max_voices {
                            break;
                        }
                    }
                }
            }
        }
        ref_active_hops += cnt.min(max_voices);
    }
    let ref_active_voice_sec = (ref_active_hops as f32) * 0.010;
    let voiced_duty_cycle = if ref_active_voice_sec > 0.05 {
        (sid_active_voice_sec / ref_active_voice_sec).clamp(0.0, 2.0)
    } else {
        1.0
    };

    let compute_crest = |psy: &PsychoGrid| -> f32 {
        let mut active: Vec<f32> = psy
            .total_loudness
            .iter()
            .copied()
            .filter(|&v| v > 0.15)
            .collect();
        if active.len() < 4 {
            return 1.0;
        }
        active.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let p50 = active[active.len() / 2].max(1e-3);
        let p95 = active[((active.len() as f32 * 0.95) as usize).min(active.len() - 1)];
        (p95 / p50).clamp(1.0, 10.0)
    };
    let sid_transient_crest = compute_crest(&sid_master_psy);
    let ref_transient_crest = compute_crest(&ref_master_psy);
    let transient_crest_ratio = (sid_transient_crest / ref_transient_crest.max(1.0)).clamp(0.0, 2.0);

    let bin_1s = 100usize;
    let mut sid_macro = Vec::new();
    let mut ref_macro = Vec::new();
    for s in (0..sid_master_psy.num_frames.min(ref_master_psy.num_frames)).step_by(bin_1s) {
        let e = (s + bin_1s)
            .min(sid_master_psy.num_frames)
            .min(ref_master_psy.num_frames);
        if e > s {
            sid_macro.push(
                sid_master_psy.total_loudness[s..e].iter().sum::<f32>() / ((e - s) as f32),
            );
            ref_macro.push(
                ref_master_psy.total_loudness[s..e].iter().sum::<f32>() / ((e - s) as f32),
            );
        }
    }
    let macro_dynamics_corr = pearson_corr(&ref_macro, &sid_macro);

    let mut vitality_flags = 0u32;
    if brightness_retention < 0.78 {
        vitality_flags |= VITALITY_FLAG_BRIGHTNESS_COLLAPSED;
    }
    if voiced_duty_cycle < 0.90 {
        vitality_flags |= VITALITY_FLAG_DUTY_THINNED;
    }
    if transient_crest_ratio < 0.85 {
        vitality_flags |= VITALITY_FLAG_TRANSIENT_CREST_LOST;
    } else if transient_crest_ratio > (1.0 / 0.85) {
        vitality_flags |= VITALITY_FLAG_TRANSIENT_CREST_CHOPPED;
    }

    NativeAbMetrics {
        brightness_retention,
        sid_high_erb_share: sid_high_share,
        voiced_duty_cycle,
        sid_active_voice_sec,
        transient_crest_ratio,
        sid_transient_crest,
        windowed_chroma_cosine_mean: if chroma_cos_cnt > 0 {
            (chroma_cos_sum / (chroma_cos_cnt as f64)) as f32
        } else {
            1.0
        },
        salience_note_recall: if salience_total > 1e-6 {
            (salience_recalled / salience_total).clamp(0.0, 1.0) as f32
        } else {
            1.0
        },
        macro_dynamics_corr,
        ceiling_constrained_frames: ceiling_frames,
        total_evaluated_frames: eval_frames,
        vitality_flags,
        ref_high_erb_share: ref_high_share,
        ref_active_voice_sec,
        ref_transient_crest,
        _pad0: 0,
    }
}

/// Runs full Etappe-3 A/B comparison: logical stem demux, stereo-aware simultaneous masking
/// (`max(SMR_L, SMR_R)`), 75 ms chroma / octave checks, envelope & timbre mismatch, salience note
/// recall vs. `HARDWARE_POLYPHONY_CEILING`, stereo phase cancellation, `VitalityGuardrails`,
/// plus all intrinsic `.sng` detectors.
pub fn analyze_ab_diagnostics(
    sid: &DiagSidBundle,
    reference: &DiagRefBundle,
    attrs: &[NativeTickAttribution],
    total_rows: usize,
    midi_notes: &[MidiPreviewNote],
) -> (NativeAbMetrics, Vec<NativeDefectSpan>) {
    let sr = sid.sample_rate;
    let n_ch = sid.num_sids * 3;
    let n_frames = sid.total_frames.min(reference.total_frames);
    let hop_frames = ((0.010 * sr as f64).round() as usize).max(16);
    let num_hops = n_frames.div_ceil(hop_frames);
    let (band_centers, band_bark, _dz, _edges) = build_erb_bands();

    let mut all_spans = analyze_sng_diagnostics(sid, attrs, total_rows);
    let mut ab_hits: Vec<RawDefectHit> = Vec::new();

    if n_frames == 0 || num_hops == 0 {
        return (NativeAbMetrics::default(), all_spans);
    }

    // 1. Demultiplex logical SID stems (3 ms raised-cosine crossfade).
    let (sid_logical, primary_voice_per_hop) = demux_logical_sid_stems(sid, attrs, total_rows);

    // 2. Per-voice SID ERB power grid & per-channel SF2 ERB power grid (parallelized via rayon).
    let voice_erb: Vec<Vec<[f32; NUM_ERB_BANDS]>> = (0..n_ch)
        .into_par_iter()
        .map(|v| compute_erb_power_grid(&sid.sid_post_solo[v][..n_frames], sr, hop_frames))
        .collect();
    let ref_erb: Vec<Option<Vec<[f32; NUM_ERB_BANDS]>>> = (0..16)
        .into_par_iter()
        .map(|ch| {
            if !reference.ref_ch[ch].is_empty() {
                Some(compute_erb_power_grid(&reference.ref_ch[ch][..n_frames], sr, hop_frames))
            } else {
                None
            }
        })
        .collect();

    let mut row_per_hop = vec![-1_i32; num_hops];
    for (t, dst) in row_per_hop.iter_mut().enumerate() {
        if let Some(s) = find_tick_snapshot(&sid.tick_snapshots, t * hop_frames) {
            *dst = s.row_idx as i32;
        }
    }

    let win75_len = ((0.075 * sr as f64).round() as usize).clamp(512, 4096);
    let chroma_fft_n = win75_len.next_power_of_two().max(4096);
    let mut c_planner = RealFftPlanner::<f32>::new();
    let c_r2c = c_planner.plan_fft_forward(chroma_fft_n);
    let tukey_75: Vec<f32> = (0..win75_len)
        .map(|i| {
            let n_m1 = (win75_len - 1).max(1) as f32;
            let x = (i as f32) / n_m1;
            let alpha = 0.25_f32;
            if x < alpha * 0.5 {
                0.5 * (1.0 + (std::f32::consts::PI * (2.0 * x / alpha - 1.0)).cos())
            } else if x > 1.0 - alpha * 0.5 {
                0.5 * (1.0 + (std::f32::consts::PI * (2.0 * x / alpha - 2.0 / alpha + 1.0)).cos())
            } else {
                1.0
            }
        })
        .collect();
    let mut chroma_ws = ChromaWorkspace {
        win75_len,
        chroma_fft_n,
        r2c: c_r2c.as_ref(),
        tukey_75: &tukey_75,
        in_buf: vec![0.0_f32; chroma_fft_n],
        spec: c_r2c.make_output_vec(),
    };

    let mut notes_by_ch: [Vec<(f64, f64, i32, i32)>; 16] = std::array::from_fn(|_| Vec::new());
    for n in midi_notes {
        if n.vel <= 5 {
            continue;
        }
        let ch = n.channel.clamp(0, 15) as usize;
        let s0 = n.start_sec as f64;
        let s1 = s0 + n.dur_sec as f64;
        notes_by_ch[ch].push((s0, s1, n.pitch, n.vel));
    }
    for bucket in &mut notes_by_ch {
        bucket.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));
    }

    let ctx = AbSharedContext {
        sid,
        reference,
        attrs,
        total_rows,
        midi_notes,
        sr,
        n_ch,
        n_frames,
        hop_frames,
        num_hops,
        band_centers: &band_centers,
        band_bark: &band_bark,
        voice_erb: &voice_erb,
        ref_erb: &ref_erb,
        row_per_hop: &row_per_hop,
        primary_voice_per_hop: &primary_voice_per_hop,
        sid_logical: &sid_logical,
        notes_by_ch: &notes_by_ch,
    };

    // 3. Stereo-aware Simultaneous Masking + Channel-wise pitched comparisons.
    let mut ch_psy: Vec<Option<(PsychoGrid, Option<PsychoGrid>)>> = (0..16)
        .into_par_iter()
        .map(|ch| {
            ref_erb[ch].as_ref()?;
            let ref_psy = analyze_psycho(&reference.ref_ch[ch][..n_frames], sr);
            let sid_psy = if !sid_logical[ch].is_empty() {
                Some(analyze_psycho(&sid_logical[ch][..n_frames], sr))
            } else {
                None
            };
            Some((ref_psy, sid_psy))
        })
        .collect();

    let mut chroma_cos_sum = 0.0_f64;
    let mut chroma_cos_cnt = 0usize;
    for ch in 0..16 {
        let Some(ref r_grid) = ref_erb[ch] else {
            continue;
        };
        let Some((ref_psy, sid_psy)) = ch_psy[ch].take() else {
            continue;
        };
        let ref_peak_rms = ref_psy.frame_rms.iter().copied().fold(0.0_f32, f32::max);
        let ref_active_thresh = (ref_peak_rms * 0.08).max(1e-4);

        analyze_channel_masking(&ctx, ch, r_grid, &ref_psy, ref_active_thresh, &mut ab_hits);
        if ch != 9 {
            if let Some(s_psy) = sid_psy.as_ref() {
                let (c_sum, c_cnt) = analyze_pitched_channel_ab(
                    &ctx,
                    ch,
                    &ref_psy,
                    s_psy,
                    ref_active_thresh,
                    &mut chroma_ws,
                    &mut ab_hits,
                );
                chroma_cos_sum += c_sum;
                chroma_cos_cnt += c_cnt;
            }
        }
    }

    // 4. Salience-weighted Note Recall vs. `HARDWARE_POLYPHONY_CEILING`.
    let (salience_total, salience_recalled, ceiling_frames, eval_frames) =
        analyze_salience_recall(&ctx, &mut chroma_ws, &mut ab_hits);

    // 5. Stereo Phase Cancellation (Multi-SID stereo only).
    analyze_stereo_phase_cancel(&ctx, &mut ab_hits);

    // 6. Anti-Reward-Hacking `VitalityGuardrails`.
    let metrics = compute_vitality_guardrails(
        &ctx,
        chroma_cos_sum,
        chroma_cos_cnt,
        salience_total,
        salience_recalled,
        ceiling_frames,
        eval_frames,
    );

    let ab_spans = merge_defect_events(ab_hits, sr, HYSTERESIS_GAP_MS, min_dur_ms_for);
    all_spans.extend(ab_spans);
    all_spans.sort_by_key(|s| (std::cmp::Reverse(s.severity), s.start_frame, s.factor_code));
    (metrics, all_spans)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::diagnostics::capture::DiagTickSnapshot;
    use crate::diagnostics::lufs::SignalHygiene;

    struct SynthAbAttrs<'a> {
        ch: &'a [i8],
        midi_note: &'a [i8],
        accomp: &'a [u8],
    }

    fn make_synth_ab_fixture(
        sid_voices: Vec<Vec<f32>>,
        chip_pan: [(f32, f32); 3],
        stereo_mode: u8,
        ref_ch0: Vec<f32>,
        ref_ch1: Vec<f32>,
        attr: SynthAbAttrs<'_>,
    ) -> (DiagSidBundle, DiagRefBundle, Vec<NativeTickAttribution>, usize) {
        let attr_ch_per_voice = attr.ch;
        let attr_midi_note_per_voice = attr.midi_note;
        let attr_accomp_per_voice = attr.accomp;
        let sr = 48_000_u32;
        let n_frames = ref_ch0.len();
        let n_ch = sid_voices.len();
        let n_sids = n_ch.div_ceil(3);
        let total_rows = 16usize;
        let frames_per_row = n_frames / total_rows;

        let mut sid_master_l = vec![0.0_f32; n_frames];
        let mut sid_master_r = vec![0.0_f32; n_frames];
        let mut sid_master_mono = vec![0.0_f32; n_frames];
        for (v, buf) in sid_voices.iter().enumerate() {
            let (gl, gr) = chip_pan[(v / 3).min(2)];
            for f in 0..n_frames {
                sid_master_l[f] += buf[f] * gl;
                sid_master_r[f] += buf[f] * gr;
                sid_master_mono[f] += buf[f];
            }
        }
        let mut snaps = Vec::new();
        for r in 0..total_rows {
            snaps.push(DiagTickSnapshot {
                start_frame: r * frames_per_row,
                end_frame: ((r + 1) * frames_per_row).min(n_frames),
                row_idx: r,
                tick_in_row: 0,
                chip_regs: [[0; 25]; 3],
            });
        }
        let mut attrs = Vec::with_capacity(n_ch * total_rows);
        for v in 0..n_ch {
            for r in 0..total_rows {
                attrs.push(NativeTickAttribution {
                    row_index: r as i32,
                    bar: 1,
                    beat_x100: 100,
                    pattern_index: 0,
                    midi_channel: attr_ch_per_voice[v],
                    midi_note: attr_midi_note_per_voice[v],
                    preset_id: (v + 1) as u16,
                    tier_cell_id: 0,
                    flags: 0,
                    combo_drum_ticks: 0,
                    accompaniment_style_id: attr_accomp_per_voice[v],
                });
            }
        }
        let sid = DiagSidBundle {
            sample_rate: sr,
            num_sids: n_sids,
            total_frames: n_frames,
            stereo_mode,
            chip_is_6581: [false; 3],
            chip_scale: crate::audio_player::compute_chip_scale(n_sids, stereo_mode),
            loop_seam_frame: None,
            loop_seam_max_step: 0.0,
            chip_pan,
            sid_master_l,
            sid_master_r,
            sid_master_mono,
            chip_out: vec![vec![0.0; n_frames]; n_sids],
            quiescent_out: vec![vec![0.0; n_frames]; n_sids],
            imd_residual: vec![vec![0.0; n_frames]; n_sids],
            sid_pre: sid_voices.clone(),
            sid_post_solo: sid_voices,
            tick_snapshots: snaps,
            raw_hygiene: SignalHygiene::default(),
            norm_gain: 1.0,
            chip_max_imd_residual: [0.0; 3],
            chip_rms_imd_residual: [0.0; 3],
            chip_max_quiescent_pop: [0.0; 3],
            voice_pre_rms: [0.0; 9],
            voice_post_rms: [0.0; 9],
        };

        let mut ref_ch: [Vec<f32>; 16] = std::array::from_fn(|_| Vec::new());
        let mut ref_master_mono = vec![0.0_f32; n_frames];
        for f in 0..n_frames {
            ref_master_mono[f] = ref_ch0[f] + ref_ch1[f];
        }
        ref_ch[0] = ref_ch0;
        let mut active_mask = 1u16;
        if !ref_ch1.iter().all(|&x| x == 0.0) {
            ref_ch[1] = ref_ch1;
            active_mask |= 2;
        }
        let reference = DiagRefBundle {
            sample_rate: sr,
            total_frames: n_frames,
            active_channel_mask: active_mask,
            ref_ch,
            ref_master_l: ref_master_mono.clone(),
            ref_master_r: ref_master_mono.clone(),
            ref_master_mono,
            raw_hygiene: SignalHygiene::default(),
            norm_gain: 1.0,
        };
        (sid, reference, attrs, total_rows)
    }

    fn gen_sine(len: usize, sr: u32, freq: f64, amp: f32) -> Vec<f32> {
        (0..len)
            .map(|i| amp * (std::f64::consts::TAU * freq * (i as f64) / (sr as f64)).sin() as f32)
            .collect()
    }

    fn gen_saw(len: usize, sr: u32, freq: f64, amp: f32) -> Vec<f32> {
        let mut p = 0.0_f64;
        (0..len)
            .map(|_| {
                p += freq / (sr as f64);
                p -= p.floor();
                amp * ((2.0 * p - 1.0) as f32)
            })
            .collect()
    }

    #[test]
    fn solo_clean_but_masked_in_mix_and_stereo_unmasking_multi_sid() {
        let sr = 48_000_u32;
        let len = sr as usize * 2;
        // Soft melody at 1046.5 Hz (C6) masked by loud unfiltered C3 sawtooth drone (8th harmonic covers 1046.5 Hz)
        let melody = gen_sine(len, sr, 1046.5, 0.035);
        let drone = gen_saw(len, sr, 130.8, 0.65);
        let ref_melody = gen_sine(len, sr, 1046.5, 0.35);
        let ref_bass_quiet = gen_sine(len, sr, 130.8, 0.05);

        // 1. Mono 1-SID: Voice 0 (melody) is masked by Voice 2 (accomp drone) -> MUST fire MASKED_IN_MIX!
        let (sid_mono, ref_mono, attrs_mono, rows) = make_synth_ab_fixture(
            vec![melody.clone(), vec![0.0; len], drone.clone()],
            [(1.0, 1.0); 3],
            0,
            ref_melody.clone(),
            ref_bass_quiet.clone(),
            SynthAbAttrs { ch: &[0, -1, -1], midi_note: &[84, -1, 48], accomp: &[0, 0, 1] },
        );
        let notes = [MidiPreviewNote {
            start_sec: 0.0,
            dur_sec: 2.0,
            channel: 0,
            pitch: 84,
            vel: 100,
            prog: 73,
        }];
        let (_m1, spans_mono) = analyze_ab_diagnostics(&sid_mono, &ref_mono, &attrs_mono, rows, &notes);
        let masked: Vec<_> = spans_mono
            .iter()
            .filter(|s| s.factor_code == FactorCode::MaskedInMix as u16)
            .collect();
        assert!(
            !masked.is_empty(),
            "Expected MASKED_IN_MIX on mono 1-SID melody under loud saw drone, got: {spans_mono:?}"
        );
        assert_eq!(masked[0].target_voice, 0);
        assert_eq!(masked[0].antagonist_voice, 2);
        assert_eq!(masked[0].fault_domain, FaultDomain::AccompanimentVoiceLeading as u8);

        // 2. Stereo 2-SID (VICE L/R): melody on SID 0 (Left), drone on SID 1 (Right) -> binaural unmasking!
        let (sid_st, ref_st, attrs_st, rows_st) = make_synth_ab_fixture(
            vec![melody, vec![0.0; len], vec![0.0; len], drone, vec![0.0; len], vec![0.0; len]],
            [(1.0, 0.0), (0.0, 1.0), (1.0, 1.0)],
            1,
            ref_melody,
            ref_bass_quiet,
            SynthAbAttrs { ch: &[0, -1, -1, -1, -1, -1], midi_note: &[84, -1, -1, 48, -1, -1], accomp: &[0, 0, 0, 1, 0, 0] },
        );
        let (_m2, spans_st) = analyze_ab_diagnostics(&sid_st, &ref_st, &attrs_st, rows_st, &notes);
        assert!(
            !spans_st.iter().any(|s| s.factor_code == FactorCode::MaskedInMix as u16),
            "Stereo L/R separated multi-SID must NOT false-alarm MASKED_IN_MIX, got: {spans_st:?}"
        );
    }

    #[test]
    fn octave_mismatch_and_50hz_arp_chord_match() {
        let sr = 48_000_u32;
        let len = sr as usize * 2;

        // 1. 50 Hz C-major arpeggio vs simultaneous C-major triad -> high chroma cosine, 0 OCTAVE_OR_ARP_ERROR!
        let freqs = [261.6256_f64, 329.6276_f64, 391.9954_f64];
        let step = sr as usize / 50;
        let mut p = 0.0_f64;
        let arp: Vec<f32> = (0..len)
            .map(|i| {
                let f = freqs[(i / step) % 3];
                p += f / (sr as f64);
                p -= p.floor();
                if p < 0.5 { 0.3 } else { -0.3 }
            })
            .collect();
        let triad: Vec<f32> = (0..len)
            .map(|i| {
                let t = i as f64 / sr as f64;
                0.2 * ((std::f64::consts::TAU * freqs[0] * t).sin()
                    + (std::f64::consts::TAU * freqs[1] * t).sin()
                    + (std::f64::consts::TAU * freqs[2] * t).sin()) as f32
            })
            .collect();

        let (sid_arp, ref_tri, attrs_arp, rows) = make_synth_ab_fixture(
            vec![arp, vec![0.0; len], vec![0.0; len]],
            [(1.0, 1.0); 3],
            0,
            triad,
            vec![0.0; len],
            SynthAbAttrs { ch: &[0, -1, -1], midi_note: &[60, -1, -1], accomp: &[0, 0, 0] },
        );
        let (m_arp, s_arp) = analyze_ab_diagnostics(&sid_arp, &ref_tri, &attrs_arp, rows, &[]);
        assert!(
            m_arp.windowed_chroma_cosine_mean > 0.85,
            "Expected 50 Hz arp vs triad chroma cosine > 0.85, got {}",
            m_arp.windowed_chroma_cosine_mean
        );
        assert!(
            !s_arp.iter().any(|s| s.factor_code == FactorCode::OctaveOrArpError as u16),
            "50 Hz C-major arpeggio must NOT fire OCTAVE_OR_ARP_ERROR, got: {s_arp:?}"
        );

        // 2. +12 semitone octave shift -> MUST fire OCTAVE_OR_ARP_ERROR!
        let ref_c4 = gen_sine(len, sr, 261.6256, 0.35);
        let sid_c5 = gen_sine(len, sr, 523.2511, 0.35);
        let (sid_oct, ref_oct, attrs_oct, rows_o) = make_synth_ab_fixture(
            vec![sid_c5, vec![0.0; len], vec![0.0; len]],
            [(1.0, 1.0); 3],
            0,
            ref_c4,
            vec![0.0; len],
            SynthAbAttrs { ch: &[0, -1, -1], midi_note: &[72, -1, -1], accomp: &[0, 0, 0] },
        );
        let (_m_oct, s_oct) = analyze_ab_diagnostics(&sid_oct, &ref_oct, &attrs_oct, rows_o, &[]);
        assert!(
            s_oct.iter().any(|s| s.factor_code == FactorCode::OctaveOrArpError as u16),
            "+12 semitone octave error must fire OCTAVE_OR_ARP_ERROR, got: {s_oct:?}"
        );
    }

    #[test]
    fn salience_note_drop_vs_hardware_polyphony_ceiling() {
        let sr = 48_000_u32;
        let len = sr as usize;

        // 1. 4-voice chord on 1-SID where top-3 salient voices (C5, G4, C3) ARE playing -> 0 actionable drops, ceiling counted!
        let v0 = gen_sine(len, sr, 523.25, 0.25); // C5 (72)
        let v1 = gen_sine(len, sr, 392.00, 0.25); // G4 (67)
        let v2 = gen_sine(len, sr, 130.81, 0.25); // C3 (48)
        let ref_ch = v0.iter().zip(v1.iter()).map(|(a, b)| a + b).collect::<Vec<_>>();
        let notes_4v = [
            MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 72, vel: 110, prog: 0 },
            MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 67, vel: 95, prog: 0 },
            MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 64, vel: 85, prog: 0 }, // inner note dropped by 3V cap
            MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 48, vel: 105, prog: 0 },
        ];
        let (sid_ceil, ref_ceil, attrs_ceil, rows_c) = make_synth_ab_fixture(
            vec![v0, v1, v2],
            [(1.0, 1.0); 3],
            0,
            ref_ch.clone(),
            vec![0.0; len],
            SynthAbAttrs { ch: &[0, 0, 0], midi_note: &[72, 67, 48], accomp: &[0, 0, 0] },
        );
        let (m_ceil, s_ceil) = analyze_ab_diagnostics(&sid_ceil, &ref_ceil, &attrs_ceil, rows_c, &notes_4v);
        assert!(m_ceil.ceiling_constrained_frames > 0);
        assert!(
            !s_ceil.iter().any(|s| s.factor_code == FactorCode::SalienceNoteDrop as u16),
            "Full 3V chord retaining top-salience voices must NOT emit actionable SALIENCE_NOTE_DROP, got: {s_ceil:?}"
        );

        // 2. High-salience top melody dropped while 2 voices are idle -> MUST fire SALIENCE_NOTE_DROP!
        let quiet_acc = gen_sine(len, sr, 261.63, 0.15);
        let (sid_drop, ref_drop, attrs_drop, rows_d) = make_synth_ab_fixture(
            vec![quiet_acc, vec![0.0; len], vec![0.0; len]],
            [(1.0, 1.0); 3],
            0,
            ref_ch,
            vec![0.0; len],
            SynthAbAttrs { ch: &[0, -1, -1], midi_note: &[60, -1, -1], accomp: &[0, 0, 0] },
        );
        let notes_drop = [
            MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 84, vel: 120, prog: 73 }, // top melody dropped!
            MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 60, vel: 80, prog: 0 },
        ];
        let (_m_drop, s_drop) = analyze_ab_diagnostics(&sid_drop, &ref_drop, &attrs_drop, rows_d, &notes_drop);
        assert!(
            s_drop.iter().any(|s| s.factor_code == FactorCode::SalienceNoteDrop as u16
                && s.fault_domain == FaultDomain::VoiceAllocatorPriority as u8),
            "Dropped top melody with idle SID voices must fire actionable SALIENCE_NOTE_DROP, got: {s_drop:?}"
        );
    }

    #[test]
    fn poisoned_overpowering_in_mix_envelope_mismatch_timbre_clash_and_stereo_phase_cancel() {
        let sr = 48_000_u32;
        let len = sr as usize; // 1.0 s

        // 1. OverpoweringInMix: in Ref, ch0 (1046.5 Hz) is soft (0.04) under loud ch1 (130.8 Hz saw, 0.55)
        // -> negative ref SMR. In SID, ch0 is loud (0.55) while ch1 is quiet (0.04) -> huge positive delta_smr!
        let ref_ch0 = gen_sine(len, sr, 1046.5, 0.04);
        let ref_ch1 = gen_saw(len, sr, 130.8, 0.55);
        let sid_v0_loud = gen_sine(len, sr, 1046.5, 0.55);
        let sid_v1_quiet = gen_saw(len, sr, 130.8, 0.04);
        let (sid_op, ref_op, attrs_op, rows_op) = make_synth_ab_fixture(
            vec![sid_v0_loud, sid_v1_quiet, vec![0.0; len]],
            [(1.0, 1.0); 3],
            0,
            ref_ch0,
            ref_ch1,
            SynthAbAttrs { ch: &[0, 1, -1], midi_note: &[84, 48, -1], accomp: &[0, 1, 0] },
        );
        let notes_op = [
            MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 84, vel: 100, prog: 73 },
            MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 1, pitch: 48, vel: 100, prog: 33 },
        ];
        let (_m_op, s_op) = analyze_ab_diagnostics(&sid_op, &ref_op, &attrs_op, rows_op, &notes_op);
        assert!(
            s_op.iter().any(|s| s.factor_code == FactorCode::OverpoweringInMix as u16),
            "SID voice far louder than masked ref must fire OVERPOWERING_IN_MIX, got: {s_op:?}"
        );

        // 2. EnvelopeMismatch: Ref sustains 440 Hz across full 1.0 s, SID chokes to 0.01 after 0.15 s.
        let ref_sus = gen_sine(len, sr, 440.0, 0.40);
        let mut sid_choked = gen_sine(len, sr, 440.0, 0.40);
        let choke_at = (sr as usize * 15) / 100;
        for s in &mut sid_choked[choke_at..] {
            *s *= 0.02;
        }
        let (sid_env, ref_env, attrs_env, rows_env) = make_synth_ab_fixture(
            vec![sid_choked, vec![0.0; len], vec![0.0; len]],
            [(1.0, 1.0); 3],
            0,
            ref_sus.clone(),
            vec![0.0; len],
            SynthAbAttrs { ch: &[0, -1, -1], midi_note: &[69, -1, -1], accomp: &[0, 0, 0] },
        );
        let notes_env = [MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 69, vel: 100, prog: 0 }];
        let (_m_env, s_env) = analyze_ab_diagnostics(&sid_env, &ref_env, &attrs_env, rows_env, &notes_env);
        assert!(
            s_env.iter().any(|s| s.factor_code == FactorCode::EnvelopeMismatch as u16),
            "Premature SID sustain choke vs sustained ref must fire ENVELOPE_MISMATCH, got: {s_env:?}"
        );

        // Negative control for EnvelopeMismatch & TimbreClash & StereoPhaseCancel: identical sine
        let (sid_ok, ref_ok, attrs_ok, rows_ok) = make_synth_ab_fixture(
            vec![ref_sus.clone(), vec![0.0; len], vec![0.0; len]],
            [(1.0, 1.0); 3],
            0,
            ref_sus,
            vec![0.0; len],
            SynthAbAttrs { ch: &[0, -1, -1], midi_note: &[69, -1, -1], accomp: &[0, 0, 0] },
        );
        let (_m_ok, s_ok) = analyze_ab_diagnostics(&sid_ok, &ref_ok, &attrs_ok, rows_ok, &notes_env);
        for code in [
            FactorCode::OverpoweringInMix,
            FactorCode::EnvelopeMismatch,
            FactorCode::TimbreClash,
            FactorCode::StereoPhaseCancel,
        ] {
            assert!(
                !s_ok.iter().any(|s| s.factor_code == code as u16),
                "Clean matching A/B fixture must not fire {code:?}, got: {s_ok:?}"
            );
        }

        // 3. TimbreClash: Ref is warm 130.8 Hz sine (centroid/f0 ~ 1.0 < 2.2),
        // SID is 130.8 Hz fundamental + strong high harmonics (centroid/f0 > 6.5).
        let ref_warm = gen_sine(len, sr, 130.81, 0.35);
        let sid_harsh_hf: Vec<f32> = (0..len)
            .map(|i| {
                let t = i as f64 / sr as f64;
                let base = 0.25 * (std::f64::consts::TAU * 130.81 * t).sin();
                let h10 = 0.22 * (std::f64::consts::TAU * 1308.1 * t).sin();
                let h14 = 0.22 * (std::f64::consts::TAU * 1831.3 * t).sin();
                let h18 = 0.22 * (std::f64::consts::TAU * 2354.6 * t).sin();
                (base + h10 + h14 + h18) as f32
            })
            .collect();
        let (sid_tc, ref_tc, attrs_tc, rows_tc) = make_synth_ab_fixture(
            vec![sid_harsh_hf, vec![0.0; len], vec![0.0; len]],
            [(1.0, 1.0); 3],
            0,
            ref_warm,
            vec![0.0; len],
            SynthAbAttrs { ch: &[0, -1, -1], midi_note: &[48, -1, -1], accomp: &[0, 0, 0] },
        );
        let notes_tc = [MidiPreviewNote { start_sec: 0.0, dur_sec: 1.0, channel: 0, pitch: 48, vel: 100, prog: 0 }];
        let (_m_tc, s_tc) = analyze_ab_diagnostics(&sid_tc, &ref_tc, &attrs_tc, rows_tc, &notes_tc);
        assert!(
            s_tc.iter().any(|s| s.factor_code == FactorCode::TimbreClash as u16),
            "Bright HF-heavy SID vs warm sine ref must fire TIMBRE_CLASH, got: {s_tc:?}"
        );

        // 4. StereoPhaseCancel: 2-SID stereo mix with inverted L/R phase yields > 6 dB mono sum cancellation.
        let tone = gen_sine(len, sr, 440.0, 0.35);
        let tone_inv: Vec<f32> = tone.iter().map(|&x| -x).collect();
        let (sid_ph, ref_ph, attrs_ph, rows_ph) = make_synth_ab_fixture(
            vec![
                tone.clone(),
                vec![0.0; len],
                vec![0.0; len],
                tone_inv,
                vec![0.0; len],
                vec![0.0; len],
            ],
            [(1.0, 0.0), (0.0, 1.0), (0.5, 0.5)],
            1,
            tone,
            vec![0.0; len],
            SynthAbAttrs { ch: &[0, -1, -1, 0, -1, -1], midi_note: &[69, -1, -1, 69, -1, -1], accomp: &[0, 0, 0, 0, 0, 0] },
        );
        let (_m_ph, s_ph) = analyze_ab_diagnostics(&sid_ph, &ref_ph, &attrs_ph, rows_ph, &notes_env);
        assert!(
            s_ph.iter().any(|s| s.factor_code == FactorCode::StereoPhaseCancel as u16),
            "2-SID inverted L/R stereo channels must fire STEREO_PHASE_CANCEL, got: {s_ph:?}"
        );
    }
}
