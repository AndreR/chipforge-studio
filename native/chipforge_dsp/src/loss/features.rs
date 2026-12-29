use super::*;

pub fn compute_audio_features(
    wav: &[f32],
    sr: u32,
    midi_pitch: i32,
    gate_sec: Option<f64>,
    env_peak: f32,
) -> AudioFeatures {
    compute_audio_features_with_peak(
        wav,
        sr,
        midi_pitch,
        gate_sec,
        env_peak,
        None,
        RESID_PATCH_FLAG_IS_REF,
    )
}

pub fn compute_audio_features_with_flags(
    wav: &[f32],
    sr: u32,
    midi_pitch: i32,
    gate_sec: Option<f64>,
    env_peak: f32,
    flags: u32,
) -> AudioFeatures {
    compute_audio_features_with_peak(wav, sr, midi_pitch, gate_sec, env_peak, None, flags)
}

pub fn compute_audio_features_with_peak(
    wav: &[f32],
    sr: u32,
    midi_pitch: i32,
    gate_sec: Option<f64>,
    env_peak: f32,
    raw_peak_override: Option<f32>,
    flags: u32,
) -> AudioFeatures {
    let is_ref = (flags & RESID_PATCH_FLAG_IS_REF) != 0;
    let fast_f1 = (flags & RESID_PATCH_FLAG_FAST_F1) != 0;
    let pitch_static = (flags & RESID_PATCH_FLAG_PITCH_STATIC) != 0 || fast_f1;
    let skip_tick_flux = (flags & RESID_PATCH_FLAG_SKIP_TICK_FLUX) != 0 || fast_f1;

    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let win_len = hop * 2;
    let masks = get_feature_masks(sr, win_len, midi_pitch);
    let n_bins = masks.n_bins;

    let (sched, spec_mat, spec_pow) = compute_main_stft_and_schedule(wav, gate_sec, hop, win_len, &masks);
    let (att_harm, early_harm, sust_harm_early, sust_harm_late, sust_harm_flicker, rel_harm, h_raw_sum, pitch_s0) =
        compute_harmonics_profile(&spec_mat, n_bins, &sched, &masks);
    let (norm_erb_mat, att_erb_seq, att_slice_len, att_erb, sust_erb, sust_erb_early, sust_erb_late, rel_erb, erb_grid_16x24) =
        compute_erb_profiles(&spec_pow, n_bins, &sched, &masks);
    let onset = compute_onset_and_fine_am(wav, sr, gate_sec, sched.max_rms, &masks, fast_f1);
    let (spec_roughness, amp_roughness, am_mod_fast, am_mod_slow) =
        compute_roughness_and_am(&sched.norm_rms, &norm_erb_mat, &sched);
    let (sust_vib_cents, max_win_vib_cents, late_vib_cents, fast_vib_cents, vib_rate_hz, p95_pitch_dev_cents) =
        compute_vibrato_metrics(wav, sr, pitch_s0, &h_raw_sum, &sched, &masks, pitch_static);
    let (
        sub_rumble,
        interharm_ratio,
        interharm_peak,
        early_flatness,
        sust_flatness,
        early_band_flatness,
        sust_band_flatness,
        early_crest,
        sust_crest,
        tick_spec_flux,
        early_acf,
        sust_acf,
    ) = compute_impurity_flatness_and_acf(
        wav,
        sr,
        gate_sec,
        &spec_mat,
        &spec_pow,
        &sched,
        &masks,
        fast_f1,
        skip_tick_flux,
    );
    let (
        att_centroid,
        early_centroid,
        sust_centroid,
        centroid_drop,
        sust_early_rms,
        sust_late_rms,
        rel_rms,
        rel_late_rms,
        early_decay_curve,
        early_decay_len,
        raw_rms,
        raw_peak_wav,
    ) = compute_centroid_and_env_segments(wav, &spec_mat, n_bins, &sched, &masks);
    let (
        max_interior_spike,
        max_interior_step,
        mean_interior_step,
        max_interior_rms_dropout,
        max_interior_spec_jump,
        max_interior_hf_erb_burst,
        max_interior_full_erb_burst,
        max_interior_up_erb_jump,
        max_interior_hf_burst,
        max_interior_sample_click,
        max_interior_dc_thump,
        max_interior_erb_notch,
    ) = compute_discontinuity_guards(wav, sr, gate_sec, &spec_pow, &norm_erb_mat, &sched, &masks);
    let (chroma_vec, sust_fine_spec, tonal_pitch_st, tonal_strength, early_pitch_dev_st) =
        compute_chroma_and_pitch_tracking(&spec_pow, sr, &sched, &masks, is_ref, pitch_static);

    let raw_peak = match raw_peak_override {
        Some(rp) => raw_peak_wav.max(rp),
        None => raw_peak_wav,
    };

    AudioFeatures {
        rms: sched.norm_rms,
        rms_db: sched.rms_db,
        raw_rms,
        raw_peak,
        env_peak,
        rise_frame: sched.rise_frame,
        onset_rms_fine: onset.onset_rms_fine,
        onset_rise_ms: onset.onset_rise_ms,
        onset_spec_fine: onset.onset_spec_fine,
        n_sframes: onset.n_sframes,
        onset_flux_seq: onset.onset_flux_seq,
        onset_post_flux_rms: onset.onset_post_flux_rms,
        onset_post_flux_peak: onset.onset_post_flux_peak,
        sust_early_rms,
        sust_late_rms,
        rel_rms,
        rel_late_rms,
        att_erb_seq,
        att_slice_len,
        att_harm,
        early_harm,
        sust_harm_early,
        sust_harm_late,
        sust_harm_flicker,
        rel_harm,
        att_erb,
        sust_erb,
        sust_erb_early,
        sust_erb_late,
        rel_erb,
        erb_grid_16x24,
        spec_roughness,
        amp_roughness,
        am_mod_fast,
        am_mod_slow,
        fine_am_ring: onset.fine_am_ring,
        fine_am_rms_lo: onset.fine_am_rms_lo,
        fine_am_rms_mid: onset.fine_am_rms_mid,
        fine_am_rms_hi: onset.fine_am_rms_hi,
        fine_am_pk_lo: onset.fine_am_pk_lo,
        fine_am_pk_mid: onset.fine_am_pk_mid,
        fine_am_pk_hi: onset.fine_am_pk_hi,
        tick_spec_flux,
        sust_vib_cents,
        max_win_vib_cents,
        late_vib_cents,
        fast_vib_cents,
        vib_rate_hz,
        p95_pitch_dev_cents,
        sub_rumble,
        interharm_ratio,
        interharm_peak,
        early_flatness,
        sust_flatness,
        early_band_flatness,
        sust_band_flatness,
        early_crest,
        sust_crest,
        early_acf,
        sust_acf,
        att_centroid,
        early_centroid,
        sust_centroid,
        centroid_drop,
        early_decay_curve,
        early_decay_len,
        max_interior_spike,
        max_interior_step,
        mean_interior_step,
        max_interior_spec_jump,
        max_interior_hf_erb_burst,
        max_interior_full_erb_burst,
        max_interior_up_erb_jump,
        max_interior_hf_burst,
        max_interior_sample_click,
        max_interior_dc_thump,
        max_dc_offset: sched.max_dc_offset,
        max_interior_erb_notch,
        max_interior_rms_dropout,
        chroma_vec,
        sust_fine_spec,
        tonal_pitch_st,
        tonal_strength,
        early_pitch_dev_st,
        gate_frames: sched.gate_f,
        n_frames: sched.n_frames,
    }
}

struct FrameSchedule {
    hop: usize,
    n_frames: usize,
    gate_f: usize,
    rise_frame: usize,
    att_end: usize,
    early_end: usize,
    sust_start: usize,
    sust_mid: usize,
    sust_s0: usize,
    sust_s1: usize,
    rel_mid: usize,
    rel_end: usize,
    last_aud_f: usize,
    max_rms: f32,
    max_dc_offset: f32,
    norm_rms: Vec<f32>,
    rms_db: Vec<f32>,
}

fn compute_main_stft_and_schedule(
    wav: &[f32],
    gate_sec: Option<f64>,
    hop: usize,
    win_len: usize,
    masks: &FeatureMasks,
) -> (FrameSchedule, Vec<f32>, Vec<f32>) {
    let n_frames = if wav.len() >= win_len {
        (wav.len() - win_len) / hop + 1
    } else {
        1
    };
    let n_bins = masks.n_bins;

    let req_len = (n_frames - 1) * hop + win_len;
    let mut wav_pad;
    let w_slice: &[f32] = if wav.len() < req_len {
        wav_pad = Vec::with_capacity(req_len);
        wav_pad.extend_from_slice(wav);
        wav_pad.resize(req_len, 0.0);
        &wav_pad
    } else {
        wav
    };

    let mut rms_env = vec![0.0f32; n_frames];
    let mut frame_dc_off = vec![0.0f32; n_frames];
    let mut spec_mat = vec![0.0f32; n_frames * n_bins];
    let mut spec_pow = vec![0.0f32; n_frames * n_bins];

    let mut in_buf = masks.fft_main.make_input_vec();
    let mut out_buf = masks.fft_main.make_output_vec();
    let mut scratch = masks.fft_main.make_scratch_vec();

    for f in 0..n_frames {
        let s0 = f * hop;
        let frame = &w_slice[s0..s0 + win_len];
        let mut sum_sq = 0.0f32;
        let mut sum_v = 0.0f32;
        for i in 0..win_len {
            let v = frame[i];
            sum_sq += v * v;
            sum_v += v;
            in_buf[i] = v * masks.window[i];
        }
        if in_buf.len() > win_len {
            in_buf[win_len..].fill(0.0);
        }
        let rms_f = (sum_sq / (win_len as f32) + 1e-8).sqrt();
        rms_env[f] = rms_f;
        // Pre-DC-blocker time-domain DC offset ratio |mean(frame)| / rms(frame)
        frame_dc_off[f] = ((sum_v / (win_len as f32)).abs() / rms_f).min(1.0);
        let _ = masks.fft_main.process_with_scratch(&mut in_buf, &mut out_buf, &mut scratch);
        let row_off = f * n_bins;
        for b in 0..n_bins {
            let c = out_buf[b];
            let p = c.re * c.re + c.im * c.im;
            spec_pow[row_off + b] = p;
            spec_mat[row_off + b] = p.sqrt();
        }
    }

    let mut gate_f = match gate_sec {
        Some(gs) => (gs * PAL_FPS).round() as usize,
        None => n_frames.saturating_sub(12).max(4),
    };
    gate_f = if n_frames > 4 {
        gate_f.clamp(2, n_frames - 2)
    } else {
        gate_f.clamp(1, n_frames)
    };

    let max_rms = rms_env.iter().copied().fold(0.0f32, f32::max);
    let p95_rms = percentile_active(&rms_env, 95, 100, 0.05)
        .max(max_rms * 0.25)
        .max(1e-6);
    let norm_rms: Vec<f32> = rms_env.iter().map(|&r| r / (p95_rms + 1e-6)).collect();
    let mut max_dc_offset = 0.0f32;
    for f in 0..n_frames {
        if norm_rms[f] >= 0.05 && frame_dc_off[f] > max_dc_offset {
            max_dc_offset = frame_dc_off[f];
        }
    }
    let mut last_aud_f = 0usize;
    for f in (0..n_frames).rev() {
        if norm_rms[f] >= 0.04 {
            last_aud_f = f + 1;
            break;
        }
    }

    let rise_frame = norm_rms[..gate_f]
        .iter()
        .position(|&v| v >= 0.80)
        .or_else(|| norm_rms.iter().position(|&v| v >= 0.80))
        .unwrap_or(1);

    let att_end = (rise_frame + 1).max(3).min(gate_f).max(1);
    let early_end = (att_end + 6).min(gate_f).max(att_end);
    let sust_start = if gate_f > 1 {
        early_end.max(2).min(gate_f - 1)
    } else {
        0
    };
    let sust_mid = (sust_start + ((gate_f.saturating_sub(sust_start)) / 2).max(1)).min(gate_f);
    let rel_mid = (gate_f + 9).min(n_frames);
    let rel_end = (gate_f + 12).min(n_frames);
    let (sust_s0, sust_s1) = if gate_f > sust_start {
        (sust_start, gate_f)
    } else {
        (0, gate_f)
    };
    let rms_db: Vec<f32> = norm_rms
        .iter()
        .map(|&r| (((20.0 * r.max(1e-4).log10()).clamp(-42.0, 3.0)) + 42.0) / 45.0)
        .collect();

    let sched = FrameSchedule {
        hop,
        n_frames,
        gate_f,
        rise_frame,
        att_end,
        early_end,
        sust_start,
        sust_mid,
        sust_s0,
        sust_s1,
        rel_mid,
        rel_end,
        last_aud_f,
        max_rms,
        max_dc_offset,
        norm_rms,
        rms_db,
    };
    (sched, spec_mat, spec_pow)
}

#[allow(clippy::type_complexity)]
fn compute_harmonics_profile(
    spec_mat: &[f32],
    n_bins: usize,
    sched: &FrameSchedule,
    masks: &FeatureMasks,
) -> (
    [f32; 16],
    [f32; 16],
    [f32; 16],
    [f32; 16],
    [f32; 16],
    [f32; 16],
    [f64; 5],
    usize,
) {
    let n_frames = sched.n_frames;
    let pitch_s0 = ((0.06 * PAL_FPS).round() as usize)
        .max(2)
        .min(n_frames.saturating_sub(1));
    let mut h_raw_sum = [0.0f64; 5];
    let mut norm_harm_mat = vec![[0.0f32; 16]; n_frames];
    for f in 0..n_frames {
        let row = &spec_mat[f * n_bins..(f + 1) * n_bins];
        let mut h_row = [0.0f32; 16];
        let mut sum_sq = 0.0f32;
        let track_prom = f >= pitch_s0 && sched.norm_rms[f] >= 0.04;
        for h_idx in 0..16 {
            if let Some((b0, b1)) = masks.harm_bin_ranges[h_idx] {
                let mut mx = 0.0f32;
                for &val in &row[b0..=b1] {
                    if val > mx {
                        mx = val;
                    }
                }
                h_row[h_idx] = mx;
                sum_sq += mx * mx;
                if track_prom && h_idx < 5 {
                    h_raw_sum[h_idx] += mx as f64;
                }
            }
        }
        let h_ref = sum_sq.sqrt().max(1e-4);
        for h_idx in 0..16 {
            norm_harm_mat[f][h_idx] = ((h_row[h_idx] / h_ref) * 6.0).ln_1p() * masks.harm_weights[h_idx];
        }
    }

    let mean_harm = |s: usize, e: usize| -> [f32; 16] {
        let mut acc = [0.0f32; 16];
        if e <= s {
            return acc;
        }
        let cnt = (e - s) as f32;
        for row in &norm_harm_mat[s..e] {
            for (dst, &src) in acc.iter_mut().zip(row) {
                *dst += src;
            }
        }
        for v in &mut acc {
            *v /= cnt;
        }
        acc
    };

    let att_harm = mean_harm(0, sched.att_end);
    let early_harm = if sched.early_end > sched.att_end {
        mean_harm(sched.att_end, sched.early_end)
    } else {
        att_harm
    };
    let sust_harm_early = if sched.sust_mid > sched.sust_start {
        mean_harm(sched.sust_start, sched.sust_mid)
    } else {
        mean_harm(sched.sust_s0, sched.sust_s1)
    };
    let sust_harm_late = if sched.gate_f > sched.sust_mid {
        mean_harm(sched.sust_mid, sched.gate_f)
    } else {
        sust_harm_early
    };
    let mut sust_harm_flicker = [0.0f32; 16];
    if sched.sust_s1 > sched.sust_s0 + 1 {
        let m = mean_harm(sched.sust_s0, sched.sust_s1);
        let cnt = (sched.sust_s1 - sched.sust_s0) as f32;
        for row in &norm_harm_mat[sched.sust_s0..sched.sust_s1] {
            for (dst, (&val, &mean)) in sust_harm_flicker.iter_mut().zip(row.iter().zip(&m)) {
                let d = val - mean;
                *dst += d * d;
            }
        }
        for v in &mut sust_harm_flicker {
            *v = (*v / cnt).sqrt();
        }
    }
    let rel_harm = if sched.rel_end > sched.gate_f {
        mean_harm(sched.gate_f, sched.rel_end)
    } else {
        norm_harm_mat[n_frames - 1]
    };

    (
        att_harm,
        early_harm,
        sust_harm_early,
        sust_harm_late,
        sust_harm_flicker,
        rel_harm,
        h_raw_sum,
        pitch_s0,
    )
}

#[allow(clippy::type_complexity)]
fn compute_erb_profiles(
    spec_pow: &[f32],
    n_bins: usize,
    sched: &FrameSchedule,
    masks: &FeatureMasks,
) -> (
    Vec<[f32; 24]>,
    Vec<f32>,
    usize,
    [f32; 24],
    [f32; 24],
    [f32; 24],
    [f32; 24],
    [f32; 24],
    [f32; 16 * 24],
) {
    let n_frames = sched.n_frames;
    let mut norm_erb_mat = vec![[0.0f32; 24]; n_frames];
    for f in 0..n_frames {
        let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
        let mut erb_row = [0.0f32; 24];
        let mut max_p = 1e-8f32;
        for b_i in 0..24 {
            let (b0, b1) = masks.erb_bin_ranges[b_i];
            let mut s = 0.0f32;
            for &val in &row[b0..b1] {
                s += val;
            }
            erb_row[b_i] = s;
            if s > max_p {
                max_p = s;
            }
        }
        for b_i in 0..24 {
            let ratio = (erb_row[b_i] / max_p).max(1e-6);
            let db = (10.0 * ratio.log10()).clamp(-60.0, 0.0);
            norm_erb_mat[f][b_i] = db / 60.0 + 1.0;
        }
    }

    let att_slice_len = (sched.att_end + 4).max(8).min(n_frames);
    let mut att_erb_seq = Vec::with_capacity(att_slice_len * 24);
    for row in &norm_erb_mat[..att_slice_len] {
        att_erb_seq.extend_from_slice(row);
    }
    let mean_erb = |s: usize, e: usize| -> [f32; 24] {
        let mut acc = [0.0f32; 24];
        if e <= s {
            return acc;
        }
        let cnt = (e - s) as f32;
        for row in &norm_erb_mat[s..e] {
            for (dst, &src) in acc.iter_mut().zip(row) {
                *dst += src;
            }
        }
        for v in &mut acc {
            *v /= cnt;
        }
        acc
    };
    let att_erb = mean_erb(0, sched.att_end);
    let sust_erb_early = if sched.sust_mid > sched.sust_start {
        mean_erb(sched.sust_start, sched.sust_mid)
    } else {
        mean_erb(sched.sust_s0, sched.sust_s1)
    };
    let sust_erb_late = if sched.gate_f > sched.sust_mid {
        mean_erb(sched.sust_mid, sched.gate_f)
    } else {
        sust_erb_early
    };
    let sust_erb = mean_erb(sched.sust_s0, sched.sust_s1);
    let rel_erb = if sched.rel_end > sched.gate_f {
        mean_erb(sched.gate_f, sched.rel_end)
    } else {
        sust_erb_late
    };

    let mut erb_grid_16x24 = [0.0f32; 16 * 24];
    let grid_frames = sched.rel_end.max(1).min(n_frames);
    for t in 0..16 {
        let f0 = (t * grid_frames) / 16;
        let f1 = (((t + 1) * grid_frames) / 16).max(f0 + 1).min(grid_frames);
        let cnt = (f1 - f0) as f32;
        let row_off = t * 24;
        for row in &norm_erb_mat[f0..f1] {
            for b in 0..24 {
                erb_grid_16x24[row_off + b] += row[b];
            }
        }
        for b in 0..24 {
            erb_grid_16x24[row_off + b] /= cnt;
        }
    }

    (
        norm_erb_mat,
        att_erb_seq,
        att_slice_len,
        att_erb,
        sust_erb,
        sust_erb_early,
        sust_erb_late,
        rel_erb,
        erb_grid_16x24,
    )
}

struct OnsetAnalysisResult {
    onset_rms_fine: Vec<f32>,
    onset_rise_ms: f32,
    n_sframes: usize,
    onset_spec_fine: Vec<f32>,
    onset_flux_seq: Vec<f32>,
    onset_post_flux_rms: f32,
    onset_post_flux_peak: f32,
    fine_am_ring: f32,
    fine_am_rms_lo: f32,
    fine_am_rms_mid: f32,
    fine_am_rms_hi: f32,
    fine_am_pk_lo: f32,
    fine_am_pk_mid: f32,
    fine_am_pk_hi: f32,
}

fn compute_onset_and_fine_am(
    wav: &[f32],
    sr: u32,
    gate_sec: Option<f64>,
    max_rms: f32,
    masks: &FeatureMasks,
    fast_f1: bool,
) -> OnsetAnalysisResult {
    let gs_val = gate_sec.unwrap_or(0.220);
    let onset_sec_cap = gs_val.min(0.220);
    let rise_sec_cap = gs_val.min(0.95).max(onset_sec_cap);
    let e_hop = masks.e_hop;
    let e_win = masks.e_win;
    let e_len = wav.len().min((onset_sec_cap * sr as f64).round() as usize + e_win).max(e_win + e_hop * 3);
    let n_eframes = ((e_len - e_win) / e_hop + 1).max(4);
    let r_len = wav.len().min((rise_sec_cap * sr as f64).round() as usize + e_win).max(e_len);
    let n_rframes = ((r_len - e_win) / e_hop + 1).max(n_eframes);
    let r_req = (n_rframes - 1) * e_hop + e_win;

    let mut wav_r;
    let r_slice: &[f32] = if wav.len() < r_req {
        wav_r = Vec::with_capacity(r_req);
        let take = wav.len().min(r_len);
        wav_r.extend_from_slice(&wav[..take]);
        wav_r.resize(r_req, 0.0);
        &wav_r
    } else {
        &wav[..r_req]
    };

    let mut prefix_sq = Vec::with_capacity(r_slice.len() + 1);
    prefix_sq.push(0.0f64);
    let mut acc_sq = 0.0f64;
    for &v in r_slice {
        let vd = v as f64;
        acc_sq += vd * vd;
        prefix_sq.push(acc_sq);
    }
    let mut e_rms_full = Vec::with_capacity(n_rframes);
    let mut e_rms_max = 0.0f32;
    for i in 0..n_rframes {
        let s0 = i * e_hop;
        let sum_sq = (prefix_sq[s0 + e_win] - prefix_sq[s0]).max(0.0) as f32;
        let r = (sum_sq / (e_win as f32) + 1e-9).sqrt();
        if r > e_rms_max {
            e_rms_max = r;
        }
        e_rms_full.push(r);
    }
    let glob_rms_peak = max_rms.max(e_rms_max).max(1e-6);
    let onset_rms_fine: Vec<f32> = e_rms_full[..n_eframes].iter().map(|&r| r / glob_rms_peak).collect();

    // Fine sub-frame AM ringing energy on 1.45 ms RMS (avoids 40 ms window smearing)
    let mut fine_am_ring = 0.0f32;
    let mut fine_am_rms_lo = 0.0f32;
    let mut fine_am_rms_mid = 0.0f32;
    let mut fine_am_rms_hi = 0.0f32;
    let mut fine_am_pk_lo = 0.0f32;
    let mut fine_am_pk_mid = 0.0f32;
    let mut fine_am_pk_hi = 0.0f32;
    if e_rms_full.len() >= 32 {
        let e_fps = sr as f32 / e_hop as f32;
        let skip_att = (e_rms_full.len() / 8).min((0.04 * e_fps) as usize);
        let sl = &e_rms_full[skip_att..];
        let n_sl = sl.len();
        if n_sl >= 24 {
            let n_f = n_sl as f64;
            let mean_t = 0.5 * (n_f - 1.0);
            let mean_y = sl.iter().map(|&v| (v / glob_rms_peak) as f64).sum::<f64>() / n_f;
            let (mut num, mut den) = (0.0f64, 0.0f64);
            for (i, &v) in sl.iter().enumerate() {
                let dt = (i as f64) - mean_t;
                num += dt * (((v / glob_rms_peak) as f64) - mean_y);
                den += dt * dt;
            }
            let slope = if den > 1e-12 { num / den } else { 0.0 };
            let intercept = mean_y - slope * mean_t;
            let f_win = get_tls_hanning(n_sl);
            let fft_f = get_tls_real_fft(n_sl);
            let mut f_in = fft_f.make_input_vec();
            let mut f_out = fft_f.make_output_vec();
            let mut f_scr = fft_f.make_scratch_vec();
            for i in 0..n_sl {
                let y = (sl[i] / glob_rms_peak) as f64;
                f_in[i] = ((y - (intercept + slope * (i as f64))) as f32) * f_win[i];
            }
            let _ = fft_f.process_with_scratch(&mut f_in, &mut f_out, &mut f_scr);
            let f_df = e_fps / n_sl as f32;
            let mut sum_g2 = 0.0f32;
            let mut sum_lo2 = 0.0f32;
            let mut sum_mid2 = 0.0f32;
            let mut sum_hi2 = 0.0f32;
            let mut pk_lo2 = 0.0f32;
            let mut pk_mid2 = 0.0f32;
            let mut pk_hi2 = 0.0f32;
            for (b, c) in f_out.iter().enumerate() {
                let rf = b as f32 * f_df;
                let p2 = c.re * c.re + c.im * c.im;
                if (12.0..=42.0).contains(&rf) {
                    sum_g2 += p2;
                }
                if (12.0..30.0).contains(&rf) {
                    sum_lo2 += p2;
                    if p2 > pk_lo2 { pk_lo2 = p2; }
                } else if (30.0..65.0).contains(&rf) {
                    sum_mid2 += p2;
                    if p2 > pk_mid2 { pk_mid2 = p2; }
                } else if (65.0..=150.0).contains(&rf) {
                    sum_hi2 += p2;
                    if p2 > pk_hi2 { pk_hi2 = p2; }
                }
            }
            let g_norm = ((n_sl as f32) * 0.612).max(1.0);
            let l_norm = g_norm * (mean_y as f32).max(0.08);
            fine_am_ring = ((sum_g2 * 2.0).sqrt() / g_norm).min(1.0);
            fine_am_rms_lo = ((sum_lo2 * 2.0).sqrt() / l_norm).min(1.0);
            fine_am_rms_mid = ((sum_mid2 * 2.0).sqrt() / l_norm).min(1.0);
            fine_am_rms_hi = ((sum_hi2 * 2.0).sqrt() / l_norm).min(1.0);
            fine_am_pk_lo = ((pk_lo2 * 2.0).sqrt() / l_norm).min(1.0);
            fine_am_pk_mid = ((pk_mid2 * 2.0).sqrt() / l_norm).min(1.0);
            fine_am_pk_hi = ((pk_hi2 * 2.0).sqrt() / l_norm).min(1.0);
        }
    }

    let early_cap = gs_val.min(0.250);
    let early_win_n = ((early_cap * sr as f64 / e_hop as f64).round() as usize)
        .max(4)
        .min(e_rms_full.len());
    let early_peak = e_rms_full[..early_win_n].iter().copied().fold(1e-6f32, f32::max);
    let early_rms: Vec<f32> = e_rms_full[..early_win_n].iter().map(|&r| r / early_peak).collect();
    let init_energy = early_rms[..early_rms.len().min(4)].iter().copied().fold(0.0f32, f32::max);
    let hi_thresh = if init_energy >= 0.20 { 0.50f32 } else { 0.75f32 };
    let ms_per_ehop = 1000.0 * (e_hop as f32) / (sr as f32);
    let t10_ms = early_rms.iter().position(|&v| v >= 0.10).map_or(0.0, |i| i as f32 * ms_per_ehop);
    let thi_ms = early_rms
        .iter()
        .position(|&v| v >= hi_thresh)
        .map_or(early_win_n as f32 * ms_per_ehop, |i| i as f32 * ms_per_ehop);
    let mut onset_rise_ms = (thi_ms - t10_ms).max(0.0);
    if init_energy >= 0.20 && onset_rise_ms > 8.0 {
        onset_rise_ms = onset_rise_ms.min(3.0 + (1.0 - init_energy.min(1.0)) * 6.0);
    }

    let (n_sframes, onset_spec_fine, onset_flux_seq, onset_post_flux_rms, onset_post_flux_peak) = if fast_f1 {
        (0usize, Vec::new(), Vec::new(), 0.0f32, 0.0f32)
    } else {
        let s_hop = masks.s_hop;
        let s_win = masks.s_win;
        let onset_samp_len = wav
            .len()
            .min((onset_sec_cap * sr as f64).round() as usize + s_win)
            .max(s_win + s_hop * 3);
        let n_sframes = ((onset_samp_len - s_win) / s_hop + 1).max(4);
        let s_req = (n_sframes - 1) * s_hop + s_win;

        let mut wav_s;
        let s_slice: &[f32] = if wav.len() < s_req {
            wav_s = Vec::with_capacity(s_req);
            let take = wav.len().min(onset_samp_len);
            wav_s.extend_from_slice(&wav[..take]);
            wav_s.resize(s_req, 0.0);
            &wav_s
        } else {
            &wav[..s_req]
        };

        let mut s_in = masks.fft_short.make_input_vec();
        let mut s_out = masks.fft_short.make_output_vec();
        let mut s_scratch = masks.fft_short.make_scratch_vec();

        let mut rs_band_pow = vec![[0.0f32; 9]; n_sframes];
        let mut s_glob_ref = 1e-8f32;
        for (f, band_pow) in rs_band_pow.iter_mut().enumerate() {
            let s0 = f * s_hop;
            for i in 0..s_win {
                s_in[i] = s_slice[s0 + i] * masks.s_window[i];
            }
            if s_in.len() > s_win {
                s_in[s_win..].fill(0.0);
            }
            let _ = masks.fft_short.process_with_scratch(&mut s_in, &mut s_out, &mut s_scratch);
            for (b_i, slot) in band_pow.iter_mut().enumerate() {
                let (b0, b1) = masks.s_band_ranges[b_i];
                let mut sum_p = 0.0f32;
                for &c in &s_out[b0..b1] {
                    sum_p += c.re * c.re + c.im * c.im;
                }
                *slot = sum_p;
                if sum_p > s_glob_ref {
                    s_glob_ref = sum_p;
                }
            }
        }

        let mut onset_spec_fine = Vec::with_capacity(n_sframes * 9);
        let mut s_frame_max = Vec::with_capacity(n_sframes);
        let mut s_shape_db = Vec::with_capacity(n_sframes);
        let mut max_s_frame_max = 0.0f32;
        for band_pow in &rs_band_pow {
            let mut f_mx = 0.0f32;
            for &v in band_pow.iter() {
                if v > f_mx {
                    f_mx = v;
                }
                let db = (10.0 * (v / s_glob_ref).max(1e-6).log10()).clamp(-50.0, 0.0);
                onset_spec_fine.push(db / 50.0 + 1.0);
            }
            if f_mx > max_s_frame_max {
                max_s_frame_max = f_mx;
            }
            s_frame_max.push(f_mx);
            let denom = f_mx.max(1e-8);
            let mut row_db = [0.0f32; 9];
            for (dst, &val) in row_db.iter_mut().zip(band_pow.iter()) {
                let db = (10.0 * (val / denom).max(1e-6).log10()).clamp(-50.0, 0.0);
                *dst = db / 50.0 + 1.0;
            }
            s_shape_db.push(row_db);
        }

        let s_thresh = max_s_frame_max * 0.02;
        let mut onset_flux_seq = Vec::with_capacity(n_sframes.saturating_sub(1));
        let mut active_flux_sq_sum = 0.0f32;
        let mut active_flux_cnt = 0usize;
        let mut onset_post_flux_peak = 0.0f32;
        for f in 0..n_sframes.saturating_sub(1) {
            let mut sum_w = 0.0f32;
            for b_i in 0..9 {
                let d = s_shape_db[f + 1][b_i] - s_shape_db[f][b_i];
                sum_w += d * d * ERB_CONSTS.short_weights[b_i];
            }
            let flux_raw = (sum_w + 1e-9).sqrt();
            let valid = s_frame_max[f] >= s_thresh && s_frame_max[f + 1] >= s_thresh;
            if valid {
                onset_flux_seq.push(flux_raw);
                active_flux_sq_sum += flux_raw * flux_raw;
                active_flux_cnt += 1;
                if flux_raw > onset_post_flux_peak {
                    onset_post_flux_peak = flux_raw;
                }
            } else {
                onset_flux_seq.push(0.0);
            }
        }
        let onset_post_flux_rms = if active_flux_cnt > 0 {
            (active_flux_sq_sum / active_flux_cnt as f32).sqrt()
        } else {
            0.0
        };
        (n_sframes, onset_spec_fine, onset_flux_seq, onset_post_flux_rms, onset_post_flux_peak)
    };

    OnsetAnalysisResult {
        onset_rms_fine,
        onset_rise_ms,
        n_sframes,
        onset_spec_fine,
        onset_flux_seq,
        onset_post_flux_rms,
        onset_post_flux_peak,
        fine_am_ring,
        fine_am_rms_lo,
        fine_am_rms_mid,
        fine_am_rms_hi,
        fine_am_pk_lo,
        fine_am_pk_mid,
        fine_am_pk_hi,
    }
}

fn compute_roughness_and_am(
    norm_rms: &[f32],
    norm_erb_mat: &[[f32; 24]],
    sched: &FrameSchedule,
) -> (f32, f32, f32, f32) {
    let r_end = sched.last_aud_f.max(sched.gate_f).min(sched.n_frames);
    let rough_s0 = 1usize.min(r_end.saturating_sub(2));
    let (r_s0, r_s1) = if r_end > rough_s0 + 1 {
        (rough_s0, r_end)
    } else {
        (0, r_end)
    };
    let mut spec_roughness = 0.0f32;
    if r_s1 > r_s0 + 2 {
        let mut sum_d = 0.0f32;
        let mut max_d = 0.0f32;
        let mut cnt_d = 0usize;
        for f in r_s0..(r_s1 - 1) {
            if norm_rms[f] >= 0.03 && norm_rms[f + 1] >= 0.03 {
                let mut s = 0.0f32;
                for b_i in 0..24 {
                    let d = norm_erb_mat[f + 1][b_i] - norm_erb_mat[f][b_i];
                    s += d * d * ERB_CONSTS.error_weights[b_i];
                }
                let sd = s.sqrt();
                sum_d += sd;
                if sd > max_d {
                    max_d = sd;
                }
                cnt_d += 1;
            }
        }
        if cnt_d > 0 {
            spec_roughness = (sum_d / cnt_d as f32) + 0.65 * max_d;
        }
    }

    let amp_roughness = if r_s1 > r_s0 + 2 {
        let diffs: Vec<f32> = (r_s0..(r_s1 - 1)).map(|f| norm_rms[f + 1] - norm_rms[f]).collect();
        let mean_d = diffs.iter().sum::<f32>() / diffs.len() as f32;
        let var = diffs.iter().map(|&d| (d - mean_d) * (d - mean_d)).sum::<f32>() / diffs.len() as f32;
        var.sqrt()
    } else {
        0.0
    };

    let mut am_mod_fast = 0.0f32;
    let mut am_mod_slow = 0.0f32;
    if sched.last_aud_f >= sched.sust_s0 + 8 {
        let env_sl = &norm_rms[sched.sust_s0..sched.last_aud_f];
        let n_am = env_sl.len();
        let n_f = n_am as f64;
        let mean_t = 0.5 * (n_f - 1.0);
        let mean_y = env_sl.iter().map(|&v| v as f64).sum::<f64>() / n_f;
        let mut num = 0.0f64;
        let mut den = 0.0f64;
        for (i, &y) in env_sl.iter().enumerate() {
            let dt = (i as f64) - mean_t;
            num += dt * ((y as f64) - mean_y);
            den += dt * dt;
        }
        let slope = if den > 1e-12 { num / den } else { 0.0 };
        let intercept = mean_y - slope * mean_t;
        let am_win = get_tls_hanning(n_am);
        let fft_am = get_tls_real_fft(n_am);
        let mut a_in = fft_am.make_input_vec();
        let mut a_out = fft_am.make_output_vec();
        let mut a_scr = fft_am.make_scratch_vec();
        for i in 0..n_am {
            let detrended = (env_sl[i] as f64 - (intercept + slope * (i as f64))) as f32;
            a_in[i] = detrended * am_win[i];
        }
        let _ = fft_am.process_with_scratch(&mut a_in, &mut a_out, &mut a_scr);
        let a_df = PAL_FPS as f32 / n_am as f32;
        let mut sum_a2 = 0.0f32;
        let mut sum_slow2 = 0.0f32;
        for (b, c) in a_out.iter().enumerate() {
            let af = b as f32 * a_df;
            let p2 = c.re * c.re + c.im * c.im;
            if (2.5..8.0).contains(&af) {
                sum_slow2 += p2;
            } else if (8.0..=25.0).contains(&af) {
                sum_a2 += p2;
            }
        }
        let am_norm = ((n_am as f32) * 0.612).max(1.0);
        am_mod_fast = ((sum_a2 * 2.0).sqrt() / am_norm).min(1.0);
        am_mod_slow = ((sum_slow2 * 2.0).sqrt() / am_norm).min(1.0);
    }

    (spec_roughness, amp_roughness, am_mod_fast, am_mod_slow)
}

struct VibScratch {
    in_buf: Vec<f32>,
    out_buf: Vec<Complex<f32>>,
    scr_buf: Vec<Complex<f32>>,
    cached_len: usize,
    cached_fft: Option<Arc<dyn RealToComplex<f32>>>,
    cached_hann: Vec<f32>,
}

impl VibScratch {
    fn new() -> Self {
        Self {
            in_buf: Vec::new(),
            out_buf: Vec::new(),
            scr_buf: Vec::new(),
            cached_len: 0,
            cached_fft: None,
            cached_hann: Vec::new(),
        }
    }

    fn measure(&mut self, cents_sl: &[f32]) -> (f32, f32, f32) {
        let len = cents_sl.len();
        if len < 6 {
            return (0.0, 0.0, 0.0);
        }
        if self.cached_len != len {
            let fft_v = get_tls_real_fft(len);
            let out_len = len / 2 + 1;
            let scr_len = fft_v.get_scratch_len();
            self.in_buf.resize(len, 0.0);
            self.out_buf.resize(out_len, Complex::new(0.0, 0.0));
            self.scr_buf.resize(scr_len, Complex::new(0.0, 0.0));
            self.cached_hann = get_tls_hanning(len);
            self.cached_fft = Some(fft_v);
            self.cached_len = len;
        }
        let mean_c = cents_sl.iter().sum::<f32>() / len as f32;
        for i in 0..len {
            self.in_buf[i] = (cents_sl[i] - mean_c) * self.cached_hann[i];
        }
        if let Some(ref fft_v) = self.cached_fft {
            let _ = fft_v.process_with_scratch(&mut self.in_buf, &mut self.out_buf, &mut self.scr_buf);
        }
        let c_df = PAL_FPS as f32 / len as f32;
        let mut sum_slow2 = 0.0f32;
        let mut sum_fast2 = 0.0f32;
        let mut weighted_f = 0.0f32;
        let mut sum_all2 = 0.0f32;
        for (b, c) in self.out_buf.iter().enumerate() {
            let cf = b as f32 * c_df;
            let p2 = c.re * c.re + c.im * c.im;
            if (1.8..=9.0).contains(&cf) {
                sum_slow2 += p2;
                weighted_f += cf * p2;
                sum_all2 += p2;
            } else if cf > 9.0 && cf <= 24.0 {
                sum_fast2 += p2;
                weighted_f += cf * p2;
                sum_all2 += p2;
            }
        }
        let norm_d = ((len as f32) * 0.612).max(1.0);
        let slow_c = ((sum_slow2 * 2.0).sqrt() / norm_d).min(240.0);
        let fast_c = ((sum_fast2 * 2.0).sqrt() / norm_d).min(240.0);
        let tot_c = ((sum_all2 * 2.0).sqrt() / norm_d).min(240.0);
        let rate = if tot_c >= 4.0 && sum_all2 > 1e-12 {
            weighted_f / sum_all2
        } else {
            0.0
        };
        (slow_c, fast_c, rate)
    }
}

#[allow(clippy::too_many_arguments)]
fn compute_vibrato_metrics(
    wav: &[f32],
    sr: u32,
    pitch_s0: usize,
    h_raw_sum: &[f64; 5],
    sched: &FrameSchedule,
    masks: &FeatureMasks,
    pitch_static: bool,
) -> (f32, f32, f32, f32, f32, f32) {
    let n_frames = sched.n_frames;
    let vib_s0 = (sched.att_end + 2).max(pitch_s0);
    let mut sust_vib_cents = 0.0f32;
    let mut max_win_vib_cents = 0.0f32;
    let mut late_vib_cents = 0.0f32;
    let mut fast_vib_cents = 0.0f32;
    let mut vib_rate_hz = 0.0f32;
    let mut p95_pitch_dev_cents = 0.0f32;

    if pitch_static || n_frames < pitch_s0 + 6 || !masks.vib_valid {
        return (
            sust_vib_cents,
            max_win_vib_cents,
            late_vib_cents,
            fast_vib_cents,
            vib_rate_hz,
            p95_pitch_dev_cents,
        );
    }

    let v_win = masks.v_win;
    let v_fft_len = masks.v_fft_len;
    let df_v = sr as f64 / v_fft_len as f64;
    let min_vib_hz = 3.0 * (sr as f64 / v_win.max(1) as f64);
    let mut best_h_raw = 0.0f64;
    for h_cand in 1usize..=5 {
        let fh = (h_cand as f64) * masks.f0;
        if (min_vib_hz..=3600.0).contains(&fh) && masks.harm_bin_ranges[h_cand - 1].is_some() {
            let v = h_raw_sum[h_cand - 1];
            if v > best_h_raw {
                best_h_raw = v;
            }
        }
    }
    let mut v_target_h = 0usize;
    if best_h_raw > 0.0 {
        let thresh = best_h_raw * 0.25;
        for h_cand in 1usize..=5 {
            let fh = (h_cand as f64) * masks.f0;
            if (min_vib_hz..=3600.0).contains(&fh)
                && masks.harm_bin_ranges[h_cand - 1].is_some()
                && h_raw_sum[h_cand - 1] >= thresh
            {
                v_target_h = h_cand;
                break;
            }
        }
    }
    if v_target_h == 0 {
        v_target_h = 1;
        for &h_cand in &[1usize, 3, 2, 5, 4] {
            let fh = (h_cand as f64) * masks.f0;
            if (min_vib_hz..=3600.0).contains(&fh) {
                v_target_h = h_cand;
                break;
            }
        }
    }
    let v_lo_b = masks.v_lo_b[v_target_h - 1];
    let v_hi_b = masks.v_hi_b[v_target_h - 1];
    let v_hann = &masks.v_hann;
    let fft_tick = get_tls_real_fft(v_fft_len);
    let mut t_in = fft_tick.make_input_vec();
    let mut t_out = fft_tick.make_output_vec();
    let mut t_scr = fft_tick.make_scratch_vec();

    let mut f_inst: Vec<f32> = Vec::with_capacity(n_frames - pitch_s0);
    let mut frame_idxs: Vec<usize> = Vec::with_capacity(n_frames - pitch_s0);
    let min_pk_scale = 0.12f32 * 0.353553f32 * (v_win as f32);
    if v_hi_b > v_lo_b + 1 {
        for f in pitch_s0..n_frames {
            if sched.norm_rms[f] < 0.04 {
                continue;
            }
            let s0 = (f * sched.hop).saturating_sub((v_win - sched.hop) / 2);
            if s0 + v_win > wav.len() {
                break;
            }
            let mut lsq = 0.0f64;
            t_in.fill(0.0);
            for j in 0..v_win {
                let v = wav[s0 + j];
                lsq += (v as f64) * (v as f64);
                t_in[j] = v * v_hann[j];
            }
            let lrms = (lsq / (v_win as f64)).sqrt().max(1e-9) as f32;
            let _ = fft_tick.process_with_scratch(&mut t_in, &mut t_out, &mut t_scr);

            let mut pk_abs = v_lo_b;
            let mut pk_val = -1.0f32;
            let mag_at = |b: usize| -> f32 {
                let c = t_out[b];
                (c.re * c.re + c.im * c.im).sqrt()
            };
            for b in v_lo_b..=v_hi_b {
                let m = mag_at(b);
                if m > pk_val {
                    pk_val = m;
                    pk_abs = b;
                }
            }
            let is_interior = pk_abs > v_lo_b
                && pk_abs < v_hi_b
                && pk_val > mag_at(pk_abs - 1)
                && pk_val > mag_at(pk_abs + 1);
            if !is_interior || pk_val < min_pk_scale * lrms {
                continue;
            }
            let y_m1 = mag_at(pk_abs - 1).max(1e-7).ln();
            let y_0 = pk_val.max(1e-7).ln();
            let y_p1 = mag_at(pk_abs + 1).max(1e-7).ln();
            let denom = y_m1 - 2.0 * y_0 + y_p1;
            let delta = if denom.abs() > 1e-6 {
                (0.5 * (y_m1 - y_p1) / denom).clamp(-0.5, 0.5)
            } else {
                0.0
            };
            f_inst.push(((pk_abs as f64 + delta as f64) * df_v) as f32);
            frame_idxs.push(f);
        }
    }
    if f_inst.len() >= 6 {
        let mut sorted_f = f_inst.clone();
        sorted_f.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let n_fi = f_inst.len();
        let f_med = if n_fi % 2 == 1 {
            sorted_f[n_fi / 2]
        } else {
            0.5 * (sorted_f[n_fi / 2 - 1] + sorted_f[n_fi / 2])
        };
        if f_med > 35.0 {
            let cents: Vec<f32> = f_inst.iter().map(|&fi| 1200.0 * (fi / f_med).max(1e-3).log2()).collect();
            let mut abs_cents: Vec<f32> = cents.iter().map(|&c| c.abs()).collect();
            abs_cents.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
            p95_pitch_dev_cents = abs_cents[((n_fi - 1) * 95) / 100].min(240.0);

            let vib_off = frame_idxs.partition_point(|&f| f < vib_s0);
            let vib_sl = &cents[vib_off..];
            if vib_sl.len() >= 8 {
                let mut vib_scr = VibScratch::new();
                let (sv, fv, rhz) = vib_scr.measure(vib_sl);
                sust_vib_cents = sv;
                fast_vib_cents = fv;
                vib_rate_hz = rhz;
                let half_off = vib_sl.len() / 2;
                if vib_sl.len() - half_off >= 6 {
                    late_vib_cents = vib_scr.measure(&vib_sl[half_off..]).0;
                } else {
                    late_vib_cents = sust_vib_cents;
                }
                let win_w = 12usize.min(vib_sl.len());
                max_win_vib_cents = sust_vib_cents;
                if vib_sl.len() >= win_w {
                    let mut pos = 0usize;
                    while pos + win_w <= vib_sl.len() {
                        let wv = vib_scr.measure(&vib_sl[pos..pos + win_w]).0;
                        if wv > max_win_vib_cents {
                            max_win_vib_cents = wv;
                        }
                        pos += 2;
                    }
                    if vib_sl.len() > win_w && !(vib_sl.len() - win_w).is_multiple_of(2) {
                        let wv = vib_scr.measure(&vib_sl[vib_sl.len() - win_w..]).0;
                        if wv > max_win_vib_cents {
                            max_win_vib_cents = wv;
                        }
                    }
                }
            }
        }
    }

    (
        sust_vib_cents,
        max_win_vib_cents,
        late_vib_cents,
        fast_vib_cents,
        vib_rate_hz,
        p95_pitch_dev_cents,
    )
}

fn compute_acf_window(wav: &[f32], sr: u32, f0: f64, w0: usize, w1: usize) -> f32 {
    if f0 < 40.0 || w1 <= w0 + 64 {
        return 0.0;
    }
    let sl = &wav[w0..w1.min(wav.len())];
    let wlen = sl.len();
    if wlen < 64 {
        return 0.0;
    }
    let mean_x = sl.iter().sum::<f32>() / wlen as f32;
    let mut x = Vec::with_capacity(wlen);
    let mut tot_x2 = 0.0f32;
    for &v in sl {
        let d = v - mean_x;
        tot_x2 += d * d;
        x.push(d);
    }
    if tot_x2 <= 1e-6f32 * wlen as f32 {
        return 0.0;
    }
    let t0 = sr as f64 / f0;
    let l0 = ((t0 * 0.94).round() as usize).max(4);
    let l1 = (t0 * 1.06).round() as usize;
    if l1 <= l0 || l1 + 32 > wlen {
        return 0.0;
    }
    let step = if l1 > l0 + 31 { (l1 - l0).div_ceil(31) } else { 1 };
    let mut best_acf = 0.0f32;
    let mut lag = l0;
    while lag <= l1 {
        let n_p = wlen - lag;
        let mut num = 0.0f32;
        let mut d1 = 0.0f32;
        let mut d2 = 0.0f32;
        for i in 0..n_p {
            let a = x[i];
            let b = x[i + lag];
            num += a * b;
            d1 += a * a;
            d2 += b * b;
        }
        let acf = num / (d1 * d2).sqrt().max(1e-12);
        if acf > best_acf {
            best_acf = acf;
        }
        lag += step;
    }
    best_acf.clamp(0.0, 1.0)
}

#[allow(clippy::too_many_arguments, clippy::type_complexity)]
fn compute_impurity_flatness_and_acf(
    wav: &[f32],
    sr: u32,
    gate_sec: Option<f64>,
    spec_mat: &[f32],
    spec_pow: &[f32],
    sched: &FrameSchedule,
    masks: &FeatureMasks,
    fast_f1: bool,
    skip_tick_flux: bool,
) -> (f32, f32, f32, f32, f32, f32, f32, f32, f32, f32, f32, f32) {
    let n_frames = sched.n_frames;
    let n_bins = masks.n_bins;

    // Sub-fundamental rumble, interharmonic sideband ratio & interharmonic peak
    let has_sub = masks.has_sub;
    let has_inter = masks.has_inter;
    let mut sub_rumble = 0.0f32;
    let mut interharm_ratio = 0.0f32;
    let mut interharm_peak = 0.0f32;
    if (has_sub || has_inter) && n_frames > 0 {
        let mut sum_sub = 0.0f32;
        let mut sum_inter = 0.0f32;
        let mut sum_inter_peak = 0.0f32;
        let mut aud_cnt = 0usize;
        let frame_ratios = |f: usize| -> (f32, f32, f32) {
            let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
            let mut tot = 1e-8f32;
            let mut s_sub = 0.0f32;
            let mut s_int = 0.0f32;
            let mut max_tot_p = 0.0f32;
            let mut max_int_p = 0.0f32;
            for b in 0..n_bins {
                let p = row[b];
                tot += p;
                if p > max_tot_p {
                    max_tot_p = p;
                }
                if has_sub && masks.sub_mask[b] {
                    s_sub += p;
                }
                if has_inter && masks.interharm_mask[b] {
                    s_int += p;
                    if p > max_int_p {
                        max_int_p = p;
                    }
                }
            }
            let frame_inter_peak = if has_inter {
                let peak_db = (10.0 * ((max_int_p / max_tot_p.max(1e-12)).max(1e-5)).log10()).clamp(-45.0, 0.0);
                ((peak_db + 45.0) / 45.0).clamp(0.0, 1.0)
            } else {
                0.0
            };
            (s_sub / tot, s_int / tot, frame_inter_peak)
        };
        let aud_end = sched.last_aud_f.min(n_frames);
        for (f, &rms_val) in sched.norm_rms.iter().enumerate().take(aud_end).skip(sched.att_end) {
            if rms_val >= 0.04 {
                let (sr_f, ir_f, ip_f) = frame_ratios(f);
                sum_sub += sr_f;
                sum_inter += ir_f;
                sum_inter_peak += ip_f;
                aud_cnt += 1;
            }
        }
        if aud_cnt == 0 && sched.sust_s1 > sched.sust_s0 {
            for f in sched.sust_s0..sched.sust_s1 {
                let (sr_f, ir_f, ip_f) = frame_ratios(f);
                sum_sub += sr_f;
                sum_inter += ir_f;
                sum_inter_peak += ip_f;
                aud_cnt += 1;
            }
        }
        if aud_cnt > 0 {
            let cnt = aud_cnt as f32;
            if has_sub {
                sub_rumble = sum_sub / cnt;
            }
            if has_inter {
                interharm_ratio = sum_inter / cnt;
                interharm_peak = sum_inter_peak / cnt;
            }
        }
    }

    // 50..10500 Hz Spectral Flatness & Crest Factor
    let mut early_flatness = 0.0f32;
    let mut early_crest = 0.0f32;
    let mut sust_flatness = 0.0f32;
    let mut sust_crest = 0.0f32;
    let flat_b0 = masks.flat_b0;
    let flat_b1 = masks.flat_b1;
    if flat_b1 > flat_b0 + 1 {
        let n_flat = (flat_b1 - flat_b0) as f32;
        let inv_nf = 1.0f32 / n_flat;
        let half_log_nf = 0.5f32 * n_flat.ln();
        let early_flat_end = sched.gate_f.min(7);
        let mut early_f_sum = 0.0f32;
        let mut early_c_sum = 0.0f32;
        let mut early_cnt = 0usize;
        let mut sust_f_sum = 0.0f32;
        let mut sust_c_sum = 0.0f32;
        let mut sust_cnt = 0usize;
        for f in 0..sched.gate_f {
            let in_early = f < early_flat_end;
            let in_sust = f >= sched.sust_s0 && f < sched.sust_s1;
            if (!in_early && !in_sust) || sched.norm_rms[f] < 0.05 {
                continue;
            }
            let p_row = &spec_pow[f * n_bins..(f + 1) * n_bins];
            let m_row = &spec_mat[f * n_bins..(f + 1) * n_bins];
            let mut sum_m = 0.0f32;
            let mut sum_p = 0.0f32;
            let mut max_m = 0.0f32;
            for (&mag, &pow) in m_row[flat_b0..flat_b1].iter().zip(&p_row[flat_b0..flat_b1]) {
                sum_m += mag;
                sum_p += pow;
                if mag > max_m {
                    max_m = mag;
                }
            }
            let mean_m = sum_m * inv_nf;
            let rms_m = (sum_p * inv_nf).sqrt();
            if mean_m > 1e-9 && rms_m > 1e-9 {
                let m_floor = mean_m * 1e-4;
                let mut sum_log = 0.0f32;
                for &mag in &m_row[flat_b0..flat_b1] {
                    sum_log += mag.max(m_floor).ln();
                }
                let flat_f = ((sum_log * inv_nf).exp() / mean_m).clamp(0.0, 1.0);
                let crest_raw = (max_m / rms_m).max(1.0);
                let crest_f = (crest_raw.ln() / half_log_nf).clamp(0.0, 1.0);
                if in_early {
                    early_f_sum += flat_f;
                    early_c_sum += crest_f;
                    early_cnt += 1;
                }
                if in_sust {
                    sust_f_sum += flat_f;
                    sust_c_sum += crest_f;
                    sust_cnt += 1;
                }
            }
        }
        if early_cnt > 0 {
            early_flatness = early_f_sum / early_cnt as f32;
            early_crest = early_c_sum / early_cnt as f32;
        }
        if sust_cnt > 0 {
            sust_flatness = sust_f_sum / sust_cnt as f32;
            sust_crest = sust_c_sum / sust_cnt as f32;
        } else {
            sust_flatness = early_flatness;
            sust_crest = early_crest;
        }
    }

    // Active-Span Spectral Flatness ([50 Hz .. max(1200 Hz, f_98%)] capped at 9500 Hz)
    let (early_band_flatness, sust_band_flatness) = if flat_b1 > flat_b0 + 1 {
        let mut b_act_end = flat_b0;
        let mut b_min_hi = usize::MAX;
        for (b, &fr) in masks.freqs.iter().enumerate().take(flat_b1).skip(flat_b0) {
            if fr <= 9500.0 {
                b_act_end = b + 1;
                if b_min_hi == usize::MAX && fr >= 1200.0 {
                    b_min_hi = b;
                }
            }
        }
        if b_act_end > flat_b0 + 1 {
            let b_min_hi = if b_min_hi == usize::MAX || b_min_hi >= b_act_end {
                b_act_end - 1
            } else {
                b_min_hi
            };
            let early_flat_end = sched.gate_f.min(7);
            let aud_end = sched.last_aud_f.min(n_frames);
            let mut early_bf_sum = 0.0f32;
            let mut early_bf_cnt = 0usize;
            let mut sust_bf_sum = 0.0f32;
            let mut sust_bf_cnt = 0usize;
            for f in 0..n_frames {
                let in_early = f < early_flat_end && sched.norm_rms[f] >= 0.05;
                let in_sust = f >= sched.sust_s0 && f < aud_end && sched.norm_rms[f] >= 0.04;
                if !in_early && !in_sust {
                    continue;
                }
                let p_row = &spec_pow[f * n_bins..(f + 1) * n_bins];
                let m_row = &spec_mat[f * n_bins..(f + 1) * n_bins];
                let mut tot_p_act = 0.0f32;
                for &val in &p_row[flat_b0..b_act_end] {
                    tot_p_act += val;
                }
                if tot_p_act <= 1e-18 {
                    continue;
                }
                let target_p = 0.98f32 * tot_p_act;
                let mut cum_p = 0.0f32;
                let mut b_hi = b_act_end - 1;
                for (b, &val) in p_row.iter().enumerate().take(b_act_end).skip(flat_b0) {
                    cum_p += val;
                    if cum_p >= target_p && b >= b_min_hi {
                        b_hi = b;
                        break;
                    }
                }
                let cnt_act = (b_hi - flat_b0 + 1) as f32;
                let inv_cnt = 1.0f32 / cnt_act;
                let mut sum_m = 0.0f32;
                for &mag in &m_row[flat_b0..=b_hi] {
                    sum_m += mag;
                }
                let mean_m = sum_m * inv_cnt;
                if mean_m > 1e-9 {
                    let m_floor = mean_m * 1e-4;
                    let mut sum_log = 0.0f32;
                    for &mag in &m_row[flat_b0..=b_hi] {
                        sum_log += mag.max(m_floor).ln();
                    }
                    let frame_bf = ((sum_log * inv_cnt).exp() / mean_m).clamp(0.0, 1.0);
                    if in_early {
                        early_bf_sum += frame_bf;
                        early_bf_cnt += 1;
                    }
                    if in_sust {
                        sust_bf_sum += frame_bf;
                        sust_bf_cnt += 1;
                    }
                }
            }
            let ebf = if early_bf_cnt > 0 {
                early_bf_sum / early_bf_cnt as f32
            } else {
                0.0f32
            };
            let sbf = if sust_bf_cnt > 0 {
                sust_bf_sum / sust_bf_cnt as f32
            } else {
                ebf
            };
            (ebf, sbf)
        } else {
            (0.0, 0.0)
        }
    } else {
        (0.0, 0.0)
    };

    // Non-overlapping 1-Tick (20 ms) Spectral Alternation (50..6000 Hz)
    let mut tick_spec_flux = 0.0f32;
    let k_cnt_t = masks.t_k1.saturating_sub(masks.t_k0) + 1;
    if !skip_tick_flux
        && sched.hop <= 2048
        && k_cnt_t >= 2
        && sched.last_aud_f > sched.att_end + 1
        && masks.t_win.len() == sched.hop
    {
        let mut tf_in = masks.fft_tick_flux.make_input_vec();
        let mut tf_out = masks.fft_tick_flux.make_output_vec();
        let mut tf_scr = masks.fft_tick_flux.make_scratch_vec();
        let mut prev_mag: Vec<f32> = Vec::new();
        let mut cur_mag = vec![0.0f32; k_cnt_t];
        let mut prev_f = usize::MAX;
        let mut sum_d = 0.0f32;
        let mut sum_d2 = 0.0f32;
        let mut cnt_p = 0usize;
        let aud_end = sched.last_aud_f.min(n_frames);
        for f in sched.att_end..aud_end {
            if f == sched.gate_f || sched.norm_rms[f] < 0.12 || f * sched.hop + sched.hop > wav.len() {
                continue;
            }
            tf_in.fill(0.0);
            let base = f * sched.hop;
            for i in 0..sched.hop {
                tf_in[i] = wav[base + i] * masks.t_win[i];
            }
            let _ = masks.fft_tick_flux.process_with_scratch(&mut tf_in, &mut tf_out, &mut tf_scr);
            let mut l2_sq = 0.0f32;
            for ki in 0..k_cnt_t {
                let c = tf_out[masks.t_k0 + ki];
                let m = (c.re * c.re + c.im * c.im).sqrt();
                cur_mag[ki] = m;
                l2_sq += m * m;
            }
            let l2 = l2_sq.sqrt();
            if l2 > 1e-7 {
                let inv = 1.0f32 / l2;
                for m in cur_mag.iter_mut() {
                    *m *= inv;
                }
                if prev_f != usize::MAX && f == prev_f + 1 {
                    let mut d2 = 0.0f32;
                    for ki in 0..k_cnt_t {
                        let d = cur_mag[ki] - prev_mag[ki];
                        d2 += d * d;
                    }
                    sum_d += d2.sqrt();
                    sum_d2 += d2;
                    cnt_p += 1;
                }
                if prev_mag.is_empty() {
                    prev_mag = cur_mag.clone();
                } else {
                    prev_mag.copy_from_slice(&cur_mag);
                }
                prev_f = f;
            } else {
                prev_f = usize::MAX;
            }
        }
        if cnt_p > 0 {
            let c_f = cnt_p as f32;
            tick_spec_flux = 0.4 * (sum_d / c_f) + 0.6 * (sum_d2 / c_f).sqrt();
        }
    }

    let (early_acf, sust_acf) = if fast_f1 {
        (0.0f32, 0.0f32)
    } else {
        let acf_gate_s = gate_sec.unwrap_or((sched.gate_f as f64) / PAL_FPS);
        let e_acf_s0 = ((0.020 * sr as f64).round() as usize).min(wav.len());
        let e_acf_s1 = (((acf_gate_s - 0.01).clamp(0.040, 0.140) * sr as f64).round() as usize)
            .min(wav.len())
            .min(e_acf_s0 + 6144);
        let early_acf = compute_acf_window(wav, sr, masks.f0, e_acf_s0, e_acf_s1);

        let su_acf_s1 = ((acf_gate_s * sr as f64).round() as usize).min(wav.len());
        let min_su_len = ((0.060 * sr as f64).round() as usize)
            .max((3.0 * sr as f64 / masks.f0.max(40.0)).ceil() as usize + 64);
        let su_acf_s0 = (sched.sust_s0 * sched.hop)
            .min(su_acf_s1.saturating_sub(min_su_len))
            .max(e_acf_s0.min(su_acf_s1));
        let su_acf_s1_cap = su_acf_s1.min(su_acf_s0 + 6144);
        let sust_acf = compute_acf_window(wav, sr, masks.f0, su_acf_s0, su_acf_s1_cap);
        (early_acf, sust_acf)
    };

    (
        sub_rumble,
        interharm_ratio,
        interharm_peak,
        early_flatness,
        sust_flatness,
        early_band_flatness,
        sust_band_flatness,
        early_crest,
        sust_crest,
        tick_spec_flux,
        early_acf,
        sust_acf,
    )
}

#[allow(clippy::type_complexity)]
fn compute_centroid_and_env_segments(
    wav: &[f32],
    spec_mat: &[f32],
    n_bins: usize,
    sched: &FrameSchedule,
    masks: &FeatureMasks,
) -> (f32, f32, f32, f32, f32, f32, f32, f32, [f32; 15], usize, f32, f32) {
    let n_frames = sched.n_frames;
    let mut centroid_oct = vec![0.0f32; n_frames];
    let f0_f32 = masks.f0 as f32;
    let f0_floor = f0_f32 * 0.8;
    for f in 0..n_frames {
        let row = &spec_mat[f * n_bins..(f + 1) * n_bins];
        let mut fe = 1e-7f32;
        let mut wf = 0.0f32;
        for b in 0..n_bins {
            if masks.valid_f_mask[b] {
                let m = row[b];
                fe += m;
                wf += m * masks.freqs[b];
            }
        }
        let chz = wf / fe;
        centroid_oct[f] = (chz.max(f0_floor) / f0_f32).log2();
    }
    let att_centroid = centroid_oct[..sched.att_end].iter().sum::<f32>() / sched.att_end as f32;
    let early_centroid = if sched.early_end > sched.att_end {
        centroid_oct[sched.att_end..sched.early_end].iter().sum::<f32>()
            / (sched.early_end - sched.att_end) as f32
    } else {
        att_centroid
    };
    let sust_centroid = if sched.gate_f > sched.sust_start {
        let mut num = 0.0f32;
        let mut den = 0.0f32;
        for f in sched.sust_start..sched.gate_f {
            if sched.norm_rms[f] >= 0.03 {
                let w = (sched.norm_rms[f] * sched.norm_rms[f]).max(1e-8);
                num += centroid_oct[f] * w;
                den += w;
            }
        }
        if den > 0.0 {
            num / den
        } else {
            early_centroid
        }
    } else {
        early_centroid
    };
    let centroid_drop = att_centroid - sust_centroid;

    let sust_early_rms = if sched.sust_mid > sched.sust_start {
        sched.norm_rms[sched.sust_start..sched.sust_mid].iter().sum::<f32>()
            / (sched.sust_mid - sched.sust_start) as f32
    } else {
        sched.norm_rms[n_frames - 1]
    };
    let sust_late_rms = if sched.gate_f > sched.sust_mid {
        sched.norm_rms[sched.sust_mid..sched.gate_f].iter().sum::<f32>()
            / (sched.gate_f - sched.sust_mid) as f32
    } else {
        sust_early_rms
    };
    let rel_rms = if sched.rel_mid > sched.gate_f {
        sched.norm_rms[sched.gate_f..sched.rel_mid].iter().sum::<f32>()
            / (sched.rel_mid - sched.gate_f) as f32
    } else {
        0.0
    };
    let rel_late_rms = if n_frames > sched.rel_mid {
        sched.norm_rms[sched.rel_mid..n_frames].iter().sum::<f32>()
            / (n_frames - sched.rel_mid) as f32
    } else {
        0.0
    };

    let mut early_decay_curve = [0.0f32; 15];
    let early_decay_len = sched.gate_f.min(16).saturating_sub(1).min(15);
    early_decay_curve[..early_decay_len]
        .copy_from_slice(&sched.norm_rms[1..1 + early_decay_len]);

    let (raw_rms, raw_peak) = if !wav.is_empty() {
        let mut sum_sq = 0.0f32;
        let mut pk = 0.0f32;
        for &v in wav {
            sum_sq += v * v;
            let av = v.abs();
            if av > pk {
                pk = av;
            }
        }
        ((sum_sq / wav.len() as f32).sqrt(), pk)
    } else {
        (0.0, 0.0)
    };

    (
        att_centroid,
        early_centroid,
        sust_centroid,
        centroid_drop,
        sust_early_rms,
        sust_late_rms,
        rel_rms,
        rel_late_rms,
        early_decay_curve,
        early_decay_len,
        raw_rms,
        raw_peak,
    )
}

#[allow(clippy::type_complexity)]
fn compute_discontinuity_guards(
    wav: &[f32],
    sr: u32,
    gate_sec: Option<f64>,
    spec_pow: &[f32],
    norm_erb_mat: &[[f32; 24]],
    sched: &FrameSchedule,
    masks: &FeatureMasks,
) -> (f32, f32, f32, f32, f32, f32, f32, f32, f32, f32, f32, f32) {
    let n_frames = sched.n_frames;
    let n_bins = masks.n_bins;
    let hop_20 = (sr / 50).max(1) as usize;
    let gate_s = gate_sec.unwrap_or((sched.gate_f as f64) / PAL_FPS);
    let i0_20 = ((0.015 * sr as f64).round() as usize).min(wav.len());
    let i1_20 = if sched.last_aud_f > 0 {
        ((sched.last_aud_f + 1) * sched.hop).min(wav.len())
    } else {
        0
    };
    let gate_samp = (gate_s * sr as f64).round() as usize;
    let gate_knee_bin = if gate_samp >= i0_20 {
        Some((gate_samp - i0_20) / hop_20)
    } else {
        None
    };

    let mut max_interior_spike = 0.0f32;
    let mut max_interior_step = 0.0f32;
    let mut mean_interior_step = 0.0f32;
    let mut max_interior_rms_dropout = 0.0f32;
    if i1_20 > i0_20 {
        let n_20 = (i1_20 - i0_20) / hop_20;
        if n_20 >= 3 {
            let mut env20 = Vec::with_capacity(n_20);
            for k in 0..n_20 {
                let a = i0_20 + k * hop_20;
                let mut sq = 0.0f32;
                for &v in &wav[a..a + hop_20] {
                    sq += v * v;
                }
                env20.push((sq / hop_20 as f32 + 1e-10).sqrt());
            }
            let max_env20 = env20.iter().copied().fold(0.0f32, f32::max);
            let p90_20 = percentile_active(&env20, 90, 100, 0.05)
                .max(max_env20 * 0.25)
                .max(1e-6);
            for i in 1..(n_20 - 1) {
                let sp = (env20[i] - 0.5 * (env20[i - 1] + env20[i + 1])).max(0.0) / p90_20;
                if sp > max_interior_spike {
                    max_interior_spike = sp;
                }
            }
            let mut step_sum = 0.0f32;
            let mut step_cnt = 0usize;
            for i in 1..n_20 {
                if let Some(kb) = gate_knee_bin {
                    if i == kb || i == kb + 1 {
                        continue;
                    }
                }
                let st = (env20[i] - env20[i - 1]).abs() / p90_20;
                if st > max_interior_step {
                    max_interior_step = st;
                }
                step_sum += st;
                step_cnt += 1;
            }
            if step_cnt > 0 {
                mean_interior_step = step_sum / step_cnt as f32;
            }
            if let Some(kb) = gate_knee_bin {
                let gate_end = kb.min(n_20);
                let min_bridge = 0.12 * p90_20;
                for i in 1..gate_end {
                    if i + 1 < gate_end {
                        let bridge1 = env20[i - 1].min(env20[i + 1]);
                        if bridge1 >= min_bridge && bridge1 > env20[i] {
                            let dip = bridge1 - env20[i];
                            let dip_frac = (dip / bridge1).clamp(0.0, 1.0);
                            let sc = (dip / p90_20) * dip_frac * dip_frac;
                            if sc > max_interior_rms_dropout {
                                max_interior_rms_dropout = sc;
                            }
                        }
                    }
                    if i + 2 < gate_end {
                        let bridge2 = env20[i - 1].min(env20[i + 2]);
                        let cur2 = env20[i].max(env20[i + 1]);
                        if bridge2 >= min_bridge && bridge2 > cur2 {
                            let dip = bridge2 - cur2;
                            let dip_frac = (dip / bridge2).clamp(0.0, 1.0);
                            let sc = (dip / p90_20) * dip_frac * dip_frac;
                            if sc > max_interior_rms_dropout {
                                max_interior_rms_dropout = sc;
                            }
                        }
                    }
                }
            }
        }
    }

    let spec_f0 = 1usize.min(sched.gate_f);
    let spec_f1 = n_frames;
    let mut max_interior_spec_jump = 0.0f32;
    let mut max_interior_hf_erb_burst = 0.0f32;
    let mut max_interior_full_erb_burst = 0.0f32;
    let mut max_interior_erb_notch = 0.0f32;
    let mut max_interior_up_erb_jump = 0.0f32;
    let mut max_interior_dc_thump = 0.0f32;
    if spec_f1 > spec_f0 + 1 {
        let dc_max_hz = masks.dc_max_hz;
        let mut dc_ratio = vec![0.0f32; spec_f1 + 1];
        for f in 0..=spec_f1.min(n_frames - 1) {
            let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
            let mut tot = 1e-9f32;
            let mut sub_p = 0.0f32;
            for b in 0..n_bins {
                let p = row[b];
                tot += p;
                if masks.freqs[b] <= dc_max_hz {
                    sub_p += p;
                }
            }
            dc_ratio[f] = sub_p / tot;
        }

        for f in (spec_f0 + 1)..spec_f1 {
            if sched.norm_rms[f - 1] >= 0.05 && sched.norm_rms[f] >= 0.05 {
                if f != sched.gate_f {
                    let mut diffs = [0.0f32; 24];
                    let mut l1 = 0.0f32;
                    for b in 0..24 {
                        let d = (norm_erb_mat[f][b] - norm_erb_mat[f - 1][b]).abs();
                        diffs[b] = d;
                        l1 += d;
                    }
                    let avg_l1 = l1 / 24.0;
                    diffs.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
                    let top6_l1 = diffs[18..24].iter().sum::<f32>() / 6.0;
                    let spec_jump = 0.4 * avg_l1 + 0.6 * top6_l1;
                    if spec_jump > max_interior_spec_jump {
                        max_interior_spec_jump = spec_jump;
                    }
                }

                let has_f2 = f >= spec_f0 + 2 && sched.norm_rms[f - 2] >= 0.05;
                let mut up_diffs = [0.0f32; 18];
                let mut up_sum = 0.0f32;
                for (bi, slot) in up_diffs.iter_mut().enumerate() {
                    let b = 6 + bi;
                    let u1 = (norm_erb_mat[f][b] - norm_erb_mat[f - 1][b]).max(0.0);
                    let u2 = if has_f2 {
                        (norm_erb_mat[f][b] - norm_erb_mat[f - 2][b]).max(0.0)
                    } else {
                        0.0
                    };
                    let u = u1.max(0.85 * u2);
                    *slot = u;
                    up_sum += u;
                }
                let avg_up = up_sum / 18.0;
                up_diffs.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
                let top6_up = up_diffs[12..18].iter().sum::<f32>() / 6.0;
                let up_jump = 0.4 * avg_up + 0.6 * top6_up;
                if up_jump > max_interior_up_erb_jump {
                    max_interior_up_erb_jump = up_jump;
                }

                let dc_j1 = (dc_ratio[f] - dc_ratio[f - 1]).max(0.0);
                if dc_j1 > max_interior_dc_thump {
                    max_interior_dc_thump = dc_j1;
                }

                if f + 1 < spec_f1 && sched.norm_rms[f + 1] >= 0.05 {
                    let mut hf_spike = 0.0f32;
                    let mut full_spike = 0.0f32;
                    let mut notch_sum = 0.0f32;
                    for b in 0..24 {
                        let prev_b = norm_erb_mat[f - 1][b];
                        let next_b = norm_erb_mat[f + 1][b];
                        let cur_b = norm_erb_mat[f][b];
                        let nb = 0.5 * (prev_b + next_b);
                        let diff = cur_b - nb;
                        full_spike += diff.abs() * ERB_CONSTS.error_weights[b];
                        if b >= 12 {
                            hf_spike += diff.max(0.0);
                        }
                        let bridge = prev_b.min(next_b);
                        notch_sum += (bridge - cur_b).max(0.0);
                    }
                    let avg_hf_spike = hf_spike / 12.0;
                    let avg_notch = notch_sum / 24.0;
                    if avg_hf_spike > max_interior_hf_erb_burst {
                        max_interior_hf_erb_burst = avg_hf_spike;
                    }
                    if full_spike > max_interior_full_erb_burst {
                        max_interior_full_erb_burst = full_spike;
                    }
                    if avg_notch > max_interior_erb_notch {
                        max_interior_erb_notch = avg_notch;
                    }
                    let dc_s2 = (dc_ratio[f] - 0.5 * (dc_ratio[f - 1] + dc_ratio[f + 1])).max(0.0);
                    if dc_s2 > max_interior_dc_thump {
                        max_interior_dc_thump = dc_s2;
                    }
                }
            }
        }
    }

    // 10 ms pitch/SR-invariant 2nd-difference RMS + sample-peak click detector
    let hop_10 = (sr / 100).max(4) as usize;
    let d2_step = ((sr as f64 / 11025.0).round() as usize).max(1);
    let mut max_interior_hf_burst = 0.0f32;
    let mut max_interior_sample_click = 0.0f32;
    if i1_20 > i0_20 + hop_10 * 3 {
        let n_10 = (i1_20 - i0_20) / hop_10;
        let mut d2_env = Vec::with_capacity(n_10);
        let mut d2_peak = Vec::with_capacity(n_10);
        for k in 0..n_10 {
            let a = (i0_20 + k * hop_10).max(2 * d2_step);
            let b_end = (a + hop_10).min(wav.len());
            if b_end <= a {
                d2_env.push(0.0);
                d2_peak.push(0.0);
                continue;
            }
            let mut sq = 0.0f32;
            let mut pk = 0.0f32;
            for i in a..b_end {
                let d2 = wav[i] - 2.0 * wav[i - d2_step] + wav[i - 2 * d2_step];
                sq += d2 * d2;
                let ad = d2.abs();
                if ad > pk {
                    pk = ad;
                }
            }
            d2_env.push((sq / (b_end - a) as f32 + 1e-11).sqrt());
            d2_peak.push(pk);
        }
        let d2_med = percentile_active(&d2_env, 50, 100, 0.05).max(1e-6);
        let d2_p95 = percentile_active(&d2_env, 95, 100, 0.05).max(d2_med);
        if d2_p95 > 1e-5 {
            for k in 1..(d2_env.len().saturating_sub(1)) {
                let nb = 0.5 * (d2_env[k - 1] + d2_env[k + 1]).max(d2_med * 0.20);
                let burst = (d2_env[k] - nb).max(0.0) / d2_med;
                if burst > max_interior_hf_burst {
                    max_interior_hf_burst = burst;
                }
            }
        }
        let d2pk_med = percentile_active(&d2_peak, 50, 100, 0.05).max(1e-6);
        let d2pk_p95 = percentile_active(&d2_peak, 95, 100, 0.05).max(d2pk_med);
        if d2pk_p95 > 1e-5 {
            for k in 1..(d2_peak.len().saturating_sub(1)) {
                let nb = 0.5 * (d2_peak[k - 1] + d2_peak[k + 1]).max(d2pk_med * 0.20);
                let cburst = (d2_peak[k] - nb).max(0.0) / d2pk_med;
                if cburst > max_interior_sample_click {
                    max_interior_sample_click = cburst;
                }
            }
        }
    }

    (
        max_interior_spike,
        max_interior_step,
        mean_interior_step,
        max_interior_rms_dropout,
        max_interior_spec_jump,
        max_interior_hf_erb_burst,
        max_interior_full_erb_burst,
        max_interior_up_erb_jump,
        max_interior_hf_burst,
        max_interior_sample_click,
        max_interior_dc_thump,
        max_interior_erb_notch,
    )
}

#[inline]
fn comb_band_peak(row: &[f32], fc: f64, df_hz: f64, nyq_hz: f64, n_bins: usize) -> f32 {
    if fc >= nyq_hz || fc < 30.0 {
        return 0.0;
    }
    let bw = (fc * 0.035).max(df_hz * 0.65);
    let b0 = (((fc - bw) / df_hz).floor() as isize).max(1) as usize;
    let b1 = (((fc + bw) / df_hz).ceil() as isize).min((n_bins - 1) as isize) as usize;
    let mut pk = 0.0f32;
    for &val in &row[b0..=b1] {
        if val > pk {
            pk = val;
        }
    }
    pk
}

fn compute_chroma_and_pitch_tracking(
    spec_pow: &[f32],
    sr: u32,
    sched: &FrameSchedule,
    masks: &FeatureMasks,
    is_ref: bool,
    pitch_static: bool,
) -> ([f32; 12], [f32; 48], f32, f32, f32) {
    let n_bins = masks.n_bins;
    let df_hz = sr as f64 / masks.fft_len as f64;
    let nyq_hz = sr as f64 * 0.45;
    let f0 = masks.f0;

    let mut chroma_vec = [0.0f32; 12];
    let mut sust_fine_spec = [0.0f32; 48];
    let mut tonal_pitch_st = 0.0f32;
    let mut tonal_strength = 0.0f32;
    if sched.sust_s1 > sched.sust_s0 && f0 >= 40.0 {
        let mut mean_pow = vec![0.0f32; n_bins];
        let mut active_cnt = 0usize;
        for f in sched.sust_s0..sched.sust_s1 {
            if sched.norm_rms[f] >= 0.05 {
                let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
                for b in 0..n_bins {
                    mean_pow[b] += row[b];
                }
                active_cnt += 1;
            }
        }
        if active_cnt > 0 {
            let mut chroma_raw = [0.0f64; 12];
            for b in 1..n_bins {
                let (cls, w_sal) = masks.bin_to_chroma[b];
                if cls < 12 {
                    chroma_raw[cls as usize] += (mean_pow[b].max(0.0) as f64).sqrt() * (w_sal as f64);
                }
            }
            let c_norm = chroma_raw.iter().map(|&v| v * v).sum::<f64>().sqrt();
            if c_norm > 1e-9 {
                for i in 0..12 {
                    chroma_vec[i] = (chroma_raw[i] / c_norm) as f32;
                }
            }

            let tot_p: f32 = mean_pow.iter().sum();
            if tot_p > 1e-10 {
                let mut fine_bins_pow = [0.0f64; 48];
                for b in 1..n_bins {
                    let bi = masks.bin_to_fine48[b];
                    if bi >= 0 {
                        fine_bins_pow[bi as usize] += mean_pow[b].max(0.0) as f64;
                    }
                }
                let tot_p64 = (tot_p as f64).max(1e-12);
                for bi in 0..48 {
                    let db = (10.0 * (fine_bins_pow[bi] / tot_p64).max(1e-6).log10()).clamp(-50.0, 0.0);
                    sust_fine_spec[bi] = (db / 50.0 + 1.0) as f32;
                }
                if is_ref {
                    let mut best_score = 0.0f32;
                    let mut best_st = 0.0f32;
                    for q in -20i32..=104i32 {
                        let st = (q as f64) * 0.25;
                        let fc = f0 * 2.0f64.powf(st / 12.0);
                        if fc < 45.0 || fc * 2.0 >= nyq_hz {
                            continue;
                        }
                        let h1 = comb_band_peak(&mean_pow, fc, df_hz, nyq_hz, n_bins);
                        let h2 = comb_band_peak(&mean_pow, 2.0 * fc, df_hz, nyq_hz, n_bins);
                        let h3 = comb_band_peak(&mean_pow, 3.0 * fc, df_hz, nyq_hz, n_bins);
                        let h4 = comb_band_peak(&mean_pow, 4.0 * fc, df_hz, nyq_hz, n_bins);
                        let base_w = if st.abs() <= 0.50 { 1.15 } else { 1.0 };
                        let score = base_w * (h1 + 0.70 * h2 + 0.50 * h3 + 0.35 * h4) / tot_p;
                        if score > best_score {
                            best_score = score;
                            best_st = st as f32;
                        }
                    }
                    tonal_pitch_st = best_st;
                    tonal_strength = best_score.clamp(0.0, 1.0);
                }
            }
        }
    }

    // Time-resolved attack & early-sustain pitch deviation (2nd-largest tonal frame deviation)
    let mut early_pitch_dev_st = 0.0f32;
    let early_pitch_end = (sched.early_end + 4).max(12).min(sched.gate_f).min(sched.n_frames);
    if !pitch_static && early_pitch_end > 2 && f0 >= 40.0 {
        let mut top1_dev = 0.0f32;
        let mut top2_dev = 0.0f32;
        for f in 1..early_pitch_end {
            if sched.norm_rms[f] < 0.08 {
                continue;
            }
            let row = &spec_pow[f * n_bins..(f + 1) * n_bins];
            let tot_p: f32 = row.iter().sum();
            if tot_p <= 1e-10 {
                continue;
            }
            let mut best_score = 0.0f32;
            let mut best_st = 0.0f32;
            for (idx, &ratio) in EARLY_PITCH_RATIO_LUT.iter().enumerate() {
                let q = -24 + idx as i32;
                let st = (q as f64) * 0.5;
                let fc = f0 * ratio;
                if fc < 45.0 || fc * 2.0 >= nyq_hz {
                    continue;
                }
                let h1 = comb_band_peak(row, fc, df_hz, nyq_hz, n_bins);
                let h2 = comb_band_peak(row, 2.0 * fc, df_hz, nyq_hz, n_bins);
                let h3 = comb_band_peak(row, 3.0 * fc, df_hz, nyq_hz, n_bins);
                let h4 = comb_band_peak(row, 4.0 * fc, df_hz, nyq_hz, n_bins);
                let base_w = if st.abs() <= 0.50 { 1.15 } else { 1.0 };
                let score = base_w * (h1 + 0.70 * h2 + 0.50 * h3 + 0.35 * h4) / tot_p;
                if score > best_score {
                    best_score = score;
                    best_st = st as f32;
                }
            }
            if best_score >= 0.35 {
                let d = best_st.abs();
                if d >= top1_dev {
                    top2_dev = top1_dev;
                    top1_dev = d;
                } else if d > top2_dev {
                    top2_dev = d;
                }
            }
        }
        early_pitch_dev_st = top2_dev;
    }

    (chroma_vec, sust_fine_spec, tonal_pitch_st, tonal_strength, early_pitch_dev_st)
}
