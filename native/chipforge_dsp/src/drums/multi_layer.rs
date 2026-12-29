use super::*;

fn render_drum_wav_for_gate_detuned(
    g: &SidGenome,
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_sec: f64,
    detune_cents: f32,
    n_target: usize,
    renderer: &FastGt2SidRenderer,
) -> Vec<f32> {
    let target_sec = n_target as f64 / (renderer.sr as f64);
    let aa_decim = renderer.sr >= 44100;
    let (dry, n_frames, has_t0, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
        g,
        eff_pitch,
        gate_sec,
        1.0,
        1,
        true,
        detune_cents,
        aa_decim,
        Some(target_sec + 0.025),
    );
    let mut wav = renderer.apply_filter_to_dry_ex(
        &dry,
        n_frames,
        has_t0,
        filter,
        g.role_ch,
        true,
        aa_decim,
        eff_pitch,
    );
    if wav.len() > n_target {
        wav.truncate(n_target);
    } else if wav.len() < n_target {
        wav.resize(n_target, 0.0);
    }
    wav
}

#[inline]
pub(super) fn render_drum_wav_for_gate(
    g: &SidGenome,
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_sec: f64,
    n_target: usize,
    renderer: &FastGt2SidRenderer,
) -> Vec<f32> {
    render_drum_wav_for_gate_detuned(g, filter, eff_pitch, gate_sec, 0.0, n_target, renderer)
}

/// Exact GT2/engine ceiling for `sid_model::with_silent_delay`:
/// 1 leading `0xE0` gate-off row + up to 3 wait rows (`0x0F` = 16 frames each) = `49` frames.
const MAX_SILENT_DELAY_FRAMES: u8 = 49;

pub(super) fn detect_drum_signal_delay_frames(ref_wav: &[f32], sr: u32, multispeed: i32) -> Vec<u8> {
    let mut delays: Vec<u8> = vec![1, 2, 3];
    if ref_wav.is_empty() || sr < 4000 {
        return delays;
    }
    let hop = ((0.010 * (sr as f64)).round() as usize).max(1);
    let n_frames = ref_wav.len() / hop;
    if n_frames < 10 {
        return delays;
    }
    let scan_frames = n_frames.min(120);
    let mut rms = Vec::with_capacity(scan_frames);
    let mut global_peak = 0.0f32;
    let mut global_peak_idx = 0usize;
    for f in 0..scan_frames {
        let start = f * hop;
        let end = (start + hop).min(ref_wav.len());
        let sum_sq: f64 = ref_wav[start..end].iter().map(|&v| (v as f64) * (v as f64)).sum();
        let val = (sum_sq / ((end - start).max(1) as f64)).sqrt() as f32;
        if val > global_peak {
            global_peak = val;
            global_peak_idx = f;
        }
        rms.push(val);
    }
    if global_peak <= 1e-5 {
        return delays;
    }
    let early_end = scan_frames.min(5);
    let mut peak_idx = 0usize;
    let mut early_peak = 0.0f32;
    for (f, &v) in rms[..early_end].iter().enumerate() {
        if v > early_peak {
            early_peak = v;
            peak_idx = f;
        }
    }
    // Expand search up to ~800 ms (80 x 10 ms hops), clamped cleanly to GT2 MAX_SILENT_DELAY_FRAMES.
    let search_end = (scan_frames - 1).min(81);
    if search_end <= 6 {
        return delays;
    }
    // Multispeed 0 encodes 0.5x (25 Hz) in FastGt2SidRenderer.
    let ms = if multispeed <= 0 { 0.5f32 } else { multispeed as f32 };
    let to_df = |f: usize| -> u8 {
        ((f as f32) * 0.5 * ms)
            .round()
            .clamp(1.0, MAX_SILENT_DELAY_FRAMES as f32) as u8
    };

    let mut cands: Vec<(f32, u8)> = Vec::new();

    // A. Delayed swell onset & peak (quiet early lead-in, e.g. Bell Tree / Reverse Swell)
    if early_peak < 0.40 * global_peak {
        if let Some(onset_f) = (6..=search_end).find(|&f| rms[f] >= 0.25 * global_peak) {
            cands.push((global_peak * 0.95, to_df(onset_f)));
        }
        if (6..=search_end).contains(&global_peak_idx) {
            cands.push((global_peak, to_df(global_peak_idx)));
        }
        for f in 6..search_end {
            let cur = rms[f];
            if cur >= rms[f - 1] && cur >= rms[f + 1] && cur >= 0.25 * global_peak {
                cands.push((cur, to_df(f)));
            }
        }
    }

    // B. Secondary re-attack peaks after an initial attack (flams / double-strikes / chime bursts)
    let search_start = (peak_idx + 2).max(6);
    if search_start < search_end {
        let ref_peak = early_peak.max(global_peak * 0.25);
        let mut pre_dip = rms[peak_idx];
        for &v in &rms[(peak_idx + 1)..search_start] {
            pre_dip = pre_dip.min(v);
        }
        for f in search_start..search_end {
            pre_dip = pre_dip.min(rms[f - 1]);
            let cur = rms[f];
            if cur >= rms[f - 1]
                && cur >= rms[f + 1]
                && cur >= 0.25 * ref_peak
                && cur >= 1.35 * pre_dip.max(1e-6)
            {
                cands.push((cur, to_df(f)));
            }
        }
    }

    cands.sort_by(|a, b| b.0.total_cmp(&a.0));
    let mut added = 0usize;
    for (_, df) in cands {
        if !delays.contains(&df) {
            delays.push(df);
            added += 1;
            if added >= 6 {
                break;
            }
        }
    }
    delays
}

fn eval_2sid_layer2_loss_opt(
    y1_long: &[f32],
    y1_short: Option<&[f32]>,
    y2_long: &[f32],
    y2_short: Option<&[f32]>,
    vol2: u8,
    ref_feat: &DrumAudioFeatures,
    sr: u32,
) -> f32 {
    let m_long = mix_fixed_and_layer_vol(y1_long, 1.0, y2_long, vol2);
    let f_long = compute_drum_audio_features(&m_long, sr);
    let l_long = compute_drum_patch_loss(ref_feat, &f_long, None);
    if y1_short.is_none() && y2_short.is_none() {
        return l_long;
    }
    let y1_s = y1_short.unwrap_or(y1_long);
    let y2_s = y2_short.unwrap_or(y2_long);
    let m_short = mix_fixed_and_layer_vol(y1_s, 1.0, y2_s, vol2);
    let f_short = compute_drum_audio_features(&m_short, sr);
    DRUM_GATE_LONG_W * l_long + DRUM_GATE_SHORT_W * compute_drum_patch_loss(ref_feat, &f_short, None)
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_cross_sid_2v(
    ref_wav: &[f32],
    sample: &NoteSample,
    seed_genome: &SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Drum2SidResult {
    let sr = sample_rate.max(8000);
    let ref_feat = compute_drum_audio_features(ref_wav, sr);
    let (_dry_g, _dry_l, g1, f1, _init_l, _loss_1v) = optimize_drum_patch_core(
        ref_wav,
        sample,
        seed_genome,
        iterations,
        task_seed,
        sr,
        is_6581,
        multispeed,
        true,
        Some(&ref_feat),
    );
    optimize_drum_cross_sid_2v_from_1v(
        ref_wav,
        sample,
        (g1, f1),
        DrumCrossSidSearchCfg {
            iterations,
            task_seed,
            sample_rate: sr,
            is_6581,
            multispeed,
        },
        Some(&ref_feat),
    )
}

#[allow(clippy::too_many_arguments)]
fn polish_drum_layer_filter_dry_cached(
    g: &SidGenome,
    f: &mut FilterSpec,
    best_loss: &mut f32,
    detune_cents: f32,
    eff_pitch: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
    res_grid: Option<&[u8]>,
    score_fn: impl Fn(&[f32], Option<&[f32]>) -> f32 + Sync,
) {
    if f.filt_enabled == 0 {
        return;
    }
    let target_sec_sc = n_target as f64 / (renderer.sr as f64);
    let g_same = drum_dual_gate_identical(g, gate_long, gate_short);
    let (d_l, nf_l, t0_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
        g, eff_pitch, gate_long, 1.0, 1, true, detune_cents, aa_decim, Some(target_sec_sc + 0.025),
    );
    let (d_s, nf_s, t0_s, _) = if g_same {
        (Vec::new(), 0, false, 0.0)
    } else {
        renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            g, eff_pitch, gate_short, 1.0, 1, true, detune_cents, aa_decim, Some(target_sec_sc + 0.025),
        )
    };
    let eval_cached = |cf: &FilterSpec| -> f32 {
        let cf_opt = active_filter_opt(cf);
        let mut yl = renderer.apply_filter_to_dry_ex(&d_l, nf_l, t0_l, cf_opt, g.role_ch, true, aa_decim, eff_pitch);
        if yl.len() > n_target { yl.truncate(n_target); } else if yl.len() < n_target { yl.resize(n_target, 0.0); }
        let ys_opt = if g_same {
            None
        } else {
            let mut ys = renderer.apply_filter_to_dry_ex(&d_s, nf_s, t0_s, cf_opt, g.role_ch, true, aa_decim, eff_pitch);
            if ys.len() > n_target { ys.truncate(n_target); } else if ys.len() < n_target { ys.resize(n_target, 0.0); }
            Some(ys)
        };
        score_fn(&yl, ys_opt.as_deref())
    };
    let eval_batch = |cands: &[FilterSpec]| -> Vec<f32> {
        if use_par { cands.par_iter().map(eval_cached).collect() } else { cands.iter().map(eval_cached).collect() }
    };
    let mode_cands: Vec<FilterSpec> = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0]
        .iter()
        .filter(|&&m| m != f.filt_mode)
        .map(|&m| { let mut tf = *f; tf.filt_mode = m; sanitize_drum_filter(&mut tf); tf })
        .collect();
    for (lv, tf) in eval_batch(&mode_cands).into_iter().zip(mode_cands) {
        if lv < *best_loss { *best_loss = lv; *f = tf; }
    }
    for step in [16i32, 8, 4] {
        let cut_cands: Vec<FilterSpec> = [-1i32, 1]
            .iter()
            .filter_map(|&k| {
                let mut tf = *f;
                tf.filt_cutoff = ((tf.filt_cutoff as i32) + k * step).clamp(0x04, 0xFF) as u8;
                sanitize_drum_filter(&mut tf);
                (tf != *f).then_some(tf)
            })
            .collect();
        if !cut_cands.is_empty() {
            for (lv, tf) in eval_batch(&cut_cands).into_iter().zip(cut_cands) {
                if lv < *best_loss { *best_loss = lv; *f = tf; }
            }
        }
    }
    if let Some(grid) = res_grid {
        let res_cands: Vec<FilterSpec> = grid
            .iter()
            .copied()
            .filter(|&r| r != f.filt_res)
            .map(|r| { let mut tf = *f; tf.filt_res = r; sanitize_drum_filter(&mut tf); tf })
            .collect();
        if !res_cands.is_empty() {
            for (lv, tf) in eval_batch(&res_cands).into_iter().zip(res_cands) {
                if lv < *best_loss { *best_loss = lv; *f = tf; }
            }
        }
    }
}

type DrumL2SeedGroup = (SidGenome, f32, Vec<FilterSpec>);

#[allow(clippy::too_many_arguments)]
pub(super) fn build_drum_l2_seed_groups(
    g1: &SidGenome,
    ref_wav: &[f32],
    y1_long: &[f32],
    sr: u32,
    dur_sec: f64,
    eff_pitch: i32,
    ms: i32,
    gt_hr: u8,
    c_note: i32,
    is_6581: bool,
) -> (Vec<DrumL2SeedGroup>, Vec<u8>) {
    let mut g2_pool: Vec<(SidGenome, f32, Vec<FilterSpec>)> = Vec::new();
    let mut seen_g2: HashSet<(DrumBaseKey, i32)> = HashSet::new();

    let mut add_g2_group_detuned = |mut g: SidGenome, det_cents: f32, filters: Vec<FilterSpec>| {
        sanitize_drum_genome(&mut g, eff_pitch, ms);
        let det_q = (det_cents.clamp(-50.0, 50.0) * 10.0).round() as i32;
        if seen_g2.insert((drum_base_key(&g), det_q)) {
            g2_pool.push((g, det_cents.clamp(-50.0, 50.0), filters));
        }
    };
    let mut add_g2_group = |g: SidGenome, filters: Vec<FilterSpec>| {
        add_g2_group_detuned(g, 0.0, filters);
    };

    let noise_filters = vec![
        FilterSpec::default(),
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x1E, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x2E, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x30, filt_res: 2, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x68, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0xB8, filt_res: 10, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x38, filt_res: 3, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x64, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x90, filt_res: 2, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xE0, filt_cutoff: 0x88, filt_res: 8, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xD0, filt_cutoff: 0x60, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x40, filt_res: 6, filt_voice_mask: 0x07, filt_env_start: 0xB0, filt_env_ticks: 8, filt_env_step: -14, ..Default::default() },
    ];
    let click_filters = vec![
        FilterSpec::default(),
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x30, filt_res: 3, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x58, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x88, filt_res: 2, filt_voice_mask: 0x07, ..Default::default() },
    ];
    let tonal_filters = vec![
        FilterSpec::default(),
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x1C, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x40, filt_res: 3, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x78, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x30, filt_res: 5, filt_voice_mask: 0x07, filt_env_start: 0x98, filt_env_ticks: 8, filt_env_step: -12, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x38, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x64, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xB0, filt_cutoff: 0x4C, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() },
    ];

    // Seed Group A: Broadband Noise (snare wires, hi-hat/clap sizzle)
    for &n_note in &[0xD0u8, 0xD8, 0xDF] {
        for &(ad_v, sr_v) in &[(0x04u8, 0x04u8), (0x07, 0x07), (0x0A, 0x3A)] {
            add_g2_group(
                make_drum_genome(&[(0x81, n_note)], 0x0400, -1, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms),
                noise_filters.clone(),
            );
        }
    }

    // Seed Group B: Short transient click (kick beater click, woodblock attack)
    for &(w_c, n_c) in &[(0x81u8, 0xD2u8), (0x41, 0xB8), (0x81, 0xC4)] {
        for &(ad_v, sr_v) in &[(0x02u8, 0x02u8), (0x04, 0x04)] {
            add_g2_group(
                make_drum_genome(&[(w_c, n_c)], 0x0400, -1, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms),
                click_filters.clone(),
            );
        }
    }

    // Seed Group C: Tonal / Metallic body at eff_pitch offsets and g1 tonal pitch offsets
    let mut tonal_notes: Vec<u8> = Vec::new();
    for &off in &[0i32, -12, 7, 12] {
        let an = 0x80 | ((c_note + off).clamp(6, 95) as u8);
        if !tonal_notes.contains(&an) {
            tonal_notes.push(an);
        }
    }
    let g1_tonal = (0..(g1.wt_len as usize).min(8))
        .find(|&i| (0x10..0xF0).contains(&g1.wt_wave[i]) && (g1.wt_wave[i] & 0xF0) != 0x80 && g1.wt_note[i] != 0x80)
        .map(|i| g1.wt_note[i]);
    if let Some(nb1) = g1_tonal {
        let base1 = if nb1 > 0x80 { (nb1 & 0x7F) as i32 } else { c_note + nb1 as i32 };
        for &off in &[0i32, -12, 7, 12] {
            let an = 0x80 | ((base1 + off).clamp(6, 95) as u8);
            if !tonal_notes.contains(&an) {
                tonal_notes.push(an);
            }
        }
    }
    for &extra in &[0xAAu8, 0xBA] {
        if !tonal_notes.contains(&extra) {
            tonal_notes.push(extra);
        }
    }

    for &tn in &tonal_notes {
        for &(w_t, rm_r) in &[(0x11u8, 1.498f32), (0x41, 1.498), (0x31, 1.498), (0x51, 1.498)] {
            for &(ad_v, sr_v) in &[(0x05u8, 0x05u8), (0x08, 0x08), (0x09, 0x59)] {
                add_g2_group(
                    make_drum_genome(&[(w_t, tn)], 0x0500, -1, ad_v, sr_v, gt_hr, rm_r, eff_pitch, ms),
                    tonal_filters.clone(),
                );
            }
        }
        // Multi-row L2 seeds: Pitch-Drop shell & Transient->Body & 0xF6 decay knee
        let d1_l2 = if ms == 0 { 1u8 } else { (ms.max(1) as u8).min(15) };
        let hi_n = 0x80 | (((tn & 0x7F) as i32 + 9).clamp(12, 95) as u8);
        add_g2_group(
            make_drum_genome(
                &[(0x11, hi_n), (0xF2, 48), (d1_l2, 0x80), (0xF1, 0x00)],
                0x0400, -1, 0x05, 0x06, gt_hr, 1.498, eff_pitch, ms,
            ),
            tonal_filters.clone(),
        );
        add_g2_group(
            make_drum_genome(
                &[(0x81, 0xCE), (0x11, tn)],
                0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms,
            ),
            tonal_filters.clone(),
        );
        add_g2_group(
            make_drum_genome(
                &[(0x11, tn), (d1_l2, 0x80), (0xF6, 0x16)],
                0x0400, -1, 0x02, 0xD3, gt_hr, 1.498, eff_pitch, ms,
            ),
            tonal_filters.clone(),
        );
    }
    // Multi-row L2 noise-shimmer loop seed
    add_g2_group(
        make_drum_genome(&[(0x81, 0xD8), (0x81, 0xDF)], 0x0400, 0, 0x07, 0x08, gt_hr, 1.498, eff_pitch, ms),
        noise_filters.clone(),
    );

    // Seed Group D (v2.3+): Targeted Blue-Island Layer 2 synthesis with 16-bit ±50c micro-detune
    let compass_l1 = compute_drum_diff_compass(ref_wav, y1_long, sr);
    let bi = &compass_l1.blue_island;
    if bi.deficit_db > 3.0 {
        let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };
        let (bi_note, bi_cents) = hz_to_gt2_note_and_cents(bi.f_hz);
        let bi_raw = (bi_note & 0x7F) as i32;
        let bi_cut = hz_to_gt2_cutoff_byte(bi.f_hz, is_6581);
        let bi_filters = vec![
            FilterSpec::default(),
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: bi_cut,
                filt_res: 5,
                filt_voice_mask: 0x07,
                ..Default::default()
            },
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xA0,
                filt_cutoff: bi_cut,
                filt_res: 9,
                filt_voice_mask: 0x07,
                ..Default::default()
            },
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: ((bi_cut as i32) + 12).clamp(cut_floor as i32, 0xFF) as u8,
                filt_res: 4,
                filt_voice_mask: 0x07,
                ..Default::default()
            },
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: ((bi_cut as i32) - 12).clamp(cut_floor as i32, 0xFF) as u8,
                filt_res: 3,
                filt_voice_mask: 0x07,
                ..Default::default()
            },
        ];

        let mut bi_adsrs: Vec<(u8, u8)> = if bi.t_start_frac < 0.15 {
            vec![(0x03, 0x04), (0x06, 0x06), (0x09, 0x08)]
        } else {
            vec![(0x07, 0x07), (0x38, 0x08), (0x59, 0x09), (0x79, 0x48)]
        };
        let span_sec = ((bi.t_end_frac - bi.t_start_frac).max(0.10) as f64) * dur_sec;
        if span_sec > 0.35 {
            bi_adsrs.push((0x0A, 0x4A));
        }

        for &off in &[-1i32, 0, 1] {
            let nb = 0x80 | ((bi_raw + off).clamp(6, 95) as u8);
            let det_off = if off == 0 { bi_cents } else { 0.0 };
            for &(w_b, rm_b) in &[
                (0x11u8, 1.498f32),
                (0x41, 1.498),
                (0x21, 1.498),
                (0x51, 1.498),
            ] {
                for &(ad_v, sr_v) in &bi_adsrs {
                    add_g2_group_detuned(
                        make_drum_genome(&[(w_b, nb)], 0x0500, -1, ad_v, sr_v, gt_hr, rm_b, eff_pitch, ms),
                        det_off,
                        bi_filters.clone(),
                    );
                }
            }
        }
        if bi.f_hz > 1400.0 {
            for &n_noise in &[0xD2u8, 0xD8, 0xDF] {
                for &(ad_v, sr_v) in &bi_adsrs {
                    add_g2_group_detuned(
                        make_drum_genome(&[(0x81, n_noise)], 0x0400, -1, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms),
                        0.0,
                        bi_filters.clone(),
                    );
                }
            }
        }
    }


    // Seed Group E: Top-3 Inharmonic Partial Decomposition (PERC81 / metallic bells & triangles)
    let partials = super::seeds::extract_top_inharmonic_partials(ref_wav, sr, 3);
    let cut_floor_p: u8 = if is_6581 { 0x34 } else { 0x04 };
    for p in &partials {
        let (pn, pc) = hz_to_gt2_note_and_cents(p.freq_hz as f32);
        let p_note = 0x80 | (pn & 0x7F).clamp(6, 95);
        let p_cut = hz_to_gt2_cutoff_byte(p.freq_hz as f32, is_6581);
        let p_filters = vec![
            FilterSpec::default(),
            FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: p_cut, filt_res: 8, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: p_cut, filt_res: 12, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: ((p_cut as i32) - 8).clamp(cut_floor_p as i32, 0xFF) as u8, filt_res: 7, filt_voice_mask: 0x07, ..Default::default() },
        ];
        if !tonal_notes.contains(&p_note) {
            tonal_notes.push(p_note);
        }
        // Strictly NO RingMod/Sync bits on CrossSid Layer 2!
        for &(w_p, pw_p) in &[(0x11u8, 0x0400u16), (0x41, 0x0038), (0x51, 0x0048)] {
            for &(ad_v, sr_v) in &[(0x06u8, 0x06u8), (0x09, 0x49)] {
                add_g2_group_detuned(
                    make_drum_genome(&[(w_p, p_note)], pw_p, -1, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms),
                    pc,
                    p_filters.clone(),
                );
            }
        }
        if p.freq_hz > 3800.0 {
            // Above PAL GT2 B-7 (~3849 Hz): narrow needle-pulse harmonics + high-Q BP/HP filtered noise
            for &pw_hi in &[0x0024u16, 0x0038] {
                add_g2_group_detuned(
                    make_drum_genome(&[(0x41, 0xDF)], pw_hi, -1, 0x08, 0x38, gt_hr, 1.498, eff_pitch, ms),
                    0.0,
                    p_filters.clone(),
                );
            }
            add_g2_group_detuned(
                make_drum_genome(&[(0x81, 0xDF)], 0x0400, -1, 0x08, 0x38, gt_hr, 1.498, eff_pitch, ms),
                0.0,
                p_filters,
            );
        }
    }

    // Seed Group F: Delayed / Sustained High Chime Swells (PERC84 class: active_dur > 0.35 s, >= 2 HF peaks)
    let (active_dur_s, onset_s, _crest_s) = super::seeds::compute_drum_active_span_and_crest(ref_wav, sr);
    let hi_partials: Vec<&super::seeds::SpectralPartial> =
        partials.iter().filter(|p| p.freq_hz >= 1200.0).collect();
    if active_dur_s > 0.35 && hi_partials.len() >= 2 {
        let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
        let d_retrig = ((2.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let swell_df = if onset_s > 0.06 {
            ((onset_s * 50.0 * ms_scale).round() as i32).clamp(4, MAX_SILENT_DELAY_FRAMES as i32) as u8
        } else {
            0
        };
        let (hn1, hc1) = hz_to_gt2_note_and_cents(hi_partials[0].freq_hz as f32);
        let (hn2, _hc2) = hz_to_gt2_note_and_cents(hi_partials[1].freq_hz as f32);
        let nh1 = 0x80 | (hn1 & 0x7F).clamp(6, 95);
        let nh2 = 0x80 | (hn2 & 0x7F).clamp(6, 95);
        let ch_cut = hz_to_gt2_cutoff_byte(hi_partials[0].freq_hz as f32, is_6581);
        let ch_filters = vec![
            FilterSpec::default(),
            FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: ((ch_cut as i32) - 10).clamp(cut_floor_p as i32, 0xFF) as u8, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: ch_cut, filt_res: 7, filt_voice_mask: 0x07, ..Default::default() },
        ];
        // Sustained chime envelopes + 0xF5/0xF6 ADSR re-triggers (CrossSid: NO mod bits!)
        let chime_specs: Vec<SidGenome> = vec![
            make_drum_genome(&[(0x11, nh1)], 0x0400, -1, 0x38, 0x39, gt_hr, 1.498, eff_pitch, ms),
            make_drum_genome(&[(0x41, nh1)], 0x0048, -1, 0x58, 0x69, gt_hr, 1.498, eff_pitch, ms),
            make_drum_genome(&[(0x11, nh1), (d_retrig, 0x80), (0xF5, 0x07), (0xF6, 0x58), (0x11, nh2)], 0x0400, -1, 0x09, 0xB9, gt_hr, 1.498, eff_pitch, ms),
            make_drum_genome(&[(0x41, nh1), (d_retrig, 0x80), (0xF6, 0x49), (d_retrig, 0x80), (0xF5, 0x06), (0xF6, 0x38)], 0x0090, -1, 0x08, 0x88, gt_hr, 1.498, eff_pitch, ms),
        ];
        for cg in chime_specs {
            add_g2_group_detuned(cg, hc1, ch_filters.clone());
            if swell_df > 0 {
                let mut dg = crate::sid_model::with_silent_delay(&cg, swell_df);
                sanitize_drum_genome(&mut dg, eff_pitch, ms);
                add_g2_group_detuned(dg, hc1, ch_filters.clone());
            }
        }
    }

    // Seed Group G: Ultra-short 1-2 frame early-GateOff click seeds (PERC33 class)
    for cg in super::seeds::build_early_gateoff_click_seeds(ref_wav, sr, eff_pitch, ms, gt_hr) {
        add_g2_group_detuned(cg, 0.0, click_filters.clone());
    }

    (g2_pool, tonal_notes)
}

#[derive(Clone, Copy)]
struct DrumCrossSidSearchCfg {
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
}

fn optimize_drum_cross_sid_2v_from_1v(
    ref_wav: &[f32],
    sample: &NoteSample,
    layer1: (SidGenome, FilterSpec),
    cfg: DrumCrossSidSearchCfg,
    precomputed_ref_feat: Option<&DrumAudioFeatures>,
) -> Drum2SidResult {
    let (g1, f1) = layer1;
    let DrumCrossSidSearchCfg {
        iterations,
        task_seed,
        sample_rate,
        is_6581,
        multispeed,
    } = cfg;
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let owned_ref_feat;
    let ref_feat = match precomputed_ref_feat {
        Some(rf) => rf,
        None => {
            owned_ref_feat = compute_drum_audio_features(ref_wav, sr);
            &owned_ref_feat
        }
    };
    let eff_pitch = sample.midi_pitch;
    let use_par = should_use_rayon(0);

    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 2.20);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);
    let aa_decim = renderer.sr >= 44100;
    let target_sec = n_target as f64 / (renderer.sr as f64);

    let f1_opt = active_filter_opt(&f1);
    let g1_same_gate = drum_dual_gate_identical(&g1, gate_long, gate_short);
    let y1_long = render_drum_wav_for_gate_detuned(&g1, f1_opt, eff_pitch, gate_long, 0.0, n_target, &renderer);
    let y1_short_opt: Option<Vec<f32>> = if g1_same_gate {
        None
    } else {
        Some(render_drum_wav_for_gate_detuned(&g1, f1_opt, eff_pitch, gate_short, 0.0, n_target, &renderer))
    };
    let loss_1v_audio = if let Some(ref y1s) = y1_short_opt {
        DRUM_GATE_LONG_W
            * compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&y1_long, sr), None)
            + DRUM_GATE_SHORT_W
                * compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(y1s, sr), None)
    } else {
        compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&y1_long, sr), None)
    };
    report_subprogress(SUBSTAGE_CROSS_2V, 5, 1, 1, loss_1v_audio);

    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let c_note = (eff_pitch - 12).clamp(0, 95);
    let (g2_pool, tonal_notes) =
        build_drum_l2_seed_groups(&g1, ref_wav, &y1_long, sr, dur_sec, eff_pitch, ms, gt_hr, c_note, is_6581);
    // Screen all Layer 2 (g2, detune2_cents, f2, vol2) combinations in parallel (dry y2 rendered once per g2)
    let eval_g2_group = |&(ref g2, det2, ref f_list): &(SidGenome, f32, Vec<FilterSpec>)| {
        let g2_same = drum_dual_gate_identical(g2, gate_long, gate_short);
        let (dry_l, nf_l, t0_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            g2,
            eff_pitch,
            gate_long,
            1.0,
            1,
            true,
            det2,
            aa_decim,
            Some(target_sec + 0.025),
        );
        let (dry_s, nf_s, t0_s, _) = if g2_same {
            (Vec::new(), 0, false, 0.0)
        } else {
            renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                g2,
                eff_pitch,
                gate_short,
                1.0,
                1,
                true,
                det2,
                aa_decim,
                Some(target_sec + 0.025),
            )
        };
        let mut best_l = f32::INFINITY;
        let mut best_f = FilterSpec::default();
        let mut best_v = 10u8;
        for fspec in f_list {
            let f_opt = active_filter_opt(fspec);
            let mut y2_l = renderer.apply_filter_to_dry_ex(
                &dry_l, nf_l, t0_l, f_opt, g2.role_ch, true, aa_decim, eff_pitch,
            );
            if y2_l.len() > n_target {
                y2_l.truncate(n_target);
            } else if y2_l.len() < n_target {
                y2_l.resize(n_target, 0.0);
            }
            let y2_s_opt: Option<Vec<f32>> = if g2_same {
                None
            } else {
                let mut y2_s = renderer.apply_filter_to_dry_ex(
                    &dry_s, nf_s, t0_s, f_opt, g2.role_ch, true, aa_decim, eff_pitch,
                );
                if y2_s.len() > n_target {
                    y2_s.truncate(n_target);
                } else if y2_s.len() < n_target {
                    y2_s.resize(n_target, 0.0);
                }
                Some(y2_s)
            };
            for &v2 in &[3u8, 6, 10, 15] {
                let lv = eval_2sid_layer2_loss_opt(
                    &y1_long,
                    y1_short_opt.as_deref(),
                    &y2_l,
                    y2_s_opt.as_deref(),
                    v2,
                    ref_feat,
                    sr,
                );
                if lv < best_l {
                    best_l = lv;
                    best_f = *fspec;
                    best_v = v2;
                }
            }
        }
        (best_l, *g2, det2, best_f, best_v)
    };

    report_subprogress(SUBSTAGE_CROSS_2V, 15, 1, 1, loss_1v_audio);
    let mut ranked_l2: Vec<(f32, SidGenome, f32, FilterSpec, u8)> = if use_par {
        g2_pool.par_iter().map(eval_g2_group).collect()
    } else {
        g2_pool.iter().map(eval_g2_group).collect()
    };
    ranked_l2.sort_by(|a, b| a.0.total_cmp(&b.0));
    let screen_best_2v = ranked_l2.first().map(|x| x.0).unwrap_or(loss_1v_audio).min(loss_1v_audio);
    report_subprogress(SUBSTAGE_CROSS_2V, 50, 1, 1, screen_best_2v);

    let eval_pair_2v = |cand_g2: &SidGenome, det2: f32, cand_f2: &FilterSpec, vol2: u8| {
        let f2_opt = active_filter_opt(cand_f2);
        let y2_l = render_drum_wav_for_gate_detuned(
            cand_g2, f2_opt, eff_pitch, gate_long, det2, n_target, &renderer,
        );
        let y2_s_opt = if drum_dual_gate_identical(cand_g2, gate_long, gate_short) {
            None
        } else {
            Some(render_drum_wav_for_gate_detuned(
                cand_g2, f2_opt, eff_pitch, gate_short, det2, n_target, &renderer,
            ))
        };
        eval_2sid_layer2_loss_opt(
            &y1_long,
            y1_short_opt.as_deref(),
            &y2_l,
            y2_s_opt.as_deref(),
            vol2,
            ref_feat,
            sr,
        )
    };

    let polish_vol2_for_pair = |cand_g2: &SidGenome, det2: f32, cand_f2: &FilterSpec| -> (f32, u8) {
        let f2_opt = active_filter_opt(cand_f2);
        let y2_l = render_drum_wav_for_gate_detuned(
            cand_g2, f2_opt, eff_pitch, gate_long, det2, n_target, &renderer,
        );
        let y2_s_opt = if drum_dual_gate_identical(cand_g2, gate_long, gate_short) {
            None
        } else {
            Some(render_drum_wav_for_gate_detuned(
                cand_g2, f2_opt, eff_pitch, gate_short, det2, n_target, &renderer,
            ))
        };
        let vols: [u8; 15] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        let scores: Vec<(f32, u8)> = if use_par {
            vols.par_iter()
                .map(|&v| {
                    (
                        eval_2sid_layer2_loss_opt(
                            &y1_long,
                            y1_short_opt.as_deref(),
                            &y2_l,
                            y2_s_opt.as_deref(),
                            v,
                            ref_feat,
                            sr,
                        ),
                        v,
                    )
                })
                .collect()
        } else {
            vols.iter()
                .map(|&v| {
                    (
                        eval_2sid_layer2_loss_opt(
                            &y1_long,
                            y1_short_opt.as_deref(),
                            &y2_l,
                            y2_s_opt.as_deref(),
                            v,
                            ref_feat,
                            sr,
                        ),
                        v,
                    )
                })
                .collect()
        };
        scores
            .into_iter()
            .min_by(|a, b| a.0.total_cmp(&b.0))
            .unwrap_or((f32::INFINITY, 10))
    };

    // Coordinate-polish (g2, detune2_cents, f2, vol2) on the top 2 Layer-2 seeds
    let mut best_2v_loss = loss_1v_audio;
    let mut best_g2 = SidGenome::default();
    let mut best_det2 = 0.0f32;
    let mut best_f2 = FilterSpec::default();
    let mut best_vol2 = 0u8;

    for (l2_idx, &(seed_l, seed_g2, seed_det2, seed_f2, seed_v2)) in ranked_l2.iter().take(2).enumerate() {
        let base_p = 55 + l2_idx * 20;
        report_subprogress(SUBSTAGE_CROSS_2V, base_p as u8, 1, 1, best_2v_loss.min(seed_l));
        let mut cg2 = seed_g2;
        let mut cdet2 = seed_det2.clamp(-50.0, 50.0);
        let mut cf2 = seed_f2;
        let mut cv2 = seed_v2;
        let mut cl = seed_l;

        // 1. Polish vol2 (1..=15)
        let (vl, vv) = polish_vol2_for_pair(&cg2, cdet2, &cf2);
        if vl < cl {
            cl = vl;
            cv2 = vv;
        }

        // 2. Polish A (0..=8), D, S, R (skip current values)
        let cur_a = (cg2.ad >> 4) & 0x0F;
        let base_d = cg2.ad & 0x0F;
        let a_cands: Vec<SidGenome> = (0..=8u8)
            .filter(|&a| a != cur_a)
            .map(|a| {
                let mut tg = cg2;
                tg.ad = (a << 4) | base_d;
                tg
            })
            .collect();
        let a_losses: Vec<f32> = if use_par {
            a_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            a_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in a_losses.into_iter().zip(a_cands) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        let base_a = cg2.ad & 0xF0;
        let cur_d = cg2.ad & 0x0F;
        let d_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&d| d != cur_d)
            .map(|d| {
                let mut tg = cg2;
                tg.ad = base_a | d;
                tg
            })
            .collect();
        let d_losses: Vec<f32> = if use_par {
            d_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            d_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in d_losses.into_iter().zip(d_cands) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        let base_r = cg2.sr & 0x0F;
        let cur_s = (cg2.sr >> 4) & 0x0F;
        let s_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&s| s != cur_s)
            .map(|s| {
                let mut tg = cg2;
                tg.sr = (s << 4) | base_r;
                tg
            })
            .collect();
        let s_losses: Vec<f32> = if use_par {
            s_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            s_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in s_losses.into_iter().zip(s_cands) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        let base_s = (cg2.sr >> 4) & 0x0F;
        let cur_r = cg2.sr & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&r| r != cur_r)
            .map(|r| {
                let mut tg = cg2;
                tg.sr = (base_s << 4) | r;
                tg
            })
            .collect();
        let r_losses: Vec<f32> = if use_par {
            r_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            r_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in r_losses.into_iter().zip(r_cands) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        // 3. Polish g2 pitch (semitones)
        let nb0 = cg2.wt_note[0];
        if (0x10..0xF0).contains(&cg2.wt_wave[0]) && nb0 != 0x80 {
            let n_cands: Vec<SidGenome> = [-12i32, -7, -5, -2, -1, 1, 2, 5, 7, 12]
                .iter()
                .map(|&delta| {
                    let mut tg = cg2;
                    let base = if nb0 > 0x80 { (nb0 & 0x7F) as i32 } else { c_note + nb0 as i32 };
                    tg.wt_note[0] = 0x80 | ((base + delta).clamp(6, 95) as u8);
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            let n_losses: Vec<f32> = if use_par {
                n_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            } else {
                n_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            };
            for (lv, tg) in n_losses.into_iter().zip(n_cands) {
                if lv < cl {
                    cl = lv;
                    cg2 = tg;
                }
            }
        }

        // 3b. Coarse-to-fine ±50c micro-detune polish (16-bit SID frequency precision)
        if (0x10..0xF0).contains(&cg2.wt_wave[0]) && (cg2.wt_wave[0] & 0xF0) != 0x80 {
            let steps_and_deltas: &[(f32, &[f32])] = &[
                (25.0, &[-50.0, -25.0, 25.0, 50.0]),
                (10.0, &[-10.0, 10.0]),
                (3.0, &[-3.0, 3.0]),
                (1.0, &[-1.0, 1.0]),
            ];
            for &(_step, deltas) in steps_and_deltas {
                let mut det_cands: Vec<f32> = Vec::with_capacity(deltas.len());
                for &dd in deltas {
                    let d = (cdet2 + dd).clamp(-50.0, 50.0);
                    if (d - cdet2).abs() > 1e-3 && !det_cands.iter().any(|&x| (x - d).abs() < 1e-3) {
                        det_cands.push(d);
                    }
                }
                if det_cands.is_empty() {
                    continue;
                }
                let det_losses: Vec<f32> = if use_par {
                    det_cands.par_iter().map(|&d| eval_pair_2v(&cg2, d, &cf2, cv2)).collect()
                } else {
                    det_cands.iter().map(|&d| eval_pair_2v(&cg2, d, &cf2, cv2)).collect()
                };
                for (lv, d) in det_losses.into_iter().zip(det_cands) {
                    if lv < cl {
                        cl = lv;
                        cdet2 = d;
                    }
                }
            }
        }

        // 3c. Signal-driven delay_frames (1..=3 fine flams + 60..=230 ms secondary re-attacks via 0xE0)
        let sig_delays = detect_drum_signal_delay_frames(ref_wav, sr, ms);
        let delay_cands: Vec<SidGenome> = sig_delays
            .iter()
            .map(|&df| {
                let mut tg = crate::sid_model::with_silent_delay(&cg2, df);
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                tg
            })
            .collect();
        let delay_losses: Vec<f32> = if use_par {
            delay_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        } else {
            delay_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
        };
        for (lv, tg) in delay_losses.into_iter().zip(delay_cands) {
            if lv < cl {
                cl = lv;
                cg2 = tg;
            }
        }

        // 4. Polish PW if applicable
        report_subprogress(SUBSTAGE_CROSS_2V, (base_p + 10) as u8, 1, 1, best_2v_loss.min(cl));
        if genome_uses_pulse(&cg2) {
            let pw_cands: Vec<SidGenome> = [0x0240u16, 0x0400, 0x0580, 0x0700]
                .iter()
                .map(|&pw| {
                    let mut tg = cg2;
                    tg.pt_init = pw;
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            let pw_losses: Vec<f32> = if use_par {
                pw_cands.par_iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            } else {
                pw_cands.iter().map(|g| eval_pair_2v(g, cdet2, &cf2, cv2)).collect()
            };
            for (lv, tg) in pw_losses.into_iter().zip(pw_cands) {
                if lv < cl {
                    cl = lv;
                    cg2 = tg;
                }
            }
        }

        // 5. Polish f2 (cutoff & resonance) with dry detuned cg2 cached
        if cf2.filt_enabled != 0 {
            let g2_same = drum_dual_gate_identical(&cg2, gate_long, gate_short);
            let (dry_l, nf_l, t0_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                &cg2, eff_pitch, gate_long, 1.0, 1, true, cdet2, aa_decim, Some(target_sec + 0.025),
            );
            let (dry_s, nf_s, t0_s, _) = if g2_same {
                (Vec::new(), 0, false, 0.0)
            } else {
                renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    &cg2, eff_pitch, gate_short, 1.0, 1, true, cdet2, aa_decim, Some(target_sec + 0.025),
                )
            };
            let eval_f2 = |fspec: &FilterSpec| {
                let mut y2_l = renderer.apply_filter_to_dry_ex(
                    &dry_l, nf_l, t0_l, Some(fspec), cg2.role_ch, true, aa_decim, eff_pitch,
                );
                if y2_l.len() > n_target { y2_l.truncate(n_target); } else if y2_l.len() < n_target { y2_l.resize(n_target, 0.0); }
                let y2_s_opt = if g2_same {
                    None
                } else {
                    let mut y2_s = renderer.apply_filter_to_dry_ex(
                        &dry_s, nf_s, t0_s, Some(fspec), cg2.role_ch, true, aa_decim, eff_pitch,
                    );
                    if y2_s.len() > n_target { y2_s.truncate(n_target); } else if y2_s.len() < n_target { y2_s.resize(n_target, 0.0); }
                    Some(y2_s)
                };
                eval_2sid_layer2_loss_opt(
                    &y1_long,
                    y1_short_opt.as_deref(),
                    &y2_l,
                    y2_s_opt.as_deref(),
                    cv2,
                    ref_feat,
                    sr,
                )
            };
            for step in [16i32, 8, 4, 2] {
                let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                    .iter()
                    .filter_map(|&k| {
                        let mut f = cf2;
                        f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x04, 0xFF) as u8;
                        (f.filt_cutoff != cf2.filt_cutoff).then_some(f)
                    })
                    .collect();
                if !cut_cands.is_empty() {
                    let f_losses: Vec<f32> = if use_par {
                        cut_cands.par_iter().map(eval_f2).collect()
                    } else {
                        cut_cands.iter().map(eval_f2).collect()
                    };
                    for (lv, fspec) in f_losses.into_iter().zip(cut_cands) {
                        if lv < cl {
                            cl = lv;
                            cf2 = fspec;
                        }
                    }
                }
            }
            let cur_res = cf2.filt_res;
            let res_cands: Vec<FilterSpec> = (0u8..=15u8)
                .filter(|&r| r != cur_res)
                .map(|r| {
                    let mut f = cf2;
                    f.filt_res = r;
                    f
                })
                .collect();
            let res_losses: Vec<f32> = if use_par {
                res_cands.par_iter().map(eval_f2).collect()
            } else {
                res_cands.iter().map(eval_f2).collect()
            };
            for (lv, fspec) in res_losses.into_iter().zip(res_cands) {
                if lv < cl {
                    cl = lv;
                    cf2 = fspec;
                }
            }
            let mode_cands: Vec<FilterSpec> = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0]
                .iter()
                .filter(|&&m| m != cf2.filt_mode)
                .map(|&m| {
                    let mut f = cf2;
                    f.filt_mode = m;
                    sanitize_drum_filter(&mut f);
                    f
                })
                .collect();
            let mode_losses: Vec<f32> = if use_par {
                mode_cands.par_iter().map(eval_f2).collect()
            } else {
                mode_cands.iter().map(eval_f2).collect()
            };
            for (lv, fspec) in mode_losses.into_iter().zip(mode_cands) {
                if lv < cl {
                    cl = lv;
                    cf2 = fspec;
                }
            }
        }

        // 6. Final vol2 polish (1..=15)
        let (vl2, vv2) = polish_vol2_for_pair(&cg2, cdet2, &cf2);
        if vl2 < cl {
            cl = vl2;
            cv2 = vv2;
        }

        sanitize_drum_genome(&mut cg2, eff_pitch, ms);
        if cl < best_2v_loss {
            best_2v_loss = cl;
            best_g2 = cg2;
            best_det2 = cdet2;
            best_f2 = cf2;
            best_vol2 = cv2;
        }
        report_subprogress(SUBSTAGE_CROSS_2V, (base_p + 18) as u8, 1, 1, best_2v_loss);
    }
    // AP2.5: True complementary (L1 = pure tonal shell/mode, L2 = filtered broadband noise/transient)
    // split start pairs so Snare / Electric Snare / Hi-Hat drums can escape the compromised 1V basin.
    let mut split_best: Option<(f32, SidGenome, FilterSpec, SidGenome, FilterSpec, f32, u8)> = None;
    {
        let mut l1_tonal_cands: Vec<(SidGenome, FilterSpec)> = Vec::new();
        let d1_sp = if ms == 0 { 1u8 } else { (ms.max(1) as u8).min(15) };
        let l1_lp = FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x48, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() };
        let l1_bp = FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x44, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() };
        for &tn in tonal_notes.iter().take(4) {
            let hi_n = 0x80 | (((tn & 0x7F) as i32 + 7).clamp(12, 95) as u8);
            for &(w_t, ad_t, sr_t) in &[
                (0x11u8, 0x05u8, 0x05u8),
                (0x41, 0x06, 0x06),
                (0x51, 0x07, 0x07),
            ] {
                let g_t = make_drum_genome(&[(w_t, tn)], 0x0480, -1, ad_t, sr_t, gt_hr, 1.498, eff_pitch, ms);
                l1_tonal_cands.push((g_t, FilterSpec::default()));
                l1_tonal_cands.push((g_t, l1_lp));
            }
            let g_drop = make_drum_genome(
                &[(0x11, hi_n), (0xF2, 48), (d1_sp, 0x80), (0xF1, 0x00)],
                0x0400, -1, 0x05, 0x05, gt_hr, 1.498, eff_pitch, ms,
            );
            l1_tonal_cands.push((g_drop, l1_lp));
            l1_tonal_cands.push((g_drop, l1_bp));
        }
        let l2_noise_cands: Vec<(SidGenome, FilterSpec)> = vec![
            (make_drum_genome(&[(0x81, 0xD8)], 0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms),
             FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x58, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() }),
            (make_drum_genome(&[(0x81, 0xDF)], 0x0400, -1, 0x08, 0x08, gt_hr, 1.498, eff_pitch, ms),
             FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x98, filt_res: 7, filt_voice_mask: 0x07, ..Default::default() }),
            (make_drum_genome(&[(0x81, 0xD4)], 0x0400, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms),
             FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x68, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() }),
            (make_drum_genome(&[(0x81, 0xD8)], 0x0400, -1, 0x0A, 0x3A, gt_hr, 1.498, eff_pitch, ms),
             FilterSpec { filt_enabled: 1, filt_mode: 0xE0, filt_cutoff: 0x80, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() }),
        ];
        type DrumL2RenderedCand = (SidGenome, FilterSpec, Vec<f32>, Option<Vec<f32>>);
        let l2_rendered: Vec<DrumL2RenderedCand> = l2_noise_cands
            .into_iter()
            .map(|(gn, fn_s)| {
                let mut yl = render_drum_wav_for_gate_detuned(&gn, active_filter_opt(&fn_s), eff_pitch, gate_long, 0.0, n_target, &renderer);
                if yl.len() > n_target { yl.truncate(n_target); } else if yl.len() < n_target { yl.resize(n_target, 0.0); }
                let ys_opt = if drum_dual_gate_identical(&gn, gate_long, gate_short) {
                    None
                } else {
                    let mut ys = render_drum_wav_for_gate_detuned(&gn, active_filter_opt(&fn_s), eff_pitch, gate_short, 0.0, n_target, &renderer);
                    if ys.len() > n_target { ys.truncate(n_target); } else if ys.len() < n_target { ys.resize(n_target, 0.0); }
                    Some(ys)
                };
                (gn, fn_s, yl, ys_opt)
            })
            .collect();
        let eval_split_l1 = |&(gt, ft): &(SidGenome, FilterSpec)| {
            let y1l = render_drum_wav_for_gate_detuned(&gt, active_filter_opt(&ft), eff_pitch, gate_long, 0.0, n_target, &renderer);
            let y1s_opt = if drum_dual_gate_identical(&gt, gate_long, gate_short) {
                None
            } else {
                Some(render_drum_wav_for_gate_detuned(&gt, active_filter_opt(&ft), eff_pitch, gate_short, 0.0, n_target, &renderer))
            };
            let mut bl = f32::INFINITY;
            let mut bg2 = l2_rendered[0].0;
            let mut bf2 = l2_rendered[0].1;
            let mut bv2 = 8u8;
            for (gn, fn_s, y2l, y2s_opt) in &l2_rendered {
                for &v in &[5u8, 9, 13, 15] {
                    let lv = eval_2sid_layer2_loss_opt(
                        &y1l,
                        y1s_opt.as_deref(),
                        y2l,
                        y2s_opt.as_deref(),
                        v,
                        ref_feat,
                        sr,
                    );
                    if lv < bl {
                        bl = lv;
                        bg2 = *gn;
                        bf2 = *fn_s;
                        bv2 = v;
                    }
                }
            }
            (bl, gt, ft, bg2, bf2, bv2)
        };
        let split_evals: Vec<(f32, SidGenome, FilterSpec, SidGenome, FilterSpec, u8)> = if use_par {
            l1_tonal_cands.par_iter().map(eval_split_l1).collect()
        } else {
            l1_tonal_cands.iter().map(eval_split_l1).collect()
        };
        if let Some((sl, sg1, sf1, sg2, sf2, sv2)) = split_evals.into_iter().min_by(|a, b| a.0.total_cmp(&b.0)) {
            if sl.is_finite() {
                split_best = Some((sl, sg1, sf1, sg2, sf2, 0.0f32, sv2));
            }
        }
    }

    // Helper: true L1 <-> L2 Alternating Block-Coordinate Polish + full Joint-SA over both layers
    let refine_2v_pair = |init_l: f32, init_g1: SidGenome, init_f1: FilterSpec, init_g2: SidGenome, init_f2: FilterSpec, init_det2: f32, init_vol2: u8, seed_salt: u64|
        -> (f32, SidGenome, FilterSpec, SidGenome, FilterSpec, f32, u8)
    {
        let mut p_loss = init_l;
        let mut p_g1 = init_g1;
        let mut p_f1 = init_f1;
        let mut p_g2 = init_g2;
        let mut p_f2 = init_f2;
        let mut p_det2 = init_det2;
        let mut p_vol2 = init_vol2;

        for _alt_round in 0..2 {
            // --- Phase A: Polish L1 against fixed L2 ---
            let f2_opt = active_filter_opt(&p_f2);
            let mut y2_l = render_drum_wav_for_gate_detuned(&p_g2, f2_opt, eff_pitch, gate_long, p_det2, n_target, &renderer);
            if y2_l.len() > n_target { y2_l.truncate(n_target); } else if y2_l.len() < n_target { y2_l.resize(n_target, 0.0); }
            let y2_s_opt: Option<Vec<f32>> = if drum_dual_gate_identical(&p_g2, gate_long, gate_short) {
                None
            } else {
                let mut y2_s = render_drum_wav_for_gate_detuned(&p_g2, f2_opt, eff_pitch, gate_short, p_det2, n_target, &renderer);
                if y2_s.len() > n_target { y2_s.truncate(n_target); } else if y2_s.len() < n_target { y2_s.resize(n_target, 0.0); }
                Some(y2_s)
            };

            let eval_l1_fixed_l2 = |cg1: &SidGenome, cf1: &FilterSpec| -> f32 {
                let cf1_opt = active_filter_opt(cf1);
                let y1_l = render_drum_wav_for_gate_detuned(cg1, cf1_opt, eff_pitch, gate_long, 0.0, n_target, &renderer);
                let y1_s_opt = if drum_dual_gate_identical(cg1, gate_long, gate_short) {
                    None
                } else {
                    Some(render_drum_wav_for_gate_detuned(cg1, cf1_opt, eff_pitch, gate_short, 0.0, n_target, &renderer))
                };
                eval_2sid_layer2_loss_opt(
                    &y1_l,
                    y1_s_opt.as_deref(),
                    &y2_l,
                    y2_s_opt.as_deref(),
                    p_vol2,
                    ref_feat,
                    sr,
                )
            };
            let eval_cands_l1 = |cands: &[SidGenome], cf1: &FilterSpec| -> Vec<f32> {
                if use_par {
                    cands.par_iter().map(|t| eval_l1_fixed_l2(t, cf1)).collect()
                } else {
                    cands.iter().map(|t| eval_l1_fixed_l2(t, cf1)).collect()
                }
            };

            let a1_cur = (p_g1.ad >> 4) & 0x0F;
            let d1_now = p_g1.ad & 0x0F;
            let a1_cands: Vec<SidGenome> = (0..=8u8).filter(|&a| a != a1_cur).map(|a| { let mut t = p_g1; t.ad = (a << 4) | d1_now; t }).collect();
            for (lv, tg) in eval_cands_l1(&a1_cands, &p_f1).into_iter().zip(a1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            let a1_now = p_g1.ad & 0xF0;
            let d1_cur = p_g1.ad & 0x0F;
            let d1_cands: Vec<SidGenome> = (0..=15u8).filter(|&d| d != d1_cur).map(|d| { let mut t = p_g1; t.ad = a1_now | d; t }).collect();
            for (lv, tg) in eval_cands_l1(&d1_cands, &p_f1).into_iter().zip(d1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            let s1_cur = (p_g1.sr >> 4) & 0x0F;
            let r1_now = p_g1.sr & 0x0F;
            let s1_cands: Vec<SidGenome> = (0..=15u8).filter(|&s| s != s1_cur).map(|s| { let mut t = p_g1; t.sr = (s << 4) | r1_now; t }).collect();
            for (lv, tg) in eval_cands_l1(&s1_cands, &p_f1).into_iter().zip(s1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            let s1_now = (p_g1.sr >> 4) & 0x0F;
            let r1_cur = p_g1.sr & 0x0F;
            let r1_cands: Vec<SidGenome> = (0..=15u8).filter(|&r| r != r1_cur).map(|r| { let mut t = p_g1; t.sr = (s1_now << 4) | r; t }).collect();
            for (lv, tg) in eval_cands_l1(&r1_cands, &p_f1).into_iter().zip(r1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            let wn1 = (p_g1.wt_len as usize).min(16);
            if wn1 > 0 && (0x10..0xF0).contains(&p_g1.wt_wave[0]) {
                let w1_cands: Vec<SidGenome> = [0x11u8, 0x21, 0x41, 0x31, 0x51, 0x71, 0x81]
                    .iter()
                    .filter(|&&w| w != p_g1.wt_wave[0])
                    .map(|&w| { let mut t = p_g1; t.wt_wave[0] = w; sanitize_drum_genome(&mut t, eff_pitch, ms); t })
                    .collect();
                for (lv, tg) in eval_cands_l1(&w1_cands, &p_f1).into_iter().zip(w1_cands) {
                    if lv < p_loss { p_loss = lv; p_g1 = tg; }
                }
            }
            let delay1_cands: Vec<SidGenome> = detect_drum_signal_delay_frames(ref_wav, sr, ms)
                .into_iter()
                .map(|df| {
                    let mut tg = crate::sid_model::with_silent_delay(&p_g1, df);
                    sanitize_drum_genome(&mut tg, eff_pitch, ms);
                    tg
                })
                .collect();
            for (lv, tg) in eval_cands_l1(&delay1_cands, &p_f1).into_iter().zip(delay1_cands) {
                if lv < p_loss { p_loss = lv; p_g1 = tg; }
            }
            polish_drum_layer_filter_dry_cached(
                &p_g1, &mut p_f1, &mut p_loss, 0.0, eff_pitch, gate_long, gate_short, n_target,
                &renderer, renderer.sr >= 44100, use_par, None,
                |y1_l, y1_s_opt| eval_2sid_layer2_loss_opt(y1_l, y1_s_opt, &y2_l, y2_s_opt.as_deref(), p_vol2, ref_feat, sr),
            );

            // --- Phase B: Re-polish L2 against the UPDATED L1 (true L1 <-> L2 alternating!) ---
            let f1_opt_new = active_filter_opt(&p_f1);
            let y1_l_new = render_drum_wav_for_gate_detuned(&p_g1, f1_opt_new, eff_pitch, gate_long, 0.0, n_target, &renderer);
            let y1_s_new_opt = if drum_dual_gate_identical(&p_g1, gate_long, gate_short) {
                None
            } else {
                Some(render_drum_wav_for_gate_detuned(&p_g1, f1_opt_new, eff_pitch, gate_short, 0.0, n_target, &renderer))
            };
            let eval_l2_fixed_l1 = |cg2: &SidGenome, cf2: &FilterSpec, cdet2: f32, cv2: u8| -> f32 {
                let mut yl = render_drum_wav_for_gate_detuned(cg2, active_filter_opt(cf2), eff_pitch, gate_long, cdet2, n_target, &renderer);
                if yl.len() > n_target { yl.truncate(n_target); } else if yl.len() < n_target { yl.resize(n_target, 0.0); }
                let ys_opt = if drum_dual_gate_identical(cg2, gate_long, gate_short) {
                    None
                } else {
                    let mut ys = render_drum_wav_for_gate_detuned(cg2, active_filter_opt(cf2), eff_pitch, gate_short, cdet2, n_target, &renderer);
                    if ys.len() > n_target { ys.truncate(n_target); } else if ys.len() < n_target { ys.resize(n_target, 0.0); }
                    Some(ys)
                };
                eval_2sid_layer2_loss_opt(&y1_l_new, y1_s_new_opt.as_deref(), &yl, ys_opt.as_deref(), cv2, ref_feat, sr)
            };
            let eval_cands_l2 = |cands: &[SidGenome], cf2: &FilterSpec| -> Vec<f32> {
                if use_par {
                    cands.par_iter().map(|t| eval_l2_fixed_l1(t, cf2, p_det2, p_vol2)).collect()
                } else {
                    cands.iter().map(|t| eval_l2_fixed_l1(t, cf2, p_det2, p_vol2)).collect()
                }
            };

            let a2_cur = (p_g2.ad >> 4) & 0x0F;
            let d2_now = p_g2.ad & 0x0F;
            let a2_cands: Vec<SidGenome> = (0..=8u8).filter(|&a| a != a2_cur).map(|a| { let mut t = p_g2; t.ad = (a << 4) | d2_now; t }).collect();
            for (lv, tg) in eval_cands_l2(&a2_cands, &p_f2).into_iter().zip(a2_cands) {
                if lv < p_loss { p_loss = lv; p_g2 = tg; }
            }
            let a2_now = p_g2.ad & 0xF0;
            let d2_cur = p_g2.ad & 0x0F;
            let d2_cands: Vec<SidGenome> = (0..=15u8).filter(|&d| d != d2_cur).map(|d| { let mut t = p_g2; t.ad = a2_now | d; t }).collect();
            for (lv, tg) in eval_cands_l2(&d2_cands, &p_f2).into_iter().zip(d2_cands) {
                if lv < p_loss { p_loss = lv; p_g2 = tg; }
            }
            let s2_cur = (p_g2.sr >> 4) & 0x0F;
            let r2_now = p_g2.sr & 0x0F;
            let s2_cands: Vec<SidGenome> = [0u8, 3, 6, 9, 12, 15].iter().copied().filter(|&s| s != s2_cur).map(|s| { let mut t = p_g2; t.sr = (s << 4) | r2_now; t }).collect();
            for (lv, tg) in eval_cands_l2(&s2_cands, &p_f2).into_iter().zip(s2_cands) {
                if lv < p_loss { p_loss = lv; p_g2 = tg; }
            }
            let s2_now = (p_g2.sr >> 4) & 0x0F;
            let r2_cur = p_g2.sr & 0x0F;
            let r2_cands: Vec<SidGenome> = (0..=15u8).filter(|&r| r != r2_cur).map(|r| { let mut t = p_g2; t.sr = (s2_now << 4) | r; t }).collect();
            for (lv, tg) in eval_cands_l2(&r2_cands, &p_f2).into_iter().zip(r2_cands) {
                if lv < p_loss { p_loss = lv; p_g2 = tg; }
            }
            polish_drum_layer_filter_dry_cached(
                &p_g2, &mut p_f2, &mut p_loss, p_det2, eff_pitch, gate_long, gate_short, n_target,
                &renderer, renderer.sr >= 44100, use_par, None,
                |yl, ys_opt| eval_2sid_layer2_loss_opt(&y1_l_new, y1_s_new_opt.as_deref(), yl, ys_opt, p_vol2, ref_feat, sr),
            );
            // Re-polish vol balance against updated L1 & L2 (both L1=15/L2=v AND L2=15/L1=v via swap, Lever 3)
            let mut y2_l_new = render_drum_wav_for_gate_detuned(&p_g2, active_filter_opt(&p_f2), eff_pitch, gate_long, p_det2, n_target, &renderer);
            if y2_l_new.len() > n_target { y2_l_new.truncate(n_target); } else if y2_l_new.len() < n_target { y2_l_new.resize(n_target, 0.0); }
            let y2_s_new_opt = if drum_dual_gate_identical(&p_g2, gate_long, gate_short) {
                None
            } else {
                let mut y2_s_new = render_drum_wav_for_gate_detuned(&p_g2, active_filter_opt(&p_f2), eff_pitch, gate_short, p_det2, n_target, &renderer);
                if y2_s_new.len() > n_target { y2_s_new.truncate(n_target); } else if y2_s_new.len() < n_target { y2_s_new.resize(n_target, 0.0); }
                Some(y2_s_new)
            };
            let vols_sw: [u8; 15] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
            let eval_v_pair = |&v: &u8| -> (u8, f32, f32) {
                let lv = eval_2sid_layer2_loss_opt(
                    &y1_l_new, y1_s_new_opt.as_deref(), &y2_l_new, y2_s_new_opt.as_deref(), v, ref_feat, sr,
                );
                let lv_sw = eval_2sid_layer2_loss_opt(
                    &y2_l_new, y2_s_new_opt.as_deref(), &y1_l_new, y1_s_new_opt.as_deref(), v, ref_feat, sr,
                );
                (v, lv, lv_sw)
            };
            let v_scores: Vec<(u8, f32, f32)> = if use_par {
                vols_sw.par_iter().map(eval_v_pair).collect()
            } else {
                vols_sw.iter().map(eval_v_pair).collect()
            };
            let mut best_swap_v: Option<u8> = None;
            for (v, lv, lv_sw) in v_scores {
                if lv < p_loss { p_loss = lv; p_vol2 = v; best_swap_v = None; }
                if lv_sw < p_loss { p_loss = lv_sw; p_vol2 = v; best_swap_v = Some(v); }
            }
            if let Some(sv) = best_swap_v {
                std::mem::swap(&mut p_g1, &mut p_g2);
                std::mem::swap(&mut p_f1, &mut p_f2);
                p_det2 = -p_det2;
                p_vol2 = sv;
            }
        }

        // Joint-SA across (L1, L2) simultaneously with per-layer WAV caching (A1) & D7 dual-gate skip
        let mut rng_j = SmallRng::seed_from_u64(task_seed.wrapping_add(seed_salt));
        let mut cur_j_l = p_loss;
        let mut cur_j = (p_g1, p_f1, p_g2, p_f2, p_det2, p_vol2);
        let mut cur_y1_l = render_drum_wav_for_gate_detuned(&cur_j.0, active_filter_opt(&cur_j.1), eff_pitch, gate_long, 0.0, n_target, &renderer);
        let mut cur_y1_s_opt: Option<Vec<f32>> = if drum_dual_gate_identical(&cur_j.0, gate_long, gate_short) {
            None
        } else {
            Some(render_drum_wav_for_gate_detuned(&cur_j.0, active_filter_opt(&cur_j.1), eff_pitch, gate_short, 0.0, n_target, &renderer))
        };
        let mut cur_y2_l = render_drum_wav_for_gate_detuned(&cur_j.2, active_filter_opt(&cur_j.3), eff_pitch, gate_long, cur_j.4, n_target, &renderer);
        if cur_y2_l.len() > n_target { cur_y2_l.truncate(n_target); } else if cur_y2_l.len() < n_target { cur_y2_l.resize(n_target, 0.0); }
        let mut cur_y2_s_opt: Option<Vec<f32>> = if drum_dual_gate_identical(&cur_j.2, gate_long, gate_short) {
            None
        } else {
            let mut cur_y2_s = render_drum_wav_for_gate_detuned(&cur_j.2, active_filter_opt(&cur_j.3), eff_pitch, gate_short, cur_j.4, n_target, &renderer);
            if cur_y2_s.len() > n_target { cur_y2_s.truncate(n_target); } else if cur_y2_s.len() < n_target { cur_y2_s.resize(n_target, 0.0); }
            Some(cur_y2_s)
        };
        let j_steps = (iterations as usize / 2).clamp(48, 140);
        let j_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
        let sa_sig_delays = detect_drum_signal_delay_frames(ref_wav, sr, ms);
        for s_idx in 0..j_steps {
            let mut nxt = cur_j;
            let layer_pick = rng_j.random_range(0..2);
            let (g_mut, f_mut) = if layer_pick == 0 { (&mut nxt.0, &mut nxt.1) } else { (&mut nxt.2, &mut nxt.3) };
            match rng_j.random_range(0..7) {
                0 => {
                    let a = ((g_mut.ad >> 4) as i32 + rng_j.random_range(-2..=2)).clamp(0, 8) as u8;
                    let d = ((g_mut.ad & 0x0F) as i32 + rng_j.random_range(-2..=2)).clamp(0, 15) as u8;
                    let s = (((g_mut.sr >> 4) & 0x0F) as i32 + rng_j.random_range(-3..=3)).clamp(0, 15) as u8;
                    let r = ((g_mut.sr & 0x0F) as i32 + rng_j.random_range(-3..=3)).clamp(0, 15) as u8;
                    g_mut.ad = (a << 4) | d;
                    g_mut.sr = (s << 4) | r;
                }
                1 => mutate_drum_wt_structural(g_mut, &mut rng_j, eff_pitch, ms),
                2 => {
                    if f_mut.filt_enabled == 0 {
                        *f_mut = FilterSpec {
                            filt_enabled: 1,
                            filt_mode: j_modes[rng_j.random_range(0..j_modes.len())],
                            filt_cutoff: rng_j.random_range(0x20u8..=0xD8u8),
                            filt_res: rng_j.random_range(1u8..=12u8),
                            filt_voice_mask: 0x07,
                            ..FilterSpec::default()
                        };
                    } else {
                        if rng_j.random_range(0..4) == 0 {
                            f_mut.filt_mode = j_modes[rng_j.random_range(0..j_modes.len())];
                        }
                        if rng_j.random_range(0..5) == 0 {
                            match rng_j.random_range(0..3) {
                                0 => {
                                    f_mut.filt_env_ticks = 0;
                                    f_mut.filt_env_step = 0;
                                    f_mut.filt_stage2_delay = 0;
                                }
                                1 => {
                                    f_mut.filt_stage2_delay = 0;
                                    f_mut.filt_env_ticks = rng_j.random_range(4..=12);
                                    f_mut.filt_env_start = rng_j.random_range(0x24u8..=0xD8u8);
                                    let st = rng_j.random_range(-14i8..=14i8);
                                    f_mut.filt_env_step = if st == 0 { -8 } else { st };
                                }
                                _ => {
                                    f_mut.filt_env_ticks = 0;
                                    f_mut.filt_env_step = 0;
                                    f_mut.filt_stage2_delay = rng_j.random_range(1u8..=3u8);
                                    f_mut.filt_stage2_mode = j_modes[rng_j.random_range(0..j_modes.len())];
                                    f_mut.filt_stage2_cutoff = rng_j.random_range(0x24u8..=0xD0u8);
                                    f_mut.filt_stage2_res_mask = (rng_j.random_range(1u8..=12u8) << 4) | 0x07;
                                }
                            }
                        }
                        f_mut.filt_cutoff = ((f_mut.filt_cutoff as i32) + rng_j.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                        f_mut.filt_res = ((f_mut.filt_res as i32) + rng_j.random_range(-3..=3)).clamp(0, 15) as u8;
                    }
                    sanitize_drum_filter(f_mut);
                }
                3 => {
                    nxt.5 = ((nxt.5 as i32) + rng_j.random_range(-3..=3)).clamp(1, 15) as u8;
                }
                4 if genome_uses_pulse(g_mut) => {
                    g_mut.pt_init = ((g_mut.pt_init as i32) + rng_j.random_range(-128..=128)).clamp(0x0018, 0x0FC0) as u16;
                }
                5 => {
                    let df = sa_sig_delays[rng_j.random_range(0..sa_sig_delays.len())];
                    *g_mut = crate::sid_model::with_silent_delay(g_mut, df);
                }
                _ => {
                    nxt.4 = (nxt.4 + rng_j.random_range(-12.0f32..=12.0f32)).clamp(-50.0, 50.0);
                }
            }
            sanitize_drum_genome(&mut nxt.0, eff_pitch, ms);
            sanitize_drum_genome(&mut nxt.2, eff_pitch, ms);
            let l1_changed = nxt.0 != cur_j.0 || nxt.1 != cur_j.1;
            let l2_changed = nxt.2 != cur_j.2 || nxt.3 != cur_j.3 || (nxt.4 - cur_j.4).abs() > 1e-4;
            if !l1_changed && !l2_changed && nxt.5 == cur_j.5 {
                continue;
            }
            let new_y1: Option<(Vec<f32>, Option<Vec<f32>>)> = if l1_changed {
                let yl = render_drum_wav_for_gate_detuned(&nxt.0, active_filter_opt(&nxt.1), eff_pitch, gate_long, 0.0, n_target, &renderer);
                let ys_opt = if drum_dual_gate_identical(&nxt.0, gate_long, gate_short) {
                    None
                } else {
                    Some(render_drum_wav_for_gate_detuned(&nxt.0, active_filter_opt(&nxt.1), eff_pitch, gate_short, 0.0, n_target, &renderer))
                };
                Some((yl, ys_opt))
            } else {
                None
            };
            let new_y2: Option<(Vec<f32>, Option<Vec<f32>>)> = if l2_changed {
                let mut yl = render_drum_wav_for_gate_detuned(&nxt.2, active_filter_opt(&nxt.3), eff_pitch, gate_long, nxt.4, n_target, &renderer);
                if yl.len() > n_target { yl.truncate(n_target); } else if yl.len() < n_target { yl.resize(n_target, 0.0); }
                let ys_opt = if drum_dual_gate_identical(&nxt.2, gate_long, gate_short) {
                    None
                } else {
                    let mut ys = render_drum_wav_for_gate_detuned(&nxt.2, active_filter_opt(&nxt.3), eff_pitch, gate_short, nxt.4, n_target, &renderer);
                    if ys.len() > n_target { ys.truncate(n_target); } else if ys.len() < n_target { ys.resize(n_target, 0.0); }
                    Some(ys)
                };
                Some((yl, ys_opt))
            } else {
                None
            };
            let (y1_l_ref, y1_s_opt) = match &new_y1 {
                Some((l, s_opt)) => (l.as_slice(), s_opt.as_deref()),
                None => (cur_y1_l.as_slice(), cur_y1_s_opt.as_deref()),
            };
            let (y2_l_ref, y2_s_opt) = match &new_y2 {
                Some((l, s_opt)) => (l.as_slice(), s_opt.as_deref()),
                None => (cur_y2_l.as_slice(), cur_y2_s_opt.as_deref()),
            };
            let lv = eval_2sid_layer2_loss_opt(y1_l_ref, y1_s_opt, y2_l_ref, y2_s_opt, nxt.5, ref_feat, sr);
            let temp = (0.12 * (1.0 - (s_idx as f32) / (j_steps as f32))).max(0.01);
            let delta = lv - cur_j_l;
            if delta < -1e-4 || (delta > 0.0 && rng_j.random::<f32>() < (-delta / temp).exp()) {
                cur_j_l = lv;
                cur_j = nxt;
                if let Some((l, s_opt)) = new_y1 {
                    cur_y1_l = l;
                    cur_y1_s_opt = s_opt;
                }
                if let Some((l, s_opt)) = new_y2 {
                    cur_y2_l = l;
                    cur_y2_s_opt = s_opt;
                }
                if lv < p_loss {
                    p_loss = lv;
                    p_g1 = nxt.0;
                    p_f1 = nxt.1;
                    p_g2 = nxt.2;
                    p_f2 = nxt.3;
                    p_det2 = nxt.4;
                    p_vol2 = nxt.5;
                }
            }
        }
        (p_loss, p_g1, p_f1, p_g2, p_f2, p_det2, p_vol2)
    };

    let mut best_g1 = g1;
    let mut best_f1 = f1;
    if best_vol2 > 0 {
        let (rl, rg1, rf1, rg2, rf2, rdet2, rvol2) = refine_2v_pair(
            best_2v_loss, best_g1, best_f1, best_g2, best_f2, best_det2, best_vol2, 0x2B2B_2B2B,
        );
        if rl < best_2v_loss {
            best_2v_loss = rl;
            best_g1 = rg1;
            best_f1 = rf1;
            best_g2 = rg2;
            best_f2 = rf2;
            best_det2 = rdet2;
            best_vol2 = rvol2;
        }
    }
    if let Some((sl, sg1, sf1, sg2, sf2, sdet2, svol2)) = split_best {
        if sl <= best_2v_loss * 1.15 + 0.20 {
            let (rl, rg1, rf1, rg2, rf2, rdet2, rvol2) = refine_2v_pair(
                sl, sg1, sf1, sg2, sf2, sdet2, svol2, 0x5A5A_A5A5,
            );
            if rl < best_2v_loss {
                best_2v_loss = rl;
                best_g1 = rg1;
                best_f1 = rf1;
                best_g2 = rg2;
                best_f2 = rf2;
                best_det2 = rdet2;
                best_vol2 = rvol2;
            }
        }
    }

    report_subprogress(SUBSTAGE_CROSS_2V, 95, 1, 1, best_2v_loss);

    if best_vol2 > 0 && best_2v_loss <= loss_1v_audio - 0.010 {
        Drum2SidResult {
            g1: best_g1,
            f1: best_f1,
            loss_1v: loss_1v_audio,
            has_2sid: 1,
            vol2: best_vol2,
            _pad0: 0,
            g2: best_g2,
            f2: best_f2,
            loss_2sid: best_2v_loss,
            detune2_cents: best_det2,
        }
    } else {
        Drum2SidResult {
            g1,
            f1,
            loss_1v: loss_1v_audio,
            has_2sid: 0,
            vol2: 0,
            _pad0: 0,
            g2: SidGenome::default(),
            f2: FilterSpec::default(),
            loss_2sid: loss_1v_audio,
            detune2_cents: 0.0,
        }
    }
}

/// Optimizes a 3rd Cross-SID drum layer (`g3, f3, detune3_cents, vol3`) on top of an existing
/// 2-layer drum (`res2`) via Blue-Island residual analysis + `(vol1, vol2, vol3)` rebalancing
/// and alternating `L3` polish.
#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_cross_sid_3v(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Drum3SidResult {
    optimize_drum_cross_sid_3v_ex(
        ref_wav,
        sample,
        res2,
        240,
        sample_rate,
        is_6581,
        multispeed,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_cross_sid_3v_ex(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    iterations: u32,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Drum3SidResult {
    optimize_drum_cross_sid_3v_with_feat(
        ref_wav,
        sample,
        res2,
        iterations,
        sample_rate,
        is_6581,
        multispeed,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
fn optimize_drum_cross_sid_3v_with_feat(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    iterations: u32,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    precomputed_ref_feat: Option<&DrumAudioFeatures>,
) -> Drum3SidResult {
    let mut out = Drum3SidResult {
        g1: res2.g1,
        f1: res2.f1,
        g2: res2.g2,
        f2: res2.f2,
        detune1_cents: 0.0,
        detune2_cents: res2.detune2_cents,
        loss_2sid: res2.loss_2sid,
        loss_3sid: res2.loss_2sid,
        vol1: 15,
        vol2: if res2.has_2sid != 0 { res2.vol2.clamp(1, 15) } else { 0 },
        vol3: 0,
        has_3sid: 0,
        ..Drum3SidResult::default()
    };
    if res2.has_2sid == 0 || ref_wav.is_empty() {
        return out;
    }

    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let owned_ref_feat;
    let ref_feat = match precomputed_ref_feat {
        Some(rf) => rf,
        None => {
            owned_ref_feat = compute_drum_audio_features(ref_wav, sr);
            &owned_ref_feat
        }
    };
    let eff_pitch = sample.midi_pitch;
    let use_par = should_use_rayon(0);
    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 2.20);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);
    let aa_decim = renderer.sr >= 44100;
    let target_sec = n_target as f64 / (renderer.sr as f64);

    let f1_opt = active_filter_opt(&out.f1);
    let f2_opt = active_filter_opt(&out.f2);
    let g1_same = drum_dual_gate_identical(&out.g1, gate_long, gate_short);
    let g2_same = drum_dual_gate_identical(&out.g2, gate_long, gate_short);
    let y1_l = render_drum_wav_for_gate_detuned(&out.g1, f1_opt, eff_pitch, gate_long, 0.0, n_target, &renderer);
    let y1_s_opt = if g1_same {
        None
    } else {
        Some(render_drum_wav_for_gate_detuned(&out.g1, f1_opt, eff_pitch, gate_short, 0.0, n_target, &renderer))
    };
    let y2_l = render_drum_wav_for_gate_detuned(&out.g2, f2_opt, eff_pitch, gate_long, out.detune2_cents, n_target, &renderer);
    let y2_s_opt = if g2_same {
        None
    } else {
        Some(render_drum_wav_for_gate_detuned(&out.g2, f2_opt, eff_pitch, gate_short, out.detune2_cents, n_target, &renderer))
    };

    let y12_l = mix_fixed_and_layer_vol(&y1_l, layer_vol_to_gain(out.vol1), &y2_l, out.vol2);
    let y12_s_opt: Option<Vec<f32>> = if g1_same && g2_same {
        None
    } else {
        let y1_s = y1_s_opt.as_deref().unwrap_or(&y1_l);
        let y2_s = y2_s_opt.as_deref().unwrap_or(&y2_l);
        Some(mix_fixed_and_layer_vol(y1_s, layer_vol_to_gain(out.vol1), y2_s, out.vol2))
    };
    let v12_sum = layer_vol_to_gain(out.vol1) + layer_vol_to_gain(out.vol2);

    let compass = compute_drum_diff_compass(ref_wav, &y12_l, sr);
    let bi = &compass.blue_island;
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let c_note = (eff_pitch - 12).clamp(0, 95);

    let mut g3_pool: Vec<(SidGenome, f32, Vec<FilterSpec>)> = Vec::new();
    let mut seen_g3: HashSet<(DrumBaseKey, i32)> = HashSet::new();
    let mut push_g3 = |mut g: SidGenome, det: f32, flist: Vec<FilterSpec>| {
        sanitize_drum_genome(&mut g, eff_pitch, ms);
        let dq = (det.clamp(-50.0, 50.0) * 10.0).round() as i32;
        if seen_g3.insert((drum_base_key(&g), dq)) {
            g3_pool.push((g, det.clamp(-50.0, 50.0), flist));
        }
    };

    let res_filters = vec![
        FilterSpec::default(),
        FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x70, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: 0x68, filt_res: 7, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x48, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        FilterSpec { filt_enabled: 1, filt_mode: 0xE0, filt_cutoff: 0x90, filt_res: 9, filt_voice_mask: 0x07, ..Default::default() },
    ];

    if bi.deficit_db > 2.0 {
        let (bi_n, bi_c) = hz_to_gt2_note_and_cents(bi.f_hz);
        let bi_cut = hz_to_gt2_cutoff_byte(bi.f_hz, is_6581);
        let bi_filt = vec![
            FilterSpec::default(),
            FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: bi_cut, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: bi_cut, filt_res: 5, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: bi_cut, filt_res: 4, filt_voice_mask: 0x07, ..Default::default() },
        ];
        let nb = 0x80 | ((bi_n & 0x7F).clamp(6, 95));
        for &w in &[0x11u8, 0x41, 0x51, 0x31] {
            for &(ad_v, sr_v) in &[(0x04u8, 0x04u8), (0x07, 0x07), (0x0A, 0x3A)] {
                push_g3(
                    make_drum_genome(&[(w, nb)], 0x0480, -1, ad_v, sr_v, gt_hr, 1.498, eff_pitch, ms),
                    bi_c,
                    bi_filt.clone(),
                );
            }
        }
    }
    // Top-3 inharmonic partials & delayed high chime swells for Layer 3 (CrossSid: NO mod bits!)
    let partials_3v = super::seeds::extract_top_inharmonic_partials(ref_wav, sr, 3);
    for (pi, p) in partials_3v.iter().enumerate() {
        if pi == 0 && p.freq_hz <= 3800.0 {
            continue;
        }
        let (pn, pc) = hz_to_gt2_note_and_cents(p.freq_hz as f32);
        let nb = 0x80 | (pn & 0x7F).clamp(6, 95);
        let p_cut = hz_to_gt2_cutoff_byte(p.freq_hz as f32, is_6581);
        let p_filt = vec![
            FilterSpec::default(),
            FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: p_cut, filt_res: 9, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: p_cut, filt_res: 7, filt_voice_mask: 0x07, ..Default::default() },
        ];
        for &(w, pw) in &[(0x11u8, 0x0400u16), (0x41, 0x0024), (0x51, 0x0048)] {
            push_g3(
                make_drum_genome(&[(w, nb)], pw, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms),
                pc,
                p_filt.clone(),
            );
        }
        if p.freq_hz > 3800.0 {
            push_g3(
                make_drum_genome(&[(0x81, 0xDF)], 0x0400, -1, 0x08, 0x28, gt_hr, 1.498, eff_pitch, ms),
                0.0,
                p_filt,
            );
        }
    }
    let (active_dur_3v, onset_3v, _crest_3v) = super::seeds::compute_drum_active_span_and_crest(ref_wav, sr);
    let hi_p3: Vec<&super::seeds::SpectralPartial> = partials_3v.iter().filter(|p| p.freq_hz >= 1200.0).collect();
    if active_dur_3v > 0.35 && hi_p3.len() >= 2 {
        let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
        let d_retrig = ((2.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
        let swell_df = if onset_3v > 0.06 {
            ((onset_3v * 50.0 * ms_scale).round() as i32).clamp(4, MAX_SILENT_DELAY_FRAMES as i32) as u8
        } else {
            0
        };
        let (hn1, hc1) = hz_to_gt2_note_and_cents(hi_p3[0].freq_hz as f32);
        let (hn2, _) = hz_to_gt2_note_and_cents(hi_p3[1].freq_hz as f32);
        let nh1 = 0x80 | (hn1 & 0x7F).clamp(6, 95);
        let nh2 = 0x80 | (hn2 & 0x7F).clamp(6, 95);
        for cg in [
            make_drum_genome(&[(0x11, nh1), (d_retrig, 0x80), (0xF5, 0x07), (0xF6, 0x58), (0x11, nh2)], 0x0400, -1, 0x38, 0x59, gt_hr, 1.498, eff_pitch, ms),
            make_drum_genome(&[(0x41, nh1), (d_retrig, 0x80), (0xF6, 0x49)], 0x0048, -1, 0x58, 0x69, gt_hr, 1.498, eff_pitch, ms),
        ] {
            push_g3(cg, hc1, res_filters.clone());
            if swell_df > 0 {
                let mut dg = crate::sid_model::with_silent_delay(&cg, swell_df);
                sanitize_drum_genome(&mut dg, eff_pitch, ms);
                push_g3(dg, hc1, res_filters.clone());
            }
        }
    }
    for cg in super::seeds::build_early_gateoff_click_seeds(ref_wav, sr, eff_pitch, ms, gt_hr) {
        push_g3(cg, 0.0, vec![FilterSpec::default()]);
    }

    // Crisp transient / click + combined-wave + Noise shimmer layer 3 candidates
    for &(w, n, rm) in &[
        (0x81u8, 0xD8u8, 1.498f32),
        (0x81, 0xDF, 1.498),
        (0x51, 0x80 | ((c_note + 7).clamp(6, 95) as u8), 1.498),
        (0x11, 0x80 | (c_note.clamp(6, 95) as u8), 1.498),
    ] {
        for &(ad_v, sr_v) in &[(0x03u8, 0x03u8), (0x06, 0x06), (0x09, 0x28)] {
            push_g3(
                make_drum_genome(&[(w, n)], 0x0400, -1, ad_v, sr_v, gt_hr, rm, eff_pitch, ms),
                0.0,
                res_filters.clone(),
            );
        }
    }

    let eval_3v_mix_opt = |y3_l: &[f32], y3_s_opt: Option<&[f32]>, v3: u8| -> f32 {
        let mix_l = mix_fixed_and_layer_vol(&y12_l, v12_sum, y3_l, v3);
        let l_long = compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&mix_l, sr), None);
        if y12_s_opt.is_none() && y3_s_opt.is_none() {
            return l_long;
        }
        let y12_s = y12_s_opt.as_deref().unwrap_or(&y12_l);
        let y3_s = y3_s_opt.unwrap_or(y3_l);
        let mix_s = mix_fixed_and_layer_vol(y12_s, v12_sum, y3_s, v3);
        DRUM_GATE_LONG_W * l_long
            + DRUM_GATE_SHORT_W
                * compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&mix_s, sr), None)
    };

    let eval_g3_group = |&(ref g3, det3, ref flist): &(SidGenome, f32, Vec<FilterSpec>)| {
        let g3_same = drum_dual_gate_identical(g3, gate_long, gate_short);
        let (dry_l, nf_l, t0_l, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            g3, eff_pitch, gate_long, 1.0, 1, true, det3, aa_decim, Some(target_sec + 0.025),
        );
        let (dry_s, nf_s, t0_s, _) = if g3_same {
            (Vec::new(), 0, false, 0.0)
        } else {
            renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                g3, eff_pitch, gate_short, 1.0, 1, true, det3, aa_decim, Some(target_sec + 0.025),
            )
        };
        let mut best_l = f32::INFINITY;
        let mut best_f = FilterSpec::default();
        let mut best_v = 8u8;
        for &fspec in flist {
            let mut y3_l = renderer.apply_filter_to_dry_ex(&dry_l, nf_l, t0_l, active_filter_opt(&fspec), g3.role_ch, true, aa_decim, eff_pitch);
            if y3_l.len() > n_target { y3_l.truncate(n_target); } else if y3_l.len() < n_target { y3_l.resize(n_target, 0.0); }
            let y3_s_opt = if g3_same {
                None
            } else {
                let mut y3_s = renderer.apply_filter_to_dry_ex(&dry_s, nf_s, t0_s, active_filter_opt(&fspec), g3.role_ch, true, aa_decim, eff_pitch);
                if y3_s.len() > n_target { y3_s.truncate(n_target); } else if y3_s.len() < n_target { y3_s.resize(n_target, 0.0); }
                Some(y3_s)
            };
            for &v3 in &[4u8, 8, 12, 15] {
                let lv = eval_3v_mix_opt(&y3_l, y3_s_opt.as_deref(), v3);
                if lv < best_l {
                    best_l = lv;
                    best_f = fspec;
                    best_v = v3;
                }
            }
        }
        (best_l, *g3, det3, best_f, best_v)
    };

    let group_results: Vec<(f32, SidGenome, f32, FilterSpec, u8)> = if use_par {
        g3_pool.par_iter().map(eval_g3_group).collect()
    } else {
        g3_pool.iter().map(eval_g3_group).collect()
    };

    let mut ranked = group_results;
    ranked.sort_by(|a, b| a.0.total_cmp(&b.0));
    if let Some(&(mut best_l, mut bg3, mut bdet3, mut bf3, mut bv3)) = ranked.first() {
        let eval_g3_pair = |g3: &SidGenome, det3: f32, f3: &FilterSpec, v3: u8| -> f32 {
            let y3_l = render_drum_wav_for_gate_detuned(g3, active_filter_opt(f3), eff_pitch, gate_long, det3, n_target, &renderer);
            let y3_s_opt = if drum_dual_gate_identical(g3, gate_long, gate_short) {
                None
            } else {
                Some(render_drum_wav_for_gate_detuned(g3, active_filter_opt(f3), eff_pitch, gate_short, det3, n_target, &renderer))
            };
            eval_3v_mix_opt(&y3_l, y3_s_opt.as_deref(), v3)
        };
        let eval_g3_cands = |cands: &[SidGenome], det3: f32, f3: &FilterSpec, v3: u8| -> Vec<f32> {
            if use_par {
                cands.par_iter().map(|g| eval_g3_pair(g, det3, f3, v3)).collect()
            } else {
                cands.iter().map(|g| eval_g3_pair(g, det3, f3, v3)).collect()
            }
        };
        // Polish vol3 (1..=15) in parallel without re-rendering g3
        {
            let y3_l_v = render_drum_wav_for_gate_detuned(&bg3, active_filter_opt(&bf3), eff_pitch, gate_long, bdet3, n_target, &renderer);
            let y3_s_v_opt = if drum_dual_gate_identical(&bg3, gate_long, gate_short) {
                None
            } else {
                Some(render_drum_wav_for_gate_detuned(&bg3, active_filter_opt(&bf3), eff_pitch, gate_short, bdet3, n_target, &renderer))
            };
            let vols3: [u8; 15] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
            let v3_scores: Vec<(f32, u8)> = if use_par {
                vols3.par_iter().map(|&v| (eval_3v_mix_opt(&y3_l_v, y3_s_v_opt.as_deref(), v), v)).collect()
            } else {
                vols3.iter().map(|&v| (eval_3v_mix_opt(&y3_l_v, y3_s_v_opt.as_deref(), v), v)).collect()
            };
            if let Some((vl, vv)) = v3_scores.into_iter().min_by(|a, b| a.0.total_cmp(&b.0)) {
                if vl < best_l { best_l = vl; bv3 = vv; }
            }
        }
        let df_cands: Vec<SidGenome> = detect_drum_signal_delay_frames(ref_wav, sr, ms)
            .into_iter()
            .map(|df| {
                let mut tg = crate::sid_model::with_silent_delay(&bg3, df);
                sanitize_drum_genome(&mut tg, eff_pitch, ms);
                tg
            })
            .collect();
        for (lv, tg) in eval_g3_cands(&df_cands, bdet3, &bf3, bv3).into_iter().zip(df_cands) {
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        let cur_a3 = (bg3.ad >> 4) & 0x0F;
        let d_now = bg3.ad & 0x0F;
        let a3_cands: Vec<SidGenome> = (0..=8u8)
            .filter(|&a| a != cur_a3)
            .map(|a| { let mut tg = bg3; tg.ad = (a << 4) | d_now; tg })
            .collect();
        for (lv, tg) in eval_g3_cands(&a3_cands, bdet3, &bf3, bv3).into_iter().zip(a3_cands) {
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        let a_now = bg3.ad & 0xF0;
        let cur_d3 = bg3.ad & 0x0F;
        let d3_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&d| d != cur_d3)
            .map(|d| { let mut tg = bg3; tg.ad = a_now | d; tg })
            .collect();
        for (lv, tg) in eval_g3_cands(&d3_cands, bdet3, &bf3, bv3).into_iter().zip(d3_cands) {
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        let cur_s3 = (bg3.sr >> 4) & 0x0F;
        let r_now = bg3.sr & 0x0F;
        let s3_cands: Vec<SidGenome> = [0u8, 4, 8, 12, 15]
            .iter()
            .copied()
            .filter(|&s| s != cur_s3)
            .map(|s| { let mut tg = bg3; tg.sr = (s << 4) | r_now; tg })
            .collect();
        for (lv, tg) in eval_g3_cands(&s3_cands, bdet3, &bf3, bv3).into_iter().zip(s3_cands) {
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        let s_now = (bg3.sr >> 4) & 0x0F;
        let cur_r3 = bg3.sr & 0x0F;
        let r3_cands: Vec<SidGenome> = (0..=15u8)
            .filter(|&r| r != cur_r3)
            .map(|r| { let mut tg = bg3; tg.sr = (s_now << 4) | r; tg })
            .collect();
        for (lv, tg) in eval_g3_cands(&r3_cands, bdet3, &bf3, bv3).into_iter().zip(r3_cands) {
            if lv < best_l { best_l = lv; bg3 = tg; }
        }
        if (0x10..0xF0).contains(&bg3.wt_wave[0]) && (bg3.wt_wave[0] & 0xF0) != 0x80 {
            let det_cands: Vec<f32> = [-25.0f32, -10.0, -3.0, 3.0, 10.0, 25.0]
                .iter()
                .filter_map(|&dd| {
                    let d = (bdet3 + dd).clamp(-50.0, 50.0);
                    ((d - bdet3).abs() > 1e-3).then_some(d)
                })
                .collect();
            if !det_cands.is_empty() {
                let det_losses: Vec<f32> = if use_par {
                    det_cands.par_iter().map(|&d| eval_g3_pair(&bg3, d, &bf3, bv3)).collect()
                } else {
                    det_cands.iter().map(|&d| eval_g3_pair(&bg3, d, &bf3, bv3)).collect()
                };
                for (lv, d) in det_losses.into_iter().zip(det_cands) {
                    if lv < best_l { best_l = lv; bdet3 = d; }
                }
            }
        }
        polish_drum_layer_filter_dry_cached(
            &bg3, &mut bf3, &mut best_l, bdet3, eff_pitch, gate_long, gate_short, n_target,
            &renderer, aa_decim, use_par, Some(&[0u8, 3, 6, 10, 14]),
            |y3_l, y3_s_opt| eval_3v_mix_opt(y3_l, y3_s_opt, bv3),
        );
        type Drum3vLayerState = (
            SidGenome,
            FilterSpec,
            f32,
            u8,
            SidGenome,
            FilterSpec,
            f32,
            u8,
            SidGenome,
            FilterSpec,
            f32,
            u8,
        );
        // Helper: Joint-SA across all 3 layers (L1, L2, L3) with per-layer WAV caching (A1) & D7 dual-gate skip
        let run_3v_joint_sa = |init_state: Drum3vLayerState,
                               init_loss: f32,
                               n_steps: usize,
                               seed: u64|
         -> (f32, Drum3vLayerState) {
            let mut rng_3 = SmallRng::seed_from_u64(seed);
            let mut cur_3_l = init_loss;
            let mut best_3_l = init_loss;
            let mut cur_3 = init_state;
            let mut best_3 = init_state;
            let render_layer_pair = |g: &SidGenome, f: &FilterSpec, det: f32| -> (Vec<f32>, Option<Vec<f32>>) {
                let f_opt = active_filter_opt(f);
                let yl = render_drum_wav_for_gate_detuned(g, f_opt, eff_pitch, gate_long, det, n_target, &renderer);
                let ys_opt = if drum_dual_gate_identical(g, gate_long, gate_short) {
                    None
                } else {
                    Some(render_drum_wav_for_gate_detuned(g, f_opt, eff_pitch, gate_short, det, n_target, &renderer))
                };
                (yl, ys_opt)
            };
            let (mut c3_l1_l, mut c3_l1_s_opt) = render_layer_pair(&cur_3.0, &cur_3.1, cur_3.2);
            let (mut c3_l2_l, mut c3_l2_s_opt) = render_layer_pair(&cur_3.4, &cur_3.5, cur_3.6);
            let (mut c3_l3_l, mut c3_l3_s_opt) = render_layer_pair(&cur_3.8, &cur_3.9, cur_3.10);
            let j3_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];

            for s_idx in 0..n_steps {
                let mut nxt = cur_3;
                let pick = rng_3.random_range(0..3);
                let (g_mut, f_mut, d_mut, v_mut) = match pick {
                    0 => (&mut nxt.0, &mut nxt.1, &mut nxt.2, &mut nxt.3),
                    1 => (&mut nxt.4, &mut nxt.5, &mut nxt.6, &mut nxt.7),
                    _ => (&mut nxt.8, &mut nxt.9, &mut nxt.10, &mut nxt.11),
                };
                match rng_3.random_range(0..7) {
                    0 => {
                        let a = ((g_mut.ad >> 4) as i32 + rng_3.random_range(-2..=2)).clamp(0, 8) as u8;
                        let d = ((g_mut.ad & 0x0F) as i32 + rng_3.random_range(-2..=2)).clamp(0, 15) as u8;
                        let s = (((g_mut.sr >> 4) & 0x0F) as i32 + rng_3.random_range(-3..=3)).clamp(0, 15) as u8;
                        let r = ((g_mut.sr & 0x0F) as i32 + rng_3.random_range(-3..=3)).clamp(0, 15) as u8;
                        g_mut.ad = (a << 4) | d;
                        g_mut.sr = (s << 4) | r;
                    }
                    1 => mutate_drum_wt_structural(g_mut, &mut rng_3, eff_pitch, ms),
                    2 => {
                        if f_mut.filt_enabled == 0 {
                            *f_mut = FilterSpec {
                                filt_enabled: 1,
                                filt_mode: j3_modes[rng_3.random_range(0..j3_modes.len())],
                                filt_cutoff: rng_3.random_range(0x20u8..=0xE8u8),
                                filt_res: rng_3.random_range(1u8..=13u8),
                                filt_voice_mask: 0x07,
                                ..FilterSpec::default()
                            };
                        } else {
                            if rng_3.random_range(0..4) == 0 {
                                f_mut.filt_mode = j3_modes[rng_3.random_range(0..j3_modes.len())];
                            }
                            if rng_3.random_range(0..4) == 0 {
                                match rng_3.random_range(0..3) {
                                    0 => {
                                        f_mut.filt_env_ticks = 0;
                                        f_mut.filt_env_step = 0;
                                        f_mut.filt_stage2_delay = 0;
                                    }
                                    1 => {
                                        f_mut.filt_stage2_delay = 0;
                                        f_mut.filt_env_ticks = rng_3.random_range(4..=12);
                                        f_mut.filt_env_start = rng_3.random_range(0x20u8..=0xE8u8);
                                        let st = rng_3.random_range(-16i8..=16i8);
                                        f_mut.filt_env_step = if st == 0 { -10 } else { st };
                                    }
                                    _ => {
                                        f_mut.filt_env_ticks = 0;
                                        f_mut.filt_env_step = 0;
                                        f_mut.filt_stage2_delay = rng_3.random_range(1u8..=3u8);
                                        f_mut.filt_stage2_mode = j3_modes[rng_3.random_range(0..j3_modes.len())];
                                        f_mut.filt_stage2_cutoff = rng_3.random_range(0x24u8..=0xE0u8);
                                        f_mut.filt_stage2_res_mask = (rng_3.random_range(1u8..=12u8) << 4) | 0x07;
                                        if rng_3.random_range(0..3) == 0 {
                                            f_mut.filt_mode = 0x00; // DRY attack -> filtered body
                                        }
                                    }
                                }
                            }
                            f_mut.filt_cutoff = ((f_mut.filt_cutoff as i32) + rng_3.random_range(-16..=16)).clamp(0x04, 0xFF) as u8;
                            f_mut.filt_res = ((f_mut.filt_res as i32) + rng_3.random_range(-3..=3)).clamp(0, 15) as u8;
                        }
                        sanitize_drum_filter(f_mut);
                    }
                    3 => {
                        *v_mut = ((*v_mut as i32) + rng_3.random_range(-3..=3)).clamp(1, 15) as u8;
                    }
                    4 if genome_uses_pulse(g_mut) => {
                        g_mut.pt_init = ((g_mut.pt_init as i32) + rng_3.random_range(-128..=128)).clamp(0x0018, 0x0FC0) as u16;
                    }
                    5 => {
                        // ±50c microtuning on ALL 3 layers (including L1!) for sharp modal drums
                        *d_mut = (*d_mut + rng_3.random_range(-14.0f32..=14.0f32)).clamp(-50.0, 50.0);
                    }
                    _ => {
                        let n = (g_mut.wt_len as usize).min(16);
                        if n > 0 && (0x10..0xF0).contains(&g_mut.wt_wave[0]) && g_mut.wt_note[0] > 0x80 {
                            g_mut.wt_note[0] = 0x80 | (((g_mut.wt_note[0] & 0x7F) as i32 + rng_3.random_range(-4..=4)).clamp(6, 95) as u8);
                        }
                    }
                }
                sanitize_drum_genome(&mut nxt.0, eff_pitch, ms);
                sanitize_drum_genome(&mut nxt.4, eff_pitch, ms);
                sanitize_drum_genome(&mut nxt.8, eff_pitch, ms);
                let ch1 = nxt.0 != cur_3.0 || nxt.1 != cur_3.1 || (nxt.2 - cur_3.2).abs() > 1e-4;
                let ch2 = nxt.4 != cur_3.4 || nxt.5 != cur_3.5 || (nxt.6 - cur_3.6).abs() > 1e-4;
                let ch3 = nxt.8 != cur_3.8 || nxt.9 != cur_3.9 || (nxt.10 - cur_3.10).abs() > 1e-4;
                if !ch1 && !ch2 && !ch3 && nxt.3 == cur_3.3 && nxt.7 == cur_3.7 && nxt.11 == cur_3.11 {
                    continue;
                }
                let new_l1 = if ch1 { Some(render_layer_pair(&nxt.0, &nxt.1, nxt.2)) } else { None };
                let new_l2 = if ch2 { Some(render_layer_pair(&nxt.4, &nxt.5, nxt.6)) } else { None };
                let new_l3 = if ch3 { Some(render_layer_pair(&nxt.8, &nxt.9, nxt.10)) } else { None };
                let (l1_l, l1_s_opt) = match &new_l1 { Some((l, s)) => (l.as_slice(), s.as_deref()), None => (c3_l1_l.as_slice(), c3_l1_s_opt.as_deref()) };
                let (l2_l, l2_s_opt) = match &new_l2 { Some((l, s)) => (l.as_slice(), s.as_deref()), None => (c3_l2_l.as_slice(), c3_l2_s_opt.as_deref()) };
                let (l3_l, l3_s_opt) = match &new_l3 { Some((l, s)) => (l.as_slice(), s.as_deref()), None => (c3_l3_l.as_slice(), c3_l3_s_opt.as_deref()) };
                let mix12_l = mix_fixed_and_layer_vol(l1_l, layer_vol_to_gain(nxt.3), l2_l, nxt.7);
                let v12 = layer_vol_to_gain(nxt.3) + layer_vol_to_gain(nxt.7);
                let mix_l = mix_fixed_and_layer_vol(&mix12_l, v12, l3_l, nxt.11);
                let l_long = compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&mix_l, sr), None);
                let lv = if l1_s_opt.is_none() && l2_s_opt.is_none() && l3_s_opt.is_none() {
                    l_long
                } else {
                    let l1_s = l1_s_opt.unwrap_or(l1_l);
                    let l2_s = l2_s_opt.unwrap_or(l2_l);
                    let l3_s = l3_s_opt.unwrap_or(l3_l);
                    let mix12_s = mix_fixed_and_layer_vol(l1_s, layer_vol_to_gain(nxt.3), l2_s, nxt.7);
                    let mix_s = mix_fixed_and_layer_vol(&mix12_s, v12, l3_s, nxt.11);
                    DRUM_GATE_LONG_W * l_long
                        + DRUM_GATE_SHORT_W * compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&mix_s, sr), None)
                };
                let temp = (0.14 * (1.0 - (s_idx as f32) / (n_steps.max(1) as f32))).max(0.01);
                let delta = lv - cur_3_l;
                if delta < -1e-4 || (delta > 0.0 && rng_3.random::<f32>() < (-delta / temp).exp()) {
                    cur_3_l = lv;
                    cur_3 = nxt;
                    if let Some((l, s)) = new_l1 { c3_l1_l = l; c3_l1_s_opt = s; }
                    if let Some((l, s)) = new_l2 { c3_l2_l = l; c3_l2_s_opt = s; }
                    if let Some((l, s)) = new_l3 { c3_l3_l = l; c3_l3_s_opt = s; }
                    if lv < best_3_l {
                        best_3_l = lv;
                        best_3 = nxt;
                    }
                }
            }
            (best_3_l, best_3)
        };

        let steps_a = (iterations as usize * 2 / 3).clamp(80, 140);
        let steps_b = (iterations as usize / 2).clamp(60, 100);
        let init_a = (out.g1, out.f1, out.detune1_cents, out.vol1, out.g2, out.f2, out.detune2_cents, out.vol2, bg3, bf3, bdet3, bv3);

        // Path B prep: True 3-Mode Spectral Start Triple from 4096-pt FFT inharmonic partials
        // (falling back to log48 fine_spec_db peaks if fewer than 2 partials are extracted).
        let mut sel_hz: Vec<f64> = partials_3v.iter().map(|p| p.freq_hz).take(3).collect();
        if sel_hz.len() < 2 {
            let mut peaks48: Vec<(f32, f64)> = Vec::new();
            for bi in 1..(FINE_SPEC_BINS - 1) {
                let v = ref_feat.fine_spec_db[bi];
                if v >= ref_feat.fine_spec_db[bi - 1] && v >= ref_feat.fine_spec_db[bi + 1] && v > -36.0 {
                    peaks48.push((v, log48_bin_bounds(bi).1));
                }
            }
            peaks48.sort_by(|a, b| b.0.total_cmp(&a.0));
            for &(_, hz) in &peaks48 {
                if sel_hz.iter().all(|&p| (hz / p).max(p / hz) > 1.18) {
                    sel_hz.push(hz);
                    if sel_hz.len() == 3 {
                        break;
                    }
                }
            }
        }

        let run_path_b = || -> Option<(f32, Drum3vLayerState)> {
            if sel_hz.len() < 2 {
                return None;
            }
            let f1_hz = sel_hz[0];
            let f2_hz = sel_hz[1];
            let f3_hz = if sel_hz.len() >= 3 { sel_hz[2] } else { (f2_hz * 1.618).min(3800.0) };
            let (n1, c1) = hz_to_gt2_note_and_cents(f1_hz as f32);
            let (n2, c2) = hz_to_gt2_note_and_cents(f2_hz as f32);
            let (n3, c3) = hz_to_gt2_note_and_cents(f3_hz as f32);
            let m_g1 = make_drum_genome(&[(0x11, 0x80 | (n1 & 0x7F).clamp(6, 95))], 0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms);
            let m_f1 = FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: hz_to_gt2_cutoff_byte(f1_hz as f32, is_6581), filt_res: 6, filt_voice_mask: 0x07, ..Default::default() };
            let m_g2 = make_drum_genome(&[(0x51, 0x80 | (n2 & 0x7F).clamp(6, 95))], 0x0048, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms);
            let m_f2 = FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: hz_to_gt2_cutoff_byte(f2_hz as f32, is_6581), filt_res: 7, filt_voice_mask: 0x07, ..Default::default() };
            let m_g3_tonal = make_drum_genome(&[(0x41, 0x80 | (n3 & 0x7F).clamp(6, 95))], 0x0024, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms);
            let m_f3_tonal = FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: hz_to_gt2_cutoff_byte(f3_hz as f32, is_6581), filt_res: 6, filt_voice_mask: 0x07, ..Default::default() };
            let m_g3_noise = make_drum_genome(&[(0x81, 0xD8)], 0x0400, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms);
            let m_f3_noise = FilterSpec { filt_enabled: 1, filt_mode: 0xC0, filt_cutoff: 0x88, filt_res: 6, filt_voice_mask: 0x07, ..Default::default() };

            let triple_cands = [
                (m_g1, m_f1, c1, 15u8, m_g2, m_f2, c2, 11u8, m_g3_tonal, m_f3_tonal, c3, 9u8),
                (m_g1, m_f1, c1, 15u8, m_g2, m_f2, c2, 10u8, m_g3_noise, m_f3_noise, 0.0f32, 11u8),
            ];
            let mut best_modal_init: Option<(f32, Drum3vLayerState)> = None;
            for tc in triple_cands {
                let l1_l = render_drum_wav_for_gate_detuned(&tc.0, active_filter_opt(&tc.1), eff_pitch, gate_long, tc.2, n_target, &renderer);
                let l2_l = render_drum_wav_for_gate_detuned(&tc.4, active_filter_opt(&tc.5), eff_pitch, gate_long, tc.6, n_target, &renderer);
                let l3_l = render_drum_wav_for_gate_detuned(&tc.8, active_filter_opt(&tc.9), eff_pitch, gate_long, tc.10, n_target, &renderer);
                let m12_l = mix_fixed_and_layer_vol(&l1_l, layer_vol_to_gain(tc.3), &l2_l, tc.7);
                let v12 = layer_vol_to_gain(tc.3) + layer_vol_to_gain(tc.7);
                let ml = mix_fixed_and_layer_vol(&m12_l, v12, &l3_l, tc.11);
                let l_long = compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&ml, sr), None);
                let lv = if drum_dual_gate_identical(&tc.0, gate_long, gate_short)
                    && drum_dual_gate_identical(&tc.4, gate_long, gate_short)
                    && drum_dual_gate_identical(&tc.8, gate_long, gate_short)
                {
                    l_long
                } else {
                    let l1_s = render_drum_wav_for_gate_detuned(&tc.0, active_filter_opt(&tc.1), eff_pitch, gate_short, tc.2, n_target, &renderer);
                    let l2_s = render_drum_wav_for_gate_detuned(&tc.4, active_filter_opt(&tc.5), eff_pitch, gate_short, tc.6, n_target, &renderer);
                    let l3_s = render_drum_wav_for_gate_detuned(&tc.8, active_filter_opt(&tc.9), eff_pitch, gate_short, tc.10, n_target, &renderer);
                    let m12_s = mix_fixed_and_layer_vol(&l1_s, layer_vol_to_gain(tc.3), &l2_s, tc.7);
                    let ms_w = mix_fixed_and_layer_vol(&m12_s, v12, &l3_s, tc.11);
                    DRUM_GATE_LONG_W * l_long
                        + DRUM_GATE_SHORT_W * compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&ms_w, sr), None)
                };
                if best_modal_init.as_ref().is_none_or(|b| lv < b.0) {
                    best_modal_init = Some((lv, tc));
                }
            }
            best_modal_init.map(|(ml_init, ms_init)| {
                run_3v_joint_sa(ms_init, ml_init, steps_b, 0x7A7A_3333 ^ (eff_pitch as u64))
            })
        };

        let ((mut fin_l, mut fin_s), path_b_res) = if use_par {
            rayon::join(
                || run_3v_joint_sa(init_a, best_l, steps_a, 0x3D3D_3D3D ^ (bg3.ad as u64)),
                run_path_b,
            )
        } else {
            (
                run_3v_joint_sa(init_a, best_l, steps_a, 0x3D3D_3D3D ^ (bg3.ad as u64)),
                run_path_b(),
            )
        };
        if let Some((ml_fin, ms_fin)) = path_b_res {
            if ml_fin < fin_l {
                fin_l = ml_fin;
                fin_s = ms_fin;
            }
        }

        best_l = fin_l;
        out.g1 = fin_s.0; out.f1 = fin_s.1; out.detune1_cents = fin_s.2; out.vol1 = fin_s.3;
        out.g2 = fin_s.4; out.f2 = fin_s.5; out.detune2_cents = fin_s.6; out.vol2 = fin_s.7;
        bg3 = fin_s.8; bf3 = fin_s.9; bdet3 = fin_s.10; bv3 = fin_s.11;
        if best_l <= out.loss_2sid - 0.010 {
            out.g3 = bg3;
            out.f3 = bf3;
            out.detune3_cents = bdet3;
            out.vol3 = bv3;
            out.loss_3sid = best_l;
            out.has_3sid = 1;
        }
    }

    out
}

/// Optimizes a real Single-SID `SameChip2v` drum with per-Voice `$D417` filter routing:
/// tests both `(L1=F1 + L2=DRY)` and `(L1=F2 + L2=DRY)` (swapped), polishes the DRY layer's
/// ADSR, waveform, pulse width, ring-mod ratio, delay, and volume for unfiltered operation,
/// and finishes with a short Joint-SA keeping the shared `$D417` constraint intact.
#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_same_chip_2v(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Drum2SidResult {
    optimize_drum_same_chip_2v_with_feat(
        ref_wav,
        sample,
        res2,
        sample_rate,
        is_6581,
        multispeed,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
fn optimize_drum_same_chip_2v_with_feat(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    precomputed_ref_feat: Option<&DrumAudioFeatures>,
) -> Drum2SidResult {
    let mut out = Drum2SidResult {
        g1: res2.g1,
        f1: res2.f1,
        loss_1v: res2.loss_1v,
        has_2sid: 0,
        vol2: 0,
        _pad0: 0,
        g2: SidGenome::default(),
        f2: FilterSpec::default(),
        loss_2sid: res2.loss_1v,
        detune2_cents: 0.0,
    };
    if res2.has_2sid == 0 || ref_wav.is_empty() {
        return out;
    }

    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let owned_ref_feat;
    let ref_feat = match precomputed_ref_feat {
        Some(rf) => rf,
        None => {
            owned_ref_feat = compute_drum_audio_features(ref_wav, sr);
            &owned_ref_feat
        }
    };
    let eff_pitch = sample.midi_pitch;
    let use_par = should_use_rayon(0);
    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 2.20);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);

    // Direct case: already valid on 1 SID chip (same $D418 volume AND L2 is DRY or shares identical filter)
    let already_same_chip = res2.vol2 == 15
        && (res2.f2.filt_enabled == 0
            || (res2.f1.filt_enabled != 0
                && res2.f1.filt_mode == res2.f2.filt_mode
                && res2.f1.filt_cutoff == res2.f2.filt_cutoff
                && res2.f1.filt_res == res2.f2.filt_res
                && res2.f1.filt_env_ticks == res2.f2.filt_env_ticks
                && res2.f1.filt_stage2_delay == res2.f2.filt_stage2_delay));
    if already_same_chip {
        return *res2;
    }

    let dry_f = FilterSpec::default();
    let routings: [(SidGenome, FilterSpec, SidGenome, f32, u8, u64); 2] = [
        (res2.g1, res2.f1, res2.g2, res2.detune2_cents, 15, 0x5C01_A001),
        (res2.g2, res2.f2, res2.g1, -res2.detune2_cents, 15, 0x5C02_B002),
    ];

    let eval_routing = |(init_gf, init_ff, init_gd, init_det, init_vol, salt): (SidGenome, FilterSpec, SidGenome, f32, u8, u64)|
        -> (f32, SidGenome, FilterSpec, SidGenome, f32, u8)
    {
        let mut gf = init_gf;
        let mut ff = init_ff;
        let mut gd = init_gd;
        strip_drum_mod_bits(&mut gd);
        let mut det = init_det.clamp(-50.0, 50.0);
        let mut vol = init_vol.clamp(1, 15);
        let aa_sc = renderer.sr >= 44100;
        let target_sec_sc = n_target as f64 / (renderer.sr as f64);

        type DryPair = (Vec<f32>, usize, Option<(Vec<f32>, usize)>);
        let synth_dry_pair = |g: &SidGenome, d_cents: f32| -> DryPair {
            let (dl, nfl, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                g, eff_pitch, gate_long, 1.0, 1, true, d_cents, aa_sc, Some(target_sec_sc + 0.025),
            );
            let short_opt = if drum_dual_gate_identical(g, gate_long, gate_short) {
                None
            } else {
                let (ds, nfs, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                    g, eff_pitch, gate_short, 1.0, 1, true, d_cents, aa_sc, Some(target_sec_sc + 0.025),
                );
                Some((ds, nfs))
            };
            (dl, nfl, short_opt)
        };

        // True MOS 8580 / 6581 single-SID shared-filter & shared-$D418 evaluation (both voices at 1.0)
        let eval_shared_dry = |d1: &DryPair, d2: &DryPair, cf: &FilterSpec, _cv: u8| -> f32 {
            let f_opt = active_filter_opt(cf);
            let vmask = if f_opt.is_some() { 0x01u8 } else { 0x00u8 };
            let mut mix_l = renderer.apply_shared_single_sid_filter_ex(&[(&d1.0, 1.0f32), (&d2.0, 1.0f32)], d1.1.max(d2.1), f_opt, vmask, aa_sc, eff_pitch);
            if mix_l.len() > n_target { mix_l.truncate(n_target); } else if mix_l.len() < n_target { mix_l.resize(n_target, 0.0); }
            let l_long = compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&mix_l, sr), None);
            if d1.2.is_none() && d2.2.is_none() {
                return l_long;
            }
            let (d1_s, n1_s) = match &d1.2 { Some((s, n)) => (s.as_slice(), *n), None => (d1.0.as_slice(), d1.1) };
            let (d2_s, n2_s) = match &d2.2 { Some((s, n)) => (s.as_slice(), *n), None => (d2.0.as_slice(), d2.1) };
            let mut mix_s = renderer.apply_shared_single_sid_filter_ex(&[(d1_s, 1.0f32), (d2_s, 1.0f32)], n1_s.max(n2_s), f_opt, vmask, aa_sc, eff_pitch);
            if mix_s.len() > n_target { mix_s.truncate(n_target); } else if mix_s.len() < n_target { mix_s.resize(n_target, 0.0); }
            DRUM_GATE_LONG_W * l_long
                + DRUM_GATE_SHORT_W * compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&mix_s, sr), None)
        };

        let mut d1_cur = synth_dry_pair(&gf, 0.0);
        let mut d2_cur = synth_dry_pair(&gd, det);

        let eval_dry = |cg: &SidGenome, cd: f32, cv: u8| -> f32 {
            let d2 = synth_dry_pair(cg, cd);
            eval_shared_dry(&d1_cur, &d2, &ff, cv)
        };
        let eval_dry_cands = |cands: &[SidGenome], cd: f32, cv: u8| -> Vec<f32> {
            if use_par {
                cands.par_iter().map(|t| eval_dry(t, cd, cv)).collect()
            } else {
                cands.iter().map(|t| eval_dry(t, cd, cv)).collect()
            }
        };

        let mut cur_l = eval_shared_dry(&d1_cur, &d2_cur, &ff, vol);
        // 1. ADSR polish for DRY layer (shared $D418 volume stays 15)
        let cur_a = (gd.ad >> 4) & 0x0F;
        let d_now = gd.ad & 0x0F;
        let a_cands: Vec<SidGenome> = (0..=8u8).filter(|&a| a != cur_a).map(|a| { let mut t = gd; t.ad = (a << 4) | d_now; t }).collect();
        for (lv, tg) in eval_dry_cands(&a_cands, det, vol).into_iter().zip(a_cands) {
            if lv < cur_l { cur_l = lv; gd = tg; }
        }
        let a_now = gd.ad & 0xF0;
        let cur_d = gd.ad & 0x0F;
        let d_cands: Vec<SidGenome> = (0..=15u8).filter(|&d| d != cur_d).map(|d| { let mut t = gd; t.ad = a_now | d; t }).collect();
        for (lv, tg) in eval_dry_cands(&d_cands, det, vol).into_iter().zip(d_cands) {
            if lv < cur_l { cur_l = lv; gd = tg; }
        }
        let cur_s = (gd.sr >> 4) & 0x0F;
        let r_now = gd.sr & 0x0F;
        let s_cands: Vec<SidGenome> = [0u8, 3, 6, 9, 12, 15].iter().copied().filter(|&s| s != cur_s).map(|s| { let mut t = gd; t.sr = (s << 4) | r_now; t }).collect();
        for (lv, tg) in eval_dry_cands(&s_cands, det, vol).into_iter().zip(s_cands) {
            if lv < cur_l { cur_l = lv; gd = tg; }
        }
        let s_now = (gd.sr >> 4) & 0x0F;
        let cur_r = gd.sr & 0x0F;
        let r_cands: Vec<SidGenome> = (0..=15u8).filter(|&r| r != cur_r).map(|r| { let mut t = gd; t.sr = (s_now << 4) | r; t }).collect();
        for (lv, tg) in eval_dry_cands(&r_cands, det, vol).into_iter().zip(r_cands) {
            if lv < cur_l { cur_l = lv; gd = tg; }
        }
        // 3. Waveform & PW polish for DRY layer
        let wn = (gd.wt_len as usize).min(16);
        if wn > 0 && (0x10..0xF0).contains(&gd.wt_wave[0]) {
            let w_cands: Vec<SidGenome> = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81]
                .iter()
                .filter(|&&w| w != gd.wt_wave[0])
                .map(|&w| { let mut t = gd; t.wt_wave[0] = w; sanitize_drum_genome(&mut t, eff_pitch, ms); t })
                .collect();
            for (lv, tg) in eval_dry_cands(&w_cands, det, vol).into_iter().zip(w_cands) {
                if lv < cur_l { cur_l = lv; gd = tg; }
            }
        }
        if genome_uses_pulse(&gd) {
            let pw_cands: Vec<SidGenome> = [0x0024u16, 0x0048, 0x0100, 0x0200, 0x0380, 0x0500, 0x0700]
                .iter()
                .filter(|&&pw| pw != gd.pt_init)
                .map(|&pw| { let mut t = gd; t.pt_init = pw; sanitize_drum_genome(&mut t, eff_pitch, ms); t })
                .collect();
            if !pw_cands.is_empty() {
                for (lv, tg) in eval_dry_cands(&pw_cands, det, vol).into_iter().zip(pw_cands) {
                    if lv < cur_l { cur_l = lv; gd = tg; }
                }
            }
        }
        d2_cur = synth_dry_pair(&gd, det);
        // 4. Short 32-step Joint-SA with cached pre-filter dry buffers (A1) & true shared filter (B2)
        let mut rng_sc = SmallRng::seed_from_u64(salt ^ (gf.ad as u64) ^ ((gd.ad as u64) << 8));
        let mut cur_s = (gf, ff, gd, det, vol);
        let mut cur_sl = cur_l;
        let sc_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
        for s_idx in 0..32usize {
            let mut nxt = cur_s;
            let pick_dry = rng_sc.random_bool(0.65);
            if pick_dry {
                match rng_sc.random_range(0..5) {
                    0 => {
                        let a = ((nxt.2.ad >> 4) as i32 + rng_sc.random_range(-2..=2)).clamp(0, 8) as u8;
                        let d = ((nxt.2.ad & 0x0F) as i32 + rng_sc.random_range(-2..=2)).clamp(0, 15) as u8;
                        let s = (((nxt.2.sr >> 4) & 0x0F) as i32 + rng_sc.random_range(-3..=3)).clamp(0, 15) as u8;
                        let r = ((nxt.2.sr & 0x0F) as i32 + rng_sc.random_range(-3..=3)).clamp(0, 15) as u8;
                        nxt.2.ad = (a << 4) | d;
                        nxt.2.sr = (s << 4) | r;
                    }
                    1 => mutate_drum_wt_structural(&mut nxt.2, &mut rng_sc, eff_pitch, ms),
                    2 if genome_uses_pulse(&nxt.2) => {
                        nxt.2.pt_init = ((nxt.2.pt_init as i32) + rng_sc.random_range(-128..=128)).clamp(0x0018, 0x0FC0) as u16;
                    }
                    3 => {
                        let d = ((nxt.2.ad & 0x0F) as i32 + rng_sc.random_range(-3..=3)).clamp(0, 15) as u8;
                        let s = (((nxt.2.sr >> 4) & 0x0F) as i32 + rng_sc.random_range(-3..=3)).clamp(0, 15) as u8;
                        nxt.2.ad = (nxt.2.ad & 0xF0) | d;
                        nxt.2.sr = (s << 4) | (nxt.2.sr & 0x0F);
                    }
                    _ => {
                        nxt.3 = (nxt.3 + rng_sc.random_range(-10.0f32..=10.0f32)).clamp(-50.0, 50.0);
                    }
                }
            } else {
                match rng_sc.random_range(0..3) {
                    0 => {
                        let d = ((nxt.0.ad & 0x0F) as i32 + rng_sc.random_range(-2..=2)).clamp(0, 15) as u8;
                        nxt.0.ad = (nxt.0.ad & 0xF0) | d;
                    }
                    1 if nxt.1.filt_enabled != 0 => {
                        if rng_sc.random_range(0..4) == 0 {
                            nxt.1.filt_mode = sc_modes[rng_sc.random_range(0..sc_modes.len())];
                        }
                        if rng_sc.random_range(0..4) == 0 {
                            match rng_sc.random_range(0..3) {
                                0 => {
                                    nxt.1.filt_env_ticks = 0;
                                    nxt.1.filt_env_step = 0;
                                    nxt.1.filt_stage2_delay = 0;
                                }
                                1 => {
                                    nxt.1.filt_stage2_delay = 0;
                                    nxt.1.filt_env_ticks = rng_sc.random_range(4..=12);
                                    nxt.1.filt_env_start = rng_sc.random_range(0x20u8..=0xE8u8);
                                    let st = rng_sc.random_range(-16i8..=16i8);
                                    nxt.1.filt_env_step = if st == 0 { -10 } else { st };
                                }
                                _ => {
                                    nxt.1.filt_env_ticks = 0;
                                    nxt.1.filt_env_step = 0;
                                    nxt.1.filt_stage2_delay = rng_sc.random_range(1u8..=3u8);
                                    nxt.1.filt_stage2_mode = sc_modes[rng_sc.random_range(0..sc_modes.len())];
                                    nxt.1.filt_stage2_cutoff = rng_sc.random_range(0x24u8..=0xE0u8);
                                    nxt.1.filt_stage2_res_mask = (rng_sc.random_range(1u8..=12u8) << 4) | 0x07;
                                }
                            }
                        }
                        nxt.1.filt_cutoff = ((nxt.1.filt_cutoff as i32) + rng_sc.random_range(-14..=14)).clamp(0x04, 0xFF) as u8;
                        nxt.1.filt_res = ((nxt.1.filt_res as i32) + rng_sc.random_range(-2..=2)).clamp(0, 15) as u8;
                        sanitize_drum_filter(&mut nxt.1);
                    }
                    _ => mutate_drum_wt_structural(&mut nxt.0, &mut rng_sc, eff_pitch, ms),
                }
            }
            // Layer 1 (gd) in SameChip2v must never carry RingMod/HardSync bits.
            strip_drum_mod_bits(&mut nxt.2);
            sanitize_drum_genome(&mut nxt.0, eff_pitch, ms);
            sanitize_drum_genome(&mut nxt.2, eff_pitch, ms);
            let ch1 = nxt.0 != cur_s.0;
            let ch2 = nxt.2 != cur_s.2 || (nxt.3 - cur_s.3).abs() > 1e-4;
            if !ch1 && !ch2 && nxt.1 == cur_s.1 && nxt.4 == cur_s.4 {
                continue;
            }
            let new_d1 = if ch1 { Some(synth_dry_pair(&nxt.0, 0.0)) } else { None };
            let new_d2 = if ch2 { Some(synth_dry_pair(&nxt.2, nxt.3)) } else { None };
            let d1_ref = new_d1.as_ref().unwrap_or(&d1_cur);
            let d2_ref = new_d2.as_ref().unwrap_or(&d2_cur);
            let lv = eval_shared_dry(d1_ref, d2_ref, &nxt.1, nxt.4);
            let temp = (0.10 * (1.0 - (s_idx as f32) / 32.0)).max(0.01);
            let delta = lv - cur_sl;
            if delta < -1e-4 || (delta > 0.0 && rng_sc.random::<f32>() < (-delta / temp).exp()) {
                cur_sl = lv;
                cur_s = nxt;
                if let Some(d1) = new_d1 { d1_cur = d1; }
                if let Some(d2) = new_d2 { d2_cur = d2; }
                if lv < cur_l {
                    cur_l = lv;
                    gf = nxt.0;
                    ff = nxt.1;
                    gd = nxt.2;
                    det = nxt.3;
                    vol = nxt.4;
                }
            }
        }

        (cur_l, gf, ff, gd, det, vol)
    };

    let (r0, r1) = if use_par {
        rayon::join(|| eval_routing(routings[0]), || eval_routing(routings[1]))
    } else {
        (eval_routing(routings[0]), eval_routing(routings[1]))
    };
    let best_r = if r0.0 <= r1.0 { r0 } else { r1 };
    let best_sc_loss = best_r.0;
    let best_sc = Some((best_r.1, best_r.2, best_r.3, best_r.4, best_r.5));

    if let Some((bg1, bf1, bg2, bdet2, bvol2)) = best_sc {
        if best_sc_loss <= res2.loss_1v - 0.010 {
            out.g1 = bg1;
            out.f1 = bf1;
            out.g2 = bg2;
            out.f2 = dry_f;
            out.detune2_cents = bdet2;
            out.vol2 = bvol2;
            out.loss_2sid = best_sc_loss;
            out.has_2sid = 1;
        }
    }
    out
}

#[inline]
pub(super) fn drum_genome_has_mod_bits(g: &SidGenome) -> bool {
    if (0x10..0xF0).contains(&g.firstwave) && (g.firstwave & 0x06) != 0 {
        return true;
    }
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let wb = g.wt_wave[i];
        if (0x10..0xF0).contains(&wb) && (wb & 0x06) != 0 {
            return true;
        }
        if wb == 0xF7 && (0x10..0xF0).contains(&g.wt_note[i]) && (g.wt_note[i] & 0x06) != 0 {
            return true;
        }
    }
    false
}

/// Ensures at least one active waveform row carries RingMod (`0x04`) or HardSync (`0x02`).
fn ensure_drum_mod_bit(g: &mut SidGenome, fallback_mod_bit: u8) {
    if drum_genome_has_mod_bits(g) {
        return;
    }
    let bit = if (fallback_mod_bit & 0x06) != 0 {
        fallback_mod_bit & 0x06
    } else {
        0x04
    };
    let n = (g.wt_len as usize).min(16);
    for wb in &mut g.wt_wave[..n] {
        if (0x10..0xF0).contains(wb) && (*wb & 0xF0) != 0x80 {
            *wb |= bit;
            return;
        }
    }
    if n > 0 {
        let mut out_w = Vec::with_capacity((n + 1).min(16));
        let mut out_n = Vec::with_capacity((n + 1).min(16));
        out_w.push(0x11 | bit);
        out_n.push(0x00);
        for i in 0..n.min(15) {
            out_w.push(g.wt_wave[i]);
            out_n.push(g.wt_note[i]);
        }
        let new_len = out_w.len();
        g.wt_len = new_len as u8;
        g.wt_wave[..new_len].copy_from_slice(&out_w);
        g.wt_note[..new_len].copy_from_slice(&out_n);
        if g.wt_loop >= 0 {
            g.wt_loop = ((g.wt_loop as usize) + 1).min(new_len - 1) as i8;
        }
    } else {
        g.wt_len = 1;
        g.wt_wave[0] = 0x11 | bit;
        g.wt_note[0] = 0x00;
    }
}

/// Optimizes a real Single-SID `SameChip3v` drum tier (3 hardware voices on 1 SID chip,
/// shared `$D418` volume = 15, at most ONE shared `$D417` filter with per-voice routing mask).
///
/// Evaluates two hardware-legal configurations head-to-head and keeps the better one iff it
/// beats `min(loss_1v, sc2.loss_2sid)` by at least `0.010`:
/// - **Branch A (3 layers, `vol = [15, 15, 15]`):** 3 independent voices, ALL stripped of
///   RingMod/HardSync bits.
/// - **Branch B (2 layers, `vol = [15, 15, 0]`):** Layer 0 = RingMod/HardSync pair (2V, MUST
///   have mod bits active) + Layer 1 = 1 independent voice (NO mod bits), matching the melodic
///   `SameChip3v` convention in `autotune/same_chip.rs`.
#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_same_chip_3v(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    sc2: &Drum2SidResult,
    res3: &Drum3SidResult,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Drum3SidResult {
    optimize_drum_same_chip_3v_with_feat(
        ref_wav,
        sample,
        res2,
        sc2,
        res3,
        sample_rate,
        is_6581,
        multispeed,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
fn optimize_drum_same_chip_3v_with_feat(
    ref_wav: &[f32],
    sample: &NoteSample,
    res2: &Drum2SidResult,
    sc2: &Drum2SidResult,
    res3: &Drum3SidResult,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    precomputed_ref_feat: Option<&DrumAudioFeatures>,
) -> Drum3SidResult {
    let baseline_loss = res2
        .loss_1v
        .min(if sc2.has_2sid != 0 && sc2.loss_2sid.is_finite() {
            sc2.loss_2sid
        } else {
            f32::INFINITY
        });
    let mut out = Drum3SidResult {
        g1: res2.g1,
        f1: res2.f1,
        g2: if sc2.has_2sid != 0 {
            sc2.g2
        } else {
            SidGenome::default()
        },
        f2: FilterSpec::default(),
        detune1_cents: 0.0,
        detune2_cents: if sc2.has_2sid != 0 {
            sc2.detune2_cents
        } else {
            0.0
        },
        loss_2sid: baseline_loss,
        loss_3sid: baseline_loss,
        vol1: 15,
        vol2: if sc2.has_2sid != 0 { 15 } else { 0 },
        vol3: 0,
        has_3sid: 0,
        ..Drum3SidResult::default()
    };
    if ref_wav.is_empty() || !baseline_loss.is_finite() {
        return out;
    }

    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let owned_ref_feat;
    let ref_feat = match precomputed_ref_feat {
        Some(rf) => rf,
        None => {
            owned_ref_feat = compute_drum_audio_features(ref_wav, sr);
            &owned_ref_feat
        }
    };
    let eff_pitch = sample.midi_pitch;
    let use_par = should_use_rayon(0);
    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 2.20);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);
    let aa_sc = renderer.sr >= 44100;
    let target_sec_sc = n_target as f64 / (renderer.sr as f64);
    let dry_f = FilterSpec::default();
    let sc_modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
    let (gt_hr, _) = compute_physical_gatetimers(ms);
    let c_note = (eff_pitch - 12).clamp(0, 95);
    let partials_sc3 = super::seeds::extract_top_inharmonic_partials(ref_wav, sr, 3);
    let (active_dur_sc3, _onset_sc3, _crest_sc3) = super::seeds::compute_drum_active_span_and_crest(ref_wav, sr);

    type DryPair = (Vec<f32>, usize, Option<(Vec<f32>, usize)>);
    let synth_dry_pair = |g: &SidGenome, d_cents: f32| -> DryPair {
        let (dl, nfl, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            g,
            eff_pitch,
            gate_long,
            1.0,
            1,
            true,
            d_cents,
            aa_sc,
            Some(target_sec_sc + 0.025),
        );
        let short_opt = if drum_dual_gate_identical(g, gate_long, gate_short) {
            None
        } else {
            let (ds, nfs, _, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
                g,
                eff_pitch,
                gate_short,
                1.0,
                1,
                true,
                d_cents,
                aa_sc,
                Some(target_sec_sc + 0.025),
            );
            Some((ds, nfs))
        };
        (dl, nfl, short_opt)
    };

    let eval_shared_k = |drys: &[&DryPair], shared_f: &FilterSpec, vmask: u8| -> f32 {
        let f_opt = if shared_f.filt_enabled != 0 && vmask != 0 {
            Some(shared_f)
        } else {
            None
        };
        let refs_l: Vec<(&[f32], f32)> = drys.iter().map(|d| (d.0.as_slice(), 1.0f32)).collect();
        let max_nf_l = drys.iter().map(|d| d.1).max().unwrap_or(1);
        let mut mix_l = renderer.apply_shared_single_sid_filter_ex(
            &refs_l,
            max_nf_l,
            f_opt,
            vmask,
            aa_sc,
            eff_pitch,
        );
        if mix_l.len() > n_target {
            mix_l.truncate(n_target);
        } else if mix_l.len() < n_target {
            mix_l.resize(n_target, 0.0);
        }
        let l_long = compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&mix_l, sr), None);
        if drys.iter().all(|d| d.2.is_none()) {
            return l_long;
        }
        let mut refs_s: Vec<(&[f32], f32)> = Vec::with_capacity(drys.len());
        let mut max_nf_s = 1usize;
        for d in drys {
            let (sl, nf) = match &d.2 {
                Some((s, n)) => (s.as_slice(), *n),
                None => (d.0.as_slice(), d.1),
            };
            max_nf_s = max_nf_s.max(nf);
            refs_s.push((sl, 1.0f32));
        }
        let mut mix_s = renderer.apply_shared_single_sid_filter_ex(
            &refs_s,
            max_nf_s,
            f_opt,
            vmask,
            aa_sc,
            eff_pitch,
        );
        if mix_s.len() > n_target {
            mix_s.truncate(n_target);
        } else if mix_s.len() < n_target {
            mix_s.resize(n_target, 0.0);
        }
        DRUM_GATE_LONG_W * l_long
            + DRUM_GATE_SHORT_W
                * compute_drum_patch_loss(ref_feat, &compute_drum_audio_features(&mix_s, sr), None)
    };

    let mutate_shared_filter = |f: &mut FilterSpec, rng: &mut SmallRng| {
        if f.filt_enabled == 0 {
            *f = FilterSpec {
                filt_enabled: 1,
                filt_mode: sc_modes[rng.random_range(0..sc_modes.len())],
                filt_cutoff: rng.random_range(0x18u8..=0xD8u8),
                filt_res: rng.random_range(1u8..=12u8),
                filt_voice_mask: 0x07,
                ..Default::default()
            };
            return;
        }
        if rng.random_range(0..4) == 0 {
            f.filt_mode = sc_modes[rng.random_range(0..sc_modes.len())];
        }
        if rng.random_range(0..4) == 0 {
            match rng.random_range(0..3) {
                0 => {
                    f.filt_env_ticks = 0;
                    f.filt_env_step = 0;
                    f.filt_stage2_delay = 0;
                }
                1 => {
                    f.filt_stage2_delay = 0;
                    f.filt_env_ticks = rng.random_range(4..=12);
                    f.filt_env_start = rng.random_range(0x20u8..=0xE8u8);
                    let st = rng.random_range(-16i8..=16i8);
                    f.filt_env_step = if st == 0 { -10 } else { st };
                }
                _ => {
                    f.filt_env_ticks = 0;
                    f.filt_env_step = 0;
                    f.filt_stage2_delay = rng.random_range(1u8..=3u8);
                    f.filt_stage2_mode = sc_modes[rng.random_range(0..sc_modes.len())];
                    f.filt_stage2_cutoff = rng.random_range(0x24u8..=0xE0u8);
                    f.filt_stage2_res_mask = (rng.random_range(1u8..=12u8) << 4) | 0x07;
                }
            }
        }
        let kt = f.filt_res & 0xF0;
        let res = (((f.filt_res & 0x0F) as i32) + rng.random_range(-2..=2)).clamp(0, 15) as u8;
        f.filt_res = kt | (res & 0x0F);
        f.filt_cutoff = ((f.filt_cutoff as i32) + rng.random_range(-14..=14)).clamp(0x04, 0xFF) as u8;
        sanitize_drum_filter(f);
    };

    // --- Branch A: 3 independent voices on 1 SID (zero RingMod/HardSync bits on all 3 layers) ---
    let run_branch_a = || -> Option<Drum3SidResult> {
        let (mut init_gs, init_fs, init_ds) = if res3.has_3sid != 0 {
            (
                [res3.g1, res3.g2, res3.g3],
                [res3.f1, res3.f2, res3.f3],
                [0.0f32, res3.detune2_cents.clamp(-50.0, 50.0), res3.detune3_cents.clamp(-50.0, 50.0)],
            )
        } else if partials_sc3.len() >= 2 {
            // Seed 3-partial inharmonic triple directly even when CrossSid3v had no winner (PERC81 class).
            let p0 = partials_sc3[0].freq_hz;
            let p1 = partials_sc3[1].freq_hz;
            let p2 = partials_sc3.get(2).map_or((p1 * 1.618).min(12000.0), |p| p.freq_hz);
            let (n0, _) = hz_to_gt2_note_and_cents(p0 as f32);
            let (n1, d1c) = hz_to_gt2_note_and_cents(p1 as f32);
            let (n2, d2c) = hz_to_gt2_note_and_cents(p2 as f32);
            let g0 = make_drum_genome(&[(0x11, 0x80 | (n0 & 0x7F).clamp(6, 95))], 0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms);
            let g1 = make_drum_genome(&[(0x51, 0x80 | (n1 & 0x7F).clamp(6, 95))], 0x0048, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms);
            let g2 = make_drum_genome(&[(if p2 > 3800.0 { 0x41 } else { 0x11 }, 0x80 | (n2 & 0x7F).clamp(6, 95))], if p2 > 3800.0 { 0x0024 } else { 0x0400 }, -1, 0x07, 0x07, gt_hr, 1.498, eff_pitch, ms);
            let f_hi = FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: hz_to_gt2_cutoff_byte(p2 as f32, is_6581), filt_res: 9, filt_voice_mask: 0x07, ..Default::default() };
            let f_mid = FilterSpec { filt_enabled: 1, filt_mode: 0xA0, filt_cutoff: hz_to_gt2_cutoff_byte(p1 as f32, is_6581), filt_res: 7, filt_voice_mask: 0x07, ..Default::default() };
            ([g0, g1, g2], [dry_f, f_mid, f_hi], [0.0f32, d1c, d2c])
        } else {
            return None;
        };
        for g in &mut init_gs {
            strip_drum_mod_bits(g);
            sanitize_drum_genome(g, eff_pitch, ms);
        }
        let mut drys: [DryPair; 3] = [
            synth_dry_pair(&init_gs[0], 0.0),
            synth_dry_pair(&init_gs[1], init_ds[1]),
            synth_dry_pair(&init_gs[2], init_ds[2]),
        ];

        let mut shared_cands: Vec<FilterSpec> = Vec::with_capacity(4);
        for f in &init_fs {
            if f.filt_enabled != 0 && !shared_cands.contains(f) {
                shared_cands.push(*f);
            }
        }
        if shared_cands.is_empty() {
            shared_cands.push(dry_f);
        }

        let mut best_init: Option<(f32, FilterSpec, u8)> = None;
        let dry_refs = [&drys[0], &drys[1], &drys[2]];
        for sf in shared_cands {
            let masks: Vec<u8> = if sf.filt_enabled != 0 {
                let mut m0 = 0u8;
                for (i, fi) in init_fs.iter().enumerate() {
                    if *fi == sf {
                        m0 |= 1u8 << i;
                    }
                }
                vec![m0, 0x07, 0x01, 0x03, 0x02, 0x04]
            } else {
                vec![0x00]
            };
            for m in masks {
                let lv = eval_shared_k(&dry_refs, &sf, m);
                if best_init.as_ref().is_none_or(|b| lv < b.0) {
                    best_init = Some((lv, sf, m));
                }
            }
        }
        let (mut best_l, mut best_sf, mut best_mask) = best_init?;
        let mut best_gs = init_gs;
        let mut best_ds = init_ds;

        let mut cur_l = best_l;
        let mut cur_gs = best_gs;
        let mut cur_ds = best_ds;
        let mut cur_sf = best_sf;
        let mut cur_mask = best_mask;
        let mut rng = SmallRng::seed_from_u64(
            0x5C3A_0003u64 ^ (cur_gs[0].ad as u64) ^ ((cur_gs[2].ad as u64) << 16),
        );

        for step in 0..36usize {
            let mut nxt_gs = cur_gs;
            let mut nxt_ds = cur_ds;
            let mut nxt_sf = cur_sf;
            let mut nxt_mask = cur_mask;
            let pick = rng.random_range(0..3usize);
            let act = rng.random_range(0..100);
            if act < 35 {
                let g = &mut nxt_gs[pick];
                let a = ((g.ad >> 4) as i32 + rng.random_range(-2..=2)).clamp(0, 8) as u8;
                let d = ((g.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s = (((g.sr >> 4) & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let r = ((g.sr & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                g.ad = (a << 4) | d;
                g.sr = (s << 4) | r;
            } else if act < 55 {
                mutate_drum_wt_structural(&mut nxt_gs[pick], &mut rng, eff_pitch, ms);
            } else if act < 70 && genome_uses_pulse(&nxt_gs[pick]) {
                nxt_gs[pick].pt_init = ((nxt_gs[pick].pt_init as i32)
                    + rng.random_range(-160..=160))
                .clamp(0x0018, 0x0FC0) as u16;
            } else if act < 80 && pick > 0 {
                nxt_ds[pick] = (nxt_ds[pick] + rng.random_range(-10.0f32..=10.0)).clamp(-50.0, 50.0);
            } else if rng.random_bool(0.30) {
                nxt_mask ^= 1u8 << pick;
            } else {
                mutate_shared_filter(&mut nxt_sf, &mut rng);
                if nxt_mask == 0 && nxt_sf.filt_enabled != 0 {
                    nxt_mask = 1u8 << pick;
                }
            }
            strip_drum_mod_bits(&mut nxt_gs[pick]);
            sanitize_drum_genome(&mut nxt_gs[pick], eff_pitch, ms);
            nxt_ds[0] = 0.0;

            let dry_changed = nxt_gs[pick] != cur_gs[pick] || (nxt_ds[pick] - cur_ds[pick]).abs() > 1e-4;
            if !dry_changed && nxt_sf == cur_sf && nxt_mask == cur_mask {
                continue;
            }
            let new_dry = if dry_changed {
                Some(synth_dry_pair(&nxt_gs[pick], nxt_ds[pick]))
            } else {
                None
            };
            let lv = {
                let d0 = if pick == 0 { new_dry.as_ref().unwrap_or(&drys[0]) } else { &drys[0] };
                let d1 = if pick == 1 { new_dry.as_ref().unwrap_or(&drys[1]) } else { &drys[1] };
                let d2 = if pick == 2 { new_dry.as_ref().unwrap_or(&drys[2]) } else { &drys[2] };
                eval_shared_k(&[d0, d1, d2], &nxt_sf, nxt_mask)
            };
            let temp = (0.10 * (1.0 - (step as f32) / 36.0)).max(0.01);
            let delta = lv - cur_l;
            if delta < -1e-4 || (delta > 0.0 && rng.random::<f32>() < (-delta / temp).exp()) {
                cur_l = lv;
                cur_gs = nxt_gs;
                cur_ds = nxt_ds;
                cur_sf = nxt_sf;
                cur_mask = nxt_mask;
                if let Some(nd) = new_dry {
                    drys[pick] = nd;
                }
                if lv < best_l {
                    best_l = lv;
                    best_gs = cur_gs;
                    best_ds = cur_ds;
                    best_sf = cur_sf;
                    best_mask = cur_mask;
                }
            }
        }

        let f_at = |i: usize| -> FilterSpec {
            if best_sf.filt_enabled != 0 && (best_mask & (1u8 << i)) != 0 {
                best_sf
            } else {
                dry_f
            }
        };
        Some(Drum3SidResult {
            g1: best_gs[0],
            f1: f_at(0),
            g2: best_gs[1],
            f2: f_at(1),
            g3: best_gs[2],
            f3: f_at(2),
            detune1_cents: 0.0,
            detune2_cents: best_ds[1],
            detune3_cents: best_ds[2],
            loss_2sid: baseline_loss,
            loss_3sid: best_l,
            vol1: 15,
            vol2: 15,
            vol3: 15,
            has_3sid: 1,
        })
    };

    // --- Branch B: 2-layer RingMod/HardSync (2V, Layer 0) + 1 independent voice (Layer 1) ---
    let run_branch_b = || -> Option<Drum3SidResult> {
        // 1. Build metallic/inharmonic Layer 0 seed pool (must have RingMod/HardSync mod bits!).
        let mut l0_pool: Vec<SidGenome> = Vec::with_capacity(48);
        let mut seen_l0: HashSet<(DrumBaseKey, i32)> = HashSet::new();
        let mut push_l0 = |mut g: SidGenome| {
            ensure_drum_mod_bit(&mut g, 0x04);
            sanitize_drum_genome(&mut g, eff_pitch, ms);
            let rq = (g.ring_mod_ratio * 1000.0).round() as i32;
            if drum_genome_has_mod_bits(&g) && seen_l0.insert((drum_base_key(&g), rq)) {
                l0_pool.push(g);
            }
        };
        if drum_genome_has_mod_bits(&res2.g1) {
            push_l0(res2.g1);
        }
        if sc2.has_2sid != 0 && drum_genome_has_mod_bits(&sc2.g1) {
            push_l0(sc2.g1);
        }
        // Derive tonal note anchor from res2.g1 when present, else eff_pitch - 12.
        let base_note_byte = (0..(res2.g1.wt_len as usize).min(8))
            .find(|&i| {
                (0x10..0xF0).contains(&res2.g1.wt_wave[i])
                    && (res2.g1.wt_wave[i] & 0xF0) != 0x80
                    && res2.g1.wt_note[i] != 0x80
            })
            .map(|i| res2.g1.wt_note[i])
            .unwrap_or_else(|| 0x80 | (c_note as u8));
        let base_adsr = (res2.g1.ad, res2.g1.sr);
        let rm_waves: [u8; 7] = [0x15, 0x35, 0x55, 0x75, 0x13, 0x53, 0x17];
        let rm_ratios: [f32; 8] = [1.189, 1.335, 1.414, 1.498, 1.618, 1.732, 2.414, 2.756];
        let rm_adsrs: [(u8, u8); 3] = [base_adsr, (0x04, 0x04), (0x07, 0x07)];
        for &w in &rm_waves {
            for &ratio in &rm_ratios {
                let &(ad, sr_v) = &rm_adsrs[0];
                push_l0(make_drum_genome(
                    &[(w, base_note_byte)],
                    0x0400,
                    -1,
                    ad,
                    sr_v,
                    gt_hr,
                    ratio,
                    eff_pitch,
                    ms,
                ));
            }
        }
        // Also test fast/medium percussive metallic envelopes on core RingMod/Sync waves.
        for &(ad, sr_v) in &rm_adsrs[1..] {
            for &w in &[0x15u8, 0x13, 0x55] {
                for &ratio in &[1.414f32, 1.618, 2.414] {
                    push_l0(make_drum_genome(
                        &[(w, base_note_byte)],
                        0x0400,
                        -1,
                        ad,
                        sr_v,
                        gt_hr,
                        ratio,
                        eff_pitch,
                        ms,
                    ));
                }
            }
        }
        // Hardware-legal Triangle RingMod sum-frequency seeds (f_c + f_m ≈ f_peak) strictly on Layer 0
        // for narrowband high-frequency modal peaks above ~3.5 kHz (PERC34 class).
        for p in &partials_sc3 {
            if p.freq_hz >= 3500.0 && (p.energy_frac >= 0.08 || p.mag_ratio >= 0.25) {
                for rm_seed in super::seeds::compute_ring_mod_sum_pairs(p.freq_hz) {
                    for &w in &[0x15u8, 0x55, 0x35] {
                        for &(ad, sr_v) in &[base_adsr, (0x04, 0x04), (0x07, 0x07)] {
                            push_l0(make_drum_genome(
                                &[(w, rm_seed.carrier_note_byte)],
                                0x0400,
                                -1,
                                ad,
                                sr_v,
                                gt_hr,
                                rm_seed.ring_mod_ratio,
                                eff_pitch,
                                ms,
                            ));
                        }
                    }
                }
            }
        }
        // Delayed high chime RingMod + 0xF5/0xF6 ADSR re-trigger strictly on Layer 0 (PERC84 class).
        let hi_sc3: Vec<&super::seeds::SpectralPartial> =
            partials_sc3.iter().filter(|p| p.freq_hz >= 1200.0).collect();
        if active_dur_sc3 > 0.35 && !hi_sc3.is_empty() {
            let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
            let d_retrig = ((2.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let (hn1, _) = hz_to_gt2_note_and_cents(hi_sc3[0].freq_hz as f32);
            let nh1 = 0x80 | (hn1 & 0x7F).clamp(6, 95);
            for &ratio in &[1.414f32, 1.618, 2.414] {
                push_l0(make_drum_genome(
                    &[(0x15, nh1), (d_retrig, 0x80), (0xF5, 0x06), (0xF6, 0x58)],
                    0x0400,
                    -1,
                    0x38,
                    0x59,
                    gt_hr,
                    ratio,
                    eff_pitch,
                    ms,
                ));
            }
        }

        // 2. Build independent Layer 1 seed pool (strictly NO mod bits!).
        let mut l1_pool: Vec<(SidGenome, f32)> = Vec::with_capacity(16);
        let mut seen_l1: HashSet<(DrumBaseKey, i32)> = HashSet::new();
        let mut push_l1 = |mut g: SidGenome, det: f32| {
            strip_drum_mod_bits(&mut g);
            sanitize_drum_genome(&mut g, eff_pitch, ms);
            let dc = det.clamp(-50.0, 50.0);
            let dq = (dc * 10.0).round() as i32;
            if seen_l1.insert((drum_base_key(&g), dq)) {
                l1_pool.push((g, dc));
            }
        };
        if sc2.has_2sid != 0 {
            push_l1(sc2.g2, sc2.detune2_cents);
            push_l1(sc2.g1, 0.0);
        }
        if res2.has_2sid != 0 {
            push_l1(res2.g2, res2.detune2_cents);
        }
        push_l1(res2.g1, 0.0);
        for &n_noise in &[0xD0u8, 0xD8, 0xDF] {
            for &(ad, sr_v) in &[(0x04u8, 0x04u8), (0x07, 0x07)] {
                push_l1(
                    make_drum_genome(&[(0x81, n_noise)], 0x0400, -1, ad, sr_v, gt_hr, 1.498, eff_pitch, ms),
                    0.0,
                );
            }
        }
        push_l1(
            make_drum_genome(&[(0x81, 0xD2)], 0x0400, -1, 0x02, 0x02, gt_hr, 1.498, eff_pitch, ms),
            0.0,
        );
        push_l1(
            make_drum_genome(&[(0x11, base_note_byte)], 0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms),
            0.0,
        );
        for p in &partials_sc3 {
            let (pn, pc) = hz_to_gt2_note_and_cents(p.freq_hz as f32);
            let nb = 0x80 | (pn & 0x7F).clamp(6, 95);
            push_l1(
                make_drum_genome(&[(0x11, nb)], 0x0400, -1, 0x06, 0x06, gt_hr, 1.498, eff_pitch, ms),
                pc,
            );
        }

        let mut shared_cands: Vec<FilterSpec> = Vec::with_capacity(4);
        if res2.f1.filt_enabled != 0 {
            shared_cands.push(res2.f1);
        }
        if sc2.has_2sid != 0 && sc2.f1.filt_enabled != 0 && !shared_cands.contains(&sc2.f1) {
            shared_cands.push(sc2.f1);
        }
        if res2.has_2sid != 0 && res2.f2.filt_enabled != 0 && !shared_cands.contains(&res2.f2) {
            shared_cands.push(res2.f2);
        }
        shared_cands.push(dry_f);

        // Pre-render dry pairs for L0 and L1 once (parallelized when enabled).
        let l0_drys: Vec<DryPair> = if use_par {
            l0_pool.par_iter().map(|g| synth_dry_pair(g, 0.0)).collect()
        } else {
            l0_pool.iter().map(|g| synth_dry_pair(g, 0.0)).collect()
        };
        let l1_drys: Vec<DryPair> = if use_par {
            l1_pool
                .par_iter()
                .map(|(g, d)| synth_dry_pair(g, *d))
                .collect()
        } else {
            l1_pool.iter().map(|(g, d)| synth_dry_pair(g, *d)).collect()
        };

        // Screen L0 solo first (quick DRY ranking) to keep the top 3 metallic seeds.
        let mut ranked_l0: Vec<(f32, usize)> = if use_par {
            l0_drys
                .par_iter()
                .enumerate()
                .map(|(idx, d0)| (eval_shared_k(&[d0], &dry_f, 0x00), idx))
                .collect()
        } else {
            l0_drys
                .iter()
                .enumerate()
                .map(|(idx, d0)| (eval_shared_k(&[d0], &dry_f, 0x00), idx))
                .collect()
        };
        ranked_l0.sort_by(|a, b| a.0.total_cmp(&b.0));

        // Pair top 3 L0 seeds against all L1 seeds & legal $D417 filter routings.
        let top_l0_indices: Vec<usize> = ranked_l0.iter().take(3).map(|x| x.1).collect();
        let mut best_pair: Option<(f32, usize, usize, FilterSpec, u8)> = None;
        for &i0 in &top_l0_indices {
            let d0 = &l0_drys[i0];
            let pair_scores: Vec<(f32, usize, FilterSpec, u8)> = if use_par {
                l1_drys
                    .par_iter()
                    .enumerate()
                    .map(|(i1, d1)| {
                        let mut bl = f32::INFINITY;
                        let mut bf = dry_f;
                        let mut bm = 0x00u8;
                        for &sf in &shared_cands {
                            let masks: &[u8] = if sf.filt_enabled != 0 {
                                &[0x01, 0x02, 0x03]
                            } else {
                                &[0x00]
                            };
                            for &m in masks {
                                let lv = eval_shared_k(&[d0, d1], &sf, m);
                                if lv < bl {
                                    bl = lv;
                                    bf = sf;
                                    bm = m;
                                }
                            }
                        }
                        (bl, i1, bf, bm)
                    })
                    .collect()
            } else {
                l1_drys
                    .iter()
                    .enumerate()
                    .map(|(i1, d1)| {
                        let mut bl = f32::INFINITY;
                        let mut bf = dry_f;
                        let mut bm = 0x00u8;
                        for &sf in &shared_cands {
                            let masks: &[u8] = if sf.filt_enabled != 0 {
                                &[0x01, 0x02, 0x03]
                            } else {
                                &[0x00]
                            };
                            for &m in masks {
                                let lv = eval_shared_k(&[d0, d1], &sf, m);
                                if lv < bl {
                                    bl = lv;
                                    bf = sf;
                                    bm = m;
                                }
                            }
                        }
                        (bl, i1, bf, bm)
                    })
                    .collect()
            };
            for (lv, i1, bf, bm) in pair_scores {
                if best_pair.as_ref().is_none_or(|b| lv < b.0) {
                    best_pair = Some((lv, i0, i1, bf, bm));
                }
            }
        }
        let (mut best_l, i0_best, i1_best, mut best_sf, mut best_mask) = best_pair?;
        let mut best_g0 = l0_pool[i0_best];
        let (mut best_g1, mut best_det1) = l1_pool[i1_best];
        let mut d0_cur = synth_dry_pair(&best_g0, 0.0);
        let mut d1_cur = synth_dry_pair(&best_g1, best_det1);

        // 48-step Joint-SA tuning L0 (RingMod/Sync pair, ratio, ADSR, pitch) + L1 (1V) + shared $D417 filter.
        let mut cur_l = best_l;
        let mut cur_g0 = best_g0;
        let mut cur_g1 = best_g1;
        let mut cur_det1 = best_det1;
        let mut cur_sf = best_sf;
        let mut cur_mask = best_mask;
        let mut rng = SmallRng::seed_from_u64(
            0x5C3B_7777u64 ^ (cur_g0.ad as u64) ^ ((cur_g1.ad as u64) << 8),
        );

        for step in 0..48usize {
            let mut nxt_g0 = cur_g0;
            let mut nxt_g1 = cur_g1;
            let mut nxt_det1 = cur_det1;
            let mut nxt_sf = cur_sf;
            let mut nxt_mask = cur_mask;
            let act = rng.random_range(0..100);
            if act < 22 {
                // Continuous ring_mod_ratio refinement on Layer 0 (coarse early, fine late).
                let span = if step < 24 { 0.35f32 } else { 0.08f32 };
                nxt_g0.ring_mod_ratio = (nxt_g0.ring_mod_ratio + rng.random_range(-span..=span))
                    .clamp(0.35, 14.0);
            } else if act < 38 {
                let a = ((nxt_g0.ad >> 4) as i32 + rng.random_range(-2..=2)).clamp(0, 8) as u8;
                let d = ((nxt_g0.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s = (((nxt_g0.sr >> 4) & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let r = ((nxt_g0.sr & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                nxt_g0.ad = (a << 4) | d;
                nxt_g0.sr = (s << 4) | r;
            } else if act < 48 {
                // Switch Layer 0 RingMod/Sync wave combination or shift pitch slightly.
                if rng.random_bool(0.55) {
                    let w = rm_waves[rng.random_range(0..rm_waves.len())];
                    let wn = (nxt_g0.wt_len as usize).min(16);
                    if wn > 0 && (0x10..0xF0).contains(&nxt_g0.wt_wave[0]) {
                        nxt_g0.wt_wave[0] = w;
                    }
                } else if (nxt_g0.wt_len as usize) > 0
                    && (0x10..0xF0).contains(&nxt_g0.wt_wave[0])
                    && (nxt_g0.wt_wave[0] & 0xF0) != 0x80
                    && nxt_g0.wt_note[0] >= 0x80
                {
                    let p = ((nxt_g0.wt_note[0] & 0x7F) as i32 + rng.random_range(-4..=4)).clamp(12, 95) as u8;
                    nxt_g0.wt_note[0] = 0x80 | p;
                }
            } else if act < 66 {
                let a = ((nxt_g1.ad >> 4) as i32 + rng.random_range(-2..=2)).clamp(0, 8) as u8;
                let d = ((nxt_g1.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s = (((nxt_g1.sr >> 4) & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let r = ((nxt_g1.sr & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                nxt_g1.ad = (a << 4) | d;
                nxt_g1.sr = (s << 4) | r;
            } else if act < 78 {
                mutate_drum_wt_structural(&mut nxt_g1, &mut rng, eff_pitch, ms);
            } else if act < 86 {
                nxt_det1 = (nxt_det1 + rng.random_range(-10.0f32..=10.0)).clamp(-50.0, 50.0);
            } else if rng.random_bool(0.30) {
                nxt_mask ^= if rng.random_bool(0.5) { 0x01 } else { 0x02 };
            } else {
                mutate_shared_filter(&mut nxt_sf, &mut rng);
                if nxt_mask == 0 && nxt_sf.filt_enabled != 0 {
                    nxt_mask = 0x01;
                }
            }

            // Strictly enforce Branch B legality on every step.
            ensure_drum_mod_bit(&mut nxt_g0, 0x04);
            sanitize_drum_genome(&mut nxt_g0, eff_pitch, ms);
            strip_drum_mod_bits(&mut nxt_g1);
            sanitize_drum_genome(&mut nxt_g1, eff_pitch, ms);

            let ch0 = nxt_g0 != cur_g0;
            let ch1 = nxt_g1 != cur_g1 || (nxt_det1 - cur_det1).abs() > 1e-4;
            if !ch0 && !ch1 && nxt_sf == cur_sf && nxt_mask == cur_mask {
                continue;
            }
            let new_d0 = if ch0 { Some(synth_dry_pair(&nxt_g0, 0.0)) } else { None };
            let new_d1 = if ch1 { Some(synth_dry_pair(&nxt_g1, nxt_det1)) } else { None };
            let lv = eval_shared_k(
                &[new_d0.as_ref().unwrap_or(&d0_cur), new_d1.as_ref().unwrap_or(&d1_cur)],
                &nxt_sf,
                nxt_mask,
            );
            let temp = (0.10 * (1.0 - (step as f32) / 48.0)).max(0.01);
            let delta = lv - cur_l;
            if delta < -1e-4 || (delta > 0.0 && rng.random::<f32>() < (-delta / temp).exp()) {
                cur_l = lv;
                cur_g0 = nxt_g0;
                cur_g1 = nxt_g1;
                cur_det1 = nxt_det1;
                cur_sf = nxt_sf;
                cur_mask = nxt_mask;
                if let Some(nd0) = new_d0 {
                    d0_cur = nd0;
                }
                if let Some(nd1) = new_d1 {
                    d1_cur = nd1;
                }
                if lv < best_l {
                    best_l = lv;
                    best_g0 = cur_g0;
                    best_g1 = cur_g1;
                    best_det1 = cur_det1;
                    best_sf = cur_sf;
                    best_mask = cur_mask;
                }
            }
        }

        if !drum_genome_has_mod_bits(&best_g0) || drum_genome_has_mod_bits(&best_g1) {
            return None;
        }
        let f0 = if best_sf.filt_enabled != 0 && (best_mask & 0x01) != 0 {
            best_sf
        } else {
            dry_f
        };
        let f1 = if best_sf.filt_enabled != 0 && (best_mask & 0x02) != 0 {
            best_sf
        } else {
            dry_f
        };
        Some(Drum3SidResult {
            g1: best_g0,
            f1: f0,
            g2: best_g1,
            f2: f1,
            g3: SidGenome::default(),
            f3: dry_f,
            detune1_cents: 0.0,
            detune2_cents: best_det1,
            detune3_cents: 0.0,
            loss_2sid: baseline_loss,
            loss_3sid: best_l,
            // vol3 == 0 marks a 2-layer RingMod/HardSync(2V) + 1V SameChip3v result.
            vol1: 15,
            vol2: 15,
            vol3: 0,
            has_3sid: 1,
        })
    };

    let (res_a, res_b) = if use_par {
        rayon::join(run_branch_a, run_branch_b)
    } else {
        (run_branch_a(), run_branch_b())
    };
    let winner = match (res_a, res_b) {
        (Some(a), Some(b)) => {
            if a.loss_3sid <= b.loss_3sid {
                Some(a)
            } else {
                Some(b)
            }
        }
        (Some(a), None) => Some(a),
        (None, Some(b)) => Some(b),
        (None, None) => None,
    };
    if let Some(w) = winner {
        if w.loss_3sid.is_finite() && w.loss_3sid <= baseline_loss - 0.010 {
            out = w;
        }
    }
    out
}

/// Evaluates current drum loss (`eval_drum_dual_gate` for 1-layer, `eval_2sid_layer2_loss` for
/// 2/3-layer Cross-SID drums) for an existing drum tier.
#[allow(clippy::too_many_arguments)]
pub fn eval_drum_cross_sid_loss(
    ref_wav: &[f32],
    sample: &NoteSample,
    layers: &[(&SidGenome, Option<&FilterSpec>, f32, u8)],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    enable_aa: bool,
) -> f32 {
    if ref_wav.is_empty() || layers.is_empty() {
        return -1.0;
    }
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);
    let ref_feat = compute_drum_audio_features(ref_wav, sr);
    let eff_pitch = sample.midi_pitch;
    let n_target = ref_wav.len().max(256);
    let dur_sec = (n_target as f64 / sr as f64).max(0.25);
    let gate_sec = (sample.gate_sec as f64).clamp(0.04, 2.20);
    let gate_long = gate_sec.min(dur_sec).max(0.04);
    let gate_short = gate_sec.min(0.08);
    let target_sec = n_target as f64 / (renderer.sr as f64);

    let render_layer_gate = |g: &SidGenome, f_opt: Option<&FilterSpec>, det: f32, gs: f64| -> Vec<f32> {
        let (dry, n_frames, has_t0, _) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
            g,
            eff_pitch,
            gs,
            1.0,
            1,
            true,
            det,
            enable_aa,
            Some(target_sec + 0.025),
        );
        let mut wav = renderer.apply_filter_to_dry_ex(
            &dry,
            n_frames,
            has_t0,
            f_opt,
            g.role_ch,
            true,
            enable_aa,
            eff_pitch,
        );
        if wav.len() > n_target {
            wav.truncate(n_target);
        } else if wav.len() < n_target {
            wav.resize(n_target, 0.0);
        }
        wav
    };

    if layers.len() == 1 {
        let (g0, f0, det0, _) = layers[0];
        let y_l = render_layer_gate(g0, f0, det0, gate_long);
        let l_long = compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&y_l, sr), Some(g0));
        if drum_dual_gate_identical(g0, gate_long, gate_short) {
            return l_long;
        }
        let y_s = render_layer_gate(g0, f0, det0, gate_short);
        let l_short = compute_drum_patch_loss(&ref_feat, &compute_drum_audio_features(&y_s, sr), Some(g0));
        return DRUM_GATE_LONG_W * l_long + DRUM_GATE_SHORT_W * l_short;
    }

    let all_same_gate = layers
        .iter()
        .all(|&(g, _, _, _)| drum_dual_gate_identical(g, gate_long, gate_short));

    let mix_layers_gate = |gs: f64| -> Vec<f32> {
        let rendered: Vec<(Vec<f32>, u8)> = layers
            .iter()
            .map(|&(g, f_opt, det, vol)| (render_layer_gate(g, f_opt, det, gs), vol))
            .collect();
        if rendered.len() == 2 && rendered[0].1.clamp(1, 15) == 15 {
            return mix_fixed_and_layer_vol(&rendered[0].0, 1.0, &rendered[1].0, rendered[1].1);
        }
        let total_gain: f32 = rendered
            .iter()
            .map(|(_, v)| layer_vol_to_gain(*v))
            .sum::<f32>()
            .max(1e-6);
        let inv_gain = 1.0f32 / total_gain;
        let mut mix = vec![0.0f32; n_target];
        for (wav, vol) in &rendered {
            let g_k = layer_vol_to_gain(*vol) * inv_gain;
            for i in 0..n_target.min(wav.len()) {
                mix[i] += wav[i] * g_k;
            }
        }
        let peak = mix.iter().fold(0.0f32, |acc, &v| acc.max(v.abs()));
        if peak > 1.0 {
            let inv_p = 1.0 / peak;
            for v in &mut mix {
                *v *= inv_p;
            }
        }
        mix
    };

    let m_long = mix_layers_gate(gate_long);
    let f_long = compute_drum_audio_features(&m_long, sr);
    let l_long = compute_drum_patch_loss(&ref_feat, &f_long, None);
    if all_same_gate {
        return l_long;
    }
    let m_short = mix_layers_gate(gate_short);
    let f_short = compute_drum_audio_features(&m_short, sr);
    DRUM_GATE_LONG_W * l_long
        + DRUM_GATE_SHORT_W * compute_drum_patch_loss(&ref_feat, &f_short, None)
}

/// Aggregated output of [`optimize_drum_all_tiers_ex`].
#[derive(Clone, Copy, Debug, Default)]
pub struct DrumAllTiersResult {
    pub dry_genome: SidGenome,
    pub dry_loss: f32,
    pub cross_2v: Drum2SidResult,
    pub same_chip_2v: Drum2SidResult,
    pub same_chip_3v: Drum3SidResult,
    pub cross_3v: Drum3SidResult,
}

/// Unified single-call drum optimizer solving all requested tiers (`Dry 1V`, `Filtered 1V`,
/// `Cross-SID 2V`, `Same-Chip 2V`, `Same-Chip 3V`, and `Cross-SID 3V`) without duplicate
/// `ref_feat` extraction or redundant Stage 1-6 1V re-optimizations.
#[allow(clippy::too_many_arguments)]
pub fn optimize_drum_all_tiers_ex(
    ref_wav: &[f32],
    gate_sec: f32,
    midi_pitch: i32,
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    iterations: u32,
    task_seed: u64,
    enable_cross_sid: bool,
    enable_same_chip_mv: bool,
    enable_3sid: bool,
    seed_genome: &SidGenome,
) -> DrumAllTiersResult {
    let sr = sample_rate.max(8000);
    let ms = multispeed.max(0);
    let eff_gate = if gate_sec.is_finite() && gate_sec > 0.0 {
        gate_sec.clamp(0.04, 2.20)
    } else {
        0.14
    };
    let sample = NoteSample {
        midi_pitch: midi_pitch.clamp(0, 127),
        gate_sec: eff_gate,
        velocity_dyn: 1.0,
    };
    let ref_feat = compute_drum_audio_features(ref_wav, sr);

    let (dry_g, dry_loss, g1, f1, _init_loss, loss_1v) = optimize_drum_patch_core(
        ref_wav,
        &sample,
        seed_genome,
        iterations,
        task_seed,
        sr,
        is_6581,
        ms,
        true,
        Some(&ref_feat),
    );

    let res2 = if enable_cross_sid {
        optimize_drum_cross_sid_2v_from_1v(
            ref_wav,
            &sample,
            (g1, f1),
            DrumCrossSidSearchCfg {
                iterations,
                task_seed,
                sample_rate: sr,
                is_6581,
                multispeed: ms,
            },
            Some(&ref_feat),
        )
    } else {
        Drum2SidResult {
            g1,
            f1,
            loss_1v,
            has_2sid: 0,
            vol2: 0,
            _pad0: 0,
            g2: SidGenome::default(),
            f2: FilterSpec::default(),
            loss_2sid: loss_1v,
            detune2_cents: 0.0,
        }
    };

    let default_same_chip = || Drum2SidResult {
        g1: res2.g1,
        f1: res2.f1,
        loss_1v: res2.loss_1v,
        has_2sid: 0,
        vol2: 0,
        _pad0: 0,
        g2: SidGenome::default(),
        f2: FilterSpec::default(),
        loss_2sid: res2.loss_1v,
        detune2_cents: 0.0,
    };
    let default_3sid = || Drum3SidResult {
        g1: res2.g1,
        f1: res2.f1,
        g2: res2.g2,
        f2: res2.f2,
        detune1_cents: 0.0,
        detune2_cents: res2.detune2_cents,
        loss_2sid: res2.loss_2sid,
        loss_3sid: res2.loss_2sid,
        vol1: 15,
        vol2: if res2.has_2sid != 0 {
            res2.vol2.clamp(1, 15)
        } else {
            0
        },
        vol3: 0,
        has_3sid: 0,
        ..Drum3SidResult::default()
    };

    let run_sc2 = enable_same_chip_mv && res2.has_2sid != 0;
    let run_3v = enable_3sid && res2.has_2sid != 0;
    let (same_chip_res, res3) = if run_sc2 && run_3v && should_use_rayon(0) {
        rayon::join(
            || {
                optimize_drum_same_chip_2v_with_feat(
                    ref_wav,
                    &sample,
                    &res2,
                    sr,
                    is_6581,
                    ms,
                    Some(&ref_feat),
                )
            },
            || {
                optimize_drum_cross_sid_3v_with_feat(
                    ref_wav,
                    &sample,
                    &res2,
                    iterations,
                    sr,
                    is_6581,
                    ms,
                    Some(&ref_feat),
                )
            },
        )
    } else {
        let sc = if run_sc2 {
            optimize_drum_same_chip_2v_with_feat(
                ref_wav,
                &sample,
                &res2,
                sr,
                is_6581,
                ms,
                Some(&ref_feat),
            )
        } else {
            default_same_chip()
        };
        let r3 = if run_3v {
            optimize_drum_cross_sid_3v_with_feat(
                ref_wav,
                &sample,
                &res2,
                iterations,
                sr,
                is_6581,
                ms,
                Some(&ref_feat),
            )
        } else {
            default_3sid()
        };
        (sc, r3)
    };

    let same_chip_3v = if enable_same_chip_mv {
        optimize_drum_same_chip_3v_with_feat(
            ref_wav,
            &sample,
            &res2,
            &same_chip_res,
            &res3,
            sr,
            is_6581,
            ms,
            Some(&ref_feat),
        )
    } else {
        default_3sid()
    };

    DrumAllTiersResult {
        dry_genome: dry_g,
        dry_loss,
        cross_2v: res2,
        same_chip_2v: same_chip_res,
        same_chip_3v,
        cross_3v: res3,
    }
}
